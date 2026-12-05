using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls;
using ClassIsland.LiquidGlass.Interop;
using ClassIsland.LiquidGlass.Models;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Backdrop;

/// <summary>
/// 基于 Windows Magnification API 的实时桌面背景源。
/// <para>
/// 与 ScreenBackdropSource（BitBlt）的根本区别：MagSetWindowFilterList 可以把岛窗口
/// 从捕获里过滤掉，这是 Magnification 引擎在合成前剔除的，对系统截图/截图工具/
/// PrintScreen 完全没有影响——内部抓屏永远抓不到自己，
/// 也不再有「排除标志被外部抹掉 → 自捕获」这一类故障（希沃办公机的 0x0 回读问题）。
/// 用户侧的「截屏时排除本窗口」是另一回事：那是 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)，
/// 管的是系统截图/截图工具能不能截到岛，与本源的内部过滤互不干扰（见 ApplyDisplayAffinity）。
/// </para>
/// <para>
/// 结构：专用 STA 线程上放一个屏幕外（-32000,-32000）的弹出窗口，里面嵌 Magnifier 控件；
/// 每次抓帧在该线程上 MagSetWindowSource 到目标矩形，等 MagImageScalingCallback 把
/// BGRA 位图交回来。Magnification API 要求所有调用都发生在创建控件的那个线程上。
/// </para>
/// </summary>
internal sealed class MagnificationBackdropSource : IBackdropSource
{
    private readonly Window? _window;
    private readonly GlassSettings _settings;

    // LG_NO_EXCLUDE=1：E2E/截图验证专用逃生门。设置开启时 WDA_EXCLUDEFROMCAPTURE 会让
    // 自动化截图工具截不到岛窗口本身，验证脚本需要时可以关掉这条路径。
    private static readonly bool NoExcludeEnv =
        string.Equals(Environment.GetEnvironmentVariable("LG_NO_EXCLUDE"), "1", StringComparison.Ordinal);

    // 用户侧截屏排除（display affinity）状态，仅 mag 线程访问
    private IntPtr _affinityHwnd;
    private bool _affinityApplied;
    private bool _affinityFailLogged;

    private Thread? _thread;
    private uint _threadId;
    private readonly ManualResetEventSlim _threadReady = new(false);
    private volatile bool _initOk;
    private string _initError = string.Empty;

    // 以下成员只在 mag 线程上使用
    private IntPtr _hostHwnd;
    private IntPtr _magHwnd;
    private IntPtr _filteredHwnd;
    private MagNative.MagImageScalingCallback? _callback; // 保持委托存活，防 GC
    private MagNative.WndProcDelegate? _wndProc;

    // 抓帧请求/应答（跨线程）
    private readonly object _gate = new();
    private Win32.RECT _pendingRect;
    private readonly ManualResetEventSlim _frameArrived = new(false);
    private IntPtr _bits = IntPtr.Zero;
    private int _width;
    private int _height;

    private bool _failed;
    private DateTime _retryAt = DateTime.MinValue;
    private string _lastState = string.Empty;

    // 诊断：帧采样与黑帧防护（与旧 BitBlt 源同一套做法）
    private readonly byte[] _prevSample = new byte[FrameSampleSize * FrameSampleSize * 3];
    private byte[] _curSample = new byte[FrameSampleSize * FrameSampleSize * 3];
    private DateTime _lastSampleLog = DateTime.MinValue;
    private const int FrameSampleSize = 16;

