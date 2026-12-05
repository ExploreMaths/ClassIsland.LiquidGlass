using System;
using System.Collections.Generic;
using ClassIsland.LiquidGlass.Backdrop;
using ClassIsland.LiquidGlass.Rendering;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Rendering;

/// <summary>
/// 一块玻璃面板的几何参数（坐标相对于绘制表面，单位为 DIP）。
/// </summary>
internal readonly record struct GlassRect(double X, double Y, double Width, double Height, double Radius);

/// <summary>
/// 一帧玻璃的材质参数。默认值对应 AndroidLiquidGlass 的
/// vibrancy + blur(4dp) + lens(12dp, 24dp) + 0.5dp 白色边光 + 24dp 内外阴影。
/// </summary>
internal sealed class GlassStyle
{
    public double RefractionHeight { get; set; } = 12;
    public double RefractionAmount { get; set; } = 24;
    public double BlurRadius { get; set; } = 14;
    public double Saturation { get; set; } = 1.5;

    /// <summary>对应上游 colorControls 的 brightness（0 为不调整，正值提亮、负值压暗）。</summary>
    public double Brightness { get; set; }

    /// <summary>对应上游 colorControls 的 contrast（1 为不调整，0 会把画面压成中灰）。</summary>
    public double Contrast { get; set; } = 1;
    public double SurfaceOpacity { get; set; } = 0.06;
    public double HighlightOpacity { get; set; } = 0.5;
    public double InnerShadowOpacity { get; set; } = 0.15;
    public double ShadowRadius { get; set; } = 24;
    public bool DepthEffect { get; set; } = true;
    public bool ChromaticAberration { get; set; } = true;

    public double RippleAmplitude { get; set; }
    public double RipplePhase { get; set; }
    public double RippleFrequency { get; set; } = 0.35;
    public double RippleDecay { get; set; } = 28;
    public double RippleDirectionX { get; set; } = 1;
    public double RippleDirectionY { get; set; }
    public double GlintPhase { get; set; }
    public double GlintAmount { get; set; }
}

/// <summary>
/// 用 Skia 的 RuntimeEffect 绘制液态玻璃。
/// <para>
/// 渲染顺序严格遵循 AndroidLiquidGlass 文档中的约定
/// （color filter ⇒ blur ⇒ lens ⇒ surface ⇒ highlight ⇒ inner shadow），
/// 并在最外层补上 24dp 的投影。
/// </para>
/// </summary>
internal sealed class GlassRenderer : IDisposable
{
    private SKRuntimeEffect? _refractionEffect;
    private SKRuntimeEffect? _highlightEffect;
    private SKSurface? _blurSurface;
    private SKImage? _blurredBackdrop;
    private SKRectI _blurredRect;
    private float _blurredScale;

#if LEGACY_SKIA
    private LegacyGlassRenderer? _legacy;
#endif

    public string? ShaderError { get; private set; }

    public bool IsAvailable => _refractionEffect != null && _highlightEffect != null;

    public GlassRenderer()
    {
        _refractionEffect = Compile(GlassShaders.Refraction);
        _highlightEffect = Compile(GlassShaders.Highlight);
    }

    private SKRuntimeEffect? Compile(string sksl)
    {
#if LEGACY_SKIA
        // SkiaSharp 2.88（ClassIsland 2.1.0.x / Avalonia 11）用的是 Create
        var effect = SKRuntimeEffect.Create(sksl, out var errors);
#else
        var effect = SKRuntimeEffect.CreateShader(sksl, out var errors);
#endif
        if (effect == null)
        {
            ShaderError = errors;
        }
        return effect;
    }

    public void Draw(SKCanvas canvas, IReadOnlyList<GlassRect> rects, BackdropFrame? frame,
        float scale, SKPointI surfaceOrigin, GlassStyle style)
    {
        if (rects.Count == 0)
        {
            return;
        }

#if LEGACY_SKIA
        // SkiaSharp 2.88 的 RuntimeEffect 在绘制阶段会崩掉进程，走不依赖 SkSL 的实现
        _legacy ??= new LegacyGlassRenderer();
        _legacy.Draw(canvas, rects, frame, scale, surfaceOrigin, style);
        return;
#else

        var content = PrepareContent(frame, scale, style);

        foreach (var rect in rects)
        {
            if (rect.Width < 2 || rect.Height < 2)
            {
                continue;
            }

            canvas.Save();
            canvas.Translate((float)rect.X, (float)rect.Y);
            DrawSingle(canvas, rect, frame, content, scale, surfaceOrigin, style);
            canvas.Restore();
        }
#endif
    }

