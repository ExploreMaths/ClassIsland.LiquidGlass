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

    public ScreenBackdropSource(Window? window, bool excludeWindow)
    {
        _window = window;
        _excludeWindow = excludeWindow;
    }

    public string Name => "实时桌面";

    public bool IsLive => true;

    public bool HasFailed => _failed;

    public BackdropFrame? Capture(SKRectI screenRect, float renderScaling)
    {
        if (_failed || screenRect.Width <= 0 || screenRect.Height <= 0)
        {
            return null;
        }

        try
        {
            if (!EnsureAffinity())
            {
                return null;
            }

            EnsureResources(screenRect.Width, screenRect.Height);

            if (_desktopDc == IntPtr.Zero)
            {
                _desktopDc = Win32.GetDC(IntPtr.Zero);
            }

            if (!Win32.BitBlt(_memoryDc, 0, 0, screenRect.Width, screenRect.Height,
                    _desktopDc, screenRect.Left, screenRect.Top, Win32.SrcCopy | Win32.CaptureBlt))
            {
                return null;
            }

            // BitBlt 画进的是 DDB，必须在每帧 BitBlt 之后再把像素搬到我们自己的缓冲区，
            // 否则 CPU 端读到的永远是第一帧。
            Win32.GetDIBits(_memoryDc, _bitmap, 0, (uint)_height, _bits, ref _bitmapInfo, 0);

            var info = new SKImageInfo(_width, _height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            var image = SKImage.FromPixelCopy(info, _bits, info.RowBytes);
            return image == null ? null : new BackdropFrame(image, screenRect, renderScaling);
        }
        catch (Exception)
        {
            _failed = true;
            return null;
        }
    }

    /// <summary>
    /// 确认本窗口已从捕获中排除。返回 false 表示本帧不能抓屏。
    /// </summary>
    private bool EnsureAffinity()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (!_excludeWindow)
        {
            return true;
        }

        // 窗口句柄可能尚未创建，也可能在窗口重建后变化，因此每次抓帧重新解析，
        // 不在构造时固定。取不到就本帧跳过，等窗口真正就绪后再试。
        var handle = _window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        // 句柄与上次设置排除时的不是同一个（窗口被重建），需要对新窗口重新设置。
        if (_affinityApplied && handle == _windowHandle)
        {
            return true;
        }

        _affinityApplied = false;

        // 远程桌面会话下 WDA_EXCLUDEFROMCAPTURE 不生效，抓回来仍是叠加了自身的画面。
        if (Win32.GetSystemMetrics(Win32.SmRemoteSession) != 0)
        {
            _failed = true;
            return false;
        }

        // 排除失败时绝不能继续抓屏：那会把窗口自身（连同上一帧玻璃和文字）截回来，
        // 逐帧叠加成灰块 / 重影。
        if (!Win32.SetWindowDisplayAffinity(handle, Win32.WdaExcludeFromCapture))
        {
            _failed = true;
            return false;
        }

        // 调用成功不等于系统执行了，回读确认值确实是排除标志。
        if (!Win32.GetWindowDisplayAffinity(handle, out var actual) || actual != Win32.WdaExcludeFromCapture)
        {
            _failed = true;
            return false;
        }

        _windowHandle = handle;
        _affinityApplied = true;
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
