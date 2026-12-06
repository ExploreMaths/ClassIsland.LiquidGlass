namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// DirectComposition 路径用的 HLSL。
/// <para>
/// 与 Skia 路径（Shaders/*.sksl）是两套实现：那边的 <c>content.eval()</c> 在 HLSL 里没有对应物，
/// 所以这里改成「按屏幕坐标采样 DD 纹理」，模糊用两趟分离高斯，折射用圆角矩形 SDF 的法线做位移。
/// 参数语义与 <see cref="GlassStyle"/> 一致，改动时两边要一起看。
/// </para>
/// </summary>
internal static class GlassEffectHlsl
{
    /// <summary>常量缓冲：20 个 float（80 字节，必须 16 的倍数，否则 CreateBuffer 会 E_INVALIDARG），字段顺序必须与 C# 侧一致。</summary>
    public const string Common = """
        cbuffer Params : register(b0)
        {
            float2 BandSize;          // 玻璃条带像素尺寸
            float2 ScreenSize;        // 屏幕像素尺寸（DD 纹理尺寸）
            float2 BandOrigin;        // 条带左上角在屏幕上的像素位置
            float2 Radius;            // 圆角半径（像素）
            float  RefractionHeight;  // 折射影响带宽度（像素）
            float  RefractionAmount;  // 折射位移强度（像素）
            float  BlurRadius;        // 模糊半径（像素）
            float  Saturation;
            float  Brightness;
            float  Contrast;
            float  Opacity;           // surface 白色叠加
            float  HighlightOpacity;
            float  InnerShadowOpacity;
            float  Chromatic;         // 0/1 是否色散
            float2 BlurDir;           // 本趟模糊方向（uv 步长）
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

        // 条带内的 uv → 屏幕 uv
        float2 ToScreenUV(float2 bandUV)
        {
            return (BandOrigin + bandUV * BandSize) / ScreenSize;
        }

        float2 SrcUV(float2 bandUV)
        {
            return ToScreenUV(bandUV);
        }

        // 圆角矩形有向距离：内部为负
        float RoundedRectSdf(float2 p, float2 halfSize, float r)
        {
            float2 q = abs(p) - (halfSize - r);
            return length(max(q, 0)) + min(max(q.x, q.y), 0) - r;
        }

        // 降采样到半分辨率：从屏幕纹理取 4 个双线性采样点，省掉一层 mip
        float4 PSDown(VSOut i) : SV_TARGET
        {
            float2 uv = i.uv;
            float2 texel = 1.0 / BandSize;
            float4 c = Src.Sample(Samp, SrcUV(uv));
            c += Src.Sample(Samp, SrcUV(uv + float2(texel.x, texel.y) * 0.5));
            c += Src.Sample(Samp, SrcUV(uv + float2(-texel.x, texel.y) * 0.5));
            c += Src.Sample(Samp, SrcUV(uv + float2(texel.x, -texel.y) * 0.5));
            return c * 0.25;
        }

        // 一趟分离高斯（9 抽头，sigma 由 BlurDir 的步长间接决定）
        float4 PSBlur(VSOut i) : SV_TARGET
        {
            float2 uv = i.uv;
            const float w[5] = { 0.2270270270, 0.1945945946, 0.1216216216, 0.0540540541, 0.0162162162 };
            float4 c = Src.Sample(Samp, uv) * w[0];
            [unroll]
            for (int k = 1; k < 5; k++)
            {
                c += Src.Sample(Samp, uv + BlurDir * k) * w[k];
                c += Src.Sample(Samp, uv - BlurDir * k) * w[k];
            }
            return c;
        }

        float4 PSComposite(VSOut i) : SV_TARGET
        {
            float2 uv = i.uv;
            float2 p = (uv - 0.5) * BandSize;
            float2 halfSize = BandSize * 0.5;

            // 半径必须夹到半边长以内：胶囊形状的半径约等于高度一半，
            // 一旦超过短边，SDF 会整片为负 → 遮罩全开、玻璃铺满整个窗口。
            float r = min(Radius.x, min(halfSize.x, halfSize.y));
            float sdf = RoundedRectSdf(p, halfSize, r);
            float pixel = 1.0;
            float alpha = saturate(0.5 - sdf / pixel);

            // SDF 梯度当法线（解析法：直接用 p 的符号方向近似，够做透镜位移）
            float2 q = abs(p) - (halfSize - r);
            float2 n = normalize(sign(p) * max(q, 0.0001));

            // 边缘折射：距离边界越近位移越大，形成「透镜」压缩感
            float edge = saturate(1.0 - abs(sdf) / max(RefractionHeight, 0.001));
            float2 offset = n * (RefractionAmount * edge) / BandSize;

            float3 col;
            if (Chromatic > 0.5)
            {
                // 三通道各自位移，位置相差 ~4%，复现上游的色散
                col.r = Src.Sample(Samp, uv - offset * 0.96).r;
                col.g = Src.Sample(Samp, uv - offset * 1.00).g;
                col.b = Src.Sample(Samp, uv - offset * 1.04).b;
            }
            else
            {
                col = Src.Sample(Samp, uv - offset).rgb;
            }

            // 饱和度 / 亮度 / 对比度，对应上游 colorControls
            float luma = dot(col, float3(0.2126, 0.7152, 0.0722));
            col = lerp(luma.xxx, col, Saturation);
            col = saturate((col - 0.5) * Contrast + 0.5 + Brightness);

            // surface：叠一层极淡的白
            col = lerp(col, 1.0.xxx, Opacity);

            // 边光：沿 45° 灯方向的内侧亮边
            float rim = saturate(1.0 - abs(sdf) / 1.5) * alpha;
            float lit = saturate(dot(n, normalize(float2(-0.7071, -0.7071))) * 0.5 + 0.5);
            col += rim * lit * HighlightOpacity * 0.55;

            // 内阴影：上缘压暗，制造厚度
            float shade = saturate((p.y + halfSize.y) / max(BandSize.y * 0.35, 1.0));
            col *= lerp(1.0, 0.72, (1.0 - shade) * InnerShadowOpacity);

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
