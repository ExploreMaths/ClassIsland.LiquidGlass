using System;
using System.Collections.Generic;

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
internal readonly record struct GlassRect(double X, double Y, double Width, double Height, double Radius, double Opacity = 1.0, int BandId = 0);

/// <summary>
/// 一次背景亮度采样的结果：<see cref="Average"/> 供材质与兼容回退使用，
/// <see cref="Columns"/> 是沿玻璃水平方向均分的 128 个采样列（自左向右，已叠加玻璃表面色），
/// 分辨率足以按每个字符的中心位置独立决定黑/白，不必整行或按大段统一取平均。
/// </summary>
internal sealed class LuminanceSample
{
    public const int ColumnCount = 128;

    public LuminanceSample(double average, double[] columns, LuminanceBandSample[]? bands = null)
    {
        Average = average;
        Columns = columns;
        Bands = bands ?? Array.Empty<LuminanceBandSample>();
    }

    public double Average { get; }
    public double[] Columns { get; }
    /// <summary>各玻璃带独立的 128 列亮度样本；为空时退回整块并集采样（兼容旧调用）。</summary>
    public LuminanceBandSample[] Bands { get; }

    public static LuminanceSample Uniform(double value)
    {
        var columns = new double[ColumnCount];
        Array.Fill(columns, value);
        return new LuminanceSample(value, columns);
    }
}

/// <summary>
/// 单条玻璃带的亮度采样：几何为玻璃窗口局部像素坐标（与 <see cref="GlassLayer.Rect"/> 同口径），
/// <see cref="Columns"/> 覆盖该玻璃带完整宽度并均分为 128 列，避免多行宽度不同或左右 15% 文字盲区。
/// </summary>
internal sealed class LuminanceBandSample
{
    public LuminanceBandSample(int x, int y, int width, int height, double average, double[] columns, int bandId = 0)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
        Average = average;
        Columns = columns;
        BandId = bandId;
    }

    /// <summary>玻璃带身份（来自产生该带的 Border/容器）；用于跨帧匹配状态，避免按数组下标串行。</summary>
    public int BandId { get; }

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }
    public double Average { get; }
    public double[] Columns { get; }
}

/// <summary>
/// 一帧玻璃的材质参数。默认值对应 AndroidLiquidGlass 的
/// vibrancy + blur(4dp) + lens(12dp, 24dp) + 0.5dp 白色边光 + 24dp 内外阴影。
/// </summary>
internal sealed class GlassStyle
{
    public double RefractionHeight { get; set; } = 12;
    public double RefractionAmount { get; set; } = 24;
    /// <summary>白边粗细倍率（50%=1×，100%=2×），直通与非直通共用同一白边公式。</summary>
    public double StrokeThicknessScale { get; set; } = 2.0;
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


/// <summary>
/// 把「按裁切后可见区宽度均分」的 128 列亮度重映射到「按玻璃带完整宽度均分」的 128 列。
/// 当玻璃带部分移出屏幕/输出矩形时，直接用可见区列去对完整带坐标会整体压缩或偏移，
/// 导致文字按错误列取色；统一在回读阶段重映射，后续 UI 始终按完整带矩形映射。
/// </summary>
internal static class LuminanceColumnRemap
{
    public static double[] ToFullBand(double[] raw, int sourceX0, int sourceWidth, int fullX0, int fullWidth)
    {
        var cols = raw.Length;
        if (cols == 0 || sourceWidth <= 0 || fullWidth <= 0 ||
            (sourceX0 == fullX0 && sourceWidth == fullWidth))
        {
            return raw;
        }

        var result = new double[cols];
        for (var i = 0; i < cols; i++)
        {
            var fullCenter = fullX0 + (i + 0.5) / cols * fullWidth;
            var sourcePos = (fullCenter - sourceX0) / sourceWidth * cols - 0.5;
            if (sourcePos <= 0)
            {
                result[i] = raw[0];
            }
            else if (sourcePos >= cols - 1)
            {
                result[i] = raw[cols - 1];
            }
            else
            {
                var i0 = (int)Math.Floor(sourcePos);
                var f = sourcePos - i0;
                result[i] = raw[i0] * (1.0 - f) + raw[i0 + 1] * f;
            }
        }
        return result;
    }
}
