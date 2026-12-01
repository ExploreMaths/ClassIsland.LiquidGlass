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
/// Transparent 是全透的 lens-only，Surface 在其上加了一层磨砂；
/// Adaptive 的材质与 Transparent 相同，只把文字颜色交给背景亮度决定；
/// AdaptiveFull 连材质一起交给亮度决定（上游 Adaptive luminance glass 的 colorControls + blur）。
/// </summary>
public static class GlassPresets
{
    public const string Transparent = "transparent";
    public const string Surface = "surface";
    public const string Adaptive = "adaptive";
    public const string AdaptiveFull = "adaptivefull";
    public const string Custom = "custom";

    public static readonly GlassPresetValues TransparentValues = new(
        RefractionHeight: 12,
        RefractionAmount: 24,
        BlurRadius: 0,
        Saturation: 1.0,
        SurfaceOpacity: 0,
        HighlightOpacity: 0.5,
        InnerShadowOpacity: 0,
        ShadowRadius: 24,
        DepthEffect: false,
        ChromaticAberration: false,
        AdaptiveForeground: false,
        AdaptiveBackground: false);

    public static readonly GlassPresetValues SurfaceValues = new(
        RefractionHeight: 12,
        RefractionAmount: 24,
        BlurRadius: 4,
        Saturation: 1.5,
        SurfaceOpacity: 0.08,
        HighlightOpacity: 0.5,
        InnerShadowOpacity: 0.12,
        ShadowRadius: 24,
        DepthEffect: true,
        ChromaticAberration: false,
        AdaptiveForeground: false,
        AdaptiveBackground: false);

    /// <summary>材质同 Transparent，只把文字颜色交给背景亮度。</summary>
    public static readonly GlassPresetValues AdaptiveValues = TransparentValues with
    {
        AdaptiveForeground = true
    };

    /// <summary>文字颜色 + 材质（brightness / contrast / saturation / blur）一起随亮度。</summary>
    public static readonly GlassPresetValues AdaptiveFullValues = TransparentValues with
    {
        AdaptiveForeground = true,
        AdaptiveBackground = true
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
            Transparent => "模糊与表面着色均为 0，桌面原样透过，仅在边缘发生折射。",
            Surface => "模糊 4dp、饱和度 1.5，表面叠加轻微白色，呈磨砂玻璃效果。",
            Adaptive => "材质与 Transparent 相同，文字颜色随玻璃背后的明暗自动切换为黑或白。",
            AdaptiveFull or "adaptive-full" or "adaptive_full" =>
                "文字颜色与材质一并自适应：背景越亮，玻璃越亮越模糊；背景越暗，玻璃越暗越清晰。",
            _ => "使用下方自定义参数。"
        };
    }

    public static bool IsKnown(string? preset) =>
        preset?.Trim().ToLowerInvariant() is Transparent or Surface or Adaptive or AdaptiveFull
            or "adaptive-full" or "adaptive_full" or Custom;

    public static GlassPresetValues? Active(string? preset) => Resolve(preset);
}
