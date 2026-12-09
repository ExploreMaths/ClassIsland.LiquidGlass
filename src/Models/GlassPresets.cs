using System;

namespace ClassIsland.LiquidGlass.Models;

/// <summary>
/// 一套预设材质的固定参数。对应设置页里下拉框的选项。
/// </summary>
public sealed record GlassPresetValues(
    double RefractionHeight,
    double RefractionAmount,
    double BlurRadius,
    double Saturation,
    double SurfaceOpacity,
    double HighlightOpacity,
    double InnerShadowOpacity,
    double ShadowRadius,
    bool DepthEffect,
    bool ChromaticAberration,
    bool AdaptiveForeground,
    bool AdaptiveBackground);

/// <summary>
/// 内置预设。参数取自 AndroidLiquidGlass 的几种按钮材质：
/// Transparent / Adaptive 是全透 lens-only，边缘按上游 MagnifierContent 的
/// lens(depthEffect: true, chromaticAberration: true) 带彩色折射纹；
/// Surface 在透明底上加一层磨砂；AdaptiveFull 连材质一起交给亮度决定。
/// </summary>
public static class GlassPresets
{
    public const string Transparent = "transparent";
    public const string Surface = "surface";
    public const string Adaptive = "adaptive";
    public const string AdaptiveFull = "adaptivefull";
    public const string Custom = "custom";

    // 全透明主体 + 上游 Magnifier 式彩色边缘：无模糊、无表面着色、无内阴影，
    // 只留透镜与边缘色散（depthEffect + chromaticAberration）。
    public static readonly GlassPresetValues TransparentValues = new(
        RefractionHeight: 12,
        RefractionAmount: 24,
        BlurRadius: 0,
        Saturation: 1.0,
        SurfaceOpacity: 0,
        HighlightOpacity: 1,
        InnerShadowOpacity: 0,
        ShadowRadius: 24,
        DepthEffect: true,
        ChromaticAberration: true,
        AdaptiveForeground: false,
        AdaptiveBackground: false);

    // 严格对齐上游 LiquidButton(surfaceColor = White 0.3)：
    // vibrancy()（饱和度 1.5）+ blur(2dp) + lens(12dp, 24dp) + 白色 0.3 表面，
    // 无 depthEffect、无内阴影、无色散。
    public static readonly GlassPresetValues SurfaceValues = new(
        RefractionHeight: 12,
        RefractionAmount: 24,
        BlurRadius: 2,
        Saturation: 1.5,
        SurfaceOpacity: 0.3,
        HighlightOpacity: 1,
        InnerShadowOpacity: 0,
        ShadowRadius: 24,
        DepthEffect: false,
        ChromaticAberration: false,
        AdaptiveForeground: false,
        AdaptiveBackground: false);


    /// <summary>严格对齐上游 AdaptiveLuminanceGlassContent：
    /// 亮度→brightness / contrast / blur 动态映射（公式见 LiquidGlassSurface.StepAdaptiveBackground，
    /// 与上游逐字符一致），lens(24dp, 24dp, depthEffect: true)，无色散；文字颜色随亮度。
    /// （上游 amount 取短边一半，40 DIP 课表行约等于 20~24 DIP，这里取 24。）</summary>
    public static readonly GlassPresetValues AdaptiveFullValues = new(
        RefractionHeight: 24,
        RefractionAmount: 24,
        BlurRadius: 0,
        Saturation: 1.0,
        SurfaceOpacity: 0,
        HighlightOpacity: 1,
        InnerShadowOpacity: 0,
        ShadowRadius: 24,
        DepthEffect: true,
        ChromaticAberration: false,
        AdaptiveForeground: true,
        AdaptiveBackground: true);

    /// <summary>产品默认档：材质同 Transparent（桌面原样透过），只把文字颜色交给背景亮度。
    /// 与 README 里的截图一致——岛内保持桌面本身的明暗与纹理，不额外提亮、不加白膜。
    /// 上游 AdaptiveLuminanceGlassContent 那一档（材质也随亮度）对应下面的 AdaptiveFullValues。</summary>
    public static readonly GlassPresetValues AdaptiveValues = TransparentValues with
    {
        AdaptiveForeground = true
    };

    /// <summary>返回预设参数；<c>custom</c> 或未知值返回 null（表示使用用户自己填的参数）。</summary>
    public static GlassPresetValues? Resolve(string? preset)
    {
        return preset?.Trim().ToLowerInvariant() switch
        {
            Transparent => TransparentValues,
            Surface => SurfaceValues,
            Adaptive => AdaptiveValues,
            AdaptiveFull or "adaptive-full" or "adaptive_full" => AdaptiveFullValues,
            _ => null
        };
    }

    public static string Describe(string? preset)
    {
        return preset?.Trim().ToLowerInvariant() switch
        {
            Transparent => "全透明透镜，无模糊无着色，边缘带 Magnifier 式彩色折射纹。",
            Surface => "上游 LiquidButton 磨砂款：模糊 2dp、饱和度 1.5，表面叠加 30% 白色。",
            Adaptive => "材质与 Transparent 相同（全透明 + 彩色边缘），文字颜色随玻璃背后的明暗自动切换为黑或白。",
            AdaptiveFull or "adaptive-full" or "adaptive_full" =>
                "上游自适应亮度玻璃：文字颜色与材质一并随亮度变化，背景越亮越白越模糊，越暗越清晰，带 depthEffect 透镜。",
            _ => "使用下方自定义参数。"
        };
    }

    public static bool IsKnown(string? preset) =>
        preset?.Trim().ToLowerInvariant() is Transparent or Surface or Adaptive or AdaptiveFull
            or "adaptive-full" or "adaptive_full" or Custom;

    public static GlassPresetValues? Active(string? preset) => Resolve(preset);
}
