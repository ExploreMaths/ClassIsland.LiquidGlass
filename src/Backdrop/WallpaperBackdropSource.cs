using System;
using System.Text;
using ClassIsland.LiquidGlass.Interop;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Backdrop;

/// <summary>
/// 壁纸背景：抓不到桌面（或用户主动选择）时，用当前壁纸模糊后代替。
/// 与 AndroidLiquidGlass 在无 backdrop 图层时的退化路径一致——仍然可以做折射与模糊，
/// 只是内容不随桌面实时变化。
/// </summary>
internal sealed class WallpaperBackdropSource : IBackdropSource
{
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private readonly string? _customPath;
    private SKImage? _wallpaper;
    private SKRectI _virtualScreen;
    private bool _loaded;

    public WallpaperBackdropSource(string? path = null)
    {
        _customPath = path;
    }

    public string Name => _customPath is { Length: > 0 } ? "指定图片" : "当前壁纸";

    public bool IsLive => false;

    public BackdropFrame? Capture(SKRectI screenRect, float renderScaling)
    {
        EnsureLoaded();
        if (_wallpaper == null)
        {
            return null;
        }

        var info = new SKImageInfo(screenRect.Width, screenRect.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);

        // 壁纸按“填充”方式铺满虚拟桌面，再裁出请求的区域
        var vw = Math.Max(1, _virtualScreen.Width);
        var vh = Math.Max(1, _virtualScreen.Height);
        var scale = Math.Max(vw / (float)_wallpaper.Width, vh / (float)_wallpaper.Height);
        var dw = _wallpaper.Width * scale;
        var dh = _wallpaper.Height * scale;
        var dx = (vw - dw) / 2f;
        var dy = (vh - dh) / 2f;

        // 壁纸在虚拟桌面上占据 (_virtualScreen.Left + dx, _virtualScreen.Top + dy) 起的一块；
        // 抓取面以 screenRect 左上角为原点，所以整块壁纸要整体平移 -screenRect.Left/Top。
        var destLeft = _virtualScreen.Left + dx - screenRect.Left;
        var destTop = _virtualScreen.Top + dy - screenRect.Top;
        var dest = new SKRect(destLeft, destTop, destLeft + dw, destTop + dh);

        // 窗口贴着屏幕上边缘时，抓取区域会伸到屏幕外（负坐标），那部分壁纸是没有内容的。
        // 这里用 Clamp 平铺把边缘像素延展出去，否则玻璃上沿会吸到一条黑边。
        using var shader = SKShader.CreateImage(
            _wallpaper,
            SKShaderTileMode.Clamp,
            SKShaderTileMode.Clamp,
            SKMatrix.CreateScaleTranslation(scale, scale, dest.Left, dest.Top));
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        canvas.DrawRect(SKRect.Create(0, 0, screenRect.Width, screenRect.Height), paint);
        var image = surface.Snapshot();
        return new BackdropFrame(image, screenRect, renderScaling);
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;

        try
        {
            if (_customPath is { Length: > 0 } && System.IO.File.Exists(_customPath))
            {
                _wallpaper = SKImage.FromEncodedData(_customPath);
            }

            if (OperatingSystem.IsWindows())
            {
                var sb = new StringBuilder(4096);
                if (_wallpaper == null && Win32.SystemParametersInfoW(Win32.SpiGetDesktopWallpaper, (uint)sb.Capacity, sb, 0))
                {
                    var path = sb.ToString();
                    if (!string.IsNullOrWhiteSpace(path) && System.IO.File.Exists(path))
                    {
                        _wallpaper = SKImage.FromEncodedData(path);
                    }
                }

                _virtualScreen = new SKRectI(
                    Win32.GetSystemMetrics(SmXVirtualScreen),
                    Win32.GetSystemMetrics(SmYVirtualScreen),
                    Win32.GetSystemMetrics(SmXVirtualScreen) + Win32.GetSystemMetrics(SmCxVirtualScreen),
                    Win32.GetSystemMetrics(SmYVirtualScreen) + Win32.GetSystemMetrics(SmCyVirtualScreen));
            }
        }
        catch (Exception)
        {
            _wallpaper = null;
        }

        if (_virtualScreen.Width <= 0)
        {
            _virtualScreen = new SKRectI(0, 0, 1920, 1080);
        }
    }

    public void Dispose() => _wallpaper?.Dispose();
}