    public MagnificationBackdropSource(GlassSettings settings, Window? window)
    {
        _settings = settings;
        _window = window;
        _thread = new Thread(MagThreadMain) { IsBackground = true, Name = "LiquidGlass.MagCapture" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        if (!_threadReady.Wait(TimeSpan.FromSeconds(5)))
        {
            Fail("MagCapture 线程启动超时");
            return;
        }

        if (!_initOk)
        {
            Fail($"MagCapture 初始化失败：{_initError}");
            return;
        }

        Diagnostics.Log("背景源已创建：Magnification API（内部抓屏按窗口过滤；用户截屏排除走 display affinity）");
    }

    public string Name => "实时桌面 (Magnification)";

    public bool IsLive => true;

    public bool HasFailed => _failed;

    private void LogOnce(string message)
    {
        if (_lastState == message)
        {
            return;
        }

        _lastState = message;
        Diagnostics.Log(message);
    }

    public BackdropFrame? Capture(SKRectI screenRect, float renderScaling)
    {
        if (screenRect.Width <= 0 || screenRect.Height <= 0)
        {
            return null;
        }

        if (_failed)
        {
            if (DateTime.UtcNow < _retryAt)
            {
                return null;
            }

            _failed = false;
            Diagnostics.Log("抓屏重试：上次失败已过 3 秒");
        }

        if (!_initOk)
        {
            return null;
        }

        try
        {
            var swCapture = System.Diagnostics.Stopwatch.StartNew();
            // 钳制到虚拟屏幕内；越界带沿用旧做法，用边缘像素复制填充。
            var vsLeft = Win32.GetSystemMetrics(Win32.SmXVirtualScreen);
            var vsTop = Win32.GetSystemMetrics(Win32.SmYVirtualScreen);
            var vsRight = vsLeft + Win32.GetSystemMetrics(Win32.SmCxVirtualScreen);
            var vsBottom = vsTop + Win32.GetSystemMetrics(Win32.SmCyVirtualScreen);
            var left = Math.Max(screenRect.Left, vsLeft);
            var top = Math.Max(screenRect.Top, vsTop);
            var right = Math.Min(screenRect.Right, vsRight);
            var bottom = Math.Min(screenRect.Bottom, vsBottom);
            if (right <= left || bottom <= top)
            {
                LogOnce("抓屏跳过：玻璃完全位于屏幕之外");
                return null;
            }

            // 按完整矩形抓（含越界区），越界部分由复制边带补齐，与旧源行为一致。
            lock (_gate)
            {
                _pendingRect = new Win32.RECT { Left = left, Top = top, Right = right, Bottom = bottom };
                _frameArrived.Reset();
                MagNative.PostThreadMessageW(_threadId, MagNative.WmAppCapture, IntPtr.Zero, IntPtr.Zero);
                if (!_frameArrived.Wait(TimeSpan.FromMilliseconds(300)))
                {
                    LogOnce("抓屏失败：Magnification 回调 300ms 未返回");
                    return null;
                }

                if (_bits == IntPtr.Zero || _width <= 0 || _height <= 0)
                {
                    return null;
                }

                // _bits 里是「有效矩形」的像素（尺寸 = right-left × bottom-top），
                // 若请求矩形部分越界，需要把有效区铺进完整帧再复制边带。
                if (left == screenRect.Left && top == screenRect.Top &&
                    right == screenRect.Right && bottom == screenRect.Bottom)
                {
                    var info0 = new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Premul);
                    var img0 = SKImage.FromPixelCopy(info0, _bits, info0.RowBytes);
                    LogFrameSample(screenRect, renderScaling, swCapture.ElapsedMilliseconds);
                    return img0 == null ? null : new BackdropFrame(img0, screenRect, renderScaling);
                }

                var fullW = screenRect.Width;
                var fullH = screenRect.Height;
                var full = Marshal.AllocHGlobal(fullW * 4 * fullH);
                try
                {
                    // 先把有效区逐行拷进去，再向四边复制。
                    var srcStride = _width * 4;
                    var dstStride = fullW * 4;
                    for (var y = 0; y < _height; y++)
                    {
                        var dstRow = IntPtr.Add(full, (top - screenRect.Top + y) * dstStride + (left - screenRect.Left) * 4);
                        var srcRow = IntPtr.Add(_bits, y * srcStride);
                        var tmp = new byte[srcStride];
                        Marshal.Copy(srcRow, tmp, 0, srcStride);
                        Marshal.Copy(tmp, 0, dstRow, srcStride);
                    }

                    ReplicateEdgeBands(full, fullW, fullH,
                        left - screenRect.Left, top - screenRect.Top, _width, _height);
                    var info1 = new SKImageInfo(fullW, fullH, SKColorType.Bgra8888, SKAlphaType.Premul);
                    var img1 = SKImage.FromPixelCopy(info1, full, info1.RowBytes);
                    LogFrameSample(screenRect, renderScaling, swCapture.ElapsedMilliseconds);
                    return img1 == null ? null : new BackdropFrame(img1, screenRect, renderScaling);
                }
                finally
                {
                    Marshal.FreeHGlobal(full);
                }
            }
        }
        catch (Exception ex)
        {
            Fail($"抓屏异常 {ex.GetType().Name}：{ex.Message}");
            return null;
        }
    }

