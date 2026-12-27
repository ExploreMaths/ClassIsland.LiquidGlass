
// dwm_d2d_pass.cpp — clean D2D-based DWM liquid glass payload
// - Hooks ID2D1DeviceContext::EndDraw (d2d1.dll shared implementation) and IDXGISwapChain::Present (dxgi.dll).
// - Obtains the exact render target texture via ID2D1DeviceContext::GetTarget() + ID2D1Bitmap1::GetSurface().
// - Only uses CopySubresourceRegion on DWM's target texture (zero D3D11/D2D pipeline state pollution).
// - Supports clean remote unload via exported DwmD2dUnload (no GET_MODULE_HANDLE_EX_FLAG_PIN).
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <dxgi1_2.h>
#include <d2d1_1.h>
#include <d3dcommon.h>
#include <cstdio>
#include <cstdarg>
#include <cstring>
#include <vector>
#include <string>
#include "MinHook.h"

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "d2d1.lib")

static HMODULE g_self_module = nullptr;
static volatile LONG g_unloading = 0;
static HANDLE g_logFile = INVALID_HANDLE_VALUE;
static CRITICAL_SECTION g_logLock;

static void logf(const char* fmt, ...)
{
    if (InterlockedCompareExchange(&g_unloading, 0, 0) < 0) return;
    char body[1500];
    va_list ap; va_start(ap, fmt);
    int n = _vsnprintf_s(body, sizeof(body), _TRUNCATE, fmt, ap);
    va_end(ap);
    if (n < 0) n = 0;
    SYSTEMTIME st; GetLocalTime(&st);
    char line[1700];
    int m = _snprintf_s(line, sizeof(line), _TRUNCATE, "%02u:%02u:%02u.%03u [%lu] %s\r\n",
                        st.wHour, st.wMinute, st.wSecond, st.wMilliseconds,
                        (unsigned long)GetCurrentThreadId(), body);
    EnterCriticalSection(&g_logLock);
    if (g_logFile != INVALID_HANDLE_VALUE)
    {
        DWORD w = 0;
        WriteFile(g_logFile, line, (DWORD)m, &w, nullptr);
    }
    LeaveCriticalSection(&g_logLock);
}

#define STAGE(x) ((void)0)

static ID3D11Device* g_dev = nullptr;
static ID3D11DeviceContext* g_ctx = nullptr;
static ID3D11Texture2D* g_rtTex = nullptr;      // always our private clean texture (blurSrc)
static D3D11_TEXTURE2D_DESC g_rtDesc = {};
static bool on_ctx_thread() { return true; }
static volatile LONG g_inPayload = 0; // called only from D2D EndDraw on DWM render thread


#define GLASS_HLSL_EMBED 1
static const char g_glassHlslSource[] = R"GLASSHL(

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

        // 5. 内阴影：离屏遮罩（已模糊）按黑色 0.15*opacity SrcOver
        float inner = InnerTex.Sample(Samp, i.uv * WinSize() / TexExtent()).a;
        contentPremul = lerp(contentPremul, 0.0.xxx,
                             saturate(inner * 0.15 * InnerShadowOpacity) * alpha);

        float aOut;
        if (HighlightStyle > 1.5)
        {
            // Plain：纯白 0.38 描边，Plus
            float rim = cov * 0.38 * HighlightOpacity;
            contentPremul += rim * alpha;
            aOut = saturate(contentAlpha + rim * alpha);
        }
        else if (HighlightStyle > 0.5)
        {
            // Ambient：只取正半边，SrcOver（上游 Ambient 的白色 alpha 固定 0.38）
            float amb = dot45 > 0.0 ? intensity : 0.0;
            float k = saturate(cov * amb * 0.38 * HighlightOpacity);
            contentPremul = contentPremul * (1.0 - k) + 1.0 * k * alpha;
            aOut = saturate(contentAlpha * (1.0 - k) + k * alpha);
        }
        else
        {
            // Default：45° 双向，Plus（上游 Highlight.Default 白色 alpha 0.5）
            float rim = cov * intensity * 0.5 * HighlightOpacity;
            contentPremul += rim * alpha;
            aOut = saturate(contentAlpha + rim * alpha);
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
        shadowScale = max(shadowScale, BandOpacityOf(k));
    }
    outAlpha = outAlpha + shadow * shadowScale * (1.0 - outAlpha);
    return float4(outColor, saturate(outAlpha));
}

// —— DWM 载荷专用：把宿主前景图层（文字、图标；预乘 BGRA）直接叠在玻璃之上 ——
// 参数约定：OX/OY=条带屏幕像素原点，BX/BY=条带尺寸，SX/SY=图层尺寸，TX/TY=图层屏幕像素原点。
// 前景位图的 alpha 与颜色（白/黑字、反色、图标配色、字影）都来自宿主同一帧的离屏渲染，
// 直接按预乘 alpha 混合盖到玻璃上即可；不再以 DWM 自己画进整帧里的旧文字为还原来源，
// 这样即使宿主的位图已经更新、DWM 那一帧里还是旧的窗口内容，画面上的文字也始终来自同一版位图，
// 不会出现「新字形+旧孔位」的半清半糊帧。
float4 PSOverlay(VSOut i) : SV_TARGET
{
    float2 screenPx = float2(OX, OY) + i.uv * float2(BX, BY);
    float2 op = screenPx - float2(TX, TY);
    if (op.x < 0.0 || op.y < 0.0 || op.x >= SX || op.y >= SY) return float4(0, 0, 0, 0);
    float4 fg = Src.Sample(Samp, op / float2(max(SX, 1.0), max(SY, 1.0)));
    if (fg.a <= 0.001) return float4(0, 0, 0, 0);
    return fg;
}

)GLASSHL";
static bool write_bmp32(const char* path, const unsigned char* px, int w, int h, int stride)
{
    FILE* f = nullptr;
    if (fopen_s(&f, path, "wb") != 0 || !f) return false;

    unsigned char head[54] = {};
    const unsigned int dataBytes = (unsigned int)w * (unsigned int)h * 4u;
    head[0] = 'B'; head[1] = 'M';
    memcpy(head + 2, &dataBytes, 4);  // 文件大小（此处为数据大小占位，下面补正）
    const unsigned int fileSize = 54 + dataBytes;
    memcpy(head + 2, &fileSize, 4);
    const unsigned int offset = 54;
    memcpy(head + 10, &offset, 4);
    const unsigned int infoSize = 40;
    memcpy(head + 14, &infoSize, 4);
    memcpy(head + 18, &w, 4);
    const int negH = -h;  // 负高度表示自上而下
    memcpy(head + 22, &negH, 4);
    const unsigned short planes = 1, bpp = 32;
    memcpy(head + 26, &planes, 2);
    memcpy(head + 28, &bpp, 2);
    fwrite(head, 1, 54, f);
    for (int y = 0; y < h; y++) fwrite(px + (size_t)y * (size_t)stride, 1, (size_t)w * 4, f);
    fclose(f);
    return true;
}
static bool write_alpha_pgm(const char* path, const unsigned char* bgra, int w, int h)
{
    FILE* f = nullptr;
    if (fopen_s(&f, path, "wb") != 0 || !f) return false;
    fprintf(f, "P5\n%d %d\n255\n", w, h);
    for (int i = 0; i < w * h; i++) fputc(bgra[(size_t)i * 4 + 3], f);
    fclose(f);
    return true;
}
static bool read_pixel_fast(ID3D11Texture2D* tex, UINT x, UINT y, unsigned char out[4])
{
    static ID3D11Texture2D* stg = nullptr;
    static ID3D11Device* stgDev = nullptr;
    static DXGI_FORMAT stgFmt = DXGI_FORMAT_UNKNOWN;
    if (!tex || !g_ctx || !g_dev || !on_ctx_thread()) return false;
    D3D11_TEXTURE2D_DESC sd = {};
    tex->GetDesc(&sd);
    if (x < 2 || y < 2 || x + 2 > sd.Width || y + 2 > sd.Height) return false;
    if (stg && (stgDev != g_dev || stgFmt != sd.Format))
    {
        stg->Release();
        stg = nullptr;
    }
    if (!stg)
    {
        D3D11_TEXTURE2D_DESC t = sd;
        t.Width = 4; t.Height = 4; t.MipLevels = 1; t.ArraySize = 1;
        t.Usage = D3D11_USAGE_STAGING; t.BindFlags = 0; t.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        t.MiscFlags = 0; t.SampleDesc.Count = 1; t.SampleDesc.Quality = 0;
        if (FAILED(g_dev->CreateTexture2D(&t, nullptr, &stg)) || !stg) return false;
        stgDev = g_dev;
        stgFmt = sd.Format;
    }
    D3D11_BOX box = {};
    box.left = x - 2; box.top = y - 2; box.front = 0;
    box.right = box.left + 4; box.bottom = box.top + 4; box.back = 1;
    D3D11_MAPPED_SUBRESOURCE m = {};
    bool ok = false;
    const LONG prevIn = InterlockedExchange(&g_inPayload, 1);
    __try
    {
        g_ctx->CopySubresourceRegion(stg, 0, 0, 0, 0, tex, 0, &box);
        g_ctx->Flush();
        if (SUCCEEDED(g_ctx->Map(stg, 0, D3D11_MAP_READ, 0, &m)))
        {
            const unsigned char* row = (const unsigned char*)m.pData + 2 * m.RowPitch + 2 * 4;
            out[0] = row[0]; out[1] = row[1]; out[2] = row[2]; out[3] = row[3];
            g_ctx->Unmap(stg, 0);
            ok = true;
        }
    }
    __finally
    {
        InterlockedExchange(&g_inPayload, prevIn);
    }
    return ok;
}
struct GlassCb
{
    float BX, BY;
    float SX, SY;
    float OX, OY;
    float TX, TY;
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
    float StrokeBlur;
    float HighlightStyle;
    float BandCount;
    float RefractionPad;
    float BDX, BDY;
    float ShadowOy;
    float ShadowAlpha;
    float InnerSigma;
    float FullRes;
    float ApplyColor;
    float BlurTaps;
    float BlurStepTex;
    float BlurSigmaTex;
    float Pad1, Pad2;
    float PointerX, PointerY;
    float PointerR;
    float PointerOn;
    float Band0[4], Band1[4], Band2[4], Band3[4], Band4[4], Band5[4], Band6[4], Band7[4];
    float BandO0[4], BandO1[4];
    float BR0, BR1, BR2, BR3, BR4, BR5, BR6, BR7;
};
typedef HRESULT(WINAPI* PfD3DCompile)(LPCVOID, SIZE_T, LPCSTR, const D3D_SHADER_MACRO*, ID3DInclude*,
                                     LPCSTR, LPCSTR, UINT, UINT, ID3DBlob**, ID3DBlob**);

static PfD3DCompile load_d3dcompile()
{
    static PfD3DCompile fn = nullptr;
    if (fn) return fn;
    HMODULE m = LoadLibraryW(L"d3dcompiler_47.dll");
    if (!m) m = LoadLibraryW(L"d3dcompiler.dll");
    if (!m) return nullptr;
    fn = (PfD3DCompile)GetProcAddress(m, "D3DCompile");
    return fn;
}

static ID3DBlob* compile_entry(const char* src, const char* entry, const char* profile)
{
    PfD3DCompile fn = load_d3dcompile();
    if (!fn) { logf("玻璃 GPU：找不到 D3DCompile"); return nullptr; }

    ID3DBlob* code = nullptr;
    ID3DBlob* err = nullptr;
    HRESULT hr = fn(src, strlen(src), "glass.hlsl", nullptr, nullptr, entry, profile,
                     D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &err);
    if (FAILED(hr) || !code)
    {
        logf("玻璃 GPU：%s 编译失败 hr=0x%08lX", entry, (unsigned long)hr);
        if (err)
        {
            logf("玻璃 GPU：编译日志 %s", (const char*)err->GetBufferPointer());
            err->Release();
        }
        if (code) code->Release();
        return nullptr;
    }
    if (err) err->Release();
    return code;
}
struct GlassTarget
{
    ID3D11Texture2D* tex = nullptr;
    ID3D11RenderTargetView* rtv = nullptr;
    ID3D11ShaderResourceView* srv = nullptr;

    void release()
    {
        if (srv) srv->Release();
        if (rtv) rtv->Release();
        if (tex) tex->Release();
        srv = nullptr; rtv = nullptr; tex = nullptr;
    }
};

static bool make_target(ID3D11Device* dev, UINT w, UINT h, DXGI_FORMAT fmt, bool wantSrv, GlassTarget* out)
{
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = w;
    d.Height = h;
    d.MipLevels = 1;
    d.ArraySize = 1;
    d.Format = fmt;
    d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_DEFAULT;
    d.BindFlags = D3D11_BIND_RENDER_TARGET | (wantSrv ? D3D11_BIND_SHADER_RESOURCE : 0);

    HRESULT hr = dev->CreateTexture2D(&d, nullptr, &out->tex);
    if (FAILED(hr)) return false;
    hr = dev->CreateRenderTargetView(out->tex, nullptr, &out->rtv);
    if (FAILED(hr)) return false;
    if (wantSrv)
    {
        hr = dev->CreateShaderResourceView(out->tex, nullptr, &out->srv);
        if (FAILED(hr)) return false;
    }
    return true;
}
struct ImState
{
    ID3D11RenderTargetView* rtv = nullptr;
    ID3D11DepthStencilView* dsv = nullptr;
    ID3D11BlendState* blend = nullptr;
    float blendFactor[4] = {};
    UINT sampleMask = 0xFFFFFFFF;
    ID3D11VertexShader* vs = nullptr;
    ID3D11PixelShader* ps = nullptr;
    ID3D11InputLayout* layout = nullptr;
    D3D11_PRIMITIVE_TOPOLOGY topo = D3D11_PRIMITIVE_TOPOLOGY_UNDEFINED;
    ID3D11Buffer* vscb = nullptr;
    ID3D11Buffer* pscb = nullptr;
    ID3D11ShaderResourceView* srv[3] = {};
    ID3D11SamplerState* smp = nullptr;
    ID3D11RasterizerState* rs = nullptr;
    UINT viewportCount = 0;
    D3D11_VIEWPORT viewport[16] = {};
    UINT scissorCount = 0;
    D3D11_RECT scissor[16] = {};
};

static void save_state(ID3D11DeviceContext* c, ImState* st)
{
    c->OMGetRenderTargets(1, &st->rtv, &st->dsv);
    c->OMGetBlendState(&st->blend, st->blendFactor, &st->sampleMask);
    c->VSGetShader(&st->vs, nullptr, nullptr);
    c->PSGetShader(&st->ps, nullptr, nullptr);
    c->IAGetInputLayout(&st->layout);
    c->IAGetPrimitiveTopology(&st->topo);
    c->VSGetConstantBuffers(0, 1, &st->vscb);
    c->PSGetConstantBuffers(0, 1, &st->pscb);
    c->PSGetShaderResources(0, 3, st->srv);
    c->PSGetSamplers(0, 1, &st->smp);
    c->RSGetState(&st->rs);
    st->viewportCount = 16;
    c->RSGetViewports(&st->viewportCount, st->viewport);
    st->scissorCount = 16;
    c->RSGetScissorRects(&st->scissorCount, st->scissor);
}

static void restore_state(ID3D11DeviceContext* c, ImState* st)
{
    c->OMSetRenderTargets(1, &st->rtv, st->dsv);
    c->OMSetBlendState(st->blend, st->blendFactor, st->sampleMask);
    c->VSSetShader(st->vs, nullptr, 0);
    c->PSSetShader(st->ps, nullptr, 0);
    c->IASetInputLayout(st->layout);
    c->IASetPrimitiveTopology(st->topo);
    c->VSSetConstantBuffers(0, 1, &st->vscb);
    c->PSSetConstantBuffers(0, 1, &st->pscb);
    c->PSSetShaderResources(0, 3, st->srv);
    c->PSSetSamplers(0, 1, &st->smp);
    c->RSSetState(st->rs);
    if (st->viewportCount) c->RSSetViewports(st->viewportCount, st->viewport);
    if (st->scissorCount) c->RSSetScissorRects(st->scissorCount, st->scissor);

    for (auto& v : st->srv) if (v) v->Release();
    if (st->rtv) st->rtv->Release();
    if (st->dsv) st->dsv->Release();
    if (st->blend) st->blend->Release();
    if (st->vs) st->vs->Release();
    if (st->ps) st->ps->Release();
    if (st->layout) st->layout->Release();
    if (st->vscb) st->vscb->Release();
    if (st->pscb) st->pscb->Release();
    if (st->smp) st->smp->Release();
    if (st->rs) st->rs->Release();
}
#pragma pack(push, 1)
struct GlassBandParam
{
    LONG X, Y, W, H;      // 屏幕像素坐标
    float Radius;
    float Opacity;
};
struct GlassParamsBlock
{
    UINT32 Version;       // 2
    UINT32 Active;        // 1 = 需要绘制
    UINT32 BandCount;
    LONG ScreenX, ScreenY; // 屏幕原点（虚拟桌面坐标）
    UINT32 ScreenW, ScreenH;
    float RefractionHeight, RefractionAmount, BlurRadius;
    float Saturation, Brightness, Contrast;
    float SurfaceOpacity, HighlightOpacity, InnerShadowOpacity;
    float StrokeWidth, StrokeBlur, ShadowRadius;
    UINT32 Chromatic, DepthEffect, HighlightStyle;
    UINT32 OccluderCount;
    GlassBandParam Bands[8];
    LONG Occluders[16][4];  // 屏幕像素坐标：left, top, right, bottom
};
#pragma pack(pop)
static GlassParamsBlock g_params;
static bool g_paramsValid = false;
static LONG g_lastDrawMs = 0;

#define GLASS_PARAMS_FILE "C:\\Windows\\Temp\\ClassIsland.LiquidGlass.dwmparams.bin"
#define GLASS_PARAMS_MAGIC 0x3147504Cu