    private void DrawSingle(SKCanvas canvas, GlassRect rect, BackdropFrame? frame, SKImage? content,
        float scale, SKPointI surfaceOrigin, GlassStyle style)
    {
        var rrect = new SKRoundRect(
            new SKRect(0, 0, (float)rect.Width, (float)rect.Height),
            (float)Math.Min(rect.Radius, Math.Min(rect.Width, rect.Height) / 2));

        // 1. 投影
        var shadowSigma = (float)(style.ShadowRadius * 0.5);
        if (shadowSigma > 0.1)
        {
            using var shadowPaint = new SKPaint
            {
                IsAntialias = true,
                Color = SKColors.Black,
                ImageFilter = SKImageFilter.CreateDropShadowOnly(
                    0,
                    (float)(style.ShadowRadius / 6.0),
                    shadowSigma,
                    shadowSigma,
                    new SKColor(0, 0, 0, 90))
            };
            canvas.DrawRoundRect(rrect, shadowPaint);
        }

        // 2. 玻璃本体（折射 + 色散）
        if (content != null && _refractionEffect != null)
        {
            // SkSL 里的 SDF 以「面板左上角」为原点（画布已在上面 Translate 过），
            // 而 localMatrix 的作用是把图像坐标映射到目标坐标、采样时走逆矩阵，
            // 所以这里传 1/scale，并把偏移量按像素坐标折算后取负。
            var cx = (surfaceOrigin.X - (frame?.ScreenRect.Left ?? 0)) + (float)rect.X * scale;
            var cy = (surfaceOrigin.Y - (frame?.ScreenRect.Top ?? 0)) + (float)rect.Y * scale;
            var matrix = SKMatrix.CreateScaleTranslation(
                1f / scale, 1f / scale, -cx / scale, -cy / scale);

#if LEGACY_SKIA
            using var contentShader = content.ToShader(
                SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, matrix);
#else
            // 越界采样语义严格按上游：Skia RuntimeShader 的 content 输入越界即钳制（Clamp）。
            // 上游 backdrop 由合成器提供天然无界；我们抓屏时以外边距保证永不越界（见 TryCapture 的
            // 动态边距），因此这里的钳制只作兜底，不会拉出「假反射」色带。
            using var contentShader = content.ToShader(
                SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), matrix);
#endif

            // 玻璃条很矮时（课表行常只有 40 DIP），固定的 12 DIP 折射带占掉大半行高、
            // 边缘 24 DIP 折射量超过行高一半，整块玻璃看起来「偏移」（Issue #1 Bug 6：
            // Transparent/Adaptive 右偏几像素、Surface/AdaptiveFull 左上偏）。按短边等比收缩。
            var shortSide = Math.Min(rect.Width, rect.Height);
            var shrink = Math.Min(1.0, shortSide * 0.25 / Math.Max(style.RefractionHeight, 0.01));
            var refractionHeight = style.RefractionHeight * shrink;
            var refractionAmount = style.RefractionAmount * Math.Min(1.0, shortSide * 0.35 / Math.Max(style.RefractionAmount, 0.01));

            var uniforms = new SKRuntimeEffectUniforms(_refractionEffect);
            uniforms["size"] = new[] { (float)rect.Width, (float)rect.Height };
            uniforms["cornerRadii"] = new[]
            {
                (float)rect.Radius, (float)rect.Radius, (float)rect.Radius, (float)rect.Radius
            };
            uniforms["refractionHeight"] = new[] { (float)refractionHeight };
            uniforms["refractionAmount"] = new[] { (float)refractionAmount };
            uniforms["depthEffect"] = new[] { style.DepthEffect ? 1f : 0f };
            uniforms["chromaticAberration"] = new[] { style.ChromaticAberration ? 1f : 0f };
            uniforms["rippleAmp"] = new[] { (float)style.RippleAmplitude };
            uniforms["ripplePhase"] = new[] { (float)style.RipplePhase };
            uniforms["rippleDir"] = new[] { (float)style.RippleDirectionX, (float)style.RippleDirectionY };
            uniforms["rippleFreq"] = new[] { (float)style.RippleFrequency };
            uniforms["rippleDecay"] = new[] { (float)style.RippleDecay };

            var children = new SKRuntimeEffectChildren(_refractionEffect);
            children["content"] = contentShader;

#if LEGACY_SKIA
            using var shader = _refractionEffect.ToShader(false, uniforms, children);
#else
            using var shader = _refractionEffect.ToShader(uniforms, children);
#endif
            using var paint = new SKPaint { Shader = shader, IsAntialias = true };
            canvas.DrawRoundRect(rrect, paint);
        }
        else
        {
            using var paint = new SKPaint
            {
                Color = new SKColor(0x20, 0x20, 0x28, (byte)Math.Clamp(style.SurfaceOpacity * 600, 40, 200)),
                IsAntialias = true
            };
            canvas.DrawRoundRect(rrect, paint);
        }

