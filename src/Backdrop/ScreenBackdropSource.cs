using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using ClassIsland.LiquidGlass.Interop;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Backdrop;

/// <summary>
/// 实时截取窗口背后的桌面像素（Windows）。
/// <para>
/// 与 AndroidLiquidGlass 的 LayerBackdrop 等价：折射需要真实的背景内容，
/// 因此用 BitBlt 从屏幕 DC 抓取窗口所在区域的画面；
/// 同时通过 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) 把主窗口自身从捕获中排除，
/// 否则会截到自己，产生无限递归的画面。
/// </para>
/// <para>
/// 排除未确认生效时不抓屏：句柄未就绪、远程桌面会话、调用失败、
/// 以及调用后回读到的值与排除标志不符，都视为未生效。
/// </para>
/// </summary>
internal sealed class ScreenBackdropSource : IBackdropSource
{
    private readonly Window? _window;
    private readonly bool _excludeWindow;

    private IntPtr _windowHandle;
    private IntPtr _desktopDc;
    private IntPtr _memoryDc;
    private IntPtr _bitmap;
    private IntPtr _bits;
    private int _width;
    private int _height;
    private bool _affinityApplied;

    /// <summary>排除状态回读校验的周期（秒）。驱动复位、拓扑变化、第三方挂钩
    /// 都会在不换窗口句柄的前提下抹掉 SetWindowDisplayAffinity，必须定期回读。</summary>
    private const double AffinityRecheckSeconds = 2;
    private DateTime _lastAffinityCheck = DateTime.MinValue;

    private bool _failed;
    private Win32.BitmapInfo _bitmapInfo;

    // 诊断：采样上一帧的平均色，用于判断背景是否持续变化。
    private readonly byte[] _prevSample = new byte[FrameSampleSize * 3];
    private readonly byte[] _curSample = new byte[FrameSampleSize * 3];
    private DateTime _lastSampleLog = DateTime.MinValue;
    private string _lastState = string.Empty;
    private const int FrameSampleSize = 16;

    public ScreenBackdropSource(Window? window, bool excludeWindow)
    {
        _window = window;
        _excludeWindow = excludeWindow;
        LogOnce($"背景源已创建，排除自身窗口={(_excludeWindow ? "是" : "否")}");
    }

    public string Name => "实时桌面";

    public bool IsLive => true;

    public bool HasFailed => _failed;

    /// <summary>同一状态只记一次，避免逐帧刷屏。</summary>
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

        // 失败后不是永久放弃：限时重试。驱动/会话状态恢复后抓屏自己就能好，
        // 永久闩锁只会让玻璃永远定格在第一帧。
        if (_failed)
        {
            if (DateTime.UtcNow < _retryAt)
            {
                return null;
            }

            _failed = false;
            _affinityApplied = false;
            Diagnostics.Log("抓屏重试：上次失败已过 3 秒，重新检查排除状态");
        }

