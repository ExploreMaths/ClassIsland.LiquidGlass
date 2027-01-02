using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using ClassIsland.LiquidGlass.Interop;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// 玻璃参数，长度单位已换算为物理像素（Opacity 等仍为 0~1 系数）。
/// </summary>
internal readonly record struct BackdropStyle(
    double CornerRadius,
    double RefractionHeight,
    double StrokeThicknessScale,
    double RefractionAmount,
    double BlurRadius,
    double Saturation,
    double Brightness,
    double Contrast,
    double SurfaceOpacity,
    double HighlightOpacity,
    double InnerShadowOpacity,
    bool ChromaticAberration,
    bool DepthEffect,
    double Scale,
    double ShadowRadius,
    HighlightStyle HighlightStyle)
{
    /// <summary>
    /// 玻璃主体是否完全无形（折射关闭、无模糊/色控/表面着色/内阴影）。
    /// 此时主体直接透明，不采样抓屏背景，让真实桌面透出来，背景与屏幕完全同步。
    /// Adaptive / Transparent 关闭「边缘折射」后即命中此条件。
    /// </summary>
    public bool BodyPassthrough =>
        RefractionAmount <= 0.001 &&
        BlurRadius <= 0.05 &&
        SurfaceOpacity <= 0.001 &&
        InnerShadowOpacity <= 0.001 &&
        Math.Abs(Saturation - 1) < 0.01 &&
        Math.Abs(Brightness) < 0.001 &&
        Math.Abs(Contrast - 1) < 0.01;
}

/// <summary>一条玻璃带：控件局部坐标换算至窗口像素后的矩形与圆角半径。</summary>
internal readonly record struct GlassLayer(Rectangle Rect, double CornerRadius, double Opacity = 1.0, int BandId = 0);

/// <summary>
/// DirectComposition 版液态玻璃：独立分层窗口，内容由 D3D11 直接提交至合成器。
/// <para>
/// 与旧路径的本质差别：旧路径依次执行「抓屏 → CPU 烘焙 → 回读 → Avalonia 软件合成」四次数据传递，
/// 此处仅执行「DD 抓屏（GPU 纹理）→ 着色器采样 → Present」，中间不回流 CPU，也不经过 Avalonia。
/// </para>
/// <para>
/// 窗口使用 <c>WS_EX_NOREDIRECTIONBITMAP</c>（无重定向表面），并以
/// <c>WDA_EXCLUDEFROMCAPTURE</c> 从屏幕捕获中排除自身，避免 DD 抓取自身形成递归。
/// 该排除在 DD 中表现为「洞」而非黑块，已在真实 GPU 与 WARP 上通过 tools/dcomp-probe 验证。
/// </para>
/// </summary>
internal sealed class BackdropWindow : IDisposable
{
    /// <summary>着色器常量缓冲支持的最大玻璃带数量（与 BackdropShaders 的 32 条带声明一致）。</summary>
    private const int MaxBands = 32;

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int SW_HIDE = 0;
    private const int SW_SHOWNA = 8;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    /// <summary>分层窗口样式。仅当窗口为分层窗口时，Windows 才按逐像素透明度判断鼠标命中，
    /// 未绘制内容（本窗口由 DirectComposition 绘制，重定向表面为空）的位置点击才会穿透到下层窗口。</summary>
    private const int WS_EX_LAYERED = 0x00080000;

    /// <summary>分层窗口整体不透明度参数。</summary>
    private const uint LWA_ALPHA = 0x00000002;

    /// <summary>命中测试消息。</summary>
    private const uint WM_NCHITTEST = 0x0084;

    /// <summary>命中测试结果：本窗口透明，继续向下层窗口投递。</summary>
    private static readonly IntPtr HTTRANSPARENT = new(-1);

    /// <summary>创建高精度可等待定时器，不受系统默认 15.6ms 时钟粒度限制。</summary>
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;

    /// <summary>定时器全部访问权限。</summary>
    private const uint TIMER_ALL_ACCESS = 0x1F0003;

    /// <summary>无限等待。</summary>
    private const uint INFINITE = 0xFFFFFFFF;

    /// <summary>窗口重排事件：z 序变化时投递。</summary>
    private const uint EVENT_OBJECT_REORDER = 0x8004;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;

