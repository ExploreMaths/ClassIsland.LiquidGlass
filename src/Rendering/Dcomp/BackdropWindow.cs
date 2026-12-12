using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// 玻璃参数，长度单位已换算成物理像素（Opacity 一类仍是 0~1 系数）。
/// </summary>
internal readonly record struct BackdropStyle(
    double CornerRadius,
    double RefractionHeight,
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
    HighlightStyle HighlightStyle);

/// <summary>一条玻璃带：控件局部坐标换算到窗口像素后的矩形 + 圆角半径。</summary>
internal readonly record struct GlassLayer(Rectangle Rect, double CornerRadius, double Opacity = 1.0);

/// <summary>
/// DirectComposition 版液态玻璃：独立的分层窗口，内容由 D3D11 直接交给合成器。
/// <para>
/// 与旧路径的根本差别：旧路径是「抓屏 → CPU 烘焙 → 回读 → Avalonia 软件合成」四次搬运，
/// 这里只有「DD 抓屏（GPU 纹理）→ 着色器采样 → Present」，中间不回 CPU，也不经过 Avalonia。
/// </para>
/// <para>
/// 窗口用 <c>WS_EX_NOREDIRECTIONBITMAP</c>（没有重定向表面），并以
/// <c>WDA_EXCLUDEFROMCAPTURE</c> 从屏幕捕获里排除自己，避免 DD 抓到自己形成递归。
/// 该排除在 DD 里是「洞」而不是黑块，已由 tools/dcomp-probe 在真实 GPU 与 WARP 上验证。
/// </para>
/// </summary>
internal sealed class BackdropWindow : IDisposable
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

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
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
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
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }
    [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [StructLayout(LayoutKind.Sequential)]
    private struct CbParams
    {
        public float BX, BY;
        public float SX, SY;
        public float OX, OY;
        public float R0, R1;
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
        public float Pad1;
        public Vector4 Band0, Band1, Band2, Band3, Band4, Band5, Band6, Band7;
        public Vector4 BandO0, BandO1;   // 每条带子的不透明度（沿用行自身设置）
        public float BR0, BR1, BR2, BR3, BR4, BR5, BR6, BR7;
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
    private readonly ID3D11PixelShader _psBlur;
    private readonly ID3D11PixelShader _psComposite;
    private readonly ID3D11PixelShader _psShadow;
    private readonly ID3D11PixelShader _psInner;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11Buffer _cbuffer;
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
    private ID3D11Texture2D? _lumTex;
    private ID3D11RenderTargetView? _lumRtv;
    private ID3D11Texture2D? _lumStaging;
    private IntPtr _lastScreenTexture;
    private int _screenTexWidth;
    private int _screenTexHeight;

    private Rectangle _rect;
    private BackdropStyle _params;
    private GlassLayer[] _bands = Array.Empty<GlassLayer>();
    private bool _dirty = true;
    private volatile bool _stop;

    // 参数版本 / 已上屏版本：Update 每次改参数就自增，Present 成功后把「这一帧用的版本」
    // 回写到 PresentedVersion，UI 线程据此把文字反色卡在同一帧上屏（严格同帧）。
    private int _paramVersion;

    // 诊断：几何/参数变了多少次、真正画了多少次、上屏多少次。
    // 「玻璃长度不变」的现场只能靠这三个数分辨是没重画还是画了没上屏。
    private int _statDirty;
    private int _statDraw;
    private int _statPresent;
    private readonly Stopwatch _statClock = Stopwatch.StartNew();
    private volatile int _presentedVersion;

    // 截图保持：跑满 LG_DCOMP_HOLD 秒后解除捕获排除并冻结画面。
    // 冻结是为了让系统截图能同时看到「玻璃 + 岛自己的文字」——
    // 不冻结的话，解除排除的瞬间 DD 就会把岛抓进玻璃，出现重影。
    private readonly double _holdSeconds = ParseHoldSeconds();
    private volatile bool _hold;
    // 截图保持的另一种形态：解除排除后只冻结「背景纹理」，几何/文字照常合成。
    // 这样长录像里岛的宽窄变化、文字都能实时跟，不会出现冻住的玻璃比岛宽/窄。
    private readonly bool _holdLiveRequested = Environment.GetEnvironmentVariable("LG_DCOMP_HOLD_LIVE") == "1";
    private bool _holdLive;
    private ID3D11Texture2D? _frozenScreen;
    private readonly Stopwatch _loopClock = Stopwatch.StartNew();

    private BackdropWindow(IntPtr hwnd, IntPtr below, DesktopDuplicationCapture capture,
        IDCompositionDevice dcomp, IDCompositionTarget target, IDCompositionVisual visual,
        IDXGIFactory2 factory, ID3D11Device device, ID3D11DeviceContext context,
        ID3D11VertexShader vs, ID3D11PixelShader psDown, ID3D11PixelShader psBlur, ID3D11PixelShader psComposite,
        ID3D11PixelShader psShadow, ID3D11PixelShader psInner,
        ID3D11SamplerState sampler, ID3D11Buffer cbuffer, ID3D11RasterizerState raster)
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
        _psBlur = psBlur;
        _psComposite = psComposite;
        _psShadow = psShadow;
        _psInner = psInner;
        _sampler = sampler;
        _cbuffer = cbuffer;
        _raster = raster;

        if (_belowLogged++ == 0)
        {
            Diagnostics.Log($"[DComp] 宿主窗口句柄={below}");
        }
        _thread = new Thread(Loop) { IsBackground = true, Name = "LG-DComp" };
        _thread.Start();
    }

    /// <summary>创建窗口与设备。任何一步失败都返回 false，由调用方回落到旧的 Magnification 路径。</summary>
    public static bool TryStart(IntPtr below, out BackdropWindow? window, out string error)
    {
        window = null;
        error = string.Empty;

        if (!DesktopDuplicationCapture.TryCreate(out var capture, out error) || capture == null)
        {
            return false;
        }

        var hwnd = IntPtr.Zero;
        IDCompositionDevice? dcomp = null;
        IDCompositionTarget? target = null;
        IDCompositionVisual? visual = null;
        IDXGIFactory2? factory = null;
        try
        {
            var device = capture.Device;
            var context = capture.Context;
            factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);

            Diagnostics.Log("[DComp] 步骤：注册窗口类");
            var wndProc = new WndProcDelegate((h, m, w, l) => DefWindowProc(h, m, w, l));
            GCHandle.Alloc(wndProc); // 类注册后由系统持有函数指针，这里只需保证不被回收
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
                hInstance = GetModuleHandle(null),
                lpszClassName = "LiquidGlassDcomp"
            };
            RegisterClassEx(ref wc);

            Diagnostics.Log("[DComp] 步骤：CreateWindowEx");
            hwnd = CreateWindowEx(
                WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                "LiquidGlassDcomp", "Liquid Glass", WS_POPUP, 0, 0, 8, 8,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                error = "CreateWindowEx 失败，err=" + Marshal.GetLastWin32Error();
                return false;
            }

            if (Environment.GetEnvironmentVariable("LG_DCOMP_NO_EXCLUDE") == "1")
            {
                // 仅用于 CI 截图验证：不排除自己，玻璃才会出现在截图里。
                // 代价是 DD 会抓到自己形成回授，静态画面下会略微糊，不能用于正式使用。
                Diagnostics.Log("[DComp] 已关闭捕获排除（仅调试用）");
            }
            else
            {
                SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
                // 宿主窗口也必须排除：岛本身是透明的，只画文字；不排除的话 DD 会抓到
                // 这些文字，玻璃再把它们模糊一遍贴在自己身上，形成「重影文字」。
                // 旧路径由 MagnificationBackdropSource 负责，DComp 路径没有那个源，得自己做。
                if (Environment.GetEnvironmentVariable("LG_NO_EXCLUDE") != "1")
                {
                    GetWindowRect(below, out var hostNative);
                    var hostRect = new Rectangle(hostNative.Left, hostNative.Top,
                        hostNative.Right - hostNative.Left, hostNative.Bottom - hostNative.Top);
                    var count = ExcludeProcessWindowsFromCapture(hostRect);
                    Diagnostics.Log($"[DComp] 已排除本进程 {count} 个可见窗口（含宿主 {below}）");
                }
            }

            Diagnostics.Log("[DComp] 步骤：DCompositionCreateDevice");
            using (var dxgiDevice = device.QueryInterface<IDXGIDevice>())
            {
                dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
            }
            Diagnostics.Log("[DComp] 步骤：CreateTargetForHwnd");
            dcomp.CreateTargetForHwnd(hwnd, true, out target);
            Diagnostics.Log("[DComp] 步骤：CreateVisual");
            visual = dcomp.CreateVisual();
            target.SetRoot(visual);
            dcomp.Commit();

            Diagnostics.Log("[DComp] 步骤：编译着色器");
            var vs = CompileVs(device, BackdropShaders.Common, BackdropShaders.VertexEntry);
            var psDown = CompilePs(device, BackdropShaders.Common, BackdropShaders.DownEntry);
            var psBlur = CompilePs(device, BackdropShaders.Common, BackdropShaders.BlurEntry);
            var psComposite = CompilePs(device, BackdropShaders.Common, BackdropShaders.CompositeEntry);
            var psShadow = CompilePs(device, BackdropShaders.Common, BackdropShaders.ShadowEntry);
            var psInner = CompilePs(device, BackdropShaders.Common, BackdropShaders.InnerEntry);

            Diagnostics.Log("[DComp] 步骤：采样器");
            var sampler = device.CreateSamplerState(new SamplerDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunc = ComparisonFunction.Never,
                MaxLOD = float.MaxValue
            });

            Diagnostics.Log("[DComp] 步骤：常量缓冲");
            // 常量缓冲必须是 Dynamic + Write：每帧用 Map(WriteDiscard) 更新，
            // Default 用途的缓冲不可 Map，会直接 E_INVALIDARG。
            var cbuffer = device.CreateBuffer(new BufferDescription(
                (uint)Marshal.SizeOf<CbParams>(), BindFlags.ConstantBuffer, ResourceUsage.Dynamic,
                CpuAccessFlags.Write, ResourceOptionFlags.None, 0));

            Diagnostics.Log("[DComp] 步骤：光栅化状态");
            var raster = device.CreateRasterizerState(new RasterizerDescription
            {
                CullMode = CullMode.None,
                FillMode = FillMode.Solid,
                ScissorEnable = false
            });

            Diagnostics.Log("[DComp] 步骤：ShowWindow");
            ShowWindow(hwnd, 8); // SW_SHOWNA：不激活

            window = new BackdropWindow(hwnd, below, capture, dcomp, target, visual, factory,
                device, context, vs, psDown, psBlur, psComposite, psShadow, psInner, sampler, cbuffer, raster);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            visual?.Dispose();
            target?.Dispose();
            dcomp?.Dispose();
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
            capture.Dispose();
            return false;
        }
    }

    /// <summary>玻璃区域平均亮度（0~1），自适应预设需要它算模糊与饱和度。</summary>
    public event Action<double>? Luminance;

    /// <summary>UI 线程调用：更新位置与参数（物理像素）。</summary>
    /// <summary>已经通过 Present 上屏的参数版本（单调不减）。</summary>
    public int PresentedVersion => _presentedVersion;

    /// <summary>每 Present 一帧就在循环线程上回调一次（参数版本号）。UI 线程据此立刻放行文字反色。</summary>
    public event Action<int>? Presented;

    /// <summary>提交一次参数，返回本次提交的参数版本号（供 UI 线程做同帧门控）。</summary>
    /// <summary>
    /// 内存吃紧时调用：把只用于诊断/录制的缓存扔掉（不碰交换链与半分辨率中间纹理，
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

    public int Update(Rectangle rectPx, IReadOnlyList<GlassLayer> bands, BackdropStyle parameters)
    {
        if (_paramsLogged++ == 0)
        {
            Diagnostics.Log($"[DComp] 参数 r={parameters.CornerRadius:F1} 折射高={parameters.RefractionHeight:F1} 折射量={parameters.RefractionAmount:F1} 模糊={parameters.BlurRadius:F1} 饱和={parameters.Saturation:F2} 亮度={parameters.Brightness:F2} 对比={parameters.Contrast:F2} surface={parameters.SurfaceOpacity:F2} 边光={parameters.HighlightOpacity:F2} 色散={parameters.ChromaticAberration} 深度={parameters.DepthEffect} surface不透明={parameters.SurfaceOpacity:F2}");
        }

        int version;
        lock (_gate)
        {
            var bandsChanged = bands.Count != _bands.Length;
            if (!bandsChanged)
            {
                for (var i = 0; i < bands.Count; i++)
                {
                    if (bands[i] != _bands[i]) { bandsChanged = true; break; }
                }
            }

            if (rectPx != _rect || parameters != _params || bandsChanged)
            {
                _rect = rectPx;
                _params = parameters;
                _bands = bands.Count > 8 ? bands.Take(8).ToArray() : bands.ToArray();
                _dirty = true;
                _shadowDirty = true;
                _paramVersion++;
            }

            version = _paramVersion;
        }

        _wake.Set();
        return version;
    }

    /// <summary>主界面没有任何可见的玻璃行：把已提交的玻璃带清空，窗口保持透明。</summary>
    public void Hide()
    {
        lock (_gate)
        {
            if (_bands.Length == 0)
            {
                return;
            }

            _bands = Array.Empty<GlassLayer>();
            _dirty = true;
            _shadowDirty = true;
            _paramVersion++;
        }

        _wake.Set();
    }

    /// <summary>等下一次合成器节拍；签名取自 dcomp.h：DWORD DCompositionWaitForCompositorClock(UINT, const HANDLE*, DWORD)。</summary>
    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern uint DCompositionWaitForCompositorClock(uint count, IntPtr handles, uint timeoutInMs);

    private static void WaitCompositorClock(uint timeoutMs) =>
        DCompositionWaitForCompositorClock(1u, IntPtr.Zero, timeoutMs);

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

    private void Loop()
    {
        var sincePresent = Stopwatch.StartNew();
        var memEvery = int.TryParse(Environment.GetEnvironmentVariable("LG_MEM_LOG_EVERY"), out var me) && me > 0 ? me : 600;
        var loopTick = 0;
        while (!_stop)
        {
            // 这条线程自己建了窗口却从来不抽消息队列：窗口会被系统判成「无响应」，
            // 发往它的消息（DWM/输入/会话变更）在队列里越积越多，DWM 也可能因此停更这个窗口。
            // 每轮把队列抽空，代价是几次 PeekMessage。
            PumpMessages();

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
                                    $"帧={_frameCount} 迭代={_iterations} 抓帧={_acquires}");
                }
                catch { }
            }
            if (_holdSeconds > 0 && !_hold && _loopClock.Elapsed.TotalSeconds >= _holdSeconds)
            {
                _hold = true;
                var frozen = false;
                if (_holdLiveRequested)
                {
                    // 关键顺序：先在「宿主仍被排除」的状态下抓这一帧当冻住的后景，
                    // 这时背景里没有岛自己的文字；再解除排除，玻璃才会进截图。
                    // 顺序反了就会把岛的文字冻进玻璃背景，和真实文字叠成重影。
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
                Diagnostics.Log($"[DComp] 截图保持：解除排除 {released} 个窗口并冻结画面（{_holdSeconds:F0}s）");

                // 解除排除后单独抓一帧整屏——DD 拿到的是合成后的桌面，
                // 岛的文字（另一个窗口）和玻璃都会出现在这一帧里，正是用户眼睛看到的画面。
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
                    Diagnostics.Log("[DComp] 截图保持（保持合成）：背景纹理已冻结，几何与文字继续实时合成");
                }
            }

            // 保持阶段不再抓帧、不再提交：屏幕上留着最后一帧玻璃，截图就能拍到「玻璃 + 文字」。
            // 保持合成的模式除外——它只是不再抓屏，仍然按最新几何上屏。
            if (_hold && !_holdLive) { Thread.Sleep(20); continue; }

            Rectangle rect;
            BackdropStyle p;
            GlassLayer[] bands;
            bool dirty;
            int version;
            lock (_gate)
            {
                rect = _rect;
                p = _params;
                bands = _bands;
                dirty = _dirty;
                _dirty = false;
                version = _paramVersion;
            }

            if (dirty)
            {
                _statDirty++;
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
                    // 课前/课后倒计时那类进度条会逐帧改岛宽，如果按真实尺寸建交换链，
                    // 就是每帧重建交换链 + 6 张纹理（GPU 内存暴涨到把 ClassIsland 顶掉的原因之一）。
                    // 交换链按 64px 步进取整，尺寸只在跨档时重建，多的区域清成全透明。
                    var surf = new Rectangle(rect.X, rect.Y, RoundUpTo(rect.Width, 64), RoundUpTo(rect.Height, 64));
                    if (_swapChain != null)
                    {
                        // 只涨不缩：倒计时进度条那种「单调变窄」的场景，一旦按真实尺寸重分配，
                        // 每跨过一个 64px 台阶就重建一次交换链 + 9 张纹理 + 视觉内容（GPU 侧解引用
                        // 要等 DWM 那一拍才真正释放）。变窄的余量本来就是清成全透明的，留着不花钱。
                        // 只有需求尺寸掉到当前的一半以下才缩回来，避免长时间占着过大的后缓冲。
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
                        Diagnostics.Log($"[DComp] Resize 到 {surf.Width}×{surf.Height}（实际玻璃 {rect.Width}×{rect.Height}）");
                        Resize(surf);
                    }
                }

                // 置顶状态必须跟宿主窗口一致：玻璃若单方面 TOPMOST，会一直浮在岛上面，
                // 结果就是「文字被自己模糊后的副本盖住」。宿主是不是置顶由 ClassIsland 决定。
                SyncTopmost();
                EnsureCaptureExclusion();

                if (_winX != rect.X || _winY != rect.Y || _winW != _swapWidth || _winH != _swapHeight)
                {
                    _winX = rect.X;
                    _winY = rect.Y;
                    _winW = _swapWidth;
                    _winH = _swapHeight;
                    SetWindowPos(_hwnd, _below, rect.X, rect.Y, _swapWidth, _swapHeight,
                        SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                }

                var iterStart = _latClock.Elapsed.TotalMilliseconds;
                var probe = ProbeSplit;
                var hStart = probe ? HandleCount() : 0;
                var gotFrame = false;
                var presented = false;
                // 用「阻塞抓帧」代替「0 超时抓帧 + 2ms 睡眠」：桌面一有变化立即返回，
                // 不会多压一档轮询间隔；超时只用来让出 CPU，不参与延迟。
                var tAcquire = _latClock.Elapsed.TotalMilliseconds;
                if (!_holdLive && _capture.TryAcquire(out var tex, out _, 8) && tex != null)
                {
                    _acquires++;
                    try
                    {
                        BindScreenTexture(tex);
                        if (Environment.GetEnvironmentVariable("LG_DCOMP_DUMP") == "2" && _rawDumped < 1)
                        {
                            DumpRawScreen(tex);
                            _rawDumped++;
                        }
                        Draw(rect, bands, p);
                        // 亮度必须在纹理有效期内量（见 SampleLuminance 注释）
                        var lumNow = Environment.TickCount64;
                        if (_settingsAdaptive && lumNow - _lastLumAt >= LumIntervalMs)
                        {
                            _lastLumAt = lumNow;
                            SampleLuminance(rect, bands, p);
                        }
                        if (_record) TryRecordBackground(tex);
                        gotFrame = true;
                    }
                    finally
                    {
                        _capture.Release();
                        tex.Dispose();
                    }
                }

                var hAcq = probe ? HandleCount() : 0;
                // 只在出过错时打这一行：以前写成 _loopErrors < 3，正常时恒为 true，
                // 等于每轮循环（空闲时 100+ 次/秒）都往磁盘追加一行日志——渲染线程直接被打满。
                if (_loopErrors > 0 && _loopErrors < 3)
                {
                    Diagnostics.Log($"[DComp] 本轮 gotFrame={gotFrame} dirty={dirty}");
                }
                // 几何/参数一变就立刻重画上屏，不再等 16ms：宽度变化时玻璃必须和布局同帧，
                // 之前这道节流会让玻璃最多晚一帧（用户看到的就是「玻璃比岛长一截」）。
                if (gotFrame || dirty)
                {
                    // 抓屏没新帧但参数/位置变了，也要按最新参数重画一次
                    if (!gotFrame && _screenSrv != null)
                    {
                        Draw(rect, bands, p);
                        _statDraw++;
                    }
                    if (_presentLogged++ < 1) Diagnostics.Log("[DComp] Present");
                    DumpBackBuffer(rect);
                    if (_clockAlign) WaitCompositorClock(8);
                    _swapChain!.Present(0, PresentFlags.None);
                    _statPresent++;
                    _frameCount++;
                    presented = true;
                    // 这一帧是用 version 号那套参数画的，上屏后 UI 线程才允许把文字翻过来
                    if (version > _presentedVersion) _presentedVersion = version;
                    Presented?.Invoke(version);
                    if (_record && _recordBgPending) TryRecordGlass(rect);
                    sincePresent.Restart();

                    // [LG-LAT] 桌面变化抵达 → 玻璃帧提交的真实耗时（不含 DWM 合成与扫描输出）
                    var lat = _latClock.Elapsed.TotalMilliseconds - tAcquire;
                    _latSum += lat;
                    if (lat > _latMax) _latMax = lat;
                    _presentCount++;
                    if (++_latCount >= 120)
                    {
                        Diagnostics.Log($"[LG-LAT] 抓帧→提交 平均 {_latSum / _latCount:F2}ms 最大 {_latMax:F2}ms 帧数={_latCount}");
                        _latSum = 0; _latMax = 0; _latCount = 0;
                    }
                }

                if (_statClock.Elapsed.TotalSeconds >= 2)
                {
                    _statClock.Restart();
                    if (_statDirty > 0)
                    {
                        Diagnostics.Log($"[DRAW] 2s内 脏={_statDirty} 重画={_statDraw} 上屏={_statPresent} " +
                                        $"抓帧={_acquires} 带={bands.Length} 屏={(_screenSrv == null ? "无" : "有")}");
                    }

                    _statDirty = 0;
                    _statDraw = 0;
                    _statPresent = 0;
                }

                var hPre = probe ? HandleCount() : 0;

                // 等合成器节拍，避免空转打满 CPU
                if (_frameLatencyHandle != IntPtr.Zero)
                {
                    WaitForSingleObject(_frameLatencyHandle, 8);
                }

                // 显式配速。不能再指望抓帧超时或交换链等待句柄来限流：
                // 桌面静止时 AcquireNextFrame 会立刻返回，句柄也一直是 signaled，
                // 结果就是空转上百万次/秒把 CPU 打满（实测 600 轮 0.5ms）。
                // 没上屏的这一轮至少按 8ms 走；上了屏的也留 4ms（约 250fps 上限）。
                if (!presented)
                {
                    var spentMs = _latClock.Elapsed.TotalMilliseconds - iterStart;
                    var minMs = gotFrame ? 4.0 : 8.0;
                    if (spentMs < minMs)
                    {
                        // 注意不能用 _wake：Update() 每 tick 都会 Set 它，事件永远是 signaled，
                        // Wait 直接返回，等于没睡（这就是之前空转上百万次/秒的直接原因）。
                        Thread.Sleep((int)Math.Floor(minMs - spentMs));
                    }
                }

                // 这一轮跑通了：连续错误计数清零，退避回到最短。
                if (_loopErrors > 0)
                {
                    _loopErrors = 0;
                    Diagnostics.Log("[DComp] 帧循环已恢复");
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
                // 只在前几次和之后每 500 次记一行：异常可能每帧都来，不能把磁盘打满。
                if (_loopErrors <= 3 || _loopErrors % 500 == 0)
                {
                    Diagnostics.Log($"[DComp] 帧循环异常第 {_loopErrors} 次：" + ex.GetType().Name + " " + ex.Message);
                    if (_loopErrors <= 3)
                    {
                        Diagnostics.Log("[DComp] 异常位置：" + ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim());
                    }
                }

                // 曾经连续 3 次就让整个帧循环停掉，玻璃凭空消失。
                // 现在一直跑：锁屏、UAC、改分辨率都会让 Desktop Duplication 掉线，
                // 这类问题能自愈，不该用「消失」来收场。
                if (_loopErrors % 60 == 0)
                {
                    _capture.Rebuild();
                    Diagnostics.Log($"[DComp] 连续异常 {_loopErrors} 次，已尝试重建桌面复制");
                }

                // 指数退避，封顶 1 秒：真坏了也不烧 CPU，好了立刻恢复。
                var backoff = Math.Min(1000, 50 * (1 << Math.Min(_loopErrors - 1, 4)));
                Thread.Sleep(backoff);
            }
        }
    }

    /// <summary>
    /// 调试用：把合成结果（交换链后缓冲）直接落成 PNG。
    /// 玻璃窗口被排除在系统捕获之外，普通截图根本拍不到它，只能自己取。
    /// 叠到中灰底上，免得透明区在查看器里看不出形状。
    /// </summary>
    private int _rawDumped;

    /// <summary>调试：把 DD 原始帧整屏存下来，用来区分「帧里就有残影」还是「我们自己画错了」。</summary>
    /// <summary>录制：背景帧（DD 拿到的是「没有玻璃」的桌面），与玻璃帧同一序号。</summary>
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
                // 只留顶部那条带子（岛 + 滑窗所在的区域），整屏 1080p 的 JPEG 编码太慢，
                // 会把这个演示的帧率压到 15fps 以下，反而看不出延迟。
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

    /// <summary>录制：玻璃帧（交换链本身），合成视频时贴回背景帧上。</summary>
    private unsafe void TryRecordGlass(Rectangle rect)
    {
        try
        {
            using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
            // 同 DumpBackBuffer：staging 必须跟交换链同尺寸，像素只取玻璃那 rect 一块。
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
                // 玻璃帧直接存原始 BGRA（预乘 alpha），编码 PNG 每帧要 20ms+，会把帧率拖死；
                // 原始 2022×174 只有 1.4MB，离线再交给 Python 合成。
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
                // 只留顶部那条带子（岛 + 滑窗所在的区域），整屏 1080p 的 JPEG 编码太慢，
                // 会把这个演示的帧率压到 15fps 以下，反而看不出延迟。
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
                Diagnostics.Log($"[DComp] 已导出 DD 原始帧：{fileName}");
            }
            finally
            {
                _context.Unmap(staging, 0);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Log("[DComp] 原始帧导出失败：" + ex.Message);
        }
    }

    private readonly bool _dumpAlpha = Environment.GetEnvironmentVariable("LG_DCOMP_DUMP_ALPHA") == "1";

    // ── 录制：把「屏幕上看到的画面」按帧存下来（背景来自 DD，玻璃来自交换链），
    // 离线再合成成视频。玻璃窗口本身被排除在捕获外，单靠录屏永远拍不到它。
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

    private unsafe void DumpBackBuffer(Rectangle rect)
    {
        var dumpMode = Environment.GetEnvironmentVariable("LG_DCOMP_DUMP");
        if (dumpMode is not ("1" or "2")) return;
        // 模式 2 多导几张（间隔 2s），用来抓「玻璃压在彩色背景上」的时刻
        if (_dumped >= (dumpMode == "2" ? 8 : 3)) return;
        if (Environment.TickCount64 - _startedAt < 2500) return;
        if (Environment.TickCount64 - _lastDumpAt < 2000) return;

        try
        {
            using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
            // 交换链按 64px 步进分配，可能比玻璃大；staging 必须跟交换链同尺寸，
            // 否则 CopyResource 尺寸不匹配会失败，导出来的就是一张全透明图。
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
                            // 保留真实 alpha：离线把它贴回桌面/壁纸，就能得到「正式语义」下的观感预览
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
                Diagnostics.Log($"[DComp] 已导出合成结果 {file}");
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
            Diagnostics.Log("[DComp] 导出失败：" + ex.GetType().Name + " " + ex.Message);
            _dumped = 3;
        }
    }

    /// <summary>由宿主设置：当前预设是否走亮度自适应。</summary>
    public bool SettingsAdaptive
    {
        get => _settingsAdaptive;
        set => _settingsAdaptive = value;
    }

    private bool _settingsAdaptive;
    private long _lastLumAt;
    private const int LumIntervalMs = 150;
    private int _lumLogged;

    /// <summary>按固定节拍量亮度（默认 150ms 一次），与是否抓到新帧无关。</summary>
    private void MaybeSampleLuminance(Rectangle rect, GlassLayer[] bands, BackdropStyle p)
    {
        if (!_settingsAdaptive || _screenSrv == null) return;
        var now = Environment.TickCount64;
        if (now - _lastLumAt < LumIntervalMs) return;
        _lastLumAt = now;
        SampleLuminance(rect, bands, p);
    }

    private double _precomputedLum = -1;
    private double _lastLum = -1;

    /// <summary>按区域把 DD 帧降采样到 5×5 后求平均亮度；区域越界或未绑纹理返回 -1。</summary>
    private unsafe double SampleRegionOnce(Rectangle region, BackdropStyle p)
    {
        if (_screenSrv == null) return -1;
        if (region.Width < 2 || region.Height < 2) return -1;
        var outRect = _capture.OutputRect;
        if (!region.IntersectsWith(outRect)) return -1;

        if (_lumTex == null)
        {
            var desc = new Texture2DDescription
            {
                Width = 5,
                Height = 5,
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
                Width = 5,
                Height = 5,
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

        SetConstants(region, Array.Empty<GlassLayer>(), p, Vector2.Zero);
        _context.OMSetRenderTargets(_lumRtv!);
        _context.RSSetViewport(new Viewport(0, 0, 5, 5));
        _context.PSSetShader(_psDown);
        _context.PSSetShaderResource(0, _screenSrv);
        _context.Draw(3, 0);

        _context.CopyResource(_lumStaging!, _lumTex);
        var mapped = _context.Map(_lumStaging!, 0, MapMode.Read);
        try
        {
            double sum = 0;
            for (var y = 0; y < 5; y++)
            {
                var row = (byte*)mapped.DataPointer.ToPointer() + y * mapped.RowPitch;
                for (var x = 0; x < 5; x++)
                {
                    var b = row[x * 4 + 0] / 255.0;
                    var g = row[x * 4 + 1] / 255.0;
                    var r = row[x * 4 + 2] / 255.0;
                    sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                }
            }
            return sum / 25.0;
        }
        finally
        {
            _context.Unmap(_lumStaging!, 0);
        }
    }

    private unsafe void SampleLuminance(Rectangle rect, GlassLayer[] bands, BackdropStyle p)
    {
        try
        {
            // 必须在 DD 纹理仍然有效的这一帧里量：Release 之后再采样，DD 可能已经回收/清空那张表面，
            // 读回来就是纯黑 —— 亮壁纸于是被判成「该用白字」，同时亮度在 0 与真实值之间抖，字就黑白来回闪。
            // 取法沿用 1.3：量玻璃带中间 70%，避开折射边缘与边光。
            var focus = rect;
            if (bands.Length > 0)
            {
                focus = bands[0].Rect;
                for (var i = 1; i < bands.Length; i++)
                {
                    var b = bands[i].Rect;
                    var x = Math.Min(focus.X, b.X);
                    var y = Math.Min(focus.Y, b.Y);
                    var r = Math.Max(focus.Right, b.Right);
                    var bo = Math.Max(focus.Bottom, b.Bottom);
                    focus = new Rectangle(x, y, r - x, bo - y);
                }
            }

            var fw = Math.Max(2, (int)Math.Round(focus.Width * 0.7));
            var fh = Math.Max(2, (int)Math.Round(focus.Height * 0.7));
            var sample = new Rectangle(
                focus.X + (focus.Width - fw) / 2,
                focus.Y + (focus.Height - fh) / 2,
                fw, fh);

            var lum = SampleRegionOnce(sample, p);
            if (lum < 0) return;

            if (Environment.GetEnvironmentVariable("LG_DIAG") == "1" && _lumLogged < 60)
            {
                Diagnostics.Log($"[DComp] 亮度采样={lum:F3}（第 {_lumLogged} 次）");
            }
            _lumLogged++;
            Luminance?.Invoke(lum);
        }
        catch (Exception ex)
        {
            _settingsAdaptive = false;
            Diagnostics.Log("[DComp] 亮度采样失败，关闭自适应：" + ex.Message);
        }
    }

    private readonly long _startedAt = Environment.TickCount64;
    private long _lastDumpAt;
    private int _dumped;

    /// <summary>
    /// 把本进程所有可见顶层窗口都从屏幕捕获里排除。
    /// 只排除宿主主窗口不够：ClassIsland 的文字有可能画在另一个顶层窗口上，
    /// 那种情况下 DD 仍会抓到文字，玻璃再糊一遍贴回去就成了「重影」。
    /// </summary>
    /// <summary>玻璃自己的窗口句柄：E2E 取景时可以把它留在截图里（宿主仍排除，不会自抓重影）。</summary>
    private static IntPtr _keepCapturable;

    private static int ExcludeProcessWindowsFromCapture(Rectangle glassRect)
    {
        var pid = GetCurrentProcessId();
        var count = 0;
        // EnumWindows 只有顶层窗口，而岛的绘制窗口往往是某个顶层窗口的子/孙窗口，
        // 只扫顶层会漏掉它 —— 漏掉就会被 DD 抓进玻璃里，形成「文字重影 + 自家底色被折射」。
        // 这里从桌面枚举全部后代窗口，只挑「属于本进程、可见、且与玻璃窗口相交」的那些：
        // 相交判断是为了不误伤设置窗口等与玻璃无关的窗口（它们仍应出现在用户截图里）。
        EnumChildWindows(GetDesktopWindow(), (hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid || !IsWindowVisible(hwnd) || IsExcluded(hwnd)) return true;
            if (hwnd == _keepCapturable) return true;
            if (!GetWindowRect(hwnd, out var r)) return true;
            var w = r.Right - r.Left;
            var h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return true;
            var other = new Rectangle(r.Left, r.Top, w, h);
            var inter = Rectangle.Intersect(glassRect, other);
            if (inter.Width <= 0 || inter.Height <= 0) return true;
            if (SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) count++;
            return true;
        }, IntPtr.Zero);
        return count;
    }

    private void SyncTopmost()
    {
        if (_below == IntPtr.Zero) return;
        var belowTopmost = (GetWindowLong(_below, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        var mineTopmost = (GetWindowLong(_hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
        if (belowTopmost == mineTopmost) return;
        var ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        SetWindowLong(_hwnd, GWL_EXSTYLE, belowTopmost ? ex | WS_EX_TOPMOST : ex & ~WS_EX_TOPMOST);
        if (_topmostLogged++ < 2)
        {
            Diagnostics.Log($"[DComp] 置顶同步：{(belowTopmost ? "置顶" : "普通")}（宿主 {_below}）");
        }
    }

    /// <summary>
    /// 每帧都确认一次「宿主与本进程窗口已排除捕获」。
    /// 只在启动时设一次是不够的：ClassIsland 换布局/重建岛窗口时会新建 HWND，
    /// 新建出来的窗口没有排除，DD 就会把岛的文字一起抓进来，糊一遍再贴回去——
    /// 表现就是「玻璃里的文本全是糊的」。
    /// </summary>
    /// <summary>帧循环是否已因致命原因（捕获排除失败等）停止；宿主据此回落旧路径。</summary>
    public bool HasStopped => _stop;

    private static double ParseHoldSeconds()
    {
        var raw = Environment.GetEnvironmentVariable("LG_DCOMP_HOLD");
        return raw != null && double.TryParse(raw, out var v) && v > 0 ? v : 0;
    }

    /// <summary>解除本进程全部窗口的捕获排除（截图保持阶段用）。</summary>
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

    private void EnsureCaptureExclusion()
    {
        // 调试档（LG_DCOMP_NO_EXCLUDE=1）要能被系统截图看见，此时不排除。
        if (Environment.GetEnvironmentVariable("LG_DCOMP_NO_EXCLUDE") == "1") return;
        // 取景档：只保住玻璃自己能进截图，宿主照常排除 —— 截图里玻璃 + 一层文字，玻璃贴图里没有岛。
        _keepCapturable = Environment.GetEnvironmentVariable("LG_DCOMP_KEEP_GLASS_CAPTURABLE") == "1"
            ? _hwnd
            : IntPtr.Zero;
        // 截图保持阶段已经主动解除排除，不能再重新加上去。
        if (_hold) return;
        if (Environment.TickCount64 - _lastExcludeCheck < 500) return;
        _lastExcludeCheck = Environment.TickCount64;

        // 只认启动时那一个句柄不够：ClassIsland 换布局/应用设置时会重建岛窗口，
        // 新 HWND 没有排除，DD 就会把岛的文字一起抓进来。这里每 0.5s 重新扫一遍本进程。
        var reapplied = ExcludeProcessWindowsFromCapture(_rect);

        // 排除必须真的生效：宿主窗口（岛）一旦没被排除，DD 就会把岛自己的文字抓进来，
        // 玻璃里出现「文字重影 + 自己背景被折射」。这里逐窗口回读校验，连续失败就停用本路径。
        var hostExcluded = IsExcluded(_below);
        if (!hostExcluded) hostExcluded = SetWindowDisplayAffinity(_below, WDA_EXCLUDEFROMCAPTURE);

        var childFailed = false;
        EnumChildWindows(_below, (hwnd, _) =>
        {
            if (!IsExcluded(hwnd) && SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) reapplied++;
            if (!IsExcluded(hwnd)) childFailed = true;
            return true;
        }, IntPtr.Zero);

        if (reapplied > 0 && _excludeRelogged++ < 5)
        {
            Diagnostics.Log($"[DComp] 重新应用捕获排除：{reapplied} 个窗口");
        }

        // 只有宿主（岛窗口）的排除是硬要求：它没排除就一定自抓。
        // 子窗口/工具窗口排除失败只记日志，不因此停用整条路径。
        if (hostExcluded)
        {
            if (childFailed && _excludeRelogged++ < 8)
            {
                Diagnostics.Log("[DComp] 部分子窗口未能排除出捕获（不影响玻璃本体）");
            }
            _excludeFailures = 0;
            return;
        }

        if (++_excludeFailures >= 3 && !_excludeReported)
        {
            _excludeReported = true;
            Diagnostics.Log("[DComp] 捕获排除未生效（宿主或子窗口仍可被捕获），停用 DComp 路径以免自抓重影");
            _stop = true;
        }
    }

    private static bool IsExcluded(IntPtr hwnd)
    {
        return GetWindowDisplayAffinity(hwnd, out var affinity) && affinity == WDA_EXCLUDEFROMCAPTURE;
    }

    private long _lastExcludeCheck;
    private int _excludeRelogged;
    private int _excludeFailures;
    private bool _excludeReported;

    private int _topmostLogged;
    private int _paramsLogged;
    // 上一次真正应用过的窗口位置/尺寸：SetWindowPos 每次都调会让 DWM 每轮重新排一次合成，
    // 空闲（桌面静止、倒计时期间自己又被排除在抓屏外）时会被叫到 100+ 次/秒。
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
    private int _presentLogged;
    private int _belowLogged;
    private readonly Stopwatch _latClock = Stopwatch.StartNew();
    // 可选：把 Present 对齐到合成器节拍。默认关闭——DD 抓帧本身已贴着合成走，
    // 多做一次「等节拍」可能反而把帧压后一个周期，因此只在 LG_DCOMP_CLOCK=1 时启用，供 A/B。
    private readonly bool _clockAlign = Environment.GetEnvironmentVariable("LG_DCOMP_CLOCK") == "1";
    private double _latSum;
    private double _latMax;
    private int _latCount;
    private int _presentCount;

    /// <summary>尺寸向上取整到 quantum 的倍数，用来压掉倒计时进度条那种逐帧一两像素的变化。</summary>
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
            // 必须带这个标志：SetMaximumFrameLatency 与 GetFrameLatencyWaitableObject
            // 只有在 waitable 交换链上才合法，否则 DXGI_ERROR_INVALID_CALL。
            Flags = SwapChainFlags.FrameLatencyWaitableObject
        };

        _swapChain = _factory.CreateSwapChainForComposition(_device, desc, null);
        if (_swapChain == null) throw new InvalidOperationException("CreateSwapChainForComposition 返回 null");
        Diagnostics.Log("[DComp] 交换链已创建");
        _swapChain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
        _swapChain2.MaximumFrameLatency = 1;
        // 关键：这个句柄必须缓存。GetFrameLatencyWaitableObject 每次都返回一个新句柄，
        // 以前放在帧循环里每轮取一次，等于每轮漏一个内核句柄（实测 1:1 增长，40 秒涨 3600 个）。
        _frameLatencyHandle = _swapChain2.FrameLatencyWaitableObject;
        Diagnostics.Log("[DComp] 帧延迟=1 已设置");

        using (var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0))
        {
            _backBufferRtv = _device.CreateRenderTargetView(backBuffer);
        }

        _swapWidth = rect.Width;
        _swapHeight = rect.Height;
        CreateHalfTextures(rect);
        _visual.SetContent(_swapChain);
        _dcomp.Commit();
        Diagnostics.Log("[DComp] 视觉已绑定并 Commit");
    }

    private void CreateHalfTextures(Rectangle rect)
    {
        _halfA?.Dispose(); _halfARtv?.Dispose(); _halfASrv?.Dispose();
        _halfB?.Dispose(); _halfBRtv?.Dispose(); _halfBSrv?.Dispose();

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

        _halfA = _device.CreateTexture2D(desc);
        _halfARtv = _device.CreateRenderTargetView(_halfA);
        _halfASrv = _device.CreateShaderResourceView(_halfA);
        _halfB = _device.CreateTexture2D(desc);
        _halfBRtv = _device.CreateRenderTargetView(_halfB);
        _halfBSrv = _device.CreateShaderResourceView(_halfB);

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
        // DD 会在少数几张表面之间轮换，指针相同时复用 SRV，省掉每帧创建的开销
        var ptr = tex.NativePointer;
        if (ptr == _lastScreenTexture && _screenSrv != null) return;
        _screenSrv?.Dispose();
        _screenSrv = null;
        if (_srvLogged++ < 1)
        {
            var d = tex.Description;
            Diagnostics.Log($"[DComp] 为 DD 纹理建 SRV：{d.Width}×{d.Height}（OutputRect={_capture.OutputRect}）");
        }
        _screenTexWidth = (int)tex.Description.Width;
        _screenTexHeight = (int)tex.Description.Height;
        _screenSrv = _device.CreateShaderResourceView(tex);
        _srvCreated++;
        _lastScreenTexture = ptr;
    }

    private unsafe void SetConstants(Rectangle rect, GlassLayer[] bands, BackdropStyle p, Vector2 blurDir,
        float fullRes = 0, bool applyColor = false)
    {
        var screen = _capture.OutputRect;
        var cb = new CbParams
        {
            BX = rect.Width,
            BY = rect.Height,
            SX = _screenTexWidth > 0 ? _screenTexWidth : screen.Width,
            SY = _screenTexHeight > 0 ? _screenTexHeight : screen.Height,
            OX = rect.X - screen.X,
            OY = rect.Y - screen.Y,
            R0 = 0,
            R1 = 0,
            RefractionHeight = (float)Math.Max(1, p.RefractionHeight),
            // 与上游 Lens.kt 的 setFloatUniform("refractionAmount", -refractionAmount) 一致：
            // 传负号，refractedCoord = coord + d*grad 向形状内部取样（放大镜），采样不会出界。
            RefractionAmount = -(float)p.RefractionAmount,
            BlurRadius = (float)p.BlurRadius,
            Saturation = (float)p.Saturation,
            Brightness = (float)p.Brightness,
            Contrast = (float)p.Contrast,
            Opacity = (float)p.SurfaceOpacity,
            HighlightOpacity = (float)p.HighlightOpacity,
            InnerShadowOpacity = (float)p.InnerShadowOpacity,
            Chromatic = p.ChromaticAberration ? 1 : 0,
            DepthEffect = p.DepthEffect ? 1 : 0,
            StrokeWidth = (float)Math.Max(1.0, Math.Ceiling(0.5 * p.Scale) * 2.0),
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
            ApplyColor = applyColor ? 1f : 0f,
            Band0 = Band(0), Band1 = Band(1), Band2 = Band(2), Band3 = Band(3),
            Band4 = Band(4), Band5 = Band(5), Band6 = Band(6), Band7 = Band(7),
            BR0 = BandR(0), BR1 = BandR(1), BR2 = BandR(2), BR3 = BandR(3),
            BR4 = BandR(4), BR5 = BandR(5), BR6 = BandR(6), BR7 = BandR(7),
            BandO0 = new Vector4(BandO(0), BandO(1), BandO(2), BandO(3)),
            BandO1 = new Vector4(BandO(4), BandO(5), BandO(6), BandO(7))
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

        Vector4 Band(int i) => i < bands.Length
            ? new Vector4(bands[i].Rect.X, bands[i].Rect.Y, bands[i].Rect.Width, bands[i].Rect.Height)
            : Vector4.Zero;

        float BandR(int i) => i < bands.Length ? (float)Math.Max(1, bands[i].CornerRadius) : 0;
        float BandO(int i) => i < bands.Length ? (float)Math.Clamp(bands[i].Opacity, 0, 1) : 1;
    }

    private void Draw(Rectangle rect, GlassLayer[] bands, BackdropStyle p)
    {
        if (_swapChain == null || _backBufferRtv == null || _screenSrv == null) return;
        if (bands.Length == 0) return;

        // 交换链可能比真实玻璃大（64px 步进的余量），每帧先把整张清成全透明，
        // 否则余量区会残留上一帧的像素。
        _context.ClearRenderTargetView(_backBufferRtv, new Color4(0f, 0f, 0f, 0f));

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

        // 与 GlassRenderer.PrepareContent 的短路条件一字不差：色控全中性且无模糊 → 原图直通
        var neutral = Math.Abs(p.Saturation - 1) < 0.01 && Math.Abs(p.Brightness) < 0.001 &&
                      Math.Abs(p.Contrast - 1) < 0.01;
        var needBlur = p.BlurRadius > 0.05;
        var needColor = !neutral;
        var sharp = !needBlur && !needColor;
        var colorOnly = needColor && !needBlur;

        // 半分辨率纹理上的采样步长：σ/2.39 抽头间距，按全分辨率换算成 uv 步长
        var blurStepX = (float)(p.BlurRadius / 2.39) / fullW;
        var blurStepY = (float)(p.BlurRadius / 2.39) / fullH;
        var shadowStepX = (float)(Math.Max(1.0, p.ShadowRadius) / 2.39) / fullW;
        var shadowStepY = (float)(Math.Max(1.0, p.ShadowRadius) / 2.39) / fullH;

        if (needColor || needBlur)
        {
            SetConstants(rect, bands, p, Vector2.Zero);
            _context.OMSetRenderTargets(_halfARtv!);
            _context.RSSetViewport(new Viewport(0, 0, halfW, halfH));
            _context.PSSetShader(_psDown);
            _context.PSSetShaderResource(0, _screenSrv);
            if (dbg) Diagnostics.Log("[DComp] Draw：降采样 + 色控");
            _context.Draw(3, 0);

            if (needBlur)
            {
                SetConstants(rect, bands, p, new Vector2(blurStepX, 0));
                _context.OMSetRenderTargets(_halfBRtv!);
                _context.PSSetShader(_psBlur);
                _context.PSSetShaderResource(0, _halfASrv);
                _context.Draw(3, 0);

                SetConstants(rect, bands, p, new Vector2(0, blurStepY));
                _context.OMSetRenderTargets(_halfARtv!);
                _context.PSSetShaderResource(0, _halfBSrv);
                _context.Draw(3, 0);
            }
        }

        if (_shadowDirty)
        {
            // 4) 投影：下移 oy 的黑色月牙 → 整层模糊（几何不变就复用）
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

            // 5) 内阴影：填形状 → 下移 ShadowRadius 擦掉 → 模糊 → 合成时裁回形状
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
            if (dbg) Diagnostics.Log("[DComp] Draw：投影 + 内阴影遮罩");
        }

        // 6) 折射 + 表面 + 边光 + 内阴影 → 交换链
        SetConstants(rect, bands, p, Vector2.Zero, sharp ? 1f : 0f, colorOnly);
        _context.OMSetRenderTargets(_backBufferRtv);
        _context.RSSetViewport(new Viewport(0, 0, fullW, fullH));
        _context.PSSetShader(_psComposite);
        _context.PSSetShaderResource(0, sharp || colorOnly ? _screenSrv : _halfASrv);
        _context.PSSetShaderResource(1, _shadowASrv);
        _context.PSSetShaderResource(2, _innerASrv);
        if (dbg) Diagnostics.Log("[DComp] Draw：合成");
        _context.Draw(3, 0);

        // 亮度采样不再挂在 Draw 里：桌面静止时 DD 不出帧，Draw 根本不会被调用，
        // 亮度目标就一直停在初值 0.5 → 文字恒定判成黑字（课前 120 秒倒计时正好是这个状态：
        // 倒计时的窗口被排除在抓屏外，桌面一片静止）。改由循环按固定节拍采，
        // 有没有新帧都采，用上一帧的屏幕纹理即可。
        MaybeSampleLuminance(rect, bands, p);

        _context.PSSetShaderResource(0, null);
        _context.PSSetShaderResource(1, null);
        _context.PSSetShaderResource(2, null);
        _context.OMSetRenderTargets((ID3D11RenderTargetView?)null);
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
            return Compiler.Compile(source, entry, "lg-dcomp.hlsl", profile, ShaderFlags.OptimizationLevel3, EffectFlags.None);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"着色器编译失败（{entry}）：{ex.Message}", ex);
        }
    }

    private void ReleaseSwapChain()
    {
        _halfA?.Dispose(); _halfA = null;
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
        _backBufferRtv?.Dispose(); _backBufferRtv = null;
        _frameLatencyHandle = IntPtr.Zero;
        _swapChain2?.Dispose(); _swapChain2 = null;
        _swapChain?.Dispose(); _swapChain = null;
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        if (!_thread.Join(1500))
        {
            Diagnostics.Log("[DComp] 帧循环未在 1.5s 内退出");
        }

        ReleaseSwapChain();
        _screenSrv?.Dispose();
        _visual.Dispose();
        _target.Dispose();
        _dcomp.Dispose();
        _factory.Dispose();
        _raster.Dispose();
        _cbuffer.Dispose();
        _sampler.Dispose();
        _psComposite.Dispose();
        _psBlur.Dispose();
        _psDown.Dispose();
        _vs.Dispose();
        _capture.Dispose();
        DestroyWindow(_hwnd);
        _wake.Dispose();
    }
}