/// 载荷 → 宿主的回传通道（心跳与背景亮度），独立小文件，由载荷自己创建。
/// 头 16 字节：[0] magic 0x31455244（"DRE1"）、[4] uint 心跳计数、[8] float 背景亮度、[12] 保留。
/// 不与宿主创建的参数文件混用，避免写句柄打不开时心跳和亮度一起丢失。
#define GLASS_READER_FILE "C:\\Windows\\Temp\\ClassIsland.LiquidGlass.dwmreader.bin"
#define GLASS_READER_MAGIC 0x31455244u

/// 从落盘文件读一帧参数。dwm 里读不到具名共享内存（实测 err=2，两端同会话）时靠这条通道。
static bool glass_read_params_file()
{
    static bool loggedOpenFail = false;
    static bool loggedOk = false;

    HANDLE h = CreateFileA(GLASS_PARAMS_FILE, GENERIC_READ,
                           FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE)
    {
        if (!loggedOpenFail)
        {
            loggedOpenFail = true;
            logf("玻璃管线：参数文件打不开 err=%lu", (unsigned long)GetLastError());
        }
        return false;
    }

    unsigned char buf[16 + sizeof(GlassParamsBlock)];
    DWORD got = 0;
    SetFilePointer(h, 0, nullptr, FILE_BEGIN);
    const BOOL ok = ReadFile(h, buf, (DWORD)sizeof(buf), &got, nullptr);
    const DWORD readError = GetLastError();
    CloseHandle(h);

    static bool loggedShort = false;
    static bool loggedMagic = false;
    if (!ok || got < sizeof(buf))
    {
        if (!loggedShort)
        {
            loggedShort = true;
            logf("玻璃管线：参数文件读取不全 got=%lu 需要=%lu err=%lu",
                 (unsigned long)got, (unsigned long)sizeof(buf), (unsigned long)readError);
        }
        return false;
    }

    if (*(const unsigned int*)buf != GLASS_PARAMS_MAGIC)
    {
        if (!loggedMagic)
        {
            loggedMagic = true;
            logf("玻璃管线：参数文件魔数不符 %08lX", (unsigned long)*(const unsigned int*)buf);
        }
        return false;
    }

    memcpy(&g_params, buf + 16, sizeof(GlassParamsBlock));
    if (g_params.Version != 2 || g_params.Active == 0) return false;

    g_paramsValid = true;
    if (!loggedOk)
    {
        loggedOk = true;
        logf("玻璃管线：已接上宿主的参数文件");
    }
    return true;
}
/// 心跳与亮度的写句柄；载荷每帧把文件头里的心跳计数 +1，宿主据此判断载荷是否还在画。
static HANDLE g_fileHb = INVALID_HANDLE_VALUE;

static void glass_tick_file();

/// 把背景原始亮度写到回传文件（偏移 8，float），供宿主做文字反色。
static void glass_write_luminance(float v)
{
    static bool s_lumLogged = false;
    if (!s_lumLogged)
    {
        s_lumLogged = true;
        logf("玻璃管线：亮度回传 %.3f", (double)v);
    }
    if (g_fileHb == INVALID_HANDLE_VALUE) glass_tick_file();
    if (g_fileHb == INVALID_HANDLE_VALUE) return;
    DWORD written = 0;
    SetFilePointer(g_fileHb, 8, nullptr, FILE_BEGIN);
    WriteFile(g_fileHb, &v, 4, &written, nullptr);
}

static void glass_tick_file()
{
    static unsigned int tick = 0;
    static bool openFailLogged = false;

    if (g_fileHb == INVALID_HANDLE_VALUE)
    {
        g_fileHb = CreateFileA(GLASS_READER_FILE, GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                               nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (g_fileHb == INVALID_HANDLE_VALUE)
        {
            if (!openFailLogged)
            {
                openFailLogged = true;
                logf("玻璃管线：回传文件创建失败 err=%lu", (unsigned long)GetLastError());
            }
            return;
        }
        unsigned int hdr[4] = {GLASS_READER_MAGIC, 0u, 0u, 0u};
        DWORD hw = 0;
        SetFilePointer(g_fileHb, 0, nullptr, FILE_BEGIN);
        WriteFile(g_fileHb, hdr, sizeof(hdr), &hw, nullptr);
    }

    ++tick;
    DWORD written = 0;
    SetFilePointer(g_fileHb, 4, nullptr, FILE_BEGIN);
    WriteFile(g_fileHb, &tick, 4, &written, nullptr);
}

/// 读取宿主写入的参数块；句柄与视图只取一次，之后每帧直接读内存。
static bool glass_read_params()
{
    if (glass_read_params_file()) return true;

    static HANDLE mapping = nullptr;
    static GlassParamsBlock* view = nullptr;

    if (!mapping)
    {
        static bool loggedOpenFail = false;
        // dwm 与宿主不一定在同一次会话命名空间里（CI 上 dv=m 由服务会话托管），
        // 先看全局命名空间，再看本会话的，两边各自能用其一即可。
        mapping = OpenFileMappingW(FILE_MAP_READ, FALSE, L"Global\\ClassIsland.LiquidGlass.DwmParams");
        if (!mapping) mapping = OpenFileMappingW(FILE_MAP_READ, FALSE, GLASS_PARAMS_NAME);
        if (!mapping)
        {
            // 只报一次：宿主还没创建时每帧都会走到这里，刷屏没有意义。
            if (!loggedOpenFail)
            {
                loggedOpenFail = true;
                DWORD sid = 0;
                ProcessIdToSessionId(GetCurrentProcessId(), &sid);
                logf("玻璃管线：打开参数块失败 err=%lu 会话=%lu", (unsigned long)GetLastError(), (unsigned long)sid);
            }
            return false;
        }
        view = (GlassParamsBlock*)MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, sizeof(GlassParamsBlock));
        if (!view) return false;
        logf("玻璃管线：已接上宿主的参数块");
    }

    if (!view) return false;
    if (view->Version != 2 || view->Active == 0) return false;

    g_params = *view;
    g_paramsValid = true;
    return true;
}
static void glass_default_params()
{
    ZeroMemory(&g_params, sizeof(g_params));
    g_params.Version = 2;
    g_params.Active = 1;
    g_params.BandCount = 1;
    g_params.ScreenX = 0;
    g_params.ScreenY = 0;
    g_params.ScreenW = g_rtDesc.Width;
    g_params.ScreenH = g_rtDesc.Height;
    g_params.Bands[0].X = (LONG)g_rtDesc.Width / 8;
    g_params.Bands[0].Y = (LONG)g_rtDesc.Height / 2;
    g_params.Bands[0].W = (LONG)g_rtDesc.Width / 2;
    g_params.Bands[0].H = (LONG)g_rtDesc.Height / 4;
    g_params.Bands[0].Radius = 24.f;
    g_params.Bands[0].Opacity = 1.f;
    g_params.RefractionHeight = 12.f;
    g_params.RefractionAmount = 24.f;
    g_params.BlurRadius = 2.f;
    g_params.Saturation = 1.5f;
    g_params.Brightness = 0.f;
    g_params.Contrast = 1.f;
    g_params.SurfaceOpacity = 0.3f;
    g_params.HighlightOpacity = 1.f;
    g_params.InnerShadowOpacity = 0.f;
    g_params.StrokeWidth = 2.f;
    g_params.StrokeBlur = 0.25f;
    g_params.ShadowRadius = 24.f;
    g_params.Chromatic = 0;
    g_params.DepthEffect = 0;
    g_params.HighlightStyle = 0;
    g_paramsValid = true;
}
struct GlassPipe
{
    bool ready = false;
    UINT W = 0, H = 0;

    ID3D11VertexShader* vs = nullptr;
    ID3D11PixelShader* psDown = nullptr;
    ID3D11PixelShader* psBlur = nullptr;
    ID3D11PixelShader* psBlur9 = nullptr;   // 9 抽头高斯：投影/内阴影遮罩专用（同 DComp PSBlur）
    ID3D11PixelShader* psShadow = nullptr;
    ID3D11PixelShader* psInner = nullptr;
    ID3D11PixelShader* psOverlay = nullptr; // 前景图层叠加（文字/图标）
    ID3D11PixelShader* psComp = nullptr;
    ID3D11Buffer* cb = nullptr;
    ID3D11SamplerState* smp = nullptr;
    ID3D11RasterizerState* rs = nullptr;
    // 预乘 Alpha 源覆盖混合：玻璃的 RGBA 已是预乘形式，直接叠在桌面像素之上。
    ID3D11BlendState* bsPremul = nullptr;
    ID3D11RenderTargetView* frameRtv = nullptr;
    GlassTarget source, down, mid, bg, zero;
    // 投影与内阴影遮罩（半分辨率，按单条带尺寸按需重建）。
    GlassTarget shA, shB, inA, inB;
    UINT shW = 0, shH = 0;
    // 背景亮度回传：5×5 降采样结果与其暂存纹理，以及节流计时。
    GlassTarget lumTex;
    ID3D11Texture2D* lumStage = nullptr;
    bool lumPending = false;
    LONG lastLumMs = 0;
    // 宿主前景图层纹理（直通 alpha → 预乘 BGRA），与它写入文件的版本号/位置。
    ID3D11Texture2D* ovTex = nullptr;
    ID3D11ShaderResourceView* ovSrv = nullptr;
    UINT ovW = 0, ovH = 0;
    int ovOX = 0, ovOY = 0;
    UINT ovVer = 0;
    bool ovValid = false;
    std::vector<unsigned char> ovBuf;
    // 诊断：本版前景图层里 alpha 最大的像素（换算到渲染目标/屏幕坐标），叠加后回读该点校验。
    int ovPX = -1, ovPY = -1;
    UINT ovMaxA = 0;
    // 诊断：该点宿主前景位图的颜色（预乘 BGRA），叠加后回读渲染目标应与它一致。
    unsigned char ovFgB = 0, ovFgG = 0, ovFgR = 0, ovFgA = 0;

    // 上一帧「画玻璃之前」的整帧备份。dwm 是按脏矩形增量合成的，我们上一帧画上去的玻璃
    // 会留在这一帧的渲染目标里；若直接拿它当背景采样，就会把玻璃自己截进去，
    // 表现为文本自适应变色时整块玻璃被自己糊住、约一秒后才恢复。
    ID3D11Texture2D* clean = nullptr;
    // 最近一次完整绘制后的整帧输出。RenderAndPresent 返回到下一次呈现之间时间极短，
    // 不在那里重跑整条管线（曾导致 dwm 崩溃），只把这里的玻璃条带拷回渲染目标。
    ID3D11Texture2D* out = nullptr;
    bool cleanValid = false;
    LONG lastX[8] = {}, lastY[8] = {}, lastW[8] = {}, lastH[8] = {};
    UINT lastUsed = 0;
    // 上一帧绘制完成后在条带内留下的一个探测像素。还原之前先回读同一位置：
    // 相同说明渲染目标里仍是我们的玻璃，可以放心用 clean 备份还原；
    // 不同说明合成器已经把这一帧重绘过了（换壁纸、分辨率变化等），旧 clean 已过期，
    // 必须丢掉它、直接用渲染目标里的新内容当背景，否则旧背景会被写回去并自我复制，永远不更新。
    bool probeValid = false;
    UINT probeX = 0, probeY = 0;
    unsigned char probePx[4] = {};
    // 状态被作废（回贴校验失败等）后置位：目标条带里可能还留着我们上次画的旧玻璃。
    // 下一次绘制重新采样前先核对探测点，仍含旧玻璃就先还原成背景，避免把旧玻璃烘进 clean 备份。
    bool rebasePending = false;
};

static GlassPipe g_pipe;
static struct { ID3D11Texture2D* tex; ID3D11RenderTargetView* rtv; } g_rtvCache[8] = {};

static ID3D11RenderTargetView* glass_rtv_for_tex(ID3D11Texture2D* tex)
{
    if (!tex || !g_dev) return nullptr;
    int slot = -1, oldest = 0;
    static ULONGLONG stamps[8] = {};
    for (int i = 0; i < 8; i++)
    {
        if (g_rtvCache[i].tex == tex && g_rtvCache[i].rtv) return g_rtvCache[i].rtv;
        if (!g_rtvCache[i].rtv && slot < 0) slot = i;
    }
    if (slot < 0)
    {
        slot = 0;
        for (int i = 1; i < 8; i++) if (stamps[i] < stamps[slot]) slot = i;
        if (g_rtvCache[slot].rtv) { g_rtvCache[slot].rtv->Release(); g_rtvCache[slot].rtv = nullptr; }
        g_rtvCache[slot].tex = nullptr;
    }
    ID3D11RenderTargetView* rtv = nullptr;
    if (FAILED(g_dev->CreateRenderTargetView(tex, nullptr, &rtv)) || !rtv) return nullptr;
    g_rtvCache[slot].tex = tex;
    g_rtvCache[slot].rtv = rtv;
    static ULONGLONG tick = 0;
    stamps[slot] = ++tick;
    return rtv;
}
static void release_pipe_all()
{
    g_pipe.source.release(); g_pipe.down.release(); g_pipe.mid.release();
    g_pipe.bg.release(); g_pipe.zero.release();
    g_pipe.shA.release(); g_pipe.shB.release(); g_pipe.inA.release(); g_pipe.inB.release();
    g_pipe.shW = g_pipe.shH = 0;
    g_pipe.lumTex.release();
    if (g_pipe.lumStage) { g_pipe.lumStage->Release(); g_pipe.lumStage = nullptr; }
    g_pipe.lumPending = false;
    if (g_pipe.ovSrv) { g_pipe.ovSrv->Release(); g_pipe.ovSrv = nullptr; }
    if (g_pipe.ovTex) { g_pipe.ovTex->Release(); g_pipe.ovTex = nullptr; }
    g_pipe.ovW = g_pipe.ovH = 0; g_pipe.ovVer = 0; g_pipe.ovValid = false;
    if (g_pipe.frameRtv) { g_pipe.frameRtv->Release(); g_pipe.frameRtv = nullptr; }
    if (g_pipe.clean) { g_pipe.clean->Release(); g_pipe.clean = nullptr; }
    if (g_pipe.out) { g_pipe.out->Release(); g_pipe.out = nullptr; }
    if (g_pipe.vs) { g_pipe.vs->Release(); g_pipe.vs = nullptr; }
    if (g_pipe.psDown) { g_pipe.psDown->Release(); g_pipe.psDown = nullptr; }
    if (g_pipe.psBlur) { g_pipe.psBlur->Release(); g_pipe.psBlur = nullptr; }
    if (g_pipe.psBlur9) { g_pipe.psBlur9->Release(); g_pipe.psBlur9 = nullptr; }
    if (g_pipe.psShadow) { g_pipe.psShadow->Release(); g_pipe.psShadow = nullptr; }
    if (g_pipe.psInner) { g_pipe.psInner->Release(); g_pipe.psInner = nullptr; }
    if (g_pipe.psOverlay) { g_pipe.psOverlay->Release(); g_pipe.psOverlay = nullptr; }
    if (g_pipe.psComp) { g_pipe.psComp->Release(); g_pipe.psComp = nullptr; }
    if (g_pipe.cb) { g_pipe.cb->Release(); g_pipe.cb = nullptr; }
    if (g_pipe.smp) { g_pipe.smp->Release(); g_pipe.smp = nullptr; }
    if (g_pipe.rs) { g_pipe.rs->Release(); g_pipe.rs = nullptr; }
    if (g_pipe.bsPremul) { g_pipe.bsPremul->Release(); g_pipe.bsPremul = nullptr; }
    for (int i = 0; i < 8; i++) {
        if (g_rtvCache[i].rtv) { g_rtvCache[i].rtv->Release(); g_rtvCache[i].rtv = nullptr; }
        g_rtvCache[i].tex = nullptr;
    }
    g_pipe.ready = false; g_pipe.W = g_pipe.H = 0;
}

static bool ensure_clean_tex(ID3D11Device* dev, UINT W, UINT H)
{
    if (g_rtTex && g_rtDesc.Width == W && g_rtDesc.Height == H) return true;
    if (g_rtTex) { g_rtTex->Release(); g_rtTex = nullptr; }
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = W; d.Height = H;
    d.MipLevels = 1; d.ArraySize = 1;
    d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    d.SampleDesc.Count = 1; d.SampleDesc.Quality = 0;
    d.Usage = D3D11_USAGE_DEFAULT;
    d.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    d.CPUAccessFlags = 0; d.MiscFlags = 0;
    if (FAILED(dev->CreateTexture2D(&d, nullptr, &g_rtTex)) || !g_rtTex) return false;
    g_rtDesc = d;
    return true;
}

