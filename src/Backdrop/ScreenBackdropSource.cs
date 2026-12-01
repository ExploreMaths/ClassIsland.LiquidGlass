using System;
using System.Runtime.InteropServices;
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
/// </summary>
internal sealed class ScreenBackdropSource : IBackdropSource
{
    private readonly IntPtr _windowHandle;
    private readonly bool _excludeWindow;

    private IntPtr _desktopDc;
    private IntPtr _memoryDc;
    private IntPtr _bitmap;
    private IntPtr _bits;
    private int _width;
    private int _height;
    private bool _affinityApplied;
    private bool _failed;
    private Win32.BitmapInfo _bitmapInfo;

    public ScreenBackdropSource(IntPtr windowHandle, bool excludeWindow)
    {
        _windowHandle = windowHandle;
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
            EnsureAffinity();
            if (_failed)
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

    private void EnsureAffinity()
    {
        if (_affinityApplied || !_excludeWindow || _windowHandle == IntPtr.Zero || !OperatingSystem.IsWindows())
        {
            return;
        }

        // 排除失败时绝不能继续抓屏：那会把窗口自身（连同上一帧玻璃和文字）截回来，
        // 逐帧叠加成灰块 / 重影。宁可让玻璃没有背景，也不能留下自捕获回环。
        if (!Win32.SetWindowDisplayAffinity(_windowHandle, Win32.WdaExcludeFromCapture))
        {
            _failed = true;
            return;
        }

        _affinityApplied = true;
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
