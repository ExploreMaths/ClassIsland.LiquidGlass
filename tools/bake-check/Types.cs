// 只为离线校验工具准备的最小类型副本：字段与 src 中同名类型一致。
using System;
using SkiaSharp;

namespace ClassIsland.LiquidGlass.Rendering
{
    public enum HighlightStyle { Default = 0, Ambient = 1, Plain = 2 }

    public readonly record struct GlassRect(double X, double Y, double Width, double Height, double Radius);

    public sealed class GlassStyle
    {
        public double RefractionHeight { get; set; } = 12;
        public double RefractionAmount { get; set; } = 24;
        public double BlurRadius { get; set; } = 14;
        public double Saturation { get; set; } = 1.5;
        public double Brightness { get; set; }
        public double Contrast { get; set; } = 1;
        public double SurfaceOpacity { get; set; } = 0.06;
        public double HighlightOpacity { get; set; } = 1.0;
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
}

namespace ClassIsland.LiquidGlass.Backdrop
{
    public sealed class BackdropFrame : IDisposable
    {
        public SKImage Image { get; }
        public SKRectI ScreenRect { get; }
        public float RenderScaling { get; }
        public BackdropFrame(SKImage image, SKRectI screenRect, float renderScaling)
        { Image = image; ScreenRect = screenRect; RenderScaling = renderScaling; }
        public void Dispose() => Image.Dispose();
    }
}