static bool glass_pipe_ensure()
{
    const UINT W = g_rtDesc.Width, H = g_rtDesc.Height;
    if (!g_dev || W < 16 || H < 16) return false;
    if (g_pipe.ready && g_pipe.W == W && g_pipe.H == H)
    {
        if (!g_pipe.out || !g_pipe.source.tex)
        {
            D3D11_TEXTURE2D_DESC sd = {};
            sd.Width = W; sd.Height = H; sd.MipLevels = 1; sd.ArraySize = 1;
            sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM; sd.SampleDesc.Count = 1;
            sd.Usage = D3D11_USAGE_DEFAULT;
            sd.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            if (!g_pipe.out && FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.out))) return false;
            if (!g_pipe.source.tex)
            {
                if (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.source.tex)) || !g_pipe.source.tex) return false;
                if (FAILED(g_dev->CreateShaderResourceView(g_pipe.source.tex, nullptr, &g_pipe.source.srv))) return false;
            }
        }
        return true;
    }

    // Size changed or first init: release size-dependent intermediates cleanly.
    g_pipe.source.release(); g_pipe.down.release(); g_pipe.mid.release();
    g_pipe.bg.release(); g_pipe.zero.release();
    g_pipe.shA.release(); g_pipe.shB.release(); g_pipe.inA.release(); g_pipe.inB.release();
    g_pipe.shW = g_pipe.shH = 0;
    g_pipe.lumTex.release();
    if (g_pipe.lumStage) { g_pipe.lumStage->Release(); g_pipe.lumStage = nullptr; }
    g_pipe.lumPending = false;
    if (g_pipe.clean) { g_pipe.clean->Release(); g_pipe.clean = nullptr; }
    if (g_pipe.out) { g_pipe.out->Release(); g_pipe.out = nullptr; }
    g_pipe.ready = false;

    const char* src = g_glassHlslSource;
    if (!g_pipe.vs)
    {
        ID3DBlob* vsb = compile_entry(src, "VSMain", "vs_5_0");
        ID3DBlob* dnb = compile_entry(src, "PSDown", "ps_5_0");
        ID3DBlob* blb = compile_entry(src, "PSBlurDense", "ps_5_0");
        ID3DBlob* b9b = compile_entry(src, "PSBlur", "ps_5_0");
        ID3DBlob* shb = compile_entry(src, "PSShadow", "ps_5_0");
        ID3DBlob* inb = compile_entry(src, "PSInner", "ps_5_0");
        ID3DBlob* cpb = compile_entry(src, "PSComposite", "ps_5_0");
        ID3DBlob* ovb = compile_entry(src, "PSOverlay", "ps_5_0");
        if (vsb) { g_dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), nullptr, &g_pipe.vs); vsb->Release(); }
        if (dnb) { g_dev->CreatePixelShader(dnb->GetBufferPointer(), dnb->GetBufferSize(), nullptr, &g_pipe.psDown); dnb->Release(); }
        if (blb) { g_dev->CreatePixelShader(blb->GetBufferPointer(), blb->GetBufferSize(), nullptr, &g_pipe.psBlur); blb->Release(); }
        if (b9b) { g_dev->CreatePixelShader(b9b->GetBufferPointer(), b9b->GetBufferSize(), nullptr, &g_pipe.psBlur9); b9b->Release(); }
        if (shb) { g_dev->CreatePixelShader(shb->GetBufferPointer(), shb->GetBufferSize(), nullptr, &g_pipe.psShadow); shb->Release(); }
        if (inb) { g_dev->CreatePixelShader(inb->GetBufferPointer(), inb->GetBufferSize(), nullptr, &g_pipe.psInner); inb->Release(); }
        if (cpb) { g_dev->CreatePixelShader(cpb->GetBufferPointer(), cpb->GetBufferSize(), nullptr, &g_pipe.psComp); cpb->Release(); }
        if (ovb) { g_dev->CreatePixelShader(ovb->GetBufferPointer(), ovb->GetBufferSize(), nullptr, &g_pipe.psOverlay); ovb->Release(); }
        if (!g_pipe.vs || !g_pipe.psDown || !g_pipe.psBlur || !g_pipe.psBlur9 ||
            !g_pipe.psShadow || !g_pipe.psInner || !g_pipe.psComp) return false;

        D3D11_BUFFER_DESC cbd = {};
        cbd.ByteWidth = sizeof(GlassCb); cbd.Usage = D3D11_USAGE_DYNAMIC;
        cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER; cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (FAILED(g_dev->CreateBuffer(&cbd, nullptr, &g_pipe.cb))) return false;

        D3D11_SAMPLER_DESC smpDesc = {};
        smpDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        smpDesc.AddressU = smpDesc.AddressV = smpDesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        smpDesc.MaxLOD = D3D11_FLOAT32_MAX;
        if (FAILED(g_dev->CreateSamplerState(&smpDesc, &g_pipe.smp))) return false;

        D3D11_RASTERIZER_DESC rd = {};
        rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE;
        rd.ScissorEnable = TRUE; rd.DepthClipEnable = TRUE;
        if (FAILED(g_dev->CreateRasterizerState(&rd, &g_pipe.rs))) return false;

        D3D11_BLEND_DESC bd = {};
        bd.RenderTarget[0].BlendEnable = TRUE;
        bd.RenderTarget[0].SrcBlend = D3D11_BLEND_ONE;
        bd.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
        bd.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD;
        bd.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
        bd.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
        bd.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
        bd.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
        if (FAILED(g_dev->CreateBlendState(&bd, &g_pipe.bsPremul))) return false;
    }

    D3D11_TEXTURE2D_DESC sd = {};
    sd.Width = W; sd.Height = H; sd.MipLevels = 1; sd.ArraySize = 1;
    sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM; sd.SampleDesc.Count = 1;
    sd.Usage = D3D11_USAGE_DEFAULT;
    sd.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    if (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.source.tex)) || !g_pipe.source.tex) return false;
    if (FAILED(g_dev->CreateShaderResourceView(g_pipe.source.tex, nullptr, &g_pipe.source.srv))) return false;
    if (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.out)) || !g_pipe.out) return false;

    const UINT hw = W / 2 ? W / 2 : 1, hh = H / 2 ? H / 2 : 1;
    if (!make_target(g_dev, hw, hh, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.down) ||
        !make_target(g_dev, hw, hh, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.mid) ||
        !make_target(g_dev, hw, hh, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.bg) ||
        !make_target(g_dev, 1, 1, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.zero) ||
        !make_target(g_dev, 5, 5, DXGI_FORMAT_B8G8R8A8_UNORM, false, &g_pipe.lumTex))
        return false;
    {
        D3D11_TEXTURE2D_DESC ld = {};
        ld.Width = 5; ld.Height = 5; ld.MipLevels = 1; ld.ArraySize = 1;
        ld.Format = DXGI_FORMAT_B8G8R8A8_UNORM; ld.SampleDesc.Count = 1;
        ld.Usage = D3D11_USAGE_STAGING; ld.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(g_dev->CreateTexture2D(&ld, nullptr, &g_pipe.lumStage)) || !g_pipe.lumStage) return false;
        g_pipe.lumPending = false; g_pipe.lastLumMs = 0;
    }
    g_pipe.W = W; g_pipe.H = H;
    g_pipe.ready = true;
    logf("玻璃管线：D2D 干净管线就绪 %ux%u", W, H);
    return true;
}

/// 按单条带半分辨率尺寸准备投影/内阴影离屏纹理；尺寸不变时复用。
static bool glass_ensure_shadow_targets(UINT w, UINT h)
{
    if (w < 1) w = 1;
    if (h < 1) h = 1;
    if (g_pipe.shA.tex && g_pipe.shW == w && g_pipe.shH == h) return true;
    g_pipe.shA.release(); g_pipe.shB.release(); g_pipe.inA.release(); g_pipe.inB.release();
    g_pipe.shW = g_pipe.shH = 0;
    if (!make_target(g_dev, w, h, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.shA) ||
        !make_target(g_dev, w, h, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.shB) ||
        !make_target(g_dev, w, h, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.inA) ||
        !make_target(g_dev, w, h, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.inB))
    {
        g_pipe.shA.release(); g_pipe.shB.release(); g_pipe.inA.release(); g_pipe.inB.release();
        return false;
    }
    g_pipe.shW = w;
    g_pipe.shH = h;
    return true;
}
#define GLASS_READER_NAME L"Local\\ClassIsland.LiquidGlass.DwmReader"