    /// <summary>事件在本线程消息队列中投递，不注入目标进程。</summary>
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    /// <summary>GetWindow 命令：取 z 序中位于该窗口之上的窗口。</summary>
    private const uint GW_HWNDPREV = 0x0003;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint WDA_NONE = 0x00000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName,
        int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);
    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr process, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after,
        int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint evMin, uint evMax, IntPtr module,
        WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attrs, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(IntPtr timer, ref long dueTime, int period,
        IntPtr completion, IntPtr arg, bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>窗口事件回调。</summary>
    private delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild,
        uint thread, uint time);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct MSGSTRUCT
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
        public uint lPrivate;
    }

    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSGSTRUCT msg, IntPtr hwnd,
        uint filterMin, uint filterMax, uint removeMsg);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSGSTRUCT msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSGSTRUCT msg);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern IntPtr WaitForSingleObject(IntPtr handle, uint ms);
    private const int GWL_EXSTYLE = -20;
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    // window band：UIAccess 置顶插件把宿主抬进 ZBID_UIACCESS 等更高层级带，
    // 普通 TOPMOST 位压不过那些带（Win11 搜索、任务视图等都在更高带）。
    // 玻璃必须跟随宿主所在带，否则文本上去了、玻璃还留在下面。
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowBand(IntPtr hwnd, out uint band);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowBand(IntPtr hwnd, IntPtr hwndInsertAfter, uint band);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [StructLayout(LayoutKind.Sequential)]
    internal struct BandData
    {
        public Vector4 Rect;   // 窗口像素：x, y, w, h
        public Vector4 Meta;   // x=圆角半径，y=不透明度
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CbParams
    {
        public float BX, BY;
        public float SX, SY;
        public float OX, OY;
        public float TX, TY;
        public float RefractionHeight;
        public float RefractionAmount;
        public float BlurRadius;
        public float Saturation;
        public float Brightness;
        public float Contrast;
        public float Opacity;
        public float HighlightOpacity;
        public float InnerShadowOpacity;
        public float Chromatic;
        public float DepthEffect;
        public float StrokeWidth;
        public float StrokeBlur;
        public float HighlightStyle;
        public float BandCount;
        public float RefractionPad;
        public float BDX, BDY;
        public float ShadowOy;
        public float ShadowAlpha;
        public float InnerSigma;
        public float FullRes;
        public float ApplyColor;
        public float BlurTaps;
        public float BlurStepTex;
        public float BlurSigmaTex;
        public float BodyInvisible, StrokeThicknessScale;
        public float PointerX, PointerY;
        public float PointerR;
        public float PointerOn;
    }

    private readonly IntPtr _hwnd;
    private readonly IntPtr _below;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly object _gate = new();

    private readonly DesktopDuplicationCapture _capture;
    private readonly IDCompositionDevice _dcomp;
    private readonly IDCompositionTarget _target;
    private readonly IDCompositionVisual _visual;
    private readonly IDXGIFactory2 _factory;
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;

    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _psDown;
    private readonly ID3D11PixelShader _psLum;
    private readonly ID3D11PixelShader _psBlur;
    private readonly ID3D11PixelShader _psBlurDense;
    private readonly ID3D11PixelShader _psComposite;
    private readonly ID3D11PixelShader _psShadow;
    private readonly ID3D11PixelShader _psInner;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11Buffer _cbuffer;
    private readonly ID3D11Buffer _bandBuffer;
    private readonly ID3D11ShaderResourceView _bandSrv;
    private readonly ID3D11RasterizerState _raster;

    private IDXGISwapChain1? _swapChain;
    private IDXGISwapChain2? _swapChain2;
    private ID3D11RenderTargetView? _backBufferRtv;
    private ID3D11Texture2D? _halfA;
    private ID3D11RenderTargetView? _halfARtv;
    private ID3D11ShaderResourceView? _halfASrv;
    private ID3D11Texture2D? _halfB;
    private ID3D11RenderTargetView? _halfBRtv;
    private ID3D11ShaderResourceView? _halfBSrv;
    private ID3D11Texture2D? _shadowA;
    private ID3D11RenderTargetView? _shadowARtv;
    private ID3D11ShaderResourceView? _shadowASrv;
    private ID3D11Texture2D? _shadowB;
    private ID3D11RenderTargetView? _shadowBRtv;
    private ID3D11ShaderResourceView? _shadowBSrv;
    private ID3D11Texture2D? _innerA;
    private ID3D11RenderTargetView? _innerARtv;
    private ID3D11ShaderResourceView? _innerASrv;
    private ID3D11Texture2D? _innerB;
    private ID3D11RenderTargetView? _innerBRtv;
    private ID3D11ShaderResourceView? _innerBSrv;
    private bool _shadowDirty = true;
    private ID3D11ShaderResourceView? _screenSrv;

    /// <summary>
    /// 拖动外部窗口前的桌面快照。
    /// </summary>
    /// <remarks>
    /// 桌面复制本身不含光标，但窗口拖动期间系统会合成一块含光标的临时位图，
    /// 这块位图属于系统进程，无法用捕获排除移除。仅在拖动期间停止刷新只能保住
    /// 「拖动开始那一帧」，而那一帧里光标往往已经进入画面。
    /// 因此在左键按下、窗口尚未开始移动时先把干净的桌面复制到这张纹理，
    /// 拖动期间改用它作为背景，光标与拖动位图都不会进入玻璃。
    /// </remarks>

    private ID3D11Texture2D? _lumTex;
    private ID3D11RenderTargetView? _lumRtv;
    private ID3D11Texture2D? _lumStaging;
    private IntPtr _lastScreenTexture;
    private int _screenTexWidth;
    private int _screenTexHeight;

    private Rectangle _rect;
    // 玻璃矩形相对宿主窗口矩形的偏移/尺寸差（在同一 UI 快照里成对计算，避免拿错时刻的宿主位置）。
    // 帧循环每轮据此直接把玻璃窗口贴到宿主当前位置，宿主拖动时不再等下一次 UI 巡检。
    private int _hostRelX;
    private int _hostRelY;
    private int _hostRelW;
    private int _hostRelH;
    private bool _hasHostRel;
    private BackdropStyle _params;
    private GlassLayer[] _bands = Array.Empty<GlassLayer>();
    private bool _dirty = true;
    private int _bandOverflowLogged;
    private volatile bool _stop;
    // 玻璃窗口期望的可见性（随主界面/玻璃带显隐）与实际已提交的 Win32 可见状态。
    private volatile bool _visible = true;
    private volatile bool _winShown = true;

    // 参数版本与已上屏版本：Update 每次修改参数即自增；Present 成功后将「本帧所用版本」
    // 回写至 PresentedVersion，UI 线程据此将文字反色与同一帧上屏对齐（严格同帧）。
    private int _paramVersion;

    // 诊断：几何/参数变化次数、实际绘制次数与上屏次数。
    // 「玻璃长度不变」的现场只能依靠这三个数值区分是未重画，还是已绘制但未上屏。
    private int _statDirty;
    private int _statDraw;
    private int _statPresent;
    private int _redrawFromOwned;
    private int _springStat;
    // 指针移动产生的「无像素变化」帧：正常应全部跳过，若该计数与鼠标事件频率同阶，
    // 说明跳帧逻辑未生效，玻璃仍在按鼠标事件频率重新提交。
    private int _pointerOnlySkips;
    private readonly Stopwatch _statClock = Stopwatch.StartNew();
    private volatile int _presentedVersion;

    // 截图保持：持续 LG_DCOMP_HOLD 秒后解除捕获排除并冻结画面。
    // 冻结是为使系统截图能同时包含「玻璃与岛屿自身文字」；
    // 若不冻结，解除排除的瞬间 DD 会将岛屿抓入玻璃，产生重影。
    private readonly double _holdSeconds = ParseHoldSeconds();
    private readonly string _holdFlagPath = Environment.GetEnvironmentVariable("LG_DCOMP_HOLD_FLAG") ?? "";
    private volatile bool _hold;
    // 截图保持的另一种形态：解除排除后仅冻结背景纹理，几何与文字照常合成。
    // 如此长录像中岛屿宽度变化与文字均可实时跟随，不会出现冻结的玻璃宽于或窄于岛屿。
    private readonly bool _holdLiveRequested = Environment.GetEnvironmentVariable("LG_DCOMP_HOLD_LIVE") == "1";
    private bool _holdLive;
    private ID3D11Texture2D? _frozenScreen;
    private readonly Stopwatch _loopClock = Stopwatch.StartNew();

    private BackdropWindow(IntPtr hwnd, IntPtr below, DesktopDuplicationCapture capture,
        IDCompositionDevice dcomp, IDCompositionTarget target, IDCompositionVisual visual,
        IDXGIFactory2 factory, ID3D11Device device, ID3D11DeviceContext context,
        ID3D11VertexShader vs, ID3D11PixelShader psDown, ID3D11PixelShader psLum, ID3D11PixelShader psBlur, ID3D11PixelShader psBlurDense,
        ID3D11PixelShader psComposite,
        ID3D11PixelShader psShadow, ID3D11PixelShader psInner,
        ID3D11SamplerState sampler, ID3D11Buffer cbuffer, ID3D11Buffer bandBuffer,
        ID3D11ShaderResourceView bandSrv, ID3D11RasterizerState raster)
    {
        _hwnd = hwnd;
        _below = below;
        _capture = capture;
        _dcomp = dcomp;
        _target = target;
        _visual = visual;
        _factory = factory;
        _device = device;
        _context = context;
        _vs = vs;
        _psDown = psDown;
        _psLum = psLum;
        _psBlur = psBlur;
        _psBlurDense = psBlurDense;
        _psComposite = psComposite;
        _psShadow = psShadow;
        _psInner = psInner;
        _sampler = sampler;
        _cbuffer = cbuffer;
        _bandBuffer = bandBuffer;
        _bandSrv = bandSrv;
        _raster = raster;

        if (_belowLogged++ == 0)
        {
            Diagnostics.Log($"[INIT] 宿主 hwnd={below}");
        }
        // 重排监听必须由带消息循环的线程安装：钩子事件投递到安装线程的消息队列，
        // 帧循环每轮都会 PeekMessage 抽空队列，回调因此能被及时派发。
        // 只做可行性探测，不修改 DWM 任何状态：注入所需的权限是否拿得到，日志里留证据。

        _thread = new Thread(Loop) { IsBackground = true, Name = "LG-DComp" };
        _thread.Start();
    }

    /// <summary>创建窗口与设备。任一步骤失败均返回 false，由调用方记录原因并停止绘制。</summary>
    public static bool TryStart(IntPtr below, out BackdropWindow? window, out string error)
    {
        window = null;
        error = string.Empty;

        // 模糊内核自检：CI 里没有可比的画面，只能把模糊本身量化，见 BlurSelfTest。
        BlurSelfTest.RunIfRequested();

        var hostWindowRect = Rectangle.Empty;
        if (below != IntPtr.Zero && GetWindowRect(below, out var hostRectNative))
        {
            hostWindowRect = new Rectangle(hostRectNative.Left, hostRectNative.Top,
                hostRectNative.Right - hostRectNative.Left, hostRectNative.Bottom - hostRectNative.Top);
        }

        if (!DesktopDuplicationCapture.TryCreate(out var capture, out error, hostWindowRect) || capture == null)
        {
            return false;
        }

        var hwnd = IntPtr.Zero;
        ID3D11Buffer? bandBuffer = null;
        ID3D11ShaderResourceView? bandSrv = null;
        IDCompositionDevice? dcomp = null;
        IDCompositionTarget? target = null;
        IDCompositionVisual? visual = null;
        IDXGIFactory2? factory = null;
        try
        {
            var device = capture.Device;
            var context = capture.Context;
            factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);

            Diagnostics.Log("[INIT] 步骤：注册窗口类");
            var wndProc = new WndProcDelegate((h, m, w, l) =>
            {
                // 玻璃窗口只负责显示。命中测试一律视为透明，鼠标事件交给下层窗口；
                // 该窗口覆盖范围大于岛屿（含折射与投影余量），否则会挡住它所在的整条区域。
                if (m == WM_NCHITTEST)
                {
                    return HTTRANSPARENT;
                }

                return DefWindowProc(h, m, w, l);
            });
            GCHandle.Alloc(wndProc); // 类注册后由系统持有函数指针，这里只需保证不被回收
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = "LiquidGlassDcomp"
            };
            RegisterClassEx(ref wc);

            Diagnostics.Log("[INIT] 步骤：CreateWindowEx");
            // 置顶状态直接取宿主的当前值：若先按 TOPMOST 创建、之后再清掉该位，
            // 系统会把窗口重新插入所在层级的最前面，玻璃会在那段时间压住岛屿文字。
            var hostTopmost = (GetWindowLong(below, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
            var exStyle = WS_EX_NOREDIRECTIONBITMAP | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                          | (hostTopmost ? WS_EX_TOPMOST : 0);
            hwnd = CreateWindowEx(
                exStyle,
                "LiquidGlassDcomp", "Liquid Glass", WS_POPUP, 0, 0, 8, 8,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                error = "CreateWindowEx 失败，err=" + Marshal.GetLastWin32Error();
                bandSrv?.Dispose();
                bandBuffer?.Dispose();
                return false;
            }

            // 分层窗口的重定向表面为空（内容由 DirectComposition 提供），
            // 因此逐像素命中测试判定整窗透明，鼠标不再被本窗口截获。
            if (!SetLayeredWindowAttributes(hwnd, 0, 255, LWA_ALPHA))
            {
                Diagnostics.Log("[ERR] 分层属性 err=" + Marshal.GetLastWin32Error());
            }

            if (Environment.GetEnvironmentVariable("LG_DCOMP_NO_EXCLUDE") == "1")
            {
                // 仅用于 CI 截图验证：不排除自身，玻璃才会出现在截图中。
                // 代价为 DD 会抓取自身形成回授，静态画面下略微模糊，不可用于正式使用。
                Diagnostics.Log("[CAP] 排除已关闭");
            }
            else
            {
                if (!SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE))
                {
                    Diagnostics.Log("[CAP] 自身排除失败 err=" + Marshal.GetLastWin32Error());
                }
                else
                {
                    Diagnostics.Log("[CAP] 自身已排除");
                }
                // 宿主窗口同样必须排除：岛屿本身透明，仅绘制文字；若不排除，DD 会抓取
                // 这些文字，玻璃再将其模糊一遍贴回自身，形成「重影文字」。
                // 该工作此前由 MagnificationBackdropSource 负责；该源已移除，DComp 路径需自行处理。
                if (Environment.GetEnvironmentVariable("LG_NO_EXCLUDE") != "1")
                {
                    GetWindowRect(below, out var hostNative);
                    var hostRect = new Rectangle(hostNative.Left, hostNative.Top,
                        hostNative.Right - hostNative.Left, hostNative.Bottom - hostNative.Top);
                    // 设备初始化阶段玻璃窗口尚未绑定，这里仅做宿主自身的排除；
                    // 按层级扫描全部窗口的排除由帧循环每 0.5 秒复核。
                    var count = ExcludeProcessWindowsFromCapture(hostRect, IntPtr.Zero);
                    Diagnostics.Log($"[CAP] 排除 n={count} 宿主={below}");
                }
            }

            Diagnostics.Log("[INIT] 步骤：DCompositionCreateDevice");
            using (var dxgiDevice = device.QueryInterface<IDXGIDevice>())
            {
                dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
            }
            Diagnostics.Log("[INIT] 步骤：CreateTargetForHwnd");
            dcomp.CreateTargetForHwnd(hwnd, true, out target);
            Diagnostics.Log("[INIT] 步骤：CreateVisual");
            visual = dcomp.CreateVisual();
            target.SetRoot(visual);
            dcomp.Commit();

            Diagnostics.Log("[INIT] 步骤：编译着色器");
            var vs = CompileVs(device, BackdropShaders.Common, BackdropShaders.VertexEntry);
            var psDown = CompilePs(device, BackdropShaders.Common, BackdropShaders.DownEntry);
            var psLum = CompilePs(device, BackdropShaders.Common, BackdropShaders.LumEntry);
            var psBlur = CompilePs(device, BackdropShaders.Common, BackdropShaders.BlurEntry);
            var psBlurDense = CompilePs(device, BackdropShaders.Common, BackdropShaders.BlurDenseEntry);
            var psComposite = CompilePs(device, BackdropShaders.Common, BackdropShaders.CompositeEntry);
            var psShadow = CompilePs(device, BackdropShaders.Common, BackdropShaders.ShadowEntry);
            var psInner = CompilePs(device, BackdropShaders.Common, BackdropShaders.InnerEntry);

            Diagnostics.Log("[INIT] 步骤：采样器");
            var sampler = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunc = ComparisonFunction.Never,
                MaxLOD = float.MaxValue
            });

            Diagnostics.Log("[INIT] 步骤：常量缓冲");
            // 常量缓冲必须为 Dynamic + Write：每帧以 Map(WriteDiscard) 更新，
            // Default 用途的缓冲不可 Map，否则直接返回 E_INVALIDARG。
            var cbuffer = device.CreateBuffer(new BufferDescription(
                (uint)Marshal.SizeOf<CbParams>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic,
                CpuAccessFlags.Write, ResourceOptionFlags.None, 0));

            Diagnostics.Log("[INIT] 步骤：玻璃带缓冲");
            var bandStride = (uint)Marshal.SizeOf<BandData>();
            bandBuffer = device.CreateBuffer(new BufferDescription(
                bandStride * MaxBands, BindFlags.ShaderResource, ResourceUsage.Dynamic,
                CpuAccessFlags.Write, ResourceOptionFlags.BufferStructured, bandStride));
            bandSrv = device.CreateShaderResourceView(bandBuffer, new ShaderResourceViewDescription(
                ShaderResourceViewDimension.Buffer, Format.Unknown, 0, MaxBands, 0, 0,
                BufferExtendedShaderResourceViewFlags.None));

            Diagnostics.Log("[INIT] 步骤：光栅化状态");
            var raster = device.CreateRasterizerState(new RasterizerDescription
            {
                CullMode = CullMode.None,
                FillMode = FillMode.Solid,
                ScissorEnable = false
            });

            Diagnostics.Log("[INIT] 步骤：ShowWindow");
            // 先插到宿主下方再显示：CreateWindowEx 出来的窗口位于所属层级最前，
            // 若先显示后插入，首帧会以最前层级被合成一次，表现为启动瞬间盖住文字。
            if (below != IntPtr.Zero)
            {
                SetWindowPos(hwnd, below, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            }

            ShowWindow(hwnd, 8); // SW_SHOWNA：不激活

            window = new BackdropWindow(hwnd, below, capture, dcomp, target, visual, factory,
                device, context, vs, psDown, psLum, psBlur, psBlurDense, psComposite, psShadow, psInner,
                sampler, cbuffer, bandBuffer, bandSrv, raster);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            bandSrv?.Dispose();
            bandBuffer?.Dispose();
            visual?.Dispose();
            target?.Dispose();
            dcomp?.Dispose();
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
            capture.Dispose();
            return false;
        }
    }

    /// <summary>玻璃区域亮度采样（总体 + 水平 128 列），自适应预设据此计算材质、文字逐字反色。</summary>
    public event Action<LuminanceSample>? Luminance;

    /// <summary>UI 线程调用：更新位置与参数（物理像素）。</summary>
    /// <summary>已经通过 Present 上屏的参数版本（单调不减）。</summary>
    public int PresentedVersion => _presentedVersion;

    /// <summary>每次 Present 成功后于循环线程回调一次（参数版本号）。UI 线程据此立即放行文字反色。</summary>
    public event Action<int>? Presented;

    /// <summary>提交一次参数并返回本次提交的参数版本号（供 UI 线程执行同帧门控）。</summary>
    /// <summary>
    /// 内存紧张时调用：释放仅用于诊断与录制的缓存（不涉及交换链与半分辨率中间纹理，
    /// 那些是每帧必须的）。返回是否真的释放了东西。
    /// </summary>
    public bool TrimCaches()
    {
        var trimmed = false;
        lock (_gate)
        {
            if (_recordMeta.Count > 0)
            {
                _recordMeta.Clear();
                trimmed = true;
            }

            if (_frozenScreen != null && !_holdLive)
            {
                _frozenScreen.Dispose();
                _frozenScreen = null;
                trimmed = true;
            }
        }

        return trimmed;
    }

    public int Update(Rectangle rectPx, IReadOnlyList<GlassLayer> bands, BackdropStyle parameters,
        Rectangle hostRect = default)
    {
        if (_paramsLogged++ == 0)
        {
            Diagnostics.Log($"[DRAW] 参数 r={parameters.CornerRadius:F1} 折射高={parameters.RefractionHeight:F1} 折射量={parameters.RefractionAmount:F1} 模糊={parameters.BlurRadius:F1} 饱和={parameters.Saturation:F2} 亮度={parameters.Brightness:F2} 对比={parameters.Contrast:F2} surface={parameters.SurfaceOpacity:F2} 边光={parameters.HighlightOpacity:F2} 色散={parameters.ChromaticAberration} 深度={parameters.DepthEffect} surface不透明={parameters.SurfaceOpacity:F2}");
        }

        int version;
        lock (_gate)
        {
            var wasHidden = !_visible;
            _visible = true;
            var capped = bands.Count > MaxBands ? bands.Take(MaxBands).ToArray() : bands.ToArray();
            if (bands.Count > MaxBands && _bandOverflowLogged != bands.Count)
            {
                _bandOverflowLogged = bands.Count;
                Diagnostics.Log($"[DRAW] 玻璃带数量 {bands.Count} 超过上限 {MaxBands}，仅绘制前 {MaxBands} 条");
            }
            var bandsChanged = capped.Length != _bands.Length;
            if (!bandsChanged)
            {
                for (var i = 0; i < capped.Length; i++)
                {
                    if (capped[i] != _bands[i]) { bandsChanged = true; break; }
                }
            }

            if (hostRect.Width > 0 && hostRect.Height > 0)
            {
                _hostRelX = rectPx.X - hostRect.X;
                _hostRelY = rectPx.Y - hostRect.Y;
                _hostRelW = rectPx.Width - hostRect.Width;
                _hostRelH = rectPx.Height - hostRect.Height;
                _hasHostRel = true;
            }
            else
            {
                _hasHostRel = false;
            }

            if (rectPx != _rect || parameters != _params || bandsChanged || wasHidden)
            {
                _rect = rectPx;
                _params = parameters;
                _bands = capped;
                _dirty = true;
                _shadowDirty = true;
                _paramVersion++;
            }

            version = _paramVersion;
        }

        _wake.Set();
        return version;
    }

    /// <summary>主界面没有任何可见的玻璃行或主界面已隐藏：清空玻璃带并立即隐藏玻璃窗口。</summary>
    public void Hide()
    {
        SetVisible(false);
    }

    /// <summary>玻璃窗口用于 E2E 判定的实际 Win32 可见状态。</summary>
    public bool ProbeWindowVisible => _hwnd != IntPtr.Zero && IsWindowVisible(_hwnd);

    /// <summary>当前已提交给帧循环的玻璃带数量（E2E 验证隐藏某一行后旧带已移出渲染端）。</summary>
    public int ProbeBandCount
    {
        get { lock (_gate) { return _bands.Length; } }
    }

    /// <summary>
    /// 同步玻璃窗口的可见状态。隐藏时立即 SW_HIDE（不等下一次抓帧或合成节拍），
    /// 彻底避免文字已隐藏而玻璃残留；恢复时先标记重画，由帧循环画完并 Present 新帧后再显示窗口，
    /// 防止一上屏就是交换链里的旧帧或黑缓冲。
    /// </summary>
    public void SetVisible(bool visible)
    {
        bool changed;
        lock (_gate)
        {
            changed = _visible != visible;
            _visible = visible;
            if (!visible)
            {
                _bands = Array.Empty<GlassLayer>();
                _dirty = true;
                _shadowDirty = true;
            }
            else if (changed)
            {
                _dirty = true;
                _shadowDirty = true;
            }
        }

        if (!visible)
        {
            if (_winShown && _hwnd != IntPtr.Zero)
            {
                ShowWindow(_hwnd, SW_HIDE);
                _winShown = false;
            }

            if (changed)
            {
                Diagnostics.Log("[DRAW] 主界面隐藏：玻璃窗口已同步隐藏");
            }

            return;
        }

        if (changed)
        {
            Diagnostics.Log("[DRAW] 主界面恢复可见：重画后恢复玻璃窗口");
        }

        _wake.Set();
    }

    /// <summary>等待下一次合成器节拍；签名取自 dcomp.h：DWORD DCompositionWaitForCompositorClock(UINT, const HANDLE*, DWORD)。</summary>
    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern uint DCompositionWaitForCompositorClock(uint count, IntPtr handles, uint timeoutInMs);

    /// <summary>
    /// 等到下一次合成器节拍。返回 false 表示本机不支持或调用失败，调用方须退回睡眠配速。
    /// 该 API 属于「不注入 DWM 就能拿到合成时钟」的唯一公开入口。
    /// </summary>
    private bool AnchorToComposition(uint timeoutMs)
    {
        if (!_clockAlign || !_clockAlignOk)
        {
            return false;
        }

        try
        {
            DCompositionWaitForCompositorClock(1u, IntPtr.Zero, timeoutMs);
            return true;
        }
        catch (EntryPointNotFoundException)
        {
            _clockAlignOk = false;
            Diagnostics.Log("[DRAW] 无合成时钟，睡眠配速");
            return false;
        }
        catch (DllNotFoundException)
        {
            _clockAlignOk = false;
            Diagnostics.Log("[DRAW] 无 dcomp.dll，睡眠配速");
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static readonly bool ProbeSplit =
        Environment.GetEnvironmentVariable("LG_PROBE_SPLIT") == "1";

    private static int HandleCount()
    {
        try
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            return p.HandleCount;
        }
        catch
        {
            return -1;
        }
    }

    private void PumpMessages()
    {
        var guard = 0;
        while (guard++ < 64 && PeekMessage(out var msg, IntPtr.Zero, 0, 0, 1))
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private DateTime _lastTargetProbe;

    private void Loop()
    {
        var sincePresent = Stopwatch.StartNew();
        // 在本线程安装重排监听：事件进入本线程队列，由下面的 PumpMessages 派发。
        InstallReorderHook();
        StartZOrderWatchdog();
        var memEvery = int.TryParse(Environment.GetEnvironmentVariable("LG_MEM_LOG_EVERY"), out var me) && me > 0 ? me : 600;
        var loopTick = 0;
        while (!_stop)
        {
            // 该线程自行创建窗口却从不处理消息队列：窗口将被系统判定为「无响应」，
            // 发往该窗口的消息（DWM、输入、会话变更）在队列中持续累积，DWM 亦可能因此停止更新该窗口。
            // 每轮把队列抽空，代价是几次 PeekMessage。
            PumpMessages();

            // 每 250ms 把宿主主窗口的当前位置告诉抓屏源：窗口被拖到另一块显示器时切换输出。
            if ((DateTime.UtcNow - _lastTargetProbe).TotalMilliseconds >= 250)
            {
                _lastTargetProbe = DateTime.UtcNow;
                if (_below != IntPtr.Zero && GetWindowRect(_below, out var targetNative))
                {
                    _capture.UpdateTarget(new Rectangle(targetNative.Left, targetNative.Top,
                        targetNative.Right - targetNative.Left, targetNative.Bottom - targetNative.Top));
                }
            }

            // 上一轮提交的亮度回读在此非阻塞取回并发布；与是否抓到新帧无关，
            // 保证玻璃展示新背景后的下一轮循环就能把亮度送给 UI 线程换字色。
            TryDrainLuminanceAndPublish();

            _iterations++;
            if (++loopTick >= memEvery)
            {
                loopTick = 0;
                try
                {
                    using var proc = System.Diagnostics.Process.GetCurrentProcess();
                    proc.Refresh();
                    var ws = proc.WorkingSet64 / 1048576;
                    var priv = proc.PrivateMemorySize64 / 1048576;
                    var gc = GC.GetTotalMemory(false) / 1048576;
                    var handles = proc.HandleCount;
                    var gdi = GetGuiResources(proc.Handle, 0);
                    var user = GetGuiResources(proc.Handle, 1);
                    Diagnostics.Log($"[MEM] 进程={ws}MB 私有={priv}MB 托管={gc}MB 句柄={handles} " +
                                    $"GDI={gdi} USER={user} 交换链={_swapWidth}×{_swapHeight} " +
                                    $"玻璃={_rect.Width}×{_rect.Height} resize={_resizeCount} SRV新建={_srvCreated} " +
                                    $"帧={_frameCount} 迭代={_iterations} 抓帧={_acquires} " +
                                    $"z序重插={_zOrderFixCalls} 跨带跳过={_zOrderBandSkips} " +
                                    $"band尝试={_bandAttempts} band跳过={_bandSkips}");
                }
                catch { }
            }
            // 触发方式二：标志文件。CI 需要把「解除捕获排除」和某个时刻（如波纹刚开始）对齐，
            // 按进程启动计时永远抢不到——那一刻往往在启动后 1~2 秒。文件出现即进入保持。
            var holdByFlag = _holdFlagPath.Length > 0 && File.Exists(_holdFlagPath);
            if (!_hold && ((_holdSeconds > 0 && _loopClock.Elapsed.TotalSeconds >= _holdSeconds) || holdByFlag))
            {
                _hold = true;
                var frozen = false;
                if (_holdLiveRequested)
                {
                    // 关键顺序：先在「宿主仍被排除」的状态下抓取该帧作为冻结背景，
                    // 此时背景中不含岛屿自身文字；随后解除排除，玻璃才会进入截图。
                    // 顺序颠倒会将岛屿文字冻结进玻璃背景，与真实文字叠加形成重影。
                    if (_capture.TryAcquire(out var bgTex, out _, 8) && bgTex != null)
                    {
                        try
                        {
                            var d = bgTex.Description;
                            _frozenScreen?.Dispose();
                            _frozenScreen = _device.CreateTexture2D(new Texture2DDescription
                            {
                                Width = d.Width,
                                Height = d.Height,
                                MipLevels = 1,
                                ArraySize = 1,
                                Format = d.Format,
                                SampleDescription = new SampleDescription(1, 0),
                                Usage = ResourceUsage.Default,
                                BindFlags = BindFlags.ShaderResource,
                            });
                            _context.CopyResource(_frozenScreen, bgTex);
                            frozen = true;
                        }
                        finally { _capture.Release(); bgTex.Dispose(); }
                    }
                }

                var released = ReleaseCaptureExclusion();
                Diagnostics.Log($"[CAP] 保持：解除 n={released} 冻结 {_holdSeconds:F0}s");

                // 解除排除后单独抓取一帧整屏：DD 取得的是合成后的桌面，
                // 岛屿文字（另一窗口）与玻璃均出现在该帧中，即用户实际所见画面。
                Thread.Sleep(250);
                if (_capture.TryAcquire(out var holdTex, out _, 8) && holdTex != null)
                {
                    try { DumpRawScreen(holdTex, "liquidglass-dcomp-live.png"); }
                    finally { _capture.Release(); holdTex.Dispose(); }
                }

                if (frozen && _frozenScreen != null)
                {
                    _screenSrv?.Dispose();
                    _screenSrv = _device.CreateShaderResourceView(_frozenScreen);
                    _lastScreenTexture = _frozenScreen.NativePointer;
                    _screenTexWidth = (int)_frozenScreen.Description.Width;
                    _screenTexHeight = (int)_frozenScreen.Description.Height;
                    _holdLive = true;
                    _dirty = true;
                    Diagnostics.Log("[CAP] 保持合成：背景冻结");
                }
            }

            // 保持阶段不再抓帧、不再提交：屏幕上保留最后一帧玻璃，截图即可拍到「玻璃与文字」。
            // 保持合成模式除外——该模式仅停止抓屏，仍按最新几何上屏。
            if (_hold && !_holdLive) { Thread.Sleep(20); continue; }

            Rectangle rect;
            BackdropStyle p;
            GlassLayer[] bands;
            bool dirty;
            bool visible;
            int version;
            int hostRelX, hostRelY, hostRelW, hostRelH;
            bool hasHostRel;
            lock (_gate)
            {
                rect = _rect;
                p = _params;
                bands = _bands;
                dirty = _dirty;
                visible = _visible;
                _dirty = false;
                version = _paramVersion;
                hostRelX = _hostRelX;
                hostRelY = _hostRelY;
                hostRelW = _hostRelW;
                hostRelH = _hostRelH;
                hasHostRel = _hasHostRel;
            }

            // 宿主窗口移动时帧循环直接跟随：宿主文本窗口由 Avalonia 移动后，玻璃窗口若只等
            // UI 巡检（非自适应预设 250ms）才更新位置，中间会明显与文字错位。
            if (hasHostRel && _below != IntPtr.Zero && GetWindowRect(_below, out var hostNowNative))
            {
                var hostNow = new Rectangle(hostNowNative.Left, hostNowNative.Top,
                    hostNowNative.Right - hostNowNative.Left, hostNowNative.Bottom - hostNowNative.Top);
                if (hostNow.Width > 0 && hostNow.Height > 0)
                {
                    var followed = new Rectangle(
                        hostNow.X + hostRelX, hostNow.Y + hostRelY,
                        hostNow.Width + hostRelW, hostNow.Height + hostRelH);
                    if (followed != rect)
                    {
                        rect = followed;
                        // 位置变了就必须重画/上屏，不能因本轮无新桌面帧或指针帧跳过。
                        dirty = true;
                    }
                }
            }

            // 帧循环自身也校验原生宿主窗口显隐（Window.Hide / 最小化 / 窗口销毁），
            // 不依赖 UI 线程定时器频率，几十毫秒内即可把玻璃收起。
            if (_below != IntPtr.Zero && (!IsWindow(_below) || !IsWindowVisible(_below) || IsIconic(_below)))
            {
                visible = false;
            }

            if (!visible || bands.Length == 0)
            {
                if (_winShown && _hwnd != IntPtr.Zero)
                {
                    ShowWindow(_hwnd, SW_HIDE);
                    _winShown = false;
                    Diagnostics.Log($"[DRAW] 帧循环隐藏玻璃窗口 visible={visible} 带={bands.Length}");
                }

                // 隐藏期间保留重画标记，恢复时必定画一帧有效画面再上屏。
                lock (_gate) { _dirty = true; }
                Thread.Sleep(20);
                continue;
            }

            if (dirty)
            {
                _statDirty++;
                // 玻璃带宽度的变化只有到了帧循环这里才算数：
                // 弹簧示例若没反应，这行能区分「因子没变」与「变了但没上屏」。
                if (bands.Length > 0 && _springStat++ % 20 == 0)
                {
                    Diagnostics.Log($"[SPRING] 带宽={bands[0].Rect.Width} 脏={_statDirty}");
                }
            }

            try
            {
                if (rect.Width < 8 || rect.Height < 8)
                {
                    Thread.Sleep(16);
                    continue;
                }

                if (_swapChain == null || rect.Width != _swapWidth || rect.Height != _swapHeight)
                {
                    // 课前/课后倒计时中的进度条会逐帧改变岛屿宽度；若按真实尺寸创建交换链，
                    // 则每帧重建交换链与 6 张纹理（GPU 内存暴涨并导致 ClassIsland 被终止的原因之一）。
                    // 交换链按 64px 步进取整，仅在跨档时重建，多余区域清为全透明。
                    var surf = new Rectangle(rect.X, rect.Y, RoundUpTo(rect.Width, 64), RoundUpTo(rect.Height, 64));
                    if (_swapChain != null)
                    {
                        // 仅增不减：倒计时进度条属「单调变窄」场景，若按真实尺寸重新分配，
                        // 每跨过一个 64px 台阶即重建一次交换链、9 张纹理与视觉内容（GPU 侧解引用
                        // 需等待 DWM 下一拍才真正释放）。变窄的余量本已清为全透明，保留不产生额外开销。
                        // 仅当需求尺寸降至当前一半以下时才缩回，避免长期占用过大的后缓冲。
                        if (surf.Width < _swapWidth / 2 || surf.Height < _swapHeight / 2)
                        {
                            surf = new Rectangle(rect.X, rect.Y,
                                Math.Min(_swapWidth, surf.Width), Math.Min(_swapHeight, surf.Height));
                        }
                        else
                        {
                            surf = new Rectangle(rect.X, rect.Y,
                                Math.Max(_swapWidth, surf.Width), Math.Max(_swapHeight, surf.Height));
                        }
                    }

                    if (_swapChain == null || surf.Width != _swapWidth || surf.Height != _swapHeight)
                    {
                        Diagnostics.Log($"[DRAW] resize {surf.Width}×{surf.Height} 玻璃 {rect.Width}×{rect.Height}");
                        Resize(surf);
                    }
                }

                // 置顶状态必须与宿主窗口一致：玻璃若单方面设为 TOPMOST，将持续浮于岛屿之上，
                // 表现为「文字被自身模糊后的副本覆盖」。宿主是否置顶由 ClassIsland 决定。
                // 每帧先同步再绘制：UIA 置顶多发生在两帧之间，不同步就会出现文本已升、玻璃未升。
                SyncTopmost();

                // 逐帧复核：玻璃自身、宿主或本进程任一窗口一旦丢了排除，立刻当场补上并丢弃本帧，
                // 不等 EnsureCaptureExclusion 的周期扫描（丢失到补上之间抓到的那一帧就是「玻璃截到自己」）。
                // GetWindowDisplayAffinity 只是一次 API 调用，逐帧做代价可忽略。
                if (!_hold)
                {
                    var lost = false;
                    if (_hwnd != IntPtr.Zero && !IsExcluded(_hwnd))
                    {
                        SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);
                        lost = true;
                    }

                    if (_below != IntPtr.Zero && !IsExcluded(_below))
                    {
                        SetWindowDisplayAffinity(_below, WDA_EXCLUDEFROMCAPTURE);
                        lost = true;
                    }

                    if (lost)
                    {
                        _exclusionReady = IsExcluded(_hwnd) && (_below == IntPtr.Zero || IsExcluded(_below));
                        if (_excludeRelogged++ < 8)
                        {
                            Diagnostics.Log("[CAP] 排除丢失，当场补并丢帧");
                        }

                        // 保留上一帧：排除丢失只补排除并跳过本轮，玻璃不清空，避免凭空消失。
                        continue;
                    }
                }

                _exclusionReady |= EnsureCaptureExclusion();

                if (!_exclusionReady)
                {
                    // 排除未就绪时同样保留上一帧（不抓不画），而非清空提交——玻璃应保持上一帧画面。
                    Thread.Sleep(4);
                    continue;
                }

                // 本进程其它窗口（提醒、遮罩、文字窗、下拉框 Popup 等）在周期扫描里被补排除时，手上这一帧
                // 可能刚抓到它：丢弃随后两帧，等桌面复制给出补排除之后的画面再出图。
                // 丢帧 = 这一轮不抓不画、直接跳过，交换链保留上一帧画面；绝不能清空提交，
                // 否则下拉框展开这类补排除会让玻璃凭空消失一两帧（闪），而正确行为只是画面停顿一下。
                if (_dropAfterReapply > 0)
                {
                    _dropAfterReapply--;
                    continue;
                }

                // 捕获排除生效前抓到的第一帧里仍带着玻璃自身（DWM 尚未重新合成），
                // 直接采样会把玻璃自己的边缘折射进玻璃，表现为启动瞬间的自折射。
                // 因此排除生效前不出图，生效后再丢弃一帧，确保第一帧采样已不含自身。
                if (!_exclusionReady)
                {
                    // 抓帧会立即拿到含自身的画面，这里既不抓也不画，短暂让出 CPU。
                    Thread.Sleep(8);
                }

                if (_winX != rect.X || _winY != rect.Y || _winW != _swapWidth || _winH != _swapHeight)
                {
                    _winX = rect.X;
                    _winY = rect.Y;
                    _winW = _swapWidth;
                    _winH = _swapHeight;
                    SetWindowPos(_hwnd, _below, rect.X, rect.Y, _swapWidth, _swapHeight,
                        SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                }

                // 三角诊断（LG_TRI_REC）：与正常绘制交替，临时解除玻璃与宿主的捕获排除，
                // 让桌面复制拍到「真实屏幕」（含玻璃、文本、移动方块），抓完立即恢复。
                // 抓到的帧只写盘、绝不用于 Draw，因此不会形成自捕获反馈。
                // 本轮跳过重画，玻璃保留上一帧；下一轮正常抓排除帧继续绘制。
                if (_triDir != null && _exclusionReady && (_triTick++ & 1) == 1)
                {
                    CaptureTriFrame();
                    continue;
                }

                // 节拍锚定：先等合成拍，再抓帧、绘制、提交。
                // 这样每一轮的工作都从拍点开始，提交必然落在本拍之后的同一个区间内；
                // 若让帧循环盲跑，抓帧可能落在区间末尾，绘制一慢就跨过下一拍，整帧被推迟一个周期。
                var tickAt = _latClock.Elapsed.TotalMilliseconds;
                var clockAnchored = AnchorToComposition(16);
                if (clockAnchored)
                {
                    tickAt = _latClock.Elapsed.TotalMilliseconds;
                }

                var iterStart = _latClock.Elapsed.TotalMilliseconds;
                var probe = ProbeSplit;
                var hStart = probe ? HandleCount() : 0;
                var gotFrame = false;
                var presented = false;
                // 锚定成功时只留 6ms 余量：桌面复制的帧在合成拍点之后才发布，
                // 用 0 超时会整拍取不到帧、把刷新率砍半；6ms 足够覆盖发布延迟，
                // 同时给绘制与提交留下大半个周期。未锚定（不支持该 API）时保留 8ms 阻塞抓帧。
                var acquireTimeout = clockAnchored ? 6 : 8;
                // 拖动外部窗口期间冻结背景，避免拖动位图（含鼠标光标）进入玻璃。
                // 抓屏停滞看门狗：desktop duplication 掉线后若一直只返回 WAIT_TIMEOUT，
                // 同样永远等不到新帧（玻璃卡在最后一帧背景）。长时间零新帧就主动重建一次。
                if (_exclusionReady && !_holdLive && _lastAcquireOk != default
                    && (DateTime.UtcNow - _lastAcquireOk).TotalSeconds >= 15
                    && (DateTime.UtcNow - _lastStallRebuild).TotalSeconds >= 60)
                {
                    _lastStallRebuild = DateTime.UtcNow;
                    Diagnostics.Log($"[CAP] 抓屏停滞 {(DateTime.UtcNow - _lastAcquireOk).TotalSeconds:F0}s，重建抓屏");
                    _capture.Rebuild();
                    _lastAcquireOk = DateTime.UtcNow;
                }

                var tAcquire = _latClock.Elapsed.TotalMilliseconds;
                if (_exclusionReady && !_holdLive && _capture.TryAcquire(out var tex, out var frameInfo, acquireTimeout) && tex != null)
                {
                    // 指针在桌面任意位置移动都会让桌面复制给出新帧，但画面像素并未变化
                    // （AccumulatedFrames 为 0，只有指针位置更新）。这类帧若照常重画并提交，
                    // 玻璃就会以鼠标事件频率反复重新呈现，合成器始终拿不到稳定缓冲，
                    // 岛屿区域表现为「鼠标一动就闪」。像素没有变化时只保留已上屏的画面，
                    // 仅在几何或参数变化（dirty）时才用该帧重画一次。
                    var pointerOnly = frameInfo.AccumulatedFrames == 0;
                    if (pointerOnly && !dirty && _frameCount > 0)
                    {
                        _pointerOnlySkips++;
                        _capture.Release();
                        tex.Dispose();
                    }
                    else
                    {
                        _acquires++;
                        _lastAcquireOk = DateTime.UtcNow;
                        try
                        {
                            BindScreenTexture(tex);
                            CopyScreenToOwned(tex);
                            if (Environment.GetEnvironmentVariable("LG_DCOMP_DUMP") == "2" && _rawDumped < 1)
                            {
                                DumpRawScreen(tex);
                                _rawDumped++;
                            }
                            // Draw 内部会用当前桌面副本提交亮度采样（每帧最多一笔，在途时不重复提交）。
                            Draw(rect, bands, p);
                            if (_record) TryRecordBackground(tex);
                            gotFrame = true;
                        }
                        finally
                        {
                            _capture.Release();
                            tex.Dispose();
                        }
                    }
                }

                // 测试钩子：到点强制重建一次桌面复制，验证「重建后首帧为黑帧」的丢弃逻辑。
                if (_testRebuildAt > 0 && !_testRebuilt
                    && (DateTime.UtcNow - _startedUtc).TotalSeconds >= _testRebuildAt)
                {
                    _testRebuilt = true;
                    Diagnostics.Log("[CAP] 测试：重建抓屏");
                    _capture.Rebuild();
                }

                var hAcq = probe ? HandleCount() : 0;
                // 仅在出现错误时输出该行：此前写作 _loopErrors < 3，正常情况下恒为 true，
                // 导致每轮循环（空闲时 100 次/秒以上）均向磁盘追加一行日志，渲染线程被占满。
                if (_loopErrors > 0 && _loopErrors < 3)
                {
                    Diagnostics.Log($"[DRAW] got={gotFrame} dirty={dirty}");
                }
                // 几何或参数一旦变化即重画上屏，不再等待 16ms：宽度变化时玻璃必须与布局同帧，
                // 此前的节流会使玻璃最多滞后一帧（表现为「玻璃比岛屿宽出一截」）。
                if (dirty && !gotFrame)
                {
                    // 几何或参数变了但这一轮没抓到新帧。旧实现直接用 _screenSrv 重画，
                    // 而该 SRV 指向上一轮已经 Release 的桌面复制表面：Release 之后表面归还给
                    // DWM，内容随时可能被改写，重画就会读到半旧或全黑的像素。
                    // 鼠标在岛屿上移动时几何逐帧变化，这条路径每帧都被走到，表现为持续闪黑。
                    // 改为在此处再抓一次帧；仍取不到则跳过本轮，保留上一帧画面。
                    if (_capture.TryAcquire(out var retryTex, out _, 8) && retryTex != null)
                    {
                        try
                        {
                            BindScreenTexture(retryTex);
                            CopyScreenToOwned(retryTex);
                            _lastAcquireOk = DateTime.UtcNow;
                            Draw(rect, bands, p);
                            _statDraw++;
                            gotFrame = true;
                        }
                        finally
                        {
                            _capture.Release();
                            retryTex.Dispose();
                        }
                    }
                    else if (CompositeSource != null)
                    {
                        // 桌面完全没有新帧（弹簧示例期间桌面静止时最常见）：
                        // 用私有副本重画。副本的内容不受 ReleaseFrame 影响，
                        // 玻璃形变因此不依赖桌面是否有人动过。
                        // 玻璃带移动/变宽后，同一背景在新区域的亮度可能不同；
                        // Draw 会在当前副本上重新提交采样，不必等下一次桌面更新。
                        Draw(rect, bands, p);
                        _statDraw++;
                        gotFrame = true;
                        _redrawFromOwned++;
                    }
                }

                // 亮度采样：本轮在 Present 之前提交并当场取回，把文字换色指令先于玻璃帧上屏送出，
                // 让文字与画面落在同一合成拍（Issue #5 第 3 条：此前先 Present 再等下一轮循环才取回，
                // 文字换色天生比画面晚一拍，观感就是画面被拖到文字换色那一刻）。
                // 取回超时则留给下一轮循环开头的 TryDrainLuminanceAndPublish，不影响本帧按时上屏。
                if (_settingsAdaptive && bands.Length > 0 && CompositeSource != null)
                {
                    SubmitLuminanceAndPublishNow(rect, bands, p);
                }

                // 未抓到帧就不提交：宁可让上一帧画面多留一拍，也不提交一张缺内容的帧。
                if (gotFrame)
                {
                    // 上屏前确认层级：玻璃必须紧贴宿主下方，否则这一帧就会盖住文字。
                    ForceZOrder();
                    if (_presentLogged++ < 1) Diagnostics.Log("[DRAW] present");
                    DumpBackBuffer(rect);
                    // 提交一律用 0 同步间隔：等待垂直同步会把这一帧推到下一个周期。
                    _swapChain!.Present(0, PresentFlags.None);
                    if (!_winShown && _visible)
                    {
                        // 新帧已提交到 DComp 交换链后再解除 SW_HIDE，避免窗口出现时闪出旧帧或黑帧。
                        ShowWindow(_hwnd, SW_SHOWNA);
                        _winShown = true;
                    }
                    _statPresent++;
                    _frameCount++;
                    presented = true;
                    // 本帧使用 version 对应的参数绘制；上屏后 UI 线程方可切换文字颜色。
                    if (version > _presentedVersion) _presentedVersion = version;
                    Presented?.Invoke(version);
                    if (_record && _recordBgPending) TryRecordGlass(rect);
                    DumpSpringFrames(rect, bands);
                    sincePresent.Restart();

                    // [LG-LAT] 桌面变化抵达至玻璃帧提交的实际耗时（不含 DWM 合成与扫描输出）。
                    var lat = _latClock.Elapsed.TotalMilliseconds - tAcquire;
                    _latSum += lat;
                    if (lat > _latMax) _latMax = lat;
                    // 相位：从合成拍点到提交的间隔。它贴近一个刷新周期就意味着这一帧正卡在拍点边缘，
                    // 下一帧稍有抖动就会跨拍、整帧推迟。比平均延迟更能反映卡顿风险。
                    if (clockAnchored)
                    {
                        var phase = _latClock.Elapsed.TotalMilliseconds - tickAt;
                        _phSum += phase;
                        if (phase > _phMax) _phMax = phase;
                    }

                    _presentCount++;
                    if (++_latCount >= 120)
                    {
                        Diagnostics.Log($"[LG-LAT] 抓帧→提交 平均 {_latSum / _latCount:F2}ms 最大 {_latMax:F2}ms " +
                                        $"拍后相位 平均 {_phSum / _latCount:F2}ms 最大 {_phMax:F2}ms " +
                                        $"GPU 平均 {(_gpuCount == 0 ? 0 : _gpuSum / _gpuCount):F2}ms 最大 {_gpuMax:F2}ms " +
                                        $"坏样本={_gpuInvalid} 帧数={_latCount}");

                        _phSum = 0;
                        _phMax = 0;
                        _gpuSum = 0;
                        _gpuMax = 0;
                        _gpuCount = 0;
                        _gpuInvalid = 0;
                        _latSum = 0; _latMax = 0; _latCount = 0;
                    }
                }

                if (_statClock.Elapsed.TotalSeconds >= 2)
                {
                    _statClock.Restart();
                    if (_statDirty > 0 || _pointerOnlySkips > 0)
                    {
                        Diagnostics.Log($"[DRAW] 2s内 脏={_statDirty} 重画={_statDraw} 上屏={_statPresent} " +
                                        $"抓帧={_acquires} 指针帧跳过={_pointerOnlySkips} 带={bands.Length} " +
                                        $"屏={(_screenSrv == null ? "无" : "有")} 副本重画={_redrawFromOwned}");
                    }

                    _statDirty = 0;
                    _statDraw = 0;
                    _statPresent = 0;
                    _pointerOnlySkips = 0;
                    _redrawFromOwned = 0;
                }

                var hPre = probe ? HandleCount() : 0;

                // 等合成器节拍，避免空转占满 CPU
                if (_frameLatencyHandle != IntPtr.Zero)
                {
                    WaitForSingleObject(_frameLatencyHandle, 8);
                }

                // 显式配速。不能再指望抓帧超时或交换链等待句柄来限流：
                // 桌面静止时 AcquireNextFrame 会立即返回，句柄始终处于 signaled 状态，
                // 结果为空转百万次/秒并占满 CPU（实测 600 轮耗时 0.5ms）。
                // 未上屏的一轮至少按 8ms 执行；已上屏的保留 4ms（约 250fps 上限）。
                if (!presented && !clockAnchored)
                {
                    var spentMs = _latClock.Elapsed.TotalMilliseconds - iterStart;
                    var minMs = gotFrame ? 4.0 : 8.0;
                    if (spentMs < minMs)
                    {
                        // 不可使用 _wake：Update() 每个 tick 均会 Set 该事件，使其始终处于 signaled，
                        // Wait 将直接返回，等同于未休眠（此为此前空转百万次/秒的直接原因）。
                        Thread.Sleep((int)Math.Floor(minMs - spentMs));
                    }
                }

                // 这一轮跑通了：连续错误计数清零，退避回到最短。
                if (_loopErrors > 0)
                {
                    _loopErrors = 0;
                    Diagnostics.Log("[DRAW] 帧循环恢复");
                }

                if (probe)
                {
                    var hEnd = HandleCount();
                    Diagnostics.Log($"[HB] 开始={hStart} 抓帧后={hAcq} 绘制后={hPre} 等帧后={hEnd} " +
                                    $"本轮增={hEnd - hStart} 迭代={_iterations} 抓帧={_acquires} 帧={_frameCount}");
                }
            }
            catch (Exception ex)
            {
                _loopErrors++;
                // 仅在前几次及之后每 500 次记录一行：异常可能每帧出现，不得占满磁盘。
                if (_loopErrors <= 3 || _loopErrors % 500 == 0)
                {
                    Diagnostics.Log($"[ERR] 帧循环 n={_loopErrors} " + ex.GetType().Name + " " + ex.Message);
                    if (_loopErrors <= 3)
                    {
                        Diagnostics.Log("[ERR] 位置 " + ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim());
                    }
                }

                // 曾经连续 3 次就让整个帧循环停掉，玻璃凭空消失。
                // 当前保持持续运行：锁屏、UAC、分辨率变更均会导致 Desktop Duplication 掉线，
                // 这类问题能自愈，不该用「消失」来收场。
                if (_loopErrors % 60 == 0)
                {
                    _capture.Rebuild();
                    Diagnostics.Log($"[ERR] 连续 {_loopErrors} 次，重建抓屏");
                }

                // 指数退避，封顶 1 秒：确属故障时不占用 CPU，恢复正常后立即继续。
                var backoff = Math.Min(1000, 50 * (1 << Math.Min(_loopErrors - 1, 4)));
                Thread.Sleep(backoff);
            }
        }
    }

    /// <summary>
    /// 调试用：把合成结果（交换链后缓冲）直接落成 PNG。
    /// 玻璃窗口被排除在系统捕获之外，普通截图无法拍到，必须自行取帧。
    /// 叠到中灰底上，免得透明区在查看器里看不出形状。
    /// </summary>
    private int _rawDumped;
    private int _dumpDims;
    private int _blurWidth;
    private int _blurHeight;

    /// <summary>调试：保存 DD 原始帧的整屏图像，用于区分「帧内已有残影」与「绘制错误」。</summary>
    /// <summary>录制用背景帧（DD 取得的是不含玻璃的桌面），与玻璃帧使用同一序号。</summary>
    private unsafe void TryRecordBackground(ID3D11Texture2D tex)
    {
        try
        {
            var now = Environment.TickCount64;
            if (_recordStartAt < 0) _recordStartAt = now;
            if (now - _recordStartAt < 2500) return;                    // 等界面稳定
            if (_recordMax > 0 && _recordIndex >= _recordMax) return;
            if (now - _recordLastAt < _recordInterval) return;

            var desc = tex.Description;
            using var staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = desc.Width,
                Height = desc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
                MiscFlags = ResourceOptionFlags.None
            });
            _context.CopyResource(staging, tex);
            var mapped = _context.Map(staging, 0, MapMode.Read);
            try
            {
                // 仅保留顶部条带（岛屿与滑动窗口所在区域）：整屏 1080p 的 JPEG 编码过慢，
                // 会使该演示的帧率降至 15fps 以下，反而不利于观察延迟。
                var rows = Math.Min((int)desc.Height, 400);
                using var bmp = new SkiaSharp.SKBitmap((int)desc.Width, rows,
                    SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
                var dst = (byte*)bmp.GetPixels().ToPointer();
                for (var y = 0; y < rows; y++)
                {
                    var src = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                    Buffer.MemoryCopy(src, dst + y * bmp.RowBytes, bmp.RowBytes, desc.Width * 4);
                }

                var dir = string.IsNullOrEmpty(_recordDir) ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : _recordDir;
                Directory.CreateDirectory(dir);
                using var image = SkiaSharp.SKImage.FromBitmap(bmp);
                using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 92);
                using var fs = File.Create(Path.Combine(dir, $"b_{_recordIndex:D4}.jpg"));
                data.SaveTo(fs);
            }
            finally
            {
                _context.Unmap(staging, 0);
            }

            _recordLastAt = now;
            _recordPendingIndex = _recordIndex;
            _recordBgPending = true;
            _recordFrameMeta = new int[] { _rect.X, _rect.Y, _rect.Width, _rect.Height };
            if (_recordIndex == 0)
            {
                Diagnostics.Log($"[REC] 开始录制 玻璃窗口=({_rect.X},{_rect.Y}) {_rect.Width}×{_rect.Height} 背景={desc.Width}×{desc.Height}");
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[REC] 背景帧失败：" + ex.Message);
            _record = false;
        }
    }

    private int[] _recordFrameMeta = Array.Empty<int>();
    private readonly List<int[]> _recordMeta = new();

    /// <summary>录制用玻璃帧（交换链本身），合成视频时叠加回背景帧。</summary>
    private unsafe void TryRecordGlass(Rectangle rect)
    {
        try
        {
            using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
            // 与 DumpBackBuffer 相同：staging 必须与交换链同尺寸，像素仅取玻璃 rect 区域。
            using var staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)Math.Max(1, _swapWidth),
                Height = (uint)Math.Max(1, _swapHeight),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
                MiscFlags = ResourceOptionFlags.None
            });
            _context.CopyResource(staging, backBuffer);
            var mapped = _context.Map(staging, 0, MapMode.Read);
            try
            {
                // 玻璃帧直接保存原始 BGRA（预乘 alpha）：编码 PNG 每帧需 20ms 以上，会拖低帧率；
                // 原始 2022×174 仅 1.4MB，可在离线阶段交由 Python 合成。
                var dir = string.IsNullOrEmpty(_recordDir) ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : _recordDir;
                Directory.CreateDirectory(dir);
                var rowBytes = rect.Width * 4;
                var buf = new byte[rowBytes * rect.Height];
                for (var y = 0; y < rect.Height; y++)
                {
                    var src = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                    System.Runtime.InteropServices.Marshal.Copy((IntPtr)src, buf, y * rowBytes, rowBytes);
                }
                File.WriteAllBytes(Path.Combine(dir, $"g_{_recordPendingIndex:D4}.bin"), buf);
            }
            finally
            {
                _context.Unmap(staging, 0);
            }

            _recordMeta.Add((int[])_recordFrameMeta.Clone());
            using (var fs = File.Create(Path.Combine(
                       string.IsNullOrEmpty(_recordDir) ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) : _recordDir,
                       "meta.csv")))
            using (var sw = new StreamWriter(fs))
            {
                foreach (var m in _recordMeta)
                {
                    sw.WriteLine($"{m[0]},{m[1]},{m[2]},{m[3]}");
                }
            }

            _recordBgPending = false;
            _recordIndex++;
            if (_recordIndex % 20 == 0) Diagnostics.Log($"[REC] 已录 {_recordIndex} 帧");
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[REC] 玻璃帧失败：" + ex.Message);
            _recordBgPending = false;
            _record = false;
        }
    }

    private unsafe void DumpRawScreen(ID3D11Texture2D tex, string fileName = "liquidglass-dcomp-raw.png")
    {
        try
        {
            var desc = tex.Description;
            using var staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = desc.Width,
                Height = desc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = desc.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
                MiscFlags = ResourceOptionFlags.None
            });
            _context.CopyResource(staging, tex);
            var mapped = _context.Map(staging, 0, MapMode.Read);
            try
            {
                // 仅保留顶部条带（岛屿与滑动窗口所在区域）：整屏 1080p 的 JPEG 编码过慢，
                // 会使该演示的帧率降至 15fps 以下，反而不利于观察延迟。
                var rows = Math.Min((int)desc.Height, 400);
                using var bmp = new SkiaSharp.SKBitmap((int)desc.Width, rows,
                    SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
                var dst = (byte*)bmp.GetPixels().ToPointer();
                for (var y = 0; y < rows; y++)
                {
                    var src = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                    Buffer.MemoryCopy(src, dst + y * bmp.RowBytes, bmp.RowBytes, desc.Width * 4);
                }

                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassIsland");
                Directory.CreateDirectory(dir);
                using var image = SkiaSharp.SKImage.FromBitmap(bmp);
                using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                using var fs = File.Create(Path.Combine(dir, fileName));
                data.SaveTo(fs);
                Diagnostics.Log($"[REC] 导出 {fileName}");
            }
            finally
            {
                _context.Unmap(staging, 0);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[REC] 导出失败 " + ex.Message);
        }
    }

    private readonly bool _dumpAlpha = Environment.GetEnvironmentVariable("LG_DCOMP_DUMP_ALPHA") == "1";

    // ── 录制：将「屏幕上实际可见的画面」逐帧保存（背景来自 DD，玻璃来自交换链），
    // 离线合成为视频。玻璃窗口本身被排除在捕获之外，仅靠录屏无法拍到。
    private bool _record = Environment.GetEnvironmentVariable("LG_RECORD") == "1";
    private readonly string _recordDir = Environment.GetEnvironmentVariable("LG_RECORD_DIR") ?? "";
    private readonly int _recordMax = int.TryParse(Environment.GetEnvironmentVariable("LG_RECORD_MAX"), out var rm) ? rm : 0;
    private readonly int _recordInterval = Math.Max(8,
        int.TryParse(Environment.GetEnvironmentVariable("LG_RECORD_INTERVAL"), out var ri) ? ri : 16);
    private int _recordIndex;
    private long _recordStartAt = -1;
    private long _recordLastAt;
    private bool _recordBgPending;
    private int _recordPendingIndex;

    private unsafe void DumpBackBuffer(Rectangle rect)    {
        var dumpMode = Environment.GetEnvironmentVariable("LG_DCOMP_DUMP");
        if (dumpMode is not ("1" or "2")) return;
        // 模式 2 多导出若干张（间隔 2s），用于捕捉「玻璃压在彩色背景上」的时刻。
        if (_dumped >= (dumpMode == "2" ? 8 : 3)) return;
        if (Environment.TickCount64 - _startedAt < 2500) return;
        if (Environment.TickCount64 - _lastDumpAt < 2000) return;

        try
        {
            using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
            // 交换链按 64px 步进分配，可能大于玻璃；staging 必须与交换链同尺寸，
            // 否则 CopyResource 尺寸不匹配将失败，导出结果为全透明图像。
            using var staging = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)Math.Max(1, _swapWidth),
                Height = (uint)Math.Max(1, _swapHeight),
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                CPUAccessFlags = CpuAccessFlags.Read,
                BindFlags = BindFlags.None,
                MiscFlags = ResourceOptionFlags.None
            });
            _context.CopyResource(staging, backBuffer);
            var mapped = _context.Map(staging, 0, MapMode.Read);
            try
            {
                using var bmp = new SkiaSharp.SKBitmap(rect.Width, rect.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
                var dst = (byte*)bmp.GetPixels().ToPointer();
                for (var y = 0; y < rect.Height; y++)
                {
                    var src = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                    var row = dst + y * bmp.RowBytes;
                    for (var x = 0; x < rect.Width; x++)
                    {
                        var b = src[x * 4 + 0];
                        var g = src[x * 4 + 1];
                        var r = src[x * 4 + 2];
                        var a = src[x * 4 + 3];
                        if (_dumpAlpha)
                        {
                            // 保留真实 alpha：离线叠加回桌面或壁纸，即可得到「正式语义」下的观感预览。
                            if (a > 0)
                            {
                                r = (byte)Math.Min(255, r * 255 / a);
                                g = (byte)Math.Min(255, g * 255 / a);
                                b = (byte)Math.Min(255, b * 255 / a);
                            }
                            row[x * 4 + 0] = b;
                            row[x * 4 + 1] = g;
                            row[x * 4 + 2] = r;
                            row[x * 4 + 3] = a;
                        }
                        else
                        {
                            // 预乘 alpha 叠到中灰，方便直接看形状与色散
                            row[x * 4 + 0] = (byte)Math.Min(255, b + (255 - a) * 0.5);
                            row[x * 4 + 1] = (byte)Math.Min(255, g + (255 - a) * 0.5);
                            row[x * 4 + 2] = (byte)Math.Min(255, r + (255 - a) * 0.5);
                            row[x * 4 + 3] = 255;
                        }
                    }
                }

                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClassIsland");
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"liquidglass-dcomp-{_dumped}.png");
                using var image = SkiaSharp.SKImage.FromBitmap(bmp);
                using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                using var fs = File.Create(file);
                data.SaveTo(fs);
                Diagnostics.Log($"[REC] 导出 {file}");
            }
            finally
            {
                _context.Unmap(staging, 0);
            }

            _dumped++;
            _lastDumpAt = Environment.TickCount64;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[REC] 导出失败 " + ex.GetType().Name + " " + ex.Message);
            _dumped = 3;
        }
    }

    // —— 弹簧示例的逐帧后台导出（仅 E2E）——
    // 桌面复制抓不到 DComp 玻璃，普通录屏因此看不到弹簧；这里直接读交换链后缓冲，
    // 得到的就是用户看到的那块玻璃。标志文件出现后开始导出，每秒约 30 帧，共 4 秒。
    private int _springFrame;
    private long _springFrameStart;
    private ID3D11Texture2D? _springStaging;

    private void DumpSpringFrames(Rectangle rect, GlassLayer[] bands)
    {
        var dir = Environment.GetEnvironmentVariable("LG_SPRING_FRAMES");
        if (string.IsNullOrWhiteSpace(dir) || bands.Length == 0) return;
        if (_springFrameStart == 0)
        {
            // 两种入口：目录里放 go 文件，或进程命令行带 --lg-spring-dump（E2E 录屏进程）。
            if (!File.Exists(Path.Combine(dir, "go")) &&
                !Environment.GetCommandLineArgs().Contains("--lg-spring-dump")) return;
            _springFrameStart = Environment.TickCount64;
            Diagnostics.Log("[SPRING] 后台逐帧导出开始");
        }

        if (Environment.TickCount64 - _springFrameStart > 4000 || _springFrame >= 120) return;

        try
        {
            Directory.CreateDirectory(dir);
            if (_springStaging == null || _springStaging.Description.Width != _swapWidth ||
                _springStaging.Description.Height != _swapHeight)
            {
                _springStaging?.Dispose();
                _springStaging = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)Math.Max(1, _swapWidth),
                    Height = (uint)Math.Max(1, _swapHeight),
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    CPUAccessFlags = CpuAccessFlags.Read,
                    BindFlags = BindFlags.None,
                });
            }

            using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
            _context.CopyResource(_springStaging, backBuffer);
            var mapped = _context.Map(_springStaging, 0, MapMode.Read);
            try
            {
                // 保留 alpha 的 PNG：离线叠到壁纸上即为用户所见。
                using var bmp = new SkiaSharp.SKBitmap(rect.Width, rect.Height,
                    SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
                unsafe
                {
                    var dst = (byte*)bmp.GetPixels().ToPointer();
                    for (var y = 0; y < rect.Height; y++)
                    {
                        var src = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                        var row = dst + y * bmp.RowBytes;
                        for (var x = 0; x < rect.Width; x++)
                        {
                            var a = src[x * 4 + 3];
                            row[x * 4 + 0] = src[x * 4 + 0];
                            row[x * 4 + 1] = src[x * 4 + 1];
                            row[x * 4 + 2] = src[x * 4 + 2];
                            row[x * 4 + 3] = a;
                        }
                    }
                }

                var file = Path.Combine(dir, $"f{_springFrame:000}.png");
                using var image = SkiaSharp.SKImage.FromBitmap(bmp);
                using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
                using var fs = File.Create(file);
                data.SaveTo(fs);
            }
            finally
            {
                _context.Unmap(_springStaging, 0);
            }

            if (_springFrame % 10 == 0)
            {
                Diagnostics.Log($"[SPRING] 帧 {_springFrame} 带宽={bands[0].Rect.Width}");
            }

            _springFrame++;
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[SPRING] 帧导出失败 " + ex.Message);
            _springFrameStart = 0;
            Environment.SetEnvironmentVariable("LG_SPRING_FRAMES", null);
        }
    }

    /// <summary>由宿主设置：当前预设是否启用亮度自适应。</summary>
    public bool SettingsAdaptive
    {
        get => _settingsAdaptive;
        set => _settingsAdaptive = value;
    }

    private bool _settingsAdaptive;
    private int _lumLogged;

    private static Rectangle OffsetRect(Rectangle r, int dx, int dy)
        => new(r.X + dx, r.Y + dy, r.Width, r.Height);

    // 采样失败的连续计数与上次记日志时刻：GPU 正忙等暂时性失败只跳过本次、保留上次亮度，
    // 不再关闭自适应（否则亮度停在最后值，天气图标/文字卡在白色），日志按秒节流避免刷屏。
    private int _lumFailStreak;
    private long _lastLumFailLogAt;

    private int _lumTexBands;
    private int _lumBandCount;
    private Rectangle[] _lumBandRects = Array.Empty<Rectangle>();
    private Rectangle[] _lumBandSampleRects = Array.Empty<Rectangle>();
    private int[] _lumBandIds = Array.Empty<int>();
    private System.Drawing.Point _lumRectOrigin;

    /// <summary>把当前桌面副本的各玻璃带区域分别降采样到 128×5，按带纵向排布后拷入暂存纹理。</summary>
    private unsafe void SampleRegionsOnce(List<Rectangle> regions, BackdropStyle p, ID3D11ShaderResourceView source)
    {
        if (regions.Count == 0) return;
        var outRect = _capture.OutputRect;
        var valid = new List<Rectangle>(regions.Count);
        foreach (var region in regions)
        {
            if (region.Width >= 2 && region.Height >= 2 && region.IntersectsWith(outRect))
            {
                valid.Add(region);
            }
        }

        if (valid.Count == 0) return;
        EnsureLuminanceTargets(valid.Count);

        _context.OMSetRenderTargets(_lumRtv!);
        _context.PSSetShader(_psLum);
        _context.PSSetShaderResource(0, source);
        for (var i = 0; i < valid.Count; i++)
        {
            SetConstants(valid[i], Array.Empty<GlassLayer>(), p, Vector2.Zero);
            _context.RSSetViewport(new Viewport(0, i * 5, LuminanceSample.ColumnCount, 5));
            _context.Draw(3, 0);
        }

        // 只把 128×(5×带数) 结果拷进 staging 就返回，读回放到下一次调用再取。
        // 直接 Map 会等 GPU 完成整条队列，而亮度采样频率提高到 70ms 之后，这个同步点
        // 恰好压在合成拍附近，把提交整体推后（实测平均拍后相位从 14ms 涨到 22ms）。
        _context.CopyResource(_lumStaging!, _lumTex);
        _lumPending = true;
    }

    private void EnsureLuminanceTargets(int bandCount)
    {
        if (_lumTex != null && _lumStaging != null && _lumTexBands >= bandCount)
        {
            return;
        }

        _lumRtv?.Dispose();
        _lumTex?.Dispose();
        _lumStaging?.Dispose();
        _lumTexBands = Math.Max(1, bandCount);
        var height = (uint)(_lumTexBands * 5);
        var desc = new Texture2DDescription
        {
            Width = LuminanceSample.ColumnCount,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };
        _lumTex = _device.CreateTexture2D(desc);
        _lumRtv = _device.CreateRenderTargetView(_lumTex);
        _lumStaging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = LuminanceSample.ColumnCount,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None,
            MiscFlags = ResourceOptionFlags.None
        });
    }

    private bool _lumPending;
    private long _lumPendingSince;
    private double _lumSurface;

    /// <summary>非阻塞地取出上一次采样结果；未就绪返回 null。GPU 还没算完时不得阻塞等待。</summary>
    /// <remarks>
    /// 每条玻璃带各自返回 128 个水平采样列：不同行宽度、位置、背后明暗互不污染，
    /// 同一行玻璃左亮右暗时，每个字符可按自身中心所在列独立决定黑字/白字。
    /// </remarks>
    private unsafe LuminanceSample? DrainLuminance()
    {
        if (!_lumPending || _lumStaging == null) return null;

        var mapped = _context.Map(_lumStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait);
        if (mapped.DataPointer == IntPtr.Zero) return null;

        try
        {
            const int cols = LuminanceSample.ColumnCount;
            const int rows = 5;
            var bandCount = Math.Max(1, _lumBandCount);
            var aggCols = new double[cols];
            double totalSum = 0;
            double totalArea = 0;
            var bands = new List<LuminanceBandSample>(bandCount);
            var baseRow = (byte*)mapped.DataPointer.ToPointer();
            for (var b = 0; b < bandCount; b++)
            {
                var colSum = new double[cols];
                double sum = 0;
                for (var y = 0; y < rows; y++)
                {
                    var row = baseRow + (b * rows + y) * mapped.RowPitch;
                    for (var x = 0; x < cols; x++)
                    {
                        var bb = row[x * 4 + 0] / 255.0;
                        var g = row[x * 4 + 1] / 255.0;
                        var r = row[x * 4 + 2] / 255.0;
                        var luma = 0.2126 * r + 0.7152 * g + 0.0722 * bb;
                        sum += luma;
                        if (x < colSum.Length) colSum[x] += luma;
                    }
                }

                var avg = sum / (rows * cols);
                var rawColumns = new double[cols];
                for (var x = 0; x < cols; x++)
                {
                    rawColumns[x] = colSum[x] / rows;
                }

                var rect = b < _lumBandRects.Length ? _lumBandRects[b] : new Rectangle(0, 0, 1, 1);
                var columns = rawColumns;
                if (b < _lumBandSampleRects.Length)
                {
                    var clipped = _lumBandSampleRects[b];
                    // PSLum 的 128 列分布在被裁切的可见区宽度上，而 UI 按完整玻璃带宽度映射；
                    // 重映射回完整带的 128 列，部分移出屏幕/输出矩形时文字才不会取错列。
                    columns = LuminanceColumnRemap.ToFullBand(rawColumns,
                        clipped.X, clipped.Width,
                        _lumRectOrigin.X + rect.X, rect.Width);
                }

                var bandId = b < _lumBandIds.Length ? _lumBandIds[b] : 0;
                bands.Add(new LuminanceBandSample(rect.X, rect.Y, rect.Width, rect.Height, avg, columns, bandId));
                var weight = Math.Max(1.0, (double)Math.Max(1, rect.Width) * Math.Max(1, rect.Height));
                totalSum += avg * weight;
                totalArea += weight;
                for (var x = 0; x < cols; x++)
                {
                    aggCols[x] += columns[x] * weight;
                }
            }

            _lumPending = false;
            if (totalArea <= 0)
            {
                return new LuminanceSample(0.5, new double[cols]);
            }

            var aggColumns = new double[cols];
            for (var x = 0; x < cols; x++)
            {
                aggColumns[x] = aggCols[x] / totalArea;
            }

            return new LuminanceSample(totalSum / totalArea, aggColumns, bands.ToArray());
        }
        finally
        {
            _context.Unmap(_lumStaging, 0);
        }
    }

    /// <summary>
    /// 提交一次亮度采样：用当前桌面副本渲染 5×5 降采样并拷入暂存纹理。
    /// 同一时刻只允许一笔在途；上一笔未取回时跳过本轮，等帧循环开头取回后再提交。
    /// </summary>
    private bool TrySubmitLuminance(Rectangle rect, GlassLayer[] bands, BackdropStyle p)
    {
        if (!_settingsAdaptive) return false;
        var source = CompositeSource;
        if (source == null) return false;
        if (_lumPending)
        {
            // 回读长时间未就绪时放弃这一次，避免流水线永久停住。
            if (Environment.TickCount64 - _lumPendingSince < 250) return false;
            _lumPending = false;
        }

        try
        {
            // 每条玻璃带独立采样：水平覆盖玻璃带完整宽度（文字可贴近左右边缘，不能只采中间 70%），
            // 垂直取中间 70%（避开折射边缘与边光）。多行各自采样，避免窄行/不同背景被并集平均污染。
            var sampleRegions = new List<Rectangle>(bands.Length);
            var sampleBandRects = new List<Rectangle>(bands.Length);
            var sampleClippedRects = new List<Rectangle>(bands.Length);
            var sampleBandIds = new List<int>(bands.Length);
            foreach (var band in bands)
            {
                var focus = OffsetRect(band.Rect, rect.X, rect.Y);
                // 弹簧过冲时玻璃带可能越出窗口矩形，采样区域必须收回窗口内，否则会读到窗口外的像素。
                var clipped = Rectangle.Intersect(Rectangle.Intersect(focus, rect), _capture.OutputRect);
                if (clipped.Width < 2 || clipped.Height < 2)
                {
                    continue;
                }

                focus = clipped;
                var fw = Math.Max(2, focus.Width);
                var fh = Math.Max(2, (int)Math.Round(focus.Height * 0.7));
                var sample = new Rectangle(
                    focus.X,
                    focus.Y + (focus.Height - fh) / 2,
                    fw, fh);
                sampleRegions.Add(sample);
                sampleBandRects.Add(band.Rect);
                sampleClippedRects.Add(sample);
                sampleBandIds.Add(band.BandId);
            }

            if (sampleRegions.Count == 0)
            {
                return false;
            }

            if (Environment.GetEnvironmentVariable("LG_DIAG") == "1" && _lumLogged < 40)
            {
                // 采样区域必须落在窗口矩形之内：这条日志用于 CI 断言，防止坐标口径再次错位。
                var first = sampleRegions[0];
                Diagnostics.Log($"[LUM] 区域=({first.X},{first.Y}) {first.Width}×{first.Height} " +
                                $"窗口=({rect.X},{rect.Y}) {rect.Width}×{rect.Height} 带={sampleRegions.Count}");
            }

            _lumBandRects = sampleBandRects.ToArray();
            _lumBandSampleRects = sampleClippedRects.ToArray();
            _lumBandIds = sampleBandIds.ToArray();
            _lumRectOrigin = rect.Location;
            _lumBandCount = sampleRegions.Count;
            _lumSurface = Math.Clamp((double)p.SurfaceOpacity, 0.0, 1.0);
            _lumPendingSince = Environment.TickCount64;
            SampleRegionsOnce(sampleRegions, p, source);
            return _lumPending;
        }
        catch (Exception ex)
        {
            // GPU 正忙等暂时性失败：跳过本次采样、保留上次亮度，下一拍再试。
            LogLuminanceFailure(ex);
            return false;
        }
    }

    /// <summary>
    /// 在 Present 之前提交一次亮度采样并短时轮询取回，取到即发布。
    /// 样本只是一次 5×5 降采样，GPU 上不到 1 毫秒；若 3 毫秒内仍未算完则放弃轮询，
    /// 由下一轮循环开头的 <see cref="TryDrainLuminanceAndPublish"/> 兜底取回，绝不阻塞画面提交。
    /// </summary>
    private void SubmitLuminanceAndPublishNow(Rectangle rect, GlassLayer[] bands, BackdropStyle p)
    {
        if (_lumPending)
        {
            // 上一笔仍在途：先非阻塞试取一次，取不到且未超时就等下一轮循环开头统一处理。
            if (Environment.TickCount64 - _lumPendingSince < 250)
            {
                LuminanceSample? pendingRaw;
                try
                {
                    pendingRaw = DrainLuminance();
                }
                catch (Exception ex)
                {
                    LogLuminanceFailure(ex);
                    return;
                }

                if (pendingRaw == null) return;
                PublishSample(pendingRaw);
            }
            else
            {
                _lumPending = false;
            }
        }

        if (!TrySubmitLuminance(rect, bands, p)) return;

        var sw = Stopwatch.StartNew();
        while (true)
        {
            LuminanceSample? raw;
            try
            {
                raw = DrainLuminance();
            }
            catch (Exception ex)
            {
                LogLuminanceFailure(ex);
                return;
            }

            if (raw != null)
            {
                PublishSample(raw);
                return;
            }

            if (sw.Elapsed.TotalMilliseconds >= 3.0) return;
            Thread.SpinWait(64);
        }
    }

    /// <summary>
    /// 非阻塞取回上一笔亮度采样并发布。每轮帧循环开头调用，不依赖是否抓到新桌面帧：
    /// 旧实现只在采样节拍（≥70ms）才取回上一笔结果，桌面静止时挂起的结果甚至要等到下一次画面变化才发布，
    /// 导致玻璃已经展示新背景而文字要等约 210ms 才反色。
    /// </summary>
    private void TryDrainLuminanceAndPublish()
    {
        if (!_settingsAdaptive)
        {
            _lumPending = false;
            return;
        }

        if (!_lumPending) return;

        LuminanceSample? raw;
        try
        {
            raw = DrainLuminance();
        }
        catch (Exception ex)
        {
            LogLuminanceFailure(ex);
            return;
        }

        if (raw == null) return;
        PublishSample(raw);
    }

    /// <summary>
    /// 把一次 128×5 降采样的原始亮度换算为玻璃表面等效亮度并发布。
    /// 不再做三点中位数：中位数要等满三个样本才对新值过半响应，等于再给文字换色加一拍延迟；
    /// 背景噪点已由文字取色的双阈值迟滞（0.60/0.42）和材质侧的 0.3s 平滑吸收。
    /// </summary>
    private void PublishSample(LuminanceSample raw)
    {
        // 着色器最后一步是 col = lerp(col, 1, Opacity)，玻璃表面会把背景整体向白色推。
        // 判定必须使用叠加表面之后的等效亮度；分段样本也逐列做同样换算。
        var columns = new double[raw.Columns.Length];
        for (var i = 0; i < columns.Length; i++)
        {
            columns[i] = raw.Columns[i] * (1.0 - _lumSurface) + _lumSurface;
        }

        var lum = raw.Average * (1.0 - _lumSurface) + _lumSurface;
        var bands = new LuminanceBandSample[raw.Bands.Length];
        for (var b = 0; b < bands.Length; b++)
        {
            var src = raw.Bands[b];
            var bandColumns = new double[src.Columns.Length];
            for (var i = 0; i < bandColumns.Length; i++)
            {
                bandColumns[i] = src.Columns[i] * (1.0 - _lumSurface) + _lumSurface;
            }

            var bandAvg = src.Average * (1.0 - _lumSurface) + _lumSurface;
            bands[b] = new LuminanceBandSample(src.X, src.Y, src.Width, src.Height, bandAvg, bandColumns, src.BandId);
        }

        PublishLuminance(new LuminanceSample(lum, columns, bands));
    }

    private void PublishLuminance(LuminanceSample sample)
    {
        if (Environment.GetEnvironmentVariable("LG_DIAG") == "1" && _lumLogged < 60)
        {
            var c = sample.Columns;
            var mid = c.Length / 2;
            Diagnostics.Log($"[LUM] {sample.Average:F3} 列={c.Length} 首={c[0]:F2} 中={c[mid]:F2} 末={c[^1]:F2} n={_lumLogged}");
        }
        _lumLogged++;
        _lumFailStreak = 0;
        Luminance?.Invoke(sample);
    }

    private void LogLuminanceFailure(Exception ex)
    {
        // 暂时性失败：跳过本次采样、保留上次亮度，下一拍再试。
        // 绝不因此永久关闭自适应——那会让亮度停在最后值，天气图标/文字卡在白色。
        _lumFailStreak++;
        var now = Environment.TickCount64;
        if (now - _lastLumFailLogAt >= 1000)
        {
            _lastLumFailLogAt = now;
            Diagnostics.Log($"[LUM] 采样失败，保留上次亮度（连续 {_lumFailStreak} 次）{ex.Message}");
        }
    }

    private readonly long _startedAt = Environment.TickCount64;

    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private readonly double _testRebuildAt = double.TryParse(
        Environment.GetEnvironmentVariable("LG_TEST_REBUILD_AT"), out var trb) ? trb : 0;
    private bool _testRebuilt;
    private long _lastDumpAt;
    private int _dumped;

    /// <summary>
    /// 把本进程所有可见顶层窗口都从屏幕捕获里排除。
    /// 仅排除宿主主窗口并不充分：ClassIsland 的文字可能绘制于另一顶层窗口，
    /// 此情况下 DD 仍会抓取文字，玻璃再模糊一遍贴回，形成「重影」。
    /// </summary>
    /// <summary>玻璃自身窗口句柄：E2E 取景时可将其保留在截图中（宿主仍排除，不会自抓重影）。</summary>
    private static IntPtr _keepCapturable;

    /// <summary>捕获排除是否已生效；未生效前不绘制，避免采样到玻璃自身。</summary>
    private bool _exclusionReady;



    /// <summary>
    /// 判断某窗口的顶层根窗口是否位于玻璃窗口之上。
    /// </summary>
    /// <remarks>
    /// 平铺窗口的 z 序是一条链，从玻璃窗口沿 <c>GW_HWNDPREV</c> 逐级向上，
    /// 命中目标窗口的根窗口即说明它位于玻璃之前；未命中则位于玻璃之后。
    /// 岛屿宿主、以及宿主上承载文字的子窗口都位于玻璃之前，因此会命中；
    /// 设置窗口、提醒窗口等普通窗口位于玻璃之后，不会被误排除。
    /// </remarks>
    /// <summary>
    /// 判定是否处在「拖动其它进程窗口」的过程中。
    /// </summary>
    /// <remarks>
    /// 桌面复制本身不含光标，但窗口拖动期间 Windows 会用一块临时位图承载被拖窗口与移动光标，
    /// 并把它合成进桌面画面，桌面复制抓到的就是这块已合成的位图；那块位图属于系统进程，
    /// 无法用 SetWindowDisplayAffinity 排除。这里改为在拖动期间停止刷新背景，
    /// 玻璃保留拖动前的画面，松手后立即恢复。
    /// 判定条件是左键按住、前台窗口不属于本进程、且该窗口的位置在两次采样间发生变化，
    /// 因此普通点击、拖动滚动条等不会触发冻结。
    /// </remarks>
    private static bool LeftButtonDown() => (GetAsyncKeyState(0x01) & 0x8000) != 0;

    private static bool IsForegroundForeign()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        GetWindowThreadProcessId(fg, out var pid);
        return pid != GetCurrentProcessId();
    }

    /// <summary>
    /// 判断光标是否被合成进这一帧。
    /// </summary>
    /// <remarks>
    /// 桌面复制本身不含光标，但拖动其它进程的窗口时，Windows 接管光标绘制并把光标一起并进
    /// 桌面画面，复制出来的帧里就带着光标。此判定只用来决定是否在背景采样时绕开光标所在的小块，
    /// 因此条件放宽到「左键按住且前台不是本进程」，不必精确到窗口是否已开始移动。
    /// </remarks>
    private static bool PointerInFrame()
    {
        if ((GetAsyncKeyState(0x01) & 0x8000) == 0) return false;
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        GetWindowThreadProcessId(fg, out var pid);
        return pid != GetCurrentProcessId();
    }

    private static bool IsAboveGlass(IntPtr hwnd, IntPtr glassHwnd)
    {
        if (glassHwnd == IntPtr.Zero || hwnd == IntPtr.Zero) return false;
        var root = GetAncestor(hwnd, 2 /* GA_ROOT */);
        if (root == IntPtr.Zero) root = hwnd;
        var cursor = GetWindow(glassHwnd, GW_HWNDPREV);
        for (var guard = 0; cursor != IntPtr.Zero && guard < 512; guard++)
        {
            if (cursor == root) return true;
            cursor = GetWindow(cursor, GW_HWNDPREV);
        }
        return false;
    }

    private static int ExcludeProcessWindowsFromCapture(Rectangle glassRect, IntPtr glassHwnd)
    {
        var pid = GetCurrentProcessId();
        var count = 0;
        // EnumWindows 仅枚举顶层窗口，而岛屿的绘制窗口通常为某顶层窗口的子窗口或孙窗口；
        // 仅扫描顶层将遗漏该窗口，导致 DD 将其抓入玻璃，形成「文字重影与自身底色被折射」。
        // 此处从桌面枚举全部后代窗口，仅选择「属于本进程、可见、且与玻璃窗口相交」的窗口：
        // 相交判断用于避免误排除设置窗口等无关窗口（这些窗口仍应出现在用户截图中）。
        EnumChildWindows(GetDesktopWindow(), (hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid || !IsWindowVisible(hwnd) || IsExcluded(hwnd)) return true;
            if (hwnd == _keepCapturable) return true;
            if (!GetWindowRect(hwnd, out var r)) return true;
            var w = r.Right - r.Left;
            var h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return true;
            // 判定依据是层级而非面积：位于玻璃之上的窗口不可能出现在「玻璃背后的桌面」里，
            // 一旦被 DD 抓进来就是错的，因此一律排除；位于玻璃之下的窗口，
            // 哪怕被玻璃完全覆盖（设置窗口、提醒窗口、对话框），也必须留在抓屏里，
            // 否则玻璃内会出现该窗口位置上的空洞。
            var other = new Rectangle(r.Left, r.Top, w, h);
            // 玻璃窗口尚未绑定（设备初始化阶段）时没有 z 序基准，退化为「完全落在宿主矩形内」，
            // 保证岛屿自身的文字在首帧就不会被抓进玻璃。
            var matched = glassHwnd != IntPtr.Zero
                ? IsAboveGlass(hwnd, glassHwnd)
                : other.X >= glassRect.X && other.Y >= glassRect.Y &&
                  other.Right <= glassRect.Right && other.Bottom <= glassRect.Bottom;
            if (!matched) return true;
            if (SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    /// <summary>
    /// 校验玻璃窗口是否紧贴在宿主窗口下方。
    /// 玻璃窗口被重新插入（切换 TOPMOST、宿主重建、系统重排）后会跑到更前面，
    /// 表现为「玻璃长时间盖住文字、直到某次布局变化才恢复」；此处按固定间隔兜底纠正。
    /// </summary>
    /// <summary>
    /// 立即确认玻璃窗口紧贴在宿主窗口下方，不在就当场重插。
    /// 每次 Present 之前调用，错误层级因此不会被合成出去。
    /// </summary>
    private void ForceZOrder()
    {
        if (_below == IntPtr.Zero || _hwnd == IntPtr.Zero) return;
        // 宿主被销毁后 _below 是野句柄：继续以它作插入基准会把玻璃留在一个无人监管的位置，
        // 因此先判活，失效就停止纠正并记录一次，由上层重建会话。
        if (!IsWindow(_below))
        {
            if (!_hostLostLogged)
            {
                _hostLostLogged = true;
                Diagnostics.Log("[CAP] 宿主失效，停止 z 序纠正");
            }

            return;
        }

        // 玻璃必须紧贴宿主正下方（GetWindow(GW_HWNDPREV) == _below）。
        // 允许中间夹窗口时，若那个窗口是普通置顶窗口，文本（更高）在其上、玻璃（更低）在其下，
        // 用户看到的就是「文本浮在某窗口上、玻璃却没了」（Issue #3 第4条）。
        // 紧贴插入可保证文本与玻璃始终共享同一段 z 序。重插后记录一次，避免抖动刷屏。
        //
        // 两者不在同一 window band 时，跨带本来就无法相邻：GetWindow(GW_HWNDPREV) 永远
        // 不会等于宿主，此时仍按 2ms 周期 SetWindowPos 会无限重插，每次重插又触发重排
        // 钩子去重试 SetWindowBand，最终把进程的 USER 句柄耗尽（Win32 1158，Issue #5
        // 崩溃的根因之一）。因此先确认同带；不同带直接交给带同步逻辑退避处理，不重插。
        // 带同步已判定不可修复时直接跳过，连 GetWindow/GetWindowBand 都不必再调。
        if (_bandBlockedHost != 0xFFFFFFFF)
        {
            _zOrderBandSkips++;
            return;
        }
        if (IsGlassDirectlyBelowHost()) return;
        if (!AreWindowBandsEqual())
        {
            _zOrderBandSkips++;
            return;
        }
        // 重插本身会再触发一次重排事件，用该标记避免回调里互相递归。
        if (_fixingZOrder) return;
        _fixingZOrder = true;
        try
        {
            _zOrderFixCalls++;
            SetWindowPos(_hwnd, _below, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            if (_zOrderFixed++ < 5)
            {
                Diagnostics.Log("[CAP] z 序纠正：重新插入");
            }
        }
        finally
        {
            _fixingZOrder = false;
        }
    }

    /// <summary>玻璃是否紧贴宿主正下方（中间不允许夹任何窗口）。</summary>
    private bool IsGlassDirectlyBelowHost()
    {
        return GetWindow(_hwnd, GW_HWNDPREV) == _below;
    }

    /// <summary>宿主与玻璃是否处于同一 window band；读取失败时按同带处理，保留原有 z 序纠正。</summary>
    private bool AreWindowBandsEqual()
    {
        if (_below == IntPtr.Zero || _hwnd == IntPtr.Zero) return true;
        if (!GetWindowBand(_below, out var hostBand) || !GetWindowBand(_hwnd, out var myBand))
        {
            return true;
        }

        return hostBand == myBand;
    }

    /// <summary>
    /// z 序看门狗：独立线程按 2ms 周期确认层级。
    /// 与帧循环分离的原因：帧循环在重排、重建交换链、GPU 抖动时可能停顿数十毫秒，
    /// 这段停顿里玻璃会静止在错误层级上；只有独立线程才能在帧循环停摆时继续纠正。
    /// </summary>
    private void StartZOrderWatchdog()
    {
        if (_below == IntPtr.Zero) return;
        var timer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        if (timer == IntPtr.Zero)
        {
            Diagnostics.Log("[CAP] 无高精度定时器，z 序退化为帧内校验");
            return;
        }

        _zWatchdog = new Thread(() =>
        {
            var due = -20000L; // 100ns 为单位，负数表示相对时间，即 2ms
            var tick = 0;
            while (!_stop)
            {
                SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false);
                WaitForSingleObject(timer, INFINITE);
                if (_stop) break;
                try
                {
                    // 每 32 拍（约 64ms）顺带同步一次置顶位与 window band：
                    // 抬入 UIAccess 高带是在新建提示窗口等系统动作之后才生效的，
                    // 帧循环停摆或事件钩子漏报时也必须尽快跟上宿主层级。
                    if ((++tick & 31) == 0)
                    {
                        SyncTopmost();
                    }

                    ForceZOrder();
                }
                catch
                {
                    // 看门狗不得因单次异常退出。
                }
            }

            CloseHandle(timer);
        })
        {
            IsBackground = true,
            Name = "LG-ZOrder",
            // 只做两次系统调用，占空比极低；提高优先级是为了在重排瞬间优先于普通工作被调度。
            Priority = ThreadPriority.AboveNormal
        };
        _zWatchdog.Start();
        Diagnostics.Log("[CAP] z 序看门狗启动 2ms");
    }

    /// <summary>
    /// 监听窗口重排事件：宿主被重建、其他程序置顶等都会引起重排，
    /// 事件到达时立即纠正，不必等到轮询。
    /// </summary>
    private void InstallReorderHook()
    {
        if (_reorderHook != IntPtr.Zero) return;
        _reorderProc = (hook, ev, hwnd, idObject, idChild, thread, time) =>
        {
            try
            {
                // 宿主被 UIA/其它程序置顶、移动或重排时，玻璃的 TOPMOST 位必须当拍跟上，
                // 否则文本已经升到普通窗口之上、玻璃还压在下面（Issue #3 第4条）。
                // 事件回调里立即同步并重插，不等帧循环（帧循环可能正停在抓帧/合成等待上）。
                SyncTopmost();
                ForceZOrder();
            }
            catch
            {
                // 回调内不得抛异常，否则会打断消息派发。
            }
        };
        _reorderHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero,
            _reorderProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        if (_reorderHook != IntPtr.Zero)
        {
            Diagnostics.Log("[CAP] 窗口重排监听已装");
        }
    }

    /// <summary>删除窗口重排监听。窗口销毁前必须调用。</summary>
    private void UninstallReorderHook()
    {
        if (_reorderHook == IntPtr.Zero) return;
        UnhookWinEvent(_reorderHook);
        _reorderHook = IntPtr.Zero;
        _reorderProc = null;
    }

    private Thread? _zWatchdog;
    private bool _hostLostLogged;
    private int _zOrderFixed;
    private long _zOrderFixCalls;
    private long _zOrderBandSkips;
    private bool _fixingZOrder;
    private IntPtr _reorderHook;
    private WinEventProc? _reorderProc;

    private void SyncTopmost()
    {
        if (_below == IntPtr.Zero || _hwnd == IntPtr.Zero) return;
        // 先同步 WS_EX_TOPMOST 位，再同步 window band：
        // 抬入 UIAccess 等高带要求窗口已处于置顶状态，顺序颠倒会让第一次 band 同步静默失败。
        var belowTopmost = (GetWindowLong(_below, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        var mineTopmost = (GetWindowLong(_hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        if (belowTopmost != mineTopmost)
        {
            var ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
            SetWindowLong(_hwnd, GWL_EXSTYLE, belowTopmost ? ex | WS_EX_TOPMOST : ex & ~WS_EX_TOPMOST);
            // 修改 TOPMOST 位会让窗口被重新插入到所在层级的最前面，瞬间压到岛屿文字之上。
            // 立即按「宿主下方」重新定位，保证任何时刻玻璃都画在岛屿之下。
            SetWindowPos(_hwnd, _below, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            if (_topmostLogged++ < 2)
            {
                Diagnostics.Log($"[CAP] 置顶同步 topmost={belowTopmost} 宿主={_below}");
            }
        }

        SyncWindowBand();
    }

    private int _bandLogged;

    private string? _triDir = Environment.GetEnvironmentVariable("LG_TRI_REC");
    private int _triTick;
    private int _triIndex;
    private long _triLastAt;

    /// <summary>抓一帧「含玻璃与文本的真实整屏」，顶部 400 行存 JPEG。</summary>
    private unsafe void CaptureTriFrame()
    {
        try
        {
            var now = Environment.TickCount64;
            if (now - _triLastAt < 30) return;
            if (_triIndex >= 400) return;

            SetWindowDisplayAffinity(_hwnd, WDA_NONE);
            SetWindowDisplayAffinity(_below, WDA_NONE);
            try
            {
                // 排除状态改变后，桌面复制要过一两帧才拍到玻璃；丢弃前两帧，存第三帧。
                for (var i = 0; i < 3; i++)
                {
                    if (!_capture.TryAcquire(out var tex, out _, 12) || tex == null) return;
                    try
                    {
                        if (i < 2) continue;
                        var desc = tex.Description;
                        using var staging = _device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = desc.Width, Height = desc.Height, MipLevels = 1, ArraySize = 1,
                            Format = desc.Format, SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
                            BindFlags = BindFlags.None, MiscFlags = ResourceOptionFlags.None
                        });
                        _context.CopyResource(staging, tex);
                        var mapped = _context.Map(staging, 0, MapMode.Read);
                        try
                        {
                            var rows = Math.Min((int)desc.Height, 400);
                            using var bmp = new SkiaSharp.SKBitmap((int)desc.Width, rows,
                                SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Opaque);
                            var dst = (byte*)bmp.GetPixels().ToPointer();
                            for (var y = 0; y < rows; y++)
                            {
                                var src = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                                Buffer.MemoryCopy(src, dst + y * bmp.RowBytes, bmp.RowBytes, desc.Width * 4);
                            }
                            Directory.CreateDirectory(_triDir);
                            using var image = SkiaSharp.SKImage.FromBitmap(bmp);
                            using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 92);
                            using var fs = File.Create(Path.Combine(_triDir, $"tri_{_triIndex:D4}.jpg"));
                            data.SaveTo(fs);
                            _triIndex++;
                            _triLastAt = now;
                        }
                        finally { _context.Unmap(staging, 0); }
                    }
                    finally { _capture.Release(); tex.Dispose(); }
                }
            }
            finally
            {
                SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);
                SetWindowDisplayAffinity(_below, WDA_EXCLUDEFROMCAPTURE);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[TRI] 抓帧失败：" + ex.Message);
            _triDir = null;
        }
    }

    private bool _bandReadFailedLogged;
    private int _bandFailLogged;
    private long _lastBandFailLogAt;
    private uint _bandInitLoggedHost = 0xFFFFFFFF;
    private uint _bandInitLoggedMine = 0xFFFFFFFF;
    // 带同步失败后的退避状态：同一组 (宿主带, 玻璃带) 连续失败 3 次即放弃重试，
    // 等实际 band 发生变化（宿主被抬带/降带、玻璃恢复同带）再重新尝试。
    // 失败路径同样消耗 USER 句柄，绝不能在 2ms 看门狗和重排钩子里无节制重试。
    private long _bandRetryAfterTick;
    private int _bandFailCount;
    private uint _bandBlockedHost = 0xFFFFFFFF;
    private uint _bandBlockedMine = 0xFFFFFFFF;
    private long _bandAttempts;
    private long _bandSkips;

    /// <summary>
    /// 让玻璃与宿主处于同一 window band（含 UIAccess 置顶插件抬入的高层带）。
    /// 宿主被抬入高带而玻璃留在默认带时，表现为「文本压在搜索窗口上面，玻璃却被搜索窗口盖住」。
    /// </summary>
    private void SyncWindowBand()
    {
        if (_below == IntPtr.Zero || _hwnd == IntPtr.Zero) return;
        if (!IsWindow(_below) || !IsWindow(_hwnd)) return;
        if (!GetWindowBand(_below, out var hostBand) || !GetWindowBand(_hwnd, out var myBand))
        {
            if (!_bandReadFailedLogged)
            {
                _bandReadFailedLogged = true;
                Diagnostics.Log($"[CAP] 读取 window band 失败 错误码={Marshal.GetLastWin32Error()}");
            }

            return;
        }

        if (_bandInitLoggedHost == 0xFFFFFFFF)
        {
            _bandInitLoggedHost = hostBand;
            _bandInitLoggedMine = myBand;
            Diagnostics.Log($"[CAP] window band 初始 宿主={hostBand} 玻璃={myBand}");
        }

        if (hostBand == myBand)
        {
            if (_bandBlockedHost != 0xFFFFFFFF)
            {
                Diagnostics.Log($"[CAP] band 已恢复一致 宿主={hostBand} 玻璃={myBand}");
                _bandBlockedHost = 0xFFFFFFFF;
                _bandBlockedMine = 0xFFFFFFFF;
            }

            _bandFailCount = 0;
            _bandRetryAfterTick = 0;
            return;
        }

        var now = Environment.TickCount64;
        // 同一组不匹配已确认无法修复：不再调用 SetWindowBand，等 band 自身变化。
        if (_bandBlockedHost == hostBand && _bandBlockedMine == myBand)
        {
            _bandSkips++;
            return;
        }

        if (now < _bandRetryAfterTick)
        {
            _bandSkips++;
            return;
        }

        _bandAttempts++;
        // 同进程同权限：UIAccess 置顶插件能把宿主抬进高带，本插件就能把玻璃抬进同一带。
        // 依次尝试三种插入基准：宿主句柄（玻璃插到宿主正下方）、HWND_TOPMOST、HWND_TOP。
        // 抬入 UIAccess 高带时仅传宿主句柄会静默失败，必须退到 HWND_TOPMOST 让系统按置顶窗口处理。
        var ok = SetWindowBand(_hwnd, _below, hostBand)
                 || SetWindowBand(_hwnd, new IntPtr(-1), hostBand)
                 || SetWindowBand(_hwnd, IntPtr.Zero, hostBand);
        if (ok)
        {
            _bandFailCount = 0;
            _bandRetryAfterTick = 0;
            SetWindowPos(_hwnd, _below, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            if (_bandLogged++ < 5)
            {
                Diagnostics.Log($"[CAP] band 同步 {myBand}→{hostBand}");
            }

            return;
        }

        var err = Marshal.GetLastWin32Error();
        _bandFailCount++;
        // 1158 = 进程 USER 句柄已耗尽。此时继续试探只会让宿主更快崩溃，
        // 立即封禁该组合，保留最后几枚句柄给宿主自身的窗口/图标创建。
        // 其余失败（常见为 5 拒绝访问）按 250ms、500ms、1s 退避，3 次仍失败即封禁。
        if (err == 1158 || _bandFailCount >= 3)
        {
            if (err == 1158 || _bandFailCount == 3)
            {
                _bandBlockedHost = hostBand;
                _bandBlockedMine = myBand;
                Diagnostics.Log($"[CAP] band 同步放弃 宿主={hostBand} 玻璃={myBand} 错误码={err} 次数={_bandFailCount}");
            }
        }
        else
        {
            _bandRetryAfterTick = now + (_bandFailCount == 1 ? 250 : 500);
        }

        if (now - _lastBandFailLogAt >= 2000 && _bandFailLogged++ < 10)
        {
            _lastBandFailLogAt = now;
            Diagnostics.Log($"[CAP] band 同步失败 宿主={hostBand} 玻璃={myBand} 错误码={err} 第{_bandFailCount}次");
        }
    }

    /// <summary>
    /// 每帧都确认一次「宿主与本进程窗口已排除捕获」。
    /// 仅在启动时设置一次并不充分：ClassIsland 更换布局或重建岛屿窗口时会新建 HWND，
    /// 新建窗口未包含排除，DD 会将岛屿文字一并抓入，模糊一遍后贴回。
    /// 表现就是「玻璃里的文本全是糊的」。
    /// </summary>
    /// <summary>帧循环是否已因致命原因停止。2.0 已取消该行为，保留属性仅为兼容调用点。</summary>
    public bool HasStopped => _stop;

    private static double ParseHoldSeconds()
    {
        var raw = Environment.GetEnvironmentVariable("LG_DCOMP_HOLD");
        return raw != null && double.TryParse(raw, out var v) && v > 0 ? v : 0;
    }

    /// <summary>解除本进程全部窗口的捕获排除（截图保持阶段使用）。</summary>
    private static int ReleaseCaptureExclusion()
    {
        var pid = GetCurrentProcessId();
        var count = 0;
        EnumChildWindows(GetDesktopWindow(), (hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid || !IsExcluded(hwnd)) return true;
            if (SetWindowDisplayAffinity(hwnd, WDA_NONE)) count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    private bool EnsureCaptureExclusion()
    {
        // 调试档（LG_DCOMP_NO_EXCLUDE=1）需能被系统截图看见，此时不排除。
        if (Environment.GetEnvironmentVariable("LG_DCOMP_NO_EXCLUDE") == "1") return true;
        // 取景档：仅保证玻璃自身可进入截图，宿主照常排除——截图中为玻璃与其上文字，玻璃贴图内不含岛屿。
        _keepCapturable = Environment.GetEnvironmentVariable("LG_DCOMP_KEEP_GLASS_CAPTURABLE") == "1"
            ? _hwnd
            : IntPtr.Zero;
        // 截图保持阶段已经主动解除排除，不能再重新加上去。
        if (_hold) return _exclusionReady;
        // 每 150ms 扫一次本进程窗口：新出现的窗口（提醒、遮罩、自建文字窗）在两次扫描之间
        // 会被桌面复制抓到玻璃里，间隔越短空窗越小。
        if (Environment.TickCount64 - _lastExcludeCheck < 150) return _exclusionReady;
        _lastExcludeCheck = Environment.TickCount64;

        // 仅识别启动时的单一窗口句柄并不充分：ClassIsland 更换布局或应用设置时会重建岛屿窗口，
        // 新 HWND 未包含排除，DD 会将岛屿文字一并抓入。此处每 0.5s 重新扫描一次本进程窗口。
        var reapplied = ExcludeProcessWindowsFromCapture(_rect, _hwnd);

        // 排除必须实际生效：宿主窗口（岛屿）一旦未被排除，DD 会抓取岛屿自身文字，
        // 玻璃中出现「文字重影与自身背景被折射」。此处逐窗口回读校验，连续失败即停止绘制。
        var hostExcluded = IsExcluded(_below);
        if (!hostExcluded) hostExcluded = SetWindowDisplayAffinity(_below, WDA_EXCLUDEFROMCAPTURE);

        var childFailed = false;
        EnumChildWindows(_below, (hwnd, _) =>
        {
            if (!IsExcluded(hwnd) && SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) reapplied++;
            if (!IsExcluded(hwnd)) childFailed = true;
            return true;
        }, IntPtr.Zero);

        if (reapplied > 0)
        {
            // 被补排除的窗口刚刚还在抓屏里，随后两帧一律丢弃。
            _dropAfterReapply = 2;
            if (_excludeRelogged++ < 8)
            {
                Diagnostics.Log($"[CAP] 重新排除 n={reapplied}");
            }
        }

        // 只有宿主（岛窗口）的排除是硬要求：它没排除就一定自抓。
        // 子窗口/工具窗口排除失败只记日志，不因此停用整条路径。
        if (hostExcluded)
        {
            if (childFailed && _excludeRelogged++ < 8)
            {
                Diagnostics.Log("[CAP] 部分子窗口排除失败");
            }
            _excludeFailures = 0;
            return true;
        }

        _excludeFailures++;
        // 不能因为几次排除失败就永久停掉整条路径：那会让玻璃冻结在最后一帧，
        // 用户看到的是「玻璃还在、但长度和背景都不动了」。改为持续重试，
        // 期间不出图（见帧循环里的清空提交），排除恢复后自动继续。
        if (_excludeFailures % 120 == 0)
        {
            Diagnostics.Log($"[CAP] 排除失败 n={_excludeFailures}，暂停出图");
        }

        return false;
    }

    private static bool IsExcluded(IntPtr hwnd)
    {
        return GetWindowDisplayAffinity(hwnd, out var affinity) && affinity == WDA_EXCLUDEFROMCAPTURE;
    }

    private long _lastExcludeCheck;
    private int _dropAfterReapply;
    private int _excludeRelogged;
    private int _excludeFailures;
    private bool _excludeReported;

    private int _topmostLogged;
    private int _paramsLogged;
    // 上一次实际应用的窗口位置与尺寸：每次调用 SetWindowPos 都会使 DWM 重新排列一次合成，
    // 空闲时（桌面静止、自身又被排除在抓屏之外）每秒可被调用 100 次以上。
    private int _winX = int.MinValue;
    private int _winY = int.MinValue;
    private int _winW = -1;
    private int _winH = -1;
    private int _swapWidth;
    private int _swapHeight;
    private int _loopErrors;
    private int _drawLogged;
    private int _resizeCount;
    private int _frameCount;
    private int _srvLogged;
    private int _srvCreated;
    private long _iterations;
    private IntPtr _frameLatencyHandle;
    private long _acquires;
    private DateTime _lastAcquireOk;
    private DateTime _lastStallRebuild;
    private int _presentLogged;
    private int _belowLogged;
    private readonly Stopwatch _latClock = Stopwatch.StartNew();
    // 可选：将 Present 对齐至合成器节拍。默认关闭——DD 抓帧本身已跟随合成节拍，
    // 额外等待节拍可能使帧延后一个周期，故仅在 LG_DCOMP_CLOCK=1 时启用，供 A/B 对比。
    // 默认开启节拍锚定：它取代盲目的 Sleep 配速，决定提交能否落在捕捉到的那一拍之后。
    // 如需对照实验，设 LG_DCOMP_CLOCK=0 关闭。
    private bool _clockAlign = Environment.GetEnvironmentVariable("LG_DCOMP_CLOCK") != "0";
    private bool _clockAlignOk = true;
    private double _latSum;
    private double _phSum;
    private double _phMax;

    // 单帧 GPU 耗时统计：两组查询交替使用，读取永远落后一帧。
    private readonly ID3D11Query?[] _gpuDisjoint = new ID3D11Query?[2];
    private readonly ID3D11Query?[] _gpuBeginTs = new ID3D11Query?[2];
    private readonly ID3D11Query?[] _gpuEndTs = new ID3D11Query?[2];
    private int _gpuSlot;
    private bool _gpuSupported = true;
    private double _gpuSum;
    private double _gpuMax;
    private int _gpuCount;
    private int _gpuInvalid;
    private double _latMax;
    private int _latCount;
    private int _presentCount;

    /// <summary>将尺寸向上取整至 quantum 的倍数，以消除倒计时进度条逐帧一两像素的变化。</summary>
    private static int RoundUpTo(int value, int quantum) =>
        Math.Max(quantum, ((value + quantum - 1) / quantum) * quantum);

    private void Resize(Rectangle rect)
    {
        _resizeCount++;
        ReleaseSwapChain();

        var desc = new SwapChainDescription1
        {
            Width = (uint)rect.Width,
            Height = (uint)rect.Height,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied,
            // 必须携带该标志：SetMaximumFrameLatency 与 GetFrameLatencyWaitableObject
            // 仅在 waitable 交换链上合法，否则返回 DXGI_ERROR_INVALID_CALL。
            Flags = SwapChainFlags.FrameLatencyWaitableObject
        };

        _swapChain = _factory.CreateSwapChainForComposition(_device, desc, null);
        if (_swapChain == null) throw new InvalidOperationException("CreateSwapChainForComposition 返回 null");
        Diagnostics.Log("[INIT] 交换链已建");
        _swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
        _swapChain2.MaximumFrameLatency = 1;
        // 关键：该句柄必须缓存。GetFrameLatencyWaitableObject 每次调用均返回新句柄，
        // 此前置于帧循环内每轮获取，等同于每轮泄漏一个内核句柄（实测 1:1 增长，40 秒增长 3600 个）。
        _frameLatencyHandle = _swapChain2.FrameLatencyWaitableObject;
        Diagnostics.Log("[INIT] 帧延迟=1");

        using (var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0))
        {
            _backBufferRtv = _device.CreateRenderTargetView(backBuffer);
        }

        _swapWidth = rect.Width;
        _swapHeight = rect.Height;
        CreateHalfTextures(rect);
        _visual.SetContent(_swapChain);
        _dcomp.Commit();
        Diagnostics.Log("[INIT] 视觉已提交");
    }

    /// <summary>
    /// 背景离屏纹理：与桌面截屏同尺寸、同坐标系（原点即截屏左上角）。
    /// 这样合成阶段只需用 ScreenUV 取样，与「直通原图」预设的映射完全一致，
    /// 不会出现窗口坐标与纹理尺寸不一致造成的缩放或偏移。
    /// </summary>
    private void EnsureBlurTextures(int width, int height)
    {
        if (width < 2 || height < 2) return;
        if (_halfA != null && _blurWidth == width && _blurHeight == height) return;

        _halfA?.Dispose(); _halfARtv?.Dispose(); _halfASrv?.Dispose();
        _halfB?.Dispose(); _halfBRtv?.Dispose(); _halfBSrv?.Dispose();

        // 背景模糊在半分辨率上完成：sigma 按整分辨率给定，纹理按半分辨率分配，
        // 合成阶段仍按屏幕 uv 取样，两种分辨率口径一致，不引入缩放或偏移。
        var blurW = Math.Max(1, width / 2);
        var blurH = Math.Max(1, height / 2);
        var desc = new Texture2DDescription
        {
            Width = (uint)blurW,
            Height = (uint)blurH,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        _halfA = _device.CreateTexture2D(desc);
        _halfARtv = _device.CreateRenderTargetView(_halfA);
        _halfASrv = _device.CreateShaderResourceView(_halfA);
        _halfB = _device.CreateTexture2D(desc);
        _halfBRtv = _device.CreateRenderTargetView(_halfB);
        _halfBSrv = _device.CreateShaderResourceView(_halfB);
        _blurWidth = width;
        _blurHeight = height;
    }

    private void CreateHalfTextures(Rectangle rect)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)Math.Max(1, rect.Width / 2),
            Height = (uint)Math.Max(1, rect.Height / 2),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        _shadowA?.Dispose(); _shadowARtv?.Dispose(); _shadowASrv?.Dispose();
        _shadowB?.Dispose(); _shadowBRtv?.Dispose(); _shadowBSrv?.Dispose();
        _shadowA = _device.CreateTexture2D(desc);
        _shadowARtv = _device.CreateRenderTargetView(_shadowA);
        _shadowASrv = _device.CreateShaderResourceView(_shadowA);
        _shadowB = _device.CreateTexture2D(desc);
        _shadowBRtv = _device.CreateRenderTargetView(_shadowB);
        _shadowBSrv = _device.CreateShaderResourceView(_shadowB);

        _innerA?.Dispose(); _innerARtv?.Dispose(); _innerASrv?.Dispose();
        _innerB?.Dispose(); _innerBRtv?.Dispose(); _innerBSrv?.Dispose();
        _innerA = _device.CreateTexture2D(desc);
        _innerARtv = _device.CreateRenderTargetView(_innerA);
        _innerASrv = _device.CreateShaderResourceView(_innerA);
        _innerB = _device.CreateTexture2D(desc);
        _innerBRtv = _device.CreateRenderTargetView(_innerB);
        _innerBSrv = _device.CreateShaderResourceView(_innerB);
        _shadowDirty = true;
    }

    private void BindScreenTexture(ID3D11Texture2D tex)
    {
        // DD 会在少数几张表面之间轮换；指针相同时复用 SRV，省去每帧创建的开销。
        var ptr = tex.NativePointer;
        if (ptr == _lastScreenTexture && _screenSrv != null) return;
        _screenSrv?.Dispose();
        _screenSrv = null;
        if (_srvLogged++ < 1)
        {
            var d = tex.Description;
            Diagnostics.Log($"[CAP] SRV {d.Width}×{d.Height}（OutputRect={_capture.OutputRect}）");
        }
        _screenTexWidth = (int)tex.Description.Width;
        _screenTexHeight = (int)tex.Description.Height;
        EnsureBlurTextures(_screenTexWidth, _screenTexHeight);
        _screenSrv = _device.CreateShaderResourceView(tex);
        _srvCreated++;
        _lastScreenTexture = ptr;
    }

    // —— 采样副本 ——
    // DD 表面在 ReleaseFrame 之后归还给 DWM，内容随时会被改写；几何变化时的补画与
    // 「桌面静止时用上一帧画面重画」都不能再引用它。这里每抓到一帧就整屏拷进私有纹理，
    // 之后所有采样（直通 / 色控 / 模糊 / 合成 / 补画）都只读这张副本。
    // 不扩边距：折射只能取到玻璃带自身覆盖的内容，带外由着色器夹到玻璃带边缘。
    private ID3D11Texture2D? _ownedTex;
    private ID3D11ShaderResourceView? _ownedSrv;
    private int _ownedW;
    private int _ownedH;

    /// <summary>当前可用的桌面采样源：私有副本优先，创建失败时退回 DD 原纹理。</summary>
    private ID3D11ShaderResourceView? CompositeSource => _ownedSrv ?? _screenSrv;

    /// <summary>把本帧桌面纹理整屏拷进私有副本。每帧都拷：DD 会复用同一张表面，不能按指针跳过。</summary>
    private void CopyScreenToOwned(ID3D11Texture2D tex)
    {
        try
        {
            var d = tex.Description;
            var w = (int)d.Width;
            var h = (int)d.Height;
            if (_ownedTex == null || _ownedW != w || _ownedH != h)
            {
                _ownedTex?.Dispose();
                _ownedSrv?.Dispose();
                _ownedTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)w,
                    Height = (uint)h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = d.Format,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                });
                _ownedSrv = _device.CreateShaderResourceView(_ownedTex);
                _ownedW = w;
                _ownedH = h;
                Diagnostics.Log($"[DRAW] 采样副本 {w}×{h}");
            }

            _context.CopyResource(_ownedTex, tex);
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[DRAW] 采样副本失败 " + ex.Message);
            _ownedSrv?.Dispose();
            _ownedSrv = null;
            _ownedW = 0;
            _ownedH = 0;
        }
    }

    private unsafe void SetConstants(Rectangle rect, GlassLayer[] bands, BackdropStyle p, Vector2 blurDir,
        float fullRes = 0, bool applyColor = false,
        float blurTaps = 0, float blurStepTex = 0, float blurSigmaTex = 0,
        float pointerX = 0, float pointerY = 0, float pointerR = 0, float pointerOn = 0)
    {
        var screen = _capture.OutputRect;
        var cb = new CbParams
        {
            BX = rect.Width,
            BY = rect.Height,
            SX = _ownedW > 0 ? _ownedW : _screenTexWidth > 0 ? _screenTexWidth : screen.Width,
            SY = _ownedH > 0 ? _ownedH : _screenTexHeight > 0 ? _screenTexHeight : screen.Height,
            OX = rect.X - screen.X,
            OY = rect.Y - screen.Y,
            // 窗口纹理（降采样、投影、内阴影）覆盖的整分辨率范围：半分辨率纹理由交换链尺寸折半而来。
            TX = _swapWidth > 0 ? _swapWidth : rect.Width,
            TY = _swapHeight > 0 ? _swapHeight : rect.Height,
            RefractionHeight = (float)Math.Max(1, p.RefractionHeight),
            // 与 1.x 的 refraction.sksl 取同一方向：位移向外取样（refractedCoord = coord + d*grad），
            // 画面因此呈现向形状内部收拢的透镜观感；位移超出采样范围的部分按透明处理。
            RefractionAmount = (float)p.RefractionAmount,
            BlurRadius = (float)p.BlurRadius,
            Saturation = (float)p.Saturation,
            Brightness = (float)p.Brightness,
            Contrast = (float)p.Contrast,
            Opacity = (float)p.SurfaceOpacity,
            HighlightOpacity = (float)p.HighlightOpacity,
            InnerShadowOpacity = (float)p.InnerShadowOpacity,
            Chromatic = p.ChromaticAberration ? 1 : 0,
            DepthEffect = p.DepthEffect ? 1 : 0,
            StrokeWidth = (float)(Math.Max(1.0, Math.Ceiling(0.5 * p.Scale) * 2.0) *
                                  Math.Max(0.1, p.StrokeThicknessScale)),
            StrokeBlur = (float)(0.25 * p.Scale),
            HighlightStyle = (int)p.HighlightStyle,
            BandCount = bands.Length,
            RefractionPad = p.BlurRadius > 0.1 ? (float)Math.Ceiling(p.BlurRadius * 3.0) : 0f,
            BDX = blurDir.X,
            BDY = blurDir.Y,
            ShadowOy = (float)Math.Max(0.0, p.ShadowRadius / 6.0),
            ShadowAlpha = 0.1f,
            InnerSigma = (float)Math.Max(1.0, p.ShadowRadius),
            FullRes = fullRes,
            BodyInvisible = p.BodyPassthrough ? 1f : 0f,
            StrokeThicknessScale = (float)Math.Max(0.1, p.StrokeThicknessScale),
            ApplyColor = applyColor ? 1f : 0f,
            BlurTaps = blurTaps,
            BlurStepTex = blurStepTex,
            BlurSigmaTex = blurSigmaTex,
            PointerX = pointerX,
            PointerY = pointerY,
            PointerR = pointerR,
            PointerOn = pointerOn
        };
        var mapped = _context.Map(_cbuffer, 0, MapMode.WriteDiscard);
        try
        {
            Marshal.StructureToPtr(cb, mapped.DataPointer, false);
        }
        finally
        {
            _context.Unmap(_cbuffer, 0);
        }

        var bandMapped = _context.Map(_bandBuffer, 0, MapMode.WriteDiscard);
        try
        {
            var dst = (BandData*)bandMapped.DataPointer;
            for (var i = 0; i < MaxBands; i++)
            {
                if (i < bands.Length)
                {
                    var b = bands[i];
                    dst[i].Rect = new Vector4(b.Rect.X, b.Rect.Y, b.Rect.Width, b.Rect.Height);
                    dst[i].Meta = new Vector4((float)Math.Max(1, b.CornerRadius),
                        (float)Math.Clamp(b.Opacity, 0, 1), 0, 0);
                }
                else
                {
                    dst[i].Rect = Vector4.Zero;
                    dst[i].Meta = new Vector4(1, 1, 0, 0);
                }
            }
        }
        finally
        {
            _context.Unmap(_bandBuffer, 0);
        }
    }

    /// <summary>清空交换链并提交，用于「当前不可出图」时把上一帧的玻璃擦掉。</summary>
    private void PresentTransparent()
    {
        if (_swapChain == null || _backBufferRtv == null)
        {
            return;
        }

        _context.ClearRenderTargetView(_backBufferRtv, new Color4(0f, 0f, 0f, 0f));
        _swapChain.Present(0, PresentFlags.None);
    }

    private void Draw(Rectangle rect, GlassLayer[] bands, BackdropStyle p)
    {
        var screenSrv = CompositeSource;
        if (_swapChain == null || _backBufferRtv == null) return;
        _context.PSSetShaderResource(3, _bandSrv);

        // 交换链可能大于实际玻璃（64px 步进的余量），每帧先将整张清为全透明，
        // 否则余量区会残留上一帧的像素。空带/缺源时也绝不能跳过清屏直接 Present，
        // 否则未绘制的后缓冲（黑块或脏数据）会被提交上屏。
        _context.ClearRenderTargetView(_backBufferRtv, new Color4(0f, 0f, 0f, 0f));
        if (bands.Length == 0 || screenSrv == null) return;

        GpuMarkBegin();

        _context.RSSetState(_raster);
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.VSSetShader(_vs);
        _context.VSSetConstantBuffer(0, _cbuffer);
        _context.PSSetConstantBuffer(0, _cbuffer);
        _context.PSSetSampler(0, _sampler);

        var fullW = Math.Max(2, rect.Width);
        var fullH = Math.Max(2, rect.Height);
        var halfW = Math.Max(1, fullW / 2);
        var halfH = Math.Max(1, fullH / 2);
        var dbg = _drawLogged++ < 1;

        if (_dumpDims++ < 3)
        {
            Diagnostics.Log($"[DIM] rect=({rect.X},{rect.Y}) {rect.Width}×{rect.Height} 交换链={_swapWidth}×{_swapHeight} 屏幕={_screenTexWidth}×{_screenTexHeight} full={fullW}×{fullH} half={halfW}×{halfH}");
        }

        // 与 GlassRenderer.PrepareContent 的短路条件完全一致：色控全中性且无模糊时，原图直通。
        var neutral = Math.Abs(p.Saturation - 1) < 0.01 && Math.Abs(p.Brightness) < 0.001 &&
                      Math.Abs(p.Contrast - 1) < 0.01;
        var needBlur = p.BlurRadius > 0.05;
        var needColor = !neutral;
        var sharp = !needBlur && !needColor;
        var colorOnly = needColor && !needBlur;

        // 背景离屏纹理与桌面截屏同尺寸、同坐标系，色控与模糊都在截屏坐标系内完成；
        // 合成阶段因此与「直通原图」预设共用 ScreenUV，坐标换算只此一处。
        var screen = _capture.OutputRect;
        var texW = _screenTexWidth > 0 ? _screenTexWidth : Math.Max(2, screen.Width);
        var texH = _screenTexHeight > 0 ? _screenTexHeight : Math.Max(2, screen.Height);
        // 背景离屏纹理必须整幅有效：合成阶段的可采样范围覆盖整块玻璃及其折射带，
        // 折射取样最远可越出玻璃下沿 RefractionAmount 像素，任何未写入的行都会以黑色参与合成。
        // 因此不再只绘制玻璃所在的扫描行，而是整屏绘制（视口 = 纹理尺寸）。
        var needH = texH;

        // 交换链重建会释放离屏纹理；DD 纹理指针复用时不会再次触发创建，因此这里兜底。
        EnsureBlurTextures(texW, texH);

        // 背景三趟只在玻璃所在的行区间内绘制（viewport 高 needH），
        // 因此 uv 的纵向 0..1 对应 needH 行而非整屏 texH 行，写坐标与模糊步长都必须按 needH 换算；
        // 否则整幅桌面会被纵向压缩到玻璃上部，其余区域保持清零后的黑色。
        var blurRect = new Rectangle(screen.X, screen.Y, texW, needH);
        // 背景纹理是半分辨率：sigma 折半后按 texel 计，抽头间隔固定约 1.3 texel，
        // 抽头数随 sigma 增长，σ 到 40px 时仍有约 40 个抽头，采样点彼此衔接。
        var halfTexW = Math.Max(1, texW / 2);
        var halfTexH = Math.Max(1, needH / 2);
        var halfTexWd = (double)halfTexW;
        var halfTexHd = (double)halfTexH;
        var blurSigmaTex = (float)(p.BlurRadius * 0.5);
        var blurTapsF = (float)Math.Clamp(Math.Ceiling(3.0 * blurSigmaTex / 1.3), 3.0, 40.0);
        var blurStepTexF = (float)(3.0 * blurSigmaTex / blurTapsF);
        var blurStepX = (float)(blurStepTexF / halfTexWd);
        var blurStepY = (float)(blurStepTexF / halfTexHd);
        // 投影/内阴影纹理由交换链（64px 对齐后的窗口尺寸 TX/TY）承载，而不是整屏尺寸；
        // 模糊 sigma 以玻璃局部像素为准，UV 步长 = sigma / 交换链尺寸。
        var shadowExtentW = Math.Max(1, _swapWidth > 0 ? _swapWidth : fullW);
        var shadowExtentH = Math.Max(1, _swapHeight > 0 ? _swapHeight : fullH);
        var shadowSigma = Math.Max(1.0, double.IsFinite(p.ShadowRadius) ? Math.Clamp(p.ShadowRadius, 0, 96) : 24.0) / 2.39;
        var shadowStepX = (float)(shadowSigma / shadowExtentW);
        var shadowStepY = (float)(shadowSigma / shadowExtentH);

        // 不再做光标遮蔽：AvoidPointer 的「绕开采样」会把鼠标周围物体外推成缺口（Issue #3 三角），
        // 用户确认不需要排除鼠标——玻璃正常采样，光标副本随模糊自然淡化，ptrOn 恒为 0。
        float ptrX = 0, ptrY = 0, ptrR = 0, ptrOn = 0;

        if (needColor || needBlur)
        {
            SetConstants(blurRect, Array.Empty<GlassLayer>(), p, Vector2.Zero, 0f, false,
                0f, 0f, 0f, ptrX, ptrY, ptrR, ptrOn);
            _context.OMSetRenderTargets(_halfARtv!);
            _context.RSSetViewport(new Viewport(0, 0, halfTexW, halfTexH));
            _context.PSSetShader(_psDown);
            _context.PSSetShaderResource(0, screenSrv);
            if (dbg) Diagnostics.Log("[DRAW] 拷贝+色控");
            _context.Draw(3, 0);

            if (needBlur)
            {
                SetConstants(blurRect, Array.Empty<GlassLayer>(), p,
                    new Vector2(blurStepX, 0), 0f, false, blurTapsF, blurStepTexF, blurSigmaTex,
                    ptrX, ptrY, ptrR, ptrOn);
                _context.OMSetRenderTargets(_halfBRtv!);
                _context.PSSetShader(_psBlurDense);
                _context.PSSetShaderResource(0, _halfASrv);
                _context.Draw(3, 0);

                SetConstants(blurRect, Array.Empty<GlassLayer>(), p,
                    new Vector2(0, blurStepY), 0f, false, blurTapsF, blurStepTexF, blurSigmaTex,
                    ptrX, ptrY, ptrR, ptrOn);
                _context.OMSetRenderTargets(_halfARtv!);
                _context.PSSetShaderResource(0, _halfBSrv);
                _context.Draw(3, 0);
            }
        }

        if (_shadowDirty)
        {
            // 4) 投影：下移 oy 的黑色月牙区域，整层模糊（几何不变时复用）。
            if (_shadowARtv != null && _shadowBRtv != null)
            {
                SetConstants(rect, bands, p, Vector2.Zero);
                _context.OMSetRenderTargets(_shadowARtv);
                _context.RSSetViewport(new Viewport(0, 0, halfW, halfH));
                _context.PSSetShader(_psShadow);
                _context.PSSetShaderResource(0, null);
                _context.Draw(3, 0);

                _context.PSSetShader(_psBlur);
                SetConstants(rect, bands, p, new Vector2(shadowStepX, 0));
                _context.OMSetRenderTargets(_shadowBRtv);
                _context.PSSetShaderResource(0, _shadowASrv);
                _context.Draw(3, 0);

                SetConstants(rect, bands, p, new Vector2(0, shadowStepY));
                _context.OMSetRenderTargets(_shadowARtv);
                _context.PSSetShaderResource(0, _shadowBSrv);
                _context.Draw(3, 0);
            }

            // 5) 内阴影：填充形状，下移 ShadowRadius 擦除，模糊，合成时裁回形状。
            if (_innerARtv != null && _innerBRtv != null)
            {
                SetConstants(rect, bands, p, Vector2.Zero);
                _context.OMSetRenderTargets(_innerARtv);
                _context.RSSetViewport(new Viewport(0, 0, halfW, halfH));
                _context.PSSetShader(_psInner);
                _context.PSSetShaderResource(0, null);
                _context.Draw(3, 0);

                _context.PSSetShader(_psBlur);
                SetConstants(rect, bands, p, new Vector2(shadowStepX, 0));
                _context.OMSetRenderTargets(_innerBRtv);
                _context.PSSetShaderResource(0, _innerASrv);
                _context.Draw(3, 0);

                SetConstants(rect, bands, p, new Vector2(0, shadowStepY));
                _context.OMSetRenderTargets(_innerARtv);
                _context.PSSetShaderResource(0, _innerBSrv);
                _context.Draw(3, 0);
            }

            _shadowDirty = false;
            if (dbg) Diagnostics.Log("[DRAW] 投影+内阴影");
        }

        // 6) 折射 + 表面 + 边光 + 内阴影 → 交换链
        // 仅色控（无模糊）时 Src 仍是全分辨率屏幕纹理，必须按屏幕坐标取样。
        // 背景纹理已与交换链同尺寸，两种来源都按屏幕坐标取样（FullRes 恒为 1）。
        SetConstants(rect, bands, p, Vector2.Zero, 1f, colorOnly,
            0f, 0f, 0f, ptrX, ptrY, ptrR, ptrOn);
        _context.OMSetRenderTargets(_backBufferRtv);
        _context.RSSetViewport(new Viewport(0, 0, fullW, fullH));
        _context.PSSetShader(_psComposite);
        _context.PSSetShaderResource(0, needBlur ? _halfASrv : screenSrv);
        _context.PSSetShaderResource(1, _shadowASrv);
        _context.PSSetShaderResource(2, _innerASrv);
        if (dbg) Diagnostics.Log("[DRAW] 合成");
        _context.Draw(3, 0);

        // 亮度采样不再挂载于 Draw：桌面静止时 DD 不产生新帧，Draw 不会被调用，
        // 亮度目标将一直停留在初值 0.5，导致文字恒定判定为黑字（课前 120 秒倒计时即为此状态：
        // 倒计时窗口被排除在抓屏之外，桌面完全静止）。改由帧循环按固定节拍采样。
        // 有没有新帧都采，用上一帧的屏幕纹理即可。


        _context.PSSetShaderResource(0, null);
        _context.PSSetShaderResource(1, null);
        _context.PSSetShaderResource(2, null);
        _context.PSSetShaderResource(3, null);
        _context.OMSetRenderTargets((ID3D11RenderTargetView?)null);

        GpuMarkEnd();
    }

    /// <summary>
    /// 单帧 GPU 耗时的起点标记。用两组时间戳查询交替记录：写入一组的同时读取另一组，
    /// 读取带 DoNotFlush，绝不等待 GPU 完成，因此不会把测量成本加进热路径。
    /// </summary>
    private void GpuMarkBegin()
    {
        if (!_gpuSupported)
        {
            return;
        }

        if (!EnsureGpuQueries())
        {
            return;
        }

        ReadGpuTime(_gpuSlot ^ 1);
        _gpuSlot ^= 1;
        var slot = _gpuSlot;
        _context.Begin(_gpuDisjoint[slot]!);
        _context.End(_gpuBeginTs[slot]!);
    }

    /// <summary>单帧 GPU 耗时的终点标记，与 <see cref="GpuMarkBegin"/> 成对调用。</summary>
    private void GpuMarkEnd()
    {
        if (!_gpuSupported || _gpuDisjoint[0] == null)
        {
            return;
        }

        var slot = _gpuSlot;
        _context.End(_gpuEndTs[slot]!);
        _context.End(_gpuDisjoint[slot]!);
    }

    /// <summary>创建时间戳查询对象；设备不支持时置位并就此放弃统计。</summary>
    private bool EnsureGpuQueries()
    {
        if (_gpuDisjoint[0] != null)
        {
            return true;
        }

        try
        {
            for (var i = 0; i < 2; i++)
            {
                _gpuDisjoint[i] = _device.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint));
                _gpuBeginTs[i] = _device.CreateQuery(new QueryDescription(QueryType.Timestamp));
                _gpuEndTs[i] = _device.CreateQuery(new QueryDescription(QueryType.Timestamp));
            }

            Diagnostics.Log("[GPU] 已启用单帧 GPU 耗时统计（时间戳查询）");
            return true;
        }
        catch (Exception ex)
        {
            _gpuSupported = false;
            Diagnostics.Log("[GPU] 时间戳查询不可用，跳过 GPU 耗时统计：" + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>取回指定一组的结果并累计；未就绪直接跳过。</summary>
    private unsafe void ReadGpuTime(int slot)
    {
        var disjointQuery = _gpuDisjoint[slot];
        var beginQuery = _gpuBeginTs[slot];
        var endQuery = _gpuEndTs[slot];
        if (disjointQuery == null || beginQuery == null || endQuery == null)
        {
            return;
        }

        // D3D11_QUERY_DATA_TIMESTAMP_DISJOINT：8 字节频率 + 4 字节 Disjoint 标志（+4 填充）。
        Span<byte> disjointBytes = stackalloc byte[16];
        Span<byte> beginBytes = stackalloc byte[8];
        Span<byte> endBytes = stackalloc byte[8];
        fixed (byte* pDisjoint = disjointBytes)
        fixed (byte* pBegin = beginBytes)
        fixed (byte* pEnd = endBytes)
        {
            if (_context.GetData(disjointQuery, (IntPtr)pDisjoint, 16, AsyncGetDataFlags.DoNotFlush).Failure
                || _context.GetData(beginQuery, (IntPtr)pBegin, 8, AsyncGetDataFlags.DoNotFlush).Failure
                || _context.GetData(endQuery, (IntPtr)pEnd, 8, AsyncGetDataFlags.DoNotFlush).Failure)
            {
                return;
            }

            var disjointValue = BitConverter.ToInt32(disjointBytes[8..12]);
            // Disjoint 置位说明显卡被抢占、频率不可信，本帧数据作废。
            if (disjointValue != 0)
            {
                return;
            }

            var frequency = BitConverter.ToUInt64(disjointBytes[..8]);
            if (frequency == 0)
            {
                return;
            }

            var begin = BitConverter.ToUInt64(beginBytes);
            var end = BitConverter.ToUInt64(endBytes);
            if (end <= begin)
            {
                return;
            }

            var ms = (end - begin) * 1000.0 / frequency;
            // 单帧玻璃合成不可能超过 200ms（那是十余个周期的量级）。超出说明时间戳跨越了
            // 设备重建或驱动重置，频率不可信，直接丢弃，否则一个坏样本就能把均值拉到几百毫秒。
            if (ms <= 0 || ms > 200)
            {
                _gpuInvalid++;
                return;
            }

            _gpuSum += ms;
            if (ms > _gpuMax)
            {
                _gpuMax = ms;
            }

            _gpuCount++;
        }
    }

    private static ID3D11VertexShader CompileVs(ID3D11Device device, string source, string entry)
    {
        return device.CreateVertexShader(CompileBlob(source, entry, BackdropShaders.VertexProfile).Span);
    }

    private static ID3D11PixelShader CompilePs(ID3D11Device device, string source, string entry)
    {
        return device.CreatePixelShader(CompileBlob(source, entry, BackdropShaders.PixelProfile).Span);
    }

    private static ReadOnlyMemory<byte> CompileBlob(string source, string entry, string profile)
    {
        try
        {
            return HlslCompiler.Compile(source, entry, profile);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"着色器编译失败（{entry}）：{ex.Message}", ex);
        }
    }

    private void ReleaseSwapChain()
    {
        _halfA?.Dispose(); _halfA = null;
        _blurWidth = 0;
        _blurHeight = 0;
        _halfARtv?.Dispose(); _halfARtv = null;
        _halfASrv?.Dispose(); _halfASrv = null;
        _halfB?.Dispose(); _halfB = null;
        _shadowA?.Dispose(); _shadowA = null; _shadowARtv?.Dispose(); _shadowARtv = null; _shadowASrv?.Dispose(); _shadowASrv = null;
        _shadowB?.Dispose(); _shadowB = null; _shadowBRtv?.Dispose(); _shadowBRtv = null; _shadowBSrv?.Dispose(); _shadowBSrv = null;
        _innerA?.Dispose(); _innerA = null; _innerARtv?.Dispose(); _innerARtv = null; _innerASrv?.Dispose(); _innerASrv = null;
        _innerB?.Dispose(); _innerB = null; _innerBRtv?.Dispose(); _innerBRtv = null; _innerBSrv?.Dispose(); _innerBSrv = null;
        _shadowDirty = true;
        _halfBRtv?.Dispose(); _halfBRtv = null;
        _halfBSrv?.Dispose(); _halfBSrv = null;
        _lumTex?.Dispose(); _lumTex = null;
        _lumRtv?.Dispose(); _lumRtv = null;
        _lumStaging?.Dispose(); _lumStaging = null;
        _lumTexBands = 0;
        _lumBandCount = 0;
        _lumBandRects = Array.Empty<Rectangle>();
        _lumBandSampleRects = Array.Empty<Rectangle>();
        _lumBandIds = Array.Empty<int>();
        _lumPending = false;
        _backBufferRtv?.Dispose(); _backBufferRtv = null;
        _frameLatencyHandle = IntPtr.Zero;
        _swapChain2?.Dispose(); _swapChain2 = null;
        _swapChain?.Dispose(); _swapChain = null;
    }

    public void Dispose()
    {
        _stop = true;
        UninstallReorderHook();
        _wake.Set();
        if (_zWatchdog != null && !_zWatchdog.Join(500))
        {
            Diagnostics.Log("[ERR] z 序看门狗未退出");
        }

        if (!_thread.Join(1500))
        {
            Diagnostics.Log("[ERR] 帧循环未退出");
        }

        ReleaseSwapChain();
        _screenSrv?.Dispose();
        _ownedSrv?.Dispose();
        _ownedTex?.Dispose();
        _visual.Dispose();
        _target.Dispose();
        _dcomp.Dispose();
        _factory.Dispose();
        _raster.Dispose();
        _cbuffer.Dispose();
        _bandSrv.Dispose();
        _bandBuffer.Dispose();
        _sampler.Dispose();
        _psComposite.Dispose();
        _psBlur.Dispose();
        _psBlurDense.Dispose();
        _psDown.Dispose();
        _psLum.Dispose();
        _vs.Dispose();
        _capture.Dispose();
        DestroyWindow(_hwnd);
        _wake.Dispose();
    }
}
