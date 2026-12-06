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
    // 持有的是引用计数外壳，不是裸图：绘制操作可能比烘焙结果晚好几帧才被释放，
    // 裸图在替换瞬间就可能被 Dispose（见 SharedBakedImage 注释）。
    // 租约在构造时取、Dispose 时还：合成器可能根本不调 Render 就直接 Dispose，
    // 若在 Render 里取租约就会出现「没取却还」的错账。
    private readonly SharedBakedImage _image;
    private readonly SKImage? _leased;
    private bool _released;

    public BakedGlassDrawOperation(Rect bounds, SharedBakedImage image)
    {
        Bounds = bounds;
        _image = image;
        _image.TryAcquire(out _leased);
    }

    public Rect Bounds { get; }

    public bool HitTest(Point p) => false;

    public bool Equals(ICustomDrawOperation? other) => false;

    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        _image.Release();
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

        var image = _leased;
        if (image == null)
        {
            return;
        }

        using var paint = new SKPaint
        {
            IsAntialias = true,
            FilterQuality = SKFilterQuality.Medium
        };
        canvas.DrawImage(image, new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height), paint);
    }
}