    /// <summary>mag 线程主函数：建窗口、建控件、消息循环。</summary>
    private void MagThreadMain()
    {
        _threadId = MagNative.GetCurrentThreadId();
        try
        {
            if (!MagNative.MagInitialize())
            {
                _initError = "MagInitialize 失败";
                _threadReady.Set();
                return;
            }

            _callback = OnMagFrame;
            _wndProc = HostWndProc;
            var wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProc);
            var cls = new MagNative.WndClass
            {
                Style = 0,
                lpfnWndProc = wndProcPtr,
                hInstance = MagNative.GetModuleHandleW(null),
                lpszClassName = "LiquidGlassMagHost"
            };
            if (MagNative.RegisterClassW(ref cls) == 0 && Marshal.GetLastWin32Error() != 1410) // 1410 = 类已存在
            {
                _initError = $"RegisterClass 失败 err={Marshal.GetLastWin32Error()}";
                _threadReady.Set();
                return;
            }

            // 宿主必须是「在屏且可见」的窗口，否则 Magnification 引擎永远不派发帧
            // （屏幕外 -32000 方案实测回调零触发）。做成 WS_EX_LAYERED alpha=0 的全透明窗口：
            // 在屏可见、引擎持续更新，但完全不显示；WS_EX_TRANSPARENT 让鼠标穿透，
            // 不会挡住岛和它后面的任何窗口。
            _hostHwnd = MagNative.CreateWindowExW(
                MagNative.WsExToolwindow | MagNative.WsExNoactivate |
                MagNative.WsExLayered | MagNative.WsExTransparent,
                "LiquidGlassMagHost", "LiquidGlassMagHost",
                MagNative.WsPopup | MagNative.WsVisible,
                0, 0, 64, 64,
                IntPtr.Zero, IntPtr.Zero, cls.hInstance, IntPtr.Zero);
            if (_hostHwnd != IntPtr.Zero)
            {
                MagNative.SetLayeredWindowAttributes(_hostHwnd, 0, 0, MagNative.LwaAlpha);
            }
            if (_hostHwnd == IntPtr.Zero)
            {
                _initError = $"CreateWindowEx(host) 失败 err={Marshal.GetLastWin32Error()}";
                _threadReady.Set();
                return;
            }

            _magHwnd = MagNative.CreateWindowExW(0, "Magnifier", "LiquidGlassMag",
                MagNative.WsChild | MagNative.WsVisible,
                0, 0, 64, 64, _hostHwnd, IntPtr.Zero, cls.hInstance, IntPtr.Zero);
            if (_magHwnd == IntPtr.Zero)
            {
                _initError = $"CreateWindowEx(Magnifier) 失败 err={Marshal.GetLastWin32Error()}";
                _threadReady.Set();
                return;
            }

            var identity = MagNative.MagTransform.Identity;
            MagNative.MagSetWindowTransform(_magHwnd, ref identity);

            // 注意：绝不能调 MagShowSystemCursor(false)——它会把整个系统的光标隐藏，
            // 而且状态有粘性（1.3.25 实测事故）。这里显式调 true 兜底，
            // 把任何遗留的隐藏状态掰回显示；缩放回调的位图本身就不含光标。
            MagNative.MagShowSystemCursor(true);
            if (MagNative.MagSetImageScalingCallback(_magHwnd, _callback) == null)
            {
                _initError = "MagSetImageScalingCallback 不可用（需要 Win10 1607+）";
                _threadReady.Set();
                return;
            }

            _initOk = true;
            _threadReady.Set();

            // 消息循环
            while (MagNative.GetMessageW(out var msg, IntPtr.Zero, 0, 0) != IntPtr.Zero)
            {
                if (msg.message == MagNative.WmAppCapture)
                {
                    DoCaptureOnMagThread();
                    continue;
                }

                MagNative.TranslateMessage(ref msg);
                MagNative.DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            _initError = $"{ex.GetType().Name}: {ex.Message}";
            _initOk = false;
            _threadReady.Set();
        }
        finally
        {
            MagNative.MagUninitialize();
        }
    }

