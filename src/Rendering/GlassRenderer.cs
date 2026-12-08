using System;
using System.Collections.Generic;
using ClassIsland.LiquidGlass.Backdrop;
using ClassIsland.LiquidGlass.Rendering;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Rendering;

/// <summary>
/// 边光样式，与上游 HighlightStyle 一一对应。
/// </summary>
internal enum HighlightStyle
{
    /// <summary>上游 HighlightStyle.Default：沿 45° 方向、正负两侧对称发亮。</summary>
    Default = 0,

    /// <summary>上游 HighlightStyle.Ambient：只取正半边，整圈边缘均匀。</summary>
    Ambient = 1,

    /// <summary>上游 HighlightStyle.Plain：不带着色器，纯色描边。</summary>
    Plain = 2
}

/// <summary>
/// 一块玻璃面板的几何参数（坐标相对于绘制表面，单位为 DIP）。
/// </summary>
internal readonly record struct GlassRect(double X, double Y, double Width, double Height, double Radius, double Opacity = 1.0);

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
    public double HighlightOpacity { get; set; } = 1.0;

    /// <summary>边光样式，对应上游 HighlightStyle 的三种实现。</summary>
    public HighlightStyle HighlightStyle { get; set; } = HighlightStyle.Default;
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

    /// <summary>
    /// 是否允许走 SkSL（RuntimeEffect）绘制路径。
    /// SkiaSharp 2.88 的 RuntimeEffect 只在 CPU 表面崩（SkVM 代码生成 bug，二分实锤），
    /// GPU 表面全部正常——所以只有 GpuBakeEngine 的实例置 true，主线程 CPU 烘焙保持 Legacy。
    /// </summary>
    public bool UseSksl { get; set; }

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
        // SkiaSharp 2.88 的 RuntimeEffect 在 CPU 表面绘制阶段会崩掉进程（GPU 表面正常），
        // 主线程 CPU 烘焙走不依赖 SkSL 的实现；GPU 烘焙线程上的实例 UseSksl=true，走下面的 SkSL 路径。
        if (!UseSksl)
        {
            _legacy ??= new LegacyGlassRenderer();
            _legacy.Draw(canvas, rects, frame, scale, surfaceOrigin, style);
            return;
        }
