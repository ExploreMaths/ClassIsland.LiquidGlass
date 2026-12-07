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
        const int W = 1600, H = 720;
        const float scale = 1.0f;
        var band = new GlassRect(125, 150, 1157, 210, 32);   // 逻辑坐标
        var surfaceOrigin = new SKPointI(0, 0);

        var style = new GlassStyle
        {
            RefractionHeight = 19.2f, RefractionAmount = 38.4f, BlurRadius = 0,
            Saturation = 1.0, Brightness = 0, Contrast = 1,
            SurfaceOpacity = 0, HighlightOpacity = 1, InnerShadowOpacity = 0,
            ShadowRadius = 0, DepthEffect = true, ChromaticAberration = true,
            HighlightStyle = HighlightStyle.Default
        };

        using var bg = MakeBackground(W, H);
        using (var d = bg.Encode(SKEncodedImageFormat.Png, 100)) { File.WriteAllBytes("/tmp/legacy-bg.png", d.ToArray()); }
        using var frame = new BackdropFrame(bg, new SKRectI(0, 0, W, H), scale);
        using var surface = SKSurface.Create(new SKImageInfo(W, H, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        using var renderer = new LegacyGlassRenderer();
        renderer.Draw(canvas, new[] { band }, frame, scale, surfaceOrigin, style);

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
        var palette = new[]
        {
            new SKColor(220, 40, 60), new SKColor(40, 180, 90), new SKColor(50, 90, 230),
            new SKColor(240, 200, 40), new SKColor(30, 200, 200), new SKColor(210, 60, 200),
            new SKColor(250, 120, 30)
        };
        var edges = new[] { 0, 120, 240, 360, 480, 600, 720, 840, 960, 1080, 1200, 1320, 1440, 1600 };
        for (var i = 0; i + 1 < edges.Length; i++)
        {
            using var paint = new SKPaint { Color = palette[i % palette.Length] };
            c.DrawRect(new SKRect(edges[i], 0, edges[i + 1], h), paint);
        }
        using var white = new SKPaint { Color = new SKColor(245, 245, 245) };
        for (var y = 40; y < h; y += 64) c.DrawRect(new SKRect(0, y, w, y + 3), white);
        return surface.Snapshot();
    }
}
