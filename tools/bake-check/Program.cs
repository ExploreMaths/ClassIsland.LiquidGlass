using System;
using System.IO;
using ClassIsland.LiquidGlass.Backdrop;
using ClassIsland.LiquidGlass.Rendering;
using SkiaSharp;

// 离线校验：用 LegacyGlassRenderer（Skia，即用户验证过的旧路径）在同一张合成背景上烘焙一层玻璃，
// 输出 PNG，供与 DComp HLSL 的 CPU 复刻逐像素比对。
internal static class Program
{
    private static void Main(string[] args)
    {
        var outPath = args.Length > 0 ? args[0] : "legacy-layer.png";
        const int W = 900, H = 400;
        const float scale = 1.0f;
        var band = new GlassRect(40, 60, 600, 160, 32);   // 逻辑坐标
        var surfaceOrigin = new SKPointI(0, 0);

        var style = new GlassStyle
        {
            RefractionHeight = 12, RefractionAmount = 24, BlurRadius = 0,
            Saturation = 1.0, Brightness = 0, Contrast = 1,
            SurfaceOpacity = 0, HighlightOpacity = 1, InnerShadowOpacity = 0,
            ShadowRadius = 0, DepthEffect = true, ChromaticAberration = true,
            HighlightStyle = HighlightStyle.Default
        };

        using var bg = MakeBackground(W, H);
        using var frame = new BackdropFrame(bg, new SKRectI(0, 0, W, H), scale);
        using var surface = SKSurface.Create(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        using var renderer = new LegacyGlassRenderer();
        renderer.Draw(canvas, new[] { band }, frame, scale, surfaceOrigin, style);

        using (var snap = surface.Snapshot()) { using var d = snap.Encode(SKEncodedImageFormat.Png, 100); File.WriteAllBytes("/tmp/legacy-bg.png", d.ToArray()); }
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(outPath);
        data.SaveTo(fs);
        Console.WriteLine($"[bake] {outPath}");
    }

    private static SKImage MakeBackground(int w, int h)
    {
        using var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var c = surface.Canvas;
        c.Clear(new SKColor(20, 20, 24));
        // 竖条彩带：宽度不规则，避免与折射带周期重合
        var colors = new[]
        {
            new SKColor(230, 40, 60), new SKColor(40, 190, 90), new SKColor(50, 90, 230),
            new SKColor(240, 200, 40), new SKColor(30, 210, 210), new SKColor(220, 60, 200)
        };
        var x = -20;
        var i = 0;
        while (x < w)
        {
            var bw = 40 + (i * 37) % 90;
            using var paint = new SKPaint { Color = colors[i % colors.Length] };
            c.DrawRect(new SKRect(x, 0, x + bw, h), paint);
            x += bw; i++;
        }
        // 几条白色细线，便于看位移与色散
        using var white = new SKPaint { Color = SKColors.White, StrokeWidth = 3 };
        for (var y = 30; y < h; y += 55) c.DrawLine(0, y, w, y, white);
        return surface.Snapshot();
    }
}
