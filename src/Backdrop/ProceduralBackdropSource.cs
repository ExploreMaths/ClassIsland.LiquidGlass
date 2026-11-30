using System;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Backdrop;

/// <summary>
/// 程序化背景：没有任何桌面/壁纸可用时（无头环境、截图被禁用等），
/// 生成一块柔和的光斑色场。折射、模糊、色散、边光逻辑仍然完全生效，
/// 保证主题在任何环境下都能呈现液态玻璃的材质感。
/// </summary>
internal sealed class ProceduralBackdropSource : IBackdropSource
{

    public string Name => "程序化色场";

    public bool IsLive => false;

    public BackdropFrame? Capture(SKRectI screenRect, float renderScaling)
    {
        if (screenRect.Width <= 0 || screenRect.Height <= 0)
        {
            return null;
        }

        return new BackdropFrame(Render(screenRect), screenRect, renderScaling);
    }

    private static SKImage Render(SKRectI rect)
    {
        var info = new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(new SKColor(0x14, 0x18, 0x24));

        var w = rect.Width;
        var h = rect.Height;
        var blobs = new (float X, float Y, float R, SKColor Color)[]
        {
            (0.12f, 0.28f, 0.55f, new SKColor(0x6E, 0x8C, 0xFF)),
            (0.46f, 0.82f, 0.62f, new SKColor(0x4E, 0xD6, 0xC6)),
            (0.82f, 0.38f, 0.48f, new SKColor(0xFF, 0x77, 0xB4)),
            (0.92f, 0.92f, 0.40f, new SKColor(0xFF, 0xC8, 0x6E)),
        };

        foreach (var blob in blobs)
        {
            var cx = blob.X * w;
            var cy = blob.Y * h;
            var radius = Math.Max(w, h) * blob.R;
            using var shader = SKShader.CreateRadialGradient(
                new SKPoint(cx, cy), radius,
                new[] { blob.Color.WithAlpha(200), blob.Color.WithAlpha(0) },
                new[] { 0f, 1f },
                SKShaderTileMode.Clamp);
            using var paint = new SKPaint { Shader = shader, IsAntialias = true };
            canvas.DrawRect(new SKRect(0, 0, w, h), paint);
        }

        return surface.Snapshot();
    }

    public void Dispose()
    {
    }
}