        try
        {
            if (!EnsureAffinity())
            {
                return null;
            }

            // 截取范围钳制到虚拟屏幕（所有显示器并集）内。源坐标在屏幕外时 BitBlt
            // 读到的是未定义的帧缓冲内容（黑块、条纹或上一帧残影），玻璃贴屏幕上沿时
            // 上沿每一帧都会踩到；钳制后越界部分保持全零，折射采样到的是透明边。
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

            EnsureResources(screenRect.Width, screenRect.Height);

            if (_desktopDc == IntPtr.Zero)
            {
                _desktopDc = Win32.GetDC(IntPtr.Zero);
            }

            // 先把整幅缓冲清零：屏幕外的那一圈不允许把未定义内容喂给折射。
            var totalBytes = _width * _height * 4;
            if (_zeroBuffer == null || _zeroBuffer.Length < totalBytes)
            {
                _zeroBuffer = new byte[totalBytes];
            }

            Marshal.Copy(_zeroBuffer, 0, _bits, totalBytes);

            if (!Win32.BitBlt(_memoryDc, left - screenRect.Left, top - screenRect.Top,
                    right - left, bottom - top,
                    _desktopDc, left, top, Win32.SrcCopy | Win32.CaptureBlt))
            {
                LogOnce("抓屏失败：BitBlt 未完成");
                return null;
            }

            // BitBlt 画进的是 DDB，必须在每帧 BitBlt 之后再把像素搬到我们自己的缓冲区，
            // 否则 CPU 端读到的永远是第一帧。
            if (Win32.GetDIBits(_memoryDc, _bitmap, 0, (uint)_height, _bits, ref _bitmapInfo, 0) == 0)
            {
                LogOnce("抓屏失败：GetDIBits 未返回像素");
                return null;
            }

            var info = new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var image = SKImage.FromPixelCopy(info, _bits, info.RowBytes);
            LogFrameSample(screenRect);
            return image == null ? null : new BackdropFrame(image, screenRect, renderScaling);
        }
        catch (Exception ex)
        {
            Fail($"抓屏异常 {ex.GetType().Name}：{ex.Message}");
            return null;
        }
    }

    private byte[] _zeroBuffer = Array.Empty<byte>();
    private DateTime _retryAt = DateTime.MinValue;

    /// <summary>进入失败状态：本帧及之后的若干秒不再抓屏，到点自动重试。</summary>
    private void Fail(string message)
    {
        _failed = true;
        _retryAt = DateTime.UtcNow.AddSeconds(3);
        Diagnostics.Log(message);
    }

    /// <summary>
    /// 记录抓取区域的帧间变化：窗口与桌面都不动时该值应接近 0，
    /// 若持续偏大而画面本身静止，说明抓回来的内容在自行变化（自捕获的典型特征）。
    /// </summary>
    private void LogFrameSample(SKRectI screenRect)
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
            // 记绝对屏幕坐标：玻璃内容相对窗口错位 / 整窗意外移动时，靠这一行定位。
            Diagnostics.Log($"抓屏成功 屏幕=({screenRect.Left},{screenRect.Top}) {screenRect.Width}×{screenRect.Height}，画面变化量 {mean:F1}");
        }
        catch
        {
            // 采样失败不影响抓屏。
        }
    }

    /// <summary>
    /// 确认本窗口已从捕获中排除。返回 false 表示本帧不能抓屏。
    /// </summary>
    private bool EnsureAffinity()
    {
        if (!OperatingSystem.IsWindows())
        {
            LogOnce("当前不是 Windows 系统，不进行窗口排除");
            return false;
        }

        if (!_excludeWindow)
        {
            LogOnce("设置中已关闭窗口排除");
            return true;
        }

        // 窗口句柄可能尚未创建，也可能在窗口重建后变化，因此每次抓帧重新解析，
        // 不在构造时固定。取不到就本帧跳过，等窗口真正就绪后再试。
        var handle = _window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            LogOnce("窗口句柄尚未就绪，本帧跳过");
            return false;
        }

        // 排除状态会被外部悄悄重置（显卡驱动复位、显示器拓扑变化、录屏软件挂钩），
        // 只信一次回读等于裸奔：句柄变化或每 2 秒回读一次，丢了就当场重设并记日志。
        var now = DateTime.UtcNow;
        var revalidate = _affinityApplied && handle == _windowHandle &&
                         (now - _lastAffinityCheck).TotalSeconds >= AffinityRecheckSeconds;
        if (_affinityApplied && handle == _windowHandle && !revalidate)
        {
            return true;
        }
        _lastAffinityCheck = now;
        var hadAffinity = _affinityApplied && handle == _windowHandle;

        _affinityApplied = false;

        // 远程桌面会话下 WDA_EXCLUDEFROMCAPTURE 不生效，抓回来仍是叠加了自身的画面。
        if (Win32.GetSystemMetrics(Win32.SmRemoteSession) != 0)
        {
            Fail("窗口排除失败：当前为远程桌面会话");
            return false;
        }

        // 定期检查且状态还在就不动它，免得无谓的系统调用和日志。
        Win32.GetWindowDisplayAffinity(handle, out var current);
        if (hadAffinity && current == Win32.WdaExcludeFromCapture)
        {
            _affinityApplied = true;
            return true;
        }

        if (hadAffinity)
        {
            // 这就是"玻璃里有自己"的现行犯：上一轮回读还是排除状态，现在没了。
            Diagnostics.Log($"窗口排除状态丢失：回读 0x{current:X}，重新设置");
        }

        // 排除失败时绝不能继续抓屏：那会把窗口自身（连同上一帧玻璃和文字）截回来，
        // 逐帧叠加成灰块 / 重影。
        var setOk = Win32.SetWindowDisplayAffinity(handle, Win32.WdaExcludeFromCapture);
        Win32.GetWindowDisplayAffinity(handle, out var actual);
        if (!setOk)
        {
            Fail($"窗口排除失败：SetWindowDisplayAffinity 返回失败，回读值 0x{actual:X}");
            return false;
        }

        // 调用成功不等于系统执行了，回读确认值确实是排除标志。
        if (actual != Win32.WdaExcludeFromCapture)
        {
            Fail($"窗口排除失败：回读值 0x{actual:X}，期望 0x{Win32.WdaExcludeFromCapture:X}");
            return false;
        }

        _windowHandle = handle;
        _affinityApplied = true;
        Diagnostics.Log($"窗口排除成功：句柄 0x{handle:X}，回读值 0x{actual:X}");

        // 分层窗口与无重定向位图的窗口不进入 GDI 前台缓冲，BitBlt 抓屏幕时天然看不到自己；
        // 普通窗口则必须靠上面的排除标志。记录该状态，便于定位"排除成功却仍抓到自己"。
        var exStyle = Win32.GetWindowLongW(handle, Win32.GwlExStyle);
        var layered = (exStyle & Win32.WsExLayered) != 0;
        var noRedirection = (exStyle & Win32.WsExNoRedirectionBitmap) != 0;
        Diagnostics.Log($"窗口样式：0x{exStyle:X8}，分层窗口={(layered ? "是" : "否")}，无重定向位图={(noRedirection ? "是" : "否")}");
        return true;
    }

    private void EnsureResources(int width, int height)
    {
        if (_width == width && _height == height && _memoryDc != IntPtr.Zero)
        {
            return;
        }

        ReleaseResources();

        if (_desktopDc == IntPtr.Zero)
        {
            _desktopDc = Win32.GetDC(IntPtr.Zero);
        }

        _memoryDc = Win32.CreateCompatibleDC(_desktopDc);
        _bitmap = Win32.CreateCompatibleBitmap(_desktopDc, width, height);
        Win32.SelectObject(_memoryDc, _bitmap);

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        _bits = Marshal.AllocHGlobal(info.RowBytes * height);
        _width = width;
        _height = height;

        _bitmapInfo = new Win32.BitmapInfo
        {
            Header = new Win32.BitmapInfoHeader
            {
                Size = Marshal.SizeOf<Win32.BitmapInfoHeader>(),
                Width = width,
                Height = -height, // 负数表示自上而下
                Planes = 1,
                BitCount = 32,
                Compression = 0 // BI_RGB
            }
        };

    }

    private void ReleaseResources()
    {
        if (_bitmap != IntPtr.Zero)
        {
            Win32.DeleteObject(_bitmap);
            _bitmap = IntPtr.Zero;
        }
        if (_memoryDc != IntPtr.Zero)
        {
            Win32.DeleteDC(_memoryDc);
            _memoryDc = IntPtr.Zero;
        }
        if (_bits != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_bits);
            _bits = IntPtr.Zero;
        }
        _width = 0;
        _height = 0;
    }

    public void Dispose()
    {
        ReleaseResources();
        if (_desktopDc != IntPtr.Zero)
        {
            Win32.ReleaseDC(IntPtr.Zero, _desktopDc);
            _desktopDc = IntPtr.Zero;
        }

        if (_affinityApplied && _windowHandle != IntPtr.Zero && OperatingSystem.IsWindows())
        {
            Win32.SetWindowDisplayAffinity(_windowHandle, Win32.WdaNone);
            _affinityApplied = false;
        }
    }
}