    private IntPtr HostWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        return MagNative.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    /// <summary>在 mag 线程上执行一次抓帧。</summary>
    private void DoCaptureOnMagThread()
    {
        var rect = _pendingRect;
        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0)
        {
            _frameArrived.Set();
            return;
        }

        // 刷新过滤列表：岛窗口句柄可能尚未创建或已重建，每帧重新解析。
        var islandHwnd = _window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (islandHwnd != IntPtr.Zero && islandHwnd != _filteredHwnd)
        {
            if (MagNative.MagSetWindowFilterList(_magHwnd, MagNative.MwFiltermodeExclude, 1, new[] { islandHwnd }))
            {
                _filteredHwnd = islandHwnd;
                Diagnostics.Log($"Magnification 已排除岛窗口：0x{islandHwnd:X}（内部抓屏过滤，系统截图不受影响）");
            }
            else
            {
                Diagnostics.Log($"Magnification 过滤列表设置失败 err={Marshal.GetLastWin32Error()}");
            }
        }

        ApplyDisplayAffinity(islandHwnd);

        // 控件尺寸要跟输出尺寸一致（缩放因子 1.0 时输出 = 源矩形尺寸）。
        // 宿主固定在 (0,0) 全透明在屏——别移出屏幕，移出去引擎就停摆。
        SetWindowPosRaw(_hostHwnd, 0, 0, w, h);
        SetWindowPosRaw(_magHwnd, 0, 0, w, h);

        if (!MagNative.MagSetWindowSource(_magHwnd, rect))
        {
            Diagnostics.Log($"MagSetWindowSource 失败 err={Marshal.GetLastWin32Error()}");
            _frameArrived.Set();
            return;
        }

        MagNative.InvalidateRect(_magHwnd, IntPtr.Zero, true);

        // 回调在消息循环里派发：在这里泵消息，直到拿到帧或超时。
        // （注意：回调会置 _frameArrived，这里最多泵 ~250ms）
        var deadline = Environment.TickCount + 250;
        while (Environment.TickCount < deadline && !_frameArrived.IsSet)
        {
            while (MagNative.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, MagNative.PmRemove))
            {
                if (msg.message == MagNative.WmAppCapture)
                {
                    continue; // 重入的请求直接丢弃，本次循环结束后外层会重新发
                }

                MagNative.TranslateMessage(ref msg);
                MagNative.DispatchMessageW(ref msg);
            }

