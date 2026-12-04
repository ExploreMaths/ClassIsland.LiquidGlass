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

    private bool _failed;
    private Win32.BitmapInfo _bitmapInfo;

    // 诊断：采样上一帧的平均色，用于判断背景是否持续变化。
    // 注意：采样网格是 FrameSampleSize² 个点、每点 3 字节（BGR），
    // 容量必须是 FrameSampleSize*FrameSampleSize*3——写成 *3 会让每次采样越界、
    // 被静默吞掉，「抓屏成功」永远打不出来（1.3.16~1.3.19 的实测教训）。
    private readonly byte[] _prevSample = new byte[FrameSampleSize * FrameSampleSize * 3];
    private readonly byte[] _curSample = new byte[FrameSampleSize * FrameSampleSize * 3];
    private DateTime _lastSampleLog = DateTime.MinValue;
    private string _lastState = string.Empty;
    private const int FrameSampleSize = 16;

    public ScreenBackdropSource(Window? window, bool excludeWindow)
    {
        _window = window;
        // LG_NO_EXCLUDE=1：E2E/截图验证专用逃生门。WDA_EXCLUDEFROMCAPTURE 会让
        // BitBlt 截屏也看不到主窗口，CI 里永远拍不到岛屿；测试环境下跳过排除，
        // 代价是背景可能把岛屿自身抓回去（仅影响测试环境）。
        _excludeWindow = excludeWindow && Environment.GetEnvironmentVariable("LG_NO_EXCLUDE") != "1";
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

            // 屏幕外的那一圈不做清零（1.3.15 的清零会让贴边图标的折射出现黑带断层），
            // 而是用最近的有效边缘像素向外延伸：内容确定、无黑带，和上游"碰巧是正常的"
            // 旧帧残留观感一致，还没有旧帧残影的滞后。
            if (left > screenRect.Left || top > screenRect.Top ||
                right < screenRect.Right || bottom < screenRect.Bottom)
            {
                LogOnce("抓屏：玻璃部分在屏幕外，越界带已用边缘像素填充");
                ReplicateEdgeBands(_bits, _width, _height,
                    left - screenRect.Left, top - screenRect.Top, right - left, bottom - top);
            }

            var info = new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var image = SKImage.FromPixelCopy(info, _bits, info.RowBytes);
            LogFrameSample(screenRect, renderScaling);
            return image == null ? null : new BackdropFrame(image, screenRect, renderScaling);
        }
        catch (Exception ex)
        {
            Fail($"抓屏异常 {ex.GetType().Name}：{ex.Message}");
            return null;
        }
    }

    private DateTime _retryAt = DateTime.MinValue;

    /// <summary>把有效区（BitBlt 实际写入的矩形）之外的边缘带用边缘像素逐行/逐列复制填满，
    /// 保证折射采样到屏幕外区域时看到的是确定的、与画面连续的内容。</summary>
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
    private void LogFrameSample(SKRectI screenRect, float renderScaling)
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
            Diagnostics.Log($"抓屏成功 屏幕=({screenRect.Left},{screenRect.Top}) {screenRect.Width}×{screenRect.Height}，画面变化量 {mean:F1}，渲染比例={renderScaling:F3}");

            // 坐标三方核对：捕获矩形（PointToScreen 空间）vs 客户区实际屏幕位置（Win32 物理）。
            // 两者之差应恒等于补边 pad（±1px 取整）。若随 ClassIsland 缩放档位跳变 → 坐标空间撒谎，抓到现行。
            if (_windowHandle != IntPtr.Zero &&
                Win32.GetClientRect(_windowHandle, out var clientRect) && clientRect.Right > 0)
            {
                var pt = new Win32.POINT { X = 0, Y = 0 };
                if (Win32.ClientToScreen(_windowHandle, ref pt))
                {
                    Diagnostics.Log($"坐标核对：客户区屏幕原点=({pt.X},{pt.Y}) 尺寸={clientRect.Right}×{clientRect.Bottom}，" +
                                    $"捕获原点-客户区原点=({screenRect.Left - pt.X},{screenRect.Top - pt.Y})（应恒为 -pad，约 -18×渲染比例（±1 取整））");
                }
            }
        }
        catch (Exception ex)
        {
            // 采样失败不影响抓屏，但必须留一条痕：这个 catch 曾经静默吞掉
            // 持续两年多的数组越界，让整条诊断链成了哑炮（见字段声明处注释）。
            if (_lastState != "帧采样异常")
            {
                _lastState = "帧采样异常";
                Diagnostics.Log($"帧采样异常（已吞）：{ex.GetType().Name} {ex.Message}");
            }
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

        // 排除状态会被外部以秒级甚至更快的节奏反复抹掉（希沃与办公机日志均已实锤：
        // 刚设好 2 秒回读就变 0x0，不设回读则永久丢失并自捕获）。
        // 所以这里不做任何节流：每帧一次回读（一次只读系统调用，30fps 下可忽略），
        // 发现丢失当帧重设，绝不让自捕获帧漏进玻璃。
        if (_affinityApplied && handle == _windowHandle)
        {
            Win32.GetWindowDisplayAffinity(handle, out var current);
            if (current == Win32.WdaExcludeFromCapture)
            {
                return true;
            }

            // 这就是"玻璃里有自己"的现行犯：上一帧还是排除状态，这一帧没了。
            _affinityApplied = false;
            Diagnostics.Log($"窗口排除状态丢失：回读 0x{current:X}，重新设置");
        }
        else
        {
            _affinityApplied = false;
        }

        // 远程桌面会话下 WDA_EXCLUDEFROMCAPTURE 不生效，抓回来仍是叠加了自身的画面。
        if (Win32.GetSystemMetrics(Win32.SmRemoteSession) != 0)
        {
            Fail("窗口排除失败：当前为远程桌面会话");
            return false;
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