static void glass_reader_tick()
{
    static HANDLE map = nullptr;
    static ULONG* view = nullptr;

    if (!view)
    {
        map = CreateFileMappingW(nullptr, nullptr, PAGE_READWRITE, 0, 4, GLASS_READER_NAME);
        if (!map) return;
        view = (ULONG*)MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, 4);
        if (!view) return;
    }

    InterlockedIncrement(view);
}
static bool glass_pipe_frame(ID3D11Texture2D* blurSrc = nullptr)
{
    if (!on_ctx_thread()) return false;
    if (!g_ctx || !g_rtTex || !g_dev) return false;
    if (!glass_pipe_ensure()) return false;
    // 玻璃只在载荷私有输出纹理 g_pipe.out 上合成，绝不写 DWM 渲染目标 g_rtTex。
    // 这样 g_rtTex / source.tex 永远采自不含玻璃的干净桌面，从结构上消除自采反馈。
    ID3D11RenderTargetView* pipeDstRtv = glass_rtv_for_tex(g_pipe.out);
    if (!pipeDstRtv || !g_pipe.out) return false;

    if (!glass_read_params() && !g_paramsValid) glass_default_params();

    const UINT W = g_rtDesc.Width, H = g_rtDesc.Height;

    if (!g_paramsValid || g_params.Active == 0 || g_params.BandCount == 0)
    {
        g_pipe.cleanValid = false;
        g_pipe.probeValid = false;
        g_pipe.lastUsed = 0;
        return false;
    }

    LONG minX = LONG_MAX, minY = LONG_MAX, maxX = LONG_MIN, maxY = LONG_MIN;
    UINT used = 0;
    LONG bx[8] = {}, by[8] = {}, bw[8] = {}, bh[8] = {};
    float brad[8] = {}, bop[8] = {};
    for (UINT i = 0; i < g_params.BandCount && i < 8; i++)
    {
        const LONG ox = g_params.Bands[i].X - g_params.ScreenX;
        const LONG oy = g_params.Bands[i].Y - g_params.ScreenY;
        const LONG ow = g_params.Bands[i].W;
        const LONG oh = g_params.Bands[i].H;
        if (ow <= 0 || oh <= 0) continue;
        if (ox < 0 || oy < 0 || ox + ow > (LONG)W || oy + oh > (LONG)H) continue;
        bx[used] = ox;
        by[used] = oy;
        bw[used] = ow;
        bh[used] = oh;
        brad[used] = g_params.Bands[i].Radius;
        bop[used] = g_params.Bands[i].Opacity > 0.f ? g_params.Bands[i].Opacity : 1.f;
        if (ox < minX) minX = ox;
        if (oy < minY) minY = oy;
        if (ox + ow > maxX) maxX = ox + ow;
        if (oy + oh > maxY) maxY = oy + oh;
        used++;
    }
    if (used == 0) { g_pipe.lastUsed = 0; return false; }

    static bool bandsLogged = false;
    if (!bandsLogged)
    {
        bandsLogged = true;
        for (UINT i = 0; i < used; i++)
            logf("玻璃管线：条带 %u = %ld,%ld %ldx%ld 半径=%.0f 透明度=%.2f",
                 i, bx[i], by[i], bw[i], bh[i], brad[i], bop[i]);
    }

    const LONG cw = maxX - minX, ch = maxY - minY;

    g_pipe.lastUsed = used > 8 ? 8 : used;
    for (UINT i = 0; i < g_pipe.lastUsed; i++)
    {
        g_pipe.lastX[i] = bx[i];
        g_pipe.lastY[i] = by[i];
        g_pipe.lastW[i] = bw[i];
        g_pipe.lastH[i] = bh[i];
    }
    g_pipe.cleanValid = false;
    g_pipe.probeValid = false;

    STAGE("pipe-src-copy");
    if (blurSrc && blurSrc != g_pipe.out)
    {
        D3D11_BOX sb = {};
        sb.left = 0; sb.top = 0; sb.front = 0;
        sb.right = (UINT)W; sb.bottom = (UINT)H; sb.back = 1;
        g_ctx->CopySubresourceRegion(g_pipe.source.tex, 0, 0, 0, 0, blurSrc, 0, &sb);
    }
    else
    {
        g_ctx->CopyResource(g_pipe.source.tex, g_rtTex);
    }
    // g_pipe.out 先铺干净背景作底，后续玻璃合成与前景叠加都画在它自己的 RTV 上。
    g_ctx->CopyResource(g_pipe.out, g_pipe.source.tex);

    ImState saved;
    save_state(g_ctx, &saved);
    g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);

    auto upload = [&](const GlassCb& data)
    {
        D3D11_MAPPED_SUBRESOURCE m = {};
        if (SUCCEEDED(g_ctx->Map(g_pipe.cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m)))
        {
            memcpy(m.pData, &data, sizeof(data));
            g_ctx->Unmap(g_pipe.cb, 0);
        }
    };

    auto bindCommon = [&]()
    {
        g_ctx->IASetInputLayout(nullptr);
        g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        g_ctx->VSSetShader(g_pipe.vs, nullptr, 0);
        ID3D11Buffer* cbs[1] = {g_pipe.cb};
        g_ctx->PSSetConstantBuffers(0, 1, cbs);
        ID3D11SamplerState* samplers[1] = {g_pipe.smp};
        g_ctx->PSSetSamplers(0, 1, samplers);
        g_ctx->RSSetState(g_pipe.rs);
        g_ctx->Draw(3, 0);
    };

    const float blurSigmaTex = g_params.BlurRadius * 0.5f;
    float blurTapsF = (float)(int)ceil(3.0 * blurSigmaTex / 1.3);
    if (blurTapsF < 3.f) blurTapsF = 3.f;
    if (blurTapsF > 40.f) blurTapsF = 40.f;
    const float blurStepTexF = (float)(3.0 * blurSigmaTex / blurTapsF);
    const UINT hw = W / 2 ? W / 2 : 1;
    const UINT hh = H / 2 ? H / 2 : 1;
    const float stepX = blurStepTexF / (float)hw;
    const float stepY = blurStepTexF / (float)hh;

    GlassCb c = {};
    c.SX = (float)W;
    c.SY = (float)H;
    c.RefractionHeight = g_params.RefractionHeight > 1.f ? g_params.RefractionHeight : 1.f;
    c.RefractionAmount = g_params.RefractionAmount;
    c.BlurRadius = g_params.BlurRadius;
    c.Saturation = g_params.Saturation;
    c.Brightness = g_params.Brightness;
    c.Contrast = g_params.Contrast;
    c.Opacity = g_params.SurfaceOpacity;
    c.HighlightOpacity = g_params.HighlightOpacity;
    c.InnerShadowOpacity = g_params.InnerShadowOpacity;
    c.Chromatic = (float)g_params.Chromatic;
    c.DepthEffect = (float)g_params.DepthEffect;
    c.StrokeWidth = g_params.StrokeWidth > 1.f ? g_params.StrokeWidth : 1.f;
    c.StrokeBlur = g_params.StrokeBlur;
    c.HighlightStyle = (float)g_params.HighlightStyle;
    c.RefractionPad = g_params.BlurRadius > 0.1f ? (float)ceil(g_params.BlurRadius * 3.0) : 0.f;
    c.Pad1 = 0.f;
    c.Pad2 = 0.f;
    c.ShadowOy = g_params.ShadowRadius > 0.f ? g_params.ShadowRadius / 6.f : 0.f;
    c.ShadowAlpha = 0.1f;
    c.InnerSigma = g_params.ShadowRadius > 1.f ? g_params.ShadowRadius : 1.f;
    c.PointerOn = 0.f;
    c.BandO0[0] = bop[0]; c.BandO0[1] = bop[1]; c.BandO0[2] = bop[2]; c.BandO0[3] = bop[3];
    c.BandO1[0] = bop[4]; c.BandO1[1] = bop[5]; c.BandO1[2] = bop[6]; c.BandO1[3] = bop[7];

    // 与宿主 DComp 路径的 [DComp] 参数 行逐项对照，用于定位两条路径的材质差异。
    static bool cbLogged = false;
    if (!cbLogged)
    {
        cbLogged = true;
        logf("玻璃管线：材质 半径=%.1f 折射高=%.1f 折射量=%.1f 模糊=%.1f 饱和=%.2f 亮度=%.2f 对比=%.2f "
             "surface=%.2f 边光=%.2f 内阴影=%.2f 色散=%.0f 深度=%.0f 描边=%.1f 描边模糊=%.1f 高光式=%.0f 折射余量=%.1f",
             brad[0], c.RefractionHeight, c.RefractionAmount, c.BlurRadius, c.Saturation, c.Brightness,
             c.Contrast, c.Opacity, c.HighlightOpacity, c.InnerShadowOpacity, c.Chromatic, c.DepthEffect,
             c.StrokeWidth, c.StrokeBlur, c.HighlightStyle, c.RefractionPad);
    }

    D3D11_VIEWPORT vp = {};
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width = (float)hw;
    vp.Height = (float)hh;
    vp.MinDepth = 0.f;
    vp.MaxDepth = 1.f;
    D3D11_RECT sc = {};
    sc.left = 0;
    sc.top = 0;
    sc.right = (LONG)hw;
    sc.bottom = (LONG)hh;

    // 第一趟：整屏降采样 + 色控。
    GlassCb cbDown = c;
    cbDown.BX = (float)W;
    cbDown.BY = (float)H;
    cbDown.OX = 0.f;
    cbDown.OY = 0.f;
    cbDown.FullRes = 0.f;
    upload(cbDown);

    ID3D11RenderTargetView* rtDown[1] = {g_pipe.down.rtv};
    g_ctx->OMSetRenderTargets(1, rtDown, nullptr);
    g_ctx->RSSetViewports(1, &vp);
    g_ctx->RSSetScissorRects(1, &sc);
    ID3D11ShaderResourceView* srvSrc[1] = {g_pipe.source.srv};
    g_ctx->PSSetShaderResources(0, 1, srvSrc);
    g_ctx->PSSetShader(g_pipe.psDown, nullptr, 0);
    bindCommon();

    // 第二、三趟：分离方向的稠密高斯。
    auto blurPass = [&](GlassTarget* from, GlassTarget* to, float dx, float dy)
    {
        GlassCb cbBlur = cbDown;
        cbBlur.BDX = dx;
        cbBlur.BDY = dy;
        cbBlur.BlurTaps = blurTapsF;
        cbBlur.BlurStepTex = blurStepTexF;
        cbBlur.BlurSigmaTex = blurSigmaTex;
        upload(cbBlur);

        ID3D11RenderTargetView* rtTo[1] = {to->rtv};
        g_ctx->OMSetRenderTargets(1, rtTo, nullptr);
        g_ctx->RSSetViewports(1, &vp);
        g_ctx->RSSetScissorRects(1, &sc);
        ID3D11ShaderResourceView* srvFrom[1] = {from->srv};
        g_ctx->PSSetShaderResources(0, 1, srvFrom);
        g_ctx->PSSetShader(g_pipe.psBlur, nullptr, 0);
        bindCommon();
    };
    STAGE("pipe-blur");
    blurPass(&g_pipe.down, &g_pipe.mid, stepX, 0.f);
    blurPass(&g_pipe.mid, &g_pipe.bg, 0.f, stepY);
    STAGE("pipe-lum");

    // 背景亮度回传：与 DComp 路径 SampleLuminance 同法，取玻璃带并集中心 70% 区域，
    // 用 PSDown 压到 5×5 后读回求 Rec.709 亮度，写入参数文件头供宿主做文字反色与自适应材质。
    // 关键：DO_NOT_WAIT 的 Map 只能在后续帧读取（DComp 也是「上一帧发起采样、下一帧回读」）；
    // 同一帧内刚 CopyResource 就 Map 会永远返回失败，导致亮度一直回传不出去。
    {
        if (g_pipe.lumPending && g_pipe.lumStage)
        {
            D3D11_MAPPED_SUBRESOURCE m = {};
            // 前一帧的拷贝距今已有整个帧间隔，GPU 基本已完成；此处用阻塞读确保首帧采样一定回读成功
            // （DO_NOT_WAIT 在 DWM 的上下文中实测连续失败，亮度永远回传不出去）。
            const HRESULT mhr = g_ctx->Map(g_pipe.lumStage, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m);
            if (FAILED(mhr))
            {
                static int lumFailLogged = 0;
                if (lumFailLogged < 3) { lumFailLogged++; logf("玻璃管线：亮度回读失败 hr=0x%08lX", (unsigned long)mhr); }
            }
            if (SUCCEEDED(mhr))
            {
                double sum = 0.0;
                for (UINT y = 0; y < 5; y++)
                {
                    const unsigned char* row = (const unsigned char*)m.pData + y * m.RowPitch;
                    for (UINT x = 0; x < 5; x++)
                    {
                        const double b = row[x * 4 + 0] / 255.0;
                        const double gg = row[x * 4 + 1] / 255.0;
                        const double r = row[x * 4 + 2] / 255.0;
                        sum += 0.2126 * r + 0.7152 * gg + 0.0722 * b;
                    }
                }
                g_ctx->Unmap(g_pipe.lumStage, 0);
                g_pipe.lumPending = false;
                glass_write_luminance((float)(sum / 25.0));
            }
        }
        const LONG nowMs = GetTickCount();
        if (!g_pipe.lumPending && nowMs - g_pipe.lastLumMs >= 70 && W > 4 && H > 4 &&
            g_pipe.lumTex.tex && g_pipe.lumStage)
        {
            g_pipe.lastLumMs = nowMs;
            static int lumSampleLogged = 0;
            if (lumSampleLogged < 2) { lumSampleLogged++; logf("玻璃管线：亮度采样发起 %ld,%ld", (long)minX, (long)minY); }
            const LONG focusW = maxX - minX, focusH = maxY - minY;
            LONG fw = (LONG)(focusW * 0.7f + 0.5f); if (fw < 2) fw = 2;
            LONG fh = (LONG)(focusH * 0.7f + 0.5f); if (fh < 2) fh = 2;
            LONG sx = minX + (focusW - fw) / 2;
            LONG sy = minY + (focusH - fh) / 2;
            if (sx < 0) sx = 0;
            if (sy < 0) sy = 0;
            if (sx + fw > (LONG)W) fw = (LONG)W - sx;
            if (sy + fh > (LONG)H) fh = (LONG)H - sy;
            if (fw >= 2 && fh >= 2)
            {
                GlassCb cbL = cbDown;
                cbL.BX = (float)fw; cbL.BY = (float)fh;
                cbL.OX = (float)sx; cbL.OY = (float)sy;
                cbL.BandCount = 0.f;
                upload(cbL);
                D3D11_VIEWPORT vpL = {};
                vpL.Width = 5.f; vpL.Height = 5.f; vpL.MaxDepth = 1.f;
                D3D11_RECT scL = {};
                scL.right = 5; scL.bottom = 5;
                ID3D11RenderTargetView* rtL[1] = {g_pipe.lumTex.rtv};
                g_ctx->OMSetRenderTargets(1, rtL, nullptr);
                g_ctx->RSSetViewports(1, &vpL);
                g_ctx->RSSetScissorRects(1, &scL);
                g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);
                ID3D11ShaderResourceView* sL[1] = {g_pipe.source.srv};
                g_ctx->PSSetShaderResources(0, 1, sL);
                g_ctx->PSSetShader(g_pipe.psDown, nullptr, 0);
                bindCommon();
                g_ctx->CopyResource(g_pipe.lumStage, g_pipe.lumTex.tex);
                g_pipe.lumPending = true;
            }
        }
    }

    STAGE("pipe-comp");
    // 第四趟：逐条带各自合成。并集画布会把两行之间的空隙也一并铺上玻璃，
    // 与插件 DComp 路径「一行一块」的行为不一致；这里把每个条带各自当作画布，
    // 模糊结果（bg）已整屏算好，可被所有条带复用，成本不随条带数增长。
    for (UINT i = 0; i < used; i++)
    {
        GlassCb cbComp = c;
        cbComp.BX = (float)bw[i];
        cbComp.BY = (float)bh[i];
        cbComp.OX = (float)bx[i];
        cbComp.OY = (float)by[i];
        // TexExtent 与本带画布一致：PSComposite 以 i.uv*WinSize/TexExtent 采样投影与内阴影纹理，
        // 若沿用整屏尺寸就会只采到阴影纹理左上角的一小块。
        cbComp.TX = (float)bw[i];
        cbComp.TY = (float)bh[i];
        cbComp.FullRes = 1.f;
        cbComp.ApplyColor = 0.f;
        cbComp.BandCount = 1.f;
        cbComp.Band0[0] = 0.f;
        cbComp.Band0[1] = 0.f;
        cbComp.Band0[2] = (float)bw[i];
        cbComp.Band0[3] = (float)bh[i];
        cbComp.BR0 = brad[i];
        cbComp.BandO0[0] = bop[i];
        upload(cbComp);

        // 投影与内阴影：与 DComp 路径同源。离屏遮罩按本带局部坐标在半分辨率生成，
        // 随后各做两趟 9 抽头分离高斯；步长与 DComp 相同：
        // max(1, ShadowRadius)/2.39 再除以屏幕尺寸（阴影纹理以 uv 步进采样）。
        const UINT hwB = bw[i] / 2 ? bw[i] / 2 : 1;
        const UINT hhB = bh[i] / 2 ? bh[i] / 2 : 1;
        const bool haveShadow = glass_ensure_shadow_targets(hwB, hhB);
        if (haveShadow)
        {
            D3D11_VIEWPORT vpH = {};
            vpH.TopLeftX = 0.f; vpH.TopLeftY = 0.f;
            vpH.Width = (float)hwB; vpH.Height = (float)hhB;
            vpH.MinDepth = 0.f; vpH.MaxDepth = 1.f;
            D3D11_RECT scH = {};
            scH.left = 0; scH.top = 0; scH.right = (LONG)hwB; scH.bottom = (LONG)hhB;

            GlassCb cbMask = cbComp;
            cbMask.BDX = 0.f; cbMask.BDY = 0.f;
            upload(cbMask);

            auto maskPass = [&](ID3D11PixelShader* ps, GlassTarget* dst)
            {
                ID3D11RenderTargetView* rt[1] = {dst->rtv};
                g_ctx->OMSetRenderTargets(1, rt, nullptr);
                g_ctx->RSSetViewports(1, &vpH);
                g_ctx->RSSetScissorRects(1, &scH);
                g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);
                ID3D11ShaderResourceView* none[3] = {nullptr, nullptr, nullptr};
                g_ctx->PSSetShaderResources(0, 3, none);
                g_ctx->PSSetShader(ps, nullptr, 0);
                bindCommon();
            };
            maskPass(g_pipe.psShadow, &g_pipe.shA);
            maskPass(g_pipe.psInner, &g_pipe.inA);

            const float shRadius = g_params.ShadowRadius > 1.f ? g_params.ShadowRadius : 1.f;
            const float shStepX = shRadius / 2.39f / (float)W;
            const float shStepY = shRadius / 2.39f / (float)H;
            auto blur9 = [&](GlassTarget* from, GlassTarget* to, float dx, float dy)
            {
                GlassCb cb = cbComp;
                cb.BDX = dx; cb.BDY = dy;
                upload(cb);
                ID3D11RenderTargetView* rt[1] = {to->rtv};
                g_ctx->OMSetRenderTargets(1, rt, nullptr);
                g_ctx->RSSetViewports(1, &vpH);
                g_ctx->RSSetScissorRects(1, &scH);
                ID3D11ShaderResourceView* srv[1] = {from->srv};
                g_ctx->PSSetShaderResources(0, 1, srv);
                g_ctx->PSSetShader(g_pipe.psBlur9, nullptr, 0);
                bindCommon();
            };
            blur9(&g_pipe.shA, &g_pipe.shB, shStepX, 0.f);
            blur9(&g_pipe.shB, &g_pipe.shA, 0.f, shStepY);
            blur9(&g_pipe.inA, &g_pipe.inB, shStepX, 0.f);
            blur9(&g_pipe.inB, &g_pipe.inA, 0.f, shStepY);
        }

        D3D11_VIEWPORT vpBand = {};
        vpBand.TopLeftX = (float)bx[i];
        vpBand.TopLeftY = (float)by[i];
        vpBand.Width = (float)bw[i];
        vpBand.Height = (float)bh[i];
        vpBand.MinDepth = 0.f;
        vpBand.MaxDepth = 1.f;
        D3D11_RECT scBand = {};
        scBand.left = bx[i];
        scBand.top = by[i];
        scBand.right = bx[i] + bw[i];
        scBand.bottom = by[i] + bh[i];

        ID3D11RenderTargetView* rtFrame[1] = {pipeDstRtv};
        g_ctx->OMSetRenderTargets(1, rtFrame, nullptr);
        g_ctx->RSSetViewports(1, &vpBand);
        g_ctx->RSSetScissorRects(1, &scBand);
        ID3D11ShaderResourceView* srvs[3] = {g_pipe.bg.srv,
            haveShadow ? g_pipe.shA.srv : g_pipe.zero.srv,
            haveShadow ? g_pipe.inA.srv : g_pipe.zero.srv};
        g_ctx->PSSetShaderResources(0, 3, srvs);
        g_ctx->PSSetShader(g_pipe.psComp, nullptr, 0);
        // 关键：玻璃必须以预乘 Alpha 覆盖到已有桌面像素上。若关掉混合直接写，
        // 条带边缘（覆盖率≈0）会把桌面覆盖成黑，同时半透明区域被压暗。
        const float bf[4] = {1.f, 1.f, 1.f, 1.f};
        g_ctx->OMSetBlendState(g_pipe.bsPremul, bf, 0xFFFFFFFF);
        bindCommon();
    }
    g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);

    // 前景图层：宿主把自身可见内容（文字、图标）渲染为直通 alpha→预乘 BGRA 位图写入文件，
    // 这里按版本号增量读入并上传纹理，再按条带裁剪以预乘 alpha 叠回玻璃之上。
    // 玻璃由本载荷在整帧合成之后作画，若不叠回前景，主界面文字会被玻璃采样并磨砂。
    {
        static HANDLE ovFile = INVALID_HANDLE_VALUE;
        if (ovFile == INVALID_HANDLE_VALUE)
        {
            ovFile = CreateFileA("C:\\Windows\\Temp\\ClassIsland.LiquidGlass.dwmoverlay.bin",
                GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (ovFile == INVALID_HANDLE_VALUE)
            {
                static bool ovLogged = false;
                if (!ovLogged) { ovLogged = true; logf("玻璃管线：前景图层文件尚未建立"); }
            }
        }
        if (ovFile != INVALID_HANDLE_VALUE && g_pipe.psOverlay)
        {
            unsigned char hdr[32];
            DWORD got = 0;
            SetFilePointer(ovFile, 0, nullptr, FILE_BEGIN);
            if (ReadFile(ovFile, hdr, 32, &got, nullptr) && got == 32 && *(const unsigned int*)hdr == 0x314F564Cu)
            {
                const UINT ver = *(const unsigned int*)(hdr + 4);
                const int ow = *(const int*)(hdr + 8);
                const int oh = *(const int*)(hdr + 12);
                const int oox = *(const int*)(hdr + 16);
                const int ooy = *(const int*)(hdr + 20);
                // 宿主用 seqlock 写这份文件：版本号为奇数表示「正在写数据」，此时内容不完整，本帧跳过（沿用上一版掩膜）。
                if ((ver & 1u) == 0 && ow > 0 && oh > 0 && ow <= 8192 && oh <= 8192)
                {
                    if (ver != g_pipe.ovVer || g_pipe.ovW != (UINT)ow || g_pipe.ovH != (UINT)oh)
                    {
                        const DWORD bytes = (DWORD)ow * (DWORD)oh * 4u;
                        g_pipe.ovBuf.resize(bytes);
                        DWORD rd = 0;
                        SetFilePointer(ovFile, 32, nullptr, FILE_BEGIN);
                        const bool dataOk = ReadFile(ovFile, g_pipe.ovBuf.data(), bytes, &rd, nullptr) && rd == bytes;
                        // 读完数据回读一次文件头：版本变了说明这帧正好撞上宿主写下一版（位图会一半新一半旧），
                        // 丢弃本次不上传，等下一帧拿到稳定版本再换（旧纹理继续用，不会出现撕裂的半新字形）。
                        bool stillSame = false;
                        if (dataOk)
                        {
                            unsigned char hdr2[32];
                            DWORD got2 = 0;
                            SetFilePointer(ovFile, 0, nullptr, FILE_BEGIN);
                            stillSame = ReadFile(ovFile, hdr2, 32, &got2, nullptr) && got2 == 32 &&
                                        *(const unsigned int*)hdr2 == 0x314F564Cu &&
                                        *(const unsigned int*)(hdr2 + 4) == ver;
                        }
                        static LONG ovTorn = 0;
                        if (!stillSame && InterlockedIncrement(&ovTorn) <= 6)
                        {
                            logf("前景图层读取撞上宿主写入（撕裂风险），丢弃本帧位图等待下一版：版本=%u 读数=%u", ver, (unsigned)rd);
                        }
                        if (stillSame)
                        {
                            if (!g_pipe.ovTex || g_pipe.ovW != (UINT)ow || g_pipe.ovH != (UINT)oh)
                            {
                                if (g_pipe.ovSrv) { g_pipe.ovSrv->Release(); g_pipe.ovSrv = nullptr; }
                                if (g_pipe.ovTex) { g_pipe.ovTex->Release(); g_pipe.ovTex = nullptr; }
                                D3D11_TEXTURE2D_DESC td = {};
                                td.Width = (UINT)ow; td.Height = (UINT)oh;
                                td.MipLevels = 1; td.ArraySize = 1;
                                td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                                td.SampleDesc.Count = 1;
                                td.Usage = D3D11_USAGE_DEFAULT;
                                td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                                if (SUCCEEDED(g_dev->CreateTexture2D(&td, nullptr, &g_pipe.ovTex)) && g_pipe.ovTex &&
                                    SUCCEEDED(g_dev->CreateShaderResourceView(g_pipe.ovTex, nullptr, &g_pipe.ovSrv)))
                                {
                                    g_pipe.ovW = (UINT)ow; g_pipe.ovH = (UINT)oh;
                                }
                            }
                            if (g_pipe.ovTex && g_pipe.ovW == (UINT)ow && g_pipe.ovH == (UINT)oh)
                            {
                                g_ctx->UpdateSubresource(g_pipe.ovTex, 0, nullptr, g_pipe.ovBuf.data(), (UINT)ow * 4u, 0);
                                g_pipe.ovOX = oox; g_pipe.ovOY = ooy;
                                g_pipe.ovVer = ver;
                                g_pipe.ovValid = true;
                                static bool ovShown = false;
                                if (!ovShown) { ovShown = true; logf("玻璃管线：前景图层已接上 %dx%d 原点=%d,%d", ow, oh, oox, ooy); }
                                // 诊断：前景图层的 alpha 即「宿主内容遮盖掩膜」。若它全为 0（离屏渲染没有
                                // 画出任何东西），掩膜就不会遮出任何文字，玻璃上只剩被磨砂的字。
                                const unsigned char* pb = g_pipe.ovBuf.data();
                                const size_t np = (size_t)ow * (size_t)oh;
                                unsigned int maxA = 0, nz = 0, hi = 0, maxAOn = 0;
                                int mx = -1, my = -1, sxOn = -1, syOn = -1;
                                for (size_t p = 0; p < np; p++)
                                {
                                    const unsigned int a = pb[p * 4 + 3];
                                    const int px = (int)(p % (size_t)ow), py = (int)(p / (size_t)ow);
                                    if (a > maxA) { maxA = a; mx = px; my = py; }
                                    if (a > maxAOn && px + oox >= 0 && py + ooy >= 0 && px + oox < (int)W && py + ooy < (int)H)
                                    {
                                        maxAOn = a; sxOn = px + oox; syOn = py + ooy;
                                    }
                                    if (a > 8) { nz++; if (a > 128) hi++; }
                                }
                                // 回读校验只取落在渲染目标（屏幕）范围内的峰值点。
                                g_pipe.ovMaxA = maxAOn;
                                g_pipe.ovPX = sxOn;
                                g_pipe.ovPY = syOn;
                                g_pipe.ovFgB = g_pipe.ovFgG = g_pipe.ovFgR = g_pipe.ovFgA = 0;
                                if (sxOn >= oox && syOn >= ooy && sxOn - oox < ow && syOn - ooy < oh)
                                {
                                    const size_t fpi = ((size_t)(syOn - ooy) * (size_t)ow + (size_t)(sxOn - oox)) * 4;
                                    g_pipe.ovFgB = pb[fpi]; g_pipe.ovFgG = pb[fpi + 1];
                                    g_pipe.ovFgR = pb[fpi + 2]; g_pipe.ovFgA = pb[fpi + 3];
                                }
                                static LONG ovStatLogs = 0;
                                const LONG sl = InterlockedIncrement(&ovStatLogs);
                                // 诊断期：每次换版都记一行（带时间戳），用来核对宿主写入时刻与 DWM 组合时刻的先后。
                                if (sl <= 800)
                                {
                                    logf("前景图层数据：%dx%d 版本=%u 最大alpha=%u 非零=%u 高alpha=%u 峰值掩膜点=%d,%d 屏幕点=%d,%d 屏内峰值=%u@%d,%d",
                                         ow, oh, ver, maxA, nz, hi, mx, my, mx + oox, my + ooy, maxAOn, sxOn, syOn);
                                }
                                static bool ovDumped = false;
                                if (!ovDumped)
                                {
                                    ovDumped = true;
                                    const bool okDump = write_alpha_pgm("C:\\Windows\\Temp\\dwm-overlay-alpha.pgm", pb, ow, oh);
                                    logf("前景图层诊断：alpha 掩膜导出 pgm=%d", (int)okDump);
                                }
                            }
                        }
                    }
                }
                if (g_pipe.ovValid && g_pipe.ovSrv)
                {
                    const float bfO[4] = {1.f, 1.f, 1.f, 1.f};
                    for (UINT i = 0; i < used; i++)
                    {
                        GlassCb cbO = c;
                        cbO.BX = (float)bw[i]; cbO.BY = (float)bh[i];
                        cbO.OX = (float)bx[i]; cbO.OY = (float)by[i];
                        cbO.SX = (float)g_pipe.ovW; cbO.SY = (float)g_pipe.ovH;
                        cbO.TX = (float)g_pipe.ovOX; cbO.TY = (float)g_pipe.ovOY;
                        cbO.BandCount = 0.f;
                        // PSOverlay 用 Band0.xy 传整屏尺寸，把前景掩膜覆盖处还原为画前整帧颜色。
                        cbO.Band0[0] = (float)W; cbO.Band0[1] = (float)H;
                        upload(cbO);
                        D3D11_VIEWPORT vpO = {};
                        vpO.TopLeftX = (float)bx[i]; vpO.TopLeftY = (float)by[i];
                        vpO.Width = (float)bw[i]; vpO.Height = (float)bh[i];
                        vpO.MaxDepth = 1.f;
                        D3D11_RECT scO = {};
                        scO.left = bx[i]; scO.top = by[i];
                        scO.right = bx[i] + bw[i]; scO.bottom = by[i] + bh[i];
                        ID3D11RenderTargetView* rtF[1] = {pipeDstRtv};
                        g_ctx->OMSetRenderTargets(1, rtF, nullptr);
                        g_ctx->RSSetViewports(1, &vpO);
                        g_ctx->RSSetScissorRects(1, &scO);
                        ID3D11ShaderResourceView* sO[1] = {g_pipe.ovSrv};
                        g_ctx->PSSetShaderResources(0, 1, sO);
                        ID3D11ShaderResourceView* sBg[1] = {g_pipe.source.srv};
                        g_ctx->PSSetShaderResources(3, 1, sBg);
                        g_ctx->PSSetShader(g_pipe.psOverlay, nullptr, 0);
                        g_ctx->OMSetBlendState(g_pipe.bsPremul, bfO, 0xFFFFFFFF);
                        bindCommon();
                    }
                    g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);

                    // 诊断：取前景位图 alpha 峰值像素回读渲染目标，确认叠加真的把宿主前景颜色盖上去了
                    // （alpha=255 处预乘混合结果就是宿主位图颜色本身，rt 应与 fg 一致）。
                    
            }
        }
    }

    // 被更高层窗口遮住的部分必须保持原样：从备份纹理把这些矩形整块贴回。
    ID3D11RenderTargetView* noneRtv[1] = {nullptr};
    g_ctx->OMSetRenderTargets(1, noneRtv, nullptr);
    ID3D11ShaderResourceView* noSrv[4] = {nullptr, nullptr, nullptr, nullptr};
    g_ctx->PSSetShaderResources(0, 4, noSrv);

    for (UINT i = 0; i < g_params.OccluderCount && i < 16; i++)
    {
        LONG x0 = g_params.Occluders[i][0] - g_params.ScreenX;
        LONG y0 = g_params.Occluders[i][1] - g_params.ScreenY;
        LONG x1 = g_params.Occluders[i][2] - g_params.ScreenX;
        LONG y1 = g_params.Occluders[i][3] - g_params.ScreenY;
        if (x0 < 0) x0 = 0;
        if (y0 < 0) y0 = 0;
        if (x1 > (LONG)W) x1 = (LONG)W;
        if (y1 > (LONG)H) y1 = (LONG)H;
        if (x1 <= x0 || y1 <= y0) continue;

        D3D11_BOX box = {};
        box.left = (UINT)x0;
        box.top = (UINT)y0;
        box.front = 0;
        box.right = (UINT)x1;
        box.bottom = (UINT)y1;
        box.back = 1;
        g_ctx->CopySubresourceRegion(g_pipe.out, 0, (UINT)x0, (UINT)y0, 0, g_pipe.source.tex, 0, &box);
    }

    // g_pipe.out 已是私有玻璃成品帧；绝不写回 g_rtTex。

    

    restore_state(g_ctx, &saved);

    glass_reader_tick();
    glass_tick_file();

    // 每帧只打一条心跳，避免日志把 IO 拖慢；弹簧/尺寸变化期间（≈动画）限频记录每档几何。
    static LONG frameLogged = 0;
    static LONG lastGeomW = -1, lastGeomH = -1, lastGeomLogMs = 0;
    const LONG frame = InterlockedIncrement(&frameLogged);
    const LONG geomNowMs = GetTickCount();
    // 形变期间的几何记录节流降到 8ms：弹簧示例全程只有百余毫秒，40ms 节流会把一半以上的档位吞掉，
    // 无法判断合成器是否逐帧收到了新几何；静止时几何不变不会触发这条日志。
    const bool geomChanged = (cw != lastGeomW || ch != lastGeomH) && (geomNowMs - lastGeomLogMs >= 8);
    if (frame == 1 || frame % 120 == 0 || geomChanged)
    {
        lastGeomW = cw; lastGeomH = ch; lastGeomLogMs = geomNowMs;
        logf("玻璃管线：第 %ld 帧 条带=%u 画布=%ld,%ld %ldx%ld 遮挡=%u",
             (long)frame, used, minX, minY, cw, ch, g_params.OccluderCount);
    }
    return true;
}


