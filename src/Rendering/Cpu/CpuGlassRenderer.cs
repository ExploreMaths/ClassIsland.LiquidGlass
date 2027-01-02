using System;
using System.Diagnostics;
using System.Numerics;
using ClassIsland.LiquidGlass.Interop;
using ClassIsland.LiquidGlass.Rendering.Dcomp;

namespace ClassIsland.LiquidGlass.Rendering.Cpu;

/// <summary>
/// CPU 软件渲染路径：抓屏（Magnification，引擎内部过滤岛窗口）→ 进程内按 DComp 着色器
/// （BackdropShaders.cs）的同一套公式逐趟移植（降采样+色控 → 稠密高斯 → 投影/内阴影遮罩 →
/// 折射/表面/边光/内阴影合成）→ 输出预乘 BGRA 位图，由控件自己画进可视树。
/// <para>
/// 与 DComp 分层窗口的区别：玻璃画在宿主窗口内部，因此可以被系统录屏/截图拍到（用户要的正是这一点），
/// 代价是要走 CPU。所有像素坐标均为「窗口位图局部坐标」（含弹簧 margin 外扩）。
/// </para>
/// </summary>
internal sealed class CpuGlassRenderer : IDisposable
{
    private enum SourceMode
    {
        Sharp = 0,
        ColorOnly = 1,
        Blur = 2
    }

    private struct BandData
    {
        public float X, Y, W, H, Hx, Hy, R, Opacity;
        public int Id;
    }

    private readonly CpuScreenCapture _capture;

    // 背景半分辨率缓冲（RGBA float），_halfA 最终保存「模糊后」的合成源
    private float[] _halfA = Array.Empty<float>();
    private float[] _halfB = Array.Empty<float>();
    // 投影/内阴影遮罩（单通道 alpha，半分辨率）
    private float[] _shadowA = Array.Empty<float>();
    private float[] _shadowB = Array.Empty<float>();
    private float[] _innerA = Array.Empty<float>();
    private float[] _innerB = Array.Empty<float>();
    private int _bufW, _bufH;

    // 几何未变时复用投影/内阴影遮罩（与 DComp 的 _shadowDirty 一致）
    private int _shadowKey;

    private byte[] _out = Array.Empty<byte>();
    private int _w, _h;

    private long _frames;
    private long _failFrames;
    private double _avgMs;
    private DateTime _lastStatLog = DateTime.MinValue;

    public CpuGlassRenderer(Avalonia.Controls.Window window)
    {
        _capture = new CpuScreenCapture(window);
    }

    public bool IsReady => _capture.IsReady;
    public string? Error => _capture.IsReady ? null : _capture.Error;

    /// <summary>最近一帧输出的预乘 BGRA 位图（宽 <see cref="Width"/>、高 <see cref="Height"/>）。</summary>
    public byte[] Pixels => _out;
    public int Width => _w;
    public int Height => _h;
    public long Frames => _frames;
    public long FailFrames => _failFrames;
    public double LastMs { get; private set; }

    /// <summary>一帧玻璃参数的常量（对应 SetConstants 的标量）。</summary>
    private readonly struct Constants
    {
        public readonly float RefractionHeight, RefractionAmount, Saturation, Brightness, Contrast;
        public readonly float Opacity, HighlightOpacity, InnerShadowOpacity;
        public readonly float StrokeWidth, StrokeBlur;
        public readonly float ShadowOy, InnerSigma;
        public readonly bool Chromatic, DepthEffect;
        public readonly int HighlightStyle;

        public Constants(BackdropStyle p)
        {
            RefractionHeight = MathF.Max(1f, (float)p.RefractionHeight);
            RefractionAmount = (float)p.RefractionAmount;
            Saturation = (float)p.Saturation;
            Brightness = (float)p.Brightness;
            Contrast = (float)p.Contrast;
            Opacity = (float)p.SurfaceOpacity;
            HighlightOpacity = (float)p.HighlightOpacity;
            InnerShadowOpacity = (float)p.InnerShadowOpacity;
            StrokeWidth = (float)(Math.Max(1.0, Math.Ceiling(0.5 * p.Scale) * 2.0) *
                                  Math.Max(0.1, p.StrokeThicknessScale));
            StrokeBlur = 0.25f * (float)p.Scale;
            ShadowOy = MathF.Max(0f, (float)p.ShadowRadius / 6f);
            // InnerSigma：DComp 里是像素单位，但 PSInner 的 coord 是窗口像素 → 直接用 p.ShadowRadius
            InnerSigma = MathF.Max(1f, (float)p.ShadowRadius);
            Chromatic = p.ChromaticAberration;
            DepthEffect = p.DepthEffect;
            HighlightStyle = (int)p.HighlightStyle;
        }
    }

    private static BackdropStyle SanitizeStyle(BackdropStyle p)
    {
        double Clamp(double v, double fallback, double min, double max)
            => double.IsFinite(v) ? Math.Clamp(v, min, max) : fallback;
        var scale = Clamp(p.Scale, 1, 0.1, 8);
        return p with
        {
            CornerRadius = Clamp(p.CornerRadius, 8 * scale, 0, 128 * scale),
            RefractionHeight = Clamp(p.RefractionHeight, 12 * scale, 0, 96 * scale),
            StrokeThicknessScale = Clamp(p.StrokeThicknessScale, 1, 0.1, 8),
            RefractionAmount = Clamp(p.RefractionAmount, 24 * scale, 0, 192 * scale),
            BlurRadius = Clamp(p.BlurRadius, 0, 0, 128 * scale),
            Saturation = Clamp(p.Saturation, 1, 0, 4),
            Brightness = Clamp(p.Brightness, 0, -1, 1),
            Contrast = Clamp(p.Contrast, 1, 0, 4),
            SurfaceOpacity = Clamp(p.SurfaceOpacity, 0, 0, 1),
            HighlightOpacity = Clamp(p.HighlightOpacity, 1, 0, 2),
            InnerShadowOpacity = Clamp(p.InnerShadowOpacity, 0, 0, 1),
            Scale = scale,
            ShadowRadius = Clamp(p.ShadowRadius, 24 * scale, 0, 96 * scale)
        };
    }

