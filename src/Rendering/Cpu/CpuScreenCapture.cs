using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls;
using ClassIsland.LiquidGlass.Interop;

namespace ClassIsland.LiquidGlass.Rendering.Cpu;

/// <summary>
/// CPU 渲染路径用的抓屏：基于 Windows Magnification API 的实时桌面背景源。
/// <para>
/// 通过 <c>MagSetWindowFilterList(MwFiltermodeExclude)</c> 在引擎内部把岛窗口剔掉——
/// 这只是「插件自己抓屏」的过滤，不会影响系统截图/截图工具，因此 CPU 路径的玻璃**可以被录屏和截图拍到**
/// （与 DComp 分层窗口相反，DComp 只能用 WDA_EXCLUDEFROMCAPTURE 把整个窗口排除出捕获）。
/// 也正因为不挂 display affinity，抓屏源里永远只有桌面，不会抓到自己形成反馈。
/// </para>
/// <para>
/// 结构沿用旧 CPU 路径：专用 STA 线程上放一个全透明（alpha=0、鼠标穿透）的在屏弹出窗口，
/// 内嵌 Magnifier 控件；每次抓帧在该线程上 MagSetWindowSource 到目标矩形，
/// 等 MagImageScalingCallback 把 BGRA 位图交回来。Magnification API 要求所有调用都发生在创建控件的那个线程上。
/// </para>
/// </summary>
internal sealed class CpuScreenCapture : IDisposable
{
    private readonly Window? _window;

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
    // 仅在成功收到一次新的回调帧时递增；失败/超时不会递增，Capture 据此拒绝复用旧帧。
    private long _frameSerial;
    private volatile bool _awaitingFrame;

    // 抓屏结果（BGRA，行主序，stride = FrameWidth*4），复用同一块缓冲
    private byte[] _frame = Array.Empty<byte>();
    private int _frameW;
    private int _frameH;

    private long _captureCount;
    private long _captureFailCount;
    private long _totalCaptureMs;
    private DateTime _lastStatLog = DateTime.MinValue;
    private string _lastState = string.Empty;

