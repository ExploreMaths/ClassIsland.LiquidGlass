namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// DirectComposition 路径用的 HLSL，与旧路径逐段对齐：
/// <c>LegacyGlassRenderer</c>（投影 / 折射 / 表面 / 边光 / 内阴影）与
/// <c>GlassRenderer.PrepareContent</c>（色控 + 模糊，含「全透明材质直通原图」）。
/// 条带可多条（最多 32），按顺序层叠。
/// </summary>
internal static class BackdropShaders
{
    /// <summary>
    /// 常量缓冲：与 C# 的 <c>CbParams</c> 顺序完全一致（32 条玻璃带）。
    /// </summary>
    public const string Common = """
        cbuffer Params : register(b0)
        {
            float BX, BY;              // 窗口像素尺寸
            float SX, SY;              // DD 纹理尺寸
            float OX, OY;              // 窗口左上角在屏幕上的像素位置
            float TX, TY;              // 窗口纹理（半分辨率）在整分辨率下覆盖的尺寸，等于交换链尺寸
            float RefractionHeight;    // 折射带宽度（像素）
            float RefractionAmount;    // 折射位移强度（像素）
            float BlurRadius;          // 模糊 sigma（像素）
            float Saturation;
            float Brightness;
            float Contrast;
            float Opacity;             // surface 白色叠加（SurfaceOpacity）
            float HighlightOpacity;
            float InnerShadowOpacity;
            float Chromatic;           // 0/1 色散
            float DepthEffect;         // 0/1 深度法线
            float StrokeWidth;         // 边光描边宽度（像素）ceil(0.5*scale)*2
            float StrokeBlur;          // 边光 MaskFilter 模糊 sigma：0.25*scale
            float HighlightStyle;      // 0=Default(45°,Plus) 1=Ambient(单侧,SrcOver) 2=Plain(纯色 0.38,Plus)
            float BandCount;
            float RefractionPad;       // 折射可越界的余量（blur>0 时 ceil(3σ)，否则 0）
            float BDX, BDY;            // 本趟模糊方向（窗口纹理 uv 步长）
            float ShadowOy;            // 投影下移量 ShadowRadius/6
            float ShadowAlpha;         // 投影黑度 0.1
            float InnerSigma;          // 内阴影模糊 sigma = ShadowRadius（像素）
            float FullRes;             // 1=Src 是全分辨率屏幕纹理
            float ApplyColor;          // 1=Src 未做色控，本趟补矩阵（仅「无模糊但有色彩调整」时用）
            float BlurTaps;            // 稠密模糊的抽头数（背景趟专用）
            float BlurStepTex;         // 相邻抽头的间隔（背景纹理的 texel）
            float BlurSigmaTex;        // 模糊 sigma（背景纹理的 texel）
            float BodyInvisible;       // 1=主体无形，跳过背景采样直接透出真实桌面
            float StrokeThicknessScale;// 白边粗细倍率（50%=1×，100%=2×）
            float PointerX, PointerY;  // 光标位置（屏幕像素）
            float PointerR;            // 需要绕开光标的半径（像素）
            float PointerOn;           // 1=本帧画面里带着光标
            // 条带（窗口像素）：x, y, w, h
            float4 Band0;
            float4 Band1;
            float4 Band2;
            float4 Band3;
            float4 Band4;
            float4 Band5;
            float4 Band6;
            float4 Band7;
            float4 Band8;
            float4 Band9;
            float4 Band10;
            float4 Band11;
            float4 Band12;
            float4 Band13;
            float4 Band14;
            float4 Band15;
            float4 Band16;
            float4 Band17;
            float4 Band18;
            float4 Band19;
            float4 Band20;
            float4 Band21;
            float4 Band22;
            float4 Band23;
            float4 Band24;
            float4 Band25;
            float4 Band26;
            float4 Band27;
            float4 Band28;
            float4 Band29;
            float4 Band30;
            float4 Band31;
            float4 BandO0;
            float4 BandO1;
            float4 BandO2;
            float4 BandO3;
            float4 BandO4;
            float4 BandO5;
            float4 BandO6;
            float4 BandO7;
            float4 BandR0;
            float4 BandR1;
            float4 BandR2;
            float4 BandR3;
            float4 BandR4;
            float4 BandR5;
            float4 BandR6;
            float4 BandR7;
            float4 BandR8;
            float4 BandR9;
            float4 BandR10;
            float4 BandR11;
            float4 BandR12;
            float4 BandR13;
            float4 BandR14;
            float4 BandR15;
            float4 BandR16;
            float4 BandR17;
            float4 BandR18;
            float4 BandR19;
            float4 BandR20;
            float4 BandR21;
            float4 BandR22;
            float4 BandR23;
            float4 BandR24;
            float4 BandR25;
            float4 BandR26;
            float4 BandR27;
            float4 BandR28;
            float4 BandR29;
            float4 BandR30;
            float4 BandR31;
            // BandO*: 每条带子自身的不透明度（每 float4 打包 4 条）
            // BandR*: 各条带圆角半径（.x，像素；float4 对齐对应 C# Vector4 布局）
        };

        Texture2D<float4> Src : register(t0);       // 背景（窗口 uv，或全分辨率屏幕）
        Texture2D<float4> ShadowTex : register(t1); // 模糊后的投影遮罩
        Texture2D<float4> InnerTex : register(t2);  // 模糊后的内阴影遮罩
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

        float2 WinSize() { return max(float2(BX, BY), float2(1, 1)); }
        float2 ScreenSizeSafe() { return max(float2(SX, SY), float2(1, 1)); }
        float2 WinOrigin() { return float2(OX, OY); }
        // 窗口纹理（降采样、投影、内阴影）在整分辨率坐标下的覆盖范围。
        float2 TexExtent() { return max(float2(TX, TY), float2(1, 1)); }
        float2 BlurDir() { return float2(BDX, BDY); }

        float2 ScreenUV(float2 winUV)
        {
            return (WinOrigin() + winUV * WinSize()) / ScreenSizeSafe();
        }

        float2 ScreenPxUV(float2 px) { return px / ScreenSizeSafe(); }

        // 光标屏蔽：拖动外部窗口时 Windows 把光标并进桌面画面，复制帧里就带着光标。
        // 采样点落进光标周围的小块时把它推到块外，用紧邻的真实画面替代；
        // 玻璃本身已模糊，替换区域看不出来。
        float2 AvoidPointer(float2 px)
        {
            if (PointerOn < 0.5) return px;
            float r = max(PointerR, 1.0);
            float2 d = px - float2(PointerX, PointerY);
            float len = length(d);
            // 圆形判定：只覆盖光标头部，不再把 96×96 方框内的物体一并外推。
            // 旧实现的方形判定 + 大半径会把经过的窗口边缘整片推成缺口（Issue #3 三角）。
            if (len > r) return px;
            if (len < 1e-3) return px + float2(r + 1.0, 0);
            return float2(PointerX, PointerY) + d / len * (r + 1.0);
        }

        float4 BandOf(int i)
        {
            if (i == 0) return Band0;
            if (i == 1) return Band1;
            if (i == 2) return Band2;
            if (i == 3) return Band3;
            if (i == 4) return Band4;
            if (i == 5) return Band5;
            if (i == 6) return Band6;
            if (i == 7) return Band7;
            if (i == 8) return Band8;
            if (i == 9) return Band9;
            if (i == 10) return Band10;
            if (i == 11) return Band11;
            if (i == 12) return Band12;
            if (i == 13) return Band13;
            if (i == 14) return Band14;
            if (i == 15) return Band15;
            if (i == 16) return Band16;
            if (i == 17) return Band17;
            if (i == 18) return Band18;
            if (i == 19) return Band19;
            if (i == 20) return Band20;
            if (i == 21) return Band21;
            if (i == 22) return Band22;
            if (i == 23) return Band23;
            if (i == 24) return Band24;
            if (i == 25) return Band25;
            if (i == 26) return Band26;
            if (i == 27) return Band27;
            if (i == 28) return Band28;
            if (i == 29) return Band29;
            if (i == 30) return Band30;
            return Band31;
        }

        float BandOpacityOf(int i)
        {
            float4 o = i < 4 ? BandO0 : i < 8 ? BandO1 : i < 12 ? BandO2 : i < 16 ? BandO3 : i < 20 ? BandO4 : i < 24 ? BandO5 : i < 28 ? BandO6 : BandO7;
            int c = i & 3;
            return c == 0 ? o.x : c == 1 ? o.y : c == 2 ? o.z : o.w;
        }

        float BandRadiusOf(int i)
        {
            if (i == 0) return BandR0.x;
            if (i == 1) return BandR1.x;
            if (i == 2) return BandR2.x;
            if (i == 3) return BandR3.x;
            if (i == 4) return BandR4.x;
            if (i == 5) return BandR5.x;
            if (i == 6) return BandR6.x;
            if (i == 7) return BandR7.x;
            if (i == 8) return BandR8.x;
            if (i == 9) return BandR9.x;
            if (i == 10) return BandR10.x;
            if (i == 11) return BandR11.x;
            if (i == 12) return BandR12.x;
            if (i == 13) return BandR13.x;
            if (i == 14) return BandR14.x;
            if (i == 15) return BandR15.x;
            if (i == 16) return BandR16.x;
            if (i == 17) return BandR17.x;
            if (i == 18) return BandR18.x;
            if (i == 19) return BandR19.x;
            if (i == 20) return BandR20.x;
            if (i == 21) return BandR21.x;
            if (i == 22) return BandR22.x;
            if (i == 23) return BandR23.x;
            if (i == 24) return BandR24.x;
            if (i == 25) return BandR25.x;
            if (i == 26) return BandR26.x;
            if (i == 27) return BandR27.x;
            if (i == 28) return BandR28.x;
            if (i == 29) return BandR29.x;
            if (i == 30) return BandR30.x;
            return BandR31.x;
        }

        // —— 与 Shaders/rounded-rect-sdf.sksl 一一对应（内部为负）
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
                float2 m = max(cornerCoord, 0.0);
                float len = length(m);
                return len < 1e-5 ? float2(0, 0) : sign(coord) * m / len;
            }

            float gradX = cornerCoord.x >= cornerCoord.y ? 1.0 : 0.0;
            return sign(coord) * float2(gradX, 1.0 - gradX);
        }

        float circleMap(float x)
        {
            float t = saturate(x);
            return 1.0 - sqrt(1.0 - t * t);
        }

        // 降采样 + 色控（与 GlassRenderer.ColorControlsMatrix 同一矩阵，只在这里用一次）
        float4 PSDown(VSOut i) : SV_TARGET
        {
            float2 uv = i.uv;
            float2 px = WinOrigin() + uv * WinSize();
            float4 c = Src.Sample(Samp, ScreenPxUV(AvoidPointer(px)));
            c += Src.Sample(Samp, ScreenPxUV(AvoidPointer(px + float2(0.5, 0.5))));
            c += Src.Sample(Samp, ScreenPxUV(AvoidPointer(px + float2(-0.5, 0.5))));
            c += Src.Sample(Samp, ScreenPxUV(AvoidPointer(px + float2(0.5, -0.5))));
            c *= 0.25;

            float3 rgb = c.rgb;
            float luma = dot(rgb, float3(0.213, 0.715, 0.072));
            rgb = lerp(luma.xxx, rgb, Saturation) * Contrast + (0.5 - Contrast * 0.5 + Brightness);
            return float4(saturate(rgb), c.a);
        }

        // 文字反色专用亮度降采样：把每个 128×5 输出单元对应的整块屏幕区域做 2×2 盒式平均，
        // 而不是只在单元中心采几个点。复杂壁纸/彩色图案下，单点采样会因高频道纹理在列间跳动，
        // 导致逐字取色概率性翻黑/翻白；按整个单元面积取平均后，采样对亚像素位移和细纹理不敏感。
        float4 PSLum(VSOut i) : SV_TARGET
        {
            float2 px = WinOrigin() + i.uv * WinSize();
            float2 cell = WinSize() / float2(128.0, 5.0);
            float2 o = cell * 0.25;
            float4 c = Src.Sample(Samp, ScreenPxUV(AvoidPointer(px + float2(-o.x, -o.y))));
            c += Src.Sample(Samp, ScreenPxUV(AvoidPointer(px + float2(o.x, -o.y))));
            c += Src.Sample(Samp, ScreenPxUV(AvoidPointer(px + float2(-o.x, o.y))));
            c += Src.Sample(Samp, ScreenPxUV(AvoidPointer(px + float2(o.x, o.y))));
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
            // 投影/内阴影纹理按交换链的 64px 对齐尺寸分配，而绘制视口只覆盖真实窗口矩形；
            // 输出像素的 uv 必须按 WinSize/TexExtent 映射回纹理归一化坐标，否则 padding 区域会拉伸/偏移。
            float2 suv = i.uv * WinSize() / TexExtent();
            float4 c = Src.Sample(Samp, suv) * w[0];
            [unroll]
            for (int k = 1; k < 5; k++)
            {
                c += Src.Sample(Samp, suv + BlurDir() * k) * w[k];
                c += Src.Sample(Samp, suv - BlurDir() * k) * w[k];
            }
            return c;
        }

        // 稠密高斯（背景趟专用，半分辨率）：抽头间隔固定在一个 texel 附近，
        // 抽头数随 sigma 增长，权重取 exp(-k²·step²/2σ²) 后归一化。
        // 旧的 9 抽头在 sigma 约 40px 时每 16px 才取一次样，高反差边缘会出现梳状条纹；
        // 间隔压到约 1.3 texel 后，采样点连成一片，结果才与连续高斯一致。
        float4 PSBlurDense(VSOut i) : SV_TARGET
        {
            int taps = (int)BlurTaps;
            float sigma = max(BlurSigmaTex, 1e-3);
            float denom = 2.0 * sigma * sigma;
            float k2 = BlurStepTex * BlurStepTex;
            float4 c = Src.Sample(Samp, i.uv);
            float sum = 1.0;
            [loop]
            for (int k = 1; k <= 48; k++)
            {
                if (k > taps) break;
                float w = exp(-(float)(k * k) * k2 / denom);
                c += (Src.Sample(Samp, i.uv + BlurDir() * k)
                    + Src.Sample(Samp, i.uv - BlurDir() * k)) * w;
                sum += w * 2.0;
            }
            return c / sum;
        }

        // 投影遮罩：legacy 的「形状下移 oy 后画黑、再擦掉原形状」
        float4 PSShadow(VSOut i) : SV_TARGET
        {
            float2 coord = i.uv * WinSize();
            float a = 0.0;
            [unroll]
            for (int k = 0; k < 32; k++)
            {
                if (k >= (int)BandCount) break;
                float4 b = BandOf(k);
                float r = min(BandRadiusOf(k), min(b.z, b.w) * 0.5);
                float2 halfSize = b.zw * 0.5;
                float sdShifted = sdRoundedRect(coord - b.xy - halfSize - float2(0, ShadowOy), halfSize, r);
                float sdOrigin = sdRoundedRect(coord - b.xy - halfSize, halfSize, r);
                a += saturate(0.5 - sdShifted) - saturate(0.5 - sdOrigin);
            }
            return float4(0, 0, 0, saturate(a) * ShadowAlpha);
        }

        // 内阴影遮罩：legacy 的「填形状 → 下移 ShadowRadius 处擦掉 → 整层模糊 → 裁回形状」
        float4 PSInner(VSOut i) : SV_TARGET
        {
            float2 coord = i.uv * WinSize();
            float a = 0.0;
            [unroll]
            for (int k = 0; k < 32; k++)
            {
                if (k >= (int)BandCount) break;
                float4 b = BandOf(k);
                float r = min(BandRadiusOf(k), min(b.z, b.w) * 0.5);
                float2 halfSize = b.zw * 0.5;
                float sdOrigin = sdRoundedRect(coord - b.xy - halfSize, halfSize, r);
                float sdShifted = sdRoundedRect(coord - b.xy - halfSize - float2(0, InnerSigma), halfSize, r);
                a += saturate(0.5 - sdOrigin) - saturate(0.5 - sdShifted);
            }
            return float4(0, 0, 0, saturate(a));
        }

        // 背景采样：FullRes 时按屏幕 uv，否则按窗口 uv；必要时补一次色控矩阵
        float4 SampleSrc(float2 winPixel)
        {
            // 全分辨率时按屏幕坐标取样；窗口纹理时按其自身覆盖范围换算 uv，
            // 不能使用窗口尺寸，否则交换链按 64px 步进放大后会整体拉伸并偏移。
            float4 c = FullRes > 0.5
                ? Src.Sample(Samp, ScreenPxUV(AvoidPointer(WinOrigin() + winPixel)))
                : Src.Sample(Samp, winPixel / TexExtent());
            if (ApplyColor > 0.5)
            {
                float3 rgb = c.rgb;
                float luma = dot(rgb, float3(0.213, 0.715, 0.072));
                rgb = lerp(luma.xxx, rgb, Saturation) * Contrast + (0.5 - Contrast * 0.5 + Brightness);
                c.rgb = saturate(rgb);
            }
            return c;
        }

        // 单次折射采样：坐标 = coord + d*(1+factor*intensity)*gradNormalized。
        // 采样范围只限这条玻璃带自身：上游的内容图就是这块玻璃覆盖的那片画面，
        // 位移落到图外时取不到新内容，只能沿用图内边缘的像素（Clamp）。
        // 因此只有碰到玻璃的画面才会被折射，玻璃外几十像素的东西不会被拽进来。
        float2 TapCoord(float2 coord, float2 gradNorm, float d, float factor, float intensity)
        {
            return coord + d * (1.0 + factor * intensity) * gradNorm;
        }

        float4 SampleTap(float2 coord, float2 gradNorm, float d, float factor,
                         float intensity, float2 lo, float2 hi)
        {
            float2 p = TapCoord(coord, gradNorm, d, factor, intensity);
            return SampleSrc(clamp(p, lo, hi));
        }

        // 折射（refraction.sksl 逐行移植）+ 表面 + 边光 + 内阴影
        float4 PSComposite(VSOut i) : SV_TARGET
        {
            float2 winSize = WinSize();
            float2 coord = i.uv * winSize;

            float3 outColor = 0;
            float outAlpha = 0;

            // 主体无形（折射关闭、无模糊/色控/表面/内阴影）：不采样抓屏背景，
            // 直接透出真实桌面，背景与屏幕完全同步。
            bool bodyInvisible = BodyInvisible > 0.5;

            [unroll]
            for (int k = 0; k < 32; k++)
            {
                if (k >= (int)BandCount) break;

                float4 b = BandOf(k);
                float2 halfSize = b.zw * 0.5;
                float2 c = coord - b.xy - halfSize;
                float radius = min(BandRadiusOf(k), min(halfSize.x, halfSize.y));
                float sd = sdRoundedRect(c, halfSize, radius);
                float alpha = saturate(0.5 - sd);
                // 界面中为每一行设置的透明度直接作用于该块玻璃：0 表示无岛屿，0.6 表示半透明。
                alpha *= saturate(BandOpacityOf(k));
                if (alpha <= 0.0) continue;

                float3 contentPremul = 0.0;
                float contentAlpha = 0.0;
                if (!bodyInvisible)
                {
                // 背景：折射带内做 circleMap 位移 + 七次采样色散，带外直接取原采样
                float3 col;
                bool refracted = (-sd < RefractionHeight) && (RefractionAmount != 0.0);
                if (!refracted)
                {
                    col = SampleSrc(coord).rgb;
                }
                else
                {
                    // SdfDeform：sd 夹到 0 以内，t = 1 + sd/h，mapped = 1 - sqrt(1-t²)
                    float sdc = min(sd, 0.0);
                    float t = saturate(1.0 + sdc / max(RefractionHeight, 0.001));
                    float d = (1.0 - sqrt(max(0.0, 1.0 - t * t))) * RefractionAmount;
                    // 与上游一致：位移不得超过短边的一半。细窄的行（40 DIP 约 95px）上，
                    // 未受限的位移会把上下两条折射带的重叠区采到对侧边缘之外，
                    // 表现为整块玻璃的背景内容朝一侧塌缩、错位。
                    float maxDip = min(halfSize.x, halfSize.y) * 0.5;
                    d = clamp(d, -maxDip, maxDip);

                    float gradRadius = min(radius * 1.5, min(halfSize.x, halfSize.y));
                    float2 g = gradSdRoundedRect(c, halfSize, gradRadius);
                    if (DepthEffect > 0.5)
                    {
                        g += normalize(c + 0.0001);
                    }
                    float2 gradNorm = g / (length(g) + 1e-5);

                    // 可采样范围 = 这条玻璃带自身（像素坐标），夹到带内再取样：
                    // 带外内容不参与折射，越界的 tap 取玻璃带边缘像素（与上游内容图的
                    // Clamp 语义一致），alpha 恒为 1，不会出现透明缺口。
                    float2 lo = b.xy + 0.5;
                    float2 hi = b.xy + b.zw - 0.5;
                    float intensity = Chromatic > 0.5 ? (c.x * c.y) / (halfSize.x * halfSize.y) : 0.0;

                    if (Chromatic > 0.5)
                    {
                        // 七次采样，每次把 d 乘上 (1 + factor*intensity)，只累加自己的通道。
                        // 权重与 refraction.sksl 一致：R 1/3.5*3+1/7、G 1/7+1/3.5*3、B 1/3*3。
                        float3 acc = 0;
                        float4 smp;
                        smp = SampleTap(coord, gradNorm, d, 1.0, intensity, lo, hi);
                        acc.r += smp.r / 3.5;
                        smp = SampleTap(coord, gradNorm, d, 2.0 / 3.0, intensity, lo, hi);
                        acc.r += smp.r / 3.5; acc.g += smp.g / 7.0;
                        smp = SampleTap(coord, gradNorm, d, 1.0 / 3.0, intensity, lo, hi);
                        acc.r += smp.r / 3.5; acc.g += smp.g / 3.5;
                        smp = SampleTap(coord, gradNorm, d, 0.0, intensity, lo, hi);
                        acc.g += smp.g / 3.5;
                        smp = SampleTap(coord, gradNorm, d, -1.0 / 3.0, intensity, lo, hi);
                        acc.g += smp.g / 3.5; acc.b += smp.b / 3.0;
                        smp = SampleTap(coord, gradNorm, d, -2.0 / 3.0, intensity, lo, hi);
                        acc.b += smp.b / 3.0;
                        smp = SampleTap(coord, gradNorm, d, -1.0, intensity, lo, hi);
                        acc.r += smp.r / 7.0; acc.b += smp.b / 3.0;
                        col = acc;
                    }
                    else
                    {
                        float2 p = TapCoord(coord, gradNorm, d, 0.0, 0.0);
                        col = SampleSrc(clamp(p, lo, hi)).rgb;
                    }
                }

                // 3. 表面（SurfaceOpacity）
                col = lerp(col, 1.0.xxx, Opacity);

                contentPremul = col * alpha;
                contentAlpha = alpha;

                // 5. 内阴影：离屏遮罩（已模糊）按黑色 0.15*opacity SrcOver
                float inner = InnerTex.Sample(Samp, i.uv * WinSize() / TexExtent()).a;
                contentPremul = lerp(contentPremul, 0.0.xxx,
                                     saturate(inner * 0.15 * InnerShadowOpacity) * alpha);
                }

                // 4. 边光：带宽 = StrokeWidth，边缘按 StrokeBlur 软化；强度 pow(|dot(grad,45°)|,1)
                // 直通主体跳过背景与表面层，但白边与主体可见时走完全相同的公式，
                // 不额外叠加内阴影/光圈，保证两种模式下白边像素一致。
                float2 n45 = normalize(float2(0.7071, 0.7071));
                float dEdge = abs(sd);
                float cov = 1.0 - saturate((dEdge - (StrokeWidth * 0.5 - StrokeBlur)) /
                                           max(2.0 * StrokeBlur, 0.5));
                float dot45 = dot(normalize(gradSdRoundedRect(c, halfSize,
                                        min(radius * 1.5, min(halfSize.x, halfSize.y))) + 0.0001), n45);
                float intensity = pow(abs(dot45), 1.0);

                float aOut;
                if (HighlightStyle > 1.5)
                {
                    // Plain：纯白 0.38 描边，按 SrcOver 叠加。
                    // 白边不采用 Plus，否则主体可见时是「背景 + 白」，直通时是
                    // 「白 + 桌面×(1-白)」，两种模式在非纯黑底上会出现像素差。
                    float rimK = saturate(cov * 0.38 * HighlightOpacity);
                    contentPremul = contentPremul * (1.0 - rimK) + 1.0 * rimK * alpha;
                    aOut = saturate(contentAlpha * (1.0 - rimK) + rimK * alpha);
                }
                else if (HighlightStyle > 0.5)
                {
                    // Ambient：只取正半边，SrcOver（上游 Ambient 的白色 alpha 固定 0.38）
                    float amb = dot45 > 0.0 ? intensity : 0.0;
                    float rimK = saturate(cov * amb * 0.38 * HighlightOpacity);
                    contentPremul = contentPremul * (1.0 - rimK) + 1.0 * rimK * alpha;
                    aOut = saturate(contentAlpha * (1.0 - rimK) + rimK * alpha);
                }
                else
                {
                    // Default：45° 双向，白色 alpha 0.5，同样按 SrcOver 叠加，
                    // 与直通模式的 premultiplied 白边合成结果逐像素一致。
                    float rimK = saturate(cov * intensity * 0.5 * HighlightOpacity);
                    contentPremul = contentPremul * (1.0 - rimK) + 1.0 * rimK * alpha;
                    aOut = saturate(contentAlpha * (1.0 - rimK) + rimK * alpha);
                }

                // 层叠（预乘 alpha）
                outColor = contentPremul + outColor * (1.0 - aOut);
                outAlpha = aOut + outAlpha * (1.0 - aOut);
            }

            // 投影位于最底层（纯黑 0.1）；行的透明度同样作用于投影，否则岛屿淡出后投影仍为实心。
            float shadow = ShadowTex.Sample(Samp, i.uv * WinSize() / TexExtent()).a;
            float shadowScale = 0.0;
            [unroll]
            for (int k = 0; k < 32; k++)
            {
                if (k >= (int)BandCount) break;
                shadowScale = max(shadowScale, BandOpacityOf(k));
            }
            outAlpha = outAlpha + shadow * shadowScale * (1.0 - outAlpha);
            return float4(outColor, saturate(outAlpha));
        }
        """;

    public const string VertexEntry = "VSMain";    public const string DownEntry = "PSDown";
    public const string LumEntry = "PSLum";
    public const string BlurEntry = "PSBlur";
    public const string BlurDenseEntry = "PSBlurDense";
    public const string ShadowEntry = "PSShadow";
    public const string InnerEntry = "PSInner";
    public const string CompositeEntry = "PSComposite";
    public const string VertexProfile = "vs_5_0";
    public const string PixelProfile = "ps_5_0";
}
