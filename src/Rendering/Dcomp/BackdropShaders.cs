namespace ClassIsland.LiquidGlass.Rendering.Dcomp;

/// <summary>
/// DirectComposition 路径用的 HLSL，与旧路径逐段对齐：
/// <c>LegacyGlassRenderer</c>（投影 / 折射 / 表面 / 边光 / 内阴影）与
/// <c>GlassRenderer.PrepareContent</c>（色控 + 模糊，含「全透明材质直通原图」）。
/// 条带可多条（最多 8），按顺序层叠。
/// </summary>
internal static class BackdropShaders
{
    /// <summary>
    /// 常量缓冲：72 个 float（288 字节，16 的倍数）。标量 + 8 个 Vector4 + 8 个半径，
    /// 顺序必须与 C# 的 <c>CbParams</c> 完全一致。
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
            float BDX, BDY;            // 本趟模糊方向（窗口 uv 步长）
            float ShadowOy;            // 投影下移量 ShadowRadius/6
            float ShadowAlpha;         // 投影黑度 0.1
            float InnerSigma;          // 内阴影模糊 sigma = ShadowRadius（像素）
            float FullRes;             // 1=Src 是全分辨率屏幕纹理
            float ApplyColor;          // 1=Src 未做色控，本趟补矩阵（仅「无模糊但有色彩调整」时用）
            float BlurTaps;            // 稠密模糊的抽头数（背景趟专用）
            float BlurStepTex;         // 相邻抽头的间隔（背景纹理的 texel）
            float BlurSigmaTex;        // 模糊 sigma（背景纹理的 texel）
            float Pad1, Pad2;
            float PointerX, PointerY;  // 光标位置（屏幕像素）
            float PointerR;            // 需要绕开光标的半径（像素）
            float PointerOn;           // 1=本帧画面里带着光标
            float4 Band0;              // 条带（窗口像素）：x, y, w, h
            float4 Band1;
            float4 Band2;
            float4 Band3;
            float4 Band4;
            float4 Band5;
            float4 Band6;
            float4 Band7;
            float4 BandO0;             // 每条带子自身的不透明度（x=band0 .. w=band3）
            float4 BandO1;             // x=band4 .. w=band7
            float BR0, BR1, BR2, BR3, BR4, BR5, BR6, BR7; // 各条带圆角半径（像素）
            float4 BandS0;             // 每条带的样式标记（1=当前课程的第二层玻璃胶囊）：x=band0 .. w=band3
            float4 BandS1;             // x=band4 .. w=band7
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
            return Band7;
        }

        float BandOpacityOf(int i)
        {
            if (i == 0) return BandO0.x;
            if (i == 1) return BandO0.y;
            if (i == 2) return BandO0.z;
            if (i == 3) return BandO0.w;
            if (i == 4) return BandO1.x;
            if (i == 5) return BandO1.y;
            if (i == 6) return BandO1.z;
            return BandO1.w;
        }

        float BandRadiusOf(int i)
        {
            if (i == 0) return BR0;
            if (i == 1) return BR1;
            if (i == 2) return BR2;
            if (i == 3) return BR3;
            if (i == 4) return BR4;
            if (i == 5) return BR5;
            if (i == 6) return BR6;
            return BR7;
        }

        float BandStyleOf(int i)
        {
            float4 s = i < 4 ? BandS0 : BandS1;
            int j = i & 3;
            if (j == 0) return s.x;
            if (j == 1) return s.y;
            if (j == 2) return s.z;
            return s.w;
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
            for (int k = 0; k < 8; k++)
            {
                if (k >= (int)BandCount) break;
                // Issue #7：内层选中胶囊不产生独立投影（避免投影从外层玻璃底下/波纹里溢出来）。
                if (BandStyleOf(k) > 0.5) continue;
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
            for (int k = 0; k < 8; k++)
            {
                if (k >= (int)BandCount) break;
                if (BandStyleOf(k) > 0.5) continue;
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

            [unroll]
            for (int k = 0; k < 8; k++)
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

                // 第二层（Issue #7）：当前课程选中项按上游 Bottom Tabs 样式处理——
                // 它只是叠在外层行玻璃上的一层淡色表面（浅底压暗 10%、深底提亮 10%），
                // 不做折射、不画玻璃边框/边光/内阴影，避免两层玻璃长得重复。
                bool pill = BandStyleOf(k) > 0.5;
                if (pill)
                {
                    float baseLum = outAlpha > 0.0001
                        ? dot(outColor / max(outAlpha, 0.0001), float3(0.213, 0.715, 0.072))
                        : dot(SampleSrc(coord).rgb, float3(0.213, 0.715, 0.072));
                    float3 tint = lerp(1.0.xxx, 0.0.xxx, smoothstep(0.35, 0.65, baseLum));
                    float pa = alpha * 0.10;
                    if (outAlpha > 0.0001)
                    {
                        outColor = tint * pa + outColor * (1.0 - pa);
                        outAlpha = pa + outAlpha * (1.0 - pa);
                    }
                    else
                    {
                        float3 base = SampleSrc(coord).rgb;
                        outColor = (base * (1.0 - pa) + tint * pa) * alpha;
                        outAlpha = alpha;
                    }
                    continue;
                }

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
                // 浅色背景自适应边框（Issue #6）：用叠加表面色之前的背景亮度判断底色，
                // 否则 Surface 预设的白底叠加会把深色壁纸也误判成浅色。
                float bgLum = dot(col, float3(0.213, 0.715, 0.072));
                col = lerp(col, 1.0.xxx, Opacity);

                float3 contentPremul = col * alpha;
                float contentAlpha = alpha;

                // 4. 边光：带宽 = StrokeWidth，边缘按 StrokeBlur 软化；强度 pow(|dot(grad,45°)|,1)
                float2 n45 = normalize(float2(0.7071, 0.7071));
                float dEdge = abs(sd);
                float cov = 1.0 - saturate((dEdge - (StrokeWidth * 0.5 - StrokeBlur)) /
                                           max(2.0 * StrokeBlur, 0.5));
                float dot45 = dot(normalize(gradSdRoundedRect(c, halfSize,
                                        min(radius * 1.5, min(halfSize.x, halfSize.y))) + 0.0001), n45);
                float intensity = pow(abs(dot45), 1.0);

                // Issue #6：背景接近白色时白色边光不可见，改为深色细描边；
                // 深色/中等亮度背景下 lightBg=0，与上游公式逐项一致。
                float lightBg = smoothstep(0.70, 0.92, bgLum);
                float whiteFade = 1.0 - 0.85 * lightBg;
                float inten = saturate(intensity);

                // 5. 内阴影：离屏遮罩（已模糊）按黑色 0.15*opacity SrcOver
                float inner = InnerTex.Sample(Samp, i.uv * WinSize() / TexExtent()).a;
                contentPremul = lerp(contentPremul, 0.0.xxx,
                                     saturate(inner * 0.15 * InnerShadowOpacity) * alpha);

                float aOut;
                if (HighlightStyle > 1.5)
                {
                    // Plain：纯白 0.38 描边，Plus
                    float rim = cov * 0.38 * HighlightOpacity * whiteFade;
                    contentPremul += rim * alpha;
                    aOut = saturate(contentAlpha + rim * alpha);
                }
                else if (HighlightStyle > 0.5)
                {
                    // Ambient：只取正半边，SrcOver（上游 Ambient 的白色 alpha 固定 0.38）
                    float amb = dot45 > 0.0 ? intensity : 0.0;
                    float k = saturate(cov * amb * 0.38 * HighlightOpacity * whiteFade);
                    contentPremul = contentPremul * (1.0 - k) + 1.0 * k * alpha;
                    aOut = saturate(contentAlpha * (1.0 - k) + k * alpha);
                }
                else
                {
                    // Default：45° 双向，Plus（上游 Highlight.Default 白色 alpha 0.5）
                    float rim = cov * inten * 0.5 * HighlightOpacity * whiteFade;
                    contentPremul += rim * alpha;
                    aOut = saturate(contentAlpha + rim * alpha);
                }

                if (lightBg > 0.0)
                {
                    // 白底上的深色细描边：整圈均有（45° 方向加权只保留少量明暗变化）。
                    float rimAll = cov * (0.45 + 0.55 * inten) * 0.26 * HighlightOpacity * lightBg;
                    contentPremul *= (1.0 - saturate(rimAll));
                }

                // 层叠（预乘 alpha）
                outColor = contentPremul + outColor * (1.0 - aOut);
                outAlpha = aOut + outAlpha * (1.0 - aOut);
            }

            // 投影位于最底层（纯黑 0.1）；行的透明度同样作用于投影，否则岛屿淡出后投影仍为实心。
            float shadow = ShadowTex.Sample(Samp, i.uv * WinSize() / TexExtent()).a;
            float shadowScale = 0.0;
            [unroll]
            for (int k = 0; k < 8; k++)
            {
                if (k >= (int)BandCount) break;
                if (BandStyleOf(k) > 0.5) continue;
                shadowScale = max(shadowScale, BandOpacityOf(k));
            }
            outAlpha = outAlpha + shadow * shadowScale * (1.0 - outAlpha);
            return float4(outColor, saturate(outAlpha));
        }
        """;

    public const string VertexEntry = "VSMain";    public const string DownEntry = "PSDown";
    public const string BlurEntry = "PSBlur";
    public const string BlurDenseEntry = "PSBlurDense";
    public const string ShadowEntry = "PSShadow";
    public const string InnerEntry = "PSInner";
    public const string CompositeEntry = "PSComposite";
    public const string VertexProfile = "vs_5_0";
    public const string PixelProfile = "ps_5_0";
}
