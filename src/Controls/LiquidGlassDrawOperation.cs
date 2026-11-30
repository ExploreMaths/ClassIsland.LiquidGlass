using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ClassIsland.LiquidGlass.Backdrop;
using ClassIsland.LiquidGlass.Rendering;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Controls;

/// <summary>
/// 把玻璃绘制交给 Skia（RuntimeEffect 只能通过 Skia 的 SkSL 使用）。
/// </summary>
internal sealed class LiquidGlassDrawOperation : ICustomDrawOperation
{
    private readonly GlassRect[] _rects;
    private readonly BackdropFrame? _frame;
    private readonly SKPointI _surfaceOrigin;
    private readonly float _pixelScale;
    private readonly GlassStyle _style;
    private readonly GlassRenderer _renderer;

    public LiquidGlassDrawOperation(Rect bounds, GlassRect[] rects, BackdropFrame? frame,
        SKPointI surfaceOrigin, float pixelScale, GlassStyle style, GlassRenderer renderer)
    {
        Bounds = bounds;
        _rects = rects;
        _frame = frame;
        _surfaceOrigin = surfaceOrigin;
        _pixelScale = pixelScale;
        _style = style;
        _renderer = renderer;
    }

    public Rect Bounds { get; }

    public bool HitTest(Point p) => false;

    public bool Equals(ICustomDrawOperation? other) => false;

    public void Dispose()
    {
    }

    public void Render(ImmediateDrawingContext context)
    {
        if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature feature)
        {
            Console.WriteLine("[LG-DIAG] op.Render NO skia lease");
            RenderFallback(context);
            return;
        }

        using var lease = feature.Lease();
        Console.WriteLine("[LG-DIAG] op.Render skia lease ok");
        var canvas = lease.SkCanvas;
        if (canvas == null)
        {
            RenderFallback(context);
            return;
        }

        canvas.Save();
        try
        {
            // Avalonia 的 SkCanvas 已经把 DIP 映射到设备像素，
            // 因此这里所有几何都按 DIP 绘制，着色器局部坐标同样是 DIP。
            canvas.ClipRect(new SKRect(0, 0, (float)Bounds.Width, (float)Bounds.Height));
            _renderer.Draw(canvas, _rects, _frame, _pixelScale, _surfaceOrigin, _style);
        }
        finally
        {
            canvas.Restore();
        }
    }

    /// <summary>
    /// 没有 Skia 租约时的降级绘制：只画磨砂底 + 圆角描边，保证界面不出现空洞。
    /// </summary>
    private void RenderFallback(ImmediateDrawingContext context)
    {
        foreach (var rect in _rects)
        {
            var fill = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromArgb(90, 255, 255, 255));
            var stroke = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromArgb(120, 255, 255, 255));
            var pen = new Avalonia.Media.Immutable.ImmutablePen(stroke, 1);
            context.DrawRectangle(fill, pen,
                new Rect(rect.X, rect.Y, rect.Width, rect.Height), rect.Radius, rect.Radius, default);
        }
    }
}