/// 按单条带半分辨率尺寸准备投影/内阴影离屏纹理；尺寸不变时复用。
static bool glass_ensure_shadow_targets(UINT w, UINT h)
{
    if (w < 1) w = 1;
    if (h < 1) h = 1;
    if (g_pipe.shA.tex && g_pipe.shW == w && g_pipe.shH == h) return true;
    g_pipe.shA.release(); g_pipe.shB.release(); g_pipe.inA.release(); g_pipe.inB.release();
    g_pipe.shW = g_pipe.shH = 0;
    if (!make_target(g_dev, w, h, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.shA) ||
        !make_target(g_dev, w, h, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.shB) ||
        !make_target(g_dev, w, h, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.inA) ||
        !make_target(g_dev, w, h, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.inB))
    {
        g_pipe.shA.release(); g_pipe.shB.release(); g_pipe.inA.release(); g_pipe.inB.release();
        return false;
    }
    g_pipe.shW = w;
    g_pipe.shH = h;
    return true;
}
#define GLASS_READER_NAME L"Local\\ClassIsland.LiquidGlass.DwmReader"

static void glass_reader_tick()
{
    static HANDLE map = nullptr;
    static ULONG* view = nullptr;

    if (!view)
    {
        map = CreateFileMappingW(nullptr, nullptr, PAGE_READWRITE, 0, 4, GLASS_READER_NAME);
        if (!map) return;
        view = (ULONG*)MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, 4);
        if (!view) return;
    }

    InterlockedIncrement(view);
}
static bool glass_pipe_frame(ID3D11Texture2D* blurSrc = nullptr)
{
    if (!on_ctx_thread()) return false;
    if (!g_ctx || !g_rtTex || !g_dev) return false;
    if (!glass_pipe_ensure()) return false;
    // 玻璃只在载荷私有输出纹理 g_pipe.out 上合成，绝不写 DWM 渲染目标 g_rtTex。
    // 这样 g_rtTex / source.tex 永远采自不含玻璃的干净桌面，从结构上消除自采反馈。
    ID3D11RenderTargetView* pipeDstRtv = glass_rtv_for_tex(g_pipe.out);
    if (!pipeDstRtv || !g_pipe.out) return false;

    if (!glass_read_params() && !g_paramsValid) glass_default_params();

    const UINT W = g_rtDesc.Width, H = g_rtDesc.Height;

    if (!g_paramsValid || g_params.Active == 0 || g_params.BandCount == 0)
    {
        g_pipe.cleanValid = false;
        g_pipe.probeValid = false;
        g_pipe.lastUsed = 0;
        return false;
    }

    LONG minX = LONG_MAX, minY = LONG_MAX, maxX = LONG_MIN, maxY = LONG_MIN;
    UINT used = 0;
    LONG bx[8] = {}, by[8] = {}, bw[8] = {}, bh[8] = {};
    float brad[8] = {}, bop[8] = {};
    for (UINT i = 0; i < g_params.BandCount && i < 8; i++)
    {
        const LONG ox = g_params.Bands[i].X - g_params.ScreenX;
        const LONG oy = g_params.Bands[i].Y - g_params.ScreenY;
        const LONG ow = g_params.Bands[i].W;
        const LONG oh = g_params.Bands[i].H;
        if (ow <= 0 || oh <= 0) continue;
        if (ox < 0 || oy < 0 || ox + ow > (LONG)W || oy + oh > (LONG)H) continue;
        bx[used] = ox;
        by[used] = oy;
        bw[used] = ow;
        bh[used] = oh;
        brad[used] = g_params.Bands[i].Radius;
        bop[used] = g_params.Bands[i].Opacity > 0.f ? g_params.Bands[i].Opacity : 1.f;
        if (ox < minX) minX = ox;
        if (oy < minY) minY = oy;
        if (ox + ow > maxX) maxX = ox + ow;
        if (oy + oh > maxY) maxY = oy + oh;
        used++;
    }
    if (used == 0) { g_pipe.lastUsed = 0; return false; }

    static bool bandsLogged = false;
    if (!bandsLogged)
    {
        bandsLogged = true;
        for (UINT i = 0; i < used; i++)
            logf("玻璃管线：条带 %u = %ld,%ld %ldx%ld 半径=%.0f 透明度=%.2f",
                 i, bx[i], by[i], bw[i], bh[i], brad[i], bop[i]);
    }

    const LONG cw = maxX - minX, ch = maxY - minY;

    g_pipe.lastUsed = used > 8 ? 8 : used;
    for (UINT i = 0; i < g_pipe.lastUsed; i++)
    {
        g_pipe.lastX[i] = bx[i];
        g_pipe.lastY[i] = by[i];
        g_pipe.lastW[i] = bw[i];
        g_pipe.lastH[i] = bh[i];
    }
    g_pipe.cleanValid = false;
    g_pipe.probeValid = false;

    STAGE("pipe-src-copy");
    if (blurSrc && blurSrc != g_pipe.out)
    {
        D3D11_BOX sb = {};
        sb.left = 0; sb.top = 0; sb.front = 0;
        sb.right = (UINT)W; sb.bottom = (UINT)H; sb.back = 1;
        g_ctx->CopySubresourceRegion(g_pipe.source.tex, 0, 0, 0, 0, blurSrc, 0, &sb);
    }
    else
    {
        g_ctx->CopyResource(g_pipe.source.tex, g_rtTex);
    }
    // g_pipe.out 先铺干净背景作底，后续玻璃合成与前景叠加都画在它自己的 RTV 上。
    g_ctx->CopyResource(g_pipe.out, g_pipe.source.tex);

    // 一次性导出「画玻璃之前」的整帧，用来判断偏白是采样源本身带的，还是着色器叠出来的。
    static bool srcDumped = false;
    if (!srcDumped)
    {
        srcDumped = true;
        D3D11_TEXTURE2D_DESC stg = g_rtDesc;
        stg.Usage = D3D11_USAGE_STAGING;
        stg.BindFlags = 0;
        stg.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        stg.MipLevels = 1;
        stg.ArraySize = 1;
        stg.SampleDesc.Count = 1;
        stg.SampleDesc.Quality = 0;
        stg.MiscFlags = 0;
        ID3D11Texture2D* stage = nullptr;
        if (SUCCEEDED(g_dev->CreateTexture2D(&stg, nullptr, &stage)) && stage)
        {
            g_ctx->CopyResource(stage, g_pipe.source.tex);
                    D3D11_MAPPED_SUBRESOURCE m = {};
            if (SUCCEEDED(g_ctx->Map(stage, 0, D3D11_MAP_READ, 0, &m)))
            {
                const bool ok = write_bmp32("C:\\Windows\\Temp\\dwm-src.bmp",
                                            (const unsigned char*)m.pData, (int)W, (int)H, (int)m.RowPitch);
                g_ctx->Unmap(stage, 0);
                logf("玻璃管线：已导出采样源 bmp=%d", (int)ok);
            }
            stage->Release();
        }
    }



    ImState saved;
    save_state(g_ctx, &saved);
    g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);

    auto upload = [&](const GlassCb& data)
    {
        D3D11_MAPPED_SUBRESOURCE m = {};
        if (SUCCEEDED(g_ctx->Map(g_pipe.cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m)))
        {
            memcpy(m.pData, &data, sizeof(data));
            g_ctx->Unmap(g_pipe.cb, 0);
        }
    };

    auto bindCommon = [&]()
    {
        g_ctx->IASetInputLayout(nullptr);
        g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        g_ctx->VSSetShader(g_pipe.vs, nullptr, 0);
        ID3D11Buffer* cbs[1] = {g_pipe.cb};
        g_ctx->PSSetConstantBuffers(0, 1, cbs);
        ID3D11SamplerState* samplers[1] = {g_pipe.smp};
        g_ctx->PSSetSamplers(0, 1, samplers);
        g_ctx->RSSetState(g_pipe.rs);
        g_ctx->Draw(3, 0);
    };

    const float blurSigmaTex = g_params.BlurRadius * 0.5f;
    float blurTapsF = (float)(int)ceil(3.0 * blurSigmaTex / 1.3);
    if (blurTapsF < 3.f) blurTapsF = 3.f;
    if (blurTapsF > 40.f) blurTapsF = 40.f;
    const float blurStepTexF = (float)(3.0 * blurSigmaTex / blurTapsF);
    const UINT hw = W / 2 ? W / 2 : 1;
    const UINT hh = H / 2 ? H / 2 : 1;
    const float stepX = blurStepTexF / (float)hw;
    const float stepY = blurStepTexF / (float)hh;

    GlassCb c = {};
    c.SX = (float)W;
    c.SY = (float)H;
    c.RefractionHeight = g_params.RefractionHeight > 1.f ? g_params.RefractionHeight : 1.f;
    c.RefractionAmount = g_params.RefractionAmount;
    c.BlurRadius = g_params.BlurRadius;
    c.Saturation = g_params.Saturation;
    c.Brightness = g_params.Brightness;
    c.Contrast = g_params.Contrast;
    c.Opacity = g_params.SurfaceOpacity;
    c.HighlightOpacity = g_params.HighlightOpacity;
    c.InnerShadowOpacity = g_params.InnerShadowOpacity;
    c.Chromatic = (float)g_params.Chromatic;
    c.DepthEffect = (float)g_params.DepthEffect;
    c.StrokeWidth = g_params.StrokeWidth > 1.f ? g_params.StrokeWidth : 1.f;
    c.StrokeBlur = g_params.StrokeBlur;
    c.HighlightStyle = (float)g_params.HighlightStyle;
    c.RefractionPad = g_params.BlurRadius > 0.1f ? (float)ceil(g_params.BlurRadius * 3.0) : 0.f;
    c.Pad1 = 0.f;
    c.Pad2 = 0.f;
    c.ShadowOy = g_params.ShadowRadius > 0.f ? g_params.ShadowRadius / 6.f : 0.f;
    c.ShadowAlpha = 0.1f;
    c.InnerSigma = g_params.ShadowRadius > 1.f ? g_params.ShadowRadius : 1.f;
    c.PointerOn = 0.f;
    c.BandO0[0] = bop[0]; c.BandO0[1] = bop[1]; c.BandO0[2] = bop[2]; c.BandO0[3] = bop[3];
    c.BandO1[0] = bop[4]; c.BandO1[1] = bop[5]; c.BandO1[2] = bop[6]; c.BandO1[3] = bop[7];

    // 与宿主 DComp 路径的 [DComp] 参数 行逐项对照，用于定位两条路径的材质差异。
    static bool cbLogged = false;
    if (!cbLogged)
    {
        cbLogged = true;
        logf("玻璃管线：材质 半径=%.1f 折射高=%.1f 折射量=%.1f 模糊=%.1f 饱和=%.2f 亮度=%.2f 对比=%.2f "
             "surface=%.2f 边光=%.2f 内阴影=%.2f 色散=%.0f 深度=%.0f 描边=%.1f 描边模糊=%.1f 高光式=%.0f 折射余量=%.1f",
             brad[0], c.RefractionHeight, c.RefractionAmount, c.BlurRadius, c.Saturation, c.Brightness,
             c.Contrast, c.Opacity, c.HighlightOpacity, c.InnerShadowOpacity, c.Chromatic, c.DepthEffect,
             c.StrokeWidth, c.StrokeBlur, c.HighlightStyle, c.RefractionPad);
    }

    D3D11_VIEWPORT vp = {};
    vp.TopLeftX = 0.f;
    vp.TopLeftY = 0.f;
    vp.Width = (float)hw;
    vp.Height = (float)hh;
    vp.MinDepth = 0.f;
    vp.MaxDepth = 1.f;
    D3D11_RECT sc = {};
    sc.left = 0;
    sc.top = 0;
    sc.right = (LONG)hw;
    sc.bottom = (LONG)hh;

    // 第一趟：整屏降采样 + 色控。
    GlassCb cbDown = c;
    cbDown.BX = (float)W;
    cbDown.BY = (float)H;
    cbDown.OX = 0.f;
    cbDown.OY = 0.f;
    cbDown.FullRes = 0.f;
    upload(cbDown);

    ID3D11RenderTargetView* rtDown[1] = {g_pipe.down.rtv};
    g_ctx->OMSetRenderTargets(1, rtDown, nullptr);
    g_ctx->RSSetViewports(1, &vp);
    g_ctx->RSSetScissorRects(1, &sc);
    ID3D11ShaderResourceView* srvSrc[1] = {g_pipe.source.srv};
    g_ctx->PSSetShaderResources(0, 1, srvSrc);
    g_ctx->PSSetShader(g_pipe.psDown, nullptr, 0);
    bindCommon();

    // 第二、三趟：分离方向的稠密高斯。
    auto blurPass = [&](GlassTarget* from, GlassTarget* to, float dx, float dy)
    {
        GlassCb cbBlur = cbDown;
        cbBlur.BDX = dx;
        cbBlur.BDY = dy;
        cbBlur.BlurTaps = blurTapsF;
        cbBlur.BlurStepTex = blurStepTexF;
        cbBlur.BlurSigmaTex = blurSigmaTex;
        upload(cbBlur);

        ID3D11RenderTargetView* rtTo[1] = {to->rtv};
        g_ctx->OMSetRenderTargets(1, rtTo, nullptr);
        g_ctx->RSSetViewports(1, &vp);
        g_ctx->RSSetScissorRects(1, &sc);
        ID3D11ShaderResourceView* srvFrom[1] = {from->srv};
        g_ctx->PSSetShaderResources(0, 1, srvFrom);
        g_ctx->PSSetShader(g_pipe.psBlur, nullptr, 0);
        bindCommon();
    };
    STAGE("pipe-blur");
    blurPass(&g_pipe.down, &g_pipe.mid, stepX, 0.f);
    blurPass(&g_pipe.mid, &g_pipe.bg, 0.f, stepY);
    STAGE("pipe-lum");

    // 背景亮度回传：与 DComp 路径 SampleLuminance 同法，取玻璃带并集中心 70% 区域，
    // 用 PSDown 压到 5×5 后读回求 Rec.709 亮度，写入参数文件头供宿主做文字反色与自适应材质。
    // 关键：DO_NOT_WAIT 的 Map 只能在后续帧读取（DComp 也是「上一帧发起采样、下一帧回读」）；
    // 同一帧内刚 CopyResource 就 Map 会永远返回失败，导致亮度一直回传不出去。
    {
        if (g_pipe.lumPending && g_pipe.lumStage)
        {
            D3D11_MAPPED_SUBRESOURCE m = {};
            // 前一帧的拷贝距今已有整个帧间隔，GPU 基本已完成；此处用阻塞读确保首帧采样一定回读成功
            // （DO_NOT_WAIT 在 DWM 的上下文中实测连续失败，亮度永远回传不出去）。
            const HRESULT mhr = g_ctx->Map(g_pipe.lumStage, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m);
            if (FAILED(mhr))
            {
                static int lumFailLogged = 0;
                if (lumFailLogged < 3) { lumFailLogged++; logf("玻璃管线：亮度回读失败 hr=0x%08lX", (unsigned long)mhr); }
            }
            if (SUCCEEDED(mhr))
            {
                double sum = 0.0;
                for (UINT y = 0; y < 5; y++)
                {
                    const unsigned char* row = (const unsigned char*)m.pData + y * m.RowPitch;
                    for (UINT x = 0; x < 5; x++)
                    {
                        const double b = row[x * 4 + 0] / 255.0;
                        const double gg = row[x * 4 + 1] / 255.0;
                        const double r = row[x * 4 + 2] / 255.0;
                        sum += 0.2126 * r + 0.7152 * gg + 0.0722 * b;
                    }
                }
                g_ctx->Unmap(g_pipe.lumStage, 0);
                g_pipe.lumPending = false;
                glass_write_luminance((float)(sum / 25.0));
            }
        }
        const LONG nowMs = GetTickCount();
        if (!g_pipe.lumPending && nowMs - g_pipe.lastLumMs >= 70 && W > 4 && H > 4 &&
            g_pipe.lumTex.tex && g_pipe.lumStage)
        {
            g_pipe.lastLumMs = nowMs;
            static int lumSampleLogged = 0;
            if (lumSampleLogged < 2) { lumSampleLogged++; logf("玻璃管线：亮度采样发起 %ld,%ld", (long)minX, (long)minY); }
            const LONG focusW = maxX - minX, focusH = maxY - minY;
            LONG fw = (LONG)(focusW * 0.7f + 0.5f); if (fw < 2) fw = 2;
            LONG fh = (LONG)(focusH * 0.7f + 0.5f); if (fh < 2) fh = 2;
            LONG sx = minX + (focusW - fw) / 2;
            LONG sy = minY + (focusH - fh) / 2;
            if (sx < 0) sx = 0;
            if (sy < 0) sy = 0;
            if (sx + fw > (LONG)W) fw = (LONG)W - sx;
            if (sy + fh > (LONG)H) fh = (LONG)H - sy;
            if (fw >= 2 && fh >= 2)
            {
                GlassCb cbL = cbDown;
                cbL.BX = (float)fw; cbL.BY = (float)fh;
                cbL.OX = (float)sx; cbL.OY = (float)sy;
                cbL.BandCount = 0.f;
                upload(cbL);
                D3D11_VIEWPORT vpL = {};
                vpL.Width = 5.f; vpL.Height = 5.f; vpL.MaxDepth = 1.f;
                D3D11_RECT scL = {};
                scL.right = 5; scL.bottom = 5;
                ID3D11RenderTargetView* rtL[1] = {g_pipe.lumTex.rtv};
                g_ctx->OMSetRenderTargets(1, rtL, nullptr);
                g_ctx->RSSetViewports(1, &vpL);
                g_ctx->RSSetScissorRects(1, &scL);
                g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);
                ID3D11ShaderResourceView* sL[1] = {g_pipe.source.srv};
                g_ctx->PSSetShaderResources(0, 1, sL);
                g_ctx->PSSetShader(g_pipe.psDown, nullptr, 0);
                bindCommon();
                g_ctx->CopyResource(g_pipe.lumStage, g_pipe.lumTex.tex);
                g_pipe.lumPending = true;
            }
        }
    }

    STAGE("pipe-comp");
    // 第四趟：逐条带各自合成。并集画布会把两行之间的空隙也一并铺上玻璃，
    // 与插件 DComp 路径「一行一块」的行为不一致；这里把每个条带各自当作画布，
    // 模糊结果（bg）已整屏算好，可被所有条带复用，成本不随条带数增长。
    for (UINT i = 0; i < used; i++)
    {
        GlassCb cbComp = c;
        cbComp.BX = (float)bw[i];
        cbComp.BY = (float)bh[i];
        cbComp.OX = (float)bx[i];
        cbComp.OY = (float)by[i];
        // TexExtent 与本带画布一致：PSComposite 以 i.uv*WinSize/TexExtent 采样投影与内阴影纹理，
        // 若沿用整屏尺寸就会只采到阴影纹理左上角的一小块。
        cbComp.TX = (float)bw[i];
        cbComp.TY = (float)bh[i];
        cbComp.FullRes = 1.f;
        cbComp.ApplyColor = 0.f;
        cbComp.BandCount = 1.f;
        cbComp.Band0[0] = 0.f;
        cbComp.Band0[1] = 0.f;
        cbComp.Band0[2] = (float)bw[i];
        cbComp.Band0[3] = (float)bh[i];
        cbComp.BR0 = brad[i];
        cbComp.BandO0[0] = bop[i];
        upload(cbComp);

        // 投影与内阴影：与 DComp 路径同源。离屏遮罩按本带局部坐标在半分辨率生成，
        // 随后各做两趟 9 抽头分离高斯；步长与 DComp 相同：
        // max(1, ShadowRadius)/2.39 再除以屏幕尺寸（阴影纹理以 uv 步进采样）。
        const UINT hwB = bw[i] / 2 ? bw[i] / 2 : 1;
        const UINT hhB = bh[i] / 2 ? bh[i] / 2 : 1;
        const bool haveShadow = glass_ensure_shadow_targets(hwB, hhB);
        if (haveShadow)
        {
            D3D11_VIEWPORT vpH = {};
            vpH.TopLeftX = 0.f; vpH.TopLeftY = 0.f;
            vpH.Width = (float)hwB; vpH.Height = (float)hhB;
            vpH.MinDepth = 0.f; vpH.MaxDepth = 1.f;
            D3D11_RECT scH = {};
            scH.left = 0; scH.top = 0; scH.right = (LONG)hwB; scH.bottom = (LONG)hhB;

            GlassCb cbMask = cbComp;
            cbMask.BDX = 0.f; cbMask.BDY = 0.f;
            upload(cbMask);

            auto maskPass = [&](ID3D11PixelShader* ps, GlassTarget* dst)
            {
                ID3D11RenderTargetView* rt[1] = {dst->rtv};
                g_ctx->OMSetRenderTargets(1, rt, nullptr);
                g_ctx->RSSetViewports(1, &vpH);
                g_ctx->RSSetScissorRects(1, &scH);
                g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);
                ID3D11ShaderResourceView* none[3] = {nullptr, nullptr, nullptr};
                g_ctx->PSSetShaderResources(0, 3, none);
                g_ctx->PSSetShader(ps, nullptr, 0);
                bindCommon();
            };
            maskPass(g_pipe.psShadow, &g_pipe.shA);
            maskPass(g_pipe.psInner, &g_pipe.inA);

            const float shRadius = g_params.ShadowRadius > 1.f ? g_params.ShadowRadius : 1.f;
            const float shStepX = shRadius / 2.39f / (float)W;
            const float shStepY = shRadius / 2.39f / (float)H;
            auto blur9 = [&](GlassTarget* from, GlassTarget* to, float dx, float dy)
            {
                GlassCb cb = cbComp;
                cb.BDX = dx; cb.BDY = dy;
                upload(cb);
                ID3D11RenderTargetView* rt[1] = {to->rtv};
                g_ctx->OMSetRenderTargets(1, rt, nullptr);
                g_ctx->RSSetViewports(1, &vpH);
                g_ctx->RSSetScissorRects(1, &scH);
                ID3D11ShaderResourceView* srv[1] = {from->srv};
                g_ctx->PSSetShaderResources(0, 1, srv);
                g_ctx->PSSetShader(g_pipe.psBlur9, nullptr, 0);
                bindCommon();
            };
            blur9(&g_pipe.shA, &g_pipe.shB, shStepX, 0.f);
            blur9(&g_pipe.shB, &g_pipe.shA, 0.f, shStepY);
            blur9(&g_pipe.inA, &g_pipe.inB, shStepX, 0.f);
            blur9(&g_pipe.inB, &g_pipe.inA, 0.f, shStepY);
        }

        D3D11_VIEWPORT vpBand = {};
        vpBand.TopLeftX = (float)bx[i];
        vpBand.TopLeftY = (float)by[i];
        vpBand.Width = (float)bw[i];
        vpBand.Height = (float)bh[i];
        vpBand.MinDepth = 0.f;
        vpBand.MaxDepth = 1.f;
        D3D11_RECT scBand = {};
        scBand.left = bx[i];
        scBand.top = by[i];
        scBand.right = bx[i] + bw[i];
        scBand.bottom = by[i] + bh[i];

        ID3D11RenderTargetView* rtFrame[1] = {pipeDstRtv};
        g_ctx->OMSetRenderTargets(1, rtFrame, nullptr);
        g_ctx->RSSetViewports(1, &vpBand);
        g_ctx->RSSetScissorRects(1, &scBand);
        ID3D11ShaderResourceView* srvs[3] = {g_pipe.bg.srv,
            haveShadow ? g_pipe.shA.srv : g_pipe.zero.srv,
            haveShadow ? g_pipe.inA.srv : g_pipe.zero.srv};
        g_ctx->PSSetShaderResources(0, 3, srvs);
        g_ctx->PSSetShader(g_pipe.psComp, nullptr, 0);
        // 关键：玻璃必须以预乘 Alpha 覆盖到已有桌面像素上。若关掉混合直接写，
        // 条带边缘（覆盖率≈0）会把桌面覆盖成黑，同时半透明区域被压暗。
        const float bf[4] = {1.f, 1.f, 1.f, 1.f};
        g_ctx->OMSetBlendState(g_pipe.bsPremul, bf, 0xFFFFFFFF);
        bindCommon();
    }
    g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);

    // 前景图层：宿主把自身可见内容（文字、图标）渲染为直通 alpha→预乘 BGRA 位图写入文件，
    // 这里按版本号增量读入并上传纹理，再按条带裁剪以预乘 alpha 叠回玻璃之上。
    // 玻璃由本载荷在整帧合成之后作画，若不叠回前景，主界面文字会被玻璃采样并磨砂。
    {
        static HANDLE ovFile = INVALID_HANDLE_VALUE;
        if (ovFile == INVALID_HANDLE_VALUE)
        {
            ovFile = CreateFileA("C:\\Windows\\Temp\\ClassIsland.LiquidGlass.dwmoverlay.bin",
                GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (ovFile == INVALID_HANDLE_VALUE)
            {
                static bool ovLogged = false;
                if (!ovLogged) { ovLogged = true; logf("玻璃管线：前景图层文件尚未建立"); }
            }
        }
        if (ovFile != INVALID_HANDLE_VALUE && g_pipe.psOverlay)
        {
            unsigned char hdr[32];
            DWORD got = 0;
            SetFilePointer(ovFile, 0, nullptr, FILE_BEGIN);
            if (ReadFile(ovFile, hdr, 32, &got, nullptr) && got == 32 && *(const unsigned int*)hdr == 0x314F564Cu)
            {
                const UINT ver = *(const unsigned int*)(hdr + 4);
                const int ow = *(const int*)(hdr + 8);
                const int oh = *(const int*)(hdr + 12);
                const int oox = *(const int*)(hdr + 16);
                const int ooy = *(const int*)(hdr + 20);
                // 宿主用 seqlock 写这份文件：版本号为奇数表示「正在写数据」，此时内容不完整，本帧跳过（沿用上一版掩膜）。
                if ((ver & 1u) == 0 && ow > 0 && oh > 0 && ow <= 8192 && oh <= 8192)
                {
                    if (ver != g_pipe.ovVer || g_pipe.ovW != (UINT)ow || g_pipe.ovH != (UINT)oh)
                    {
                        const DWORD bytes = (DWORD)ow * (DWORD)oh * 4u;
                        g_pipe.ovBuf.resize(bytes);
                        DWORD rd = 0;
                        SetFilePointer(ovFile, 32, nullptr, FILE_BEGIN);
                        const bool dataOk = ReadFile(ovFile, g_pipe.ovBuf.data(), bytes, &rd, nullptr) && rd == bytes;
                        // 读完数据回读一次文件头：版本变了说明这帧正好撞上宿主写下一版（位图会一半新一半旧），
                        // 丢弃本次不上传，等下一帧拿到稳定版本再换（旧纹理继续用，不会出现撕裂的半新字形）。
                        bool stillSame = false;
                        if (dataOk)
                        {
                            unsigned char hdr2[32];
                            DWORD got2 = 0;
                            SetFilePointer(ovFile, 0, nullptr, FILE_BEGIN);
                            stillSame = ReadFile(ovFile, hdr2, 32, &got2, nullptr) && got2 == 32 &&
                                        *(const unsigned int*)hdr2 == 0x314F564Cu &&
                                        *(const unsigned int*)(hdr2 + 4) == ver;
                        }
                        static LONG ovTorn = 0;
                        if (!stillSame && InterlockedIncrement(&ovTorn) <= 6)
                        {
                            logf("前景图层读取撞上宿主写入（撕裂风险），丢弃本帧位图等待下一版：版本=%u 读数=%u", ver, (unsigned)rd);
                        }
                        if (stillSame)
                        {
                            if (!g_pipe.ovTex || g_pipe.ovW != (UINT)ow || g_pipe.ovH != (UINT)oh)
                            {
                                if (g_pipe.ovSrv) { g_pipe.ovSrv->Release(); g_pipe.ovSrv = nullptr; }
                                if (g_pipe.ovTex) { g_pipe.ovTex->Release(); g_pipe.ovTex = nullptr; }
                                D3D11_TEXTURE2D_DESC td = {};
                                td.Width = (UINT)ow; td.Height = (UINT)oh;
                                td.MipLevels = 1; td.ArraySize = 1;
                                td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                                td.SampleDesc.Count = 1;
                                td.Usage = D3D11_USAGE_DEFAULT;
                                td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                                if (SUCCEEDED(g_dev->CreateTexture2D(&td, nullptr, &g_pipe.ovTex)) && g_pipe.ovTex &&
                                    SUCCEEDED(g_dev->CreateShaderResourceView(g_pipe.ovTex, nullptr, &g_pipe.ovSrv)))
                                {
                                    g_pipe.ovW = (UINT)ow; g_pipe.ovH = (UINT)oh;
                                }
                            }
                            if (g_pipe.ovTex && g_pipe.ovW == (UINT)ow && g_pipe.ovH == (UINT)oh)
                            {
                                g_ctx->UpdateSubresource(g_pipe.ovTex, 0, nullptr, g_pipe.ovBuf.data(), (UINT)ow * 4u, 0);
                                g_pipe.ovOX = oox; g_pipe.ovOY = ooy;
                                g_pipe.ovVer = ver;
                                g_pipe.ovValid = true;
                                static bool ovShown = false;
                                if (!ovShown) { ovShown = true; logf("玻璃管线：前景图层已接上 %dx%d 原点=%d,%d", ow, oh, oox, ooy); }
                                // 诊断：前景图层的 alpha 即「宿主内容遮盖掩膜」。若它全为 0（离屏渲染没有
                                // 画出任何东西），掩膜就不会遮出任何文字，玻璃上只剩被磨砂的字。
                                const unsigned char* pb = g_pipe.ovBuf.data();
                                const size_t np = (size_t)ow * (size_t)oh;
                                unsigned int maxA = 0, nz = 0, hi = 0, maxAOn = 0;
                                int mx = -1, my = -1, sxOn = -1, syOn = -1;
                                for (size_t p = 0; p < np; p++)
                                {
                                    const unsigned int a = pb[p * 4 + 3];
                                    const int px = (int)(p % (size_t)ow), py = (int)(p / (size_t)ow);
                                    if (a > maxA) { maxA = a; mx = px; my = py; }
                                    if (a > maxAOn && px + oox >= 0 && py + ooy >= 0 && px + oox < (int)W && py + ooy < (int)H)
                                    {
                                        maxAOn = a; sxOn = px + oox; syOn = py + ooy;
                                    }
                                    if (a > 8) { nz++; if (a > 128) hi++; }
                                }
                                // 回读校验只取落在渲染目标（屏幕）范围内的峰值点。
                                g_pipe.ovMaxA = maxAOn;
                                g_pipe.ovPX = sxOn;
                                g_pipe.ovPY = syOn;
                                g_pipe.ovFgB = g_pipe.ovFgG = g_pipe.ovFgR = g_pipe.ovFgA = 0;
                                if (sxOn >= oox && syOn >= ooy && sxOn - oox < ow && syOn - ooy < oh)
                                {
                                    const size_t fpi = ((size_t)(syOn - ooy) * (size_t)ow + (size_t)(sxOn - oox)) * 4;
                                    g_pipe.ovFgB = pb[fpi]; g_pipe.ovFgG = pb[fpi + 1];
                                    g_pipe.ovFgR = pb[fpi + 2]; g_pipe.ovFgA = pb[fpi + 3];
                                }
                                static LONG ovStatLogs = 0;
                                const LONG sl = InterlockedIncrement(&ovStatLogs);
                                // 诊断期：每次换版都记一行（带时间戳），用来核对宿主写入时刻与 DWM 组合时刻的先后。
                                if (sl <= 800)
                                {
                                    logf("前景图层数据：%dx%d 版本=%u 最大alpha=%u 非零=%u 高alpha=%u 峰值掩膜点=%d,%d 屏幕点=%d,%d 屏内峰值=%u@%d,%d",
                                         ow, oh, ver, maxA, nz, hi, mx, my, mx + oox, my + ooy, maxAOn, sxOn, syOn);
                                }
                                static bool ovDumped = false;
                                if (!ovDumped)
                                {
                                    ovDumped = true;
                                    const bool okDump = write_alpha_pgm("C:\\Windows\\Temp\\dwm-overlay-alpha.pgm", pb, ow, oh);
                                    logf("前景图层诊断：alpha 掩膜导出 pgm=%d", (int)okDump);
                                }
                            }
                        }
                    }
                }
                if (g_pipe.ovValid && g_pipe.ovSrv)
                {
                    const float bfO[4] = {1.f, 1.f, 1.f, 1.f};
                    for (UINT i = 0; i < used; i++)
                    {
                        GlassCb cbO = c;
                        cbO.BX = (float)bw[i]; cbO.BY = (float)bh[i];
                        cbO.OX = (float)bx[i]; cbO.OY = (float)by[i];
                        cbO.SX = (float)g_pipe.ovW; cbO.SY = (float)g_pipe.ovH;
                        cbO.TX = (float)g_pipe.ovOX; cbO.TY = (float)g_pipe.ovOY;
                        cbO.BandCount = 0.f;
                        // PSOverlay 用 Band0.xy 传整屏尺寸，把前景掩膜覆盖处还原为画前整帧颜色。
                        cbO.Band0[0] = (float)W; cbO.Band0[1] = (float)H;
                        upload(cbO);
                        D3D11_VIEWPORT vpO = {};
                        vpO.TopLeftX = (float)bx[i]; vpO.TopLeftY = (float)by[i];
                        vpO.Width = (float)bw[i]; vpO.Height = (float)bh[i];
                        vpO.MaxDepth = 1.f;
                        D3D11_RECT scO = {};
                        scO.left = bx[i]; scO.top = by[i];
                        scO.right = bx[i] + bw[i]; scO.bottom = by[i] + bh[i];
                        ID3D11RenderTargetView* rtF[1] = {pipeDstRtv};
                        g_ctx->OMSetRenderTargets(1, rtF, nullptr);
                        g_ctx->RSSetViewports(1, &vpO);
                        g_ctx->RSSetScissorRects(1, &scO);
                        ID3D11ShaderResourceView* sO[1] = {g_pipe.ovSrv};
                        g_ctx->PSSetShaderResources(0, 1, sO);
                        ID3D11ShaderResourceView* sBg[1] = {g_pipe.source.srv};
                        g_ctx->PSSetShaderResources(3, 1, sBg);
                        g_ctx->PSSetShader(g_pipe.psOverlay, nullptr, 0);
                        g_ctx->OMSetBlendState(g_pipe.bsPremul, bfO, 0xFFFFFFFF);
                        bindCommon();
                    }
                    g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);

                    // 诊断：取前景位图 alpha 峰值像素回读渲染目标，确认叠加真的把宿主前景颜色盖上去了
                    // （alpha=255 处预乘混合结果就是宿主位图颜色本身，rt 应与 fg 一致）。
                    static LONG ovChk = 0;
                    if (g_pipe.ovMaxA >= 255 && g_pipe.ovPX >= 0 && g_pipe.ovPY >= 0 &&
                        g_pipe.ovPX < (int)W && g_pipe.ovPY < (int)H && InterlockedIncrement(&ovChk) <= 4)
                    {
                        unsigned char rtPx[4] = {};
                        const bool gotRt = read_pixel_fast(g_pipe.out, (UINT)g_pipe.ovPX, (UINT)g_pipe.ovPY, rtPx);
                        logf("前景叠加校验：点=%d,%d rt=%02X%02X%02X%02X fg=%02X%02X%02X%02X 回读=%d/1",
                             g_pipe.ovPX, g_pipe.ovPY, rtPx[0], rtPx[1], rtPx[2], rtPx[3],
                             g_pipe.ovFgB, g_pipe.ovFgG, g_pipe.ovFgR, g_pipe.ovFgA, (int)gotRt);
                    }
                }
            }
        }
    }

    // 被更高层窗口遮住的部分必须保持原样：从备份纹理把这些矩形整块贴回。
    ID3D11RenderTargetView* noneRtv[1] = {nullptr};
    g_ctx->OMSetRenderTargets(1, noneRtv, nullptr);
    ID3D11ShaderResourceView* noSrv[4] = {nullptr, nullptr, nullptr, nullptr};
    g_ctx->PSSetShaderResources(0, 4, noSrv);

    for (UINT i = 0; i < g_params.OccluderCount && i < 16; i++)
    {
        LONG x0 = g_params.Occluders[i][0] - g_params.ScreenX;
        LONG y0 = g_params.Occluders[i][1] - g_params.ScreenY;
        LONG x1 = g_params.Occluders[i][2] - g_params.ScreenX;
        LONG y1 = g_params.Occluders[i][3] - g_params.ScreenY;
        if (x0 < 0) x0 = 0;
        if (y0 < 0) y0 = 0;
        if (x1 > (LONG)W) x1 = (LONG)W;
        if (y1 > (LONG)H) y1 = (LONG)H;
        if (x1 <= x0 || y1 <= y0) continue;

        D3D11_BOX box = {};
        box.left = (UINT)x0;
        box.top = (UINT)y0;
        box.front = 0;
        box.right = (UINT)x1;
        box.bottom = (UINT)y1;
        box.back = 1;
        g_ctx->CopySubresourceRegion(g_pipe.out, 0, (UINT)x0, (UINT)y0, 0, g_pipe.source.tex, 0, &box);
    }

    // 首帧结束后导出一张整帧画面，供与 DComp 路径同址比对。
    static LONG bmpSaved = 0;
    if (InterlockedCompareExchange(&bmpSaved, 1, 0) == 0)
    {
        D3D11_TEXTURE2D_DESC stg = g_rtDesc;
        stg.Usage = D3D11_USAGE_STAGING;
        stg.BindFlags = 0;
        stg.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        stg.MipLevels = 1;
        stg.ArraySize = 1;
        stg.SampleDesc.Count = 1;
        stg.SampleDesc.Quality = 0;
        stg.MiscFlags = 0;

        ID3D11Texture2D* stage = nullptr;
        if (SUCCEEDED(g_dev->CreateTexture2D(&stg, nullptr, &stage)) && stage)
        {
            g_ctx->CopyResource(stage, g_pipe.out);
                    D3D11_MAPPED_SUBRESOURCE m = {};
            if (SUCCEEDED(g_ctx->Map(stage, 0, D3D11_MAP_READ, 0, &m)))
            {
                const bool ok = write_bmp32("C:\\Windows\\Temp\\dwm-glass.bmp",
                                            (const unsigned char*)m.pData, (int)W, (int)H, (int)m.RowPitch);
                g_ctx->Unmap(stage, 0);
                logf("玻璃管线：已导出首帧画面 bmp=%d", (int)ok);
            }
            stage->Release();
        }
    }

    // g_pipe.out 已是私有玻璃成品帧；绝不写回 g_rtTex。

    // 记录玻璃输出上的一个探测像素，供下一帧还原前判断渲染目标是否被合成器重绘过。
    // 只要画了玻璃就必须记下探测点：探测点缺失会被判成「备份过期」而跳过还原，玻璃就会截到自己。
    g_pipe.probeValid = false;
    if (!blurSrc && used > 0 && bw[0] >= 8 && bh[0] >= 4)
    {
        const UINT px = (UINT)bx[0] + (UINT)(bw[0] - (bw[0] >= 64 ? 24 : bw[0] / 2));
        const UINT py = (UINT)by[0] + (UINT)(bh[0] / 2);
        unsigned char probe[4] = {};
        if (read_pixel_fast(g_rtTex, px, py, probe))
        {
            g_pipe.probeX = px;
            g_pipe.probeY = py;
            memcpy(g_pipe.probePx, probe, 4);
            g_pipe.probeValid = true;
        }
    }

    restore_state(g_ctx, &saved);

    glass_reader_tick();
    glass_tick_file();

    // 每帧只打一条心跳，避免日志把 IO 拖慢；弹簧/尺寸变化期间（≈动画）限频记录每档几何。
    static LONG frameLogged = 0;
    static LONG lastGeomW = -1, lastGeomH = -1, lastGeomLogMs = 0;
    const LONG frame = InterlockedIncrement(&frameLogged);
    const LONG geomNowMs = GetTickCount();
    // 形变期间的几何记录节流降到 8ms：弹簧示例全程只有百余毫秒，40ms 节流会把一半以上的档位吞掉，
    // 无法判断合成器是否逐帧收到了新几何；静止时几何不变不会触发这条日志。
    const bool geomChanged = (cw != lastGeomW || ch != lastGeomH) && (geomNowMs - lastGeomLogMs >= 8);
    if (frame == 1 || frame % 120 == 0 || geomChanged)
    {
        lastGeomW = cw; lastGeomH = ch; lastGeomLogMs = geomNowMs;
        logf("玻璃管线：第 %ld 帧 条带=%u 画布=%ld,%ld %ldx%ld 遮挡=%u",
             (long)frame, used, minX, minY, cw, ch, g_params.OccluderCount);
    }
    return true;
}
// ---------------------------------------------------------------------------
// Clean D2D / DXGI hooks + configuration + unload
// ---------------------------------------------------------------------------