#endif

        var content = PrepareContent(frame, scale, style);

        foreach (var rect in rects)
        {
            if (rect.Width < 2 || rect.Height < 2)
            {
                continue;
            }

            canvas.Save();
            canvas.Translate((float)rect.X, (float)rect.Y);
            // 行自身的透明度直接压在这块玻璃上（旧路径与 DComp 必须一致）
            var opacity = Math.Clamp(rect.Opacity, 0, 1);
            if (opacity < 0.999)
            {
                using var layerPaint = new SKPaint
                {
                    Color = new SKColor(0, 0, 0, (byte)Math.Round(opacity * 255))
                };
                canvas.SaveLayer(layerPaint);
                DrawSingle(canvas, rect, frame, content, scale, surfaceOrigin, style);
                canvas.Restore();
            }
            else
            {
                DrawSingle(canvas, rect, frame, content, scale, surfaceOrigin, style);
            }

            canvas.Restore();
        }
    }

    private void DrawSingle(SKCanvas canvas, GlassRect rect, BackdropFrame? frame, SKImage? content,
        float scale, SKPointI surfaceOrigin, GlassStyle style)
    {
        var w = (float)rect.Width;
        var h = (float)rect.Height;
        var radius = (float)Math.Min(rect.Radius, Math.Min(w, h) / 2);
        var rrect = new SKRoundRect(new SKRect(0, 0, w, h), radius);

        // 投影 / 表面 / 边光 / 内阴影与 Legacy 共用同一实现：
        // 1.0 时代的 SkSL 版这些组件参数（投影 sigma/透明度、描边宽度、内影偏移）从未随
        // Legacy 的上游对齐更新过，画面不一致——用户验证过的画面以 Legacy 为准，这里直接复用。
        _legacyFx ??= new LegacyGlassRenderer();

        // 1. 投影
        if (style.ShadowRadius > 0.1)
        {
            _legacyFx.DrawShadow(canvas, w, h, radius, scale, style);
        }

        // 2. 玻璃本体（折射 + 色散）——GPU 上唯一走 SkSL 的部分
        if (content != null && frame != null && style.RefractionHeight > 0.5 && _refractionEffect != null)
        {
            // SkSL 里的 SDF 以「面板左上角」为原点（画布已在上面 Translate 过），
            // 而 localMatrix 的作用是把图像坐标映射到目标坐标、采样时走逆矩阵，
            // 所以这里传 1/scale，并把偏移量按像素坐标折算后取负。
            var cx = (surfaceOrigin.X - frame.ScreenRect.Left) + (float)rect.X * scale;
            var cy = (surfaceOrigin.Y - frame.ScreenRect.Top) + (float)rect.Y * scale;
            var matrix = SKMatrix.CreateScaleTranslation(
                1f / scale, 1f / scale, -cx / scale, -cy / scale);

            // 越界采样语义按上游：越界即钳制（Clamp）；抓屏边距已保证采样不越界（见 TryCapture）。
#if LEGACY_SKIA
            using var contentShader = content.ToShader(
                SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, matrix);
#else
            using var contentShader = content.ToShader(
                SKShaderTileMode.Clamp, SKShaderTileMode.Clamp,
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None), matrix);
#endif

            // 上游全部用法里折射量都不超过短边一半（按钮 24/48、底栏 24/64、放大镜 24/96），
            // 严格对齐上游：折射量不设上限，原样取负代入着色器（符号见下方 uniforms）。
            // 上游全部用法里折射量都不超过短边一半（按钮 24/48、底栏 24/64、放大镜 24/96），
            // 与 LegacyGlassRenderer.DrawRefraction 同一套取值。
            var refractionHeight = style.RefractionHeight;
            var refractionAmount = style.RefractionAmount;

            var uniforms = new SKRuntimeEffectUniforms(_refractionEffect);
            uniforms["size"] = new[] { (float)rect.Width, (float)rect.Height };
            uniforms["cornerRadii"] = new[]
            {
                (float)rect.Radius, (float)rect.Radius, (float)rect.Radius, (float)rect.Radius
            };
            uniforms["refractionHeight"] = new[] { (float)refractionHeight };
            // 逐字符对齐上游 effects/Lens.kt：
            //   setFloatUniform("refractionAmount", -refractionAmount)
            // 着色器里 refractedCoord = coord + d*grad（grad 指向形状外），负数即向形状内部取样，
            // 边角呈放大镜状、采样不会出界。传正号是向外取样，边沿会去吃形状外的内容。
            uniforms["refractionAmount"] = new[] { -(float)refractionAmount };
            uniforms["depthEffect"] = new[] { style.DepthEffect ? 1f : 0f };
            uniforms["chromaticAberration"] = new[] { style.ChromaticAberration ? 1f : 0f };
            // 晃动在两条路径里都由几何形变承担（ApplyWobble 改 rects），着色器水波是
            // 1.0 时代的额外效果、Legacy 从未有过——置零保持画面一致。
            uniforms["rippleAmp"] = new[] { 0f };
            uniforms["ripplePhase"] = new[] { 0f };
            uniforms["rippleDir"] = new[] { 1f, 0f };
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

        // 4. 边光 / 环境光：与上游同一套公式，由 CPU 烘成 alpha mask 再描边
        //    （GPU 侧直接跑运行时着色器在 SkiaSharp 2.88 + WGL 上会触发原生崩溃，已回退）。
        if (style.HighlightOpacity > 0.001)
        {
            _legacyFx.DrawHighlight(canvas, w, h, radius, scale, style);
        }

        // 5. 内阴影
        if (style.InnerShadowOpacity > 0.001)
        {
            _legacyFx.DrawInnerShadow(canvas, w, h, radius, scale, style);
        }
    }

    private LegacyGlassRenderer? _legacyFx;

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
        _legacyFx?.Dispose();
    }
}
