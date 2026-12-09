using System;
using System.Collections.Generic;
using ClassIsland.LiquidGlass.Backdrop;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Rendering;

/// <summary>
/// SkiaSharp 2.88（ClassIsland 2.1.0.x / Avalonia 11）用的玻璃渲染器。
/// <para>
/// 这个版本的 SkSL 运行时着色器一旦真正参与绘制就会把进程打挂（实测 SIGILL），
/// 所以这里完全不用 RuntimeEffect，只依赖稳定的图像滤镜：
/// 把 kyant0/AndroidLiquidGlass 的折射公式在 CPU 上折成一张位移图，
/// 交给内置 DisplacementMap 采样背景；R/G/B 三次不同位移比例叠出棱边色散；
/// 边光用 45° 线性渐变描边 + Plus 近似（参数与 SkSL 版一致）。
/// </para>
/// </summary>
internal sealed class LegacyGlassRenderer : IDisposable
{
    private readonly Dictionary<(int W, int H, int R, int Ht, int A, int Dp, int Rg, int D, int F), SKImage> _maps = new();
    private readonly Dictionary<(int W, int H, int R, int A, int F, int O, bool Ambient), SKImage> _rims = new();
    private readonly Dictionary<(int W, int H, int R, int Sr), ShadowImage> _shadowCache = new();

    public string? ShaderError => null;

    public bool IsAvailable => true;

    public void Draw(SKCanvas canvas, IReadOnlyList<GlassRect> rects, BackdropFrame? frame,
        float scale, SKPointI surfaceOrigin, GlassStyle style)
    {
        foreach (var rect in rects)
        {
            if (rect.Width < 2 || rect.Height < 2)
            {
                continue;
            }

            canvas.Save();
            canvas.Translate((float)rect.X, (float)rect.Y);
            DrawSingle(canvas, rect, frame, scale, surfaceOrigin, style);
            canvas.Restore();
        }
    }

    private void DrawSingle(SKCanvas canvas, GlassRect rect, BackdropFrame? frame, float scale,
        SKPointI surfaceOrigin, GlassStyle style)
    {
        var w = (float)rect.Width;
        var h = (float)rect.Height;
        var radius = (float)Math.Min(rect.Radius, Math.Min(w, h) / 2);
        var rrect = new SKRoundRect(new SKRect(0, 0, w, h), radius);
        var prof = Environment.GetEnvironmentVariable("LG_PERF") == "1"
            ? System.Diagnostics.Stopwatch.StartNew()
            : null;
        long tShadow = 0, tRefract = 0, tSurface = 0, tHighlight = 0, tInner = 0;

        // 1. 投影：上游 ShadowModifier —— 填充形状 → 反向偏移处 Clear → 整层 BlurEffect(radius)
        if (style.ShadowRadius > 0.1)
        {
            DrawShadow(canvas, w, h, radius, scale, style);
        }
        if (prof != null) { tShadow = prof.ElapsedMilliseconds; prof.Restart(); }

        // 2. 折射 + 色散
        if (frame != null && style.RefractionHeight > 0.5)
        {
            DrawRefraction(canvas, rect, frame, scale, surfaceOrigin, style, radius);
        }
        if (prof != null) { tRefract = prof.ElapsedMilliseconds; prof.Restart(); }

        // 3. 表面着色（透明模式下不画）
        if (style.SurfaceOpacity > 0.001)
        {
            using var paint = new SKPaint
            {
                Color = new SKColor(255, 255, 255, (byte)Math.Clamp(style.SurfaceOpacity * 255, 0, 255)),
                IsAntialias = true
            };
            canvas.DrawRoundRect(rrect, paint);
        }
        if (prof != null) { tSurface = prof.ElapsedMilliseconds; prof.Restart(); }

        // 4. 边光：上游 DefaultHighlightShader（SDF 方向项）当作 Stroke 画笔
        if (style.HighlightOpacity > 0.001)
        {
            DrawHighlight(canvas, w, h, radius, scale, style);
        }
        if (prof != null) { tHighlight = prof.ElapsedMilliseconds; prof.Restart(); }

        // 5. 内阴影：上游 InnerShadowModifier（填充 → 偏移 Clear → 整层模糊 → 裁回形状）
        if (style.InnerShadowOpacity > 0.001)
        {
            DrawInnerShadow(canvas, w, h, radius, scale, style);
        }
        if (prof != null)
        {
            tInner = prof.ElapsedMilliseconds;
            ProfLog($"[分段] {w:F0}×{h:F0} 影={tShadow} 折射={tRefract} 面={tSurface} 光={tHighlight} 内影={tInner}");
        }
    }