    public bool Render(int left, int top, int width, int height, GlassLayer[] bands, BackdropStyle p, out LuminanceSample? luminance)
    {
        luminance = null;
        if (bands.Length == 0 || width < 2 || height < 2)
        {
            _w = 0;
            _h = 0;
            return false;
        }

        p = SanitizeStyle(p);

        if (!_capture.Capture(left, top, width, height))
        {
            _failFrames++;
            return false;
        }

        var sw = Stopwatch.StartNew();
        var frame = _capture.Frame;
        EnsureBuffers(width, height);
        if (_out.Length < width * height * 4)
        {
            _out = new byte[width * height * 4];
        }

        _w = width;
        _h = height;
        Array.Clear(_out, 0, width * height * 4);

        var hw = Math.Max(1, width / 2);
        var hh = Math.Max(1, height / 2);
        var c = new Constants(p);
        var bd = new BandData[bands.Length];
        for (var i = 0; i < bands.Length; i++)
        {
            var b = bands[i];
            bd[i] = new BandData
            {
                X = b.Rect.X, Y = b.Rect.Y, W = b.Rect.Width, H = b.Rect.Height,
                Hx = b.Rect.Width * 0.5f, Hy = b.Rect.Height * 0.5f,
                R = MathF.Max(1f, (float)b.CornerRadius),
                Opacity = Math.Clamp((float)b.Opacity, 0f, 1f),
                Id = b.BandId
            };
        }

        var neutral = Math.Abs(p.Saturation - 1) < 0.01 && Math.Abs(p.Brightness) < 0.001 &&
                      Math.Abs(p.Contrast - 1) < 0.01;
        var needBlur = p.BlurRadius > 0.05;
        var needColor = !neutral;
        var colorOnly = needColor && !needBlur;
        var mode = needBlur ? SourceMode.Blur : colorOnly ? SourceMode.ColorOnly : SourceMode.Sharp;

        // 1) 降采样 + 色控；2) 稠密高斯（H→B，V→A）
        if (needColor || needBlur)
        {
            Downsample(frame, width, height, _halfA, hw, hh, c.Saturation, c.Brightness, c.Contrast);
            if (needBlur)
            {
                var sigmaTex = (float)(p.BlurRadius * 0.5);
                var taps = (int)Math.Clamp(Math.Ceiling(3.0 * sigmaTex / 1.3), 3.0, 40.0);
                var stepTex = (float)(3.0 * sigmaTex / taps);
                BlurDense(_halfA, _halfB, hw, hh, stepTex, taps, sigmaTex, horizontal: true);
                BlurDense(_halfB, _halfA, hw, hh, stepTex, taps, sigmaTex, horizontal: false);
            }
        }

        // 3) 投影 / 内阴影遮罩（几何+半径不变时复用）
        var key = ShadowKey(bands, p, width, height);
        if (key != _shadowKey)
        {
            _shadowKey = key;
            BuildShadow(bd, c, width, height, hw, hh, _shadowA);
            // 模糊 sigma 以玻璃局部像素为准：半分辨率纹理上 1 个 texel = width/hw 个玻璃像素，
            // 不能再按虚拟屏宽度缩放（否则玻璃越窄/屏幕越大，阴影越弱，还与分辨率变化耦合）。
            var shadowSigma = (float)(SanitizeFinite(p.ShadowRadius, 24, 0, 96) / 2.39);
            var shadowStepX = shadowSigma * hw / Math.Max(1, width);
            var shadowStepY = shadowSigma * hh / Math.Max(1, height);
            Blur9(_shadowA, _shadowB, hw, hh, shadowStepX, 0f);
            Blur9(_shadowB, _shadowA, hw, hh, 0f, shadowStepY);

            BuildInner(bd, c, width, height, hw, hh, _innerA);
            Blur9(_innerA, _innerB, hw, hh, shadowStepX, 0f);
            Blur9(_innerB, _innerA, hw, hh, 0f, shadowStepY);
        }

        // 4) 合成（只算玻璃带 + 投影的包围盒）
        // 所有材质量先收敛到有限范围再取整：极大值/NaN 直接转 int 会溢出成 int.MinValue，
        // 使包围盒 maxX/maxY 变负、整块 Composite 被跳过（表现为玻璃彻底消失但 Render 仍返回 true）。
        var shadowR = SanitizeFinite(p.ShadowRadius, 24, 0, 96);
        var refractA = SanitizeFinite(p.RefractionAmount, 24, 0, 96);
        var blurR = SanitizeFinite(p.BlurRadius, 0, 0, 64);
        var padD = Math.Ceiling(Math.Max(Math.Max(shadowR, refractA), blurR)
                                + Math.Max(0.0, shadowR / 6.0) + 4.0);
        var pad = (int)Math.Clamp(padD, 0.0, Math.Max(width, height) + 64.0);
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (var i = 0; i < bands.Length; i++)
        {
            var r = bands[i].Rect;
            minX = Math.Min(minX, r.X - pad);
            minY = Math.Min(minY, r.Y - pad);
            maxX = Math.Max(maxX, r.X + r.Width + pad);
            maxY = Math.Max(maxY, r.Y + r.Height + pad);
        }

        minX = Math.Max(0, minX);
        minY = Math.Max(0, minY);
        maxX = Math.Min(width - 1, maxX);
        maxY = Math.Min(height - 1, maxY);

        if (maxX >= minX && maxY >= minY)
        {
            Composite(frame, width, height, hw, hh, bd, c, p, mode, minX, minY, maxX, maxY);
        }

        // 5) 亮度（自适应前景/背景）：总体平均 + 水平 128 列
        luminance = ComputeLuminance(frame, width, height, bd, p);

        LastMs = sw.Elapsed.TotalMilliseconds;
        _frames++;
        _avgMs = _frames == 1 ? LastMs : _avgMs * 0.9 + LastMs * 0.1;
        var now = DateTime.Now;
        if ((now - _lastStatLog).TotalSeconds >= 5)
        {
            _lastStatLog = now;
            Diagnostics.Log($"[CPU] 渲染 帧={_frames} 失败={_failFrames} 位图={width}×{height} 最近耗时={LastMs:F1}ms 平均={_avgMs:F1}ms 亮度={(luminance?.Average ?? -1):F2}");
        }

        return true;
    }

