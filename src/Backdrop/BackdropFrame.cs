using System;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Backdrop;

/// <summary>
/// 背景帧：一块与屏幕物理像素 1:1 对应的图像，以及它覆盖的屏幕矩形。
/// </summary>
internal sealed class BackdropFrame : IDisposable
{
    public SKImage Image { get; }

    /// <summary>该图像对应的屏幕物理像素矩形（左、上、尺寸）。</summary>
    public SKRectI ScreenRect { get; }

    public float RenderScaling { get; }

    public BackdropFrame(SKImage image, SKRectI screenRect, float renderScaling)
    {
        Image = image;
        ScreenRect = screenRect;
        RenderScaling = renderScaling;
    }

    public void Dispose() => Image.Dispose();
}
