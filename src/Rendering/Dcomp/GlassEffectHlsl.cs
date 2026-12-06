namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// DirectComposition 路径用的 HLSL。
/// <para>
/// 折射部分是 <c>Shaders/refraction.sksl</c> 的逐行移植（同一套 SDF、circleMap 位移、
/// depthEffect 法线混合、七次采样逐通道色散），表面/边光/内阴影按
/// <see cref="LegacyGlassRenderer"/> 的数值口径实现。两边的参数语义必须一致。
/// </para>
/// </summary>
internal static class GlassEffectHlsl
{
    /// <summary>常量缓冲：24 个 float（96 字节，必须 16 的倍数，否则 CreateBuffer 会 E_INVALIDARG），字段顺序必须与 C# 侧一致。</summary>
    public const string Common = """
        cbuffer Params : register(b0)
        {
            // 全部用标量声明，避免 float2 跨 16 字节边界被打包到不同偏移（C# 侧同样是标量顺序布局）
            float BX, BY;              // BandSize
            float SX, SY;              // ScreenSize
            float OX, OY;              // BandOrigin
            float R0, R1;              // Radius
            float RefractionHeight;
            float RefractionAmount;
            float BlurRadius;
            float Saturation;
            float Brightness;
            float Contrast;
            float Opacity;
            float HighlightOpacity;
            float InnerShadowOpacity;
            float Chromatic;
            float DepthEffect;
            float StrokeWidth;
            float InnerShadowPx;
            float BDX, BDY;            // BlurDir
            float Pad0;
        };

        Texture2D<float4> Src : register(t0);
        SamplerState Samp : register(s0);

        struct VSOut
        {
            float4 pos : SV_POSITION;
            float2 uv  : TEXCOORD0;
        };

        // 全屏三角形，不需要顶点缓冲
        VSOut VSMain(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.uv = uv;
            o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float2 BandSizeV() { return float2(BX, BY); }
        float2 ScreenSizeV() { return float2(SX, SY); }
        float2 BandOriginV() { return float2(OX, OY); }
        float2 RadiusV() { return float2(R0, R1); }
        float2 BlurDirV() { return float2(BDX, BDY); }

        // 条带内的 uv → 屏幕 uv
        float2 SrcUV(float2 bandUV)
        {
            return (BandOriginV() + bandUV * BandSizeV()) / ScreenSizeV();
        }

        // —— 以下三个函数与 Shaders/rounded-rect-sdf.sksl 一一对应（内部为负）
        float sdRoundedRect(float2 coord, float2 halfSize, float r)
        {
            float2 cornerCoord = abs(coord) - (halfSize - r);
            float outside = length(max(cornerCoord, 0.0)) - r;
            float inside = min(max(cornerCoord.x, cornerCoord.y), 0.0);
            return outside + inside;
        }

        float2 gradSdRoundedRect(float2 coord, float2 halfSize, float r)
        {
            float2 cornerCoord = abs(coord) - (halfSize - r);
            if (cornerCoord.x >= 0.0 || cornerCoord.y >= 0.0)
            {
                return sign(coord) * normalize(max(cornerCoord, 0.0001));
            }

            float gradX = cornerCoord.x >= cornerCoord.y ? 1.0 : 0.0;
            return sign(coord) * float2(gradX, 1.0 - gradX);
        }

        float circleMap(float x)
        {
            float t = saturate(x);
            return 1.0 - sqrt(1.0 - t * t);
        }

        // 降采样到半分辨率 + 色控（对应上游 vibrancy/blur 链里的 colorControls 矩阵，
        // 只在该处应用一次；合成阶段不再重复做色控）
        float4 PSDown(VSOut i) : SV_TARGET
        {
            float2 uv = i.uv;
            float2 texel = 1.0 / BandSizeV();
            float4 c = Src.Sample(Samp, SrcUV(uv));
            c += Src.Sample(Samp, SrcUV(uv + float2(texel.x, texel.y) * 0.5));
            c += Src.Sample(Samp, SrcUV(uv + float2(-texel.x, texel.y) * 0.5));
            c += Src.Sample(Samp, SrcUV(uv + float2(texel.x, -texel.y) * 0.5));
            c *= 0.25;

            // 与 ColorControlsMatrix 同一套权重：0.213/0.715/0.072，contrast 绕 0.5 缩放，
            // brightness 以 0~1 尺度平移
            float3 rgb = c.rgb;
            float invSat = 1.0 - Saturation;
            float luma = dot(rgb, float3(0.213, 0.715, 0.072));
            rgb = lerp(luma.xxx, rgb, Saturation) * Contrast + (0.5 - Contrast * 0.5 + Brightness);
            return float4(saturate(rgb), c.a);
        }

        // 一趟分离高斯（9 抽头）；BlurDir 由 CPU 按 sigma 折算，保持等效半径与 legacy 一致
        float4 PSBlur(VSOut i) : SV_TARGET
        {
            const float w[5] = { 0.2270270270, 0.1945945946, 0.1216216216, 0.0540540541, 0.0162162162 };
            float4 c = Src.Sample(Samp, i.uv) * w[0];
            [unroll]
            for (int k = 1; k < 5; k++)
            {
                c += Src.Sample(Samp, i.uv + BlurDirV() * k) * w[k];
                c += Src.Sample(Samp, i.uv - BlurDirV() * k) * w[k];
            }
            return c;
        }

        // refraction.sksl 逐行移植 + 表面/边光/内阴影
        float4 PSComposite(VSOut i) : SV_TARGET
        {
            float2 bandSize = BandSizeV();
            float2 coord = i.uv * bandSize;             // 面板内像素坐标，原点左上
            float2 halfSize = bandSize * 0.5;
            float2 c = coord - halfSize;

            float radius = min(RadiusV().x, min(halfSize.x, halfSize.y));
            float sd = sdRoundedRect(c, halfSize, radius);
            float alpha = saturate(0.5 - sd);           // 1px 抗锯齿

            float gradRadius = min(radius * 1.5, min(halfSize.x, halfSize.y));
            float2 grad = normalize(gradSdRoundedRect(c, halfSize, gradRadius)
                                    + DepthEffect * normalize(c + 0.0001));

            float3 col;
            if (-sd >= RefractionHeight)
            {
                // 折射带之外：原样取背景（已是模糊后的）
                col = Src.Sample(Samp, i.uv).rgb;
            }
            else
            {
                float sdc = min(sd, 0.0);
                float d = circleMap(1.0 + sdc / max(RefractionHeight, 0.001)) * RefractionAmount;
                float2 ruv = (coord + d * grad) / bandSize;

                if (Chromatic > 0.5)
                {
                    // 色散强度：与上游同一表达式，越靠角越强
                    float dispersionIntensity = (c.x * c.y) / (halfSize.x * halfSize.y);
                    float2 disp = (d * grad * dispersionIntensity) / bandSize;

                    float3 acc = 0;
                    float4 s;
                    s = Src.Sample(Samp, ruv + disp);         acc.r += s.r / 3.5;
                    s = Src.Sample(Samp, ruv + disp * 0.667); acc.r += s.r / 3.5; acc.g += s.g / 7.0;
                    s = Src.Sample(Samp, ruv + disp * 0.333); acc.r += s.r / 3.5; acc.g += s.g / 3.5;
                    s = Src.Sample(Samp, ruv);                acc.g += s.g / 3.5;
                    s = Src.Sample(Samp, ruv - disp * 0.333); acc.g += s.g / 3.5; acc.b += s.b / 3.0;
                    s = Src.Sample(Samp, ruv - disp * 0.667); acc.b += s.b / 3.0;
                    s = Src.Sample(Samp, ruv - disp);         acc.r += s.r / 7.0; acc.b += s.b / 3.0;
                    col = acc;
                }
                else
                {
                    col = Src.Sample(Samp, ruv).rgb;
                }
            }

            // surface：叠白
            col = lerp(col, 1.0.xxx, Opacity);

            // 边光：legacy 是 StrokeWidth = ceil(0.5*scale)*2 的描边，画笔是
            // pow(|dot(grad, normal45)|, falloff=1) 的遮罩，Plus 叠加
            float rim = 1.0 - saturate((-sd - 0.5) / max(StrokeWidth - 1.0, 0.5));
            float hl = pow(abs(dot(grad, normalize(float2(0.7071, 0.7071)))), 1.0);
            col += rim * hl * HighlightOpacity;

            // 内阴影：legacy 是把形状向下偏移 ShadowRadius 后清掉再整层模糊，
            // 效果等于「上缘起向内 ShadowRadius*2.5 的黑色 0.15 渐变」
            float dTop = coord.y;
            float inner = saturate(1.0 - dTop / max(InnerShadowPx, 1.0));
            col *= 1.0 - 0.15 * inner * inner * InnerShadowOpacity;

            return float4(col * alpha, alpha); // 预乘 alpha
        }
        """;

    public const string VertexEntry = "VSMain";
    public const string DownEntry = "PSDown";
    public const string BlurEntry = "PSBlur";
    public const string CompositeEntry = "PSComposite";
    public const string VertexProfile = "vs_5_0";
    public const string PixelProfile = "ps_5_0";
}