struct PassCfg {
    int mode = 0;           // 0=passive only, 1=test stripe, 2=full glass
    int target = 0;         // bit1 (1)=d2d EndDraw target, bit2 (2)=Present backbuffer
    int demo = 0;           // use demo band when host params absent
};
static PassCfg g_cfg;
static DWORD g_lastCfgMs = 0;

static void read_cfg()
{
    const DWORD now = GetTickCount();
    if (now - g_lastCfgMs < 350) return;
    g_lastCfgMs = now;
    HANDLE h = CreateFileA("C:\\Windows\\Temp\\dwm-d2d-cfg.txt", GENERIC_READ,
                           FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return;
    char buf[1024]; DWORD got = 0;
    ReadFile(h, buf, sizeof(buf) - 1, &got, nullptr);
    CloseHandle(h);
    buf[got] = 0;
    PassCfg c = g_cfg;
    const char* line = buf;
    while (*line) {
        char kv[256]; int i = 0;
        while (*line && *line != '\r' && *line != '\n' && i < 250) kv[i++] = *line++;
        kv[i] = 0;
        while (*line == '\r' || *line == '\n') line++;
        char* eq = strchr(kv, '=');
        if (!eq) continue;
        *eq = 0;
        const char* val = eq + 1;
        int v = atoi(val);
        if (_stricmp(kv, "mode") == 0) c.mode = v;
        else if (_stricmp(kv, "target") == 0) {
            if (_stricmp(val, "d2d") == 0) c.target = 1;
            else if (_stricmp(val, "present") == 0) c.target = 2;
            else if (_stricmp(val, "both") == 0) c.target = 3;
            else c.target = v;
        }
        else if (_stricmp(kv, "demo") == 0) c.demo = v;
    }
    if (c.mode != g_cfg.mode || c.target != g_cfg.target || c.demo != g_cfg.demo) {
        logf("配置更新：mode=%d target=%d demo=%d", c.mode, c.target, c.demo);
        g_cfg = c;
    }
}

typedef void (STDMETHODCALLTYPE *FnD2DBeginDraw)(ID2D1DeviceContext*);
typedef HRESULT (STDMETHODCALLTYPE *FnD2DEndDraw)(ID2D1DeviceContext*, UINT64*, UINT64*);
typedef HRESULT (STDMETHODCALLTYPE *FnD2DFlush)(ID2D1DeviceContext*, UINT64*, UINT64*);
typedef void (STDMETHODCALLTYPE *FnD2DSetTarget)(ID2D1DeviceContext*, ID2D1Image*);
typedef HRESULT (STDMETHODCALLTYPE *FnSwapPresent)(IDXGISwapChain*, UINT, UINT);

static FnD2DBeginDraw fpBeginDraw = nullptr;
static FnD2DEndDraw fpEndDraw = nullptr;
static FnD2DFlush fpFlush = nullptr;
static FnD2DSetTarget fpSetTarget = nullptr;
static FnSwapPresent fpPresent = nullptr;

static thread_local bool t_inHook = false;

// Track textures seen at D2D EndDraw vs Present backbuffers (compare pointer identity)
struct SeenTex { ID3D11Texture2D* ptr; UINT w, h, fmt, misc, bind, scc; LONG endHits; LONG presHits; LONG lastMs; };
static SeenTex g_seen[128];
static int g_seenN = 0;
static CRITICAL_SECTION g_seenLock;

static SeenTex* seen_touch(ID3D11Texture2D* tex, const D3D11_TEXTURE2D_DESC& d)
{
    EnterCriticalSection(&g_seenLock);
    int pick = -1;
    for (int i = 0; i < g_seenN; i++) if (g_seen[i].ptr == tex) { pick = i; break; }
    if (pick < 0) {
        if (g_seenN < 128) pick = g_seenN++;
        else pick = 0;
        ZeroMemory(&g_seen[pick], sizeof(SeenTex));
        g_seen[pick].ptr = tex;
        logf("新纹理指针登记 tex=%p 尺寸=%ux%u fmt=%u misc=0x%X bind=0x%X samples=%u",
             (void*)tex, d.Width, d.Height, d.Format, d.MiscFlags, d.BindFlags, d.SampleDesc.Count);
    }
    g_seen[pick].w = d.Width; g_seen[pick].h = d.Height; g_seen[pick].fmt = d.Format;
    g_seen[pick].misc = d.MiscFlags; g_seen[pick].bind = d.BindFlags; g_seen[pick].scc = d.SampleDesc.Count;
    g_seen[pick].lastMs = GetTickCount();
    SeenTex* out = &g_seen[pick];
    LeaveCriticalSection(&g_seenLock);
    return out;
}

static bool seen_from_d2d(ID3D11Texture2D* tex)
{
    bool found = false;
    EnterCriticalSection(&g_seenLock);
    for (int i = 0; i < g_seenN; i++) if (g_seen[i].ptr == tex && g_seen[i].presHits > 0) found = true;
    LeaveCriticalSection(&g_seenLock);
    return found;
}

// Pre-created test stripe texture (pure CopySubresourceRegion source)
static ID3D11Texture2D* g_stripeTex = nullptr;
static bool ensure_stripe_tex(ID3D11Device* dev)
{
    if (g_stripeTex) return true;
    unsigned char pixels[256 * 256 * 4];
    for (int y = 0; y < 256; y++) {
        for (int x = 0; x < 256; x++) {
            unsigned char* p = pixels + (y * 256 + x) * 4;
            bool blk = ((x / 32) ^ (y / 32)) & 1;
            p[0] = blk ? 0 : 255; p[1] = 255; p[2] = blk ? 255 : 0; p[3] = 255; // cyan/magenta checker
        }
    }
    D3D11_TEXTURE2D_DESC d = {};
    d.Width = 256; d.Height = 256; d.MipLevels = 1; d.ArraySize = 1;
    d.Format = DXGI_FORMAT_B8G8R8A8_UNORM; d.SampleDesc.Count = 1;
    d.Usage = D3D11_USAGE_DEFAULT; d.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA srd = {}; srd.pSysMem = pixels; srd.SysMemPitch = 256 * 4;
    HRESULT hr = dev->CreateTexture2D(&d, &srd, &g_stripeTex);
    logf("测试色块纹理创建 hr=0x%08lX ptr=%p", (unsigned long)hr, (void*)g_stripeTex);
    return SUCCEEDED(hr) && g_stripeTex;
}

// Extract exact D3D11 texture + immediate context from ID2D1DeviceContext target.
static bool get_d2d_target(ID2D1DeviceContext* self, ID3D11Texture2D** outTex, ID3D11DeviceContext** outCtx, D3D11_TEXTURE2D_DESC* outDesc)
{
    *outTex = nullptr; *outCtx = nullptr;
    ID2D1Bitmap* bmp = nullptr;
    self->GetTarget(&bmp);
    if (!bmp) return false;
    ID2D1Bitmap1* bmp1 = nullptr;
    bool ok = false;
    if (SUCCEEDED(bmp->QueryInterface(__uuidof(ID2D1Bitmap1), (void**)&bmp1)) && bmp1)
    {
        IDXGISurface* surf = nullptr;
        if (SUCCEEDED(bmp1->GetSurface(&surf)) && surf)
        {
            if (SUCCEEDED(surf->QueryInterface(__uuidof(ID3D11Texture2D), (void**)outTex)) && *outTex)
            {
                (*outTex)->GetDesc(outDesc);
                ID3D11Device* dev = nullptr;
                if (SUCCEEDED((*outTex)->GetDevice(&dev)) && dev)
                {
                    dev->GetImmediateContext(outCtx);
                    dev->Release();
                }
                ok = (*outCtx != nullptr);
            }
            surf->Release();
        }
        bmp1->Release();
    }
    bmp->Release();
    return ok;
}

static void pure_copy_box(ID3D11DeviceContext* ctx, ID3D11Texture2D* dst, UINT dx, UINT dy,
                          ID3D11Texture2D* src, UINT w, UINT h)
{
    D3D11_BOX b = {};
    b.left = 0; b.top = 0; b.right = w; b.bottom = h; b.front = 0; b.back = 1;
    ctx->CopySubresourceRegion(dst, 0, dx, dy, 0, src, 0, &b);
}

static void draw_on_d2d_target(ID2D1DeviceContext* self, ID3D11Texture2D* tex, ID3D11DeviceContext* ctx, const D3D11_TEXTURE2D_DESC& d)
{
    if (!g_cfg.target || !(g_cfg.target & 1)) return;
    if (g_cfg.mode == 1)
    {
        if (d.Format != DXGI_FORMAT_B8G8R8A8_UNORM || !ensure_stripe_tex(g_dev)) return;
        if (d.Width < 300 || d.Height < 300) return;
        pure_copy_box(ctx, tex, d.Width - 280, d.Height - 280, g_stripeTex, 256, 256);
        static LONG stripeLogs = 0;
        if (InterlockedIncrement(&stripeLogs) <= 6)
            logf("D2D 测试色块已纯拷贝到 target=%p 位置=%u,%u", (void*)tex, d.Width - 280, d.Height - 280);
        return;
    }
    if (g_cfg.mode == 2)
    {
        if (d.Format != DXGI_FORMAT_B8G8R8A8_UNORM || d.SampleDesc.Count != 1) return;
        read_cfg();
        // Save incoming context & device; run glass entirely on g_pipe private resources using cleanTex.
        ImState saved;
        save_state(ctx, &saved);
        ID3D11Device* prevDev = g_dev;
        ID3D11DeviceContext* prevCtx = g_ctx;
        ctx->GetDevice(&g_dev);
        g_ctx = ctx;
        if (ensure_clean_tex(g_dev, d.Width, d.Height))
        {
            D3D11_BOX fb = {}; fb.left = 0; fb.top = 0; fb.right = d.Width; fb.bottom = d.Height; fb.front = 0; fb.back = 1;
            ctx->CopySubresourceRegion(g_rtTex, 0, 0, 0, 0, tex, 0, &fb);
            bool haveParams = glass_read_params();
            if (!haveParams) {
                if (g_cfg.demo) { glass_default_params(); haveParams = true; }
                else g_pipe.lastUsed = 0;
            } else if (g_params.Active == 0 && g_cfg.demo) {
                glass_default_params(); haveParams = true;
            }
            if (haveParams && g_params.Active != 0 && g_pipe.lastUsed != 0xFFFFFFFF)
            {
                if (orig.ScreenW != d.Width || orig.ScreenH != d.Height) { g_params.ScreenX = 0; g_params.ScreenY = 0; }
                g_params.ScreenW = d.Width; g_params.ScreenH = d.Height;
                // Convert band screen coords to target-local coords
                GlassParamsBlock orig = g_params;
                for (UINT i = 0; i < g_params.BandCount && i < 8; i++) { /* keep screen coords; glass_pipe_frame subtracts ScreenX/Y */ }
                if (glass_pipe_frame(g_rtTex))
                {
                    const UINT n = g_pipe.lastUsed < 8 ? g_pipe.lastUsed : 8;
                    for (UINT i = 0; i < n; i++)
                    {
                        LONG x = g_pipe.lastX[i], y = g_pipe.lastY[i], w = g_pipe.lastW[i], h = g_pipe.lastH[i];
                        if (x < 0 || y < 0 || x + w > (LONG)d.Width || y + h > (LONG)d.Height) continue;
                        D3D11_BOX b = {}; b.left = (UINT)x; b.top = (UINT)y; b.right = (UINT)(x + w); b.bottom = (UINT)(y + h); b.front = 0; b.back = 1;
                        ctx->CopySubresourceRegion(tex, 0, (UINT)x, (UINT)y, 0, g_pipe.out, 0, &b);
                    }
                    static LONG glassFrameLogs = 0;
                    const LONG gf = InterlockedIncrement(&glassFrameLogs);
                    if (gf <= 5 || gf % 300 == 0)
                        logf("D2D 玻璃纯拷贝贴回：第 %ld 帧 条带数=%u 目标=%p 尺寸=%ux%u", (long)gf, n, (void*)tex, d.Width, d.Height);
                }
                g_params = orig;
            }
        }
        g_dev = prevDev; g_ctx = prevCtx;
        restore_state(ctx, &saved);
    }
}

static void draw_on_present_bb(IDXGISwapChain* sc, ID3D11Texture2D* bb, const D3D11_TEXTURE2D_DESC& d)
{
    if (g_cfg.target != 2 && g_cfg.target != 3) return;
    if (g_cfg.mode == 1)
    {
        if (d.Format != DXGI_FORMAT_B8G8R8A8_UNORM || !ensure_stripe_tex(g_dev)) return;
        if (d.Width < 300 || d.Height < 300) return;
        ID3D11Device* dev = nullptr; bb->GetDevice(&dev);
        ID3D11DeviceContext* ctx = nullptr; if (dev) dev->GetImmediateContext(&ctx);
        if (ctx) {
            pure_copy_box(ctx, bb, d.Width - 560, d.Height - 280, g_stripeTex, 256, 256);
            static LONG pbStripeLogs = 0;
            if (InterlockedIncrement(&pbStripeLogs) <= 6)
                logf("Present 后备缓冲测试色块已纯拷贝到 bb=%p 位置=%u,%u", (void*)bb, d.Width - 560, d.Height - 280);
            ctx->Release();
        }
        if (dev) dev->Release();
    }
}

static void STDMETHODCALLTYPE hkBeginDrawVoid(ID2D1DeviceContext* self)
{
    if (t_inHook || InterlockedCompareExchange(&g_unloading, 0, 0) != 0) { fpBeginDraw(self); return; }
    t_inHook = true;
    static volatile LONG begCount = 0;
    const LONG c = InterlockedIncrement(&begCount);
    if (c <= 5 || c % 2000 == 0) logf("D2D BeginDraw self=%p 累计=%ld tid=%lu", (void*)self, (long)c, (unsigned long)GetCurrentThreadId());
    t_inHook = false;
    fpBeginDraw(self);
}

static void STDMETHODCALLTYPE hkSetTarget(ID2D1DeviceContext* self, ID2D1Image* image)
{
    t_inHook = true;
    static volatile LONG stCount = 0;
    const LONG c = InterlockedIncrement(&stCount);
    if (c <= 5 || c % 2000 == 0) logf("D2D SetTarget self=%p img=%p 累计=%ld", (void*)self, (void*)image, (long)c);
    t_inHook = false;
    fpSetTarget(self, image);
}

static HRESULT STDMETHODCALLTYPE hkFlush(ID2D1DeviceContext* self, UINT64* t1, UINT64* t2)
{
    return fpFlush(self, t1, t2);
}

static HRESULT STDMETHODCALLTYPE hkEndDraw(ID2D1DeviceContext* self, UINT64* t1, UINT64* t2)
{
    HRESULT hr = fpEndDraw(self, t1, t2);
    if (t_inHook || InterlockedCompareExchange(&g_unloading, 0, 0) != 0) return hr;
    t_inHook = true;
    ID3D11Texture2D* tex = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    D3D11_TEXTURE2D_DESC d = {};
    static volatile LONG endCount = 0, okCount = 0;
    const LONG ec = InterlockedIncrement(&endCount);
    if (SUCCEEDED(hr) && get_d2d_target(self, &tex, &ctx, &d) && tex && ctx)
    {
        const LONG oc = InterlockedIncrement(&okCount);
        SeenTex* st = seen_touch(tex, d);
        EnterCriticalSection(&g_seenLock);
        st->endHits++;
        LONG eh = st->endHits, ph = st->presHits;
        LeaveCriticalSection(&g_seenLock);
        if (oc <= 12 || oc % 200 == 0)
        {
            logf("D2D EndDraw 目标 self=%p tex=%p ctx=%p %ux%u fmt=%u bind=0x%X 累计命中=%ld/%ld 同纹理End=%ld/Pres=%ld",
                 (void*)self, (void*)tex, (void*)ctx, d.Width, d.Height, d.Format, d.BindFlags, (long)oc, (long)ec, eh, ph);
        }
        if (g_cfg.mode != 0) draw_on_d2d_target(self, tex, ctx, d);
        ctx->Release();
        tex->Release();
    }
    else if (ec <= 15 || ec % 500 == 0)
    {
        logf("D2D EndDraw 未取到纹理 self=%p hr=0x%08lX 累计=%ld", (void*)self, (unsigned long)hr, (long)ec);
    }
    t_inHook = false;
    return hr;
}

static HRESULT STDMETHODCALLTYPE hkPresent(IDXGISwapChain* sc, UINT sync, UINT flags)
{
    if (t_inHook || InterlockedCompareExchange(&g_unloading, 0, 0) != 0) return fpPresent(sc, sync, flags);
    t_inHook = true;
    ID3D11Texture2D* bb = nullptr;
    if (SUCCEEDED(sc->GetBackBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
    {
        D3D11_TEXTURE2D_DESC d = {};
        bb->GetDesc(&d);
        DXGI_SWAP_CHAIN_DESC sd = {};
        HRESULT dhr = sc->GetDesc(&sd);
        SeenTex* st = seen_touch(bb, d);
        EnterCriticalSection(&g_seenLock);
        st->presHits++;
        LONG ph = st->presHits, eh = st->endHits;
        LeaveCriticalSection(&g_seenLock);
        static volatile LONG prCount = 0;
        const LONG pc = InterlockedIncrement(&prCount);
        if (pc <= 10 || pc % 120 == 0)
        {
            logf("Present sc=%p bb=%p %ux%u fmt=%u misc=0x%X bc=%u effect=%u win=%u 累计=%ld 同纹理End=%ld/Pres=%ld",
                 (void*)sc, (void*)bb, d.Width, d.Height, d.Format, d.MiscFlags,
                 SUCCEEDED(dhr) ? sd.BufferCount : 0, SUCCEEDED(dhr) ? sd.SwapEffect : 0, SUCCEEDED(dhr) ? sd.Windowed : 0,
                 (long)pc, eh, ph);
        }
        if (g_cfg.mode == 1) draw_on_present_bb(sc, bb, d);
        bb->Release();
    }
    t_inHook = false;
    return fpPresent(sc, sync, flags);
}

static void release_all_glass_resources_safe()
{
    // Called on unload after hooks disabled; use any recorded ctx? Just release COM objects.
    release_pipe_all();
    if (g_rtTex) { g_rtTex->Release(); g_rtTex = nullptr; }
    if (g_stripeTex) { g_stripeTex->Release(); g_stripeTex = nullptr; }
    if (g_ctx) { g_ctx->Release(); g_ctx = nullptr; }
    if (g_dev) { g_dev->Release(); g_dev = nullptr; }
}

extern "C" __declspec(dllexport) DWORD WINAPI DwmD2dUnload(LPVOID)
{
    InterlockedExchange(&g_unloading, 1);
    Sleep(400);
    MH_DisableHook(MH_ALL_HOOKS);
    Sleep(400);
    logf("载荷卸载：钩子已摘除，释放资源并 FreeLibrary");
    if (g_logFile != INVALID_HANDLE_VALUE) {
        CloseHandle(g_logFile);
        g_logFile = INVALID_HANDLE_VALUE;
    }
    release_all_glass_resources_safe();
    MH_Uninitialize();
    HANDLE selfMod = (HANDLE)g_self_module;
    FreeLibraryAndExitThread((HMODULE)selfMod, 0);
    return 0;
}

static bool install_hooks()
{
    if (MH_Initialize() != MH_OK) { logf("MH_Initialize 失败"); return false; }

    // 1) Create a private WARP D2D1 device context to learn exact d2d1.dll implementation vtable addresses
    ID3D11Device* d3d = nullptr; ID3D11DeviceContext* tctx = nullptr;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                   nullptr, 0, D3D11_SDK_VERSION, &d3d, nullptr, &tctx);
    if (FAILED(hr) || !d3d) { logf("D3D11CreateDevice(WARP) 失败 hr=0x%08lX", (unsigned long)hr); return false; }
    IDXGIDevice* dxgiDev = nullptr;
    d3d->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgiDev);
    ID2D1Factory1* fac = nullptr;
    D2D1CreateFactory(D2D1_FACTORY_TYPE_SINGLE_THREADED, __uuidof(ID2D1Factory1), nullptr, (void**)&fac);
    ID2D1Device* d2dDev = nullptr;
    if (fac) fac->CreateDevice(dxgiDev, &d2dDev);
    ID2D1DeviceContext* d2dCtx = nullptr;
    if (d2dDev) d2dDev->CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS_NONE, &d2dCtx);
    if (!d2dCtx) { logf("私有 D2D 上下文创建失败"); return false; }

    void** vt = *(void***)d2dCtx;
    HMODULE hD2D1 = GetModuleHandleW(L"d2d1.dll");
    void* pBeg = vt[48];  // BeginDraw (0x180)
    void* pEnd = vt[49];  // EndDraw (0x188)
    void* pFlu = vt[42];  // Flush (0x150)
    void* pSet = vt[74];  // SetTarget (0x250)
    logf("D2D1 vtable base=%p d2d1.dll=%p Begin=%p End=%p Flush=%p SetTarget=%p",
         (void*)vt, (void*)hD2D1, pBeg, pEnd, pFlu, pSet);

    // Also learn Present (slot 8) and GetDevice (slot 7) from a real IDXGISwapChain on our WARP device
    WNDCLASSEXW wc = {}; wc.cbSize = sizeof(wc); wc.lpfnWndProc = DefWindowProcW;
    wc.hInstance = (HINSTANCE)g_self_module; wc.lpszClassName = L"LG_D2D_HiddenHostWnd";
    RegisterClassExW(&wc);
    HWND hwnd = CreateWindowExW(0, wc.lpszClassName, L"", WS_OVERLAPPEDWINDOW, 0, 0, 64, 64,
                                nullptr, nullptr, wc.hInstance, nullptr);
    DXGI_SWAP_CHAIN_DESC scd = {};
    scd.BufferDesc.Width = 64; scd.BufferDesc.Height = 64;
    scd.BufferDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM; scd.BufferCount = 2;
    scd.SampleDesc.Count = 1; scd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL; scd.Windowed = TRUE; scd.OutputWindow = hwnd;
    IDXGISwapChain* tsc = nullptr;
    ID3D11Device* swapD3d = nullptr;
    ID3D11DeviceContext* swapCtx = nullptr;
    D3D11CreateDeviceAndSwapChain(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                                  nullptr, 0, D3D11_SDK_VERSION, &scd, &tsc, &swapD3d, nullptr, &swapCtx);
    void* pPresent = nullptr;
    if (tsc) {
        void** svt = *(void***)tsc;
        pPresent = svt[8];
    }
    if (swapCtx) swapCtx->Release();
    if (swapD3d) swapD3d->Release();

    int ok = 0;
    if (MH_CreateHook(pBeg, (LPVOID)&hkBeginDrawVoid, (LPVOID*)&fpBeginDraw) == MH_OK &&
        MH_EnableHook(pBeg) == MH_OK) ok++;
    if (MH_CreateHook(pEnd, (LPVOID)&hkEndDraw, (LPVOID*)&fpEndDraw) == MH_OK &&
        MH_EnableHook(pEnd) == MH_OK) ok++;
    if (MH_CreateHook(pFlu, (LPVOID)&hkFlush, (LPVOID*)&fpFlush) == MH_OK &&
        MH_EnableHook(pFlu) == MH_OK) ok++;
    if (MH_CreateHook(pSet, (LPVOID)&hkSetTarget, (LPVOID*)&fpSetTarget) == MH_OK &&
        MH_EnableHook(pSet) == MH_OK) ok++;
    if (pPresent && MH_CreateHook(pPresent, (LPVOID)&hkPresent, (LPVOID*)&fpPresent) == MH_OK &&
        MH_EnableHook(pPresent) == MH_OK) ok++;

    logf("MinHook 挂载完成 成功=%d/5 PresentFn=%p", ok, pPresent);

    if (tsc) { tsc->Release(); }
    if (hwnd) DestroyWindow(hwnd);
    if (d2dCtx) d2dCtx->Release();
    if (d2dDev) d2dDev->Release();
    if (fac) fac->Release();
    if (dxgiDev) dxgiDev->Release();
    // Keep our reference to d3d (BGRA device) as g_dev initial fallback for pipeline creation
    g_dev = d3d;
    return ok >= 3;
}