    private void EnsureBuffers(int width, int height)
    {
        if (_bufW == width && _bufH == height && _halfA.Length > 0)
        {
            return;
        }

        _bufW = width;
        _bufH = height;
        var hw = Math.Max(1, width / 2);
        var hh = Math.Max(1, height / 2);
        var n = hw * hh;
        _halfA = new float[n * 4];
        _halfB = new float[n * 4];
        _shadowA = new float[n];
        _shadowB = new float[n];
        _innerA = new float[n];
        _innerB = new float[n];
        _shadowKey = 0;
    }

    private static double SanitizeFinite(double value, double fallback, double min, double max)
    {
        if (!double.IsFinite(value)) value = fallback;
        return Math.Clamp(value, min, max);
    }

    private static int ShadowKey(GlassLayer[] bands, BackdropStyle p, int width, int height)
    {
        unchecked
        {
            // 用浮点位模式参与哈希：不能截断成 int，否则小数半径变化不会重建缓存。
            var shadowBits = BitConverter.SingleToInt32Bits((float)SanitizeFinite(p.ShadowRadius, 24, 0, 96));
            var scaleBits = BitConverter.SingleToInt32Bits((float)SanitizeFinite(p.Scale, 1, 0.1, 8));
            var h = shadowBits * 397 ^ scaleBits * 31 ^ width * 17 ^ height;
            for (var i = 0; i < bands.Length; i++)
            {
                var b = bands[i];
                h = h * 31 + b.Rect.X;
                h = h * 31 + b.Rect.Y;
                h = h * 31 + b.Rect.Width;
                h = h * 31 + b.Rect.Height;
                h = h * 31 + BitConverter.SingleToInt32Bits((float)b.CornerRadius);
                h = h * 31 + b.BandId;
            }

            return h;
        }
    }

    // ===================== 采样工具 =====================