    private static long _profLast;

    private static void ProfLog(string message)
    {
        var now = Environment.TickCount64;
        if (now - _profLast < 3000)
        {
            return;
        }

        _profLast = now;
        Diagnostics.Log(message);
    }

    /// <summary>
    /// 上游 ShadowModifier：离屏画形状（黑 10%）→ 反向偏移 Clear → 整层按 radius 模糊。
    /// Shadow.radius 默认 24dp，offset = (0, radius/6)，color = black 0.1。
    /// 输出只取决于几何与材质参数（与背景帧无关），按 key 缓存成最终模糊好的图：
    /// 否则 sigma≈58 的大模糊会在每次烘焙的快照阶段重算，是烘焙的大头之一。
    /// </summary>
    internal void DrawShadow(SKCanvas canvas, float w, float h, float radius, float scale, GlassStyle style)
    {
        var rp = (float)style.ShadowRadius * scale;
        var oy = rp / 6f;
        var pw = w * scale;
        var ph = h * scale;
        var key = ((int)Math.Round(pw), (int)Math.Round(ph), (int)Math.Round(radius * scale),
            (int)Math.Round(rp * 10f));
        if (!_shadowCache.TryGetValue(key, out var cached))
        {
            cached = BakeShadow(pw, ph, radius * scale, rp, oy);
            if (cached != null)
            {
                _shadowCache[key] = cached;
            }
        }

        if (cached == null)
        {
            return;
        }

        canvas.Save();
        canvas.Scale(1f / scale);
        canvas.DrawImage(cached, -rp * 2f - cached.Margin, -rp * 2f - cached.Margin);
        canvas.Restore();
    }

    private sealed class ShadowImage : IDisposable
    {
        public required SKImage Img;
        public int Margin;
        public void Dispose() => Img.Dispose();
        public static implicit operator SKImage(ShadowImage s) => s.Img;
    }

    /// <summary>把投影（含 3σ 模糊外延）一次性烘成位图。</summary>
    private static ShadowImage? BakeShadow(float pw, float ph, float rps, float rp, float oy)
    {
        var iw = (int)Math.Ceiling(pw + rp * 4f);
        var ih = (int)Math.Ceiling(ph + rp * 4f + Math.Abs(oy));
        var margin = (int)Math.Ceiling(rp * 3f) + 2;

        using var surface = SKSurface.Create(new SKImageInfo(iw + margin * 2, ih + margin * 2,
            SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface == null)
        {
            return null;
        }

        var c = surface.Canvas;
        c.Translate(margin + rp * 2f, margin + rp * 2f + oy);
        using (var fill = new SKPaint
               {
                   IsAntialias = true,
                   Color = new SKColor(0, 0, 0, (byte)Math.Clamp(0.1 * 255, 0, 255))
               })
        {
            c.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rps), fill);
        }