static DWORD WINAPI boot(LPVOID)
{
    // Release any inherited refcount? Keep module loaded via normal refcount (LoadLibrary holds +1).
    g_logFile = CreateFileA("C:\\Windows\\Temp\\dwm-d2d-pass.log", GENERIC_WRITE,
                            FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, CREATE_ALWAYS,
                            FILE_ATTRIBUTE_NORMAL, nullptr);
    InitializeCriticalSection(&g_seenLock);
    read_cfg();
    logf("==== D2D 载荷 boot 启动 pid=%lu mode=%d target=%d ====",
         (unsigned long)GetCurrentProcessId(), g_cfg.mode, g_cfg.target);
    if (!install_hooks()) {
        logf("钩子安装失败，保持空转（可调用 DwmD2dUnload 卸载）");
    }
    // Main heartbeat/status loop (low frequency, file-based log only)
    while (InterlockedCompareExchange(&g_unloading, 0, 0) == 0)
    {
        Sleep(1000);
        // Summary stats once every 10s
        static int sec = 0;
        if (++sec % 10 == 0)
        {
            EnterCriticalSection(&g_seenLock);
            logf("--- 10s 统计：已登记纹理数=%d ---", g_seenN);
            LeaveCriticalSection(&g_seenLock);
        }
    }
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE hinst, DWORD reason, LPVOID reserved)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_self_module = hinst;
        InitializeCriticalSection(&g_logLock);
        DisableThreadLibraryCalls(hinst);
        HANDLE t = CreateThread(nullptr, 0, boot, nullptr, 0, nullptr);
        if (t) CloseHandle(t);
    }
    return TRUE;
}
