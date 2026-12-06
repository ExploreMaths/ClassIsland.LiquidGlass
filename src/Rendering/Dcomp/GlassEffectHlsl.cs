namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// DirectComposition 路径用的 HLSL。
/// <para>
/// 与旧路径（<see cref="LegacyGlassRenderer"/> + <c>Shaders/refraction.sksl</c>）逐段对齐：
/// 玻璃条带只是控件内部的一块矩形（控件本身含 32 DIP 投影边距），
/// 折射按 SkSL 的 circleMap/七次采样色散移植，色控、模糊、表面、边光、内阴影按 legacy 的数值口径，
/// 投影单独一层、在同一窗口里按 legacy 的「下移 oy 后擦掉原形状再整层模糊」重建。
/// </para>
/// </summary>
internal static class GlassEffectHlsl
{
    /// <summary>
    /// 常量缓冲：44 个 float（176 字节，16 的倍数）。全部用标量声明，避免 float2/float4
    /// 跨 16 字节边界被打包到不同偏移；C# 侧同样是标量 + 4 个 Vector4 的顺序布局。
    /// </summary>
    public const string Common = """
        cbuffer Params : register(b0)
        {
            float BX, BY;              // 窗口像素尺寸
            float SX, SY;              // DD 纹理尺寸
            float OX, OY;              // 窗口左上角在屏幕上的像素位置
            float R0, R1;              // 保留位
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
            float BDX, BDY;            // 本趟模糊方向（窗口 uv 步长）
            float BandCount;
            float4 Band0;              // 条带矩形（窗口像素）：x, y, w, h
            float4 Band1;
            float4 Band2;
            float4 Band3;
            float BR0, BR1, BR2, BR3;  // 各条带的圆角半径（像素）
            float ShadowOy;            // 投影下移量（legacy: ShadowRadius/6）
            float ShadowAlpha;         // 投影黑度（legacy: 0.1）
            float Pad0, Pad1;
        };

        Texture2D<float4> Src : register(t0);       // 模糊后的背景（窗口 uv）
        Texture2D<float4> ShadowTex : register(t1); // 模糊后的投影遮罩
        SamplerState Samp : register(s0);

        struct VSOut
        {
            float4 pos : SV_POSITION;
            float2 uv  : TEXCOORD0;
        };

        VSOut VSMain(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.uv = uv;
            o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float2 WinSize() { return float2(BX, BY); }
        float2 ScreenSizeSafe() { return max(float2(SX, SY), float2(1, 1)); }
        float2 WinOrigin() { return float2(OX, OY); }
        float2 BlurDir() { return float2(BDX, BDY); }

        // 窗口 uv → 屏幕 uv
        float2 ScreenUV(float2 winUV)
        {
            return (WinOrigin() + winUV * WinSize()) / ScreenSizeSafe();
        }

        float4 BandOf(int i)
        {
            if (i == 0) return Band0;
            if (i == 1) return Band1;
            if (i == 2) return Band2;
            return Band3;
        }

        float BandRadiusOf(int i)
        {
            if (i == 0) return BR0;
            if (i == 1) return BR1;
            if (i == 2) return BR2;
            return BR3;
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

        // 降采样到半分辨率 + 色控（上游 colorControls 矩阵只在这里应用一次）
        float4 PSDown(VSOut i) : SV_TARGET
        {
            float2 uv = i.uv;
            float2 texel = 1.0 / WinSize();
            float4 c = Src.Sample(Samp, ScreenUV(uv));
            c += Src.Sample(Samp, ScreenUV(uv + float2(texel.x, texel.y) * 0.5));
            c += Src.Sample(Samp, ScreenUV(uv + float2(-texel.x, texel.y) * 0.5));
            c += Src.Sample(Samp, ScreenUV(uv + float2(texel.x, -texel.y) * 0.5));
            c *= 0.25;

            float3 rgb = c.rgb;
            float luma = dot(rgb, float3(0.213, 0.715, 0.072));
            rgb = lerp(luma.xxx, rgb, Saturation) * Contrast + (0.5 - Contrast * 0.5 + Brightness);
            return float4(saturate(rgb), c.a);
        }

        // 一趟分离高斯（9 抽头）
        float4 PSBlur(VSOut i) : SV_TARGET
        {
            const float w[5] = { 0.2270270270, 0.1945945946, 0.1216216216, 0.0540540541, 0.0162162162 };
            float4 c = Src.Sample(Samp, i.uv) * w[0];
            [unroll]
            for (int k = 1; k < 5; k++)
            {
                c += Src.Sample(Samp, i.uv + BlurDir() * k) * w[k];
                c += Src.Sample(Samp, i.uv - BlurDir() * k) * w[k];
            }
            return c;
        }

        // 投影遮罩：legacy 的「形状下移 oy 后画黑、再擦掉原形状」
        float4 PSShadow(VSOut i) : SV_TARGET
        {
            float2 coord = i.uv * WinSize();
            float a = 0.0;
            [unroll]
            for (int k = 0; k < 4; k++)
            {
                if (k >= (int)BandCount) break;
                float4 b = BandOf(k);
                float r = min(BandRadiusOf(k), min(b.z, b.w) * 0.5);
                float2 halfSize = b.zw * 0.5;
                float sdShifted = sdRoundedRect(coord - b.xy - halfSize - float2(0, ShadowOy), halfSize, r);
                float sdOrigin = sdRoundedRect(coord - b.xy - halfSize, halfSize, r);
                a = max(a, saturate(0.5 - sdShifted) - saturate(0.5 - sdOrigin));
            }
            return float4(0, 0, 0, saturate(a) * ShadowAlpha);
        }

        // 折射（refraction.sksl 逐行移植）+ 表面/边光/内阴影，多个条带按顺序层叠
        float4 PSComposite(VSOut i) : SV_TARGET
        {
            float2 winSize = WinSize();
            float2 coord = i.uv * winSize;

            float3 outColor = 0;
            float outAlpha = 0;

            [unroll]
            for (int k = 0; k < 4; k++)
            {
                if (k >= (int)BandCount) break;

                float4 b = BandOf(k);
                float2 halfSize = b.zw * 0.5;
                float2 c = coord - b.xy - halfSize;
                float radius = min(BandRadiusOf(k), min(halfSize.x, halfSize.y));
                float sd = sdRoundedRect(c, halfSize, radius);
                float alpha = saturate(0.5 - sd);
                if (alpha <= 0.0) continue;

                float gradRadius = min(radius * 1.5, min(halfSize.x, halfSize.y));
                float2 grad = normalize(gradSdRoundedRect(c, halfSize, gradRadius)
                                        + DepthEffect * normalize(c + 0.0001));

                float3 col;
                if (-sd >= RefractionHeight)
                {
                    // 折射带之外：直接取模糊后的背景
                    col = Src.Sample(Samp, coord / winSize).rgb;
                }
                else
                {
                    float sdc = min(sd, 0.0);
                    float d = circleMap(1.0 + sdc / max(RefractionHeight, 0.001)) * RefractionAmount;
                    // 折射后的采样点钳在条带内：legacy 的裁剪图只有面板那么大（blur=0 时 pad=0），
                    // 位移越界时 Skia 钳到面板边缘，不会把面板外的内容拉进来。
                    float2 refracted = clamp(coord + d * grad, b.xy + 0.5, b.xy + b.zw - 0.5);
                    float2 ruv = refracted / winSize;

                    if (Chromatic > 0.5)
                    {
                        float dispersionIntensity = (c.x * c.y) / (halfSize.x * halfSize.y);
                        float2 disp = (d * grad * dispersionIntensity) / winSize;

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

                // 边光：legacy 的 StrokeWidth 描边 + Plus
                float rim = 1.0 - saturate((-sd - 0.5) / max(StrokeWidth - 1.0, 0.5));
                float hl = pow(abs(dot(grad, normalize(float2(0.7071, 0.7071)))), 1.0);
                col += rim * hl * HighlightOpacity;

                // 内阴影：上缘起向内 InnerShadowPx 的黑色 0.15 渐变
                float dTop = coord.y - b.y;
                float inner = saturate(1.0 - dTop / max(InnerShadowPx, 1.0));
                col *= 1.0 - 0.15 * inner * inner * InnerShadowOpacity;

                // 层叠（预乘 alpha）
                float3 premul = col * alpha;
                outColor = premul + outColor * (1.0 - alpha);
                outAlpha = alpha + outAlpha * (1.0 - alpha);
            }

            // 投影在最底层（纯黑）
            float shadow = ShadowTex.Sample(Samp, i.uv).a;
            outAlpha = outAlpha + shadow * (1.0 - outAlpha);
            return float4(outColor, saturate(outAlpha));
        }
        """;

    public const string VertexEntry = "VSMain";
    public const string DownEntry = "PSDown";
    public const string BlurEntry = "PSBlur";
    public const string ShadowEntry = "PSShadow";
    public const string CompositeEntry = "PSComposite";
    public const string VertexProfile = "vs_5_0";
    public const string PixelProfile = "ps_5_0";
}