    public CpuScreenCapture(Window? window)
    {
        _window = window;
        _thread = new Thread(MagThreadMain) { IsBackground = true, Name = "LiquidGlass.CpuCapture" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        if (!_threadReady.Wait(TimeSpan.FromSeconds(5)))
        {
            _initError = "MagCapture 线程启动超时";
            return;
        }

        if (!_initOk)
        {
            Diagnostics.Log($"[CPU] 抓屏初始化失败：{_initError}");
            return;
        }

        Diagnostics.Log("[CPU] 抓屏已就绪：Magnification API（引擎内部过滤岛窗口，不挂截屏排除，玻璃可被录屏拍到）");
    }

    public bool IsReady => _initOk;
    public string Error => _initError;

    /// <summary>最近一帧：BGRA、行主序、自上而下，stride = FrameWidth*4。</summary>
    public byte[] Frame => _frame;
    public int FrameWidth => _frameW;
    public int FrameHeight => _frameH;
    public long CaptureCount => _captureCount;
    public long CaptureFailCount => _captureFailCount;

    private void LogOnce(string message)
    {
        if (_lastState == message)
        {
            return;
        }

        _lastState = message;
        Diagnostics.Log("[CPU] " + message);
    }

    /// <summary>
    /// 抓取屏幕矩形（物理像素，屏幕坐标）。成功返回 true，像素在 <see cref="Frame"/>；
    /// 请求矩形部分越界时，越界带用边缘像素复制补齐。
    /// </summary>
    public bool Capture(int screenLeft, int screenTop, int screenWidth, int screenHeight)
    {
        if (!_initOk || screenWidth <= 0 || screenHeight <= 0)
        {
            return false;
        }

        try
        {
            var swCapture = System.Diagnostics.Stopwatch.StartNew();
            var vsLeft = Win32.GetSystemMetrics(Win32.SmXVirtualScreen);
            var vsTop = Win32.GetSystemMetrics(Win32.SmYVirtualScreen);
            var vsRight = vsLeft + Win32.GetSystemMetrics(Win32.SmCxVirtualScreen);
            var vsBottom = vsTop + Win32.GetSystemMetrics(Win32.SmCyVirtualScreen);
            var screenRight = screenLeft + screenWidth;
            var screenBottom = screenTop + screenHeight;
            var left = Math.Max(screenLeft, vsLeft);
            var top = Math.Max(screenTop, vsTop);
            var right = Math.Min(screenRight, vsRight);
            var bottom = Math.Min(screenBottom, vsBottom);
            if (right <= left || bottom <= top)
            {
                LogOnce("抓屏跳过：玻璃完全位于屏幕之外");
                _captureFailCount++;
                return false;
            }

            lock (_gate)
            {
                _pendingRect = new Win32.RECT { Left = left, Top = top, Right = right, Bottom = bottom };
                var serialBefore = Interlocked.Read(ref _frameSerial);
                _frameArrived.Reset();
                _awaitingFrame = true;
                MagNative.PostThreadMessageW(_threadId, MagNative.WmAppCapture, IntPtr.Zero, IntPtr.Zero);
                if (!_frameArrived.Wait(TimeSpan.FromMilliseconds(300)))
                {
                    _awaitingFrame = false;
                    LogOnce("抓屏失败：Magnification 回调 300ms 未返回");
                    _captureFailCount++;
                    return false;
                }

                _awaitingFrame = false;
                var gotNewFrame = Interlocked.Read(ref _frameSerial) != serialBefore;
                if (!gotNewFrame || _bits == IntPtr.Zero || _width <= 0 || _height <= 0)
                {
                    // MagSetWindowSource 失败/回调失败/超时都会走到这里：绝不再把上一帧的 _bits 当新帧复制。
                    _captureFailCount++;
                    return false;
                }

                EnsureFrame(screenWidth, screenHeight);
                _frameW = screenWidth;
                _frameH = screenHeight;

                // 有效区在请求矩形中的偏移
                var ox = left - screenLeft;
                var oy = top - screenTop;
                var copyW = Math.Min(_width, screenWidth - ox);
                var copyH = Math.Min(_height, screenHeight - oy);
                var srcStride = _width * 4;
                var dstStride = screenWidth * 4;
                var rowBytes = copyW * 4;
                var row = new byte[rowBytes];
                for (var y = 0; y < copyH; y++)
                {
                    Marshal.Copy(IntPtr.Add(_bits, y * srcStride), row, 0, rowBytes);
                    Buffer.BlockCopy(row, 0, _frame, (oy + y) * dstStride + ox * 4, rowBytes);
                }

                ReplicateEdgeBands(_frame, screenWidth, screenHeight, ox, oy, copyW, copyH);

                _captureCount++;
                _totalCaptureMs += swCapture.ElapsedMilliseconds;
                LogStats(swCapture.ElapsedMilliseconds);
                return true;
            }
        }
        catch (Exception ex)
        {
            LogOnce($"抓屏异常 {ex.GetType().Name}：{ex.Message}");
            _captureFailCount++;
            return false;
        }
    }

    private void EnsureFrame(int w, int h)
    {
        var need = w * 4 * h;
        if (_frame.Length < need)
        {
            _frame = new byte[need];
        }
    }

    /// <summary>把有效区之外的边缘带用边缘像素逐行/逐列复制填满。</summary>
    private static void ReplicateEdgeBands(byte[] buf, int width, int height,
        int validX, int validY, int validW, int validH)
    {
        var stride = width * 4;
        // 上/下
        for (var y = 0; y < validY; y++)
        {
            Buffer.BlockCopy(buf, validY * stride, buf, y * stride, stride);
        }

        for (var y = validY + validH; y < height; y++)
        {
            Buffer.BlockCopy(buf, (validY + validH - 1) * stride, buf, y * stride, stride);
        }

        if (validX <= 0 && validX + validW >= width)
        {
            return;
        }

        for (var y = 0; y < height; y++)
        {
            var line = y * stride;
            if (validX > 0)
            {
                var px = line + validX * 4;
                for (var x = 0; x < validX; x++)
                {
                    Buffer.BlockCopy(buf, px, buf, line + x * 4, 4);
                }
            }

            if (validX + validW < width)
            {
                var px = line + (validX + validW - 1) * 4;
                for (var x = validX + validW; x < width; x++)
                {
                    Buffer.BlockCopy(buf, px, buf, line + x * 4, 4);
                }
            }
        }
    }

    private void LogStats(long captureMs)
    {
        var now = DateTime.Now;
        if ((now - _lastStatLog).TotalSeconds < 5)
        {
            return;
        }

        _lastStatLog = now;
        var avg = _captureCount > 0 ? _totalCaptureMs / (double)_captureCount : 0;
        Diagnostics.Log($"[CPU] 抓屏 帧={_captureCount} 失败={_captureFailCount} 最近耗时={captureMs}ms 平均={avg:F1}ms");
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
                lpszClassName = "LiquidGlassCpuMagHost"
            };
            if (MagNative.RegisterClassW(ref cls) == 0 && Marshal.GetLastWin32Error() != 1410) // 1410 = 类已存在
            {
                _initError = $"RegisterClass 失败 err={Marshal.GetLastWin32Error()}";
                _threadReady.Set();
                return;
            }

            // 宿主必须是「在屏且可见」的窗口，否则 Magnification 引擎永远不派发帧。
            // 做成 WS_EX_LAYERED alpha=0 的全透明窗口：在屏可见、引擎持续更新，但完全不显示；
            // WS_EX_TRANSPARENT 让鼠标穿透，不会挡住岛和它后面的任何窗口。
            _hostHwnd = MagNative.CreateWindowExW(
                MagNative.WsExToolwindow | MagNative.WsExNoactivate |
                MagNative.WsExLayered | MagNative.WsExTransparent,
                "LiquidGlassCpuMagHost", "LiquidGlassCpuMagHost",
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

            _magHwnd = MagNative.CreateWindowExW(0, "Magnifier", "LiquidGlassCpuMag",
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

            // 绝不能调 MagShowSystemCursor(false)——它会把整个系统的光标隐藏且有粘性。
            MagNative.MagShowSystemCursor(true);
            if (MagNative.MagSetImageScalingCallback(_magHwnd, _callback) == null)
            {
                _initError = "MagSetImageScalingCallback 不可用（需要 Win10 1607+）";
                _threadReady.Set();
                return;
            }

            _initOk = true;
            _threadReady.Set();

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
            _awaitingFrame = false;
            _frameArrived.Set();
            return;
        }

        // 刷新过滤列表：岛窗口句柄可能尚未创建或已重建，每帧重新解析。
        // 这是从 mag 线程读宿主的平台句柄：只取原生字段，异常时按 0 处理（下帧再试）。
        var islandHwnd = IntPtr.Zero;
        try
        {
            islandHwnd = _window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        }
        catch
        {
            // ignored
        }
        if (islandHwnd != IntPtr.Zero && islandHwnd != _filteredHwnd)
        {
            if (MagNative.MagSetWindowFilterList(_magHwnd, MagNative.MwFiltermodeExclude, 1, new[] { islandHwnd }))
            {
                _filteredHwnd = islandHwnd;
                Diagnostics.Log($"[CPU] Magnification 已过滤岛窗口：0x{islandHwnd:X}（仅内部抓屏过滤，不影响系统截图）");
            }
            else
            {
                Diagnostics.Log($"[CPU] Magnification 过滤列表设置失败 err={Marshal.GetLastWin32Error()}");
            }
        }

        // 注意：这里刻意不设置 WDA_EXCLUDEFROMCAPTURE（截屏排除）。
        // 抓屏靠引擎内部过滤，系统截图/录屏应当能拍到 CPU 路径画出来的玻璃。
        SetWindowPosRaw(_hostHwnd, 0, 0, w, h);
        SetWindowPosRaw(_magHwnd, 0, 0, w, h);

        if (!MagNative.MagSetWindowSource(_magHwnd, rect))
        {
            Diagnostics.Log($"[CPU] MagSetWindowSource 失败 err={Marshal.GetLastWin32Error()}");
            _awaitingFrame = false;
            _frameArrived.Set();
            return;
        }

        MagNative.InvalidateRect(_magHwnd, IntPtr.Zero, true);

        // 回调在消息循环里派发：在这里泵消息，直到拿到帧或超时。
        // 用 Stopwatch 而不是 Environment.TickCount：后者在系统运行约 24.8 天时会回绕，加法窗口判断会失效。
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < 250 && !_frameArrived.IsSet)
        {
            while (MagNative.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, MagNative.PmRemove))
            {
                if (msg.message == MagNative.WmAppCapture)
                {
                    continue;
                }

                MagNative.TranslateMessage(ref msg);
                MagNative.DispatchMessageW(ref msg);
            }

            Thread.Sleep(1);
        }

        if (!_frameArrived.IsSet)
        {
            _awaitingFrame = false;
        }
        _frameArrived.Set();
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
            if (!_awaitingFrame || srcdata == IntPtr.Zero || srcheader.Width <= 0 || srcheader.Height <= 0)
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
            _awaitingFrame = false;
            Interlocked.Increment(ref _frameSerial);
            _frameArrived.Set();
        }
        catch (Exception ex)
        {
            _awaitingFrame = false;
            LogOnce($"Magnification 回调异常：{ex.GetType().Name} {ex.Message}");
            _frameArrived.Set();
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

    public void Dispose()
    {
        _initOk = false;
        if (_threadId != 0)
        {
            MagNative.PostThreadMessageW(_threadId, MagNative.WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        _thread?.Join(TimeSpan.FromSeconds(2));

        if (_bits != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_bits);
            _bits = IntPtr.Zero;
        }
    }
}