        // 3. 表面着色（提高可读性）
        if (style.SurfaceOpacity > 0.001)
        {
            using var paint = new SKPaint
            {
                Color = new SKColor(255, 255, 255, (byte)Math.Clamp(style.SurfaceOpacity * 255, 0, 255)),
                IsAntialias = true
            };
            canvas.DrawRoundRect(rrect, paint);
        }

        // 4. 边光（0.5dp 描边 + 0.25dp 模糊，按 SDF 法线加权，Plus 叠加）
        if (style.HighlightOpacity > 0.001 && _highlightEffect != null)
        {
            canvas.Save();
            canvas.ClipRoundRect(rrect, SKClipOperation.Intersect, true);

            var uniforms = new SKRuntimeEffectUniforms(_highlightEffect);
            uniforms["size"] = new[] { (float)rect.Width, (float)rect.Height };
            uniforms["cornerRadii"] = new[]
            {
                (float)rect.Radius, (float)rect.Radius, (float)rect.Radius, (float)rect.Radius
            };
            uniforms["angle"] = new[] { (float)(Math.PI / 4) };
            uniforms["falloff"] = new[] { 1f };
            uniforms["glintPhase"] = new[] { (float)style.GlintPhase };
            uniforms["glintAmount"] = new[] { (float)style.GlintAmount };
            uniforms["opacity"] = new[] { (float)style.HighlightOpacity };

#if LEGACY_SKIA
            using var shader = _highlightEffect.ToShader(false, uniforms, null);
#else
            using var shader = _highlightEffect.ToShader(uniforms);
#endif
            using var paint = new SKPaint
            {
                Shader = shader,
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2f,
                BlendMode = SKBlendMode.Plus,
                MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.25f)
            };
            canvas.DrawRoundRect(rrect, paint);
            canvas.Restore();
        }

        // 5. 内阴影
        if (style.InnerShadowOpacity > 0.001)
        {
            canvas.Save();
            canvas.ClipRoundRect(rrect, SKClipOperation.Intersect, true);
            using var inverted = BuildInvertedPath(rrect, (float)Math.Max(rect.Width, rect.Height));
            using var paint = new SKPaint
            {
                Color = new SKColor(0, 0, 0, (byte)Math.Clamp(style.InnerShadowOpacity * 255, 0, 255)),
                IsAntialias = true,
                MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, (float)Math.Max(1, style.ShadowRadius * 0.35))
            };
            canvas.Translate(0, (float)Math.Min(style.ShadowRadius, rect.Height / 2));
            canvas.DrawPath(inverted, paint);
            canvas.Restore();
        }
    }

    private static SKPath BuildInvertedPath(SKRoundRect rrect, float inflate)
    {
        using var outer = new SKPath();
        var bounds = rrect.Rect;
        outer.AddRect(new SKRect(bounds.Left - inflate, bounds.Top - inflate,
            bounds.Right + inflate, bounds.Bottom + inflate));

        using var inner = new SKPath();
        inner.AddRoundRect(rrect);

        var result = outer.Op(inner, SKPathOp.Difference);
        return result ?? new SKPath();
    }

    /// <summary>
    /// 生成“饱和度提升 + 模糊”后的背景图（对应上游 vibrancy() + blur() 的顺序：先色彩再模糊）。
    /// </summary>
    private SKImage? PrepareContent(BackdropFrame? frame, float scale, GlassStyle style)
    {
        if (frame == null)
        {
            return null;
        }

        // 完全透明的材质：没有任何色彩/模糊处理，直接把桌面像素喂给折射着色器。
        if (style.BlurRadius <= 0.05 && Math.Abs(style.Saturation - 1.0) < 0.01 &&
            Math.Abs(style.Brightness) < 0.001 && Math.Abs(style.Contrast - 1.0) < 0.001)
        {
            return frame.Image;
        }

        var rect = frame.ScreenRect;
        if (_blurredBackdrop != null && _blurredRect == rect && Math.Abs(_blurredScale - scale) < 0.01 &&
            _lastBlur == style.BlurRadius && _lastSaturation == style.Saturation &&
            _lastBrightness == style.Brightness && _lastContrast == style.Contrast)
        {
            return _blurredBackdrop;
        }

        _lastBlur = style.BlurRadius;
        _lastSaturation = style.Saturation;
        _lastBrightness = style.Brightness;
        _lastContrast = style.Contrast;
        _blurredBackdrop?.Dispose();
        _blurredBackdrop = null;

        var info = new SKImageInfo(rect.Width, rect.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (_blurSurface == null || _blurWidth != rect.Width || _blurHeight != rect.Height)
        {
            _blurSurface?.Dispose();
            _blurSurface = SKSurface.Create(info);
            _blurWidth = rect.Width;
            _blurHeight = rect.Height;
        }

        var canvas = _blurSurface.Canvas;
        canvas.Clear(SKColors.Transparent);

        // 上游 blur(radius) 把 radius 原样作为 Skia 模糊的 sigma（BlurEffect → SkImageFilters::Blur），
        // 不再乘 0.65 的经验系数，与上游及 LegacyGlassRenderer 的口径保持一致。
        var sigma = (float)Math.Max(0.1, style.BlurRadius * scale);
        using var colorFilter = SKColorFilter.CreateColorMatrix(
            ColorControlsMatrix((float)style.Brightness, (float)style.Contrast, (float)style.Saturation));
        // 模糊滤波与上游一致用 Clamp 边缘（上游 BlurEffect 默认 TileMode.Clamp）；
        // 抓屏边距已保证采样不越界，边缘不会拉伸出色带。
        using var filter = SKImageFilter.CreateBlur(
            sigma, sigma, SKShaderTileMode.Clamp,
            SKImageFilter.CreateColorFilter(colorFilter));
        using var paint = new SKPaint { ImageFilter = filter, IsAntialias = true };
        canvas.DrawImage(frame.Image, 0, 0, paint);

        _blurredBackdrop = _blurSurface.Snapshot();
        _blurredRect = rect;
        _blurredScale = scale;
        return _blurredBackdrop;
    }

    private int _blurWidth;
    private int _blurHeight;
    private double _lastBlur = -1;
    private double _lastSaturation = -1;
    private double _lastBrightness = double.NaN;
    private double _lastContrast = double.NaN;

    /// <summary>
    /// 上游 <c>colorControlsColorFilter(brightness, contrast, saturation)</c> 的等价矩阵：
    /// 亮度权重 0.213/0.715/0.072，contrast 绕中灰缩放，最后叠 brightness 平移（0~255 尺度）。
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

        var cr = c * r;
        var cg = c * g;
        var cb = c * b;
        var cs = c * saturation;

        return new[]
        {
            cr + cs, cg, cb, 0f, t,
            cr, cg + cs, cb, 0f, t,
            cr, cg, cb + cs, 0f, t,
            0f, 0f, 0f, 1f, 0f
        };
    }

    public void Dispose()
    {
        _refractionEffect?.Dispose();
        _highlightEffect?.Dispose();
        _blurSurface?.Dispose();
        _blurredBackdrop?.Dispose();
    }
}
