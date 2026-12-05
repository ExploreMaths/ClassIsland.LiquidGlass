using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Controls;

/// <summary>
/// 贴一张已经烘焙好的玻璃位图。折射、边光、色散、投影都已经在烘焙时算完，
/// 这里只做一次纹理放大，窗口因为时钟刷新而重绘时几乎不再消耗 CPU。
/// </summary>
internal sealed class BakedGlassDrawOperation : ICustomDrawOperation
{
    private readonly SKImage _image;

    public BakedGlassDrawOperation(Rect bounds, SKImage image)
    {
        Bounds = bounds;
        _image = image;
    }

    public Rect Bounds { get; }

    public bool HitTest(Point p) => false;

    public bool Equals(ICustomDrawOperation? other) => false;

    public void Dispose()
    {
    }

    /// <summary>渲染线程每帧都能拿到的租约工厂，存一份给后台烘焙线程用（GPU 烘焙）。</summary>
    public static ISkiaSharpApiLeaseFeature? SharedLeaseFeature { get; private set; }

    public void Render(ImmediateDrawingContext context)
    {
        if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature feature)
        {
            return;
        }

        SharedLeaseFeature ??= feature;

        using var lease = feature.Lease();
        var canvas = lease.SkCanvas;
        if (canvas == null)
        {
            return;
        }

        using var paint = new SKPaint
        {
            IsAntialias = true,
            FilterQuality = SKFilterQuality.Medium
        };
        canvas.DrawImage(_image, new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height), paint);
    }
}