        c.Translate(0, -oy);
        using (var clear = new SKPaint
               {
                   IsAntialias = true,
                   Color = SKColors.Transparent,
                   BlendMode = SKBlendMode.Clear
               })
        {
            c.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rps), clear);
        }

        // 同一块离屏面上直接做模糊（等价于原来的 DrawImage+ImageFilter，只是挪进缓存烘焙里）
        using var blurred = SKSurface.Create(new SKImageInfo(iw + margin * 2, ih + margin * 2,
            SKColorType.Rgba8888, SKAlphaType.Premul));
        if (blurred == null)
        {
            return null;
        }

        using (var layer = surface.Snapshot())
        using (var paint = new SKPaint
               {
                   IsAntialias = true,
                   ImageFilter = SKImageFilter.CreateBlur(Math.Max(0.5f, rp), Math.Max(0.5f, rp))
               })
        {
            blurred.Canvas.DrawImage(layer, 0, 0, paint);
        }

        var img = blurred.Snapshot();
        return img == null ? null : new ShadowImage { Img = img, Margin = margin };
    }

    /// <summary>
    /// 上游 HighlightModifier：paint 是 Stroke，strokeWidth = ceil(width*dpi)*2，
    /// blur = width/2，画笔是 pow(|dot(grad, normal(angle))|, falloff) * color 的着色器，
    /// 再整体 clip 到形状、Plus 叠加。这里把着色器在 CPU 上烘成一张 alpha 图，其余照抄。
    /// 强度口径也照上游：着色器内部的 color 不透明度在上游被 copy(alpha = 1f) 顶掉，
    /// 真正生效的是图层整体 alpha（Highlight.alpha），所以 mask 按满强度烘、由画笔 alpha 调制。
    /// </summary>
    internal void DrawHighlight(SKCanvas canvas, float w, float h, float radius, float scale, GlassStyle style)
    {
        var pw = Math.Max(1, (int)Math.Round(w * scale));
        var ph = Math.Max(1, (int)Math.Round(h * scale));
        var rp = radius * scale;

        // 上游 HighlightStyle.Plain：不带运行时着色器，直接拿纯色（白色 0.38）描边再 Plus 叠加。
        if (style.HighlightStyle == HighlightStyle.Plain)
        {
            canvas.Save();
            canvas.Scale(1f / scale);
            canvas.ClipRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rp), SKClipOperation.Intersect, true);
            using var plain = new SKPaint
            {
                Color = new SKColor(255, 255, 255,
                    (byte)Math.Clamp(Math.Round(0.38 * style.HighlightOpacity * 255), 0, 255)),
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = MathF.Ceiling(0.5f * scale) * 2f,
                BlendMode = SKBlendMode.Plus,
                MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.25f * scale)
            };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rp), plain);
            canvas.Restore();
            return;
        }

        var ambient = style.HighlightStyle == HighlightStyle.Ambient;
        var rim = GetRimMask(pw, ph, rp, MathF.PI / 4f, 1f, 1f, ambient);
        // 上游 Highlight.Default 的白色 alpha 是 0.5、Ambient 的 intensity 是 0.38；
        // 这里再乘用户设的「边光强度」（默认 1.0）。
        var alpha = (ambient ? 0.38 : 0.5) * style.HighlightOpacity;
        if (rim == null)
        {
            return;
        }

        canvas.Save();
        canvas.Scale(1f / scale);
        canvas.ClipRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rp), SKClipOperation.Intersect, true);
        using var shader = SKShader.CreateImage(rim, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
            SKMatrix.CreateIdentity());
        using var paint = new SKPaint
        {
            Shader = shader,
            Color = new SKColor(255, 255, 255,
                (byte)Math.Clamp(Math.Round(alpha * 255), 0, 255)),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = MathF.Ceiling(0.5f * scale) * 2f,
            // 上游 Default 是 Plus 叠加，Ambient 用默认的 SrcOver
            BlendMode = ambient ? SKBlendMode.SrcOver : SKBlendMode.Plus,
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.25f * scale)
        };
        canvas.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rp), paint);
        canvas.Restore();
    }

    /// <summary>上游 InnerShadowModifier 的离屏做法：填形状、按 offset 擦掉、整层模糊、裁回形状。</summary>
    internal void DrawInnerShadow(SKCanvas canvas, float w, float h, float radius, float scale, GlassStyle style)
    {
        var pw = Math.Max(2, (int)Math.Round(w * scale));
        var ph = Math.Max(2, (int)Math.Round(h * scale));
        var rp = radius * scale;
        var blur = (float)style.ShadowRadius * scale;
        var offY = (float)style.ShadowRadius * scale;
        var pad = (int)Math.Ceiling(blur * 3f) + 2;

        using var surface = SKSurface.Create(new SKImageInfo(pw + pad * 2, ph + pad * 2,
            SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface == null)
        {
            return;
        }

        var c = surface.Canvas;
        c.Translate(pad, pad);
        using (var fill = new SKPaint
               {
                   IsAntialias = true,
                   Color = new SKColor(0, 0, 0, (byte)Math.Clamp(0.15 * 255 * style.InnerShadowOpacity, 0, 255))
               })
        {
            c.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rp), fill);
        }

        c.Translate(0, offY);
        using (var clear = new SKPaint
               {
                   IsAntialias = true,
                   Color = SKColors.Transparent,
                   BlendMode = SKBlendMode.Clear
               })
        {
            c.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rp), clear);
        }

        using var layer = surface.Snapshot();
        canvas.Save();
        canvas.Scale(1f / scale);
        canvas.ClipRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), rp), SKClipOperation.Intersect, true);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            ImageFilter = SKImageFilter.CreateBlur(Math.Max(0.5f, blur), Math.Max(0.5f, blur))
        };
        canvas.DrawImage(layer, -pad, -pad, paint);
        canvas.Restore();
    }

    /// <summary>
    /// 上游边光着色器的 CPU 版，两种样式共用：
    /// Default 为 alpha = alpha0 * pow(|dot(grad, normal(angle))|, falloff)；
    /// Ambient 在此基础上只保留 dot 为正的半边（对应上游的 step(0, d)）。
    /// gradRadius = min(radius*1.5, min(halfSize))，与上游一致。
    /// </summary>
    private SKImage? GetRimMask(int w, int h, float radius, float angle, float falloff, float alpha0, bool ambient)
    {
        var key = (w, h, (int)MathF.Round(radius * 10f), (int)MathF.Round(angle * 100f),
            (int)MathF.Round(falloff * 100f), (int)MathF.Round(alpha0 * 100f), ambient);
        if (_rims.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        var pixels = bitmap.GetPixels();
        if (pixels == IntPtr.Zero)
        {
            bitmap.Dispose();
            return null;
        }

        var halfW = w * 0.5f;
        var halfH = h * 0.5f;
        var gradRadius = Math.Min(radius * 1.5f, Math.Min(halfW, halfH));
        var nx = MathF.Cos(angle);
        var ny = MathF.Sin(angle);
        var maxA = Math.Clamp(alpha0, 0f, 1f) * 255f;

        unsafe
        {
            var basePtr = (byte*)pixels.ToPointer();
            var stride = bitmap.RowBytes;
            for (var y = 0; y < h; y++)
            {
                var row = basePtr + y * stride;
                var cy = y + 0.5f - halfH;
                for (var x = 0; x < w; x++)
                {
                    var cx = x + 0.5f - halfW;
                    var qx = Math.Abs(cx) - (halfW - gradRadius);
                    var qy = Math.Abs(cy) - (halfH - gradRadius);
                    float gx, gy;
                    if (qx >= 0f || qy >= 0f)
                    {
                        var mx = Math.Max(qx, 0f);
                        var my = Math.Max(qy, 0f);
                        var len = MathF.Sqrt(mx * mx + my * my);
                        if (len < 1e-5f)
                        {
                            gx = 0f;
                            gy = 0f;
                        }
                        else
                        {
                            gx = MathF.Sign(cx) * mx / len;
                            gy = MathF.Sign(cy) * my / len;
                        }
                    }
                    else
                    {
                        var pick = qx >= qy ? 1f : 0f;
                        gx = MathF.Sign(cx) * pick;
                        gy = MathF.Sign(cy) * (1f - pick);
                    }

                    var dSigned = gx * nx + gy * ny;
                    var d = MathF.Abs(dSigned);
                    var intensity = falloff == 1f ? d : MathF.Pow(d, falloff);
                    if (ambient && dSigned < 0f)
                    {
                        intensity = 0f;
                    }
                    var a = (byte)Math.Clamp(intensity * maxA, 0, 255);
                    var o = x * 4;
                    row[o] = a;
                    row[o + 1] = a;
                    row[o + 2] = a;
                    row[o + 3] = a;
                }
            }
        }

        var image = SKImage.FromBitmap(bitmap);
        bitmap.Dispose();
        if (image != null)
        {
            _rims[key] = image;
        }

        return image;
    }

    private void DrawRefraction(SKCanvas canvas, GlassRect rect, BackdropFrame frame, float scale,
        SKPointI surfaceOrigin, GlassStyle style, float radius)
    {
        var pw = (int)Math.Round(rect.Width * scale);
        var ph = (int)Math.Round(rect.Height * scale);
        if (pw < 2 || ph < 2)
        {
            return;
        }

        // 严格对齐上游：折射量不设上限，符号取负（与 Lens.kt 相同），见下方 GetDisplacement。
        // 与 GlassRenderer.DrawSingle 的 SkSL 路径同一套取值。
        var refractionHeight = style.RefractionHeight;
        var refractionAmount = style.RefractionAmount;

        var range = (float)(Math.Abs(refractionAmount) * 2 + 4);
        var dispersion = style.ChromaticAberration ? 1f : 0f;

        var left = surfaceOrigin.X - frame.ScreenRect.Left + (float)rect.X * scale;
        var top = surfaceOrigin.Y - frame.ScreenRect.Top + (float)rect.Y * scale;

        canvas.Save();
        canvas.Scale(1f / scale);
        canvas.ClipRoundRect(new SKRoundRect(new SKRect(0, 0, pw, ph), radius * scale),
            SKClipOperation.Intersect, true);

        // 上游 backdrop 效果链：vibrancy()（饱和度 1.5 的色彩矩阵）→ blur() → lens()
        // 这里在同一张离屏图上按这个顺序做：先取背景（含模糊外扩），再做色彩矩阵 + 模糊。
        var blurSigma = (float)style.BlurRadius * scale;
        var pad = blurSigma > 0.1f ? (int)Math.Ceiling(blurSigma * 3f) : 0;
        var cw = pw + pad * 2;
        var ch = ph + pad * 2;

        using var cropSurface = SKSurface.Create(new SKImageInfo(cw, ch, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (cropSurface == null)
        {
            canvas.Restore();
            return;
        }

        using (var sampling = new SKPaint { FilterQuality = SKFilterQuality.High })
        {
            // 上游 colorControls(brightness, contrast, saturation) 三项合成一个矩阵
            var sat = (float)style.Saturation;
            var bri = (float)style.Brightness;
            var con = (float)style.Contrast;
            if (Math.Abs(sat - 1f) > 0.001f || Math.Abs(bri) > 0.001f || Math.Abs(con - 1f) > 0.001f)
            {
                sampling.ColorFilter = SKColorFilter.CreateColorMatrix(ColorControlsMatrix(bri, con, sat));
            }

            if (blurSigma > 0.1f)
            {
                sampling.ImageFilter = SKImageFilter.CreateBlur(blurSigma, blurSigma);
            }

            cropSurface.Canvas.DrawImage(frame.Image, SKRect.Create(left - pad, top - pad, cw, ch),
                SKRect.Create(0, 0, cw, ch), sampling);
        }

        using var crop = cropSurface.Snapshot();

        // 上游 RoundedRectRefractionWithDispersionShader 的七次采样，逐次照抄：
        //   tap = refractedCoord + dispersedCoord * factor，每次只累加自己的通道，
        //   R 通道总权重 1/3.5*3 + 1/7 = 1，G 为 1/7 + 1/3.5*3 = 1，B 为 1/3*3 = 1。
        var taps = style.ChromaticAberration
            ? new[]
            {
                (1f,      1f / 3.5f, 0f,        0f),        // red    +1
                (2f / 3f, 1f / 3.5f, 1f / 7f,   0f),        // orange +2/3
                (1f / 3f, 1f / 3.5f, 1f / 3.5f, 0f),        // yellow +1/3
                (0f,      0f,        1f / 3.5f, 0f),        // green   0
                (-1f / 3f, 0f,       1f / 3.5f, 1f / 3f),   // cyan   -1/3
                (-2f / 3f, 0f,       0f,        1f / 3f),   // blue   -2/3
                (-1f,     1f / 7f,   0f,        1f / 3f)    // purple -1
            }
            : new[] { (0f, 1f, 1f, 1f) };

        // 三个通道先在同一块离屏面上用 Plus 叠成一张完整的折射图，再整块贴回画布，
        // 否则 Plus 会连底下原本的背景一起相加，整块变成白的。
        using var layer = SKSurface.Create(new SKImageInfo(pw, ph, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (layer == null)
        {
            canvas.Restore();
            return;
        }

        foreach (var (factor, kr, kg, kb) in taps)
        {
            // 位移图偏移量即采样点偏移（Skia DisplacementMap 约定：dst = src(x+dx, y+dy)），
            // 与上游 Lens.kt 一致要取负：refractedCoord = coord + (-amount)*grad 是向内取样，
            // 边角呈放大镜状；传正号会向外取样，吃掉形状外的内容。
            var map = GetDisplacement(pw, ph, (int)Math.Round(radius * scale),
                (float)refractionHeight * scale, -(float)refractionAmount * scale,
                style.DepthEffect, range, dispersion, factor);
            if (map == null)
            {
                continue;
            }

            using var tapMap = SKImageFilter.CreateImage(map,
                SKRect.Create(0, 0, pw, ph), SKRect.Create(0, 0, pw, ph), SKFilterQuality.None);
            // 目标矩形是 (x, y, 宽, 高)：把带边距的裁剪图贴到 (-pad,-pad)，宽高必须仍是 cw/ch。
            // 之前误写成宽 cw-pad、高 ch-pd（right/bottom 误用），模糊背景被整体压缩
            // (cw-pad)/cw，锚在左上角——玻璃里的背景随模糊量向左上偏（Issue #1 背景偏移），
            // 且偏移量正比于 sigma：模糊越大偏得越多。
            using var content = SKImageFilter.CreateImage(crop,
                SKRect.Create(0, 0, cw, ch), SKRect.Create(-pad, -pad, cw, ch),
                SKFilterQuality.None);
            // 通道遮罩不再每 tap 预渲染一张离屏图（6 张/行/帧），改成滤镜链里挂等价
            // 对角颜色矩阵（与 MaskChannel 同一矩阵），由 Skia 在位移采样时一次算完。
            SKImageFilter masked = content;
            SKImageFilter? maskFilter = null;
            if (!(kr >= 1f && kg >= 1f && kb >= 1f))
            {
                using var colorFilter = SKColorFilter.CreateColorMatrix(new[]
                {
                    kr, 0, 0, 0, 0,
                    0, kg, 0, 0, 0,
                    0, 0, kb, 0, 0,
                    0, 0, 0, 1, 0
                });
                maskFilter = SKImageFilter.CreateColorFilter(colorFilter);
                masked = SKImageFilter.CreateCompose(maskFilter, content);
            }

            using var composedMask = ReferenceEquals(masked, content) ? null : masked;
            using var displaced = SKImageFilter.CreateDisplacementMapEffect(
                SKColorChannel.R, SKColorChannel.G, 2f * range, tapMap, masked);
            using var paint = new SKPaint
            {
                ImageFilter = displaced,
                IsAntialias = true,
                BlendMode = SKBlendMode.Plus
            };
            layer.Canvas.DrawRect(new SKRect(0, 0, pw, ph), paint);
        }

        using var composed = layer.Snapshot();
        canvas.DrawImage(composed, 0, 0);

        canvas.Restore();
    }

    /// <summary>
    /// 上游 <c>colorControlsColorFilter(brightness, contrast, saturation)</c> 的等价矩阵，
    /// 逐行照抄自 backdrop/effects/ColorFilter.kt：平移量 t 用 0~255 尺度。
    /// </summary>
    private static float[] ColorControlsMatrix(float brightness, float contrast, float saturation)
    {
        var invSat = 1f - saturation;
        var r = 0.213f * invSat;
        var g = 0.715f * invSat;
        var b = 0.072f * invSat;

        var c = contrast;
        // Skia 的颜色分量是 0~1 归一化，平移量也要用 0~1；上游 Android 的 ColorMatrix 是 0~255 尺度，
        // 直接乘 255 会把整块玻璃提亮成不透明白板。
        var t = 0.5f - c * 0.5f + brightness;
        var s = saturation;

        var cr = c * r;
        var cg = c * g;
        var cb = c * b;
        var cs = c * s;

        return new[]
        {
            cr + cs, cg, cb, 0, t,
            cr, cg + cs, cb, 0, t,
            cr, cg, cb + cs, 0, t,
            0, 0, 0, 1, 0
        };
    }

    /// <summary>把裁出来的背景按通道权重压成一张单色图（用于色散分通道叠加）。</summary>
    private static SKImage MaskChannel(SKImage crop, float kr, float kg, float kb, int w, int h)
    {
        var surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (surface == null)
        {
            return crop;
        }

        using (var paint = new SKPaint
               {
                   ColorFilter = SKColorFilter.CreateColorMatrix(new[]
                   {
                       kr, 0, 0, 0, 0,
                       0, kg, 0, 0, 0,
                       0, 0, kb, 0, 0,
                       0, 0, 0, 1, 0
                   })
               })
        {
            surface.Canvas.DrawImage(crop, 0, 0, paint);
        }

        var image = surface.Snapshot();
        surface.Dispose();
        return image;
    }

    /// <summary>
    /// 位移图：R/G 通道编码 x/y 偏移（0.5 = 不偏移），尺寸不变时复用。
    /// </summary>
    private SKImage? GetDisplacement(int w, int h, int radius, float height, float amount,
        bool depthEffect, float range, float dispersion, float factor)
    {
        var key = (w, h, radius, (int)MathF.Round(height * 10f), (int)MathF.Round(amount * 10f),
            depthEffect ? 1 : 0, (int)MathF.Round(range * 10f),
            (int)MathF.Round(dispersion * 100f), (int)MathF.Round(factor * 100f));
        if (_maps.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (bitmap.GetPixels() == IntPtr.Zero)
        {
            bitmap.Dispose();
            return null;
        }

        var halfW = w * 0.5f;
        var halfH = h * 0.5f;
        var pixels = bitmap.GetPixels();
        if (pixels == IntPtr.Zero)
        {
            bitmap.Dispose();
            return null;
        }

        unsafe
        {
            var basePtr = (byte*)pixels.ToPointer();
            var stride = bitmap.RowBytes;
            for (var y = 0; y < h; y++)
            {
                var row = basePtr + y * stride;
                for (var x = 0; x < w; x++)
                {
                    var o = x * 4;
                    row[o + 2] = 128;
                    row[o + 3] = 255;

                    var cx = x + 0.5f - halfW;
                    var cy = y + 0.5f - halfH;
                    if (!SdfDeform(cx, cy, halfW, halfH, radius, height, amount,
                            depthEffect ? 1f : 0f, dispersion, factor, out var dx, out var dy))
                    {
                        row[o] = 128;
                        row[o + 1] = 128;
                        continue;
                    }

                    row[o] = (byte)Math.Clamp(128f + dx / range * 128f, 0, 255);
                    row[o + 1] = (byte)Math.Clamp(128f + dy / range * 128f, 0, 255);
                }
            }
        }

        var image = SKImage.FromBitmap(bitmap);
        bitmap.Dispose();
        if (image != null)
        {
            _maps[key] = image;
        }
        return image;
    }

    /// <summary>圆角矩形折射位移（refraction.sksl 的逐行移植，单位：像素）。</summary>
    private static bool SdfDeform(float cx, float cy, float halfW, float halfH, float radius,
        float height, float amount, float depth, float dispersion, float factor,
        out float dx, out float dy)
    {
        dx = dy = 0f;

        var qx = Math.Abs(cx) - (halfW - radius);
        var qy = Math.Abs(cy) - (halfH - radius);
        var ox = Math.Max(qx, 0f);
        var oy = Math.Max(qy, 0f);
        var sd = (float)Math.Sqrt(ox * (double)ox + oy * (double)oy) - radius + Math.Min(Math.Max(qx, qy), 0f);

        if (-sd >= height)
        {
            return false;
        }

        sd = Math.Min(sd, 0f);
        var t = Math.Clamp(1f + sd / height, 0f, 1f);
        var mapped = 1f - (float)Math.Sqrt(Math.Max(0f, 1f - t * t));
        var d = mapped * amount;

        var gradRadius = Math.Min(radius * 1.5f, Math.Min(halfW, halfH));
        var gqx = Math.Abs(cx) - (halfW - gradRadius);
        var gqy = Math.Abs(cy) - (halfH - gradRadius);
        float gx, gy;
        if (gqx >= 0f || gqy >= 0f)
        {
            var mx = Math.Max(gqx, 0f);
            var my = Math.Max(gqy, 0f);
            var len = (float)Math.Sqrt(mx * (double)mx + my * (double)my);
            if (len < 1e-5f)
            {
                return false;
            }
            gx = Math.Sign(cx) * mx / len;
            gy = Math.Sign(cy) * my / len;
        }
        else
        {
            var pick = gqx >= gqy ? 1f : 0f;
            gx = Math.Sign(cx) * pick;
            gy = Math.Sign(cy) * (1f - pick);
        }

        if (depth > 0f)
        {
            // 上游：grad = normalize(gradSdRoundedRect + depthEffect * normalize(centered))
            var cl = (float)Math.Sqrt(cx * (double)cx + cy * (double)cy) + 1e-4f;
            gx += depth * cx / cl;
            gy += depth * cy / cl;
        }

        // 上游：refractedCoord = coord + d*grad；dispersedCoord = d*grad*chromaticAberration*(cx*cy)/(halfW*halfH)
        // 第 i 次 tap 采样 refractedCoord + dispersedCoord*factor，等价于 d 乘上 (1 + factor*intensity)。
        if (factor != 0f)
        {
            var intensity = dispersion * (cx * cy) / (halfW * halfH);
            d *= 1f + factor * intensity;
        }

        var gl = (float)Math.Sqrt(gx * (double)gx + gy * (double)gy) + 1e-5f;
        dx = d * gx / gl;
        dy = d * gy / gl;
        return true;
    }

    public void Dispose()
    {
        foreach (var item in _maps.Values)
        {
            item.Dispose();
        }

        _maps.Clear();
        foreach (var item in _rims.Values)
        {
            item.Dispose();
        }

        _rims.Clear();
        foreach (var item in _shadowCache.Values)
        {
            item.Dispose();
        }

        _shadowCache.Clear();
    }
}
