using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ClassIsland.LiquidGlass.Animation;
using ClassIsland.LiquidGlass.Backdrop;
using ClassIsland.LiquidGlass.Models;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Rendering;

/// <summary>
/// 离线逐帧渲染（仅演示用）：Xvfb 下 X 合成器每秒只刷新半次，录屏抓不到 0.3 秒的弹簧晃动，
/// 所以这里用真实渲染器 + 真实弹簧，按 1/30 秒固定步长把每一帧直接画出来。
/// 只由环境变量 <c>LG_OFFLINE_DIR</c> 触发，正常运行时完全不会执行。
/// </summary>
internal static class OfflineDemoRenderer
{
    public static void Run(string outDir, string settingsPath, string wallpaperPath,
        double surfaceOriginX, double surfaceOriginY, float scale,
        double rectX, double rectY, double rectW, double rectH, double radius)
    {
        Console.WriteLine("[LG-OFFLINE] start");
        Console.Out.Flush();
        Directory.CreateDirectory(outDir);

        var settings = JsonSerializer.Deserialize<GlassSettings>(File.ReadAllText(settingsPath))
                       ?? new GlassSettings();

        var style = new GlassStyle
        {
            RefractionHeight = settings.RefractionHeight,
            RefractionAmount = settings.RefractionAmount,
            BlurRadius = settings.BlurRadius,
            Saturation = settings.Saturation,
            SurfaceOpacity = settings.SurfaceOpacity,
            HighlightOpacity = settings.HighlightOpacity,
            HighlightStyle = settings.ActiveHighlightStyle switch
            {
                "ambient" => GlassHighlightStyle.Ambient,
                "plain" => GlassHighlightStyle.Plain,
                _ => GlassHighlightStyle.Directional
            },
            InnerShadowOpacity = settings.InnerShadowOpacity,
            DepthEffect = settings.DepthEffect,
            ChromaticAberration = settings.ChromaticAberration,
            ShadowRadius = settings.ShadowRadius,
        };

        using var wallpaper = SKImage.FromEncodedData(wallpaperPath);
        if (wallpaper == null)
        {
            Console.WriteLine("[LG-OFFLINE] wallpaper load failed");
            return;
        }

        // 与真机一致：抓取区域比控件本身大一圈，负坐标处按边缘 clamp 平铺
        var frameRect = new SKRectI(-80, -80, 2073, 329);
        using var frameImage = BuildClampedRegion(wallpaper, frameRect);
        using var frame = new BackdropFrame(frameImage, frameRect, 1f);

        using var renderer = new LegacyGlassRenderer();
        var wobble = new LiquidWobble
        {
            Stiffness = Math.Clamp(settings.WobbleFrequency, 0.5, 12),
            Damping = Math.Clamp(settings.WobbleDamping, 0.05, 1.5),
        };
        wobble.Reset(rectW, rectH);

        // 演示：模拟“主界面行里新增一个组件”——布局宽度从 w0 阶跃到 w1（行是居中的，
        // 所以左右两边各外扩一半），玻璃用上游同一套弹簧去追这个新宽度。
        var w0 = ParseEnv("LG_OFFLINE_W0", rectW);
        var w1 = ParseEnv("LG_OFFLINE_W1", rectW);
        var stepFrame = (int)ParseEnv("LG_OFFLINE_STEP", 12);
        const int totalFrames = 120;
        const double dt = 1.0 / 60.0;

        var centerX = rectX + rectW / 2;
        wobble.Reset(w0, rectH);

        var origin = new SKPointI((int)Math.Round(surfaceOriginX), (int)Math.Round(surfaceOriginY));
        var info = new SKImageInfo(
            (int)Math.Ceiling(1264 * scale), (int)Math.Ceiling(170 * scale),
            SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;

        for (var i = 0; i < totalFrames; i++)
        {
            var target = i >= stepFrame ? w1 : w0;
            wobble.SetTarget(target, rectH, dt);
            wobble.Step(dt);

            var w = wobble.Width;
            var cx = centerX;
            var rects = new List<GlassRect>
            {
                new(cx - w / 2, rectY, w, rectH, radius)
            };

            canvas.Clear(SKColors.Transparent);
            canvas.Save();
            canvas.Scale(scale);
            renderer.Draw(canvas, rects, frame, scale, origin, style);
            canvas.Restore();

            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(outDir, $"off_{i:0000}.png"), data.ToArray());
            if (i % 20 == 0)
            {
                Console.WriteLine($"[LG-OFFLINE] frame {i}");
                Console.Out.Flush();
            }
        }

        Console.WriteLine($"[LG-OFFLINE] wrote {totalFrames} frames to {outDir}");
    }

    private static double ParseEnv(string name, double fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return double.TryParse(raw, out var v) ? v : fallback;
    }

    private static SKImage BuildClampedRegion(SKImage source, SKRectI rect)
    {
        var info = new SKImageInfo(rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);
        var paint = new SKPaint { IsAntialias = false };
        using var shader = SKShader.CreateImage(source, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
            SKMatrix.CreateTranslation(-rect.Left, -rect.Top));
        paint.Shader = shader;
        canvas.DrawRect(new SKRect(0, 0, rect.Width, rect.Height), paint);
        return surface.Snapshot();
    }
}