    private static float Sat(float x) => x < 0f ? 0f : (x > 1f ? 1f : x);

    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Sat((x - e0) / (e1 - e0));
        return t * t * (3f - 2f * t);
    }

    /// <summary>采样 BGRA 抓屏帧（texel 中心坐标系：0 = 第 0 个 texel 中心，Clamp 寻址）。</summary>
    private static Vector3 SampleFrame(byte[] f, int w, int h, float tx, float ty)
    {
        if (tx < 0f) tx = 0f; else if (tx > w - 1) tx = w - 1;
        if (ty < 0f) ty = 0f; else if (ty > h - 1) ty = h - 1;
        var x0 = (int)tx;
        var y0 = (int)ty;
        var x1 = x0 + 1 < w ? x0 + 1 : x0;
        var y1 = y0 + 1 < h ? y0 + 1 : y0;
        var fx = tx - x0;
        var fy = ty - y0;
        var i00 = (y0 * w + x0) * 4;
        var i10 = (y0 * w + x1) * 4;
        var i01 = (y1 * w + x0) * 4;
        var i11 = (y1 * w + x1) * 4;
        var w00 = (1f - fx) * (1f - fy);
        var w10 = fx * (1f - fy);
        var w01 = (1f - fx) * fy;
        var w11 = fx * fy;
        var r = (f[i00 + 2] * w00 + f[i10 + 2] * w10 + f[i01 + 2] * w01 + f[i11 + 2] * w11) * (1f / 255f);
        var g = (f[i00 + 1] * w00 + f[i10 + 1] * w10 + f[i01 + 1] * w01 + f[i11 + 1] * w11) * (1f / 255f);
        var b = (f[i00] * w00 + f[i10] * w10 + f[i01] * w01 + f[i11] * w11) * (1f / 255f);
        return new Vector3(r, g, b);
    }

    /// <summary>采样 RGBA float 纹理的 rgb（texel 中心坐标系，Clamp）。</summary>
    private static Vector3 SampleRgb(float[] f, int w, int h, float tx, float ty)
    {
        if (tx < 0f) tx = 0f; else if (tx > w - 1) tx = w - 1;
        if (ty < 0f) ty = 0f; else if (ty > h - 1) ty = h - 1;
        var x0 = (int)tx;
        var y0 = (int)ty;
        var x1 = x0 + 1 < w ? x0 + 1 : x0;
        var y1 = y0 + 1 < h ? y0 + 1 : y0;
        var fx = tx - x0;
        var fy = ty - y0;
        var i00 = (y0 * w + x0) * 4;
        var i10 = (y0 * w + x1) * 4;
        var i01 = (y1 * w + x0) * 4;
        var i11 = (y1 * w + x1) * 4;
        var w00 = (1f - fx) * (1f - fy);
        var w10 = fx * (1f - fy);
        var w01 = (1f - fx) * fy;
        var w11 = fx * fy;
        return new Vector3(
            f[i00] * w00 + f[i10] * w10 + f[i01] * w01 + f[i11] * w11,
            f[i00 + 1] * w00 + f[i10 + 1] * w10 + f[i01 + 1] * w01 + f[i11 + 1] * w11,
            f[i00 + 2] * w00 + f[i10 + 2] * w10 + f[i01 + 2] * w01 + f[i11 + 2] * w11);
    }

    /// <summary>采样 RGBA float 纹理（含 alpha），供模糊趟使用。</summary>
    private static Vector4 SampleF4(float[] f, int w, int h, float tx, float ty)
    {
        if (tx < 0f) tx = 0f; else if (tx > w - 1) tx = w - 1;
        if (ty < 0f) ty = 0f; else if (ty > h - 1) ty = h - 1;
        var x0 = (int)tx;
        var y0 = (int)ty;
        var x1 = x0 + 1 < w ? x0 + 1 : x0;
        var y1 = y0 + 1 < h ? y0 + 1 : y0;
        var fx = tx - x0;
        var fy = ty - y0;
        var i00 = (y0 * w + x0) * 4;
        var i10 = (y0 * w + x1) * 4;
        var i01 = (y1 * w + x0) * 4;
        var i11 = (y1 * w + x1) * 4;
        var w00 = (1f - fx) * (1f - fy);
        var w10 = fx * (1f - fy);
        var w01 = (1f - fx) * fy;
        var w11 = fx * fy;
        return new Vector4(
            f[i00] * w00 + f[i10] * w10 + f[i01] * w01 + f[i11] * w11,
            f[i00 + 1] * w00 + f[i10 + 1] * w10 + f[i01 + 1] * w01 + f[i11 + 1] * w11,
            f[i00 + 2] * w00 + f[i10 + 2] * w10 + f[i01 + 2] * w01 + f[i11 + 2] * w11,
            f[i00 + 3] * w00 + f[i10 + 3] * w10 + f[i01 + 3] * w01 + f[i11 + 3] * w11);
    }

    /// <summary>采样单通道 float 纹理（Clamp）。</summary>
    private static float SampleF(float[] f, int w, int h, float tx, float ty)
    {
        if (tx < 0f) tx = 0f; else if (tx > w - 1) tx = w - 1;
        if (ty < 0f) ty = 0f; else if (ty > h - 1) ty = h - 1;
        var x0 = (int)tx;
        var y0 = (int)ty;
        var x1 = x0 + 1 < w ? x0 + 1 : x0;
        var y1 = y0 + 1 < h ? y0 + 1 : y0;
        var fx = tx - x0;
        var fy = ty - y0;
        var w00 = (1f - fx) * (1f - fy);
        var w10 = fx * (1f - fy);
        var w01 = (1f - fx) * fy;
        var w11 = fx * fy;
        return f[y0 * w + x0] * w00 + f[y0 * w + x1] * w10 + f[y1 * w + x0] * w01 + f[y1 * w + x1] * w11;
    }

    // ===================== SDF =====================

    private static float SdRoundedRect(float cx, float cy, float hx, float hy, float r)
    {
        var qx = MathF.Abs(cx) - (hx - r);
        var qy = MathF.Abs(cy) - (hy - r);
        var ox = MathF.Max(qx, 0f);
        var oy = MathF.Max(qy, 0f);
        var outside = MathF.Sqrt(ox * ox + oy * oy) - r;
        var inside = MathF.Min(MathF.Max(qx, qy), 0f);
        return outside + inside;
    }

    private static void GradSdRoundedRect(float cx, float cy, float hx, float hy, float r, out float gx, out float gy)
    {
        var qx = MathF.Abs(cx) - (hx - r);
        var qy = MathF.Abs(cy) - (hy - r);
        var sx = cx > 0f ? 1f : (cx < 0f ? -1f : 0f);
        var sy = cy > 0f ? 1f : (cy < 0f ? -1f : 0f);
        if (qx >= 0f || qy >= 0f)
        {
            var mx = MathF.Max(qx, 0f);
            var my = MathF.Max(qy, 0f);
            var len = MathF.Sqrt(mx * mx + my * my);
            if (len < 1e-5f)
            {
                gx = 0f;
                gy = 0f;
                return;
            }

            gx = sx * mx / len;
            gy = sy * my / len;
            return;
        }

        var gX = qx >= qy ? 1f : 0f;
        gx = sx * gX;
        gy = sy * (1f - gX);
    }

    // ===================== 各趟 =====================

    private static void Downsample(byte[] frame, int fw, int fh, float[] dst, int hw, int hh,
        float sat, float bright, float contrast)
    {
        var bias = 0.5f - contrast * 0.5f + bright;
        for (var y = 0; y < hh; y++)
        {
            var py = (y + 0.5f) / hh * fh;
            for (var x = 0; x < hw; x++)
            {
                var px = (x + 0.5f) / hw * fw;
                // Src 为全分辨率屏幕纹理：窗口像素 px → texel 坐标 px - 0.5
                var c = SampleFrame(frame, fw, fh, px - 0.5f, py - 0.5f)
                        + SampleFrame(frame, fw, fh, px, py)
                        + SampleFrame(frame, fw, fh, px - 1f, py)
                        + SampleFrame(frame, fw, fh, px, py - 1f);
                c *= 0.25f;
                var luma = c.X * 0.213f + c.Y * 0.715f + c.Z * 0.072f;
                var rgb = (new Vector3(luma) + (c - new Vector3(luma)) * sat) * contrast + new Vector3(bias);
                rgb = Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
                var o = (y * hw + x) * 4;
                dst[o] = rgb.X;
                dst[o + 1] = rgb.Y;
                dst[o + 2] = rgb.Z;
                dst[o + 3] = 1f;
            }
        }
    }

    private static void BlurDense(float[] src, float[] dst, int w, int h, float stepTex, int taps, float sigmaTex, bool horizontal)
    {
        var sigma = MathF.Max(sigmaTex, 1e-3f);
        var denom = 2f * sigma * sigma;
        var k2 = stepTex * stepTex;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var c = new Vector4(src[(y * w + x) * 4], src[(y * w + x) * 4 + 1], src[(y * w + x) * 4 + 2], src[(y * w + x) * 4 + 3]);
                var sum = 1f;
                for (var k = 1; k <= taps; k++)
                {
                    var wk = MathF.Exp(-(k * k) * k2 / denom);
                    var ox = horizontal ? k * stepTex : 0f;
                    var oy = horizontal ? 0f : k * stepTex;
                    c += (SampleF4(src, w, h, x + ox, y + oy) + SampleF4(src, w, h, x - ox, y - oy)) * wk;
                    sum += wk * 2f;
                }

                c /= sum;
                var o = (y * w + x) * 4;
                dst[o] = c.X;
                dst[o + 1] = c.Y;
                dst[o + 2] = c.Z;
                dst[o + 3] = c.W;
            }
        }
    }

    private static readonly float[] Blur9W = { 0.2270270270f, 0.1945945946f, 0.1216216216f, 0.0540540541f, 0.0162162162f };

    private static void Blur9(float[] src, float[] dst, int w, int h, float stepX, float stepY)
    {
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var c = src[y * w + x] * Blur9W[0];
                for (var k = 1; k < 5; k++)
                {
                    c += SampleF(src, w, h, x + k * stepX, y + k * stepY) * Blur9W[k];
                    c += SampleF(src, w, h, x - k * stepX, y - k * stepY) * Blur9W[k];
                }

                dst[y * w + x] = c;
            }
        }
    }

    /// <summary>PSShadow：形状下移 ShadowOy 后的月牙区 × 0.1。</summary>
    private static void BuildShadow(BandData[] bands, Constants c, int width, int height, int hw, int hh, float[] dst)
    {
        for (var y = 0; y < hh; y++)
        {
            var cy = (y + 0.5f) / hh * height;
            for (var x = 0; x < hw; x++)
            {
                var cx = (x + 0.5f) / hw * width;
                var a = 0f;
                for (var k = 0; k < bands.Length; k++)
                {
                    var b = bands[k];
                    var r = MathF.Min(b.R, MathF.Min(b.Hx, b.Hy));
                    var sdShifted = SdRoundedRect(cx - b.X - b.Hx, cy - b.Y - b.Hy - c.ShadowOy, b.Hx, b.Hy, r);
                    var sdOrigin = SdRoundedRect(cx - b.X - b.Hx, cy - b.Y - b.Hy, b.Hx, b.Hy, r);
                    a += Sat(0.5f - sdShifted) - Sat(0.5f - sdOrigin);
                }

                dst[y * hw + x] = Sat(a) * 0.1f;
            }
        }
    }

    /// <summary>PSInner：形状填充后下移 InnerSigma 擦掉。</summary>
    private static void BuildInner(BandData[] bands, Constants c, int width, int height, int hw, int hh, float[] dst)
    {
        for (var y = 0; y < hh; y++)
        {
            var cy = (y + 0.5f) / hh * height;
            for (var x = 0; x < hw; x++)
            {
                var cx = (x + 0.5f) / hw * width;
                var a = 0f;
                for (var k = 0; k < bands.Length; k++)
                {
                    var b = bands[k];
                    var r = MathF.Min(b.R, MathF.Min(b.Hx, b.Hy));
                    var sdOrigin = SdRoundedRect(cx - b.X - b.Hx, cy - b.Y - b.Hy, b.Hx, b.Hy, r);
                    var sdShifted = SdRoundedRect(cx - b.X - b.Hx, cy - b.Y - b.Hy - c.InnerSigma, b.Hx, b.Hy, r);
                    a += Sat(0.5f - sdOrigin) - Sat(0.5f - sdShifted);
                }

                dst[y * hw + x] = Sat(a);
            }
        }
    }

    // ===================== 合成（PSComposite） =====================

    private void Composite(byte[] frame, int width, int height, int hw, int hh,
        BandData[] bands, Constants c, BackdropStyle p, SourceMode mode,
        int minX, int minY, int maxX, int maxY)
    {
        var useHalf = mode == SourceMode.Blur;
        var applyColor = mode == SourceMode.ColorOnly;
        // 主体无形（折射关闭、无模糊/色控/表面/内阴影）：不采样抓屏背景，
        // 直接让真实桌面透出来，背景与屏幕完全同步
        // （恢复旧 CPU 路径在 Adaptive 关闭边缘折射/反射后的行为）。
        var bodyInvisible = p.BodyPassthrough && mode == SourceMode.Sharp;
        var outBuf = _out;
        var shadow = _shadowA;
        var inner = _innerA;

        Vector3 SampleSrc(float wx, float wy)
        {
            if (useHalf)
            {
                return SampleRgb(_halfA, hw, hh, wx * hw / (float)width - 0.5f, wy * hh / (float)height - 0.5f);
            }

            var col = SampleFrame(frame, width, height, wx - 0.5f, wy - 0.5f);
            if (applyColor)
            {
                var luma = col.X * 0.213f + col.Y * 0.715f + col.Z * 0.072f;
                col = (new Vector3(luma) + (col - new Vector3(luma)) * c.Saturation) * c.Contrast
                      + new Vector3(0.5f - c.Contrast * 0.5f + c.Brightness);
                col = Vector3.Clamp(col, Vector3.Zero, Vector3.One);
            }

            return col;
        }

        Vector3 SampleTap(float factor, float d, float intensity, float gnx, float gny,
            float coordX, float coordY, float loX, float loY, float hiX, float hiY)
        {
            var m = d * (1f + factor * intensity);
            var px = Math.Clamp(coordX + m * gnx, loX, hiX);
            var py = Math.Clamp(coordY + m * gny, loY, hiY);
            return SampleSrc(px, py);
        }

        // 各带最大不透明度（投影按行透明度缩放）
        var shadowScale = 0f;
        for (var k = 0; k < bands.Length; k++)
        {
            shadowScale = Math.Max(shadowScale, bands[k].Opacity);
        }

        const float N45 = 0.70710678f;

        for (var y = minY; y <= maxY; y++)
        {
            var coordY = y + 0.5f;
            for (var x = minX; x <= maxX; x++)
            {
                var coordX = x + 0.5f;

                var outR = 0f;
                var outG = 0f;
                var outB = 0f;
                var outAlpha = 0f;

                for (var k = 0; k < bands.Length; k++)
                {
                    var b = bands[k];
                    var ccx = coordX - b.X - b.Hx;
                    var ccy = coordY - b.Y - b.Hy;
                    var radius = MathF.Min(b.R, MathF.Min(b.Hx, b.Hy));
                    var sd = SdRoundedRect(ccx, ccy, b.Hx, b.Hy, radius);
                    var alpha = Sat(0.5f - sd) * Sat(b.Opacity);
                    if (alpha <= 0f)
                    {
                        continue;
                    }

                    float cr, cg, cb, contentAlpha;
                    if (bodyInvisible)
                    {
                        // 主体透明：不绘制背景与表面层，只保留下方共用白边/投影，
                        // 背景真实桌面直接透出。
                        cr = cg = cb = 0f;
                        contentAlpha = 0f;
                    }
                    else
                    {
                    // 1. 背景：折射带内做 circleMap 位移 + 七次采样色散
                    Vector3 col;
                    var refracted = (-sd < c.RefractionHeight) && c.RefractionAmount != 0f;
                    float gradNormX = 0f, gradNormY = 0f;
                    float dRefr = 0f;
                    float loX = 0f, loY = 0f, hiX = 0f, hiY = 0f;
                    if (!refracted)
                    {
                        col = SampleSrc(coordX, coordY);
                    }
                    else
                    {
                        var sdc = MathF.Min(sd, 0f);
                        var t = Sat(1f + sdc / MathF.Max(c.RefractionHeight, 0.001f));
                        var d = (1f - MathF.Sqrt(MathF.Max(0f, 1f - t * t))) * c.RefractionAmount;
                        var maxDip = MathF.Min(b.Hx, b.Hy) * 0.5f;
                        d = Math.Clamp(d, -maxDip, maxDip);
                        dRefr = d;

                        var gradRadius = MathF.Min(radius * 1.5f, MathF.Min(b.Hx, b.Hy));
                        GradSdRoundedRect(ccx, ccy, b.Hx, b.Hy, gradRadius, out var gx, out var gy);
                        if (c.DepthEffect)
                        {
                            var nx = ccx + 0.0001f;
                            var ny = ccy + 0.0001f;
                            var nlen = MathF.Sqrt(nx * nx + ny * ny);
                            if (nlen > 1e-12f)
                            {
                                gx += nx / nlen;
                                gy += ny / nlen;
                            }
                        }

                        var glen = MathF.Sqrt(gx * gx + gy * gy) + 1e-5f;
                        gradNormX = gx / glen;
                        gradNormY = gy / glen;

                        loX = b.X + 0.5f;
                        loY = b.Y + 0.5f;
                        hiX = b.X + b.W - 0.5f;
                        hiY = b.Y + b.H - 0.5f;
                        var intensity = c.Chromatic ? (ccx * ccy) / (b.Hx * b.Hy) : 0f;

                        if (c.Chromatic)
                        {
                            // 七次采样：R = 1/3.5*3 + 1/7，G = 1/7 + 1/3.5*3，B = 1/3*3
                            float accR = 0f, accG = 0f, accB = 0f;
                            var s = SampleTap(1.0f, d, intensity, gradNormX, gradNormY, coordX, coordY, loX, loY, hiX, hiY);
                            accR += s.X / 3.5f;
                            s = SampleTap(2f / 3f, d, intensity, gradNormX, gradNormY, coordX, coordY, loX, loY, hiX, hiY);
                            accR += s.X / 3.5f;
                            accG += s.Y / 7.0f;
                            s = SampleTap(1f / 3f, d, intensity, gradNormX, gradNormY, coordX, coordY, loX, loY, hiX, hiY);
                            accR += s.X / 3.5f;
                            accG += s.Y / 3.5f;
                            s = SampleTap(0f, d, intensity, gradNormX, gradNormY, coordX, coordY, loX, loY, hiX, hiY);
                            accG += s.Y / 3.5f;
                            s = SampleTap(-1f / 3f, d, intensity, gradNormX, gradNormY, coordX, coordY, loX, loY, hiX, hiY);
                            accG += s.Y / 3.5f;
                            accB += s.Z / 3.0f;
                            s = SampleTap(-2f / 3f, d, intensity, gradNormX, gradNormY, coordX, coordY, loX, loY, hiX, hiY);
                            accB += s.Z / 3.0f;
                            s = SampleTap(-1.0f, d, intensity, gradNormX, gradNormY, coordX, coordY, loX, loY, hiX, hiY);
                            accR += s.X / 7.0f;
                            accB += s.Z / 3.0f;
                            col = new Vector3(accR, accG, accB);
                        }
                        else
                        {
                            var txp = coordX + dRefr * gradNormX;
                            var typ = coordY + dRefr * gradNormY;
                            txp = Math.Clamp(txp, loX, hiX);
                            typ = Math.Clamp(typ, loY, hiY);
                            col = SampleSrc(txp, typ);
                        }
                    }

                    // 3. 表面（SurfaceOpacity）
                    col = col + (Vector3.One - col) * c.Opacity;

                    cr = col.X * alpha;
                    cg = col.Y * alpha;
                    cb = col.Z * alpha;
                    contentAlpha = alpha;
                    }

                    // 4. 边光
                    var dEdge = MathF.Abs(sd);
                    var cov = 1f - Sat((dEdge - (c.StrokeWidth * 0.5f - c.StrokeBlur)) / MathF.Max(2f * c.StrokeBlur, 0.5f));
                    var gr2 = MathF.Min(radius * 1.5f, MathF.Min(b.Hx, b.Hy));
                    GradSdRoundedRect(ccx, ccy, b.Hx, b.Hy, gr2, out var egx, out var egy);
                    egx += 0.0001f;
                    egy += 0.0001f;
                    var elen = MathF.Sqrt(egx * egx + egy * egy);
                    var dot45 = elen > 1e-12f ? (egx * N45 + egy * N45) / elen : 0f;
                    var intensity2 = MathF.Abs(dot45);

                    var inten = intensity2;

                    // 白边与 DComp 使用同一公式；直通模式不叠加任何额外厚度带/阴影。
                    // 5. 内阴影（主体透明时 InnerShadowOpacity 为 0，无需处理）
                    if (!bodyInvisible)
                    {
                        var innerVal = SampleF(inner, hw, hh, coordX * hw / (float)width - 0.5f, coordY * hh / (float)height - 0.5f);
                        var innerK = Sat(innerVal * 0.15f * c.InnerShadowOpacity) * alpha;
                        cr += (0f - cr) * innerK;
                        cg += (0f - cg) * innerK;
                        cb += (0f - cb) * innerK;
                    }

                    float aOut;
                    if (c.HighlightStyle > 1)
                    {
                        // Plain：纯白 0.38 描边，按 SrcOver 叠加（与 DComp 一致）。
                        var rimK = Sat(cov * 0.38f * c.HighlightOpacity);
                        cr = cr * (1f - rimK) + rimK * alpha;
                        cg = cg * (1f - rimK) + rimK * alpha;
                        cb = cb * (1f - rimK) + rimK * alpha;
                        aOut = Sat(contentAlpha * (1f - rimK) + rimK * alpha);
                    }
                    else if (c.HighlightStyle > 0)
                    {
                        // Ambient：只取正半边，SrcOver
                        var amb = dot45 > 0f ? intensity2 : 0f;
                        var kk = Sat(cov * amb * 0.38f * c.HighlightOpacity);
                        cr = cr * (1f - kk) + 1f * kk * alpha;
                        cg = cg * (1f - kk) + 1f * kk * alpha;
                        cb = cb * (1f - kk) + 1f * kk * alpha;
                        aOut = Sat(contentAlpha * (1f - kk) + kk * alpha);
                    }
                    else
                    {
                        // Default：45° 双向，SrcOver 叠加（与 DComp/直通白边像素一致）。
                        var rimK = Sat(cov * inten * 0.5f * c.HighlightOpacity);
                        cr = cr * (1f - rimK) + rimK * alpha;
                        cg = cg * (1f - rimK) + rimK * alpha;
                        cb = cb * (1f - rimK) + rimK * alpha;
                        aOut = Sat(contentAlpha * (1f - rimK) + rimK * alpha);
                    }

                    // 层叠（预乘 alpha）
                    var inv = 1f - aOut;
                    outR = cr + outR * inv;
                    outG = cg + outG * inv;
                    outB = cb + outB * inv;
                    outAlpha = aOut + outAlpha * inv;
                }

                // 投影位于最底层（纯黑 0.1）；行透明度同样作用于投影
                var sh = SampleF(shadow, hw, hh, coordX * hw / (float)width - 0.5f, coordY * hh / (float)height - 0.5f);
                outAlpha = outAlpha + sh * shadowScale * (1f - outAlpha);

                var oi = (y * width + x) * 4;
                outBuf[oi] = (byte)MathF.Round(Sat(outB) * 255f);
                outBuf[oi + 1] = (byte)MathF.Round(Sat(outG) * 255f);
                outBuf[oi + 2] = (byte)MathF.Round(Sat(outR) * 255f);
                outBuf[oi + 3] = (byte)MathF.Round(Sat(outAlpha) * 255f);
            }
        }
    }

    // ===================== 亮度 =====================

    private static LuminanceSample ComputeLuminance(byte[] frame, int width, int height, BandData[] bands, BackdropStyle p)
    {
        var sat = (float)p.Saturation;
        var bright = (float)p.Brightness;
        var contrast = (float)p.Contrast;
        var bias = 0.5f - contrast * 0.5f + bright;
        var surface = Math.Clamp(p.SurfaceOpacity, 0.0, 1.0);

        const int cols = LuminanceSample.ColumnCount;
        const int rows = 5;
        var aggCols = new double[cols];
        double totalSum = 0;
        double totalArea = 0;
        var bandSamples = new List<LuminanceBandSample>(Math.Max(1, bands.Length));

        void SampleOne(int x0, int y0, int x1, int y1, int bandX, int bandY, int bandW, int bandH, int bandId)
        {
            if (x1 - x0 < 2 || y1 - y0 < 2 || bandW < 1 || bandH < 1) return;
            // 每列都按「完整玻璃带」的水平坐标取样，再夹到当前可见区 [x0,x1]；
            // 这样即使玻璃带被窗口/屏幕裁切，列索引仍与 UI 的完整带映射一一对应。
            var nominalY0 = bandY + bandH * 0.15;
            var nominalH = Math.Max(1.0, bandH * 0.7);
            double sum = 0;
            var colSum = new double[cols];
            for (var j = 0; j < rows; j++)
            {
                // 每个输出单元覆盖整块矩形，取 2×2 四分点盒式平均（对应 DComp 的 PSLum）。
                // 复杂壁纸下只取中心附近几个点会因纹理高频细节造成列亮度概率性跳变。
                var py0 = Math.Clamp(nominalY0 + (j + 0.25) / rows * nominalH, y0, y1);
                var py1 = Math.Clamp(nominalY0 + (j + 0.75) / rows * nominalH, y0, y1);
                for (var i = 0; i < cols; i++)
                {
                    var px0 = Math.Clamp(bandX + (i + 0.25) / cols * bandW, x0, x1);
                    var px1 = Math.Clamp(bandX + (i + 0.75) / cols * bandW, x0, x1);
                    var c = SampleFrame(frame, width, height, (float)px0 - 0.5f, (float)py0 - 0.5f)
                            + SampleFrame(frame, width, height, (float)px1 - 0.5f, (float)py0 - 0.5f)
                            + SampleFrame(frame, width, height, (float)px0 - 0.5f, (float)py1 - 0.5f)
                            + SampleFrame(frame, width, height, (float)px1 - 0.5f, (float)py1 - 0.5f);
                    c *= 0.25f;
                    var luma = c.X * 0.213f + c.Y * 0.715f + c.Z * 0.072f;
                    var rgb = (new Vector3(luma) + (c - new Vector3(luma)) * sat) * contrast + new Vector3(bias);
                    rgb = Vector3.Clamp(rgb, Vector3.Zero, Vector3.One);
                    // 与 B8G8R8A8_UNorm 渲染目标一样量化到 8 bit 再读回
                    var b8 = MathF.Round(rgb.Z * 255f);
                    var g8 = MathF.Round(rgb.Y * 255f);
                    var r8 = MathF.Round(rgb.X * 255f);
                    var lum = 0.2126 * (r8 / 255.0) + 0.7152 * (g8 / 255.0) + 0.0722 * (b8 / 255.0);
                    sum += lum;
                    if (i < colSum.Length) colSum[i] += lum;
                }
            }

            var columns = new double[cols];
            for (var i = 0; i < cols; i++)
            {
                var rawCol = colSum[i] / rows;
                columns[i] = rawCol * (1.0 - surface) + surface;
            }

            var raw = sum / (rows * cols);
            var avg = raw * (1.0 - surface) + surface;
            var sample = new LuminanceBandSample(bandX, bandY, bandW, bandH, avg, columns, bandId);
            bandSamples.Add(sample);
            var weight = Math.Max(1.0, (double)Math.Max(1, bandW) * Math.Max(1, bandH));
            totalSum += avg * weight;
            totalArea += weight;
            for (var i = 0; i < cols; i++)
            {
                aggCols[i] += columns[i] * weight;
            }
        }

        for (var i = 0; i < bands.Length; i++)
        {
            var b = bands[i];
            var x0 = Math.Clamp((int)MathF.Round(b.X), 0, width);
            var y0 = Math.Clamp((int)MathF.Round(b.Y), 0, height);
            var x1 = Math.Clamp((int)MathF.Round(b.X + b.W), 0, width);
            var y1 = Math.Clamp((int)MathF.Round(b.Y + b.H), 0, height);
            SampleOne(x0, y0, x1, y1,
                (int)MathF.Round(b.X), (int)MathF.Round(b.Y), (int)MathF.Round(b.W), (int)MathF.Round(b.H), b.Id);
        }

        if (bandSamples.Count == 0)
        {
            // 兜底：没有有效玻璃带时按整个窗口中部采样，不附带带几何（由控件回退到并集映射）。
            SampleOne(0, 0, width, height, 0, 0, width, height, 0);
        }

        if (totalArea <= 0)
        {
            return LuminanceSample.Uniform(surface);
        }

        var aggColumns = new double[cols];
        for (var i = 0; i < cols; i++)
        {
            aggColumns[i] = aggCols[i] / totalArea;
        }

        return new LuminanceSample(totalSum / totalArea, aggColumns, bandSamples.ToArray());
    }

    public void Dispose()
    {
        _capture.Dispose();
    }
}