            Thread.Sleep(1);
        }

        // 超时也会返回：_frameArrived 未置位，调用方拿到的是超时 null。
        // 但事件本身可能从未置位——这里补一次 Set 释放等待方。
        _frameArrived.Set();
    }

    /// <summary>
    /// 用户侧「截屏时排除本窗口」：开启时给岛窗口挂 WDA_EXCLUDEFROMCAPTURE，
    /// 系统截图/截图工具/PrintScreen 截不到岛；关闭时还原 WDA_NONE，截图正常。
    /// 与上面的 Magnification 内部过滤是两条独立路径，互不影响。
    /// 外部软件会以秒级节奏抹除该标志（1.3.16 实锤），所以每帧回读、被抹就重挂。
    /// 仅 mag 线程调用。
    /// </summary>
    private void ApplyDisplayAffinity(IntPtr islandHwnd)
    {
        if (islandHwnd == IntPtr.Zero || NoExcludeEnv)
        {
            return;
        }

        if (_settings.ExcludeWindowFromCapture)
        {
            Win32.GetWindowDisplayAffinity(islandHwnd, out var current);
            if (current == Win32.WdaExcludeFromCapture)
            {
                _affinityHwnd = islandHwnd;
                _affinityApplied = true;
                return;
            }

            if (Win32.SetWindowDisplayAffinity(islandHwnd, Win32.WdaExcludeFromCapture))
            {
                _affinityHwnd = islandHwnd;
                _affinityApplied = true;
                _affinityFailLogged = false;
                Diagnostics.Log($"截屏排除已生效：0x{islandHwnd:X}（系统截图截不到岛；玻璃抓屏走 Magnification 不受影响）");
            }
            else if (!_affinityFailLogged)
            {
                _affinityFailLogged = true;
                Diagnostics.Log($"截屏排除设置失败 err={Marshal.GetLastWin32Error()}（远程会话下可能不生效）");
            }
        }
        else if (_affinityApplied)
        {
            Win32.SetWindowDisplayAffinity(_affinityHwnd, Win32.WdaNone);
            _affinityApplied = false;
            Diagnostics.Log("截屏排除已关闭：系统截图可正常截到岛");
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    private static void SetWindowPosRaw(IntPtr hwnd, int x, int y, int w, int h)
    {
        SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0010 /*SWP_NOACTIVATE*/);
    }

    /// <summary>Magnification 引擎回调：拿到源矩形的 BGRA 位图。</summary>
    private void OnMagFrame(IntPtr hwnd,
        IntPtr srcdata, MagNative.MagImageHeader srcheader,
        IntPtr destdata, MagNative.MagImageHeader destheader,
        Win32.RECT unclipped, Win32.RECT clipped, IntPtr dirty)
    {
        try
        {
            if (srcdata == IntPtr.Zero || srcheader.Width <= 0 || srcheader.Height <= 0)
            {
                return;
            }

            // Magnification 实际下发的是预乘 BGRA（PBGRA）；BGRA 也兼容收下。
            if (srcheader.Format != MagNative.PixelFormat32BppBgra &&
                srcheader.Format != MagNative.PixelFormat32BppPbgra)
            {
                LogOnce($"Magnification 像素格式非 BGRA32/PBGRA32：{srcheader.Format}");
                return;
            }

            var w = Math.Min(srcheader.Width, _pendingRect.Right - _pendingRect.Left);
            var h = Math.Min(srcheader.Height, _pendingRect.Bottom - _pendingRect.Top);
            EnsureBits(w, h);

            var srcStride = srcheader.Stride > 0 ? srcheader.Stride : srcheader.Width * 4;
            var srcBase = IntPtr.Add(srcdata, srcheader.Offset);
            var row = new byte[w * 4];
            for (var y = 0; y < h; y++)
            {
                Marshal.Copy(IntPtr.Add(srcBase, y * srcStride), row, 0, w * 4);
                Marshal.Copy(row, 0, IntPtr.Add(_bits, y * w * 4), w * 4);
            }

            _width = w;
            _height = h;
            _frameArrived.Set();
        }
        catch (Exception ex)
        {
            LogOnce($"Magnification 回调异常：{ex.GetType().Name} {ex.Message}");
        }
    }

    private void EnsureBits(int w, int h)
    {
        if (_bits != IntPtr.Zero && _width == w && _height == h)
        {
            return;
        }

        if (_bits != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_bits);
        }

        _bits = Marshal.AllocHGlobal(w * 4 * h);
        _width = w;
        _height = h;
    }

    /// <summary>把有效区之外的边缘带用边缘像素逐行/逐列复制填满（与旧 BitBlt 源同一套）。</summary>
    private static void ReplicateEdgeBands(IntPtr bits, int width, int height,
        int validX, int validY, int validW, int validH)
    {
        var stride = width * 4;
        var row = new byte[stride];
        for (var y = 0; y < validY; y++)
        {
            Marshal.Copy(IntPtr.Add(bits, validY * stride), row, 0, stride);
            Marshal.Copy(row, 0, IntPtr.Add(bits, y * stride), stride);
        }

        for (var y = validY + validH; y < height; y++)
        {
            Marshal.Copy(IntPtr.Add(bits, (validY + validH - 1) * stride), row, 0, stride);
            Marshal.Copy(row, 0, IntPtr.Add(bits, y * stride), stride);
        }

        if (validX <= 0 && validX + validW >= width)
        {
            return;
        }

        var px = new byte[4];
        for (var y = 0; y < height; y++)
        {
            var line = bits + y * stride;
            if (validX > 0)
            {
                Marshal.Copy(line + validX * 4, px, 0, 4);
                for (var x = 0; x < validX; x++)
                {
                    Marshal.Copy(px, 0, line + x * 4, 4);
                }
            }

            if (validX + validW < width)
            {
                Marshal.Copy(line + (validX + validW - 1) * 4, px, 0, 4);
                for (var x = validX + validW; x < width; x++)
                {
                    Marshal.Copy(px, 0, line + x * 4, 4);
                }
            }
        }
    }

    /// <summary>记录抓取区域的帧间变化（与旧源相同：2 秒节流、16×16 网格平均绝对差）。</summary>
    private void LogFrameSample(SKRectI screenRect, float renderScaling, long captureMs)
    {
        if (_bits == IntPtr.Zero || _width <= 0 || _height <= 0)
        {
            return;
        }

        var now = DateTime.Now;
        if ((now - _lastSampleLog).TotalSeconds < 2)
        {
            return;
        }

        _lastSampleLog = now;
        try
        {
            long diff = 0;
            var index = 0;
            for (var gy = 0; gy < FrameSampleSize; gy++)
            {
                var py = (int)((gy + 0.5) * _height / FrameSampleSize);
                for (var gx = 0; gx < FrameSampleSize; gx++)
                {
                    var px = (int)((gx + 0.5) * _width / FrameSampleSize);
                    var offset = py * _width * 4 + px * 4;
                    var b = Marshal.ReadByte(_bits, offset);
                    var g = Marshal.ReadByte(_bits, offset + 1);
                    var r = Marshal.ReadByte(_bits, offset + 2);

                    _curSample[index++] = b;
                    _curSample[index++] = g;
                    _curSample[index++] = r;

                    diff += Math.Abs(b - _prevSample[index - 3]);
                    diff += Math.Abs(g - _prevSample[index - 2]);
                    diff += Math.Abs(r - _prevSample[index - 1]);
                }
            }

            var mean = diff / (double)(FrameSampleSize * FrameSampleSize * 3);
            Array.Copy(_curSample, _prevSample, _curSample.Length);
            Diagnostics.Log($"抓屏成功 屏幕=({screenRect.Left},{screenRect.Top}) {screenRect.Width}×{screenRect.Height}，画面变化量 {mean:F1}，抓屏耗时 {captureMs}ms，渲染比例={renderScaling:F3}");
        }
        catch (Exception ex)
        {
            LogOnce($"帧采样异常（已吞）：{ex.GetType().Name} {ex.Message}");
        }
    }

    private void Fail(string message)
    {
        _failed = true;
        _retryAt = DateTime.UtcNow.AddSeconds(3);
        Diagnostics.Log(message);
    }

    public void Dispose()
    {
        // 还原用户侧截屏排除标志，别把它留在岛窗口上
        if (_affinityApplied && _affinityHwnd != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            Win32.SetWindowDisplayAffinity(_affinityHwnd, Win32.WdaNone);
            _affinityApplied = false;
        }

        _initOk = false;
        if (_threadId != 0)
        {
            MagNative.PostThreadMessageW(_threadId, MagNative.WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        if (_thread != null && !_thread.Join(TimeSpan.FromSeconds(2)))
        {
            // 线程没退也不阻塞主程序退出；IsBackground=true 会随进程结束。
        }

        if (_bits != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_bits);
            _bits = IntPtr.Zero;
        }
    }
}
