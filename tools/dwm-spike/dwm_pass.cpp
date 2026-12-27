/*
 * 绘制载荷：在 dwm.exe 内定位 Direct3D 11 设备上下文，取得 CComposition::PreRender
 * 时刻当前绑定的渲染目标，并往该渲染目标拷入一条测试色带。
 *
 * 目的只是验证「能不能在 dwm 合成当前帧之前把自己的内容写进它的渲染目标」，
 * 这一步成立之后，才谈得上把玻璃的折射着色器搬进合成器内部。
 *
 * 设计约束：
 * 1. 跳板只做一件轻量的事——记录 this、置一次事件、在就绪后做一次区域拷贝；
 *    重量级的内存遍历放在独立线程，避免拖住 dwm 的合成线程。
 * 2. 绘制窗口有限（默认 3 秒、最多 180 次），到期自动停止，退出时不残留改动。
 * 3. 每一步都写日志并带 HRESULT，CI 据此断言。
 */

#define NOMINMAX
#include <windows.h>
#include <tlhelp32.h>
#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <cstdio>
#include <cstdarg>
#include <cstdint>
#include <cfloat>
#include <cmath>
#include <vector>
#include <algorithm>
#include <wchar.h>
#include <cstring>
#include <intrin.h>

#include "MinHook.h"

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")

#define CFG_PATH "C:\\Windows\\Temp\\dwm-hook-probe.txt"
#define LOG_PATH "C:\\Windows\\Temp\\dwm-pass.log"

static HANDLE g_log = INVALID_HANDLE_VALUE;
static volatile LONG g_hits = 0;
static volatile DWORD g_t0 = 0;
static volatile LONG g_framesDrawn = 0;
// 载荷自己在合成线程上绑定离屏渲染目标时置 1，避免把自绘目标误当成桌面合成目标。
static volatile LONG g_inPayload = 0;
// 合成线程当前是否正处在 CLegacySwapChain::Present(id2) 的函数体里（dcomp 的 29/45 表面呈现就发生在这段期间）。
static volatile LONG g_inLegacyPresent = 0;
static volatile LONG g_targetSwitches = 0;
static volatile LONG g_targetRejects = 0;
/// 最近一次跟随目标切换的触发来源（只用于日志定位：绑定槽位 / 跟随绑定 / 后备缓冲）。
static const char* g_switchSrc = "?";
/// 最近一次由「真实绑定事件」（挂钩的 OMSetRenderTargets 槽位，或交换链后备缓冲）驱动目标切换/投送的时刻（GetTickCount）。
/// 这两类事件才是 DWM 当前呈现路径的直接证据；g_ctx 上读到的绑定可能是卸载阶段留下的残留绑定
/// （例如全屏翻转窗关闭后，翻转窗的交换链缓冲仍留在上下文上，而桌面已切回主交换链缓冲），
/// 因此「跟随绑定」只能在没有新鲜真实绑定事件时兜底，不能压过它们，否则会把自持目标拽回不再上屏的旧缓冲。
static volatile LONG g_lastRealBindTick = 0;
/// dwm 内新建 D3D11 设备的次数：换壁纸后 DWM 会重建呈现设备，新上下文的绑定要重新挂钩。
static volatile LONG g_deviceCreates = 0;
// 待切换的 DWM 桌面渲染目标：在挂钩回调里只登记并加引用，等下一次合成线程进入 PostRender 时再切换，避免在 DWM 绑定目标的调用中途释放资源。
static ID3D11Texture2D* g_pendingTarget = nullptr;
static D3D11_TEXTURE2D_DESC g_pendingDesc = {};
static volatile LONG g_hasPendingTarget = 0;
static volatile LONG g_ready = 0;
// 图形设备被移除（DXGI_ERROR_DEVICE_REMOVED）后置 1：旧设备上的资源全部作废，等新上下文被重新捕获。
static volatile LONG g_devLost = 0;
static volatile LONG g_stop = 0;
// 崩溃定位：记录当前执行阶段；配合 payload_veh 判断崩溃发生在哪一步。
static volatile const char* g_stage = "boot";
#define STAGE(x) (g_stage = (x))
static HANDLE g_firstHit = nullptr;
static void* g_self = nullptr;

static HMODULE g_d3d11 = nullptr;
// 虚表不一定位于 d3d11.dll：硬件驱动会把自己实现的虚表放在别的模块里，
// 因此按「模块 + 模块内偏移」成对记录，而不是只记偏移。
static HMODULE g_refCtxMod = nullptr;
static uintptr_t g_refCtxRva = 0;
static HMODULE g_refDevMod = nullptr;
static uintptr_t g_refDevRva = 0;

static ID3D11DeviceContext* g_ctx = nullptr;

/// 跳板在进入绘制类方法时备份的原始 rdx/r8：OMSetRenderTargets 系列的视图数量与视图数组指针。
extern "C" { ULONG_PTR g_slotArg0 = 0; ULONG_PTR g_slotArg1 = 0; ULONG_PTR g_slotArg2 = 0; ULONG_PTR g_slotArg3 = 0; ULONG_PTR g_slotArg4 = 0; }
static ID3D11Device* g_dev = nullptr;
// 载荷在本进程内就能直接以 ID3D11Device 的接口方法调用找到的对象，
// 因此不需要按槽位跨进程调用：候选设备逐个取立即上下文，谁的渲染目标可用就用谁。
// dwm 自己那台设备可能由硬件驱动实现，也可能是 Basic Render Driver（WARP）实现，
// 两者虚表不同；因此两种参考设备都建一台，按各自的虚表分别收集候选。
static void* g_refDevVts[2] = {};
static int g_refDevVtCount = 0;
static ID3D11DeviceContext* g_ctxs[16] = {};
static int g_ctxCount = 0;
static int g_ctxIndex = 0;
static ID3D11Texture2D* g_rtTex = nullptr;
static ID3D11Texture2D* g_band = nullptr;
static D3D11_TEXTURE2D_DESC g_rtDesc = {};
// 真机防闪烁：主合成画布（干净模糊源，绝不写入）与最近一次绑定的精确屏幕尺寸后备缓冲（即将上屏的目标）。
static ID3D11Texture2D* g_cleanMasterTex = nullptr;
static volatile LONG g_cleanMasterTick = 0;
static ID3D11Texture2D* g_lastScreenBbTex = nullptr;
static volatile LONG g_lastScreenBbTick = 0;
static volatile LONG g_prePresentDrawTick = 0;
static volatile LONG g_prePresentDrawCount = 0;
static int g_bandX = 0;
static int g_bandY = 0;

// 跳板由汇编定义，符号不带 C++ 修饰，必须按 C 链接名声明。
extern "C" {
void* g_trampoline = nullptr;
void DwmPassThunk(void);
void DwmAfterThunk8(void);
void DwmAfterThunk2(void);
void DwmAfterThunk29(void);
void DwmAfterThunk45(void);
void* g_presentTrampoline = nullptr;
void DwmPresentThunk(void);
void* g_discTramp2 = nullptr;
void* g_discTramp3 = nullptr;
void* g_discTramp4 = nullptr;
void* g_discTramp5 = nullptr;
void* g_discTramp6 = nullptr;
void* g_discTramp7 = nullptr;
void* g_discTramp8 = nullptr;
void* g_d2dTramp = nullptr;
void DwmD2dHk(void);
void* g_dxgiPresentTramp = nullptr;   // 交换链 Present 实现（D2D 冲刷之后的真正翻转移交）跳板
static void* g_dxgiSwapchain = nullptr;   // 已挂钩的 DXGI 交换链对象（IDXGISwapChain*）
void* g_innerPresentTramp = nullptr;   // Present 包装内部转调的真正实现跳板（动态定位）
void* g_innerPresentRet = nullptr;     // 内部 Present 实现原本的返回地址（返回跳板用）
void DwmDxgiPresentThunk(void);
extern "C" void DwmDxgiPresentTick(void* swapchain);
static void try_hook_dxgi_present(void* comboThis);
extern "C" void DwmInnerPresentPreTick(void);
extern "C" void DwmInnerPresentPostTick(void);
void DwmInnerPresentThunk(void);
void DwmInnerPresentReturnThunk(void);
void* g_discTramp9 = nullptr;
void* g_discTramp10 = nullptr;
void* g_discTramp11 = nullptr;
void* g_discTramp12 = nullptr;
void* g_discTramp13 = nullptr;
void* g_discTramp14 = nullptr;
void* g_discTramp15 = nullptr;
void* g_discTramp16 = nullptr;
void* g_discTramp17 = nullptr;
void* g_discTramp18 = nullptr;
void* g_discTramp19 = nullptr;
void* g_discTramp20 = nullptr;
void* g_discTramp21 = nullptr;
void* g_discTramp22 = nullptr;
void* g_discTramp23 = nullptr;
void* g_discTramp24 = nullptr;
void* g_discTramp25 = nullptr;
void* g_discTramp26 = nullptr;
void* g_discTramp27 = nullptr;
void* g_discTramp28 = nullptr;
void* g_discTramp29 = nullptr;
void* g_discTramp30 = nullptr;
void* g_discTramp31 = nullptr;
void* g_discTramp32 = nullptr;
void* g_discTramp33 = nullptr;
void* g_discTramp34 = nullptr;
void* g_discTramp35 = nullptr;
void* g_discTramp36 = nullptr;
void* g_discTramp37 = nullptr;
void* g_discTramp38 = nullptr;
void* g_discTramp39 = nullptr;
void* g_discTramp40 = nullptr;
void* g_discTramp41 = nullptr;
void* g_discTramp42 = nullptr;
void* g_discTramp43 = nullptr;
void* g_discTramp44 = nullptr;
void* g_discTramp45 = nullptr;
void* g_discTramp46 = nullptr;
void* g_discTramp47 = nullptr;
void* g_discTramp48 = nullptr;
void* g_discTramp49 = nullptr;
void* g_discTramp50 = nullptr;
void* g_discTramp51 = nullptr;
void* g_discTramp52 = nullptr;
void* g_discTramp53 = nullptr;
void* g_discTramp54 = nullptr;
void* g_discTramp55 = nullptr;
void* g_discTramp56 = nullptr;
void* g_discTramp57 = nullptr;
void* g_discTramp58 = nullptr;
void* g_discTramp59 = nullptr;
void* g_discTramp60 = nullptr;
void* g_discTramp61 = nullptr;
void* g_discTramp62 = nullptr;
void* g_discTramp63 = nullptr;
void* g_discTramp64 = nullptr;
void* g_discTramp65 = nullptr;
void* g_discTramp66 = nullptr;
void* g_discTramp67 = nullptr;
void* g_discTramp68 = nullptr;
void DwmDiscThunk2(void);
void DwmDiscThunk3(void);
void DwmDiscThunk4(void);
void DwmDiscThunk5(void);
void DwmDiscThunk6(void);
void DwmDiscThunk7(void);
void DwmDiscThunk8(void);
void DwmDiscThunk9(void);
void DwmDiscThunk10(void);
void DwmDiscThunk11(void);
void DwmDiscThunk12(void);
void DwmDiscThunk13(void);
void DwmDiscThunk14(void);
void DwmDiscThunk15(void);
void DwmDiscThunk16(void);
void DwmDiscThunk17(void);
void DwmDiscThunk18(void);
void DwmDiscThunk19(void);
void DwmDiscThunk20(void);
void DwmDiscThunk21(void);
void DwmDiscThunk22(void);
void DwmDiscThunk23(void);
void DwmDiscThunk24(void);
void DwmDiscThunk25(void);
void DwmDiscThunk26(void);
void DwmDiscThunk27(void);
void DwmDiscThunk28(void);
void DwmDiscThunk29(void);
void DwmDiscThunk30(void);
void DwmDiscThunk31(void);
void DwmDiscThunk32(void);
void DwmDiscThunk33(void);
void DwmDiscThunk34(void);
void DwmDiscThunk35(void);
void DwmDiscThunk36(void);
void DwmDiscThunk37(void);
void DwmDiscThunk38(void);
void DwmDiscThunk39(void);
void DwmDiscThunk40(void);
void DwmDiscThunk41(void);
void DwmDiscThunk42(void);
void DwmDiscThunk43(void);
void DwmDiscThunk44(void);
void DwmDiscThunk45(void);
void DwmDiscThunk46(void);
void DwmDiscThunk47(void);
void DwmDiscThunk48(void);
void DwmDiscThunk49(void);
void DwmDiscThunk50(void);
void DwmDiscThunk51(void);
void DwmDiscThunk52(void);
void DwmDiscThunk53(void);
void DwmDiscThunk54(void);
void DwmDiscThunk55(void);
void DwmDiscThunk56(void);
void DwmDiscThunk57(void);
void DwmDiscThunk58(void);
void DwmDiscThunk59(void);
void DwmDiscThunk60(void);
void DwmDiscThunk61(void);
void DwmDiscThunk62(void);
void DwmDiscThunk63(void);
void DwmDiscThunk64(void);
void DwmDiscThunk65(void);
void DwmDiscThunk66(void);
void DwmDiscThunk67(void);
void DwmDiscThunk68(void);
ULONG_PTR g_presentArg1 = 0;
ULONG_PTR g_presentArg2 = 0;
static volatile LONG g_presentHits = 0;
static void* g_texVt = nullptr;
void* g_scTramp8 = nullptr;
void* g_scTramp22 = nullptr;
void DwmScThunk8(void);
void DwmScThunk22(void);
static volatile LONG g_scHits8 = 0;
static volatile LONG g_scHits22 = 0;
static volatile LONG g_scBandWrites = 0;
// 渲染目标切换后的一小段帧里打开「呈现探针」：逐帧比较交换链后备缓冲与自持目标上玻璃条带的同一像素。
static volatile LONG g_probeBurst = 0;
static volatile LONG g_presentId2 = 0;
static volatile LONG g_hookHits[96] = {};

static void* g_rtvVt = nullptr;
static volatile LONG g_ctxTid = 0;

// DWM 的立即上下文（g_ctx）不是线程安全的：dcomp 表面呈现线程、D2D 或其它回调线程
// 与合成线程并发对它下发 Copy/Flush/Map 会破坏 Intel 驱动的用户态命令流（igd10um64xe 内 C0000005），
// 导致 dwm.exe 崩溃重启（屏幕黑一下 + 夜间模式颜色矩阵丢失）。
// 所有触碰 g_ctx 的载荷函数必须先经过 on_ctx_thread() 门禁，回读一律在单线程内串行且带 g_inPayload 保护。
static bool on_ctx_thread()
{
    const LONG ctid = InterlockedCompareExchange(&g_ctxTid, 0, 0);
    return ctid != 0 && GetCurrentThreadId() == (DWORD)ctid;
}

// 上下文捕获跳板与各自保存的原实现地址（方案与汇编中的 g_ctxOrigNN 对应）。
void DwmCtxThunk12(void);
void DwmCtxThunk13(void);
void DwmCtxThunk33(void);
void DwmCtxThunk34(void);
void* g_ctxOrig12 = nullptr;
void* g_ctxOrig13 = nullptr;
void* g_ctxOrig33 = nullptr;
void* g_ctxOrig34 = nullptr;
void* g_ctxOrig46 = nullptr;
void* g_ctxOrig47 = nullptr;
void* g_ctxOrig57 = nullptr;
void DwmCtxThunk46(void);
void DwmCtxThunk47(void);
void DwmCtxThunk57(void);
}

static void logf(const char* fmt, ...)
{
    if (g_log == INVALID_HANDLE_VALUE) return;
    char body[1024];
    va_list ap;
    va_start(ap, fmt);
    int blen = vsnprintf(body, sizeof(body) - 2, fmt, ap);
    va_end(ap);
    if (blen < 0) return;
    if (blen > (int)sizeof(body) - 2) blen = (int)sizeof(body) - 2;
    // 每行带毫秒时间戳：排查「换壁纸后某条链路何时停摆」时必须能和 E2E 的脚本时间线对齐。
    SYSTEMTIME st;
    GetLocalTime(&st);
    char buf[1100];
    int len = snprintf(buf, sizeof(buf) - 2, "%02u:%02u:%02u.%03u ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    if (len < 0) len = 0;
    if ((size_t)len + (size_t)blen > sizeof(buf) - 2) blen = (int)(sizeof(buf) - 2 - (size_t)len);
    memcpy(buf + len, body, (size_t)blen);
    len += blen;
    buf[len++] = '\r';
    buf[len++] = '\n';
    DWORD written = 0;
    WriteFile(g_log, buf, (DWORD)len, &written, nullptr);
}

static bool readable(const void* p, size_t len)
{
    MEMORY_BASIC_INFORMATION mbi;
    if (VirtualQuery(p, &mbi, sizeof(mbi)) != sizeof(mbi)) return false;
    if (mbi.State != MEM_COMMIT) return false;
    if (mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS)) return false;
    const DWORD ok = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY |
                     PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    if (!(mbi.Protect & ok)) return false;
    return (const unsigned char*)p + len <= (const unsigned char*)mbi.BaseAddress + mbi.RegionSize;
}

/// 取对象首字段所指虚表所属的模块与模块内偏移。
static bool vtable_of(void* obj, HMODULE* outMod, uintptr_t* outRva)
{
    if (outMod) *outMod = nullptr;
    if (outRva) *outRva = 0;
    if (!readable(obj, sizeof(void*))) return false;

    void* vt = *(void**)obj;
    if (!vt) return false;

    HMODULE mod = nullptr;
    if (!GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            (LPCSTR)vt, &mod) || !mod)
    {
        return false;
    }

    if (outMod) *outMod = mod;
    if (outRva) *outRva = (uintptr_t)vt - (uintptr_t)mod;
    return true;
}


static void add_reference(D3D_DRIVER_TYPE type, const char* label)
{
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;

    HRESULT hr = D3D11CreateDevice(nullptr, type, nullptr, 0, nullptr, 0,
                                   D3D11_SDK_VERSION, &dev, &fl, &ctx);
    if (SUCCEEDED(hr) && dev)
    {
        void* vt = *(void**)dev;
        if (vt && g_refDevVtCount < 2)
        {
            g_refDevVts[g_refDevVtCount++] = vt;
        }
        logf("ref %s hr=0x%08lX vt=%p", label, (unsigned long)hr, vt);
    }
    else
    {
        logf("ref %s 创建失败 hr=0x%08lX", label, (unsigned long)hr);
    }

    if (ctx) ctx->Release();
    if (dev) dev->Release();
}

static void make_reference()
{
    // 只需要设备的虚表：载荷与 dwm 同进程，虚表地址可直接比较，
    // 因此按虚表指针在堆里找设备对象，再直接调用其接口方法取立即上下文。
    add_reference(D3D_DRIVER_TYPE_HARDWARE, "hardware");
    add_reference(D3D_DRIVER_TYPE_WARP, "warp");
}


/// 判断候选地址是否真的是一台 D3D11 设备：虚表本身可读，且前三个方法
/// （QueryInterface / AddRef / Release）都落在同一个模块的可执行段里。
/// 堆上也可能出现「某个字段恰好等于虚表指针」的普通内存，直接按其方法调用会崩掉工作线程。
static bool looks_like_device(void* p, void* wantVt)
{
    if (!readable(p, sizeof(void*))) return false;
    if (*(void**)p != wantVt) return false;
    if (!readable(wantVt, 3 * sizeof(void*))) return false;

    void** vt = (void**)wantVt;
    HMODULE vtMod = nullptr;
    if (!GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            (LPCSTR)vt, &vtMod) || !vtMod)
    {
        return false;
    }

    for (int i = 0; i < 3; i++)
    {
        HMODULE m = nullptr;
        if (!GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                (LPCSTR)vt[i], &m) || !m)
        {
            return false;
        }
        if (m != vtMod) return false;
    }

    return true;
}

/// 按虚表指针收集所有候选设备对象：载荷与 dwm 同进程，
/// 不同适配器上可能同时存在多台设备，渲染目标只在其中一台的立即上下文里有绑定，
/// 因此要把候选全部取出，由渲染线程逐个试。
static int collect_objects(void* wantVt, void** out, int max)
{
    if (!wantVt || !out || max <= 0) return 0;

    SYSTEM_INFO si;
    GetSystemInfo(&si);
    const unsigned char* addr = (const unsigned char*)si.lpMinimumApplicationAddress;
    const unsigned char* maxAddr = (const unsigned char*)si.lpMaximumApplicationAddress;
    int found = 0;

    while (addr < maxAddr && found < max)
    {
        MEMORY_BASIC_INFORMATION mbi;
        if (VirtualQuery(addr, &mbi, sizeof(mbi)) != sizeof(mbi)) break;
        addr = (const unsigned char*)mbi.BaseAddress + mbi.RegionSize;
        if (mbi.State != MEM_COMMIT) continue;
        if (mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS)) continue;
        const DWORD ok = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY |
                         PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
        if (!(mbi.Protect & ok)) continue;
        if (mbi.Type == MEM_MAPPED || mbi.Type == MEM_IMAGE) continue;

        const unsigned char* p = (const unsigned char*)mbi.BaseAddress;
        const unsigned char* end = p + mbi.RegionSize - sizeof(void*);
        for (; p <= end; p += sizeof(void*))
        {
            if (*(const unsigned char* const*)p != (const unsigned char*)wantVt) continue;
            if (!looks_like_device((void*)p, wantVt)) continue;
            out[found++] = (void*)p;
            if (found >= max) break;
        }
    }

    return found;
}

/// 在 dwm 的可写内存里搜索「首字段等于目标虚表」的对象，返回对象地址。
static void* find_object(HMODULE wantMod, uintptr_t wantRva, const char* label)
{
    if (!wantMod || !wantRva) return nullptr;
    const unsigned char* want = (const unsigned char*)((uintptr_t)wantMod + wantRva);

    SYSTEM_INFO si;
    GetSystemInfo(&si);
    const unsigned char* addr = (const unsigned char*)si.lpMinimumApplicationAddress;
    const unsigned char* maxAddr = (const unsigned char*)si.lpMaximumApplicationAddress;
    int scanned = 0;

    while (addr < maxAddr)
    {
        MEMORY_BASIC_INFORMATION mbi;
        if (VirtualQuery(addr, &mbi, sizeof(mbi)) != sizeof(mbi)) break;
        addr = (const unsigned char*)mbi.BaseAddress + mbi.RegionSize;
        if (mbi.State != MEM_COMMIT) continue;
        if (mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS)) continue;
        const DWORD ok = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY |
                         PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
        if (!(mbi.Protect & ok)) continue;
        if (mbi.Type == MEM_MAPPED || mbi.Type == MEM_IMAGE) continue;

        const unsigned char* p = (const unsigned char*)mbi.BaseAddress;
        const unsigned char* end = p + mbi.RegionSize - sizeof(void*);
        for (; p <= end; p += sizeof(void*))
        {
            if (*(const unsigned char* const*)p != want) continue;
            scanned++;
            void* candidate = (void*)p;
            // 候选对象的虚表必须再次可读且一致，排除堆上恰好存了同一个值的普通字段。
            HMODULE cmod = nullptr;
            uintptr_t crva = 0;
            if (!vtable_of(candidate, &cmod, &crva) || cmod != wantMod || crva != wantRva) continue;
            logf("%s 命中 @%p（扫描 %d 个候选）", label, candidate, scanned);
            return candidate;
        }
    }

    logf("%s 未命中（候选 %d 个）", label, scanned);
    return nullptr;
}

/// 由上下文跳板在 dwm 每次调用绘制类方法时进入：rcx 就是真实的 ID3D11DeviceContext。
/// 这里只做首次记录，不做任何跨线程操作。
static volatile LONG g_ctxHits[64] = {};

// 已知的桌面合成目标纹理（自持目标 + 更换过的目标 + 交换链后备缓冲），用于过滤资源复制探测。
static void* g_knownTex[24] = {};
static volatile LONG g_knownTexN = 0;
static void remember_known_tex(void* p)
{
    if (!p) return;
    const LONG n = InterlockedCompareExchange(&g_knownTexN, 0, 0);
    for (LONG i = 0; i < n; i++) if (g_knownTex[i] == p) return;
    if (n >= 24) return;
    g_knownTex[n] = p;
    InterlockedIncrement(&g_knownTexN);
}
// 候选整屏纹理：换壁纸后 DWM 可能新建 1920x1080 的上屏/中转纹理，登记并持有一个引用以便心跳回读采样。
static void* g_candTex[96] = {};
static volatile LONG g_candN = 0;
static void remember_cand_tex(void* p)
{
    if (!p) return;
    const LONG n = InterlockedCompareExchange(&g_candN, 0, 0);
    for (LONG i = 0; i < n && i < 96; i++) if (g_candTex[i] == p) return;
    if (n >= 96) return;
    ID3D11Texture2D* t = nullptr;
    if (FAILED(((IUnknown*)p)->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) || !t) return;
    D3D11_TEXTURE2D_DESC d = {};
    t->GetDesc(&d);
    if (d.Width != g_rtDesc.Width || (d.Height != g_rtDesc.Height && d.Height != 1080)) { t->Release(); return; }
    g_candTex[n] = p;
    InterlockedIncrement(&g_candN);
    logf("候选整屏纹理登记 #%ld：%p %ux%u fmt=%u", (long)(n + 1), p, d.Width, d.Height, (unsigned)d.Format);
}

static bool is_known_tex(const void* p)
{
    if (!p) return false;
    const LONG n = InterlockedCompareExchange(&g_knownTexN, 0, 0);
    for (LONG i = 0; i < n; i++) if (g_knownTex[i] == p) return true;
    return false;
}

static bool prepare(ID3D11RenderTargetView* bound);
static bool glass_switch_target(ID3D11RenderTargetView* rtv);
static void glass_register_target(ID3D11Texture2D* tex, const D3D11_TEXTURE2D_DESC& desc);
static void remember_cand_tex(void* p);
static void glass_trace_dump(const char* why);
// 最近一次触发目标切换判定的上下文（诊断：区分是 dwm 合成上下文还是其它上下文在绑定渲染目标）。
static void* g_slotBindCtx = nullptr;
// 每次登记目标切换时的命中序列：定位换壁纸后 DWM 是在帧内哪个阶段绑定新/旧目标的。
static void log_target_switch_context(const char* tag, void* tex, UINT w, UINT h);

// 已见过的精确屏幕尺寸后备缓冲（ID3D11Resource* 接口地址，仅作指针比对不重复 AddRef）：
// 出现至少 1 张后，回退路径拒绝切到高度多 32 行的中间合成画布，避免每帧跨尺寸重建管线。
static void* g_exactBbPool[16] = {};
static volatile LONG g_exactBbN = 0;
// 已见过的主画布（1472）资源接口地址池：供 Present 对象字段扫描比对。
static void* g_tallMasterPool[16] = {};
static volatile LONG g_tallMasterN = 0;

static UINT screen_metrics_width();
static UINT screen_metrics_height();

extern "C" void DwmCtxTick(void* self, int slot)
{
    if (!self || slot < 0 || slot >= 64) return;
    if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0) return;

    const LONG n = InterlockedIncrement(&g_ctxHits[slot]);
    if (n == 1)
    {
        logf("槽位 %d 首次命中（this=%p）", slot, self);
    }

    const ULONG_PTR numViews = g_slotArg0;
    const ULONG_PTR viewArray = g_slotArg1;

    const D3D11_DEVICE_CONTEXT_TYPE ctxType = ((ID3D11DeviceContext*)self)->GetType();

    if (!g_ctx && ctxType == D3D11_DEVICE_CONTEXT_IMMEDIATE)
    {
        const LONG relost = InterlockedExchange(&g_devLost, 0);
        g_ctx = (ID3D11DeviceContext*)self;
        g_ctxTid = (LONG)GetCurrentThreadId();
        InterlockedExchange(&g_ready, 1);
        logf("捕获到 dwm 的立即上下文 %p（来自槽位 %d，线程 %lu，视图数 %llu）%s",
             self, slot, (unsigned long)GetCurrentThreadId(), (unsigned long long)numViews,
             relost ? "（设备移除后重新捕获）" : "");
    }

    if (slot == 46 || slot == 47 || slot == 57)
    {
        // 资源复制探测：记录 DWM 把合成目标（或交换链缓冲）拷到哪张纹理、从哪张纹理拷出。
        // 参数位置：47 CopyResource(self,dst,src)；46 CopySubresourceRegion(self,dst,dstSub,dstX,dstY,dstZ,src,...) 第 7 个参数是 src；57 ResolveSubresource(self,dst,dstSub,src,...)。
        void* dst = (void*)g_slotArg0;
        void* src = slot == 46 ? (void*)g_slotArg4 : (slot == 47 ? (void*)g_slotArg1 : (void*)g_slotArg2);
        if ((uintptr_t)dst < 0x10000 || (uintptr_t)src < 0x10000) return;
        remember_cand_tex(dst);
        remember_cand_tex(src);
        if (slot == 46)
        {
            // 追踪 DWM 主合成画布（CopySubresourceRegion 的源）：DWM 持续把桌面合成画进它，载荷绝不往它写像素，
            // 因此它是玻璃模糊背景最干净的来源（不混入我们上一帧画的玻璃）。
            ID3D11Texture2D* mst = nullptr;
            if (SUCCEEDED(((IUnknown*)src)->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&mst)) && mst)
            {
                D3D11_TEXTURE2D_DESC md = {};
                mst->GetDesc(&md);
                const UINT scrW = screen_metrics_width(), scrH = screen_metrics_height();
                if (scrW > 0 && scrH > 0 && md.Width == scrW && md.Height > scrH && md.Height <= scrH + 64 &&
                    (md.Format == DXGI_FORMAT_B8G8R8A8_UNORM || md.Format == DXGI_FORMAT_R8G8B8A8_UNORM) &&
                    md.SampleDesc.Count == 1)
                {
                    if (g_cleanMasterTex != mst)
                    {
                        mst->AddRef();
                        ID3D11Texture2D* oldM = g_cleanMasterTex;
                        g_cleanMasterTex = mst;
                        if (oldM) oldM->Release();
                    }
                    InterlockedExchange(&g_cleanMasterTick, (LONG)GetTickCount());
                    {
                        LONG nTm = InterlockedCompareExchange(&g_tallMasterN, 0, 0);
                        bool fTm = false;
                        for (LONG i = 0; i < nTm && i < 16; i++) if (g_tallMasterPool[i] == src) fTm = true;
                        if (!fTm && nTm < 16) { g_tallMasterPool[nTm] = src; InterlockedIncrement(&g_tallMasterN); }
                    }
                }
                mst->Release();
            }
        }
        const bool dk = is_known_tex(dst), sk = is_known_tex(src);
        if (!dk && !sk) return;
        static struct { void* a; void* b; int slot; } seen[96] = {};
        static volatile LONG seenN = 0;
        const LONG sn = InterlockedCompareExchange(&seenN, 0, 0);
        for (LONG i = 0; i < sn && i < 96; i++) if (seen[i].slot == slot && seen[i].a == dst && seen[i].b == src) return;
        if (sn >= 96) { static volatile LONG over = 0; if (InterlockedIncrement(&over) <= 3) logf("资源复制记录已满，忽略后续 slot=%d", slot); return; }
        const LONG idx = InterlockedIncrement(&seenN) - 1;
        if (idx >= 96) return;
        seen[idx].slot = slot; seen[idx].a = dst; seen[idx].b = src;
        static volatile LONG copyLogs = 0;
        if (InterlockedIncrement(&copyLogs) > 48) return;
        ID3D11Texture2D* dt = nullptr; ID3D11Texture2D* st = nullptr;
        const bool dok = SUCCEEDED(((IUnknown*)dst)->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&dt)) && dt;
        const bool sok = SUCCEEDED(((IUnknown*)src)->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&st)) && st;
        D3D11_TEXTURE2D_DESC dd = {}, sd = {};
        if (dok) dt->GetDesc(&dd);
        if (sok) st->GetDesc(&sd);
        logf("资源复制 slot=%d dst=%p(%s%ux%u fmt=%u 已知=%d) src=%p(%s%ux%u fmt=%u 已知=%d)",
             slot, dst, dok ? "" : "非纹理 ", dok ? dd.Width : 0u, dok ? dd.Height : 0u, dok ? (unsigned)dd.Format : 0u, dk ? 1 : 0,
             src, sok ? "" : "非纹理 ", sok ? sd.Width : 0u, sok ? sd.Height : 0u, sok ? (unsigned)sd.Format : 0u, sk ? 1 : 0);
        if (dt) dt->Release();
        if (st) st->Release();
        return;
    }
    // 绑定渲染目标的那一刻参数里就有视图数组，直接取用，比事后再问上下文更可靠。
    if (slot != 33 && slot != 34) return;
    if (!viewArray || numViews < 1) return;
    if (g_ctx && self != (void*)g_ctx)
    {
        // 延迟上下文等非立即上下文：仅探测其绑定的目标，记录去重后的候选纹理。
        static void* seen[12] = {};
        static int seenCount = 0;
        static volatile LONG otherCtx = 0;
        ID3D11RenderTargetView* rtv = *(ID3D11RenderTargetView**)viewArray;
        if (rtv)
        {
            ID3D11Resource* ores = nullptr;
            rtv->GetResource(&ores);
            ID3D11Texture2D* otex = nullptr;
            if (ores && SUCCEEDED(ores->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&otex)) && otex)
            {
                bool known = false;
                for (int i = 0; i < seenCount; i++) if (seen[i] == otex) { known = true; break; }
                if (!known && seenCount < 12)
                {
                    seen[seenCount++] = otex;
                    D3D11_TEXTURE2D_DESC od = {};
                    otex->GetDesc(&od);
                    logf("其他上下文绑定目标 #%d：tex=%p %ux%u fmt=%u 采样=%u 上下文=%p 类型=%d",
                         seenCount, otex, od.Width, od.Height, (unsigned)od.Format, od.SampleDesc.Count, self, (int)ctxType);
                }
                otex->Release();
            }
            if (ores) ores->Release();
        }
        const LONG oc = InterlockedIncrement(&otherCtx);
        if (oc <= 8)
            logf("其他上下文 %p（当前 %p，槽位 %d，视图数 %llu，类型 %d）", self, g_ctx, slot,
                 (unsigned long long)numViews, (int)ctxType);
        return;
    }

    ID3D11RenderTargetView* rtv = *(ID3D11RenderTargetView**)viewArray;
    if (!rtv) return;

    // 记录最近一次在立即上下文上绑定的精确屏幕尺寸后备缓冲（排除 1472 高的中间画布）。
    {
        ID3D11Resource* bRes = nullptr;
        rtv->GetResource(&bRes);
        if (bRes)
        {
            ID3D11Texture2D* bTex = nullptr;
            if (SUCCEEDED(bRes->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&bTex)) && bTex)
            {
                D3D11_TEXTURE2D_DESC bd = {};
                bTex->GetDesc(&bd);
                const UINT scrW = screen_metrics_width(), scrH = screen_metrics_height();
                if (scrW > 0 && bd.Width == scrW && bd.Height == scrH && bd.SampleDesc.Count == 1 &&
                    (bd.Format == DXGI_FORMAT_B8G8R8A8_UNORM || bd.Format == DXGI_FORMAT_R8G8B8A8_UNORM) &&
                    bTex != g_cleanMasterTex)
                {
                    LONG nEx = InterlockedCompareExchange(&g_exactBbN, 0, 0);
                    bool foundEx = false;
                    for (LONG i = 0; i < nEx && i < 16; i++) if (g_exactBbPool[i] == bRes) foundEx = true;
                    if (!foundEx && nEx < 16) { g_exactBbPool[nEx] = bRes; InterlockedIncrement(&g_exactBbN); }

                    if (g_lastScreenBbTex != bTex)
                    {
                        bTex->AddRef();
                        ID3D11Texture2D* oldB = g_lastScreenBbTex;
                        g_lastScreenBbTex = bTex;
                        if (oldB) oldB->Release();
                    }
                    InterlockedExchange(&g_lastScreenBbTick, (LONG)GetTickCount());
                }
                bTex->Release();
            }
            bRes->Release();
        }
    }

    // PrePresent 模式活跃时不再按任意 OMSetRenderTargets 切换自持目标（这是 36 次/秒多目标互切的根源）。
    if (g_prePresentDrawTick != 0 && (DWORD)(GetTickCount() - (DWORD)g_prePresentDrawTick) < 1000)
        return;

    if (g_rtTex)
    {
        // DWM 更换桌面呈现目标（换壁纸、呈现链重建）时跟随切换，否则载荷会继续画进
        // 已经不再显示的旧纹理，表现为玻璃突然消失。
        g_switchSrc = "绑定槽位";
        g_slotBindCtx = self;
        if (glass_switch_target(rtv))
            InterlockedExchange(&g_lastRealBindTick, (LONG)GetTickCount());
        return;
    }

    rtv->AddRef();
    if (!prepare(rtv))
    {
        logf("用绑定参数准备渲染目标失败");
        if (g_dev) { g_dev->Release(); g_dev = nullptr; }
    }
}

/// 把设备上下文虚表里的若干槽位改指向捕获跳板：虚表是只读页，先临时放开写权限。
/// 直接挂钩「绘制类方法」的实现地址，而不是改写虚表：
/// 同一适配器的所有上下文共享同一批实现函数，因此 dwm 自己的上下文调用时
/// 也会走到跳板，rcx 就是它真实的 ID3D11DeviceContext。
static void hook_context_slots(ID3D11DeviceContext* ctx)
{
    if (!ctx) return;
    void** vt = *(void***)ctx;

    struct { int slot; void* thunk; void** tramp; } items[] = {
        { 12, (void*)&DwmCtxThunk12, &g_ctxOrig12 },
        { 13, (void*)&DwmCtxThunk13, &g_ctxOrig13 },
        { 33, (void*)&DwmCtxThunk33, &g_ctxOrig33 },
        { 34, (void*)&DwmCtxThunk34, &g_ctxOrig34 },
        // 资源复制/解析槽位：用于发现合成目标究竟被拷到哪里去上屏。
        { 46, (void*)&DwmCtxThunk46, &g_ctxOrig46 },
        { 47, (void*)&DwmCtxThunk47, &g_ctxOrig47 },
        { 57, (void*)&DwmCtxThunk57, &g_ctxOrig57 },
    };

    for (auto& it : items)
    {
        void* fn = vt[it.slot];
        if (!fn)
        {
            logf("槽位 %d 没有实现地址", it.slot);
            continue;
        }

        MH_STATUS st = MH_CreateHook(fn, it.thunk, it.tramp);
        if (st != MH_OK)
        {
            logf("槽位 %d 挂接失败 st=%d", it.slot, (int)st);
            continue;
        }

        st = MH_EnableHook(fn);
        logf("槽位 %d 已挂接 %p（跳板 %p，启用 %d）", it.slot, fn, *it.tramp, (int)st);
    }

}

/// DWM 在换壁纸等时机可能重建呈现用的 D3D11 设备：新设备的上下文实现地址与旧设备不同，
/// 之前挂在旧地址上的槽位收不到它的绑定，玻璃就会一直画进已经不上屏的旧目标。
/// 这里在 dwm 进程内挂住 D3D11CreateDevice，新设备一建出来就把它的上下文槽位一并挂上。
typedef HRESULT (WINAPI* D3D11CreateDeviceFn)(IDXGIAdapter*, D3D_DRIVER_TYPE, HMODULE, UINT,
    const D3D_FEATURE_LEVEL*, UINT, UINT, ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);
static D3D11CreateDeviceFn g_createDeviceOrig = nullptr;

static HRESULT WINAPI D3D11CreateDeviceThunk(IDXGIAdapter* adapter, D3D_DRIVER_TYPE driverType, HMODULE software,
    UINT flags, const D3D_FEATURE_LEVEL* levels, UINT levelCount, UINT sdkVersion,
    ID3D11Device** device, D3D_FEATURE_LEVEL* outLevel, ID3D11DeviceContext** context)
{
    const HRESULT hr = g_createDeviceOrig(adapter, driverType, software, flags, levels, levelCount, sdkVersion,
                                          device, outLevel, context);
    const LONG n = InterlockedIncrement(&g_deviceCreates);
    if (n <= 12)
        logf("D3D11CreateDevice 第 %ld 次 驱动=%d 标志=0x%x hr=0x%08lX 上下文=%p", (long)n, (int)driverType,
             flags, (unsigned long)hr, (context && *context) ? (void*)*context : nullptr);
    if (SUCCEEDED(hr) && context && *context)
    {
        hook_context_slots(*context);
        logf("新建设备的上下文槽位已挂接 %p", (void*)*context);
    }
    return hr;
}

/// 只能在 dwm 的合成线程上调用：立即上下文不是线程安全的，
/// 从工作线程访问会与 dwm 自身的绘制并发，可能直接崩掉桌面。
// 诊断：钩住设备 CreateTexture2D，登记所有 1920 宽、带渲染目标/着色器资源用途的大纹理，
// 以便心跳时回读像素，找出换壁纸后真正上屏的那张纹理（它可能从不参与我们已挂钩的复制/绑定路径）。
static bool safe_read_ptr(const void* p, void* out);
typedef HRESULT (STDMETHODCALLTYPE *CreateTex2DFn)(ID3D11Device*, const D3D11_TEXTURE2D_DESC*, const D3D11_SUBRESOURCE_DATA*, ID3D11Texture2D**);
static CreateTex2DFn g_createTex2DOrig = nullptr;
static HRESULT STDMETHODCALLTYPE DwmCreateTex2DThunk(ID3D11Device* self, const D3D11_TEXTURE2D_DESC* desc, const D3D11_SUBRESOURCE_DATA* init, ID3D11Texture2D** ppTex)
{
    const HRESULT hr = g_createTex2DOrig(self, desc, init, ppTex);
    if (SUCCEEDED(hr) && ppTex && *ppTex && desc && desc->Width >= 1900 && desc->Height >= 1000)
    {
        static volatile LONG texLogs = 0;
        if (InterlockedIncrement(&texLogs) <= 60)
            logf("创建大纹理 %ux%u fmt=%u 绑定=0x%X 用途=0x%X 池=%u 采样=%u 质量=%u -> %p",
                 desc->Width, desc->Height, (unsigned)desc->Format, (unsigned)desc->BindFlags, (unsigned)desc->Usage,
                 (unsigned)desc->MiscFlags, desc->SampleDesc.Count, desc->SampleDesc.Quality, (void*)*ppTex);
        remember_cand_tex(*ppTex);
    }
    return hr;
}
// PSSetShaderResources（slot 8）普通 C 钩子：记录合成尾段被当 SRV 采样的精确 1440 纹理。
typedef void (STDMETHODCALLTYPE *PssetSrvFn)(void* self, UINT StartSlot, UINT NumViews, ID3D11ShaderResourceView* const* ppSRV);
static PssetSrvFn g_pssetSrvOrig = nullptr;
static ID3D11Texture2D* g_srvPool[128] = {};
static DWORD g_srvPoolMs[128] = {};
static volatile LONG g_srvPoolN = 0;

static void STDMETHODCALLTYPE DwmPSSetSRVThunk(void* self, UINT StartSlot, UINT NumViews, ID3D11ShaderResourceView* const* ppSRV)
{
    if (g_pssetSrvOrig) g_pssetSrvOrig(self, StartSlot, NumViews, ppSRV);
    __try
    {
        if (!self || self != (void*)g_ctx || !g_ctx || !NumViews || !ppSRV) return;
        if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0) return;
        if (GetCurrentThreadId() != (DWORD)InterlockedCompareExchange(&g_ctxTid, 0, 0)) return;
        static DWORD s_lastSrvScan = 0;
        const DWORD srvNow = GetTickCount();
        if ((DWORD)(srvNow - s_lastSrvScan) < 20) return;
        s_lastSrvScan = srvNow;
        const UINT sw = screen_metrics_width(), sh = screen_metrics_height();
        if (!sw || !sh) return;
        const LONG prevIn = InterlockedExchange(&g_inPayload, 1);
        __try
        {
            const UINT lim = NumViews > 8 ? 8 : NumViews;
            for (UINT i = 0; i < lim; i++)
            {
                ID3D11ShaderResourceView* srv = ppSRV[i];
                if (!srv || (uintptr_t)srv < 0x10000) continue;
                ID3D11Resource* res = nullptr;
                srv->GetResource(&res);
                if (!res) continue;
                ID3D11Texture2D* t = nullptr;
                if (SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) && t)
                {
                    D3D11_TEXTURE2D_DESC d = {};
                    t->GetDesc(&d);
                    if (d.Width >= 1200 && d.Height >= 500 && d.Usage == D3D11_USAGE_DEFAULT)
                    {
                        bool found = false;
                        const LONG n = InterlockedCompareExchange(&g_srvPoolN, 0, 0);
                        for (LONG k = 0; k < n && k < 128; k++) if (g_srvPool[k] == t) { found = true; g_srvPoolMs[k] = GetTickCount(); break; }
                        if (!found)
                        {
                            const LONG pos = InterlockedIncrement(&g_srvPoolN) - 1;
                            if (pos < 128)
                            {
                                t->AddRef();
                                g_srvPool[pos] = t;
                                g_srvPoolMs[pos] = GetTickCount();
                                logf("SRV大尺寸纹理记录 #%ld：%p %ux%u usage=%u bind=0x%x misc=0x%x fmt=%u", (long)(pos + 1), (void*)t, d.Width, d.Height, (unsigned)d.Usage, (unsigned)d.BindFlags, (unsigned)d.MiscFlags, (unsigned)d.Format);
                            }
                        }
                    }
                    t->Release();
                }
                res->Release();
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER) {}
        InterlockedExchange(&g_inPayload, prevIn);
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
}

// 打开共享资源钩子（普通 C++ 原型 MinHook，直接调 trampoline）：捕获 DWM 为显示链打开的 NT 句柄共享表面。
typedef HRESULT (STDMETHODCALLTYPE *OpenSharedFn)(void* self, HANDLE hRes, REFIID riid, void** ppRes);
static OpenSharedFn g_openSharedOrig = nullptr;
static OpenSharedFn g_openShared1Orig = nullptr;

struct OpenSharedEnt { ID3D11Texture2D* tex; };
static ID3D11Texture2D* g_openSharedPool[128] = {};
static volatile LONG g_openSharedN = 0;

static void record_open_shared_tex(void* pRes)
{
    if (!pRes) return;
    __try
    {
        ID3D11Texture2D* t = nullptr;
        if (FAILED(((IUnknown*)pRes)->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) || !t) return;
        D3D11_TEXTURE2D_DESC d = {};
        t->GetDesc(&d);
        if (d.Width >= 1600 && d.Height >= 800)
        {
            static volatile LONG tot = 0;
            const LONG c = InterlockedIncrement(&tot);
            if (c <= 60) logf("OpenShared大尺寸纹理 #%ld：%p %ux%u usage=%u bind=0x%x misc=0x%x fmt=%u", (long)c, (void*)t, d.Width, d.Height, (unsigned)d.Usage, (unsigned)d.BindFlags, (unsigned)d.MiscFlags, (unsigned)d.Format);
        }
        t->Release();
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
}

static HRESULT STDMETHODCALLTYPE DwmOpenSharedThunk(void* self, HANDLE hRes, REFIID riid, void** ppRes)
{
    const HRESULT hr = g_openSharedOrig(self, hRes, riid, ppRes);
    if (SUCCEEDED(hr) && ppRes && *ppRes) record_open_shared_tex(*ppRes);
    return hr;
}
static HRESULT STDMETHODCALLTYPE DwmOpenShared1Thunk(void* self, HANDLE hRes, REFIID riid, void** ppRes)
{
    const HRESULT hr = g_openShared1Orig(self, hRes, riid, ppRes);
    if (SUCCEEDED(hr) && ppRes && *ppRes) record_open_shared_tex(*ppRes);
    return hr;
}
static void install_dxgi_swapchain_watch();

static void hook_open_shared_on_dev()
{
    if (!g_dev || !g_texVt) return;
    if (g_ctx)
    {
        void** vtc = *(void***)g_ctx;
        void* fnSrv = nullptr;
        if (safe_read_ptr((const char*)vtc + 8 * 8, &fnSrv) && fnSrv)
        {
            MH_STATUS cs = MH_CreateHook(fnSrv, (LPVOID)&DwmPSSetSRVThunk, (LPVOID*)&g_pssetSrvOrig);
            MH_STATUS es = cs == MH_OK ? MH_EnableHook(fnSrv) : cs;
            logf("PSSetShaderResources(槽8) 挂钩 目标=%p 创建=%d 启用=%d", fnSrv, (int)cs, (int)es);
        }
    }
    void* fn28 = nullptr;
    if (safe_read_ptr((const char*)g_texVt + 28 * 8, &fn28) && fn28)
    {
        MH_STATUS cs = MH_CreateHook(fn28, (LPVOID)&DwmOpenSharedThunk, (LPVOID*)&g_openSharedOrig);
        MH_STATUS es = cs == MH_OK ? MH_EnableHook(fn28) : cs;
        logf("OpenSharedResource 挂钩 目标=%p 创建=%d 启用=%d", fn28, (int)cs, (int)es);
    }
    ID3D11Device1* d1 = nullptr;
    if (SUCCEEDED(g_dev->QueryInterface(__uuidof(ID3D11Device1), (void**)&d1)) && d1)
    {
        void** vt1 = *(void***)d1;
        void* fn48 = nullptr;
        if (safe_read_ptr((const char*)vt1 + 48 * 8, &fn48) && fn48)
        {
            MH_STATUS cs = MH_CreateHook(fn48, (LPVOID)&DwmOpenShared1Thunk, (LPVOID*)&g_openShared1Orig);
            MH_STATUS es = cs == MH_OK ? MH_EnableHook(fn48) : cs;
            logf("OpenSharedResource1 挂钩 目标=%p 创建=%d 启用=%d", fn48, (int)cs, (int)es);
        }
        d1->Release();
    }}

// 被动监控 dxgi 三个 SwapChain 创建导出与 Present(8)/Present1(22)：确认 DWM 是否有任何 DXGI 交换链上屏。
typedef HRESULT (STDMETHODCALLTYPE *CreateScFn)(void* self, IUnknown* dev, DXGI_SWAP_CHAIN_DESC* desc, IDXGISwapChain** outSc);
typedef HRESULT (STDMETHODCALLTYPE *CreateScHwndFn)(void* self, IUnknown* dev, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1* desc, const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* out, IDXGISwapChain1** outSc);
typedef HRESULT (STDMETHODCALLTYPE *CreateScCompFn)(void* self, IUnknown* dev, const DXGI_SWAP_CHAIN_DESC1* desc, IDXGIOutput* out, IDXGISwapChain1** outSc);

static HRESULT STDMETHODCALLTYPE DwmScPresentThunk(void* self, UINT syncInterval, UINT flags);
static HRESULT STDMETHODCALLTYPE DwmScPresent1Thunk(void* self, UINT syncInterval, UINT flags, void* params);
typedef HRESULT (STDMETHODCALLTYPE *PresentScFn)(void* self, UINT syncInterval, UINT flags);
typedef HRESULT (STDMETHODCALLTYPE *Present1FullFn)(void* self, UINT syncInterval, UINT flags, void* params);
static CreateScFn g_csOrig = nullptr;
static CreateScHwndFn g_csHwndOrig = nullptr;
static CreateScCompFn g_csCompOrig = nullptr;
static PresentScFn g_scPresentOrig = nullptr;
static PresentScFn g_scPresent1Orig = nullptr;

static void hook_swapchain_present_vt(void* sc, const char* how, UINT w, UINT h, UINT fmt, UINT bufs, UINT se)
{
    static volatile LONG scN = 0;
    const LONG k = InterlockedIncrement(&scN);
    logf("DXGI交换链挂钩请求 %s #%ld：sc=%p %ux%u fmt=%u bufs=%u swapEffect=%u", how, (long)k, sc, w, h, fmt, bufs, se);
    if (!sc) return;
    void** vt = *(void***)sc;
    void* fnP = vt[8];
    void* fnP1 = vt[22];
    if (fnP)
    {
        MH_STATUS cs = MH_CreateHook(fnP, (LPVOID)&DwmScPresentThunk, (LPVOID*)&g_scPresentOrig);
        MH_STATUS es = (cs == MH_OK || cs == MH_ERROR_ALREADY_CREATED) ? MH_EnableHook(fnP) : cs;
        logf("交换链 Present(8) 挂钩 %p 创建=%d 启用=%d", fnP, (int)cs, (int)es);
    }
    if (fnP1 && fnP1 != fnP)
    {
        MH_STATUS cs = MH_CreateHook(fnP1, (LPVOID)&DwmScPresent1Thunk, (LPVOID*)&g_scPresent1Orig);
        MH_STATUS es = (cs == MH_OK || cs == MH_ERROR_ALREADY_CREATED) ? MH_EnableHook(fnP1) : cs;
        logf("交换链 Present1(22) 挂钩 %p 创建=%d 启用=%d", fnP1, (int)cs, (int)es);
    }
}

static bool glass_stamp_out_to(ID3D11Texture2D* dst);
static void stamp_one_dxgi_sc_pre(void* scp, const char* tag);
static HRESULT STDMETHODCALLTYPE DwmScPresentThunk(void* self, UINT syncInterval, UINT flags)
{
    stamp_one_dxgi_sc_pre(self, "Present8");
    const HRESULT hr = g_scPresentOrig(self, syncInterval, flags);
    static volatile LONG n = 0;
    const LONG c = InterlockedIncrement(&n);
    if (c <= 8 || c % 500 == 0) logf("DXGI Present(8) 命中 #%ld sc=%p sync=%u flags=0x%x hr=0x%08X", (long)c, self, syncInterval, flags, (unsigned)hr);
    return hr;
}
static HRESULT STDMETHODCALLTYPE DwmScPresent1Thunk(void* self, UINT syncInterval, UINT flags, void* params)
{
    stamp_one_dxgi_sc_pre(self, "Present1_22");
    const HRESULT hr = ((Present1FullFn)(void*)g_scPresent1Orig)(self, syncInterval, flags, params);
    static volatile LONG n1 = 0;
    const LONG c = InterlockedIncrement(&n1);
    if (c <= 8 || c % 500 == 0) logf("DXGI Present1(22) 命中 #%ld sc=%p sync=%u flags=0x%x hr=0x%08X", (long)c, self, syncInterval, flags, (unsigned)hr);
    return hr;
}
static HRESULT STDMETHODCALLTYPE DwmCreateScThunk(void* self, IUnknown* dev, DXGI_SWAP_CHAIN_DESC* desc, IDXGISwapChain** outSc)
{
    const HRESULT hr = g_csOrig(self, dev, desc, outSc);
    if (SUCCEEDED(hr) && outSc && *outSc && desc)
        hook_swapchain_present_vt(*outSc, "CreateSwapChain", desc->BufferDesc.Width, desc->BufferDesc.Height, (UINT)desc->BufferDesc.Format, desc->BufferCount, (UINT)desc->SwapEffect);
    return hr;
}
static HRESULT STDMETHODCALLTYPE DwmCreateScHwndThunk(void* self, IUnknown* dev, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1* desc, const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* out, IDXGISwapChain1** outSc)
{
    const HRESULT hr = g_csHwndOrig(self, dev, hwnd, desc, fs, out, outSc);
    if (SUCCEEDED(hr) && outSc && *outSc && desc)
        hook_swapchain_present_vt(*outSc, "CreateSwapChainForHwnd", desc->Width, desc->Height, (UINT)desc->Format, desc->BufferCount, (UINT)desc->SwapEffect);
    return hr;
}
static HRESULT STDMETHODCALLTYPE DwmCreateScCompThunk(void* self, IUnknown* dev, const DXGI_SWAP_CHAIN_DESC1* desc, IDXGIOutput* out, IDXGISwapChain1** outSc)
{
    const HRESULT hr = g_csCompOrig(self, dev, desc, out, outSc);
    if (SUCCEEDED(hr) && outSc && *outSc && desc)
        hook_swapchain_present_vt(*outSc, "CreateSwapChainForComp", desc->Width, desc->Height, (UINT)desc->Format, desc->BufferCount, (UINT)desc->SwapEffect);
    return hr;
}

static void install_dxgi_swapchain_watch()
{
    static volatile LONG done = 0;
    if (InterlockedCompareExchange(&done, 1, 0) != 0) return;
    HMODULE dxgi = GetModuleHandleA("dxgi.dll");
    if (!dxgi) dxgi = LoadLibraryA("dxgi.dll");
    if (!dxgi) return;
    void* p1 = (void*)GetProcAddress(dxgi, "CreateSwapChain");
    void* p2 = (void*)GetProcAddress(dxgi, "CreateSwapChainForHwnd");
    void* p3 = (void*)GetProcAddress(dxgi, "CreateSwapChainForComposition");
    if (p1) { MH_CreateHook(p1, (LPVOID)&DwmCreateScThunk, (LPVOID*)&g_csOrig); MH_EnableHook(p1); }
    if (p2) { MH_CreateHook(p2, (LPVOID)&DwmCreateScHwndThunk, (LPVOID*)&g_csHwndOrig); MH_EnableHook(p2); }
    if (p3) { MH_CreateHook(p3, (LPVOID)&DwmCreateScCompThunk, (LPVOID*)&g_csCompOrig); MH_EnableHook(p3); }
    logf("DXGI SwapChain 创建导出监控已安装 p1=%p p2=%p p3=%p", p1, p2, p3);
}


static void hook_create_texture2d()
{
    static volatile LONG state = 0;
    if (!g_dev || !g_texVt) return;
    if (InterlockedCompareExchange(&state, 1, 0) != 0) return;
    void* fn = nullptr;
    if (!safe_read_ptr((const char*)*(void**)g_dev + 0x28, &fn) || !fn)
    {
        logf("CreateTexture2D 挂钩：取设备虚表槽5失败");
        return;
    }
    MH_STATUS cs = MH_CreateHook(fn, (LPVOID)&DwmCreateTex2DThunk, (LPVOID*)&g_createTex2DOrig);
    MH_STATUS es = cs == MH_OK ? MH_EnableHook(fn) : cs;
    logf("CreateTexture2D 挂钩 目标=%p 创建=%d 启用=%d orig=%p", fn, (int)cs, (int)es, (void*)g_createTex2DOrig);
    hook_open_shared_on_dev();
}

static bool prepare(ID3D11RenderTargetView* bound)
{
    if (!g_ctx) return false;

    ID3D11RenderTargetView* rtv = bound;
    const bool owned = bound != nullptr;
    if (!g_rtvVt && rtv) g_rtvVt = *(void**)rtv;
    if (!rtv)
    {
        g_ctx->OMGetRenderTargets(1, &rtv, nullptr);
        if (!rtv)
        {
            logf("当前上下文没有绑定渲染目标");
            return false;
        }
    }

    ID3D11Resource* res = nullptr;
    rtv->GetResource(&res);
    if (owned) rtv->Release();
    if (!res)
    {
        logf("渲染目标取不到底层资源");
        return false;
    }

    if (FAILED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&g_rtTex)) || !g_rtTex)
    {
        logf("渲染目标不是 2D 纹理");
        res->Release();
        return false;
    }

    g_rtTex->GetDesc(&g_rtDesc);
    if (!g_texVt) g_texVt = *(void**)g_rtTex;
    logf("rt=%ux%u fmt=%u mip=%u array=%u sample=%ux%u",
         g_rtDesc.Width, g_rtDesc.Height, (unsigned)g_rtDesc.Format, g_rtDesc.MipLevels,
         g_rtDesc.ArraySize, g_rtDesc.SampleDesc.Count, g_rtDesc.SampleDesc.Quality);

    res->GetDevice(&g_dev);
    res->Release();
    {
        // DWM 可能用延迟上下文录制绘制命令再整包提交；延迟上下文的虚表实现地址与立即上下文不同，
        // 这里借同一设备创建一个探针延迟上下文，把它的渲染目标设置槽位也挂上以便发现真正的呈现目标。
        static bool deferredHooked = false;
        if (!deferredHooked && g_dev)
        {
            deferredHooked = true;
            ID3D11DeviceContext* def = nullptr;
            hook_create_texture2d();
            if (SUCCEEDED(g_dev->CreateDeferredContext(0, &def)) && def)
            {
                hook_context_slots(def);
                def->Release();
                logf("延迟上下文槽位挂钩完成");
            }
            else
            {
                logf("探针延迟上下文创建失败");
            }
        }
    }

    if (g_rtDesc.SampleDesc.Count > 1)
    {
        logf("多重采样渲染目标，本次不做写入");
        return false;
    }

    D3D11_TEXTURE2D_DESC bd = g_rtDesc;
    bd.Width = 640;
    bd.Height = 96;
    bd.MipLevels = 1;
    bd.ArraySize = 1;
    bd.Usage = D3D11_USAGE_DEFAULT;
    bd.BindFlags = 0;
    bd.CPUAccessFlags = 0;
    bd.MiscFlags = 0;
    bd.SampleDesc.Count = 1;
    bd.SampleDesc.Quality = 0;
    bd.Format = g_rtDesc.Format;
    if (g_rtDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM && g_rtDesc.Format != DXGI_FORMAT_R8G8B8A8_UNORM)
    {
        // 只有 8 位四通道格式才能用同一套字节填充与拷贝；其余格式（10 位、浮点）本阶段不做。
        logf("渲染目标格式 %u 暂不支持写入", (unsigned)g_rtDesc.Format);
        return false;
    }

    const UINT rowBytes = bd.Width * 4;
    unsigned char* pixels = (unsigned char*)HeapAlloc(GetProcessHeap(), 0, rowBytes * (size_t)bd.Height);
    if (!pixels) return false;
    for (UINT y = 0; y < bd.Height; y++)
    {
        for (UINT x = 0; x < bd.Width; x++)
        {
            unsigned char* px = pixels + (size_t)y * rowBytes + (size_t)x * 4;
            px[0] = 0xFF;  // B
            px[1] = 0x00;  // G
            px[2] = 0xFF;  // R
            px[3] = 0xFF;  // A
        }
    }

    D3D11_SUBRESOURCE_DATA init = {};
    init.pSysMem = pixels;
    init.SysMemPitch = rowBytes;
    HRESULT hr = g_dev->CreateTexture2D(&bd, &init, &g_band);
    HeapFree(GetProcessHeap(), 0, pixels);
    logf("色带创建 hr=0x%08lX", (unsigned long)hr);
    if (FAILED(hr))
    {
        return false;
    }

    // 画在渲染目标顶部居中，避开正中区域，便于在截图上肉眼确认。
    g_bandX = (int)(g_rtDesc.Width / 2 - bd.Width / 2);
    g_bandY = (int)(g_rtDesc.Height / 8);
    return true;
}

/// 从指定纹理回读取色带中心 4×4 的左上像素（BGRA）。
static bool read_band_pixel(ID3D11Texture2D* tex, unsigned char out[4])
{
    if (!tex || !g_ctx || !g_dev || !on_ctx_thread()) return false;
    D3D11_TEXTURE2D_DESC sd = g_rtDesc;
    sd.Width = 4;
    sd.Height = 4;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.Usage = D3D11_USAGE_STAGING;
    sd.BindFlags = 0;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    sd.MiscFlags = 0;
    sd.SampleDesc.Count = 1;
    sd.SampleDesc.Quality = 0;

    ID3D11Texture2D* stage = nullptr;
    HRESULT hr = g_dev->CreateTexture2D(&sd, nullptr, &stage);
    if (FAILED(hr) || !stage)
    {
        logf("回读缓冲创建失败 hr=0x%08lX", (unsigned long)hr);
        return false;
    }

    D3D11_BOX box = {};
    box.left = (UINT)g_bandX + 2;
    box.top = (UINT)g_bandY + 2;
    box.front = 0;
    box.right = box.left + 4;
    box.bottom = box.top + 4;
    box.back = 1;
    D3D11_MAPPED_SUBRESOURCE m = {};
    bool ok = false;
    const LONG prevIn = InterlockedExchange(&g_inPayload, 1);
    __try
    {
        g_ctx->CopySubresourceRegion(stage, 0, 0, 0, 0, tex, 0, &box);
        g_ctx->Flush();
        hr = g_ctx->Map(stage, 0, D3D11_MAP_READ, 0, &m);
        if (SUCCEEDED(hr))
        {
            const unsigned char* row = (const unsigned char*)m.pData;
            out[0] = row[0]; out[1] = row[1]; out[2] = row[2]; out[3] = row[3];
            g_ctx->Unmap(stage, 0);
            ok = true;
        }
    }
    __finally
    {
        InterlockedExchange(&g_inPayload, prevIn);
    }
    if (!ok)
    {
        static volatile LONG failLogs = 0;
        if (InterlockedIncrement(&failLogs) <= 8)
            logf("回读映射失败 hr=0x%08lX", (unsigned long)hr);
    }
    stage->Release();
    return ok;
}

/// 回读指定纹理内某一点的 BGRA 四字节，用于确认自绘制后目标纹理本身确实发生变化。
static bool read_pixel_at(ID3D11Texture2D* tex, UINT x, UINT y, unsigned char out[4])
{
    if (!tex || !g_ctx || !g_dev || !on_ctx_thread()) return false;
    D3D11_TEXTURE2D_DESC sd = {};
    tex->GetDesc(&sd);
    if (x < 2 || y < 2 || x + 2 > sd.Width || y + 2 > sd.Height) return false;
    sd.Width = 4; sd.Height = 4; sd.MipLevels = 1; sd.ArraySize = 1;
    sd.Usage = D3D11_USAGE_STAGING; sd.BindFlags = 0; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    sd.MiscFlags = 0; sd.SampleDesc.Count = 1; sd.SampleDesc.Quality = 0;
    ID3D11Texture2D* stage = nullptr;
    if (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &stage)) || !stage) return false;
    D3D11_BOX box = {};
    box.left = x - 2; box.top = y - 2; box.front = 0;
    box.right = box.left + 4; box.bottom = box.top + 4; box.back = 1;
    D3D11_MAPPED_SUBRESOURCE m = {};
    bool ok = false;
    const LONG prevIn = InterlockedExchange(&g_inPayload, 1);
    __try
    {
        g_ctx->CopySubresourceRegion(stage, 0, 0, 0, 0, tex, 0, &box);
        g_ctx->Flush();
        if (SUCCEEDED(g_ctx->Map(stage, 0, D3D11_MAP_READ, 0, &m)))
        {
            const unsigned char* row = (const unsigned char*)m.pData + 2 * m.RowPitch + 2 * 4;
            out[0] = row[0]; out[1] = row[1]; out[2] = row[2]; out[3] = row[3];
            g_ctx->Unmap(stage, 0);
            ok = true;
        }
    }
    __finally
    {
        InterlockedExchange(&g_inPayload, prevIn);
    }
    stage->Release();
    return ok;
}

/// 逐帧探测用的轻量单像素回读：复用一张 4×4 的暂存纹理，避免每帧新建纹理和资源。
/// 设备切换（dwm 换壁纸时会重建呈现设备）或格式变化时自动重建。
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

/// 回读渲染目标 4×4 像素，确认刚才那次拷贝确实写进去了。
static void verify_readback()
{
    unsigned char px[4] = {};
    if (read_band_pixel(g_rtTex, px))
    {
        logf("readback bgra=%02X%02X%02X%02X", px[0], px[1], px[2], px[3]);
    }
}

// ---------------------------------------------------------------------------
// 玻璃演示：在 dwm 已合成完当前帧的渲染目标上，就地取出一块圆角区域做
// 半分辨率稠密模糊，并按圆角边缘法线做向内折射，再写回同一张纹理。
// 这一步用来验证「合成器内部能不能得到与 DComp 同源的玻璃画面」。
// ---------------------------------------------------------------------------

static void glass_half(const unsigned char* src, int sw, int sh, int sstride, unsigned char* dst)
{
    const int dw = sw / 2, dh = sh / 2;
    for (int y = 0; y < dh; y++)
    {
        for (int x = 0; x < dw; x++)
        {
            const int x0 = x * 2, y0 = y * 2;
            const int x1 = (x0 + 1 < sw) ? x0 + 1 : x0;
            const int y1 = (y0 + 1 < sh) ? y0 + 1 : y0;
            const unsigned char* p00 = src + (size_t)y0 * sstride + (size_t)x0 * 4;
            const unsigned char* p10 = src + (size_t)y0 * sstride + (size_t)x1 * 4;
            const unsigned char* p01 = src + (size_t)y1 * sstride + (size_t)x0 * 4;
            const unsigned char* p11 = src + (size_t)y1 * sstride + (size_t)x1 * 4;
            unsigned char* o = dst + ((size_t)y * dw + x) * 4;
            for (int c = 0; c < 4; c++)
            {
                o[c] = (unsigned char)((p00[c] + p10[c] + p01[c] + p11[c] + 2) >> 2);
            }
        }
    }
}

static void glass_box_h(unsigned char* img, int w, int h, int r)
{
    std::vector<unsigned char> line((size_t)w * 4);
    for (int y = 0; y < h; y++)
    {
        unsigned char* row = img + (size_t)y * (size_t)w * 4;
        unsigned int sum[4] = {0, 0, 0, 0};
        const unsigned int n = (unsigned int)(2 * r + 1);
        for (int i = -r; i <= r; i++)
        {
            const int xx = (i < 0) ? 0 : (i >= w ? w - 1 : i);
            for (int c = 0; c < 4; c++) sum[c] += row[(size_t)xx * 4 + c];
        }
        for (int x = 0; x < w; x++)
        {
            for (int c = 0; c < 4; c++) line[(size_t)x * 4 + c] = (unsigned char)(sum[c] / n);
            const int xo = (x - r < 0) ? 0 : x - r;
            const int xi = (x + r + 1 >= w) ? w - 1 : x + r + 1;
            for (int c = 0; c < 4; c++)
            {
                sum[c] += (unsigned int)row[(size_t)xi * 4 + c] - (unsigned int)row[(size_t)xo * 4 + c];
            }
        }
        memcpy(row, line.data(), (size_t)w * 4);
    }
}

static void glass_box_v(unsigned char* img, int w, int h, int r)
{
    std::vector<unsigned char> line((size_t)h * 4);
    const unsigned int n = (unsigned int)(2 * r + 1);
    for (int x = 0; x < w; x++)
    {
        unsigned int sum[4] = {0, 0, 0, 0};
        for (int i = -r; i <= r; i++)
        {
            const int yy = (i < 0) ? 0 : (i >= h ? h - 1 : i);
            const unsigned char* px = img + ((size_t)yy * (size_t)w + (size_t)x) * 4;
            for (int c = 0; c < 4; c++) sum[c] += px[c];
        }
        for (int y = 0; y < h; y++)
        {
            for (int c = 0; c < 4; c++) line[(size_t)y * 4 + c] = (unsigned char)(sum[c] / n);
            const int yo = (y < r) ? 0 : y - r;
            const int yi = (y + r + 1 >= h) ? h - 1 : y + r + 1;
            const unsigned char* pi = img + ((size_t)yi * (size_t)w + (size_t)x) * 4;
            const unsigned char* po = img + ((size_t)yo * (size_t)w + (size_t)x) * 4;
            for (int c = 0; c < 4; c++) sum[c] += (unsigned int)pi[c] - (unsigned int)po[c];
        }
        for (int y = 0; y < h; y++)
        {
            unsigned char* dst = img + ((size_t)y * (size_t)w + (size_t)x) * 4;
            for (int c = 0; c < 4; c++) dst[c] = line[(size_t)y * 4 + c];
        }
    }
}

static void glass_bilinear(const unsigned char* src, int sw, int sh, float fx, float fy, unsigned char* out)
{
    fx = std::max(0.f, std::min((float)sw - 1.f, fx));
    fy = std::max(0.f, std::min((float)sh - 1.f, fy));
    const int x0 = (int)fx, y0 = (int)fy;
    const int x1 = (x0 + 1 < sw) ? x0 + 1 : x0;
    const int y1 = (y0 + 1 < sh) ? y0 + 1 : y0;
    const float tx = fx - (float)x0, ty = fy - (float)y0;
    const unsigned char* p00 = src + ((size_t)y0 * (size_t)sw + (size_t)x0) * 4;
    const unsigned char* p10 = src + ((size_t)y0 * (size_t)sw + (size_t)x1) * 4;
    const unsigned char* p01 = src + ((size_t)y1 * (size_t)sw + (size_t)x0) * 4;
    const unsigned char* p11 = src + ((size_t)y1 * (size_t)sw + (size_t)x1) * 4;
    for (int c = 0; c < 4; c++)
    {
        const float a = p00[c] + (p10[c] - p00[c]) * tx;
        const float b = p01[c] + (p11[c] - p01[c]) * tx;
        out[c] = (unsigned char)(a + (b - a) * ty + 0.5f);
    }
}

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

/// 把前景图层的 alpha 通道导出为 PGM（P5），供离线分析遮盖掩膜是否真的含有文字。
static bool write_alpha_pgm(const char* path, const unsigned char* bgra, int w, int h)
{
    FILE* f = nullptr;
    if (fopen_s(&f, path, "wb") != 0 || !f) return false;
    fprintf(f, "P5\n%d %d\n255\n", w, h);
    for (int i = 0; i < w * h; i++) fputc(bgra[(size_t)i * 4 + 3], f);
    fclose(f);
    return true;
}

/// 在合成帧上就地绘制一块圆角玻璃：半分辨率稠密模糊 + 圆角边缘向内折射。
static bool apply_glass_demo()
{
    if (!g_ctx || !g_rtTex || !g_dev) return false;

    const UINT w = g_rtDesc.Width, h = g_rtDesc.Height;
    if (g_rtDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM && g_rtDesc.Format != DXGI_FORMAT_R8G8B8A8_UNORM)
    {
        logf("玻璃演示跳过：目标格式 %u", (unsigned)g_rtDesc.Format);
        return false;
    }

    D3D11_TEXTURE2D_DESC sd = g_rtDesc;
    sd.Usage = D3D11_USAGE_STAGING;
    sd.BindFlags = 0;
    sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.SampleDesc.Count = 1;
    sd.SampleDesc.Quality = 0;

    ID3D11Texture2D* stage = nullptr;
    HRESULT hr = g_dev->CreateTexture2D(&sd, nullptr, &stage);
    if (FAILED(hr) || !stage)
    {
        logf("玻璃演示：读回缓冲创建失败 hr=0x%08lX", (unsigned long)hr);
        return false;
    }

    g_ctx->CopyResource(stage, g_rtTex);
    g_ctx->Flush();

    D3D11_MAPPED_SUBRESOURCE m = {};
    hr = g_ctx->Map(stage, 0, D3D11_MAP_READ, 0, &m);
    if (FAILED(hr))
    {
        logf("玻璃演示：读回映射失败 hr=0x%08lX", (unsigned long)hr);
        stage->Release();
        return false;
    }

    const int sw = (int)m.RowPitch / 4;
    unsigned char* frame = (unsigned char*)HeapAlloc(GetProcessHeap(), 0, (size_t)m.RowPitch * h);
    if (!frame)
    {
        g_ctx->Unmap(stage, 0);
        stage->Release();
        return false;
    }
    memcpy(frame, m.pData, (size_t)m.RowPitch * h);
    g_ctx->Unmap(stage, 0);
    stage->Release();

    // 玻璃区域：与色带错开，居中偏下。
    const int rx = (int)w / 8;
    const int ry = (int)h / 2;
    const int rw = (int)w / 2;
    const int rh = (int)h / 4;
    const float radius = 24.f;

    const int hw = (int)w / 2, hh = (int)h / 2;
    unsigned char* half = (unsigned char*)HeapAlloc(GetProcessHeap(), 0, (size_t)hw * hh * 4);
    if (!half)
    {
        HeapFree(GetProcessHeap(), 0, frame);
        return false;
    }
    glass_half(frame, (int)w, (int)h, (int)m.RowPitch, half);

    // 半分辨率上半径 6 的盒式平均跑两遍，等效 sigma≈6.5 全分辨率像素的稠密模糊。
    for (int pass = 0; pass < 2; pass++)
    {
        glass_box_h(half, hw, hh, 6);
        glass_box_v(half, hw, hh, 6);
    }

    const float band = 46.f;   // 折射带宽度（全分辨率像素）
    const float bend = 18.f;   // 最大折射位移（全分辨率像素）

    for (int y = ry; y < ry + rh; y++)
    {
        for (int x = rx; x < rx + rw; x++)
        {
            const float cx = (float)rx + (float)rw * 0.5f;
            const float cy = (float)ry + (float)rh * 0.5f;
            const float hx = (float)rw * 0.5f - radius;
            const float hy = (float)rh * 0.5f - radius;
            const float qx = fabsf((float)x + 0.5f - cx) - hx;
            const float qy = fabsf((float)y + 0.5f - cy) - hy;
            const float mx = (qx > 0.f) ? qx : 0.f;
            const float my = (qy > 0.f) ? qy : 0.f;
            const float d = sqrtf(mx * mx + my * my) + std::min(std::max(qx, qy), 0.f) - radius;
            if (d > 0.f) continue;

            const float edge = -d;
            float ox = 0.f, oy = 0.f;
            if (edge < band)
            {
                float nx = 0.f, ny = 0.f;
                if (mx > 0.f && my > 0.f)
                {
                    const float len = sqrtf(mx * mx + my * my);
                    nx = mx / len;
                    ny = my / len;
                }
                else if (qx > qy) nx = 1.f;
                else ny = 1.f;

                const float t = 1.f - edge / band;
                const float k = bend * t * t;
                // 法线朝外，向内折射即沿反方向取样。
                ox = -nx * k;
                oy = -ny * k;
            }

            unsigned char px[4] = {};
            glass_bilinear(half, hw, hh, ((float)x + ox) * 0.5f, ((float)y + oy) * 0.5f, px);

            // 边缘轻微提亮，模拟玻璃厚度带来的高光。
            if (edge < band)
            {
                const float t = 1.f - edge / band;
                const float lift = 0.18f * t * t;
                for (int c = 0; c < 3; c++) px[c] = (unsigned char)std::min(255.f, (float)px[c] + lift * 255.f);
            }

            unsigned char* dst = frame + (size_t)y * (size_t)m.RowPitch + (size_t)x * 4;
            dst[0] = px[0];
            dst[1] = px[1];
            dst[2] = px[2];
            dst[3] = 255;
        }
    }

    // 用一张默认用途纹理承载整帧内容：UpdateSubresource 不受 Map 的用法限制，
    // 拷回合成目标时也只需要一张普通的拷贝源。
    D3D11_TEXTURE2D_DESC ud = g_rtDesc;
    ud.Usage = D3D11_USAGE_DEFAULT;
    ud.BindFlags = 0;
    ud.CPUAccessFlags = 0;
    ud.MipLevels = 1;
    ud.ArraySize = 1;
    ud.SampleDesc.Count = 1;
    ud.SampleDesc.Quality = 0;
    ud.MiscFlags = 0;

    ID3D11Texture2D* upload = nullptr;
    hr = g_dev->CreateTexture2D(&ud, nullptr, &upload);
    if (FAILED(hr) || !upload)
    {
        logf("玻璃演示：上传缓冲创建失败 hr=0x%08lX", (unsigned long)hr);
        HeapFree(GetProcessHeap(), 0, half);
        HeapFree(GetProcessHeap(), 0, frame);
        return false;
    }

    g_ctx->UpdateSubresource(upload, 0, nullptr, frame, (UINT)m.RowPitch, 0);

    const bool bmp = write_bmp32("C:\\Windows\\Temp\\dwm-glass.bmp", frame, (int)w, (int)h, (int)m.RowPitch);
    logf("玻璃演示：已导出画面 bmp=%d 区域=%d,%d,%d,%d", (int)bmp, rx, ry, rw, rh);

    g_ctx->CopySubresourceRegion(g_rtTex, 0, 0, 0, 0, upload, 0, nullptr);
    g_ctx->Flush();
    upload->Release();

    HeapFree(GetProcessHeap(), 0, half);
    HeapFree(GetProcessHeap(), 0, frame);
    logf("玻璃演示：已写回合成目标");
    return true;
}


// ---------------------------------------------------------------------------
// GPU 版玻璃：把 main 分支 DirectComposition 路径的同一份 HLSL 编译进 dwm，
// 在它当前帧的渲染目标上按同一组常量重跑「降采样 + 稠密模糊 + 合成」三趟，
// 从而让合成器内部产出的像素与 DComp 路径同源。
// ---------------------------------------------------------------------------

#define GLASS_HLSL_PATH "C:\\Windows\\Temp\\glass.hlsl"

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

static char* read_text_file(const wchar_t* path)
{
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return nullptr;
    LARGE_INTEGER size = {};
    if (!GetFileSizeEx(h, &size) || size.QuadPart <= 0)
    {
        CloseHandle(h);
        return nullptr;
    }
    char* buf = (char*)HeapAlloc(GetProcessHeap(), 0, (size_t)size.QuadPart + 1);
    if (!buf)
    {
        CloseHandle(h);
        return nullptr;
    }
    DWORD read = 0;
    if (!ReadFile(h, buf, (DWORD)size.QuadPart, &read, nullptr))
    {
        CloseHandle(h);
        HeapFree(GetProcessHeap(), 0, buf);
        return nullptr;
    }
    buf[read] = 0;
    CloseHandle(h);
    return buf;
}

// 载荷随插件一起分发给用户，HLSL 与 DLL 同目录；CI 里仍从 %TEMP% 读取。
static HMODULE g_self_module = nullptr;

static const wchar_t* hlsl_path()
{
    static wchar_t buf[520] = {};
    if (buf[0]) return buf;

    if (g_self_module)
    {
        wchar_t mod[MAX_PATH] = {};
        DWORD n = GetModuleFileNameW(g_self_module, mod, MAX_PATH);
        if (n > 0 && n < MAX_PATH)
        {
            wchar_t* slash = wcsrchr(mod, L'\\');
            if (slash)
            {
                *(slash + 1) = 0;
                wcscpy_s(buf, 520, mod);
                wcscat_s(buf, 520, L"glass.hlsl");
                if (GetFileAttributesW(buf) != INVALID_FILE_ATTRIBUTES) return buf;
                buf[0] = 0;
            }
        }
    }

    wcscpy_s(buf, 520, L"" GLASS_HLSL_PATH);
    return buf;
}

/// 边让一个具名渲染目标，并记录它对应的视图，便于各趟之间乒乓切换。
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


/// 立即上下文的完整绑定状态：合成器把状态交给我们之后还要继续用，
/// 因此每画完一趟都必须原样恢复，否则 dwm 的后续绘制会失效。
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

/// 在 dwm 的合成线程上，用立即上下文重跑 DComp 的三趟，再一次性执行到立即上下文，
/// 这样不会污染 dwm 自己已经绑定的状态。
static bool apply_glass_gpu()
{
    if (!g_ctx || !g_rtTex || !g_dev) return false;

    const UINT W = g_rtDesc.Width, H = g_rtDesc.Height;
    const DXGI_FORMAT fmt = DXGI_FORMAT_B8G8R8A8_UNORM;

    char* src = read_text_file(hlsl_path());
    if (!src)
    {
        logf("玻璃 GPU：读不到 %s", GLASS_HLSL_PATH);
        return false;
    }

    ID3DBlob* vsBlob = compile_entry(src, "VSMain", "vs_5_0");
    ID3DBlob* downBlob = compile_entry(src, "PSDown", "ps_5_0");
    ID3DBlob* blurBlob = compile_entry(src, "PSBlurDense", "ps_5_0");
    ID3DBlob* compBlob = compile_entry(src, "PSComposite", "ps_5_0");
    HeapFree(GetProcessHeap(), 0, src);
    if (!vsBlob || !downBlob || !blurBlob || !compBlob)
    {
        if (vsBlob) vsBlob->Release();
        if (downBlob) downBlob->Release();
        if (blurBlob) blurBlob->Release();
        if (compBlob) compBlob->Release();
        return false;
    }

    ID3D11VertexShader* vs = nullptr;
    ID3D11PixelShader* psDown = nullptr;
    ID3D11PixelShader* psBlur = nullptr;
    ID3D11PixelShader* psBlur9 = nullptr;   // 9 抽头高斯：投影/内阴影遮罩专用（同 DComp PSBlur）
    ID3D11PixelShader* psShadow = nullptr;
    ID3D11PixelShader* psInner = nullptr;
    ID3D11PixelShader* psOverlay = nullptr; // 前景图层叠加（文字/图标）
    ID3D11PixelShader* psComp = nullptr;
    g_dev->CreateVertexShader(vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), nullptr, &vs);
    g_dev->CreatePixelShader(downBlob->GetBufferPointer(), downBlob->GetBufferSize(), nullptr, &psDown);
    g_dev->CreatePixelShader(blurBlob->GetBufferPointer(), blurBlob->GetBufferSize(), nullptr, &psBlur);
    g_dev->CreatePixelShader(compBlob->GetBufferPointer(), compBlob->GetBufferSize(), nullptr, &psComp);
    vsBlob->Release();
    downBlob->Release();
    blurBlob->Release();
    compBlob->Release();
    if (!vs || !psDown || !psBlur || !psComp) return false;

    // 源纹理：把 dwm 当前帧拷一份出来，供各趟采样。
    GlassTarget source;
    D3D11_TEXTURE2D_DESC sd = g_rtDesc;
    sd.Usage = D3D11_USAGE_DEFAULT;
    sd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    sd.CPUAccessFlags = 0;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.SampleDesc.Count = 1;
    sd.SampleDesc.Quality = 0;
    sd.MiscFlags = 0;
    sd.Format = fmt;
    if (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &source.tex)) || !source.tex)
    {
        logf("玻璃 GPU：源纹理创建失败");
        return false;
    }
    if (FAILED(g_dev->CreateShaderResourceView(source.tex, nullptr, &source.srv)))
    {
        logf("玻璃 GPU：源纹理视图创建失败");
        return false;
    }
    g_ctx->CopyResource(source.tex, g_rtTex);
    g_ctx->Flush();

    const UINT hw = W / 2 ? W / 2 : 1;
    const UINT hh = H / 2 ? H / 2 : 1;
    GlassTarget down, mid, bg;
    if (!make_target(g_dev, hw, hh, fmt, true, &down) ||
        !make_target(g_dev, hw, hh, fmt, true, &mid) ||
        !make_target(g_dev, hw, hh, fmt, true, &bg))
    {
        logf("玻璃 GPU：离屏纹理创建失败");
        return false;
    }

    // 合成目标：直接指向 dwm 当前帧。
    ID3D11RenderTargetView* frameRtv = nullptr;
    if (FAILED(g_dev->CreateRenderTargetView(g_rtTex, nullptr, &frameRtv)))
    {
        logf("玻璃 GPU：合成目标视图创建失败");
        return false;
    }

    // 边光/内阴影遮罩：surface 预设两项都不参与，给一张 1×1 全零纹理即可。
    GlassTarget zero;
    if (!make_target(g_dev, 1, 1, fmt, true, &zero)) return false;

    D3D11_BUFFER_DESC cbd = {};
    cbd.ByteWidth = sizeof(GlassCb);
    cbd.Usage = D3D11_USAGE_DYNAMIC;
    cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    ID3D11Buffer* cb = nullptr;
    if (FAILED(g_dev->CreateBuffer(&cbd, nullptr, &cb)))
    {
        logf("玻璃 GPU：常量缓冲创建失败");
        return false;
    }

    D3D11_SAMPLER_DESC smpDesc = {};
    smpDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    smpDesc.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
    smpDesc.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
    smpDesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    smpDesc.MaxLOD = D3D11_FLOAT32_MAX;
    ID3D11SamplerState* smp = nullptr;
    if (FAILED(g_dev->CreateSamplerState(&smpDesc, &smp))) return false;

    D3D11_RASTERIZER_DESC rd = {};
    rd.FillMode = D3D11_FILL_SOLID;
    rd.CullMode = D3D11_CULL_NONE;
    rd.ScissorEnable = TRUE;
    rd.DepthClipEnable = TRUE;
    ID3D11RasterizerState* rs = nullptr;
    if (FAILED(g_dev->CreateRasterizerState(&rd, &rs))) return false;

    // 软件设备不支持延迟上下文，因此直接在立即上下文上绘制，前后完整保存并恢复绑定状态。
    ID3D11DeviceContext* dc = g_ctx;
    ImState saved;
    save_state(dc, &saved);
    dc->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);

    // 玻璃区域：与测试色带错开，居中偏下，尺寸按屏幕的 3/4 宽、1/4 高。
    const UINT rx = W / 8, ry = H / 2, rw = W / 2, rh = H / 4;
    const float radius = 24.f;

    auto upload = [&](const GlassCb& cbData)
    {
        D3D11_MAPPED_SUBRESOURCE m = {};
        if (SUCCEEDED(dc->Map(cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m)))
        {
            memcpy(m.pData, &cbData, sizeof(cbData));
            dc->Unmap(cb, 0);
        }
    };

    auto bindCommon = [&]()
    {
        dc->IASetInputLayout(nullptr);
        dc->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        dc->VSSetShader(vs, nullptr, 0);
        ID3D11Buffer* cbs[1] = {cb};
        dc->PSSetConstantBuffers(0, 1, cbs);
        ID3D11SamplerState* samplers[1] = {smp};
        dc->PSSetSamplers(0, 1, samplers);
        dc->RSSetState(rs);
        dc->Draw(3, 0);
    };

    // 与 DComp 路径相同的背景参数：半分辨率稠密模糊。
    const float blurSigmaTex = 2.0f * 0.5f;   // surface：BlurRadius = 2
    float blurTapsF = (float)(int)ceil(3.0 * blurSigmaTex / 1.3);
    if (blurTapsF < 3.f) blurTapsF = 3.f;
    if (blurTapsF > 40.f) blurTapsF = 40.f;
    const float blurStepTexF = (float)(3.0 * blurSigmaTex / blurTapsF);
    const float stepX = blurStepTexF / (float)hw;
    const float stepY = blurStepTexF / (float)hh;

    GlassCb c = {};
    c.SX = (float)W;
    c.SY = (float)H;
    c.RefractionHeight = 12.f;
    c.RefractionAmount = 24.f;
    c.BlurRadius = 2.f;
    c.Saturation = 1.5f;
    c.Brightness = 0.f;
    c.Contrast = 1.f;
    c.Opacity = 0.3f;          // surface 的白色表面
    c.HighlightOpacity = 1.f;
    c.InnerShadowOpacity = 0.f;
    c.Chromatic = 0.f;         // surface 无色散
    c.DepthEffect = 0.f;
    c.StrokeWidth = 2.f;
    c.StrokeBlur = 0.25f;
    c.HighlightStyle = 0.f;
    c.BandCount = 0.f;
    c.RefractionPad = 6.f;     // ceil(3σ) = 6
    c.BDX = 0.f;
    c.BDY = 0.f;
    c.Pad1 = 0.f;
    c.Pad2 = 0.f;
    c.ShadowOy = 0.f;
    c.ShadowAlpha = 0.1f;
    c.InnerSigma = 1.f;
    c.PointerOn = 0.f;
    c.BandO0[0] = 1.f; c.BandO0[1] = 1.f; c.BandO0[2] = 1.f; c.BandO0[3] = 1.f;

    // 第一趟：整屏降采样到半分辨率，并做色控（PSDown）。
    D3D11_VIEWPORT vpFull = {};
    vpFull.TopLeftX = 0.f;
    vpFull.TopLeftY = 0.f;
    vpFull.Width = (float)hw;
    vpFull.Height = (float)hh;
    vpFull.MinDepth = 0.f;
    vpFull.MaxDepth = 1.f;
    D3D11_RECT scissorFull = {};
    scissorFull.left = 0;
    scissorFull.top = 0;
    scissorFull.right = (LONG)hw;
    scissorFull.bottom = (LONG)hh;

    GlassCb cbDown = c;
    cbDown.BX = (float)W;      // 屏幕尺寸即本趟的“窗口”尺寸
    cbDown.BY = (float)H;
    cbDown.OX = 0.f;
    cbDown.OY = 0.f;
    cbDown.FullRes = 0.f;

    upload(cbDown);
    ID3D11RenderTargetView* rtDown[1] = {down.rtv};
    dc->OMSetRenderTargets(1, rtDown, nullptr);
    dc->RSSetViewports(1, &vpFull);
    dc->RSSetScissorRects(1, &scissorFull);
    ID3D11ShaderResourceView* srvSrc[1] = {source.srv};
    dc->PSSetShaderResources(0, 1, srvSrc);
    dc->PSSetShader(psDown, nullptr, 0);
    bindCommon();

    // 第二、三趟：分离方向的稠密高斯，半分辨率上 sigma 折半。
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
        dc->OMSetRenderTargets(1, rtTo, nullptr);
        dc->RSSetViewports(1, &vpFull);
        dc->RSSetScissorRects(1, &scissorFull);
        ID3D11ShaderResourceView* srvFrom[1] = {from->srv};
        dc->PSSetShaderResources(0, 1, srvFrom);
        dc->PSSetShader(psBlur, nullptr, 0);
        bindCommon();
    };
    blurPass(&down, &mid, stepX, 0.f);
    blurPass(&mid, &bg, 0.f, stepY);

    // 第四趟：在玻璃矩形内合成（PSComposite，FullRes = 0 走半分辨率纹理）。
    GlassCb cbComp = c;
    cbComp.BX = (float)rw;
    cbComp.BY = (float)rh;
    cbComp.OX = (float)rx;
    cbComp.OY = (float)ry;
    cbComp.TX = (float)W;
    cbComp.TY = (float)H;
    // 背景纹理就是整屏内容（半分辨率），合成时按屏幕坐标取样，与 DComp 背景趟后的语义一致。
    cbComp.FullRes = 1.f;
    cbComp.ApplyColor = 0.f;
    cbComp.BandCount = 1.f;
    cbComp.Band0[0] = 0.f;
    cbComp.Band0[1] = 0.f;
    cbComp.Band0[2] = (float)rw;
    cbComp.Band0[3] = (float)rh;
    cbComp.BR0 = radius;
    upload(cbComp);

    D3D11_VIEWPORT vpBand = {};
    vpBand.TopLeftX = (float)rx;
    vpBand.TopLeftY = (float)ry;
    vpBand.Width = (float)rw;
    vpBand.Height = (float)rh;
    vpBand.MinDepth = 0.f;
    vpBand.MaxDepth = 1.f;
    D3D11_RECT scissorBand = {};
    scissorBand.left = (LONG)rx;
    scissorBand.top = (LONG)ry;
    scissorBand.right = (LONG)(rx + rw);
    scissorBand.bottom = (LONG)(ry + rh);

    ID3D11RenderTargetView* rtFrame[1] = {frameRtv};
    dc->OMSetRenderTargets(1, rtFrame, nullptr);
    dc->RSSetViewports(1, &vpBand);
    dc->RSSetScissorRects(1, &scissorBand);
    ID3D11ShaderResourceView* srvs[3] = {bg.srv, zero.srv, zero.srv};
    dc->PSSetShaderResources(0, 3, srvs);
    dc->PSSetShader(psComp, nullptr, 0);
    bindCommon();

    // 解绑，避免延迟上下文把纹理一直挂着。
    ID3D11ShaderResourceView* none[3] = {nullptr, nullptr, nullptr};
    dc->PSSetShaderResources(0, 3, none);
    ID3D11RenderTargetView* noneRtv[1] = {nullptr};
    dc->OMSetRenderTargets(1, noneRtv, nullptr);
    dc->PSSetShader(nullptr, nullptr, 0);
    dc->VSSetShader(nullptr, nullptr, 0);

    HRESULT hrList = S_OK;

    // 回读整帧并导出，供与 DComp 路径逐像素比对。
    bool ok = false;
    D3D11_TEXTURE2D_DESC stg = sd;
    stg.Usage = D3D11_USAGE_STAGING;
    stg.BindFlags = 0;
    stg.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ID3D11Texture2D* stage = nullptr;
    hrList = g_dev->CreateTexture2D(&stg, nullptr, &stage);
    if (SUCCEEDED(hrList) && stage)
    {
        g_ctx->CopyResource(stage, g_rtTex);
        g_ctx->Flush();
        D3D11_MAPPED_SUBRESOURCE m = {};
        if (SUCCEEDED(g_ctx->Map(stage, 0, D3D11_MAP_READ, 0, &m)))
        {
            ok = write_bmp32("C:\\Windows\\Temp\\dwm-glass.bmp", (const unsigned char*)m.pData,
                             (int)W, (int)H, (int)m.RowPitch);
            g_ctx->Unmap(stage, 0);
        }
        stage->Release();
    }

    logf("玻璃 GPU：三趟完成 区域=%u,%u,%u,%u 半径=%.0f bmp=%d", rx, ry, rw, rh, radius, (int)ok);

    restore_state(dc, &saved);
    g_ctx->Flush();

    if (frameRtv) frameRtv->Release();
    if (rs) rs->Release();
    if (smp) smp->Release();
    if (cb) cb->Release();
    zero.release();
    down.release();
    mid.release();
    bg.release();
    source.release();
    vs->Release();
    psDown->Release();
    psBlur->Release();
    psComp->Release();
    return ok;
}

// ---------------------------------------------------------------------------
// 常驻玻璃管线：宿主每帧把窗口矩形与材质参数写进一块具名共享内存，
// 载荷据此在合成器内部连续绘制，并把被更高层窗口遮住的区域原样贴回。
// ---------------------------------------------------------------------------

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

#define GLASS_PARAMS_NAME L"Local\\ClassIsland.LiquidGlass.DwmParams"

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

/// 没有宿主参数时的默认布置：屏幕中部一块，用于自检。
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

/// 判断上一帧的 clean 备份是否已经过期：还原前先回读探测像素，与上一帧画完时留下的值不同，
/// 说明合成器已经把渲染目标重绘过了（例如换壁纸），此时旧 clean 装的是过时背景。
/// 返回 true 时已清掉 cleanValid / probeValid，调用方不得再用旧 clean 还原。
static bool glass_clean_stale()
{
    if (!g_rtTex) return false;
    // 没有有效探测点时，无法证明 clean 备份仍与渲染目标当前内容一致
    // （例如「重绘定位」刚发现合成器把目标重写成了干净画面，或刚切到一块探测状态未知的目标）。
    // 此时一律按过期处理：绝不能用旧备份去覆盖合成器的新画面，否则会把过期背景（上一层壁纸/翻转色）
    // 当成桌面采样，画出来的玻璃整帧串色。
    if (!g_pipe.probeValid)
    {
        g_pipe.cleanValid = false;
        return true;
    }
    unsigned char nowPx[4] = {};
    if (!read_pixel_fast(g_rtTex, g_pipe.probeX, g_pipe.probeY, nowPx)) return false;
    if (nowPx[0] == g_pipe.probePx[0] && nowPx[1] == g_pipe.probePx[1] &&
        nowPx[2] == g_pipe.probePx[2] && nowPx[3] == g_pipe.probePx[3]) return false;
    static LONG staleLogs = 0;
    const LONG sl = InterlockedIncrement(&staleLogs);
    if (sl <= 8)
        logf("玻璃管线：合成目标已被重绘（探测点 %02X%02X%02X -> %02X%02X%02X），丢弃旧背景备份（第 %ld 次）",
             g_pipe.probePx[0], g_pipe.probePx[1], g_pipe.probePx[2], nowPx[0], nowPx[1], nowPx[2], (long)sl);
    g_pipe.cleanValid = false;
    g_pipe.probeValid = false;
    return true;
}

// ---- 按渲染目标隔离的玻璃状态（槽位） ----
// DWM 会在两张后备缓冲之间来回切换渲染目标（每次 Present 绑定的目标都可能换一张），
// 换壁纸时还会重建新目标。玻璃的「画前背景备份 clean / 整帧输出 out / 探测像素 / 上一帧几何」
// 只对产生它的那张目标有效：以前每次目标切换都整份丢掉，回到旧目标时它里面残留的旧玻璃
// 就被当成桌面背景采样，逐帧自我叠加，心跳像素从 7F067A 漂到 A4078F -> E706AF -> E806C7。
// 现在每张目标各自保存一份状态，切换时存回去、切回来时原样取回。
struct GlassTargetSlot
{
    ID3D11Texture2D* tex = nullptr;   // 槽位键，持有引用
    UINT W = 0, H = 0;
    ID3D11RenderTargetView* frameRtv = nullptr;
    ID3D11Texture2D* clean = nullptr;
    ID3D11Texture2D* out = nullptr;
    bool cleanValid = false;
    LONG lastX[8] = {}, lastY[8] = {}, lastW[8] = {}, lastH[8] = {};
    UINT lastUsed = 0;
    bool probeValid = false;
    UINT probeX = 0, probeY = 0;
    unsigned char probePx[4] = {};
    bool rebasePending = false;       // 见 GlassPipe::rebasePending，随槽位一起存取
    LONG stamp = 0;                   // 最近一次使用序号（LRU 淘汰用）
};

#define GLASS_SLOT_N 6
static GlassTargetSlot g_slots[GLASS_SLOT_N];
static int g_slotCur = -1;            // 当前 g_pipe 里那份目标状态属于哪个槽位（-1=未归属）
static LONG g_slotClock = 0;

static void glass_slot_reset(GlassTargetSlot& s)
{
    if (s.frameRtv) { s.frameRtv->Release(); s.frameRtv = nullptr; }
    if (s.clean) { s.clean->Release(); s.clean = nullptr; }
    if (s.out) { s.out->Release(); s.out = nullptr; }
    if (s.tex) { s.tex->Release(); s.tex = nullptr; }
    s.W = s.H = 0;
    s.cleanValid = false;
    s.lastUsed = 0;
    s.probeValid = false;
    s.probeX = s.probeY = 0;
    memset(s.probePx, 0, sizeof(s.probePx));
    s.rebasePending = false;
    for (int i = 0; i < 8; i++) { s.lastX[i] = s.lastY[i] = s.lastW[i] = s.lastH[i] = 0; }
    s.stamp = 0;
}

/// 图形设备被移除（DXGI_ERROR_DEVICE_REMOVED）之后，旧上下文/旧设备上的调用全部不可信。
/// E2E run 50585968131 实测：05:37:59.204 设备被移除 → 载荷仍拿旧上下文「dxgi 内部 Present 入口处重画
/// 绘制=1 探针 前=-1 后=-1」→ 05:37:59.673 DWM 以 0x087A0001 崩溃重启，新 dwm 没有载荷、玻璃整块消失。
/// 这里一旦确认设备被移除，就把管线/槽位/目标上的旧资源全部松开并清空 g_ctx 与 g_ready：
/// 等 DWM 建出新设备、新上下文第一次经过挂钩时由 DwmCtxTick 重新捕获（同时清掉 g_devLost），
/// 再由 prepare()/glass_pipe_ensure() 在新设备上重建整条管线。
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

static bool glass_device_gone()
{
    if (InterlockedCompareExchange(&g_devLost, 0, 0) != 0) return true;
    if (!g_dev) return false;
    // 只在捕获到的合成线程上判定并清理状态：dcomp 线程（109 钩子）也会进来，不能和合成线程并发改状态。
    if (GetCurrentThreadId() != (DWORD)InterlockedCompareExchange(&g_ctxTid, 0, 0)) return false;
    const HRESULT rr = g_dev->GetDeviceRemovedReason();
    if (rr == S_OK) return false;
    if (InterlockedExchange(&g_devLost, 1) != 0) return true;
    logf("玻璃管线：图形设备已移除 hr=0x%08lX，作废旧管线等待新设备", (unsigned long)rr);
    STAGE("device-lost");
    // 管线共享资源与着色器（都建在旧设备上）
    if (g_pipe.vs) { g_pipe.vs->Release(); g_pipe.vs = nullptr; }
    if (g_pipe.psDown) { g_pipe.psDown->Release(); g_pipe.psDown = nullptr; }
    if (g_pipe.psBlur) { g_pipe.psBlur->Release(); g_pipe.psBlur = nullptr; }
    if (g_pipe.psBlur9) { g_pipe.psBlur9->Release(); g_pipe.psBlur9 = nullptr; }
    if (g_pipe.psShadow) { g_pipe.psShadow->Release(); g_pipe.psShadow = nullptr; }
    if (g_pipe.psInner) { g_pipe.psInner->Release(); g_pipe.psInner = nullptr; }
    if (g_pipe.psComp) { g_pipe.psComp->Release(); g_pipe.psComp = nullptr; }
    if (g_pipe.psOverlay) { g_pipe.psOverlay->Release(); g_pipe.psOverlay = nullptr; }
    if (g_pipe.cb) { g_pipe.cb->Release(); g_pipe.cb = nullptr; }
    if (g_pipe.smp) { g_pipe.smp->Release(); g_pipe.smp = nullptr; }
    if (g_pipe.rs) { g_pipe.rs->Release(); g_pipe.rs = nullptr; }
    if (g_pipe.bsPremul) { g_pipe.bsPremul->Release(); g_pipe.bsPremul = nullptr; }
    if (g_pipe.frameRtv) { g_pipe.frameRtv->Release(); g_pipe.frameRtv = nullptr; }
    g_pipe.source.release(); g_pipe.down.release(); g_pipe.mid.release(); g_pipe.bg.release(); g_pipe.zero.release();
    g_pipe.shA.release(); g_pipe.shB.release(); g_pipe.inA.release(); g_pipe.inB.release();
    g_pipe.shW = g_pipe.shH = 0;
    g_pipe.lumTex.release();
    if (g_pipe.lumStage) { g_pipe.lumStage->Release(); g_pipe.lumStage = nullptr; }
    g_pipe.lumPending = false;
    if (g_pipe.ovSrv) { g_pipe.ovSrv->Release(); g_pipe.ovSrv = nullptr; }
    if (g_pipe.ovTex) { g_pipe.ovTex->Release(); g_pipe.ovTex = nullptr; }
    g_pipe.ovW = g_pipe.ovH = 0;
    g_pipe.ovVer = 0;
    g_pipe.ovValid = false;
    if (g_pipe.clean) { g_pipe.clean->Release(); g_pipe.clean = nullptr; }
    if (g_pipe.out) { g_pipe.out->Release(); g_pipe.out = nullptr; }
    g_pipe.ready = false;
    g_pipe.W = g_pipe.H = 0;
    g_pipe.cleanValid = false;
    g_pipe.probeValid = false;
    g_pipe.lastUsed = 0;
    g_pipe.rebasePending = false;
    // 槽位（按目标隔离的 clean/out/探测点）
    for (int i = 0; i < GLASS_SLOT_N; i++) glass_slot_reset(g_slots[i]);
    g_slotCur = -1;
    g_slotClock = 0;
    // 目标与候选纹理（候选只存了裸指针，不清的话设备移除后会回读已释放的旧纹理）
    if (g_pendingTarget) { g_pendingTarget->Release(); g_pendingTarget = nullptr; }
    InterlockedExchange(&g_hasPendingTarget, 0);
    if (g_rtTex) { g_rtTex->Release(); g_rtTex = nullptr; }
    if (g_cleanMasterTex) { g_cleanMasterTex->Release(); g_cleanMasterTex = nullptr; }
    if (g_lastScreenBbTex) { g_lastScreenBbTex->Release(); g_lastScreenBbTex = nullptr; }
    for (int i = 0; i < 8; i++)
    {
        if (g_rtvCache[i].rtv) { g_rtvCache[i].rtv->Release(); g_rtvCache[i].rtv = nullptr; }
        g_rtvCache[i].tex = nullptr;
    }
    InterlockedExchange(&g_prePresentDrawTick, 0);
    if (g_band) { g_band->Release(); g_band = nullptr; }
    g_rtDesc = {};
    g_bandX = g_bandY = 0;
    InterlockedExchange(&g_knownTexN, 0);
    InterlockedExchange(&g_candN, 0);
    // 松开旧设备并停止一切绘制，等新上下文被重新捕获
    if (g_dev) { g_dev->Release(); g_dev = nullptr; }
    g_ctx = nullptr;
    InterlockedExchange(&g_ready, 0);
    InterlockedExchange(&g_lastRealBindTick, 0);
    return true;
}

static int glass_slot_find(ID3D11Texture2D* tex)
{
    if (!tex) return -1;
    for (int i = 0; i < GLASS_SLOT_N; i++)
        if (g_slots[i].tex == tex) return i;
    return -1;
}

/// 为新目标开一个空槽位（优先空槽，其次最久未用的槽；绝不驱逐当前正在用的槽位）。
static int glass_slot_alloc(ID3D11Texture2D* tex, const D3D11_TEXTURE2D_DESC& desc)
{
    if (!tex) return -1;
    int pick = -1;
    for (int i = 0; i < GLASS_SLOT_N; i++)
    {
        if (i == g_slotCur) continue;
        if (!g_slots[i].tex) { pick = i; break; }
        if (pick < 0 || g_slots[i].stamp < g_slots[pick].stamp) pick = i;
    }
    if (pick < 0) return -1;
    glass_slot_reset(g_slots[pick]);
    g_slots[pick].tex = tex;
    tex->AddRef();
    g_slots[pick].W = desc.Width;
    g_slots[pick].H = desc.Height;
    return pick;
}

/// 把当前 g_pipe 里承载的目标状态存回它所属的槽位（指针所有权移交给槽位）。
static void glass_slot_stash_active()
{
    if (g_slotCur < 0 || g_slotCur >= GLASS_SLOT_N) return;
    GlassTargetSlot& s = g_slots[g_slotCur];
    s.frameRtv = g_pipe.frameRtv; g_pipe.frameRtv = nullptr;
    s.clean = g_pipe.clean; g_pipe.clean = nullptr;
    s.out = g_pipe.out; g_pipe.out = nullptr;
    s.cleanValid = g_pipe.cleanValid; g_pipe.cleanValid = false;
    s.lastUsed = g_pipe.lastUsed; g_pipe.lastUsed = 0;
    for (int i = 0; i < 8; i++)
    {
        s.lastX[i] = g_pipe.lastX[i]; s.lastY[i] = g_pipe.lastY[i];
        s.lastW[i] = g_pipe.lastW[i]; s.lastH[i] = g_pipe.lastH[i];
    }
    s.probeValid = g_pipe.probeValid; g_pipe.probeValid = false;
    s.probeX = g_pipe.probeX; s.probeY = g_pipe.probeY;
    memcpy(s.probePx, g_pipe.probePx, sizeof(s.probePx));
    s.rebasePending = g_pipe.rebasePending; g_pipe.rebasePending = false;
    s.stamp = ++g_slotClock;
}

/// 把某个槽位保存的状态取回 g_pipe 作为当前目标的状态（槽位清空指针所有权）。
static void glass_slot_take_active(int idx)
{
    GlassTargetSlot& s = g_slots[idx];
    g_pipe.frameRtv = s.frameRtv; s.frameRtv = nullptr;
    g_pipe.clean = s.clean; s.clean = nullptr;
    g_pipe.out = s.out; s.out = nullptr;
    g_pipe.cleanValid = s.cleanValid; s.cleanValid = false;
    g_pipe.lastUsed = s.lastUsed; s.lastUsed = 0;
    for (int i = 0; i < 8; i++)
    {
        g_pipe.lastX[i] = s.lastX[i]; g_pipe.lastY[i] = s.lastY[i];
        g_pipe.lastW[i] = s.lastW[i]; g_pipe.lastH[i] = s.lastH[i];
        s.lastX[i] = s.lastY[i] = s.lastW[i] = s.lastH[i] = 0;
    }
    g_pipe.probeValid = s.probeValid; s.probeValid = false;
    g_pipe.probeX = s.probeX; g_pipe.probeY = s.probeY;
    s.probeX = s.probeY = 0;
    memcpy(g_pipe.probePx, s.probePx, sizeof(s.probePx));
    memset(s.probePx, 0, sizeof(s.probePx));
    g_pipe.rebasePending = s.rebasePending; s.rebasePending = false;
}

/// 把当前这一帧的玻璃（g_pipe.out）与画前背景（g_pipe.clean）一起投送到另一张渲染目标 dst
/// （例如交换链的另一张后备缓冲），并同步 dst 槽位的状态，使「dst 上有我们的玻璃、它的
/// clean 备份和探测像素是什么」始终自洽。否则下次切换到 dst 时会把残留在 dst 里的旧玻璃
/// 当成桌面背景采样，逐帧自我叠加形成反馈漂移。
static bool glass_publish_to_target(ID3D11Texture2D* dst)
{
    if (!on_ctx_thread()) return false;
    if (!dst || !g_ctx || !g_pipe.out || g_pipe.lastUsed == 0) return false;
    if (!g_pipe.probeValid) return false;   // 当前状态已作废（如刚回贴校验失败），不把过期玻璃投给别的缓冲
    if (dst == g_rtTex) return true;   // 当前目标就是玻璃的产地，状态本来就一致
    D3D11_TEXTURE2D_DESC dd = {};
    dst->GetDesc(&dd);
    int si = glass_slot_find(dst);
    if (si < 0) si = glass_slot_alloc(dst, dd);
    if (si < 0) return false;
    GlassTargetSlot& s = g_slots[si];
    // 几何必须成套匹配：目标纹理、源输出纹理、槽位自己的 clean/out 都要装得下条带，
    // 否则 CopySubresourceRegion 越界会触发设备错误甚至拖垮 DWM，这里直接放弃投送。
    if (dd.Width != s.W || dd.Height != s.H) return false;
    D3D11_TEXTURE2D_DESC sd = {};
    sd.Width = s.W; sd.Height = s.H;
    sd.MipLevels = 1; sd.ArraySize = 1;
    sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    sd.SampleDesc.Count = 1; sd.SampleDesc.Quality = 0;
    sd.Usage = D3D11_USAGE_DEFAULT;
    sd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    if (!s.clean && (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &s.clean)) || !s.clean)) return false;
    if (!s.out && (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &s.out)) || !s.out)) return false;
    UINT copied = 0;
    for (UINT i = 0; i < g_pipe.lastUsed && i < 8; i++)
    {
        const LONG x = g_pipe.lastX[i], y = g_pipe.lastY[i];
        const LONG w = g_pipe.lastW[i], h = g_pipe.lastH[i];
        if (x < 0 || y < 0 || w <= 0 || h <= 0) continue;
        if (x + w > (LONG)dd.Width || y + h > (LONG)dd.Height) continue;
        // 源侧（g_pipe.out，按当前管线尺寸 g_pipe.W/H 分配）也必须覆盖这个矩形。
        if (x + w > (LONG)g_pipe.W || y + h > (LONG)g_pipe.H) continue;
        D3D11_BOX b = {};
        b.left = (UINT)x; b.top = (UINT)y; b.front = 0;
        b.right = (UINT)(x + w); b.bottom = (UINT)(y + h); b.back = 1;
        g_ctx->CopySubresourceRegion(dst, 0, (UINT)x, (UINT)y, 0, g_pipe.out, 0, &b);
        g_ctx->CopySubresourceRegion(s.out, 0, (UINT)x, (UINT)y, 0, g_pipe.out, 0, &b);
        if (g_pipe.cleanValid && g_pipe.clean)
            g_ctx->CopySubresourceRegion(s.clean, 0, (UINT)x, (UINT)y, 0, g_pipe.clean, 0, &b);
        copied++;
    }
    if (copied == 0) return false;
    s.cleanValid = g_pipe.cleanValid;
    s.lastUsed = g_pipe.lastUsed;
    for (int i = 0; i < 8; i++)
    {
        s.lastX[i] = g_pipe.lastX[i]; s.lastY[i] = g_pipe.lastY[i];
        s.lastW[i] = g_pipe.lastW[i]; s.lastH[i] = g_pipe.lastH[i];
    }
    s.probeValid = g_pipe.probeValid;
    s.probeX = g_pipe.probeX; s.probeY = g_pipe.probeY;
    memcpy(s.probePx, g_pipe.probePx, sizeof(s.probePx));
    s.rebasePending = false;   // 条带区域刚被整块覆盖成 out，不再残留未知旧玻璃
    s.stamp = ++g_slotClock;
    g_ctx->Flush();
    return true;
}

static bool glass_pipe_ensure()
{
    const UINT W = g_rtDesc.Width, H = g_rtDesc.Height;
    // 首次捕获（prepare 直接设置 g_rtTex）还没归属槽位：先给当前目标登记一个槽位。
    if (g_slotCur < 0 && g_rtTex)
    {
        int si = glass_slot_find(g_rtTex);
        if (si < 0) si = glass_slot_alloc(g_rtTex, g_rtDesc);
        if (si >= 0)
        {
            g_slotCur = si;
            g_slots[si].stamp = ++g_slotClock;
        }
    }
    if (g_pipe.ready && g_pipe.W == W && g_pipe.H == H)
    {
        // 共享资源已按该尺寸就绪；当前目标自己的 clean/out/帧 RTV 归槽位保管，缺失时补建。
        D3D11_TEXTURE2D_DESC sd = g_rtDesc;
        sd.Usage = D3D11_USAGE_DEFAULT;
        sd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        sd.CPUAccessFlags = 0;
        sd.MipLevels = 1;
        sd.ArraySize = 1;
        sd.SampleDesc.Count = 1;
        sd.SampleDesc.Quality = 0;
        sd.MiscFlags = 0;
        sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        if (!g_pipe.frameRtv && FAILED(g_dev->CreateRenderTargetView(g_rtTex, nullptr, &g_pipe.frameRtv)))
            return false;
        if (!g_pipe.clean && (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.clean)) || !g_pipe.clean))
            return false;
        if (!g_pipe.out && (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.out)) || !g_pipe.out))
            return false;
        return true;
    }

    // 分辨率变化/首次建管线：只重建按尺寸共享的中间资源；
    // 各目标自己的 clean/out/frameRtv 由槽位保管，切换回来时继续使用，不能在这里释放。
    if (g_pipe.ready)
    {
        g_pipe.source.release();
        g_pipe.down.release();
        g_pipe.mid.release();
        g_pipe.bg.release();
        g_pipe.zero.release();
        g_pipe.shA.release(); g_pipe.shB.release(); g_pipe.inA.release(); g_pipe.inB.release();
        g_pipe.shW = g_pipe.shH = 0;
        g_pipe.lumTex.release();
        if (g_pipe.lumStage) { g_pipe.lumStage->Release(); g_pipe.lumStage = nullptr; }
        g_pipe.lumPending = false;
        if (g_pipe.ovSrv) { g_pipe.ovSrv->Release(); g_pipe.ovSrv = nullptr; }
        if (g_pipe.ovTex) { g_pipe.ovTex->Release(); g_pipe.ovTex = nullptr; }
        g_pipe.ovW = g_pipe.ovH = 0;
        g_pipe.ovVer = 0;
        g_pipe.ovValid = false;
        g_pipe.ready = false;
    }

    if (!g_pipe.vs)
    {
        char* src = read_text_file(hlsl_path());
        if (!src)
        {
            logf("玻璃管线：读不到 %s", GLASS_HLSL_PATH);
            return false;
        }
        ID3DBlob* vsb = compile_entry(src, "VSMain", "vs_5_0");
        ID3DBlob* dnb = compile_entry(src, "PSDown", "ps_5_0");
        ID3DBlob* blb = compile_entry(src, "PSBlurDense", "ps_5_0");
        ID3DBlob* b9b = compile_entry(src, "PSBlur", "ps_5_0");
        ID3DBlob* shb = compile_entry(src, "PSShadow", "ps_5_0");
        ID3DBlob* inb = compile_entry(src, "PSInner", "ps_5_0");
        ID3DBlob* cpb = compile_entry(src, "PSComposite", "ps_5_0");
        ID3DBlob* ovb = compile_entry(src, "PSOverlay", "ps_5_0");
        HeapFree(GetProcessHeap(), 0, src);
        if (!vsb || !dnb || !blb || !b9b || !shb || !inb || !cpb)
        {
            if (vsb) vsb->Release();
            if (dnb) dnb->Release();
            if (blb) blb->Release();
            if (b9b) b9b->Release();
            if (shb) shb->Release();
            if (inb) inb->Release();
            if (cpb) cpb->Release();
            return false;
        }
        g_dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), nullptr, &g_pipe.vs);
        g_dev->CreatePixelShader(dnb->GetBufferPointer(), dnb->GetBufferSize(), nullptr, &g_pipe.psDown);
        g_dev->CreatePixelShader(blb->GetBufferPointer(), blb->GetBufferSize(), nullptr, &g_pipe.psBlur);
        g_dev->CreatePixelShader(b9b->GetBufferPointer(), b9b->GetBufferSize(), nullptr, &g_pipe.psBlur9);
        g_dev->CreatePixelShader(shb->GetBufferPointer(), shb->GetBufferSize(), nullptr, &g_pipe.psShadow);
        g_dev->CreatePixelShader(inb->GetBufferPointer(), inb->GetBufferSize(), nullptr, &g_pipe.psInner);
        g_dev->CreatePixelShader(cpb->GetBufferPointer(), cpb->GetBufferSize(), nullptr, &g_pipe.psComp);
        if (ovb)
        {
            g_dev->CreatePixelShader(ovb->GetBufferPointer(), ovb->GetBufferSize(), nullptr, &g_pipe.psOverlay);
            if (!g_pipe.psOverlay) logf("玻璃管线：前景叠加着色器创建失败，文字保持玻璃下模糊");
            ovb->Release();
        }
        else
        {
            logf("玻璃管线：PSOverlay 编译失败，前景图层不可用（文字仍会被玻璃磨砂）");
        }
        vsb->Release();
        dnb->Release();
        blb->Release();
        b9b->Release();
        shb->Release();
        inb->Release();
        cpb->Release();
        if (!g_pipe.vs || !g_pipe.psDown || !g_pipe.psBlur || !g_pipe.psBlur9 ||
            !g_pipe.psShadow || !g_pipe.psInner || !g_pipe.psComp) return false;

        D3D11_BUFFER_DESC cbd = {};
        cbd.ByteWidth = sizeof(GlassCb);
        cbd.Usage = D3D11_USAGE_DYNAMIC;
        cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        if (FAILED(g_dev->CreateBuffer(&cbd, nullptr, &g_pipe.cb))) return false;

        D3D11_SAMPLER_DESC smpDesc = {};
        smpDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        smpDesc.AddressU = smpDesc.AddressV = smpDesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
        smpDesc.MaxLOD = D3D11_FLOAT32_MAX;
        if (FAILED(g_dev->CreateSamplerState(&smpDesc, &g_pipe.smp))) return false;

        D3D11_RASTERIZER_DESC rd = {};
        rd.FillMode = D3D11_FILL_SOLID;
        rd.CullMode = D3D11_CULL_NONE;
        rd.ScissorEnable = TRUE;
        rd.DepthClipEnable = TRUE;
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

    D3D11_TEXTURE2D_DESC sd = g_rtDesc;
    sd.Usage = D3D11_USAGE_DEFAULT;
    sd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    sd.CPUAccessFlags = 0;
    sd.MipLevels = 1;
    sd.ArraySize = 1;
    sd.SampleDesc.Count = 1;
    sd.SampleDesc.Quality = 0;
    sd.MiscFlags = 0;
    sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    if (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.source.tex)) || !g_pipe.source.tex) return false;
    if (FAILED(g_dev->CreateShaderResourceView(g_pipe.source.tex, nullptr, &g_pipe.source.srv))) return false;
    sd.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
    if (!g_pipe.clean && (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.clean)) || !g_pipe.clean)) return false;
    if (!g_pipe.out && (FAILED(g_dev->CreateTexture2D(&sd, nullptr, &g_pipe.out)) || !g_pipe.out)) return false;

    const UINT hw = W / 2 ? W / 2 : 1;
    const UINT hh = H / 2 ? H / 2 : 1;
    if (!make_target(g_dev, hw, hh, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.down) ||
        !make_target(g_dev, hw, hh, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.mid) ||
        !make_target(g_dev, hw, hh, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.bg) ||
        !make_target(g_dev, 1, 1, DXGI_FORMAT_B8G8R8A8_UNORM, true, &g_pipe.zero) ||
        !make_target(g_dev, 5, 5, DXGI_FORMAT_B8G8R8A8_UNORM, false, &g_pipe.lumTex))
    {
        return false;
    }
    {
        D3D11_TEXTURE2D_DESC ld = {};
        ld.Width = 5; ld.Height = 5; ld.MipLevels = 1; ld.ArraySize = 1;
        ld.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        ld.SampleDesc.Count = 1;
        ld.Usage = D3D11_USAGE_STAGING;
        ld.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(g_dev->CreateTexture2D(&ld, nullptr, &g_pipe.lumStage)) || !g_pipe.lumStage) return false;
        g_pipe.lumPending = false;
        g_pipe.lastLumMs = 0;
    }

    if (!g_pipe.frameRtv && FAILED(g_dev->CreateRenderTargetView(g_rtTex, nullptr, &g_pipe.frameRtv))) return false;

    g_pipe.W = W;
    g_pipe.H = H;
    g_pipe.ready = true;
    logf("玻璃管线：就绪 %ux%u（目标 %p 槽=%d）", W, H, g_rtTex, g_slotCur);
    return true;
}

/// 取主屏尺寸。载荷只链接 d3d11/dxgi，不额外依赖 user32 的导入库，这里运行时解析入口。
static int screen_metric(int index)
{
    static int (WINAPI* pfn)(int) = nullptr;
    static bool tried = false;
    if (!tried)
    {
        tried = true;
        HMODULE u = GetModuleHandleA("user32.dll");
        if (!u) u = LoadLibraryA("user32.dll");
        if (u) pfn = (int (WINAPI*)(int))(void*)GetProcAddress(u, "GetSystemMetrics");
    }
    return pfn ? pfn(index) : 0;
}

static UINT screen_metrics_width() { return (UINT)screen_metric(0); }  // SM_CXSCREEN
static UINT screen_metrics_height() { return (UINT)screen_metric(1); } // SM_CYSCREEN

/// 是否是自己管线持有的「中间绘制纹理」（降采样、模糊、投影、亮度、前景等）。
/// 这些纹理被绑成渲染目标只是我们自己作画的中间步骤，绝不能当作桌面呈现目标去跟随：
/// 曾出现 5x5 亮度纹理被误当目标、管线按 5x5 重建，随后 DWM 以 0x087A0001 崩溃。
/// 注意：槽位里的 s.tex 是 DWM 自己的桌面目标（只是被我们记了账），不属于这一类——
/// 它必须允许再次被切回；只有槽位里的 clean/out 才是我们自己新建的纹理。
static bool glass_is_own_texture(ID3D11Texture2D* tex)
{
    if (!tex) return false;
    if (tex == g_pipe.source.tex || tex == g_pipe.down.tex || tex == g_pipe.mid.tex ||
        tex == g_pipe.bg.tex || tex == g_pipe.zero.tex || tex == g_pipe.lumTex.tex ||
        tex == g_pipe.shA.tex || tex == g_pipe.shB.tex || tex == g_pipe.inA.tex || tex == g_pipe.inB.tex ||
        tex == g_pipe.clean || tex == g_pipe.out || tex == g_pipe.ovTex || tex == g_pipe.lumStage)
        return true;
    for (int i = 0; i < GLASS_SLOT_N; i++)
        if (g_slots[i].clean == tex || g_slots[i].out == tex) return true;
    return false;
}

/// DWM 绑定了与当前不同的桌面渲染目标：只接受与当前屏幕同尺寸、非多采样的 8 位目标。
/// 其余候选多为合成中间表面，忽略之，避免把玻璃画到不可见的临时纹理上。
static bool glass_switch_target(ID3D11RenderTargetView* rtv)
{
    if (!rtv || !g_rtTex || !g_ctx) return false;
    ID3D11Resource* res = nullptr;
    rtv->GetResource(&res);
    if (!res) return false;
    ID3D11Texture2D* tex = nullptr;
    if (FAILED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&tex)) || !tex)
    {
        res->Release();
        return false;
    }
    res->Release();
    if (tex == g_rtTex || glass_is_own_texture(tex))
    {
        tex->Release();
        return false;
    }
    D3D11_TEXTURE2D_DESC desc = {};
    tex->GetDesc(&desc);
    // 只跟随与屏幕同尺寸或按行对齐分配的合成目标（见下），其余候选一律拒收。
    const UINT screenW = screen_metrics_width();
    const UINT screenH = screen_metrics_height();
    const bool screenSized = screenW > 0 && screenH > 0 && desc.Width == screenW && desc.Height == screenH;
    // 换壁纸后 DWM 重建的合成目标按行对齐分配：与屏幕同宽、高度比屏幕多出几行（1920x1080 → 1920x1088），
    // 可见画面仍落在左上角与屏幕等大的区域。这类目标一并接受，否则会拒绝掉换壁纸之后唯一在用的那块目标。
    const bool heightAligned = screenW > 0 && screenH > 0 && desc.Width == screenW &&
                               desc.Height > screenH && desc.Height <= screenH + 32;
    const bool fmtOk = desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM || desc.Format == DXGI_FORMAT_R8G8B8A8_UNORM;
    const bool exactPoolReady = InterlockedCompareExchange(&g_exactBbN, 0, 0) > 0;
    if ((!screenSized && (!heightAligned || exactPoolReady)) || !fmtOk || desc.SampleDesc.Count > 1)
    {
        const LONG r = InterlockedIncrement(&g_targetRejects);
        if (r <= 12)
            logf("渲染目标候选忽略 %ux%u fmt=%u 采样=%u（屏幕 %ux%u）", desc.Width, desc.Height,
                 (unsigned)desc.Format, desc.SampleDesc.Count, screenW, screenH);
        // 仅为诊断而统计：被拒的候选里若同一张被逐帧反复绑定，记录下来便于排查，
        // 但绝不据此「改为跟随」——此前按常驻候选跟随会把 5x5 之类的小中间表面当成桌面目标，
        // 管线按其尺寸重建后 DWM 直接崩溃（0x087A0001）。桌面目标只认与屏幕同宽、
        // 等高或高出不超过 32 行的那一档（见上）。
        // 也只统计与屏幕同宽的候选：尺寸明显偏小的必是合成中间表面（含我们自己的纹理），不占表项。
        if (desc.Width == screenW)
        {
            struct rej_stat { ID3D11Texture2D* tex; LONG n; };
            static rej_stat rej[8] = {};
            int slot = -1;
            for (int i = 0; i < 8; i++)
            {
                if (rej[i].tex == tex) { slot = i; break; }
                if (slot < 0 && rej[i].tex == nullptr) slot = i;
            }
            if (slot >= 0)
            {
                if (rej[slot].tex != tex) { rej[slot].tex = tex; rej[slot].n = 0; }
                const LONG rn = InterlockedIncrement(&rej[slot].n);
                if (rn == 120)
                    logf("候选持续绑定 %p %ux%u fmt=%u（已绑定 %ld 次，屏幕 %ux%u，仅记录不跟随）", tex,
                         desc.Width, desc.Height, (unsigned)desc.Format, (long)rn, screenW, screenH);
            }
        }
        tex->Release();
        return false;
    }
    ID3D11Device* dev = nullptr;
    tex->GetDevice(&dev);
    if (!dev || dev != g_dev)
    {
        if (dev) dev->Release();
        tex->Release();
        return false;
    }
    dev->Release();
    glass_register_target(tex, desc);
    return true;
}

/// 登记一次待应用的渲染目标切换，等合成线程在安全时刻换过去。
static void glass_register_target(ID3D11Texture2D* tex, const D3D11_TEXTURE2D_DESC& desc)
{
    ID3D11Texture2D* oldPending = g_pendingTarget;
    g_pendingTarget = tex; // 持有 QueryInterface 增加的一份引用
    g_pendingDesc = desc;
    InterlockedExchange(&g_hasPendingTarget, 1);
    const LONG n = InterlockedIncrement(&g_targetSwitches);
    if (n <= 16)
    {
        logf("登记渲染目标切换 #%ld：%ux%u 用法=%u 绑定=0x%x 杂项=0x%x 质量=%u（待切换，来源=%s，旧 %p -> 新 %p）", (long)n, desc.Width, desc.Height,
             (unsigned)desc.Usage, (unsigned)desc.BindFlags, (unsigned)desc.MiscFlags, desc.Format, g_switchSrc,
             oldPending ? oldPending : g_rtTex, tex);
        log_target_switch_context("登记", tex, desc.Width, desc.Height);
    }
    if (oldPending) oldPending->Release();
}

/// 以 PostRender 时刻上下文真正绑定的渲染目标为准跟随：复用 glass_switch_target 的校验与登记。
static void glass_follow_bound_target()
{
    if (!on_ctx_thread()) return;
    if (!g_ctx || !g_rtTex) return;
    // 只在最近 1 秒内没有任何真实绑定事件（挂钩槽位绑定、交换链后备缓冲投送）时才兜底跟随上下文绑定。
    // 真实绑定事件持续出现时，上下文上的绑定可能只是卸载/切换阶段留下的残留（翻转窗关闭后尤其明显：
    // 残留绑定指向刚退役的翻转交换链缓冲，而桌面已回到主交换链缓冲），此时跟随它会把自持目标
    // 拽进不再上屏的旧纹理，玻璃在屏幕上整块消失且之后每次切换都会被再拽回去。
    const LONG rbt = InterlockedCompareExchange(&g_lastRealBindTick, 0, 0);
    if (rbt != 0 && (DWORD)(GetTickCount() - (DWORD)rbt) < 1000)
    {
        static volatile LONG skipLogs = 0;
        const LONG sl = InterlockedIncrement(&skipLogs);
        if (sl <= 6 || (sl % 500) == 0)
            logf("跟随绑定跳过：%lu ms 前有真实绑定事件，不覆盖当前自持目标 %p",
                 (unsigned long)(GetTickCount() - (DWORD)rbt), (void*)g_rtTex);
        return;
    }
    __try
    {
        ID3D11RenderTargetView* rtv = nullptr;
        g_ctx->OMGetRenderTargets(1, &rtv, nullptr);
        static volatile LONG q = 0;
        const LONG qn = InterlockedIncrement(&q);
        if (!rtv)
        {
            if (qn % 200 == 0) logf("PostRender 时上下文没有绑定任何渲染目标（第 %ld 次）", (long)qn);
            return;
        }
        g_switchSrc = "跟随绑定";
        glass_switch_target(rtv);
        {
            ID3D11Resource* res = nullptr;
            rtv->GetResource(&res);
            ID3D11Texture2D* tex = nullptr;
            if (res && SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&tex)) && tex)
            {
                D3D11_TEXTURE2D_DESC d = {};
                tex->GetDesc(&d);
                static volatile LONG bindLogs = 0;
                if (tex != g_rtTex && InterlockedIncrement(&bindLogs) <= 24)
                    logf("绑定跟随 当前绑定=%p %ux%u 同自持=0（自持 %p）", tex, d.Width, d.Height, g_rtTex);
                else if (qn % 200 == 0)
                    logf("PostRender 绑定目标 %p %ux%u 同自持=%d", tex, d.Width, d.Height, tex == g_rtTex ? 1 : 0);
                tex->Release();
            }
            if (res) res->Release();
        }
        rtv->Release();
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        logf("读取当前绑定目标发生异常");
    }
}

/// 在合成线程上应用已登记的渲染目标切换。旧目标上画的玻璃状态不能带到新目标上，
/// 但也不能丢弃：存回旧目标的槽位，新目标若以前画过就把它的状态取回来。
static void glass_apply_pending_target(void)
{
    if (!on_ctx_thread()) return;   // 非合成线程不消费待切换登记，留给上下文线程处理
    if (InterlockedCompareExchange(&g_hasPendingTarget, 0, 0) == 0) return;
    ID3D11Texture2D* tex = nullptr;
    D3D11_TEXTURE2D_DESC desc = {};
    // 与挂钩线程的登记简单串行：先取走当前待切换目标。
    InterlockedExchange(&g_hasPendingTarget, 0);
    tex = g_pendingTarget;
    desc = g_pendingDesc;
    g_pendingTarget = nullptr;
    if (!tex) return;
    // 兜底：只允许与屏幕同宽、且高度等于屏幕或仅多出若干对齐行（<=32）的 8 位单采样目标。
    // 任何其它尺寸（例如 5x5 的亮度/中间表面）一旦被当成桌面目标，管线会按错误尺寸重建并
    // 往更小的纹理上做越界拷贝，最终导致 DWM 崩溃；这里直接丢弃这次切换登记。
    {
        const UINT sw = screen_metrics_width();
        const UINT sh = screen_metrics_height();
        const bool fmtOk = desc.Format == DXGI_FORMAT_B8G8R8A8_UNORM || desc.Format == DXGI_FORMAT_R8G8B8A8_UNORM;
        const bool geoOk = sw > 0 && sh > 0 && desc.Width == sw &&
                           desc.Height >= sh && desc.Height <= sh + 32 && desc.SampleDesc.Count == 1;
        if (!geoOk || !fmtOk)
        {
            static volatile LONG badLogs = 0;
            if (InterlockedIncrement(&badLogs) <= 8)
                logf("丢弃不合规的目标切换登记 %ux%u fmt=%u 采样=%u（屏幕 %ux%u）", desc.Width, desc.Height,
                     (unsigned)desc.Format, desc.SampleDesc.Count, sw, sh);
            tex->Release();
            return;
        }
    }
    ID3D11Texture2D* old = g_rtTex;
    // 1) 当前目标的玻璃状态存回它自己的槽位。
    if (g_slotCur >= 0 && g_slotCur < GLASS_SLOT_N && g_slots[g_slotCur].tex == old)
    {
        glass_slot_stash_active();
    }
    else
    {
        // 状态不属于任何槽位（异常遗留）：不能带到新目标上，直接释放。
        if (g_pipe.frameRtv) { g_pipe.frameRtv->Release(); g_pipe.frameRtv = nullptr; }
        if (g_pipe.clean) { g_pipe.clean->Release(); g_pipe.clean = nullptr; }
        if (g_pipe.out) { g_pipe.out->Release(); g_pipe.out = nullptr; }
        g_pipe.cleanValid = false;
        g_pipe.lastUsed = 0;
        g_pipe.probeValid = false;
        g_pipe.rebasePending = false;
    }
    g_slotCur = -1;
    // 2) 新目标：以前画过的槽位原样取回（它里面残留的玻璃就认得出来、能正确还原）；
    //    没画过的新目标开一个空槽位。
    int hit = glass_slot_find(tex);
    bool reused = hit >= 0;
    if (hit < 0) hit = glass_slot_alloc(tex, desc);
    g_rtTex = tex;
    remember_known_tex(tex);
    g_rtDesc = desc;
    if (hit >= 0)
    {
        glass_slot_take_active(hit);
        g_slotCur = hit;
        g_slots[hit].stamp = ++g_slotClock;
    }
    InterlockedExchange(&g_probeBurst, 30);
    const LONG n = InterlockedIncrement(&g_targetSwitches);
    if (n <= 32)
        logf("应用渲染目标切换：%ux%u 用法=%u 绑定=0x%x 杂项=0x%x 质量=%u（旧 %p -> 新 %p）", desc.Width, desc.Height,
             (unsigned)desc.Usage, (unsigned)desc.BindFlags, (unsigned)desc.MiscFlags, desc.Format, old, g_rtTex);
    if (n <= 32)
    {
        static volatile LONG slotLogs = 0;
        if (InterlockedIncrement(&slotLogs) <= 32)
            logf("目标状态槽位=%d 命中旧状态=%d（cleanValid=%d probeValid=%d lastUsed=%u）", hit, reused ? 1 : 0,
                 g_pipe.cleanValid ? 1 : 0, g_pipe.probeValid ? 1 : 0, (unsigned)g_pipe.lastUsed);
    }
    if (n <= 32) glass_trace_dump("应用目标切换");
    if (old) old->Release();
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

/// 心跳：载荷每帧给宿主留一个帧计数，宿主据此判断「载荷是否在跑」。
/// 宿主界面需要这条信息，否则开关打开却看不到玻璃时无从判断原因。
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

/// 每帧在合成器内部绘制玻璃。参数来自宿主共享内存，缺失时用默认布置。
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
    g_ctx->Flush();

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
            g_ctx->Flush();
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
            const HRESULT mhr = g_ctx->Map(g_pipe.lumStage, 0, D3D11_MAP_READ, 0, &m);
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
            g_ctx->Flush();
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
/// 由跳板每次 PreRender 调用进入。必须保持轻量。
extern "C" void* g_passSelf = nullptr;
extern "C" void* g_afterSelf = nullptr;

// 诊断·命中顺序环：记录最近的钩子命中编号（1=PostRender 返回后玻璃绘制完成，2..45=DwmDiscTick 的 id），
// 用于在发现「画完后的探测像素被改」时回看这期间依次发生过哪些钩子。仅诊断，不做同步。
static volatile LONG g_traceW = 0;
static LONG g_traceRing[96] = {};
static inline void glass_trace_push(LONG v)
{
    const LONG i = InterlockedIncrement(&g_traceW);
    g_traceRing[(i - 1) % 96] = v;
}
static void glass_trace_dump(const char* why)
{
    char buf[480];
    int off = 0;
    const LONG w = InterlockedCompareExchange(&g_traceW, 0, 0);
    const LONG cnt = w < 96 ? w : 96;
    off += snprintf(buf + off, sizeof(buf) - off, "最近命中序列(%s，旧->新):", why);
    for (LONG k = cnt; k > 0 && off < (int)sizeof(buf) - 10; k--)
    {
        const LONG v = g_traceRing[((w - k) % 96 + 96) % 96];
        off += snprintf(buf + off, sizeof(buf) - off, " %ld", (long)v);
    }
    logf("%s", buf);
}

// 诊断：登记目标切换时记录触发上下文（线程、是否 dwm 立即上下文）与当时的钩子命中序列。
static void log_target_switch_context(const char* tag, void* tex, UINT w, UINT h)
{
    logf("目标切换%s上下文：tid=%lu 绑定上下文=%p（dwm 立即上下文=%p，绑定者同立即上下文=%d） %ux%u %p",
         tag, (unsigned long)GetCurrentThreadId(), g_slotBindCtx, (void*)g_ctx,
         g_slotBindCtx && (void*)g_ctx == g_slotBindCtx ? 1 : 0, w, h, tex);
    glass_trace_dump("目标切换");
    g_slotBindCtx = nullptr;
}

static void log_stack(const char* tag, int maxFrames);   // 定义在文件后部，这里提前声明供各钩子打调用栈
static void log_raw_stack(const char* tag);   // 原始栈扫描（不依赖 unwind，绕过汇编跳板缺 .pdata 的问题）

extern "C" void DwmPassTick(void* self)
{
    glass_trace_push(1);
    STAGE("tick-entry");
    const LONG n = InterlockedIncrement(&g_hits);
    if (n == 1)
    {
        g_self = self;
        if (g_firstHit) SetEvent(g_firstHit);
    }
    if (n <= 2) log_stack("PostRender 栈", 16);
    if (n <= 2) log_raw_stack("PostRender");

    if (InterlockedCompareExchange(&g_ready, 0, 0) == 0) return;
    if (!g_ctx) return;
    if (!on_ctx_thread()) return;
    if (glass_device_gone()) return;


    // 换壁纸时 DWM 会重建呈现资源：新目标可能没有经过挂钩的绑定槽位（或绑定早于挂钩生效），
    // 只靠绑定回调跟不到它，结果载荷继续画进已经不上屏的旧纹理，屏幕上的玻璃就整块消失。
    // 这里在 PostRender 里直接问上下文「现在绑的是哪张纹理」，以它为准跟随。
    glass_follow_bound_target();

    glass_apply_pending_target();

    if (!g_rtTex)
    {
        if (!prepare(nullptr))
        {
            // 当前上下文没有绑定渲染目标：多半是捕获到的不是合成所用的那一个，
            // 清空后等跳板再从后续调用里捕获。
            if (g_dev) { g_dev->Release(); g_dev = nullptr; }
            g_ctx = nullptr;
            InterlockedExchange(&g_ready, 0);
            logf("捕获到的上下文没有渲染目标，等待下一次捕获");
            return;
        }
    }

    if (!g_band) return;

    // 启动瞬间 dwm 的合成目标可能还是全零（桌面尚未画进这块目标）；此时采样没有意义，
    // 会把黑帧当成首帧导出去。首帧前先探测取证像素，仍为全零就跳过本帧，等合成完成后再计数。
    if (InterlockedCompareExchange(&g_framesDrawn, 0, 0) == 0 && g_rtTex)
    {
        STAGE("zero-guard");
        unsigned char chk[4] = {};
        if (!read_band_pixel(g_rtTex, chk) || (chk[0] == 0 && chk[1] == 0 && chk[2] == 0 && chk[3] == 0))
        {
            static int zeroWaits = 0;
            if (zeroWaits++ < 8) logf("首帧采样区为全零，等待桌面画入合成目标（第 %d 次）", zeroWaits);
            return;
        }
    }

    const LONG frame = InterlockedIncrement(&g_framesDrawn);
    bool hbPreOk = false; unsigned char hbPrePx[4] = {};

    STAGE("pipe-begin");
    InterlockedExchange(&g_inPayload, 1);
    ID3D11Texture2D* cleanBlurSrc = g_cleanMasterTex; // 永远只用从不写入的主画布，绝不回退采样 g_rtTex 防自采
    const bool drawn = glass_pipe_frame(cleanBlurSrc);
    InterlockedExchange(&g_inPayload, 0);
    if (drawn) glass_trace_push(101);
    STAGE("pipe-done");
    static LONG lastLoggedSwitch = 0;
    const LONG swNow = InterlockedCompareExchange(&g_targetSwitches, 0, 0);
    if (swNow != lastLoggedSwitch && swNow <= 20)
    {
        lastLoggedSwitch = swNow;
        logf("渲染目标切换后完成一帧 帧=%ld 绘制=%d 切换次数=%ld", frame, drawn ? 1 : 0, swNow);
    }
    // 定期记录一次合成器当前绑定的渲染目标，便于排查壁纸切换等场景下画面为何不可见。
    {
        static DWORD lastDiagMs = 0;
        static int diagCount = 0;
        const DWORD diagNow = GetTickCount();
        if (lastDiagMs == 0) lastDiagMs = diagNow;
        if (diagNow - lastDiagMs >= 2000 && diagCount < 80)
        {
            lastDiagMs = diagNow;
            diagCount++;
            STAGE("diag-om");
            ID3D11RenderTargetView* br = nullptr;
            g_ctx->OMGetRenderTargets(1, &br, nullptr);
            void* btex = nullptr;
            if (br)
            {
                ID3D11Resource* bres = nullptr;
                br->GetResource(&bres);
                if (bres)
                {
                    ID3D11Texture2D* bt = nullptr;
                    if (SUCCEEDED(bres->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&bt)) && bt)
                    {
                        btex = bt;
                        bt->Release();
                    }
                    bres->Release();
                }
                br->Release();
            }
            STAGE("diag-readnow");
            unsigned char nowPx[4] = {}, srcPx[4] = {};
            const bool gotNow = read_pixel_at(g_rtTex, (UINT)g_pipe.lastX[0] + (UINT)g_pipe.lastW[0] - 24, (UINT)g_pipe.lastY[0] + (UINT)g_pipe.lastH[0] / 2, nowPx);
            STAGE("diag-readsrc");
            const bool gotSrc = g_pipe.source.tex ? read_pixel_at(g_pipe.source.tex, (UINT)g_pipe.lastX[0] + (UINT)g_pipe.lastW[0] - 24, (UINT)g_pipe.lastY[0] + (UINT)g_pipe.lastH[0] / 2, srcPx) : false;
            logf("玻璃管线：心跳 帧=%ld 自持目标=%p 当前绑定=%p 绘制=%d 画前=%02X%02X%02X 目标像素=%02X%02X%02X 采样源=%02X%02X%02X get=%d%d",
                 frame, g_rtTex, btex, drawn ? 1 : 0,
                 hbPreOk ? hbPrePx[2] : 0, hbPreOk ? hbPrePx[1] : 0, hbPreOk ? hbPrePx[0] : 0,
                 gotNow ? nowPx[2] : 0, gotNow ? nowPx[1] : 0, gotNow ? nowPx[0] : 0,
                 gotSrc ? srcPx[2] : 0, gotSrc ? srcPx[1] : 0, gotSrc ? srcPx[0] : 0,
                 gotNow ? 1 : 0, gotSrc ? 1 : 0);
            // 诊断：换壁纸后玻璃看不到——回读所有候选整屏纹理在玻璃右缘采样点的像素，定位真正上屏的那张。
            if (g_pipe.lastUsed > 0 && g_pipe.lastW[0] > 64 && g_pipe.lastH[0] > 32)
            {
                const UINT cx = (UINT)g_pipe.lastX[0] + (UINT)g_pipe.lastW[0] - 24;
                const UINT cy = (UINT)g_pipe.lastY[0] + (UINT)g_pipe.lastH[0] / 2;
                char dl[3072];
                int doff = snprintf(dl, sizeof(dl), "候选纹理像素 @%u,%u:", cx, cy);
                unsigned char cpx[4] = {};
                if (read_pixel_at(g_rtTex, cx, cy, cpx))
                    doff += snprintf(dl + doff, sizeof(dl) - doff, " rt=%p:%02X%02X%02X", (void*)g_rtTex, cpx[2], cpx[1], cpx[0]);
                const LONG cn = InterlockedCompareExchange(&g_candN, 0, 0);
                for (LONG ci = 0; ci < cn && ci < 48 && doff < (int)sizeof(dl) - 48; ci++)
                {
                    void* tp = g_candTex[ci];
                    if (!tp || tp == (void*)g_rtTex) continue;
                    if (read_pixel_at((ID3D11Texture2D*)tp, cx, cy, cpx))
                        doff += snprintf(dl + doff, sizeof(dl) - doff, " c%ld=%p:%02X%02X%02X", (long)ci, tp, cpx[2], cpx[1], cpx[0]);
                }
                if (g_dxgiSwapchain)
                {
                    IDXGISwapChain* scd = (IDXGISwapChain*)g_dxgiSwapchain;
                    for (UINT bi = 0; bi < 2 && doff < (int)sizeof(dl) - 48; bi++)
                    {
                        ID3D11Texture2D* bbd = nullptr;
                        if (SUCCEEDED(scd->GetBuffer(bi, __uuidof(ID3D11Texture2D), (void**)&bbd)) && bbd)
                        {
                            if (bbd != g_rtTex && read_pixel_at(bbd, cx, cy, cpx))
                                doff += snprintf(dl + doff, sizeof(dl) - doff, " bb%u=%p:%02X%02X%02X", bi, (void*)bbd, cpx[2], cpx[1], cpx[0]);
                            bbd->Release();
                        }
                    }
                }
                logf("%s", dl);
            }
        }
    }
    STAGE("tick-end");
    if (!drawn)
    {

    }
    STAGE("idle");
}

/// CDDisplayRenderTarget::RenderAndPresent 的入口回调：只做目标发现，
/// 不在这里访问 g_ctx，避免跨线程操作 DWM 的立即上下文。
static void sw_test_write(const char* where);
static bool safe_read_ptr(const void* p, void* out);
static const char* which_module(const void* p, unsigned long* rva)
{
    if (!p) return nullptr;
    HMODULE h = nullptr;
    if (!GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            (LPCSTR)p, &h) || !h)
        return nullptr;
    char path[MAX_PATH] = {};
    if (!GetModuleFileNameA(h, path, MAX_PATH)) return nullptr;
    const char* base = path;
    for (const char* q = path; *q; q++) if (*q == '\\' || *q == '/') base = q + 1;
    // 调用方会同时持有多条日志语句的模块名，分配到小环形缓冲防止互相覆盖。
    static char ring[16][64];
    static int slot = 0;
    char* out = ring[slot++ & 15];
    lstrcpynA(out, base, 64);
    const IMAGE_DOS_HEADER* dos = (const IMAGE_DOS_HEADER*)h;
    const IMAGE_NT_HEADERS* nt = (const IMAGE_NT_HEADERS*)((const char*)h + dos->e_lfanew);
    const unsigned char* b = (const unsigned char*)h;
    if ((const unsigned char*)p >= b && (const unsigned char*)p < b + nt->OptionalHeader.SizeOfImage)
        if (rva) *rva = (unsigned long)((const unsigned char*)p - b);
    return out;
}

// 诊断：抓取当前线程的调用栈返回地址，只记录落在已知模块里的符号。
static void log_stack(const char* tag, int maxFrames)
{
    void* frames[32] = {};
    const USHORT n = RtlCaptureStackBackTrace(1, 32, frames, nullptr);
    char buf[1200];
    int off = snprintf(buf, sizeof(buf), "%s 栈:", tag);
    for (int i = 0; i < (int)n && i < maxFrames && off < (int)sizeof(buf) - 80; i++)
    {
        unsigned long rva = 0;
        const char* m = which_module(frames[i], &rva);
        if (!m) continue;
        off += snprintf(buf + off, sizeof(buf) - off, " %s+0x%lX", m, rva);
    }
    logf("%s", buf);
}

// 诊断：直接按 8 字节步进扫描当前线程栈上的返回地址，只保留落在图形相关模块里的项。
// 汇编跳板没有 .pdata，RtlCaptureStackBackTrace 走到跳板就断了（上一轮只剩 dwm_pass.dll 两帧），
// 原始扫描不受此限，再结合全量符号表把 RVA 反查成函数名。
static void log_raw_stack(const char* tag)
{
    __try
    {
        ULONG_PTR* sp = (ULONG_PTR*)_AddressOfReturnAddress();
        char buf[1800];
        int off = snprintf(buf, sizeof(buf), "%s 原始栈:", tag);
        int cnt = 0;
        for (int i = 0; i < 400 && off < (int)sizeof(buf) - 48; i++)
        {
            // 到栈顶未提交页/保护页边界即停止，避免把本可由 SEH 恢复的越界读当成 VEH 异常记录。
            if (!readable(sp + i, sizeof(ULONG_PTR))) break;
            ULONG_PTR v = sp[i];
            unsigned long rva = 0;
            const char* m = which_module((void*)v, &rva);
            if (!m) continue;
            if (strcmp(m, "dwmcore.dll") != 0 && strcmp(m, "dcomp.dll") != 0 && strcmp(m, "dxgi.dll") != 0 &&
                strcmp(m, "d2d1.dll") != 0 && strcmp(m, "d3d11.dll") != 0 && strcmp(m, "win32u.dll") != 0)
                continue;
            off += snprintf(buf + off, sizeof(buf) - off, " %s+0x%lX", m, rva);
            if (++cnt >= 26) break;
        }
        logf("%s", buf);
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        logf("%s 原始栈读取异常", tag);
    }
}

// 崩溃定位：访问违例时把栈上的返回地址落到日志里（g_stage 定义在文件前部）。
static LONG CALLBACK payload_veh(PEXCEPTION_POINTERS ep)
{
    if (!ep || !ep->ExceptionRecord || !ep->ContextRecord) return EXCEPTION_CONTINUE_SEARCH;
    const DWORD code = ep->ExceptionRecord->ExceptionCode;
    if (code != EXCEPTION_ACCESS_VIOLATION && code != EXCEPTION_ILLEGAL_INSTRUCTION &&
        code != EXCEPTION_STACK_OVERFLOW && code != EXCEPTION_INT_DIVIDE_BY_ZERO)
        return EXCEPTION_CONTINUE_SEARCH;
    const CONTEXT* c = ep->ContextRecord;
    unsigned long r = 0;
    const char* m = which_module((const void*)c->Rip, &r);
    logf("VEH 异常 code=%08lX rip=%p(%s+0x%lX) rsp=%p stage=%s", (unsigned long)code,
         (void*)c->Rip, m ? m : "?", r, (void*)c->Rsp, (const char*)g_stage);
    const uintptr_t* sp = (const uintptr_t*)c->Rsp;
    int logged = 0;
    for (int i = 0; i < 400 && logged < 40; i++)
    {
        const uintptr_t* slot = sp + i;
        if (!readable(slot, sizeof(void*))) break;
        const void* v = (const void*)(*slot);
        unsigned long rv = 0;
        const char* mm = which_module(v, &rv);
        if (mm && (strstr(mm, "dwmcore") || strstr(mm, "dwm_pass") || strstr(mm, "d3d11") ||
                   strstr(mm, "dcomp") || strstr(mm, "dxgi")))
        {
            logf("  stk[%d]=%s+0x%lX", i, mm, rv);
            logged++;
        }
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

static void* g_swCapture = nullptr;
static volatile LONG g_swTests = 0;

/// 实验：把测试色带直接写进 CLegacySwapChain 持有的四个 1920x1080 纹理，观察是否上屏。
static void sw_test_write(const char* where)
{
    if (!g_ctx || !g_band || !g_swCapture) return;
    D3D11_BOX mb = {};
    mb.left = 0; mb.top = 0; mb.front = 0; mb.right = 640; mb.bottom = 96; mb.back = 1;
    for (int i = 0; i < 4; i++)
    {
        ID3D11Texture2D* t = nullptr;
        if (!safe_read_ptr((const char*)g_swCapture + 0x148 + i * 8, &t) || !t) continue;
        void* vt = nullptr;
        if (!safe_read_ptr(t, &vt) || vt != g_texVt) continue;
        ID3D11Device* td = nullptr;
        t->GetDevice(&td);
        if (td != g_dev)
        {
            if (g_swTests < 8) logf("色带写入 %s：缓冲#%d 设备不同 t=%p td=%p g_dev=%p", where, i, t, td, g_dev);
        }
        else
        {
            g_ctx->CopySubresourceRegion(t, 0, 640, 300, 0, g_band, 0, &mb);
            if (g_swTests < 12) logf("色带写入 %s：缓冲#%d tex=%p 与自持目标相同=%d", where, i, t, t == g_rtTex ? 1 : 0);
        }
        if (td) td->Release();
    }
    InterlockedIncrement(&g_swTests);
}

static int g_scanLogs = 0;
static void scan_gpu_objects(const char* tag, const void* base, size_t limit, int depth)
{
    if (!base || g_scanLogs > 90) return;
    MEMORY_BASIC_INFORMATION mbi;
    if (VirtualQuery(base, &mbi, sizeof(mbi)) != sizeof(mbi)) return;
    if (mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return;
    const size_t avail = (size_t)((const char*)mbi.BaseAddress + mbi.RegionSize - (const char*)base);
    if (avail < limit) limit = avail;
    for (size_t o = 0; o + 8 <= limit && g_scanLogs < 90; o += 8)
    {
        void* v = nullptr;
        if (!safe_read_ptr((const char*)base + o, &v)) continue;
        if (!v || (uintptr_t)v < 0x10000) continue;
        void* vt = nullptr;
        if (!safe_read_ptr(v, &vt) || !vt) continue;
        unsigned long vr = 0;
        const char* vtm = which_module(vt, &vr);
        if (!vtm) continue;
        if (strcmp(vtm, "d3d11.dll") == 0)
        {
            IUnknown* unk = (IUnknown*)v;
            ID3D11Texture2D* tex = nullptr;
            if (SUCCEEDED(unk->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&tex)) && tex)
            {
                D3D11_TEXTURE2D_DESC dd = {};
                tex->GetDesc(&dd);
                logf("扫描 %s+0x%zX: ID3D11Texture2D=%p %ux%u fmt=%u", tag, o, v, dd.Width, dd.Height, (unsigned)dd.Format);
                g_scanLogs++;
                tex->Release();
            }
            else
            {
                ID3D11RenderTargetView* rv = nullptr;
                if (SUCCEEDED(unk->QueryInterface(__uuidof(ID3D11RenderTargetView), (void**)&rv)) && rv)
                {
                    logf("扫描 %s+0x%zX: RTV=%p", tag, o, v);
                    g_scanLogs++;
                    rv->Release();
                }
                else
                {
                    logf("扫描 %s+0x%zX: d3d11 obj=%p vt=d3d11+0x%lX", tag, o, v, vr);
                    g_scanLogs++;
                }
            }
        }
        else if (strcmp(vtm, "dxgi.dll") == 0)
        {
            logf("扫描 %s+0x%zX: dxgi obj=%p vt=dxgi+0x%lX", tag, o, v, vr);
            g_scanLogs++;
        }
        else if (depth > 0 && strcmp(vtm, "dwmcore.dll") == 0)
        {
            // 仅跟进堆上分配的 dwm 对象，避免把静态数据区当对象扫。
            MEMORY_BASIC_INFORMATION vm;
            if (VirtualQuery(v, &vm, sizeof(vm)) == sizeof(vm) && vm.Type == MEM_PRIVATE)
            {
                logf("扫描 %s+0x%zX: dwm obj=%p vt=dwm+0x%lX", tag, o, v, vr);
                g_scanLogs++;
                char sub[64];
                snprintf(sub, sizeof(sub), "%s+%zX", tag, o);
                scan_gpu_objects(sub, v, 0x180, depth - 1);
            }
        }
    }
}


/// 真实交换链（CLegacySwapChain 内嵌的 IDXGISwapChain）的 Present/Present1 钩子：
/// 记录调用次数、对比缓冲，并在呈递前写入一条品红色带验证「在呈递瞬间写入」能否上屏。
extern "C" void DwmScTick(void* sc, int id)
{
    const LONG n = InterlockedIncrement(id == 8 ? &g_scHits8 : &g_scHits22);
    glass_trace_push(id == 8 ? 120 : 122);
    if (n <= 12 || (n % 200) == 0)
    {
        char lb[256];
        int lo = snprintf(lb, sizeof(lb), "交换链 Present 入口钩子 id=%d 命中 #%ld sc=%p tid=%lu ctxTid=%ld ready=%d used=%u",
                          id, (long)n, sc, (unsigned long)GetCurrentThreadId(), (long)g_ctxTid,
                          g_ready ? 1 : 0, (unsigned)g_pipe.lastUsed);
        IDXGISwapChain* chain = (IDXGISwapChain*)sc;
        for (UINT bi = 0; bi < 2 && lo < (int)sizeof(lb) - 60; bi++)
        {
            ID3D11Texture2D* bb = nullptr;
            if (SUCCEEDED(chain->GetBuffer(bi, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
            {
                lo += snprintf(lb + lo, sizeof(lb) - lo, " [buf%u=%p same=%d]", bi, bb, bb == g_rtTex ? 1 : 0);
                bb->Release();
            }
        }
        logf("%s", lb);
        char tag[48];
        snprintf(tag, sizeof(tag), "交换链 Present 入口 id=%d #%ld", id, (long)n);
        log_stack(tag, 20);
    }
    // 就在真实 IDXGISwapChain::Present 调用之前（D2D 已经把桌面画进后备缓冲、翻转/呈递尚未提交），
    // 把玻璃条带从输出纹理写进当前后备缓冲，让这一帧的呈递直接带上玻璃。
    if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0) return;
    if (!g_ready || !g_ctx || !g_rtTex || !g_pipe.out || g_pipe.lastUsed == 0) return;
    // 只能在与捕获时相同的渲染线程上使用 g_ctx，否则跳过写入（只保留命中日志）。
    if (GetCurrentThreadId() != (DWORD)InterlockedCompareExchange(&g_ctxTid, 0, 0)) return;
    IDXGISwapChain* chain = (IDXGISwapChain*)sc;
    ID3D11Texture2D* bb = nullptr;
    if (FAILED(chain->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb)) || !bb) return;
    D3D11_TEXTURE2D_DESC bd = {};
    bb->GetDesc(&bd);
    UINT copied = 0;
    if (bb == g_rtTex)
    {
        InterlockedExchange(&g_inPayload, 1);
        ImState saved;
        save_state(g_ctx, &saved);
        ID3D11RenderTargetView* noneRtv[1] = { nullptr };
        g_ctx->OMSetRenderTargets(1, noneRtv, nullptr);
        for (UINT i = 0; i < g_pipe.lastUsed && i < 8; i++)
        {
            D3D11_BOX b = {};
            b.left = (UINT)g_pipe.lastX[i];
            b.top = (UINT)g_pipe.lastY[i];
            b.front = 0;
            b.right = (UINT)(g_pipe.lastX[i] + g_pipe.lastW[i]);
            b.bottom = (UINT)(g_pipe.lastY[i] + g_pipe.lastH[i]);
            b.back = 1;
            if (b.right > b.left && b.bottom > b.top && b.right <= bd.Width && b.bottom <= bd.Height)
            {
                g_ctx->CopySubresourceRegion(bb, 0, b.left, b.top, 0, g_pipe.out, 0, &b);
                copied++;
            }
        }
        if (copied > 0) g_ctx->Flush();
        restore_state(g_ctx, &saved);
        InterlockedExchange(&g_inPayload, 0);
    }
    bb->Release();
    static volatile LONG logged = 0;
    if (copied > 0)
    {
        const LONG lc = InterlockedIncrement(&logged);
        if (lc <= 8 || (lc % 120) == 0)
            logf("交换链 Present 入口：已把 %u 个玻璃条带写进当前后备缓冲 #%ld", copied, (long)lc);
    }
    else if (bb != g_rtTex)
    {
        static volatile LONG notSame = 0;
        if (InterlockedIncrement(&notSame) <= 6)
            logf("交换链 Present 入口：当前后备缓冲=%p 与自持目标=%p 不同，未写入", bb, g_rtTex);
    }
}

/// CLegacyRenderTarget::RenderAndPresent 的入口回调：扫描对象里的 COM 指针与内嵌对象。
extern "C" void DwmPresentTick(void* self)
{
    const LONG n = InterlockedIncrement(&g_presentHits);
    if (n != 1 && n != 30) return;
    const bool first = n == 1;
    if (!first) g_scanLogs = 0;
    char buf[4096];
    int off = 0;
    off += snprintf(buf + off, sizeof(buf) - off, "LegacyRenderAndPresent self=%p arg1=%p arg2=%p",
                    self, (void*)g_presentArg1, (void*)g_presentArg2);
    logf("%s", buf);
    if (first)
    {
    const void* bases[2] = { self, (const void*)g_presentArg1 };
    const size_t lims[2] = { 0x2000, 0x400 };
    for (int pi = 0; pi < 2; pi++)
    {
        const char* base = (const char*)bases[pi];
        if (!base) continue;
        MEMORY_BASIC_INFORMATION mbi;
        if (VirtualQuery(base, &mbi, sizeof(mbi)) != sizeof(mbi)) continue;
        if (mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) continue;
        const size_t avail = (size_t)((const char*)mbi.BaseAddress + mbi.RegionSize - base);
        const size_t limit = avail < lims[pi] ? avail : lims[pi];
        off = 0;
        off += snprintf(buf + off, sizeof(buf) - off, "扫描 base%d:", pi);
        for (size_t o = 0; o + 8 <= limit && off < (int)sizeof(buf) - 180; o += 8)
        {
            void* v = nullptr;
            if (!safe_read_ptr(base + o, &v)) continue;
            if (!v || (uintptr_t)v < 0x10000) continue;
            unsigned long vr = 0;
            const char* vmname = which_module(v, &vr);
            if (vmname)
            {
                off += snprintf(buf + off, sizeof(buf) - off, " [+0x%zX->%s+0x%lX]", o, vmname, vr);
                continue;
            }
            void* vt = nullptr;
            if (!safe_read_ptr(v, &vt)) continue;
            const char* vtm = which_module(vt, &vr);
            if (!vtm) continue;
            if (vtm[0] == 'd' && vtm[1] == 'w')   // dwmcore 内嵌的 C++ 对象
            {
                MEMORY_BASIC_INFORMATION vm;
                if (VirtualQuery(v, &vm, sizeof(vm)) && vm.State == MEM_COMMIT && vm.RegionSize >= 0x100)
                {
                    off += snprintf(buf + off, sizeof(buf) - off, " [+0x%zX obj=%p vt=dwm+0x%lX]", o, v, vr);
                }
            }
            else
            {
                off += snprintf(buf + off, sizeof(buf) - off, " [+0x%zX com=%p vt=%s+0x%lX]", o, v, vtm, vr);
            }
        }
        logf("%s", buf);
    }
    }

    {
        void* sw0 = nullptr;
        if (safe_read_ptr((const char*)self + 0x68, &sw0) && sw0) g_swCapture = sw0;
    }
    if (!first)
    {
        void* sw = nullptr;
        if (safe_read_ptr((const char*)self + 0x68, &sw) && sw)
        {
            logf("扫描第 %ld 次命中：self+0x68=%p", (long)n, sw);
            {
                // 直接打印 CLegacySwapChain 头部，并解析 PresentMPO 用到的 +0x18 子对象及其虚表槽。
                unsigned long long q[8] = {};
                memcpy(q, sw, sizeof(q)); // 先保证可读；DWM 对象头部必然映射
                logf("sw 头部: +0=%016llX +8=%016llX +10=%016llX +18=%016llX +20=%016llX +28=%016llX +30=%016llX +38=%016llX",
                     q[0], q[1], q[2], q[3], q[4], q[5], q[6], q[7]);
                void* v18 = nullptr;
                if (safe_read_ptr((const char*)sw + 0x18, &v18) && v18)
                {
                    unsigned long vr18 = 0, vrv = 0;
                    const char* m18 = which_module(v18, &vr18);
                    void* vt = nullptr;
                    safe_read_ptr(v18, &vt);
                    const char* mv = vt ? which_module(vt, &vrv) : nullptr;
                    logf("sw+0x18=%p module=%s+0x%lX [0]=%p vt=%s+0x%lX", v18,
                         m18 ? m18 : "?", vr18, vt, mv ? mv : "?", vrv);
                    void* f0c0 = nullptr; void* f0c8 = nullptr;
                    safe_read_ptr((const char*)vt + 0xc0, &f0c0);
                    safe_read_ptr((const char*)vt + 0xc8, &f0c8);
                    unsigned long r0 = 0, r1 = 0;
                    logf("sw+0x18 vt+0xc0=%p(%s+0x%lX) vt+0xc8=%p(%s+0x%lX)", f0c0,
                         f0c0 && which_module(f0c0, &r0) ? which_module(f0c0, &r0) : "?", r0, f0c8,
                         f0c8 && which_module(f0c8, &r1) ? which_module(f0c8, &r1) : "?", r1);
                }
                else logf("sw+0x18 不可读或为空 %p", v18);
            }
            void* c8 = nullptr;
            if (safe_read_ptr((const char*)self + 0xc8, &c8) && c8)
            {
                void* vt = nullptr; unsigned long vr = 0;
                if (safe_read_ptr(c8, &vt) && which_module(vt, &vr))
                    logf("self+0xc8=%p vt=dwm+0x%lX 扫描", c8, vr);
                // 只浅扫一层，避免深度递归拖死 DWM 合成线程。
                g_scanLogs = 0;
                scan_gpu_objects("c8", c8, 0x400, 0);
                void* c818 = nullptr;
                if (safe_read_ptr((const char*)c8 + 0x18, &c818) && c818)
                {
                    logf("c8+0x18=%p", c818);
                    scan_gpu_objects("c8+18", c818, 0x200, 0);
                }
            }
            void* dx = nullptr;
            if (safe_read_ptr((const char*)sw + 0x120, &dx) && dx)
            {
                void* vt = nullptr; unsigned long vr = 0;
                if (safe_read_ptr(dx, &vt) && which_module(vt, &vr))
                    logf("sw+0x120=%p vt=dxgi+0x%lX 探测交换链接口", dx, vr);
                IUnknown* unk = (IUnknown*)dx;
                static const IID iidSC = __uuidof(IDXGISwapChain);
                IDXGISwapChain* sc = nullptr;
                if (SUCCEEDED(unk->QueryInterface(iidSC, (void**)&sc)) && sc)
                {
                    DXGI_SWAP_CHAIN_DESC dd = {};
                    if (SUCCEEDED(sc->GetDesc(&dd)))
                        logf("真实交换链：缓冲=%u %ux%u fmt=%u 用法=%u 窗口=%p", dd.BufferCount, dd.BufferDesc.Width, dd.BufferDesc.Height, (unsigned)dd.BufferDesc.Format, (unsigned)dd.BufferUsage, dd.OutputWindow);
                    for (UINT bi = 0; bi < 4; bi++)
                    {
                        ID3D11Texture2D* bb = nullptr;
                        if (SUCCEEDED(sc->GetBuffer(bi, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
                        {
                            D3D11_TEXTURE2D_DESC td = {}; bb->GetDesc(&td);
                            logf("真实交换链缓冲 #%u：tex=%p %ux%u 与自持目标相同=%d", bi, bb, td.Width, td.Height, bb == g_rtTex ? 1 : 0);
                            bb->Release();
                        }
                        else break;
                    }
                    // 在真实交换链实例的虚表上挂钩 Present/Present1，验证呈递瞬间写入能否上屏。
                    // 槽位下标（由 dxgi.dll 反汇编核对）：IUnknown(0-2) + IDXGIObject(3-6) + IDXGIDeviceSubObject::GetDevice(7)
                    // 之后才是 IDXGISwapChain::Present(8, dxgi+0x2CA0, 形参 edx/r8d 两个 UINT)、GetBuffer(9, dxgi+0x3DC0)、
                    // Present1(18, dxgi+0x52E70)。Payload 自己从不在该接口上调用 Present，因此挂钩后若命中即为 DWM 真实呈递。
                    void** vt = *(void***)sc;
                    void* pPres = vt[8]; void* pPres1 = vt[18];
                    {
                        char vmap[1024];
                        int vo = snprintf(vmap, sizeof(vmap), "交换链虚表=%p 槽位:", (void*)vt);
                        for (int si = 0; si < 26 && vo < (int)sizeof(vmap) - 64; si++)
                        {
                            unsigned long sr = 0;
                            const char* sm = which_module(vt[si], &sr);
                            char smc[48]; lstrcpynA(smc, sm ? sm : "?", 48);
                            vo += snprintf(vmap + vo, sizeof(vmap) - vo, " [%d]%s+0x%lX", si, smc, sr);
                        }
                        logf("%s", vmap);
                    }
                    {
                        unsigned long r8 = 0, r19 = 0;
                        const char* m8 = which_module(pPres, &r8);
                        char m8copy[64]; lstrcpynA(m8copy, m8 ? m8 : "?", 64);
                        const char* m19 = which_module(pPres1, &r19);
                        char m19copy[64]; lstrcpynA(m19copy, m19 ? m19 : "?", 64);
                        logf("交换链 Present 目标：Present(槽8)=%p(%s+0x%lX) Present1(槽18)=%p(%s+0x%lX)",
                             pPres, m8copy, r8, pPres1, m19copy, r19);
                    }
                    static bool scHooked = false;
                    if (!scHooked && pPres && pPres1)
                    {
                        scHooked = true;
                        MH_STATUS s8 = MH_CreateHook(pPres, (LPVOID)&DwmScThunk8, &g_scTramp8);
                        MH_STATUS e8 = s8 == MH_OK ? MH_EnableHook(pPres) : s8;
                        MH_STATUS s22 = MH_CreateHook(pPres1, (LPVOID)&DwmScThunk22, &g_scTramp22);
                        MH_STATUS e22 = s22 == MH_OK ? MH_EnableHook(pPres1) : s22;
                        logf("交换链 Present 挂钩：Present st=%d/%d tramp=%p；Present1 st=%d/%d tramp=%p",
                             (int)s8, (int)e8, g_scTramp8, (int)s22, (int)e22, g_scTramp22);
                    }
                    sc->Release();
                }
                else logf("sw+0x120 不是 IDXGISwapChain");
            }
        }
    }
    // self+0x60 是一个 dxgi.dll 的 COM 对象，确认它是否是呈现交换链并取后备缓冲。
    void* com = nullptr;
    if (safe_read_ptr((const char*)self + 0x60, &com) && com)
    {
        IUnknown* unk = (IUnknown*)com;
        logf("探测 self+0x60=%p 第 %ld 次命中 ctxTid=%ld g_ctx=%p", com, (long)n, (long)g_ctxTid, g_ctx);
        {
            static const IID iidObj = __uuidof(IDXGIObject);
            static const IID iidDev0 = __uuidof(IDXGIDevice);
            static const IID iidDev1 = __uuidof(IDXGIDevice1);
            static const IID iidDev2 = __uuidof(IDXGIDevice2);
            static const IID iidDev3 = __uuidof(IDXGIDevice3);
            static const IID iidAd0 = __uuidof(IDXGIAdapter);
            static const IID iidAd1 = __uuidof(IDXGIAdapter1);
            static const IID iidFa0 = __uuidof(IDXGIFactory);
            static const IID iidFa1 = __uuidof(IDXGIFactory1);
            static const IID iidFa2 = __uuidof(IDXGIFactory2);
            static const IID iidSurf = __uuidof(IDXGISurface);
            static const IID iidSurf1 = __uuidof(IDXGISurface1);
            static const IID iidOut = __uuidof(IDXGIOutput);
            const IID* more[] = { &iidObj, &iidDev0, &iidDev1, &iidDev2, &iidDev3, &iidAd0, &iidAd1, &iidFa0, &iidFa1, &iidFa2, &iidSurf, &iidSurf1, &iidOut };
            const char* moreNames[] = { "IDXGIObject", "IDXGIDevice", "IDXGIDevice1", "IDXGIDevice2", "IDXGIDevice3", "IDXGIAdapter", "IDXGIAdapter1", "IDXGIFactory", "IDXGIFactory1", "IDXGIFactory2", "IDXGISurface", "IDXGISurface1", "IDXGIOutput" };
            char mb[512]; int mo = 0;
            mo += snprintf(mb + mo, sizeof(mb) - mo, "更多接口:");
            for (int i = 0; i < 13 && mo < (int)sizeof(mb) - 40; i++)
            {
                void* o = nullptr;
                if (SUCCEEDED(unk->QueryInterface(*more[i], &o)) && o) { mo += snprintf(mb + mo, sizeof(mb) - mo, " %s", moreNames[i]); ((IUnknown*)o)->Release(); }
                else if (i < 3) { mo += snprintf(mb + mo, sizeof(mb) - mo, " [%s hr=0x%08X]", moreNames[i], (unsigned)0); }
            }
            logf("%s", mb);
        }
        static const IID iidSC = __uuidof(IDXGISwapChain);
        static const IID iidSC1 = __uuidof(IDXGISwapChain1);
        static const IID iidSC2 = __uuidof(IDXGISwapChain2);
        static const IID iidSC3 = __uuidof(IDXGISwapChain3);
        static const IID iidSC4 = __uuidof(IDXGISwapChain4);
        static const IID iidDev = __uuidof(ID3D11Device);
        static const IID iidCtx = __uuidof(ID3D11DeviceContext);
        static const IID iidTex = __uuidof(ID3D11Texture2D);
        static const IID iidRtv = __uuidof(ID3D11RenderTargetView);
        const IID* probes[] = { &iidSC, &iidSC1, &iidSC2, &iidSC3, &iidSC4,
                                &iidDev, &iidCtx, &iidTex, &iidRtv };
        const char* names[] = { "IDXGISwapChain", "IDXGISwapChain1", "IDXGISwapChain2",
                                "IDXGISwapChain3", "IDXGISwapChain4",
                                "ID3D11Device", "ID3D11DeviceContext",
                                "ID3D11Texture2D", "ID3D11RenderTargetView" };
        char qbuf[512]; int qoff = 0;
        qoff += snprintf(qbuf + qoff, sizeof(qbuf) - qoff, "self+0x60=%p 支持:", com);
        for (int i = 0; i < 9 && qoff < (int)sizeof(qbuf) - 40; i++)
        {
            void* out = nullptr;
            HRESULT hr = unk->QueryInterface(*probes[i], &out);
            if (SUCCEEDED(hr) && out)
            {
                qoff += snprintf(qbuf + qoff, sizeof(qbuf) - qoff, " %s", names[i]);
                ((IUnknown*)out)->Release();
            }
        }
        logf("%s", qbuf);

        IDXGISwapChain* sc = nullptr;
        if (SUCCEEDED(unk->QueryInterface(IID_PPV_ARGS(&sc))) && sc)
        {
            DXGI_SWAP_CHAIN_DESC d = {};
            if (SUCCEEDED(sc->GetDesc(&d)))
            {
                logf("交换链：缓冲=%u %ux%u fmt=%u 采样=%ux%u 用法=%u 窗口=%p",
                     d.BufferCount, d.BufferDesc.Width, d.BufferDesc.Height, (unsigned)d.BufferDesc.Format,
                     d.SampleDesc.Count, d.SampleDesc.Quality, (unsigned)d.BufferUsage, d.OutputWindow);
            }
            for (UINT bi = 0; bi < 2; bi++)
            {
                ID3D11Texture2D* bb = nullptr;
                if (SUCCEEDED(sc->GetBuffer(bi, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
                {
                    D3D11_TEXTURE2D_DESC td = {};
                    bb->GetDesc(&td);
                    logf("交换链缓冲 #%u：tex=%p %ux%u fmt=%u 与自持目标相同=%d",
                         bi, bb, td.Width, td.Height, (unsigned)td.Format, bb == g_rtTex ? 1 : 0);
                    bb->Release();
                }
                else break;
            }
            sc->Release();
        }
    }
}

static bool safe_read_ptr(const void* p, void* out)
{
    if (!p || (uintptr_t)p < 0x10000) return false;
    MEMORY_BASIC_INFORMATION mbi;
    if (VirtualQuery(p, &mbi, sizeof(mbi)) != sizeof(mbi)) return false;
    if (mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return false;
    if ((uintptr_t)p + sizeof(void*) > (uintptr_t)mbi.BaseAddress + mbi.RegionSize) return false;
    memcpy(out, p, sizeof(void*));
    return true;
}

static bool memcmp_safe(const void* p, void* out, size_t n)
{
    if (!p) return false;
    MEMORY_BASIC_INFORMATION mbi;
    if (VirtualQuery(p, &mbi, sizeof(mbi)) != sizeof(mbi)) return false;
    if (mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return false;
    const char* regionEnd = (const char*)mbi.BaseAddress + mbi.RegionSize;
    if ((const char*)p + n > regionEnd) return false;
    memcpy(out, p, n);
    return true;
}

/// 通用入口探测：记录命中次数，并在对象/首参数内存中寻找 ID3D11Texture2D 指针。
// 诊断：CLegacySwapChain::Present 入口探测真正上屏的 DXGI 交换链后备缓冲，
// 若它不同于自持的合成目标，就把已画好的玻璃带（上一帧几何）拷进去，验证是否上屏。
static void probe_backbuffer(void* self)
{
    (void)self;
    return;
}

/// RenderAndPresent 返回后的绘制入口：CRenderTargetManager::RenderAndPresent 的函数体会重绘整帧并呈现，
/// 之前画在渲染目标上的玻璃会被覆盖。这里在它返回之后把玻璃画进同一个渲染目标，争取赶在最终提交前上屏。
/// 把最近一帧画好的玻璃条带从输出纹理（g_pipe.out）原样拷回 DWM 渲染目标（g_rtTex）。
/// 调用方负责 g_inPayload 保护与状态恢复。返回成功拷贝的条带数。
static UINT glass_restore_bands_to_rt()
{
    if (!on_ctx_thread()) return 0;
    const UINT W = g_rtDesc.Width, H = g_rtDesc.Height;
    UINT n = 0;
    if (!g_rtTex || !g_pipe.probeValid) return 0;
    // 回贴前确认目标内容仍与上次玻璃输出自洽：探测点要么仍是我们的玻璃像素，要么仍是画前备份的那份背景。
    // 若背景已被合成器换成了别的内容（例如整屏翻转窗/壁纸翻色后重新合成），把旧玻璃输出贴回去只会显示
    // 上一帧的颜色（同帧测试里的错帧），还会让旧状态看起来「玻璃完好」而掩盖过期。此时作废状态，
    // 等下一次绘制按新内容重画。
    {
        unsigned char nowPx[4] = {}, cleanPx[4] = {};
        if (!read_pixel_fast(g_rtTex, g_pipe.probeX, g_pipe.probeY, nowPx)) return 0;
        const bool stillGlass = nowPx[0] == g_pipe.probePx[0] && nowPx[1] == g_pipe.probePx[1] &&
                                nowPx[2] == g_pipe.probePx[2] && nowPx[3] == g_pipe.probePx[3];
        const bool stillClean = !stillGlass && g_pipe.cleanValid && g_pipe.clean &&
                                read_pixel_fast(g_pipe.clean, g_pipe.probeX, g_pipe.probeY, cleanPx) &&
                                nowPx[0] == cleanPx[0] && nowPx[1] == cleanPx[1] &&
                                nowPx[2] == cleanPx[2] && nowPx[3] == cleanPx[3];
        if (!stillGlass && !stillClean)
        {
            static volatile LONG drops = 0;
            const LONG d = InterlockedIncrement(&drops);
            if (d <= 12)
                logf("回贴作废：目标背景已变（目标 %p 槽=%d 探测点 %02X%02X%02X，玻璃 %02X%02X%02X），不贴旧玻璃",
                     g_rtTex, g_slotCur, nowPx[0], nowPx[1], nowPx[2], g_pipe.probePx[0], g_pipe.probePx[1], g_pipe.probePx[2]);
            g_pipe.probeValid = false;
            g_pipe.cleanValid = false;
            // 保留 lastUsed/last* 几何与探测点：目标条带里可能还是旧玻璃，下一次绘制前要靠它们
            // 先还原成背景再重采样（见 glass_pipe_frame 的「重基」段），否则旧玻璃会被烘进 clean 备份。
            g_pipe.rebasePending = true;
            return 0;
        }
    }
    for (UINT i = 0; i < g_pipe.lastUsed; i++)
    {
        D3D11_BOX b = {};
        b.left = (UINT)g_pipe.lastX[i];
        b.top = (UINT)g_pipe.lastY[i];
        b.front = 0;
        b.right = (UINT)(g_pipe.lastX[i] + g_pipe.lastW[i]);
        b.bottom = (UINT)(g_pipe.lastY[i] + g_pipe.lastH[i]);
        b.back = 1;
        if (b.right > b.left && b.bottom > b.top && b.right <= W && b.bottom <= H &&
            b.right <= g_pipe.W && b.bottom <= g_pipe.H && g_pipe.out)
        {
            g_ctx->CopySubresourceRegion(g_rtTex, 0, b.left, b.top, 0, g_pipe.out, 0, &b);
            n++;
        }
    }
    if (n > 0) g_ctx->Flush();
    return n;
}

/// 诊断：读取自持目标探测点当前是否仍是「上次画完的玻璃像素」。
/// 返回 1=玻璃完好，0=已被重绘，-1=无法判定。
static int glass_probe_state()
{
    if (!on_ctx_thread()) return -1;
    if (!g_rtTex || !g_pipe.probeValid) return -1;
    unsigned char px[4] = {};
    if (!read_pixel_fast(g_rtTex, g_pipe.probeX, g_pipe.probeY, px)) return -1;
    return (px[0] == g_pipe.probePx[0] && px[1] == g_pipe.probePx[1] &&
            px[2] == g_pipe.probePx[2] && px[3] == g_pipe.probePx[3]) ? 1 : 0;
}

/// 诊断：观察「画进去的玻璃像素」在后续各钩子处是否还活着（只记录状态变化点）。
static void glass_watch_state(const char* tag, int id)
{
    if (!on_ctx_thread()) return;
    if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0) return;
    static ULONGLONG lastWatchMs = 0;
    const ULONGLONG nowMs = GetTickCount64();
    if (nowMs - lastWatchMs < 25) return;
    lastWatchMs = nowMs;
    const int st = glass_probe_state();
    if (st < 0) return;
    static volatile LONG lastSt = -1;
    const LONG prev = InterlockedExchange(&lastSt, st);
    if (st != prev)
    {
        static volatile LONG logs = 0;
        const LONG l = InterlockedIncrement(&logs);
        if (l <= 80)
            logf("探针状态 %s(id=%d): %s（玻璃像素=%02X%02X%02X）", tag, id,
                 st == 1 ? "玻璃完好" : "已被重绘", g_pipe.probePx[0], g_pipe.probePx[1], g_pipe.probePx[2]);
    }
}

extern "C" void DwmD2dTick(void)
{
    static volatile LONG c = 0;
    const LONG n = InterlockedIncrement(&c);
    glass_trace_push(111);
    glass_watch_state("d2d1虚方法", 111);
    if (n <= 2) log_stack("d2d1 虚方法 栈", 18);
    if (n <= 2) log_raw_stack("d2d111");
    if (n <= 12 || (n % 720) == 0)
        logf("d2d1 虚方法 #%ld tid=%lu inPayload=%ld", (long)n, (unsigned long)GetCurrentThreadId(),
             (long)InterlockedCompareExchange(&g_inPayload, 0, 0));
}

/// CLegacySwapChain::Present(id2) 返回后的入口：原函数体会把渲染目标重绘回干净帧再提交呈现，
/// 因此只在入口画玻璃会被覆盖；这里在它返回之后把输出纹理里画好的玻璃条带写回渲染目标，
/// 并同时拷进交换链的两张后备缓冲（bb0 就是自持渲染目标本身，bb1 是另一张），验证此时写入能否上屏。
extern "C" void DwmAfterLegacyPresentTick(void* self)
{
    static volatile LONG calls = 0;
    const LONG c = InterlockedIncrement(&calls);
    glass_trace_push(110);
    try_hook_dxgi_present(self);
    (void)self;

}

/// 把自持渲染目标同步到本帧即将上屏的那张交换链后备缓冲。
/// 以本次真正调用 Present 的交换链后备缓冲为准，把自持目标同步到即将上屏的那张纹理并立即应用。
/// 全屏翻转窗等场景下 DWM 会在两条交换链之间来回呈递（桌面链与翻转窗链各自的后备缓冲），
/// 上下文上残留的绑定、以及延后应用的「绑定槽位」登记都可能慢一拍，导致自持目标停在另一条链的
/// 缓冲上（玻璃画到了本帧不上屏的纹理）。这里在 Present 入口直接取该交换链的 GetBuffer(0)，
/// 目标不同就切换并立刻应用，保证这一帧画进的正是马上要上屏的缓冲。
/// 返回 true 表示自持目标已与本次呈现的后备缓冲一致（含已成功切换并应用）。
static bool glass_sync_presented_buffer(IDXGISwapChain* sc)
{
    if (!sc || !g_dev || !g_ctx || !g_rtTex) return false;
    ID3D11Texture2D* bb = nullptr;
    if (FAILED(sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb)) || !bb) return false;
    bool ok = false;
    if (bb == g_rtTex)
    {
        // 自持目标已经是本帧要呈现的缓冲：丢弃之前排队的过期切换登记，避免随后被应用到别的纹理上。
        InterlockedExchange(&g_hasPendingTarget, 0);
        ID3D11Texture2D* stale = g_pendingTarget;
        g_pendingTarget = nullptr;
        if (stale) stale->Release();
        ok = true;
    }
    else
    {
        ID3D11RenderTargetView* rtv = nullptr;
        if (SUCCEEDED(g_dev->CreateRenderTargetView(bb, nullptr, &rtv)) && rtv)
        {
            g_switchSrc = "呈现缓冲";
            ok = glass_switch_target(rtv);   // 成功时已把 bb 登记为待切换目标（覆盖旧登记）
            rtv->Release();
        }
        if (ok)
        {
            static volatile LONG syncLogs = 0;
            const LONG sl = InterlockedIncrement(&syncLogs);
            if (sl <= 16 || (sl % 200) == 0)
                logf("按呈现缓冲同步自持目标 #%ld：%p（旧 %p，%s）", (long)sl, (void*)bb, (void*)g_rtTex, sc == (IDXGISwapChain*)g_dxgiSwapchain ? "当前" : "切换中");
        }
    }
    bb->Release();
    if (!ok) return false;
    InterlockedExchange(&g_lastRealBindTick, (LONG)GetTickCount());
    glass_apply_pending_target();
    return true;
}

/// 诊断：D2D 冲刷（真正的画面绘制）之后、翻转移交之前——dxgi 交换链 Present 实现的入口。
/// 前几轮实测：PostRender 里画的玻璃会被 CVisual::RenderContent/D2D 冲刷覆盖；6 入口（冲刷前）画的也会被
/// 同一次冲刷覆盖；只有这里写入的玻璃才在「最终画面」里，随后该调用把后备缓冲翻转上屏。
extern "C" void DwmDxgiPresentTick(void* swapchain)
{
    static volatile LONG hits = 0;
    const LONG n = InterlockedIncrement(&hits);
    glass_trace_push(121);
    try_hook_dxgi_present(swapchain);
    (void)swapchain;
    return;
    if (n <= 4 || (n % 200) == 0)
        logf("dxgi Present 入口 #%ld tid=%lu ctxTid=%ld inPayload=%ld", (long)n, (unsigned long)GetCurrentThreadId(),
             (long)InterlockedCompareExchange(&g_ctxTid, 0, 0), (long)InterlockedCompareExchange(&g_inPayload, 0, 0));

}

/// 诊断：Present 包装（dxgi+slot0x80）内部还会转调 [[sc+0x40]+0x78] 虚表槽 0x80 的实现函数。
/// 在该实现函数入口/返回处打点，判断画完玻璃后在「真正 Present 实现」内部是否被重绘覆盖；
/// 若在返回处发现已被覆盖，就地在返回前补画一次玻璃，争取让它随这次翻转一起上屏。
extern "C" void DwmInnerPresentPreTick(void)
{
    static volatile LONG n = 0;
    const LONG c = InterlockedIncrement(&n);
    glass_trace_push(122);
    return;
}

/// 把已画好的玻璃条带（g_pipe.out 中整帧的条带区域）补投到交换链的后备缓冲。
/// 换壁纸后 DWM 会重建交换链：自持的合成目标不再是后备缓冲本身（画面先渲染到合成目标，
/// 再拷进新交换链缓冲上屏），只往自持目标画玻璃不会出现在屏幕上，必须把玻璃同步进后备缓冲。
static void glass_copy_bands_to_swapchain(const char* tag)
{
    if (!g_ctx || !g_pipe.out || g_pipe.lastUsed == 0) return;
    void* scp = g_dxgiSwapchain;
    if (!scp) return;
    __try
    {
        IDXGISwapChain* sc = (IDXGISwapChain*)scp;
        static void* loggedBuf[2] = {};
        LONG copied = 0;
        for (UINT idx = 0; idx < 2; idx++)
        {
            ID3D11Texture2D* bb = nullptr;
            if (FAILED(sc->GetBuffer(idx, __uuidof(ID3D11Texture2D), (void**)&bb)) || !bb) continue;
            D3D11_TEXTURE2D_DESC bd = {};
            bb->GetDesc(&bd);
            InterlockedExchange(&g_lastRealBindTick, (LONG)GetTickCount());
            if (bb != loggedBuf[idx])
            {
                loggedBuf[idx] = bb;
                logf("交换链缓冲[%u] 变为 %p %ux%u（自持目标 %p，%s）", idx, bb, bd.Width, bd.Height, g_rtTex, tag);
            }
            if (bb != g_rtTex)
            {
                // 投送玻璃的同时同步该目标的槽位状态（clean 备份、探测像素、上一帧几何），
                // 以后 DWM 切回这张缓冲时才能认出并正确还原这里残留的玻璃，而不是把它当桌面背景采样。
                if (false && glass_publish_to_target(bb)) copied++;
            }
            bb->Release();
        }
        if (copied > 0)
        {
            static volatile LONG logs = 0;
            const LONG l = InterlockedIncrement(&logs);
            if (l <= 10 || (l % 200) == 0)
                logf("交换链缓冲补投玻璃条带 %ld 处 #%ld（%s）", (long)copied, (long)l, tag);
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        logf("交换链缓冲补投玻璃异常（%s）", tag);
    }
}

extern "C" void DwmInnerPresentPostTick(void)
{
    static volatile LONG n = 0;
    const LONG c = InterlockedIncrement(&n);
    glass_trace_push(123);
    (void)c;
    return;
}

/// 定位并挂钩交换链的 Present 实现：[self+0x108] 指向的 DXGI 交换链对象，虚表槽 0x80（dxgi 的 Present 包装，
/// 内部转调 dxgi 的 Present 实现）。只在第一次 CLegacySwapChain::Present 入口尝试一次。
static void try_hook_dxgi_present(void* comboThis)
{
    static volatile LONG state = 0;
    if (!comboThis || InterlockedCompareExchange(&state, 1, 0) != 0) return;
    bool ok = false;
    __try
    {
        void* sc = nullptr; void* vt = nullptr; void* fn = nullptr;
        if (safe_read_ptr((const char*)comboThis + 0x108, &sc) && sc &&
            safe_read_ptr(sc, &vt) && vt && safe_read_ptr((const char*)vt + 0x80, &fn) && fn)
        {
            unsigned long rva = 0;
            const char* m = which_module(fn, &rva);
            logf("DXGI Present 候选：sc=%p vt=%p slot80=%p (%s+0x%lX)", sc, vt, fn, m ? m : "?", rva);
            g_dxgiSwapchain = sc;
            MH_STATUS hs = MH_CreateHook(fn, (LPVOID)&DwmDxgiPresentThunk, &g_dxgiPresentTramp);
            if (hs == MH_OK)
            {
                MH_STATUS es = MH_EnableHook(fn);
                logf("DXGI Present 挂钩 %s+0x%lX 创建=0 tramp=%p 启用=%d", m ? m : "?", rva, g_dxgiPresentTramp, (int)es);
                ok = (es == MH_OK);
                {
                    // 继续定位包装内部转调的真正 Present 实现：sc+0x40 -> p；p+0x78 -> vtInner；[vtInner]+0x80 -> fn2
                    // 反汇编（dxgi+0x41C60）：
                    //   mov rcx,[rcx+0x40]; add rcx,0x78; mov rax,[rcx]; mov rax,[rax+0x80]; call guard_dispatch
                    // 即内部虚表指针 = *(p40+0x78)，目标函数 = *(vtInner+0x80)。
                    void* p40 = nullptr; void* vtInner = nullptr; void* fn2 = nullptr;
                    if (safe_read_ptr((const char*)sc + 0x40, &p40) && p40 &&
                        safe_read_ptr((const char*)p40 + 0x78, &vtInner) && vtInner &&
                        safe_read_ptr((const char*)vtInner + 0x80, &fn2) && fn2)
                    {
                        unsigned long r2 = 0;
                        const char* m2 = which_module(fn2, &r2);
                        logf("DXGI 内部 Present 候选：p40=%p vtInner=%p fn=%p (%s+0x%lX)", p40, vtInner, fn2, m2 ? m2 : "?", r2);
                        MH_STATUS h2 = MH_CreateHook(fn2, (LPVOID)&DwmInnerPresentThunk, &g_innerPresentTramp);
                        if (h2 == MH_OK)
                        {
                            MH_STATUS e2 = MH_EnableHook(fn2);
                            logf("DXGI 内部 Present 挂钩 创建=0 tramp=%p 启用=%d", g_innerPresentTramp, (int)e2);
                        }
                        else logf("DXGI 内部 Present 创建钩子失败 st=%d", (int)h2);
                    }
                    else logf("DXGI 内部 Present 候选定位失败");
                }
            }
            else logf("DXGI Present 创建钩子失败 st=%d", (int)hs);
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        logf("DXGI Present 候选定位异常");
    }
    if (!ok) InterlockedExchange(&state, 0);
}

extern "C" void DwmAfterRenderAndPresentTick(void* self)
{
    static volatile LONG afterCalls = 0;
    const LONG c = InterlockedIncrement(&afterCalls);
    glass_trace_push(108);
    glass_watch_state("RenderAndPresent返回后", 108);
    if (c <= 2) log_stack("RenderAndPresent 返回后 栈", 18);
    InterlockedExchange(&g_inLegacyPresent, 0);
    (void)c;
    return;
}

/// dcomp 的 PresentSurfaceFactories(29) / CSurfaceFactory::Present(45) 返回后的回拷入口。
/// 观测（run 50366049934）：进入 CLegacySwapChain::Present(id2) 后渲染目标立刻被重写成干净桌面，
/// 随后 dcomp 线程（与合成线程不同）出现一串 29/45 调用，之后 RenderAndPresent 才返回。
/// 如果上屏的翻转发生在这串表面呈现调用之后，那么只有在这串调用过程中把玻璃拷回渲染目标，
/// 玻璃才会留在最终上屏的画面上（此前在 id2 入口、108 处的写入都被这串调用重写掉了）。
extern "C" void DwmAfterCsSurfacePresentTick(void)
{
    static volatile LONG calls = 0;
    const LONG callNo = InterlockedIncrement(&calls);
    glass_trace_push(109);
    if (callNo <= 2) log_stack("dcomp 表面呈现返回后 栈", 18);
    if (callNo <= 4)
    {
        logf("dcomp 表面呈现后置钩子 #%ld tid=%lu ctxTid=%ld inPayload=%ld ready=%d rt=%p out=%p used=%u",
             (long)callNo, (unsigned long)GetCurrentThreadId(),
             (long)InterlockedCompareExchange(&g_ctxTid, 0, 0),
             (long)InterlockedCompareExchange(&g_inPayload, 0, 0), g_ready ? 1 : 0,
             (void*)g_rtTex, (void*)g_pipe.out, (unsigned)g_pipe.lastUsed);
        glass_trace_dump("dcomp 表面呈现时序列");
    }
    // dcomp 表面呈现回调跑在独立 dcomp 线程（实测 tid=18012，合成线程 12916）：
    // 非合成上下文线程直接返回，绝不探测或回拷 g_ctx。
    if (!on_ctx_thread()) return;
    // 诊断：dcomp 线程做表面呈现时，自持目标（交换链 bb0）此刻是「玻璃帧」还是「干净桌面」。
    // 若此刻已是干净桌面，说明这一帧在到 dcomp 之前就被重写/换成了另一份内容（我们画在 121/123 的像素没进去）。
    if (callNo > 4 && (callNo % 32) == 0 && g_ready && g_rtTex)
    {
        const int st = glass_probe_state();
        logf("dcomp 表面呈现 #%ld tid=%lu 探针=%d 自持=%p 绑定线程=%ld", (long)callNo,
             (unsigned long)GetCurrentThreadId(), st, (void*)g_rtTex,
             (long)InterlockedCompareExchange(&g_ctxTid, 0, 0));
    }
    (void)calls;
}

// CLegacySwapChain::Present 里 [this+0x108] 指向的 DXGI 交换链（只是旧合成链的呈现缓冲，不上屏）。
static void* g_legacySwapchain = nullptr;

// 交换链枚举：dwm.exe 里除了 CLegacySwapChain 持有的那条交换链，还可能存在真正负责上屏的交换链。
// 按已知交换链对象的虚表在私有内存里搜相同虚表的对象，逐个人 SEH 保护地 GetDesc 验证并回读像素。
static void enumerate_swapchains_once()
{
    void* known = g_legacySwapchain;
    // [this+0x108] 指向的是交换链对象内部某个子对象（首字虚表是 dxgi+0xD4440，不是 IDXGISwapChain 接口虚表）。
    // 必须先 QueryInterface 拿到真正的 IDXGISwapChain 接口指针，再取它的虚表去扫描，否则扫出来的都是别的对象。
    IDXGISwapChain* sc0 = nullptr;
    if (!known || FAILED(((IUnknown*)known)->QueryInterface(__uuidof(IDXGISwapChain), (void**)&sc0)) || !sc0)
    {
        logf("交换链枚举：已知交换链不可用（%p）", known);
        return;
    }
    void* scVt = *(void**)sc0;
    if (sc0 != (IDXGISwapChain*)known)
        logf("交换链枚举：QI 返回的接口指针=%p（与 [this+0x108]=%p 不同）", (void*)sc0, known);
    sc0->Release();
    if (!scVt)
    {
        logf("交换链枚举：取不到 IDXGISwapChain 虚表");
        return;
    }
    logf("交换链枚举：已知交换链=%p 接口虚表=%p", known, scVt);
    SYSTEM_INFO si;
    GetSystemInfo(&si);
    const unsigned char* addr = (const unsigned char*)si.lpMinimumApplicationAddress;
    const unsigned char* maxAddr = (const unsigned char*)si.lpMaximumApplicationAddress;
    LONG hitsTotal = 0, validCount = 0;
    while (addr < maxAddr && validCount < 12)
    {
        MEMORY_BASIC_INFORMATION mbi;
        if (VirtualQuery(addr, &mbi, sizeof(mbi)) != sizeof(mbi)) break;
        addr = (const unsigned char*)mbi.BaseAddress + mbi.RegionSize;
        if (mbi.State != MEM_COMMIT) continue;
        if (mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS)) continue;
        const DWORD ok = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY |
                         PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
        if (!(mbi.Protect & ok)) continue;
        if (mbi.Type == MEM_MAPPED || mbi.Type == MEM_IMAGE) continue;
        if (mbi.RegionSize > 0x8000000) continue;
        const unsigned char* p = (const unsigned char*)mbi.BaseAddress;
        const unsigned char* end = p + mbi.RegionSize - sizeof(void*);
        for (; p <= end; p += sizeof(void*))
        {
            if (*(const void* const*)p != scVt) continue;
            hitsTotal++;
            if (hitsTotal > 400) continue;
            __try
            {
                IDXGISwapChain* sc = (IDXGISwapChain*)p;
                DXGI_SWAP_CHAIN_DESC dd = {};
                if (SUCCEEDED(sc->GetDesc(&dd)) && dd.BufferDesc.Width > 0 && dd.BufferDesc.Width <= 16384)
                {
                    validCount++;
                    char binfo[128] = "buf0=none";
                    ID3D11Texture2D* b0 = nullptr;
                    if (SUCCEEDED(sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&b0)) && b0)
                    {
                        D3D11_TEXTURE2D_DESC td = {};
                        b0->GetDesc(&td);
                        // 注意：工作线程不能碰 DWM 的立即上下文（g_ctx），这里只比对地址，不回读像素。
                        snprintf(binfo, sizeof(binfo), "buf0=%p %ux%u fmt=%u 同自持=%d 已知=%d",
                                 b0, td.Width, td.Height, (unsigned)td.Format, b0 == g_rtTex ? 1 : 0,
                                 is_known_tex(b0) ? 1 : 0);
                        b0->Release();
                    }
                    logf("交换链枚举 #%ld 对象=%p 缓冲=%u %ux%u fmt=%u 窗口=%p 已知=%d | %s",
                         (long)validCount, (void*)p, dd.BufferCount, dd.BufferDesc.Width, dd.BufferDesc.Height,
                         (unsigned)dd.BufferDesc.Format, dd.OutputWindow, (void*)p == known ? 1 : 0, binfo);
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
            }
        }
    }
    logf("交换链枚举：完成 同虚表候选=%ld 有效=%ld", (long)hitsTotal, (long)validCount);
}

// 只读转储对象前 maxOff 字节里的指针字段（纯读内存，不调用对象方法），用于辨认对象里的 D3D/DComp 部件。
static void dump_this_fields(void* self, size_t maxOff)
{
    for (size_t o = 0; o + sizeof(void*) <= maxOff; o += sizeof(void*))
    {
        void* v = nullptr;
        if (!safe_read_ptr((const char*)self + o, &v) || !v || (uintptr_t)v < 0x10000) continue;
        unsigned long rva = 0;
        const char* m = which_module(v, &rva);
        if (m)
        {
            char mn[64];
            lstrcpynA(mn, m, 64);
            logf("  字段+0x%zX = %p (%s+0x%lX)", o, v, mn, rva);
            continue;
        }
        void* vt = nullptr;
        if (safe_read_ptr(v, &vt) && vt)
        {
            unsigned long vr = 0;
            const char* vm = which_module(vt, &vr);
            if (vm)
            {
                char vn[64];
                lstrcpynA(vn, vm, 64);
                logf("  字段+0x%zX = %p (对象 vtable=%s+0x%lX)", o, v, vn, vr);
            }
        }
    }
}

// 后置拷贝作画（仅真机主画布拷贝链触发）：DWM 刚把干净主画布 src 拷进屏幕尺寸目标 dst 时，
// 立刻把玻璃画进这张 dst，模糊源取干净主画布 st（绝不被载荷写入）。
// 每次 dst 收到新拷贝就紧跟画一次：dst 随后被 Present 上屏时必带玻璃，且从不回贴旧 clean/out。
static volatile LONG g_masterCopyDrawCount = 0;

static bool glass_stamp_out_to(ID3D11Texture2D* dst);
static void glass_stamp_after_copy(ID3D11Texture2D* dst, ID3D11Resource* srcRes, int whichCopy, ULONG_PTR extraX);
static bool glass_stamp_rate_ok(ID3D11Texture2D* dt);
static bool glass_stamp_out_to(ID3D11Texture2D* dst);
static bool glass_is_own_texture(ID3D11Texture2D* t);
static ID3D11Texture2D* g_beaconMagTex = nullptr;
static bool stamp_postcopy_mag(ID3D11Texture2D* dst, ULONG_PTR dstX, ULONG_PTR dstY, bool srcIsMaster, UINT srcH)
{
    if (!dst || !g_ctx || !on_ctx_thread()) return false;
    if (dst == g_cleanMasterTex || dst == g_beaconMagTex || glass_is_own_texture(dst)) return false;
    D3D11_TEXTURE2D_DESC d = {};
    dst->GetDesc(&d);
    if (d.Usage != D3D11_USAGE_DEFAULT || d.SampleDesc.Count != 1 || (d.MiscFlags & 0x200)) return false;
    if (d.Width < 1280 || d.Height < 360 || (d.Format != DXGI_FORMAT_B8G8R8A8_UNORM && d.Format != DXGI_FORMAT_R8G8B8A8_UNORM)) return false;

    static void* seenD[64] = {};
    static int seenDN = 0;
    bool isNew = true;
    for (int k = 0; k < seenDN; k++) if (seenD[k] == (void*)dst) { isNew = false; break; }
    if (isNew)
    {
        if (seenDN < 64) seenD[seenDN++] = (void*)dst;
        logf("拷贝后置目标 #%d：dst=%p %ux%u bind=0x%x misc=0x%x dstX=%llu dstY=%llu srcH=%u src是主画布=%d",
             seenDN, (void*)dst, d.Width, d.Height, (unsigned)d.BindFlags, (unsigned)d.MiscFlags,
             (unsigned long long)dstX, (unsigned long long)dstY, srcH, srcIsMaster ? 1 : 0);
    }

    if (!glass_stamp_rate_ok(dst)) return false;
    InterlockedExchange(&g_inPayload, 1);
    __try
    {
        if (!g_beaconMagTex)
        {
            D3D11_TEXTURE2D_DESC td = {};
            td.Width = 2560; td.Height = 120; td.MipLevels = 1; td.ArraySize = 1;
            td.Format = DXGI_FORMAT_B8G8R8A8_UNORM; td.SampleDesc.Count = 1;
            td.Usage = D3D11_USAGE_DEFAULT;
            ID3D11Texture2D* bt = nullptr;
            if (SUCCEEDED(g_dev->CreateTexture2D(&td, nullptr, &bt)) && bt)
            {
                unsigned char* px = new unsigned char[2560 * 120 * 4];
                for (int i = 0; i < 2560 * 120; i++) { px[i*4+0] = 255; px[i*4+1] = 0; px[i*4+2] = 255; px[i*4+3] = 255; } // magenta BGRA
                D3D11_BOX bb = {0, 0, 0, 2560, 120, 1};
                g_ctx->UpdateSubresource(bt, 0, &bb, px, 2560 * 4, 0);
                delete[] px;
                g_beaconMagTex = bt;
            }
        }
        if (g_beaconMagTex)
        {
            UINT cw = d.Width < 2000 ? d.Width : 2000;
            D3D11_BOX b = {0, 0, 0, cw, 120, 1};
            UINT bx = (UINT)(dstX < 32 ? dstX : 0);
            UINT by = (UINT)(220 + (dstY < 64 ? dstY : 0));
            if (by + 120 <= d.Height)
                g_ctx->CopySubresourceRegion(dst, 0, bx, by, 0, g_beaconMagTex, 0, &b);
        }
        // 同时贴玻璃条带（私有画布无反馈输出）
        glass_stamp_out_to(dst);
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
    InterlockedExchange(&g_inPayload, 0);
    return true;
}

extern "C" void DwmCtxPost46(void* selfCtx, void* dst, void* src, ULONG_PTR dstX, ULONG_PTR dstY)
{
    (void)selfCtx; (void)dst; (void)src; (void)dstX; (void)dstY;
    glass_trace_push(120);
}

// 按目标纹理节流的条带贴入（每 16ms 最多贴一次同一目标，避免高频拷贝拖慢 DWM）。
struct StampRateEnt { ID3D11Texture2D* tex; DWORD lastMs; };
static StampRateEnt g_stampRate[64] = {};

static bool glass_stamp_rate_ok(ID3D11Texture2D* dt)
{
    const DWORD now = GetTickCount();
    int freeIdx = -1;
    for (int i = 0; i < 64; i++)
    {
        if (g_stampRate[i].tex == dt)
        {
            if ((DWORD)(now - g_stampRate[i].lastMs) < 16) return false;
            g_stampRate[i].lastMs = now;
            return true;
        }
        if (freeIdx < 0 && !g_stampRate[i].tex) freeIdx = i;
    }
    if (freeIdx >= 0) { g_stampRate[freeIdx].tex = dt; g_stampRate[freeIdx].lastMs = now; return true; }
    return false;
}

static void glass_stamp_after_copy(ID3D11Texture2D* dst, ID3D11Resource* srcRes, int whichCopy, ULONG_PTR extraX)
{
    if (!g_ready || !g_ctx || !on_ctx_thread() || glass_device_gone()) return;
    if (!g_pipe.out || g_pipe.lastUsed == 0 || !dst) return;
    if ((void*)dst == (void*)g_rtTex || glass_is_own_texture(dst)) return;
    if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0) return;

    D3D11_TEXTURE2D_DESC bd = {}, sd = {};
    dst->GetDesc(&bd);
    if (bd.Width != g_pipe.W || bd.Height != g_pipe.H || bd.SampleDesc.Count != 1 ||
        bd.Format != DXGI_FORMAT_B8G8R8A8_UNORM || bd.Usage != D3D11_USAGE_DEFAULT || bd.BindFlags == 0) return;

    D3D11_TEXTURE2D_DESC sdd = {};
    ID3D11Texture2D* st = nullptr;
    if (srcRes && SUCCEEDED(srcRes->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&st)) && st)
    {
        st->GetDesc(&sdd);
        st->Release();
    }
    else return;
    if (sdd.Width != g_pipe.W || sdd.Height < g_pipe.H) return;   // 仅全屏宽度来源的整幅拷贝

    static volatile LONG calls = 0, hits = 0, stamped = 0, throttled = 0;
    static ID3D11Texture2D* seenDst[64] = {};
    static volatile LONG seenN = 0;
    InterlockedIncrement(&calls);
    InterlockedIncrement(&hits);

    bool isNewDst = true;
    const LONG sn = InterlockedCompareExchange(&seenN, 0, 0);
    for (LONG i = 0; i < sn && i < 64; i++) if (seenDst[i] == dst) { isNewDst = false; break; }
    if (isNewDst && sn < 64)
    {
        const LONG pos = InterlockedIncrement(&seenN) - 1;
        if (pos < 64)
        {
            seenDst[pos] = dst;
            logf("整幅拷贝目标样本 #%ld（方式=%d）：dst=%p bind=0x%x misc=0x%x usage=%u src=%p srcH=%u",
                 (long)(pos + 1), whichCopy, (void*)dst, (unsigned)bd.BindFlags, (unsigned)bd.MiscFlags,
                 (unsigned)bd.Usage, (void*)srcRes, sdd.Height);
        }
    }

    if (!glass_stamp_rate_ok(dst))
    {
        InterlockedIncrement(&throttled);
        return;
    }
    InterlockedExchange(&g_inPayload, 1);
    bool ok = false;
    __try { ok = glass_stamp_out_to(dst); }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
    InterlockedExchange(&g_inPayload, 0);
    if (ok) InterlockedIncrement(&stamped);

    static volatile LONG sumMs = 0;
    const DWORD nowMs = GetTickCount();
    LONG prevSum = InterlockedCompareExchange(&sumMs, 0, 0);
    if ((DWORD)(nowMs - (DWORD)prevSum) > 2000 && InterlockedCompareExchange(&sumMs, (LONG)nowMs, prevSum) == prevSum)
    {
        logf("整幅拷贝后贴玻璃统计：总调用=%ld 命中尺寸=%ld 已贴=%ld 节流跳过=%ld",
             (long)calls, (long)hits, (long)stamped, (long)throttled);
    }
}

extern "C" void DwmCtxPost47(void* selfCtx, ID3D11Resource* dstRes, ID3D11Resource* srcRes)
{
    if (!selfCtx || !dstRes || !srcRes || dstRes == srcRes) return;
    if (selfCtx != (void*)g_ctx) return;
    ID3D11Texture2D* dt = nullptr;
    if (FAILED(dstRes->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&dt)) || !dt) return;
    glass_stamp_after_copy(dt, srcRes, 47, 0);
    dt->Release();
}

static void glass_present_probe(int id, void* self)
{
    if (!on_ctx_thread() || InterlockedCompareExchange(&g_inPayload, 0, 0) != 0) return;
    static volatile LONG cnts[96] = {};
    const LONG n = InterlockedIncrement(&cnts[id]);
    if (!(n <= 6 || n == 100 || n == 500 || n == 1500)) return;
    if (!g_ctx) return;
    __try
    {
        ID3D11RenderTargetView* rtv = nullptr;
        g_ctx->OMGetRenderTargets(1, &rtv, nullptr);
        if (rtv)
        {
            ID3D11Resource* res = nullptr;
            rtv->GetResource(&res);
            ID3D11Texture2D* t = nullptr;
            if (res && SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) && t)
            {
                D3D11_TEXTURE2D_DESC d = {};
                t->GetDesc(&d);
                logf("呈现探针 id=%d #%ld curRT=%p %ux%u bind=0x%x misc=0x%x", id, (long)n, (void*)res, d.Width, d.Height, (unsigned)d.BindFlags, (unsigned)d.MiscFlags);
                t->Release();
            }
            if (res) res->Release();
            rtv->Release();
        }
        else logf("呈现探针 id=%d #%ld curRT=NULL", id, (long)n);

        // 扫描 self 前 0x600 字节：找直接引用已知 1440 后备缓冲或 1472 主画布 ID3D11Resource* 的字段偏移
        static bool offLogged[3][192] = {};   // 每个 id 记录已打过的偏移（按 off/8 索引），避免刷屏
        const int ti = (id == 6) ? 0 : (id == 15 ? 1 : 2);
        int found = 0;
        for (UINT off = 0; off < 0x600 && found < 8; off += 8)
        {
            void* val = nullptr;
            if (!safe_read_ptr((const char*)self + off, &val) || !val) continue;
            const char* kind = nullptr;
            LONG nEx = InterlockedCompareExchange(&g_exactBbN, 0, 0);
            for (LONG i = 0; i < nEx && i < 16; i++) if (g_exactBbPool[i] == val) kind = "BB1440";
            LONG nTm = InterlockedCompareExchange(&g_tallMasterN, 0, 0);
            for (LONG i = 0; i < nTm && i < 16; i++) if (g_tallMasterPool[i] == val) kind = "MASTER1472";
            if (kind && !offLogged[ti][off / 8])
            {
                offLogged[ti][off / 8] = true;
                found++;
                logf("呈现探针对象引用 id=%d self=%p +0x%x -> %s texRes=%p", id, self, off, kind, val);
            }
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
}


static bool module_has_token(const char* mod, const char* tok)
{
    if (!mod || !tok) return false;
    const size_t nl = strlen(mod), nt = strlen(tok);
    if (nt == 0 || nl < nt) return false;
    for (size_t i = 0; i + nt <= nl; i++)
    {
        size_t k = 0;
        for (; k < nt; k++)
        {
            char a = mod[i + k], b = tok[k];
            if (a >= 'A' && a <= 'Z') a = (char)(a - 'A' + 'a');
            if (b >= 'A' && b <= 'Z') b = (char)(b - 'A' + 'a');
            if (a != b) break;
        }
        if (k == nt) return true;
    }
    return false;
}

// 纯条带拷贝：把玻璃合成产物 g_pipe.out 中的条带矩形原样覆盖到目标纹理。
// 只用 CopySubresourceRegion（对带/不带 RTV 绑定标志的纹理都成立），不改任何 D3D 状态、不动槽位。
static bool glass_stamp_out_to(ID3D11Texture2D* dst)
{
    if (!dst || !g_ctx || !g_pipe.out || g_pipe.lastUsed == 0) return false;
    const bool masterFresh = (g_cleanMasterTex && (DWORD)(GetTickCount() - (DWORD)g_cleanMasterTick) < 1500);
    if (dst == g_cleanMasterTex || glass_is_own_texture(dst)) return false;
    (void)masterFresh;
    D3D11_TEXTURE2D_DESC dd = {};
    dst->GetDesc(&dd);
    if (dd.Width != g_pipe.W || dd.Height < g_pipe.H / 2 || dd.SampleDesc.Count != 1 ||
        dd.Format != DXGI_FORMAT_B8G8R8A8_UNORM || dd.Usage != D3D11_USAGE_DEFAULT) return false;
    if (dd.MiscFlags & 0x200) return false;   // SHARED_KEYEDMUTEX 不抢锁，避免互锁/超时
    for (UINT i = 0; i < g_pipe.lastUsed && i < 8; i++)
    {
        const LONG x = g_pipe.lastX[i], y = g_pipe.lastY[i];
        const LONG w = g_pipe.lastW[i], h = g_pipe.lastH[i];
        if (x < 0 || y < 0 || w <= 0 || h <= 0) continue;
        if (x + w > (LONG)dd.Width || y + h > (LONG)dd.Height) continue;
        if (x + w > (LONG)g_pipe.W || y + h > (LONG)g_pipe.H) continue;
        D3D11_BOX b = {};
        b.left = (UINT)x; b.top = (UINT)y; b.front = 0;
        b.right = (UINT)(x + w); b.bottom = (UINT)(y + h); b.back = 1;
        g_ctx->CopySubresourceRegion(dst, 0, (UINT)x, (UINT)y, 0, g_pipe.out, 0, &b);
    }
    return true;
}

static void stamp_one_dxgi_sc_pre(void* scp, const char* tag)
{
    if (!scp || !g_ctx || !g_pipe.out || g_pipe.lastUsed == 0) return;
    if (!on_ctx_thread()) return;
    IDXGISwapChain* sc = (IDXGISwapChain*)scp;
    ID3D11Texture2D* bb = nullptr;
    __try
    {
        if (SUCCEEDED(sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
        {
            static volatile LONG logN = 0;
            const LONG ln = InterlockedIncrement(&logN);
            if (ln <= 12 || ln % 600 == 0)
            {
                DXGI_SWAP_CHAIN_DESC sd = {};
                sc->GetDesc(&sd);
                logf("DXGI Present 前置贴玻璃（%s）：sc=%p buf0=%p 窗口=%p fmt=%u 条带=%u", tag, scp, (void*)bb, sd.OutputWindow, (unsigned)sd.BufferDesc.Format, (unsigned)g_pipe.lastUsed);
            }
            glass_stamp_out_to(bb);
            bb->Release();
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
}


struct PresentTexOwner {
    void* self;
    LONG texN;
    DWORD lastScanMs;
    LONG hits;
    ID3D11Texture2D* texs[32];
    bool loggedTex[32];
};
static PresentTexOwner g_pOwners[32] = {};

static PresentTexOwner* get_owner_entry(void* self)
{
    if (!self) return nullptr;
    int freeIdx = -1;
    for (int i = 0; i < 32; i++)
    {
        if (g_pOwners[i].self == self) return &g_pOwners[i];
        if (freeIdx < 0 && !g_pOwners[i].self) freeIdx = i;
    }
    if (freeIdx >= 0) { g_pOwners[freeIdx].self = self; return &g_pOwners[freeIdx]; }
    return nullptr;
}

static void owner_add_tex(PresentTexOwner* ow, ID3D11Texture2D* t, int srcId, const char* path, UINT bufIdx)
{
    if (!ow || !t) return;
    D3D11_TEXTURE2D_DESC d = {};
    __try { t->GetDesc(&d); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return; }
    if (d.Width != g_pipe.W || d.Height != g_pipe.H || d.SampleDesc.Count != 1) return;
    for (int i = 0; i < ow->texN && i < 32; i++)
        if (ow->texs[i] == t) return;   // 已收（同名 IID 的 QI 指针恒等），不重复持引用
    if (ow->texN >= 32) return;
    __try { t->AddRef(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return; }
    const int idx = ow->texN++;
    ow->texs[idx] = t;
    ow->loggedTex[idx] = true;
    logf("上屏候选纹理：srcId=%d self=%p 路径=%s tex=%p %ux%u bind=0x%x misc=0x%x usage=%u fmt=%u 持有数=%ld",
         srcId, ow->self, path ? path : "?", (void*)t, d.Width, d.Height,
         (unsigned)d.BindFlags, (unsigned)d.MiscFlags, (unsigned)d.Usage, (unsigned)d.Format, (long)ow->texN);
}

// 仅当指针首字段指向 d3d11.dll / dxgi.dll 的真实虚表时才调用 COM QueryInterface，杜绝野指针崩溃。
static bool probe_com_texture_ptr_inner(void* p, PresentTexOwner* ow, int srcId, const char* path);

static bool probe_com_texture_ptr(void* p, PresentTexOwner* ow, int srcId, const char* path)
{
    __try { return probe_com_texture_ptr_inner(p, ow, srcId, path); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

static bool probe_com_texture_ptr_inner(void* p, PresentTexOwner* ow, int srcId, const char* path)
{
    if (!p || (uintptr_t)p < 0x10000) return false;
    void* vt = nullptr;
    if (!safe_read_ptr(p, &vt) || !vt || (uintptr_t)vt < 0x10000) return false;
    unsigned long rva = 0;
    const char* m = which_module(vt, &rva);
    if (!m) return false;
    if (module_has_token(m, "d3d11"))
    {
        __try
        {
            ID3D11Texture2D* t = nullptr;
            if (SUCCEEDED(((IUnknown*)p)->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) && t)
            {
                owner_add_tex(ow, t, srcId, path, 0);
                t->Release();
                return true;
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER) {}
        return true;   // 是 d3d11 对象但不是纹理，不再当作普通内存块深扫
    }
    if (module_has_token(m, "dxgi"))
    {
        __try
        {
            IDXGISwapChain* sc = nullptr;
            if (SUCCEEDED(((IUnknown*)p)->QueryInterface(__uuidof(IDXGISwapChain), (void**)&sc)) && sc)
            {
                for (UINT bi = 0; bi < 8; bi++)
                {
                    ID3D11Texture2D* bt = nullptr;
                    if (FAILED(sc->GetBuffer(bi, __uuidof(ID3D11Texture2D), (void**)&bt)) || !bt) break;
                    char bp[128];
                    snprintf(bp, sizeof(bp), "%s->GetBuffer(%u)", path ? path : "sc", bi);
                    owner_add_tex(ow, bt, srcId, bp, bi);
                    bt->Release();
                }
                sc->Release();
                return true;
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER) {}
        return true;
    }
    return false;
}

static void glass_present_object_scan(int srcId, void* self, ULONG_PTR arg2, ULONG_PTR arg3)
{
    PresentTexOwner* ow = get_owner_entry(self);
    if (!ow) return;
    InterlockedIncrement(&ow->hits);
    const DWORD now = GetTickCount();
    if (ow->lastScanMs != 0 && (ow->hits < 3 || (DWORD)(now - ow->lastScanMs) < 3000)) return;
    if (ow->hits < 3 && ow->lastScanMs == 0) return;
    ow->lastScanMs = now;
    logf("上屏对象扫描开始：id=%d self=%p arg2=%p arg3=%p 已有纹理=%ld", srcId, self, (void*)arg2, (void*)arg3, (long)ow->texN);

    __try
    {
        // 1) 函数参数本身或直接参数指向结构里的纹理/交换链指针
        probe_com_texture_ptr((void*)arg2, ow, srcId, "arg2直接");
        probe_com_texture_ptr((void*)arg3, ow, srcId, "arg3直接");
        void* argList[2] = { (void*)arg2, (void*)arg3 };
        const char* argNames[2] = { "arg2指向", "arg3指向" };
        for (int ai = 0; ai < 2; ai++)
        {
            void* baseP = argList[ai];
            void* probeW = nullptr;
            if (!baseP || (uintptr_t)baseP < 0x10000 || !safe_read_ptr(baseP, &probeW)) continue;
            for (UINT off = 0; off < 0x100; off += 8)
            {
                void* p1 = nullptr;
                if (!safe_read_ptr((const char*)baseP + off, &p1) || !p1) continue;
                char pb[128];
                snprintf(pb, sizeof(pb), "%s+0x%x", argNames[ai], off);
                probe_com_texture_ptr(p1, ow, srcId, pb);
            }
        }

        // 2) self 一级字段（0x00..0x800）
        for (UINT off = 0; off < 0x1000; off += 8)
        {
            void* p1 = nullptr;
            __try { if (!safe_read_ptr((const char*)self + off, &p1) || !p1 || (uintptr_t)p1 < 0x10000) continue; }
            __except (EXCEPTION_EXECUTE_HANDLER) { continue; }
            char pb[128];
            snprintf(pb, sizeof(pb), "+0x%x", off);
            probe_com_texture_ptr(p1, ow, srcId, pb);

            // 二级：扫描 p1 指向的子对象/指针数组（前 0x180 字节），每项独立异常保护，绝不被单点异常中断。
            __try
            {
                for (UINT off2 = 0; off2 < 0x180; off2 += 8)
                {
                    void* p2 = nullptr;
                    if (!safe_read_ptr((const char*)p1 + off2, &p2) || !p2 || (uintptr_t)p2 < 0x10000) continue;
                    char pb2[128];
                    snprintf(pb2, sizeof(pb2), "+0x%x->+0x%x", off, off2);
                    probe_com_texture_ptr(p2, ow, srcId, pb2);
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
}


static void glass_stamp_present_targets(int srcId, void* self)
{
    if (!g_ready || !on_ctx_thread() || glass_device_gone()) return;
    if (!g_pipe.out || g_pipe.lastUsed == 0) return;
    PresentTexOwner* ow = get_owner_entry(self);
    if (!ow || ow->texN == 0) return;
    InterlockedExchange(&g_inPayload, 1);
    int n = 0;
    __try
    {
        for (int i = 0; i < ow->texN && i < 32; i++)
        {
            ID3D11Texture2D* t = ow->texs[i];
            if (t && glass_stamp_out_to(t)) n++;
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
    InterlockedExchange(&g_inPayload, 0);
    if (n > 0)
    {
        static volatile LONG stampLogs = 0;
        const LONG sl = InterlockedIncrement(&stampLogs);
        if (sl <= 12 || sl % 240 == 0)
            logf("上屏前条带贴入：id=%d self=%p 贴入纹理数=%d 累计#%ld 候选总数=%ld",
                 srcId, self, n, (long)sl, (long)ow->texN);
    }
}

// 在真实 Present 前置（id=15 CDDisplayRenderTarget::Present / id=47 ExecutePresent）把本帧玻璃条带
// 贴进 DWM 打开的共享上屏纹理池与最近 SRV 纹理池；纯 CopySubresourceRegion，不改动任何 D3D 状态。
// 纯只读字段转储：绝不调用被扫指针上的任何 COM 方法（杜绝把 .data 指针误判为 vtable 后 QI 引发 E_INVALIDARG）。
static void dump_one_obj_fields(const char* tag, void* obj, int bytes)
{
    if (!obj || (uintptr_t)obj < 0x10000 || bytes > 0x400) return;
    char line[1024];
    int pos = snprintf(line, sizeof(line), "字段图 %s obj=%p :", tag, obj);
    for (UINT off = 0; off < (UINT)bytes && pos < (int)sizeof(line) - 90; off += 8)
    {
        void* p = nullptr;
        if (!safe_read_ptr((const char*)obj + off, &p) || !p || (uintptr_t)p < 0x10000 || (uintptr_t)p > 0x7FFFFFFFFFFFULL) continue;
        void* vt = nullptr;
        unsigned long rva = 0;
        const char* m = nullptr;
        if (safe_read_ptr(p, &vt) && vt) m = which_module(vt, &rva);
        if (m)
            pos += snprintf(line + pos, sizeof(line) - pos, " [%x]->%s+0x%lX(%p)", off, m, rva, p);
        else
            pos += snprintf(line + pos, sizeof(line) - pos, " [%x]->heap(%p)", off, p);
    }
    logf("%s", line);
}

// 可信 COM vtable 判定：vt 属于已加载模块，vt[0]/vt[1]（QI/AddRef）落在可执行代码页。
// 仅满足该条件后才在 SEH 保护下调用槽位 0 的 QueryInterface（标准 COM 方法只返回 HRESULT，不抛 C++ 异常）。
struct VPoolEnt { ID3D11Texture2D* tex; void* srcPtr; UINT w, h, bind, misc; };
static VPoolEnt g_vPool[64] = {};
static volatile LONG g_vPoolN = 0;
struct ProbeCacheEnt { void* p; ID3D11Texture2D* tex; bool done; };
static ProbeCacheEnt g_probeCache[4096] = {};
static volatile LONG g_probeCacheN = 0;

static bool ptr_is_exec_any_module(void* fn)
{
    if (!fn || (uintptr_t)fn < 0x10000) return false;
    unsigned long rva = 0;
    if (!which_module(fn, &rva)) return false;
    MEMORY_BASIC_INFORMATION mbi = {};
    if (VirtualQuery(fn, &mbi, sizeof(mbi)) != sizeof(mbi)) return false;
    return (mbi.Protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)) != 0;
}

static bool com_vt_credible(void* p)
{
    if (!p || (uintptr_t)p < 0x10000 || (uintptr_t)p > 0x7FFFFFFFFFFFULL || ((uintptr_t)p & 7) != 0) return false;
    void* vt = nullptr;
    if (!safe_read_ptr(p, &vt) || !vt || (uintptr_t)vt < 0x10000) return false;
    unsigned long vtrva = 0;
    if (!which_module(vt, &vtrva)) return false;
    void *f0 = nullptr, *f1 = nullptr;
    if (!safe_read_ptr(vt, &f0) || !safe_read_ptr((const char*)vt + 8, &f1)) return false;
    return ptr_is_exec_any_module(f0) && ptr_is_exec_any_module(f1);
}

struct ScPoolEnt { IDXGISwapChain* sc; void* outHwnd; UINT w, h; };
static ScPoolEnt g_scPool[16] = {};
static volatile LONG g_scPoolN = 0;
static volatile LONG g_qiTryCount = 0, g_qiHitTex = 0, g_qiHitSC = 0;

static void identify_credible_com(void* p, int srcId, UINT offA, UINT offB)
{
    if (!com_vt_credible(p)) return;
    const LONG cn = InterlockedCompareExchange(&g_probeCacheN, 0, 0);
    for (LONG i = 0; i < cn && i < 4096; i++)
        if (g_probeCache[i].p == p) return;   // 正负判定都缓存，不重复 QI

    InterlockedIncrement(&g_qiTryCount);
    IUnknown* unk = (IUnknown*)p;
    __try
    {
        IDXGISwapChain* sc = nullptr;
        if (SUCCEEDED(unk->QueryInterface(__uuidof(IDXGISwapChain), (void**)&sc)) && sc)
        {
            DXGI_SWAP_CHAIN_DESC dd = {};
            __try { sc->GetDesc(&dd); } __except (EXCEPTION_EXECUTE_HANDLER) {}
            InterlockedIncrement(&g_qiHitSC);
            logf("字段QI发现 IDXGISwapChain #%ld（id=%d +0x%x/%x）：sc=%p 窗口=%p %ux%u bufs=%u swapEffect=%u",
                 (long)InterlockedCompareExchange(&g_qiHitSC,0,0), srcId, offA, offB, (void*)sc, dd.OutputWindow,
                 dd.BufferDesc.Width, dd.BufferDesc.Height, dd.BufferCount, (unsigned)dd.SwapEffect);
            int dup = 0;
            for (int i = 0; i < 16; i++) if (g_scPool[i].sc == sc) dup = 1;
            if (!dup)
            {
                LONG idx = InterlockedIncrement(&g_scPoolN) - 1;
                if (idx >= 0 && idx < 16)
                {
                    g_scPool[idx].sc = sc;   // 池持有 QI 返回的 +1 引用
                    g_scPool[idx].outHwnd = dd.OutputWindow;
                    g_scPool[idx].w = dd.BufferDesc.Width; g_scPool[idx].h = dd.BufferDesc.Height;
                    void** vt = *(void***)sc;
                    hook_swapchain_present_vt((void*)sc, "字段QI", dd.BufferDesc.Width, dd.BufferDesc.Height,
                                              (unsigned)dd.BufferDesc.Format, dd.BufferCount, (unsigned)dd.SwapEffect);
                    (void)vt;
                }
                else sc->Release();
            }
            else sc->Release();
        }
        ID3D11Texture2D* t = nullptr;
        if (SUCCEEDED(unk->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) && t)
        {
            D3D11_TEXTURE2D_DESC d = {};
            t->GetDesc(&d);
            bool dup = false;
            for (int i = 0; i < 64; i++) if (g_vPool[i].tex == t) { dup = true; break; }
            int slot = -1;
            for (int i = 0; i < 64; i++) if (!g_vPool[i].tex) { slot = i; break; }
            if (!dup && slot >= 0)
            {
                g_vPool[slot].tex = t;   // 池持有引用
                g_vPool[slot].srcPtr = p;
                g_vPool[slot].w = d.Width; g_vPool[slot].h = d.Height;
                g_vPool[slot].bind = d.BindFlags; g_vPool[slot].misc = d.MiscFlags;
                InterlockedIncrement(&g_qiHitTex);
                logf("字段QI发现纹理 #%d（id=%d +0x%x/%x）：t=%p %ux%u usage=%u bind=0x%x misc=0x%x fmt=%u",
                     slot + 1, srcId, offA, offB, (void*)t, d.Width, d.Height, (unsigned)d.Usage, (unsigned)d.BindFlags, (unsigned)d.MiscFlags, (unsigned)d.Format);
            }
            else t->Release();
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}

    const LONG cp = InterlockedIncrement(&g_probeCacheN) - 1;
    if (cp >= 0 && cp < 4096) { g_probeCache[cp].p = p; g_probeCache[cp].done = true; }
}

static void scan_block_strict_textures(int srcId, const char* tag, void* obj, UINT bytes, UINT depth2Bytes)
{
    if (!obj || (uintptr_t)obj < 0x10000) return;
    for (UINT off = 0; off < bytes; off += 8)
    {
        void* p1 = nullptr;
        if (!safe_read_ptr((const char*)obj + off, &p1) || !p1 || (uintptr_t)p1 < 0x10000 || (uintptr_t)p1 > 0x7FFFFFFFFFFFULL || ((uintptr_t)p1 & 7) != 0) continue;
        identify_credible_com(p1, srcId, off, 0);
        MEMORY_BASIC_INFORMATION mbi = {};
        if (VirtualQuery(p1, &mbi, sizeof(mbi)) != sizeof(mbi)) continue;
        if (mbi.State != MEM_COMMIT || mbi.Type != MEM_PRIVATE) continue;
        if (mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS)) continue;
        if (!(mbi.Protect & (PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE))) continue;
        __try
        {
            const void* const* arr = (const void* const*)p1;
            for (UINT k = 0; k < depth2Bytes / 8; k++)
                identify_credible_com((void*)arr[k], srcId, off, k * 8);
        }
        __except (EXCEPTION_EXECUTE_HANDLER) {}
    }
    (void)tag;
}

static void safe_dump_present_obj_fields(int id, void* self, ULONG_PTR arg2, ULONG_PTR arg3)
{
    static DWORD lastMs[16] = {};
    int slotIdx = id & 15;
    const DWORD nowMs = GetTickCount();
    if ((DWORD)(nowMs - lastMs[slotIdx]) < 3000) return;
    lastMs[slotIdx] = nowMs;

    if (id == 47)
    {
        __try { scan_block_strict_textures(id, "scSelf", self, 0x200, 0x100); } __except (EXCEPTION_EXECUTE_HANDLER) {}
        __try { scan_block_strict_textures(id, "scArg2", (void*)arg2, 0x160, 0x100); } __except (EXCEPTION_EXECUTE_HANDLER) {}
        __try { scan_block_strict_textures(id, "scArg3", (void*)arg3, 0x60, 0x80); } __except (EXCEPTION_EXECUTE_HANDLER) {}
    }
    else if (id == 15)
    {
        __try { scan_block_strict_textures(id, "rtSelf", self, 0x200, 0x100); } __except (EXCEPTION_EXECUTE_HANDLER) {}
    }
    else if (id == 6)
    {
        __try { scan_block_strict_textures(id, "ovSelf", self, 0x200, 0x100); } __except (EXCEPTION_EXECUTE_HANDLER) {}
    }
    else if (id == 51)
    {
        __try { scan_block_strict_textures(id, "ensArg2", (void*)arg2, 0x200, 0x100); } __except (EXCEPTION_EXECUTE_HANDLER) {}
    }
}

static void glass_stamp_open_and_srv_pools(const char* tag)
{
    if (!on_ctx_thread() || !g_ctx || !g_pipe.out || g_pipe.lastUsed == 0) return;
    if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0 || glass_device_gone()) return;
    static DWORD s_lastMs = 0;
    const DWORD nowMs = GetTickCount();
    if ((DWORD)(nowMs - s_lastMs) < 16) return;
    s_lastMs = nowMs;

    static LONG stampOnce[128] = {};   // 防止同一指针被两个池重复贴：记录本轮 stamp 序号
    const LONG seq = nowMs ? (LONG)(nowMs / 16) : 1;
    static volatile LONG rounds = 0, dstTotal = 0;
    int dstThis = 0;

    InterlockedExchange(&g_inPayload, 1);
    InterlockedExchange(&g_prePresentDrawTick, (LONG)nowMs);
    __try
    {
        const LONG onN = InterlockedCompareExchange(&g_openSharedN, 0, 0);
        for (LONG i = 0; i < onN && i < 128; i++)
        {
            ID3D11Texture2D* t = g_openSharedPool[i];
            if (!t || glass_is_own_texture(t) || t == g_rtTex) continue;
            __try { if (glass_stamp_out_to(t)) dstThis++; }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
        const DWORD curMs = GetTickCount();
        const LONG svN = InterlockedCompareExchange(&g_srvPoolN, 0, 0);
        for (LONG i = 0; i < svN && i < 64; i++)
        {
            ID3D11Texture2D* t = g_srvPool[i];
            if (!t || (DWORD)(curMs - g_srvPoolMs[i]) > 250) continue;
            if (glass_is_own_texture(t) || t == g_rtTex) continue;
            __try { if (glass_stamp_out_to(t)) dstThis++; }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
    InterlockedExchange(&g_inPayload, 0);

    const LONG r = InterlockedIncrement(&rounds);
    InterlockedAdd(&dstTotal, dstThis);
    static DWORD lastLog = 0;
    if ((DWORD)(nowMs - lastLog) > 2000)
    {
        lastLog = nowMs;
        logf("Present前置共享/SRV贴入统计：轮次=%ld 累计贴目标次数=%ld 每轮目标约=%d open池=%ld srv池=%ld（%s）",
             (long)r, (long)InterlockedCompareExchange(&dstTotal, 0, 0), dstThis,
             (long)InterlockedCompareExchange(&g_openSharedN, 0, 0), (long)InterlockedCompareExchange(&g_srvPoolN, 0, 0), tag);
    }
}

static ID3D11Texture2D* g_beaconTex = nullptr;
static bool ensure_beacon_tex()
{
    if (g_beaconTex) return true;
    if (!g_dev) return false;
    D3D11_TEXTURE2D_DESC td = {};
    td.Width = 2560; td.Height = 180; td.MipLevels = 1; td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM; td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    ID3D11Texture2D* t = nullptr;
    if (FAILED(g_dev->CreateTexture2D(&td, nullptr, &t)) || !t) return false;
    unsigned char* px = new unsigned char[2560 * 180 * 4];
    for (int i = 0; i < 2560 * 180; i++) { px[i*4+0] = 255; px[i*4+1] = 255; px[i*4+2] = 0; px[i*4+3] = 255; } // pure cyan BGRA
    D3D11_BOX b = {0, 0, 0, 2560, 180, 1};
    g_ctx->UpdateSubresource(t, 0, &b, px, 2560 * 4, 0);
    delete[] px;
    g_beaconTex = t;
    return true;
}
static bool stamp_beacon_to(ID3D11Texture2D* dst)
{
    if (!dst || dst == g_cleanMasterTex || dst == g_beaconTex || glass_is_own_texture(dst)) return false;
    if (!ensure_beacon_tex() || !g_ctx) return false;
    D3D11_TEXTURE2D_DESC d = {};
    dst->GetDesc(&d);
    if (d.Usage != D3D11_USAGE_DEFAULT || d.SampleDesc.Count != 1 || (d.MiscFlags & 0x200)) return false;
    if (d.Width < 1280 || d.Height < 180 || (d.Format != DXGI_FORMAT_B8G8R8A8_UNORM && d.Format != DXGI_FORMAT_R8G8B8A8_UNORM)) return false;
    UINT cw = d.Width < 2000 ? d.Width : 2000;
    D3D11_BOX b = {0, 0, 0, cw, 180, 1};
    __try { g_ctx->CopySubresourceRegion(dst, 0, 0, 0, 0, g_beaconTex, 0, &b); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
    static void* bLogged[96] = {};
    static int bLoggedN = 0;
    for (int k = 0; k < bLoggedN; k++) if (bLogged[k] == (void*)dst) return true;
    if (bLoggedN < 96)
    {
        bLogged[bLoggedN++] = (void*)dst;
        logf("信标青色块已贴目标 #%d：tex=%p %ux%u bind=0x%x misc=0x%x（同主画布=%d）", bLoggedN, (void*)dst, d.Width, d.Height, (unsigned)d.BindFlags, (unsigned)d.MiscFlags, dst == g_cleanMasterTex ? 1 : 0);
    }
    return true;
}

static void stamp_strict_vpool(const char* tag, int idForRate)
{
    (void)tag; (void)idForRate; return;
    if (!on_ctx_thread() || !g_ctx || !g_pipe.out || g_pipe.lastUsed == 0) return;
    if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0 || glass_device_gone()) return;
    static DWORD lastMsArr[64] = {};
    const int ri = (idForRate >= 0 && idForRate < 64) ? idForRate : 0;
    const DWORD nowMs = GetTickCount();
    if ((DWORD)(nowMs - lastMsArr[ri]) < 14) return;
    lastMsArr[ri] = nowMs;

    InterlockedExchange(&g_inPayload, 1);
    static bool dumpedPools = false;
    if (!dumpedPools)
    {
        dumpedPools = true;
        for (LONG i = 0; i < g_vPoolN && i < 64; i++) if (g_vPool[i].tex)
        {
            D3D11_TEXTURE2D_DESC d = {}; g_vPool[i].tex->GetDesc(&d);
            logf("g_vPool[%ld] tex=%p %ux%u fmt=%u usage=%u bind=0x%x misc=0x%x", (long)i, (void*)g_vPool[i].tex, d.Width, d.Height, (unsigned)d.Format, (unsigned)d.Usage, (unsigned)d.BindFlags, (unsigned)d.MiscFlags);
        }
        logf("条带几何 lastUsed=%u first=(%ld,%ld %ldx%ld)", (unsigned)g_pipe.lastUsed, (long)g_pipe.lastX[0], (long)g_pipe.lastY[0], (long)g_pipe.lastW[0], (long)g_pipe.lastH[0]);
    }
    int nStamp = 0;
    static void* loggedTexs[64] = {};
    static int loggedTexN = 0;
    auto logTarget = [&](ID3D11Texture2D* t)
    {
        for (int k = 0; k < loggedTexN; k++) if (loggedTexs[k] == (void*)t) return;
        if (loggedTexN >= 64) return;
        D3D11_TEXTURE2D_DESC d = {};
        t->GetDesc(&d);
        loggedTexs[loggedTexN++] = (void*)t;
        logf("前置贴入目标清单 #%d：tex=%p %ux%u usage=%u bind=0x%x misc=0x%x 同当前g_rtTex=%d（tag=%s）",
             loggedTexN, (void*)t, d.Width, d.Height, (unsigned)d.Usage, (unsigned)d.BindFlags, (unsigned)d.MiscFlags,
             t == g_rtTex ? 1 : 0, tag);
    };
    __try
    {
        for (LONG i = 0; i < g_openSharedN && i < 128; i++)
        {
            ID3D11Texture2D* t = g_openSharedPool[i];
            if (!t || t == g_cleanMasterTex || t == g_beaconTex) continue;
            __try { stamp_beacon_to(t); if (glass_stamp_out_to(t)) nStamp++; } __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
        for (LONG i = 0; i < g_exactBbN && i < 16; i++)
        {
            ID3D11Texture2D* t = nullptr;
            if (g_exactBbPool[i] && SUCCEEDED(((IUnknown*)g_exactBbPool[i])->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) && t)
            {
                if (t != g_cleanMasterTex)
                {
                    __try { if (glass_stamp_out_to(t)) { nStamp++; logTarget(t); }
                    stamp_beacon_to(t); }
                    __except (EXCEPTION_EXECUTE_HANDLER) {}
                }
                t->Release();
            }
        }
        for (LONG i = 0; i < g_vPoolN && i < 64; i++)
        {
            ID3D11Texture2D* t = nullptr;
            if (g_vPool[i].tex && SUCCEEDED(g_vPool[i].tex->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) && t)
            {
                if (t != g_cleanMasterTex)
                {
                    __try { if (glass_stamp_out_to(t)) { nStamp++; logTarget(t); }
                    stamp_beacon_to(t); }
                    __except (EXCEPTION_EXECUTE_HANDLER) {}
                }
                t->Release();
            }
        }
        if (g_lastScreenBbTex && g_lastScreenBbTex != g_cleanMasterTex)
        {
            __try { if (glass_stamp_out_to(g_lastScreenBbTex)) { nStamp++; logTarget(g_lastScreenBbTex); }
            stamp_beacon_to(g_lastScreenBbTex); }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
        {
            const DWORD curMs2 = GetTickCount();
            const LONG svN2 = InterlockedCompareExchange(&g_srvPoolN, 0, 0);
            for (LONG i = 0; i < svN2 && i < 64; i++)
            {
                ID3D11Texture2D* t = g_srvPool[i];
                if (!t || (DWORD)(curMs2 - g_srvPoolMs[i]) > 2000) continue;
                __try { stamp_beacon_to(t); } __except (EXCEPTION_EXECUTE_HANDLER) {}
            }
        }
        if (g_rtTex && g_rtTex != g_cleanMasterTex)
        {
            __try { if (glass_stamp_out_to(g_rtTex)) { nStamp++; logTarget(g_rtTex); }
            stamp_beacon_to(g_rtTex); }
            __except (EXCEPTION_EXECUTE_HANDLER) {}
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
    InterlockedExchange(&g_inPayload, 0);

    static volatile LONG rounds = 0, sumTargets = 0;
    const LONG r = InterlockedIncrement(&rounds);
    InterlockedAdd(&sumTargets, nStamp);
    static DWORD lastLog = 0;
    if ((DWORD)(nowMs - lastLog) > 2000)
    {
        lastLog = nowMs;
        logf("前置贴玻璃汇总：轮次=%ld 累计贴入=%ld 本轮目标=%d（%s）主画布=%p 主画布年龄=%ums exactBbN=%ld",
             (long)r, (long)InterlockedCompareExchange(&sumTargets, 0, 0), nStamp, tag, (void*)g_cleanMasterTex,
             g_cleanMasterTick ? (unsigned)(nowMs - (DWORD)g_cleanMasterTick) : 999999u, (long)g_exactBbN);
    }
}

static ID3D11Texture2D* g_beaconLimeTex = nullptr;
static void* g_realScVt = nullptr;
static void* g_realScPresentFn = nullptr;

static bool fast_read_ptr(const void* addr, void** out)
{
    if (!addr || (uintptr_t)addr < 0x10000 || (uintptr_t)addr > 0x7FFFFFFFFFFFULL) return false;
    MEMORY_BASIC_INFORMATION mbi = {};
    if (VirtualQuery(addr, &mbi, sizeof(mbi)) == 0) return false;
    if (mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return false;
    __try { *out = *(void* const*)addr; return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

static bool init_real_sc_calib()
{
    if (g_realScPresentFn) return true;
    if (!g_dev) return false;
    const LONG prevIn = InterlockedCompareExchange(&g_inPayload, 0, 0);
    InterlockedExchange(&g_inPayload, 1);
    IDXGIDevice* dxgiDev = nullptr;
    IDXGIAdapter* ad = nullptr;
    IDXGIFactory2* fac = nullptr;
    IDXGISwapChain1* sc1 = nullptr;
    HWND hWnd = nullptr;
    __try
    {
        if (SUCCEEDED(g_dev->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgiDev)) && dxgiDev)
        {
            HMODULE u32 = GetModuleHandleA("user32.dll");
            if (u32)
            {
                typedef LRESULT (WINAPI *PFN_DWP)(HWND, UINT, WPARAM, LPARAM);
                PFN_DWP fnDwp = (PFN_DWP)GetProcAddress(u32, "DefWindowProcA");
                auto fnReg = (ATOM (WINAPI*)(const WNDCLASSA*))GetProcAddress(u32, "RegisterClassA");
                auto fnCls = (BOOL (WINAPI*)(HINSTANCE, LPCSTR, LPWNDCLASSA))GetProcAddress(u32, "GetClassInfoA");
                auto fnCre = (HWND (WINAPI*)(DWORD, LPCSTR, LPCSTR, DWORD, int, int, int, int, HWND, HMENU, HINSTANCE, LPVOID))GetProcAddress(u32, "CreateWindowExA");
                if (fnDwp && fnReg && fnCls && fnCre)
                {
                    WNDCLASSA wc = {}; wc.lpfnWndProc = fnDwp; wc.hInstance = GetModuleHandleA(nullptr); wc.lpszClassName = "LGScTmpClsCal";
                    if (!fnCls(wc.hInstance, wc.lpszClassName, &wc)) fnReg(&wc);
                    hWnd = fnCre(0, wc.lpszClassName, "", WS_POPUP, 0, 0, 64, 64, HWND_MESSAGE, nullptr, wc.hInstance, nullptr);
                }
            }
            if (hWnd && SUCCEEDED(dxgiDev->GetAdapter(&ad)) && ad &&
                SUCCEEDED(ad->GetParent(__uuidof(IDXGIFactory2), (void**)&fac)) && fac)
            {
                DXGI_SWAP_CHAIN_DESC1 sd = {};
                sd.Width = 64; sd.Height = 64; sd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                sd.SampleDesc.Count = 1; sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
                sd.BufferCount = 2; sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD; sd.AlphaMode = DXGI_ALPHA_MODE_UNSPECIFIED;
                if (SUCCEEDED(fac->CreateSwapChainForHwnd(g_dev, hWnd, &sd, nullptr, nullptr, &sc1)) && sc1)
                {
                    void* vt = nullptr;
                    if (fast_read_ptr(sc1, &vt) && vt)
                    {
                        void* fnP = nullptr;
                        if (fast_read_ptr((const char*)vt + 8 * sizeof(void*), &fnP) && fnP)
                        {
                            g_realScVt = vt;
                            g_realScPresentFn = fnP;
                            unsigned long vrva = 0;
                            const char* vm = which_module(vt, &vrva);
                            unsigned long prva = 0;
                            const char* pm = which_module(fnP, &prva);
                            logf("真交换链校准成功：vt=%p(%s+0x%lX) PresentFn=%p(%s+0x%lX)", vt, vm ? vm : "?", vrva, fnP, pm ? pm : "?", prva);
                        }
                    }
                    sc1->Release();
                }
            }
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
    if (hWnd)
    {
        HMODULE u32 = GetModuleHandleA("user32.dll");
        if (u32) { auto fnDes = (BOOL (WINAPI*)(HWND))GetProcAddress(u32, "DestroyWindow"); if (fnDes) fnDes(hWnd); }
    }
    if (fac) fac->Release();
    if (ad) ad->Release();
    if (dxgiDev) dxgiDev->Release();
    InterlockedExchange(&g_inPayload, prevIn);
    return g_realScPresentFn != nullptr;
}

static void* g_verifiedSc[64] = {};
static int g_verifiedScN = 0;
static void* g_rejectedCand[512] = {};
static int g_rejectedCandN = 0;

static bool cache_has(void** arr, int n, void* p)
{
    for (int i = 0; i < n; i++) if (arr[i] == p) return true;
    return false;
}

static bool vtable_in_dxgi(void* q, void** outVt)
{
    if (!q || (uintptr_t)q < 0x10000 || (uintptr_t)q > 0x7FFFFFFFFFFFULL || ((uintptr_t)q & 7) != 0) return false;
    void* vt = nullptr;
    if (!fast_read_ptr(q, &vt) || !vt) return false;
    unsigned long rva = 0;
    const char* mn = which_module(vt, &rva);
    if (!mn || _stricmp(mn, "dxgi.dll") != 0) return false;
    void* f7 = nullptr;
    if (!fast_read_ptr((const char*)vt + 7 * sizeof(void*), &f7) || !f7) return false;
    const char* m7 = which_module(f7, &rva);
    if (!m7 || _stricmp(m7, "dxgi.dll") != 0) return false;
    if (outVt) *outVt = vt;
    return true;
}

static bool verify_real_swapchain(void* q, void** outVt)
{
    if (cache_has(g_verifiedSc, g_verifiedScN, q)) { if (outVt) fast_read_ptr(q, outVt); return true; }
    if (cache_has(g_rejectedCand, g_rejectedCandN, q)) return false;
    void* vt = nullptr;
    bool ok = false;
    if (vtable_in_dxgi(q, &vt))
    {
        void* fnGetDev = nullptr;
        if (fast_read_ptr((const char*)vt + 7 * sizeof(void*), &fnGetDev) && fnGetDev)
        {
            const LONG prevInV = InterlockedCompareExchange(&g_inPayload, 0, 0);
            InterlockedExchange(&g_inPayload, 1);
            __try
            {
                typedef long (__stdcall *PFN_GetDev)(void*, REFIID, void**);
                void* outBuf[4] = { (void*)0x1111222233334444ULL, (void*)0x5555666677778888ULL, nullptr, nullptr };
                long hr = ((PFN_GetDev)fnGetDev)(q, __uuidof(ID3D11Device), outBuf);
                static int gdLogN = 0;
                if (gdLogN < 40)
                {
                    unsigned long vtr = 0; which_module(vt, &vtr);
                    unsigned long omr = 0; const char* omod = outBuf[0] ? which_module(outBuf[0], &omr) : nullptr;
                    void* ovt = nullptr; void* ofn7 = nullptr; unsigned long of7r = 0;
                    fast_read_ptr(outBuf[0], &ovt);
                    if (ovt) { fast_read_ptr((char*)ovt + 7*8, &ofn7); which_module(ofn7, &of7r); }
                    unsigned long ovrva = 0; const char* ovtm = ovt ? which_module(ovt, &ovrva) : nullptr;
                    logf("GetDevice探针 q=%p vt=dxgi+0x%lX hr=0x%08lX out=%p outVt=%s+0x%lX outFn7=%s+0x%lX",
                         q, vtr, (unsigned long)hr, outBuf[0], ovtm ? ovtm : "?", ovrva, ofn7 ? "mod" : "?", of7r);
                    gdLogN++;
                }
                if (hr == 0 && (uintptr_t)outBuf[0] > 0x10000 && outBuf[0] != (void*)0x1111222233334444ULL)
                {
                    void* devVt = nullptr;
                    if (fast_read_ptr(outBuf[0], &devVt) && devVt)
                    {
                        unsigned long drva = 0;
                        const char* dm = which_module(devVt, &drva);
                        if (dm && _stricmp(dm, "d3d11.dll") == 0) ok = true;
                    }
                }
                if ((uintptr_t)outBuf[0] > 0x10000 && outBuf[0] != (void*)0x1111222233334444ULL)
                {
                    void* devVt2 = nullptr;
                    if (fast_read_ptr(outBuf[0], &devVt2) && devVt2)
                    {
                        unsigned long drva2 = 0;
                        const char* dm2 = which_module(devVt2, &drva2);
                        if (dm2 && _stricmp(dm2, "d3d11.dll") == 0)
                        {
                            void* fnRel = nullptr;
                            if (fast_read_ptr((const char*)devVt2 + 2 * sizeof(void*), &fnRel) && fnRel)
                            {
                                typedef ULONG (__stdcall *PFN_Rel)(void*);
                                ((PFN_Rel)fnRel)(outBuf[0]);
                            }
                        }
                    }
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER) { ok = false; }
            InterlockedExchange(&g_inPayload, prevInV);
        }
    }
    if (ok)
    {
        if (g_verifiedScN < 64) g_verifiedSc[g_verifiedScN++] = q;
        logf("确认真 D3D11 IDXGISwapChain：obj=%p vt=%p（累计%d个）", q, vt, g_verifiedScN);
        if (outVt) *outVt = vt;
        return true;
    }
    static int rejLogN = 0;
    if (rejLogN < 40)
    {
        void* vtR = nullptr; fast_read_ptr(q, &vtR);
        unsigned long vrR = 0; which_module(vtR, &vrR);
        logf("候选未通过交换链验证：q=%p vt=dxgi+0x%lX gdvOk=%d（已拒绝总数=%d）", q, vrR, vtable_in_dxgi(q, nullptr) ? 1 : 0, g_rejectedCandN + 1);
        rejLogN++;
    }
    if (g_rejectedCandN < 512) g_rejectedCand[g_rejectedCandN++] = q;
    return false;
}

static void stamp_real_swapchain_present_bb(void* selfObj, int id)
{
    if (!selfObj || !on_ctx_thread() || !g_ctx || !g_dev) return;
    if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0) return;
    static DWORD lastMsArr[64] = {};
    DWORD nowMs = GetTickCount();
    if ((DWORD)(nowMs - lastMsArr[id]) < 14) return;
    lastMsArr[id] = nowMs;

    void* cands[512]; ULONG_PTR candOff[512]; int candLvl[512]; int candN = 0;
    for (ULONG_PTR off = 0x08; off < 0x1200 && candN < 512; off += 8)
    {
        void* q = nullptr;
        if (!fast_read_ptr((const char*)selfObj + off, &q) || !q) continue;
        if (vtable_in_dxgi(q, nullptr) && !cache_has(cands, candN, q)) { cands[candN] = q; candOff[candN] = off; candLvl[candN] = 1; candN++; }
    }
    for (ULONG_PTR off1 = 0x08; off1 < 0x800; off1 += 8)
    {
        void* s1 = nullptr;
        if (!fast_read_ptr((const char*)selfObj + off1, &s1) || !s1) continue;
        if ((uintptr_t)s1 < 0x100000000ULL || (uintptr_t)s1 > 0x7FFFFFFFFFFFULL || ((uintptr_t)s1 & 7) != 0) continue;
        MEMORY_BASIC_INFORMATION mbi = {};
        if (VirtualQuery(s1, &mbi, sizeof(mbi)) == 0 || mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD | PAGE_READONLY))) continue;
        for (ULONG_PTR off2 = 0x00; off2 < 0x400 && candN < 512; off2 += 8)
        {
            void* q = nullptr;
            if (!fast_read_ptr((const char*)s1 + off2, &q) || !q) continue;
            if (vtable_in_dxgi(q, nullptr) && !cache_has(cands, candN, q)) { cands[candN] = q; candOff[candN] = (off1 << 16) | off2; candLvl[candN] = 2; candN++; }
        }
    }

    static int candSummaryN = 0;
    if (id == 15 && (candSummaryN < 10 || candSummaryN % 200 == 0)) logf("id=15 候选扫描统计：去重后 dxgi 虚表候选共 %d 个，已验证交换链缓存 %d 个", candN, g_verifiedScN);
    if (id == 15) candSummaryN++;
    const LONG prevIn = InterlockedExchange(&g_inPayload, 1);
    int scHit = 0;
    for (int i = 0; i < candN; i++)
    {
        void* q = cands[i];
        void* vt = nullptr;
        if (!verify_real_swapchain(q, &vt)) continue;
        scHit++;
        IDXGISwapChain* sc = (IDXGISwapChain*)q;
        ID3D11Texture2D* bb = nullptr;
        HRESULT hr0 = S_OK;
        __try { hr0 = sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb); }
        __except (EXCEPTION_EXECUTE_HANDLER) { bb = nullptr; hr0 = E_FAIL; }
        static int bbLogN = 0;
        if (SUCCEEDED(hr0) && bb)
        {
            D3D11_TEXTURE2D_DESC d = {};
            bb->GetDesc(&d);
            if (bbLogN < 40 || bbLogN % 300 == 0)
            {
                unsigned long vr = 0; const char* mn = which_module(vt, &vr);
                logf("真交换链后备缓冲 id=%d lvl%d off=0x%lX sc=%p vt=%s+0x%lX bb=%p %ux%u misc=0x%X bind=0x%X",
                     id, candLvl[i], (unsigned long)candOff[i], q, mn ? mn : "?", vr, bb, d.Width, d.Height, d.MiscFlags, d.BindFlags);
            }
            bbLogN++;
            if (d.Width >= 2000 && d.Height >= 1000 && d.SampleDesc.Count == 1)
            {
                glass_pipe_frame(bb);
                glass_stamp_out_to(bb);
            }
            bb->Release();
        }
        else if (bbLogN < 20)
        {
            logf("真交换链 GetBuffer(0) 失败 id=%d sc=%p hr=0x%lX", id, q, (unsigned long)hr0);
        }
    }
    if (scHit > 0)
    {
        static int sumLogN = 0;
        if (sumLogN < 20 || sumLogN % 200 == 0) logf("id=%d 本帧命中真交换链 %d 个（dxgi虚表候选 %d 个）", id, scHit, candN);
        sumLogN++;
    }
    InterlockedExchange(&g_inPayload, prevIn);
}


extern "C" static ID3D11Texture2D* g_texSelfBeacon = nullptr;
static ID3D11Texture2D* g_seenSelfTexs[256] = {
    if (id == 5 || id == 6 || id == 15 || id == 16 || id == 18 || id == 20 || id == 21 || id == 47 || id == 51 || id == 58) { if (on_ctx_thread() && InterlockedCompareExchange(&g_inPayload, 0, 0) == 0) stamp_self_tex_trees(self, id); }
};
static int g_seenSelfTexN = 0;
static void* g_rejD3DPtrs[2048] = {};
static int g_rejD3DPtrN = 0;

static bool mod_is(void* p, const char* want)
{
    if (!p) return false;
    unsigned long rva = 0;
    const char* m = which_module(p, &rva);
    return m && _stricmp(m, want) == 0;
}

static bool unwrap_d3d_texture2d(void* p)
{
    if (!p || (uintptr_t)p < 0x100000000ULL || (uintptr_t)p > 0x7FFFFFFFFFFFULL || ((uintptr_t)p & 7) != 0) return false;
    if (cache_has((void**)g_seenSelfTexs, g_seenSelfTexN, p)) return true;
    if (cache_has(g_rejD3DPtrs, g_rejD3DPtrN, p)) return false;
    void* vt = nullptr;
    if (!fast_read_ptr(p, &vt) || !vt || !mod_is(vt, "d3d11.dll")) return false;
    void* fn7 = nullptr; void* fn10 = nullptr;
    if (!fast_read_ptr((const char*)vt + 7 * sizeof(void*), &fn7) || !mod_is(fn7, "d3d11.dll")) return false;
    if (!fast_read_ptr((const char*)vt + 10 * sizeof(void*), &fn10) || !mod_is(fn10, "d3d11.dll")) return false;

    const LONG prevIn = InterlockedCompareExchange(&g_inPayload, 0, 0);
    InterlockedExchange(&g_inPayload, 1);
    ID3D11Texture2D* found = nullptr;
    __try
    {
        typedef LONG_PTR (__stdcall *PFN_Slot7)(void*, void*);
        void* dummyOut[4] = { nullptr, nullptr, nullptr, nullptr };
        LONG_PTR r7 = ((PFN_Slot7)fn7)(p, dummyOut);
        ID3D11Texture2D* candTex = nullptr;
        bool fromView = false;
        if (r7 == 3 && dummyOut[0] == nullptr)
        {
            candTex = (ID3D11Texture2D*)p;
        }
        else if (dummyOut[0] && (uintptr_t)dummyOut[0] > 0x10000)
        {
            // view::GetResource returned ID3D11Resource* (already AddRef'd)
            void* rvt = nullptr;
            void* rfn7 = nullptr; void* rfn10 = nullptr;
            if (fast_read_ptr(dummyOut[0], &rvt) && rvt && mod_is(rvt, "d3d11.dll") &&
                fast_read_ptr((const char*)rvt + 7 * sizeof(void*), &rfn7) && mod_is(rfn7, "d3d11.dll") &&
                fast_read_ptr((const char*)rvt + 10 * sizeof(void*), &rfn10) && mod_is(rfn10, "d3d11.dll"))
            {
                void* d2[4] = { (void*)0x1234, nullptr, nullptr, nullptr };
                LONG_PTR r72 = ((PFN_Slot7)rfn7)(dummyOut[0], d2);
                if (r72 == 3) { candTex = (ID3D11Texture2D*)dummyOut[0]; fromView = true; }
            }
        }
        if (candTex)
        {
            D3D11_TEXTURE2D_DESC d = {};
            __try { candTex->GetDesc(&d); }
            __except (EXCEPTION_EXECUTE_HANDLER) { d.Width = 0; }
            if (d.Width >= 512 && d.Width <= 16384 && d.Height >= 512 && d.Height <= 16384)
            {
                if (fromView)
                {
                    typedef ULONG (__stdcall *PFN_Rel)(void*);
                    void* relVt = nullptr; void* relFn = nullptr;
                    if (fast_read_ptr(candTex, &relVt) && fast_read_ptr((const char*)relVt + 2 * sizeof(void*), &relFn))
                        ((PFN_Rel)relFn)(candTex); // release GetResource ref
                    candTex->AddRef(); // hold one ref for cache
                }
                else candTex->AddRef();
                if (g_seenSelfTexN < 256) g_seenSelfTexs[g_seenSelfTexN++] = candTex;
                logf("字段树发现纹理 tex=%p %ux%u fmt=%u bind=0x%X misc=0x%X usage=%u fromView=%d（累计%d）",
                     candTex, d.Width, d.Height, (unsigned)d.Format, (unsigned)d.BindFlags, (unsigned)d.MiscFlags, (unsigned)d.Usage, fromView ? 1 : 0, g_seenSelfTexN);
                found = candTex;
            }
            else if (fromView)
            {
                candTex->Release();
            }
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
    InterlockedExchange(&g_inPayload, prevIn);
    if (!found && g_rejD3DPtrN < 2048) g_rejD3DPtrs[g_rejD3DPtrN++] = p;
    return found != nullptr;
}

static void collect_self_textures(void* base, ULONG_PTR maxOff, void* outList[], int& outN, int maxOut)
{
    if (!base || outN >= maxOut) return;
    for (ULONG_PTR off = 0x08; off < maxOff && outN < maxOut; off += 8)
    {
        void* q = nullptr;
        if (!fast_read_ptr((const char*)base + off, &q) || !q) continue;
        if (cache_has((void**)outList, outN, q)) continue;
        if (unwrap_d3d_texture2d(q)) { outList[outN++] = q; continue; }
        // if not texture itself, treat q as potential struct for nested scan (only for small offset range)
        if (off < 0x800 && (uintptr_t)q >= 0x100000000ULL && (uintptr_t)q <= 0x7FFFFFFFFFFFULL && ((uintptr_t)q & 7) == 0)
        {
            MEMORY_BASIC_INFORMATION mbi = {};
            if (VirtualQuery(q, &mbi, sizeof(mbi)) == sizeof(mbi) && mbi.State == MEM_COMMIT &&
                !(mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) && mbi.Type == MEM_PRIVATE)
            {
                for (ULONG_PTR o2 = 0; o2 < 0x300 && outN < maxOut; o2 += 8)
                {
                    void* q2 = nullptr;
                    if (!fast_read_ptr((const char*)q + o2, &q2) || !q2) continue;
                    if (cache_has((void**)outList, outN, q2)) continue;
                    if (unwrap_d3d_texture2d(q2)) outList[outN++] = q2;
                }
            }
        }
    }
}

static void stamp_self_tex_trees(void* selfObj, int id)
{
    if (!selfObj || !on_ctx_thread() || !g_ctx || !g_dev) return;
    if (InterlockedCompareExchange(&g_inPayload, 0, 0) != 0) return;
    static DWORD lastMs[128] = {};
    if (id < 0 || id >= 128) return;
    DWORD now = GetTickCount();
    if (now - lastMs[id] < 40) return;
    lastMs[id] = now;

    const LONG prevIn = InterlockedExchange(&g_inPayload, 1);
    if (!g_texSelfBeacon)
    {
        D3D11_TEXTURE2D_DESC td = {};
        td.Width = 2560; td.Height = 90; td.MipLevels = 1; td.ArraySize = 1;
        td.Format = DXGI_FORMAT_B8G8R8A8_UNORM; td.SampleDesc.Count = 1; td.Usage = D3D11_USAGE_DEFAULT;
        unsigned char* px = new unsigned char[2560 * 90 * 4];
        for (int i = 0; i < 2560 * 90; i++) { px[i*4+0] = 255; px[i*4+1] = 0; px[i*4+2] = 255; px[i*4+3] = 255; } // magenta
        D3D11_SUBRESOURCE_DATA sd = {}; sd.pSysMem = px; sd.SysMemPitch = 2560 * 4;
        ID3D11Texture2D* t = nullptr;
        if (SUCCEEDED(g_dev->CreateTexture2D(&td, &sd, &t))) g_texSelfBeacon = t;
        delete[] px;
    }

    void* list[256]; int n = 0;
    collect_self_textures(selfObj, 0x1000, list, n, 256);

    // Also stamp all previously discovered textures on each pass so timing window stays covered
    int stamped = 0;
    for (int i = 0; i < g_seenSelfTexN; i++)
    {
        ID3D11Texture2D* t = g_seenSelfTexs[i];
        if (!t) continue;
        D3D11_TEXTURE2D_DESC d = {};
        t->GetDesc(&d);
        if (d.Width < 2000 || d.Height < 1300 || d.SampleDesc.Count != 1 || d.Usage != D3D11_USAGE_DEFAULT) continue;
        if (d.MiscFlags & 0x200) continue;
        if (t == g_rtTex || t == g_cleanMasterTex || t == g_pipe.out || (g_pipe.source.tex && t == g_pipe.source.tex)) continue;
        bool own = false;
        __try { own = glass_is_own_texture(t); } __except (EXCEPTION_EXECUTE_HANDLER) { own = true; }
        if (own) continue;
        if (g_texSelfBeacon)
        {
            D3D11_BOX srcBox = { 0, 0, 0, (UINT)min((UINT)2560, d.Width), 90, 1 };
            g_ctx->CopySubresourceRegion(t, 0, 0, 0, 0, g_texSelfBeacon, 0, &srcBox);
            stamped++;
        }
    }
    InterlockedExchange(&g_inPayload, prevIn);
    static int stLogN = 0;
    if ((stamped > 0 || g_seenSelfTexN > 0) && stLogN < 30)
    {
        logf("字段树纹理扫描 id=%d 本层候选=%d 总发现纹理=%d 本次贴品红信标纹理数=%d", id, n, g_seenSelfTexN, stamped);
        stLogN++;
    }
}

void DwmDiscTick(void* self, int id, ULONG_PTR arg2, ULONG_PTR arg3)
{
    (void)arg2; (void)arg3;
    static volatile LONG hits[96] = {};
    if (id < 1 || id > 68) return;
    glass_trace_push(id);
    const LONG n = InterlockedIncrement(&hits[id]);
    // 各钩子的命中计数（写到全局，供载荷存活日志汇总，便于发现换壁纸后是否换了一条呈现路径）。
    if (n <= 4000000) InterlockedIncrement(&g_hookHits[id]);
    if (glass_device_gone()) return;
    // 诊断·重绘定位：上一帧玻璃画完后在探测点留下的像素，如果在某次钩子命中时已经变了，
    // 说明渲染目标是在这次钩子之前（或在它的函数体内）被合成器重写成干净画面的。
    // 每个绘制周期只探测一次：发现变化后清掉 probeValid，等下一次绘制重新记录。
    static ULONGLONG lastDiscProbeMs = 0;
    if (on_ctx_thread() && InterlockedCompareExchange(&g_inPayload, 0, 0) == 0 &&
        g_pipe.probeValid && g_rtTex && g_pipe.cleanValid &&
        GetTickCount64() - lastDiscProbeMs >= 25)
    {
        lastDiscProbeMs = GetTickCount64();
        unsigned char nowPx[4] = {};
        if (read_pixel_fast(g_rtTex, g_pipe.probeX, g_pipe.probeY, nowPx))
        {
            if (nowPx[0] != g_pipe.probePx[0] || nowPx[1] != g_pipe.probePx[1] ||
                nowPx[2] != g_pipe.probePx[2] || nowPx[3] != g_pipe.probePx[3])
            {
                static volatile LONG ovrHits[96] = {};
                const int oi = (id >= 0 && id < 64) ? id : 63;
                const LONG on = InterlockedIncrement(&ovrHits[oi]);
                if (on <= 3)
                {
                    logf("重绘定位：画完后首次发现探测像素已变的钩子 id=%d self=%p（自持 %p 槽=%d，%02X%02X%02X -> %02X%02X%02X，该 id 第 %ld 次）",
                         id, self, g_rtTex, g_slotCur, g_pipe.probePx[0], g_pipe.probePx[1], g_pipe.probePx[2],
                         nowPx[0], nowPx[1], nowPx[2], (long)on);
                    glass_trace_dump("重绘定位");
                }
                g_pipe.probeValid = false;
                // 目标已被合成器重写：clean 备份同时过期，必须一并作废，
                // 否则后续帧会拿旧背景去还原新画面，采样到过期颜色造成玻璃串色。
                g_pipe.cleanValid = false;
                g_pipe.rebasePending = false;   // 目标已被重写成新内容，不残留我们的旧玻璃，直接重采样
            }
        }
    }
    if (id < 9 && (n <= 3 || n == 9 || n == 100 || n == 1000))
        logf("钩子 id=%d 命中 #%ld self=%p tid=%lu", id, (long)n, self, (unsigned long)GetCurrentThreadId());
    if (n <= 2 && (id == 5 || id == 6))
    {
        char tag[48];
        snprintf(tag, sizeof(tag), "钩子 id=%d #%ld 栈", id, (long)n);
        log_stack(tag, 18);
    }
    if (n <= 2 && (id == 6 || id == 20 || id == 57 || id == 58))
    {
        char tag[48];
        snprintf(tag, sizeof(tag), "钩子 id=%d #%ld", id, (long)n);
        log_raw_stack(tag);
    }
    if (id == 5 || id == 6 || id == 19 || id == 20 || id == 21 || id == 57 || id == 58)
        glass_watch_state("disc", id);
    if (id == 6 || id == 15 || id == 47) glass_present_probe(id, self);
    if (id == 15 || id == 47 || id == 6)
    {
        static DWORD lastTidLog[64] = {};
        const DWORD tNow = GetTickCount();
        if (tNow - lastTidLog[id] > 5000) { lastTidLog[id] = tNow; logf("钩子线程核对 id=%d tid=%lu ctxTid=%ld on_ctx=%d", id, GetCurrentThreadId(), (long)InterlockedCompareExchange(&g_ctxTid,0,0), on_ctx_thread() ? 1 : 0); }
        stamp_strict_vpool(id == 15 ? "Present15" : (id == 47 ? "Exec47" : "Overlay6"), id);
    }
    if (id == 15 || id == 47)
        stamp_real_swapchain_present_bb(self, id);
    // 主画布拷贝链活跃时玻璃只在 DwmCtxPost46（拷贝完成后）画入本帧目标；CI 无拷贝链则回退 PostRender。
    // 诊断：在 COverlayContext::Present 入口（CVisual::RenderContent 刚把桌面画完）再画一次玻璃，
    // 验证「整帧桌面渲染之后、呈递之前」插入玻璃能否上屏。
    if (0 && id == 6 && GetCurrentThreadId() == (DWORD)InterlockedCompareExchange(&g_ctxTid, 0, 0) &&
        InterlockedCompareExchange(&g_inPayload, 0, 0) == 0)
    {
        InterlockedExchange(&g_inPayload, 1);
        __try
        {
            if (g_ready && g_ctx)
            {
                glass_follow_bound_target();
                glass_apply_pending_target();
                static volatile LONG rtLogs = 0;
                if (InterlockedIncrement(&rtLogs) <= 6)
                {
                    ID3D11RenderTargetView* rtv = nullptr;
                    g_ctx->OMGetRenderTargets(1, &rtv, nullptr);
                    if (rtv)
                    {
                        ID3D11Resource* res = nullptr;
                        rtv->GetResource(&res);
                        ID3D11Texture2D* tex = nullptr;
                        if (res && SUCCEEDED(res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&tex)) && tex)
                        {
                            D3D11_TEXTURE2D_DESC d = {};
                            tex->GetDesc(&d);
                            logf("6入口 当前绑定=%p %ux%u 同自持=%d（自持=%p）", tex, d.Width, d.Height, tex == g_rtTex ? 1 : 0, g_rtTex);
                            tex->Release();
                        }
                        if (res) res->Release();
                        rtv->Release();
                    }
                    else logf("6入口 没有绑定渲染目标");
                }
                const int before = 0;
                const bool drawn = false;
                const int after = 0;
                static volatile LONG drawLogs = 0;
                const LONG dl = InterlockedIncrement(&drawLogs);
                if (dl <= 12)
                    logf("6入口 绘制=%d 画前探针=%d 画后探针=%d", drawn ? 1 : 0, before, after);
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            logf("6入口 绘制玻璃发生异常");
        }
        InterlockedExchange(&g_inPayload, 0);
    }
    // 候选呈现链的内部对象不做内存扫描（避免误调方法导致 DWM 停帧或崩溃）；
    // 只记录命中次数与入口 this，足以确认哪些呈现相关函数真的在 DWM 出帧时被调用。
    if (id >= 9)
    {
        if (n <= 8)
            logf("发现钩子 扩展 id=%d 命中 #%ld self=%p tid=%lu", id, (long)n, self, (unsigned long)GetCurrentThreadId());
        if ((id == 29 || id == 45) && n <= 2)
        {
            char tag[48];
            snprintf(tag, sizeof(tag), "扩展 id=%d #%ld", id, (long)n);
            log_stack(tag, 24);
        }
        if (id == 45 && n <= 2)
        {
            // 只读转储 CSurfaceFactory 前 0x180 字节里的指针字段（纯读内存，不调用对象方法）。
            dump_this_fields(self, 0x180);
        }
        if (id == 29 && n == 1)
        {
            // CDevice::PresentSurfaceFactories：转储 CDevice 前 0x600 字节，找它管理的表面/设备对象。
            dump_this_fields(self, 0x600);
        }
        if ((id == 29 || id == 45) && n <= 2)
            logf("  参数 id=%d rdx=%p r8=%p", id, (void*)arg2, (void*)arg3);
        if (id >= 46 && n <= 2)
        {
            // 新候选呈现链（CCompSwapChain / CDDisplaySwapChain::ExecutePresent / CConversionSwapChain 等）：
            // 首次命中时只读转储 this 前 0x200 字节里的指针字段，找可用的 D3D11 纹理/交换链对象。
            dump_this_fields(self, 0x200);
        }
        return;
    }
    if (id == 8 && n <= 8)
    {
        // 只读转储 CRenderTargetManager 的目标列表向量（[this+0x50]..[this+0x58]），
        // 看它每帧交给哪些渲染目标去 RenderAndPresent。
        void* va = nullptr; void* vb = nullptr;
        if (safe_read_ptr((const char*)self + 0x50, &va) && safe_read_ptr((const char*)self + 0x58, &vb))
        {
            logf("RTM 目标向量 begin=%p end=%p 字节差=%lld", va, vb, (long long)((const char*)vb - (const char*)va));
            if (va && (const char*)vb > (const char*)va && (const char*)vb - (const char*)va <= 0x100)
            {
                const size_t cnt = (size_t)((const char*)vb - (const char*)va) / sizeof(void*);
                for (size_t i = 0; i < cnt && i < 16; i++)
                {
                    void* t = nullptr; void* vt = nullptr; void* vt8 = nullptr;
                    if (!safe_read_ptr((const char*)va + i * sizeof(void*), &t) || !t) break;
                    const bool okv = safe_read_ptr(t, &vt);
                    const bool ok8 = safe_read_ptr((const char*)t + 8, &vt8);
                    logf("RTM 目标[%zu]=%p vtable=%p(+8)=%p", i, t, okv ? vt : nullptr, ok8 ? vt8 : nullptr);
                }
            }
        }
        void* m = nullptr;
        if (safe_read_ptr((const char*)self + 0x2b0, &m))
            logf("RTM [this+0x2b0]=%p", m);
    }
    if (id == 2)
    {
        InterlockedExchange(&g_inLegacyPresent, 1);
        {
            void* chNow = nullptr;
            if (safe_read_ptr((const char*)self + 0x108, &chNow) && chNow)
                g_legacySwapchain = chNow;
        try_hook_dxgi_present(self);
        }
        const bool onCtx = GetCurrentThreadId() == (DWORD)InterlockedCompareExchange(&g_ctxTid, 0, 0);
        const LONG pid2 = InterlockedIncrement(&g_presentId2);
        {
            static void* lastSelf = nullptr;
            static volatile LONG selfLogs = 0;
            if (self != lastSelf)
            {
                void* prev = lastSelf;
                lastSelf = self;
                if (InterlockedIncrement(&selfLogs) <= 24)
                    logf("呈现对象变更 %p -> %p（第 %ld 次呈现，tid=%lu）", prev, self, (long)pid2, (unsigned long)GetCurrentThreadId());
            }
        }
        // 呈现线程与合成线程是否同一条：拷贝玻璃区只在合成线程上做，一旦 DWM 把呈现换到别的线程，
        // 画进 1088 目标（非上屏缓冲）的玻璃就再也不会被搬上屏，表现为「玻璃消失但载荷还在画」。
        {
            const DWORD tid = GetCurrentThreadId();
            const DWORD ctid = (DWORD)InterlockedCompareExchange(&g_ctxTid, 0, 0);
            static volatile LONG seenTid = 0;
            static volatile LONG threadLogs = 0;
            if ((LONG)tid != InterlockedCompareExchange(&seenTid, 0, 0))
            {
                InterlockedExchange(&seenTid, (LONG)tid);
                if (InterlockedIncrement(&threadLogs) <= 12)
                    logf("呈现线程 tid=%lu 合成线程 tid=%lu 一致=%d（第 %ld 次呈现）", tid, ctid, tid == ctid ? 1 : 0, (long)pid2);
            }
            if (pid2 % 200 == 0)
                logf("呈现计数 %ld 线程=%lu 合成=%lu 一致=%d 自持=%p", (long)pid2, tid, ctid, tid == ctid ? 1 : 0, g_rtTex);
        }
        // 呈现探针：目标切换后 DWM 会重建成新的合成目标，此时要分清两种情况——
        // 一是 DWM 这一帧合成的后备缓冲里根本没有玻璃（说明我们画的不是上屏目标），
        // 二是缓冲里已经有玻璃（说明画对了，问题出在别处）。同一坐标回读两边像素即可判定。
        if (onCtx && InterlockedCompareExchange(&g_probeBurst, 0, 0) > 0 && g_rtTex && g_ctx && g_pipe.lastUsed > 0)
        {
            InterlockedDecrement(&g_probeBurst);
            __try
            {
                void* ch = nullptr;
                if (safe_read_ptr((const char*)self + 0x108, &ch) && ch)
                {
                    IDXGISwapChain* sc = (IDXGISwapChain*)ch;
                    ID3D11Texture2D* bb = nullptr;
                    if (SUCCEEDED(sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
                    {
                        D3D11_TEXTURE2D_DESC bd = {};
                        bb->GetDesc(&bd);
                        const UINT px = (UINT)g_pipe.lastX[0] + (UINT)g_pipe.lastW[0] - 24;
                        const UINT py = (UINT)g_pipe.lastY[0] + 16;
                        unsigned char ca[4] = {}, rt[4] = {};
                        const bool okA = read_pixel_at(bb, px, py, ca);
                        const bool okB = read_pixel_at(g_rtTex, px, py, rt);
                        logf("呈现探针 切换=%ld 链=%p 缓冲=%ux%u fmt=%u 同自持=%d 坐标=(%u,%u) 链像素[%d]=%02X%02X%02X 自持[%d]=%02X%02X%02X",
                             (long)InterlockedCompareExchange(&g_targetSwitches, 0, 0), ch,
                             bd.Width, bd.Height, (unsigned)bd.Format, bb == g_rtTex ? 1 : 0, px, py,
                             okA ? 1 : 0, ca[0], ca[1], ca[2], okB ? 1 : 0, rt[0], rt[1], rt[2]);
                        bb->Release();
                    }
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                logf("呈现探针发生异常");
            }
        }
        // 呈现快照（约每 400ms 一次）：同一时刻回读自持目标、交换链两张缓冲与当前绑定目标在玻璃内的像素，
        // 用于判定换壁纸后到底哪张纹理承载上屏画面、玻璃画进了哪张。
        if (onCtx && g_ctx && g_rtTex && g_pipe.lastUsed > 0 && g_pipe.lastW[0] > 64 && g_pipe.lastH[0] > 32)
        {
            static DWORD lastSnapMs = 0;
            static volatile LONG snapCount = 0;
            const DWORD snapNow = GetTickCount();
            if (InterlockedCompareExchange(&snapCount, 0, 0) < 400 &&
                (lastSnapMs == 0 || snapNow - lastSnapMs >= 400))
            {
                lastSnapMs = snapNow;
                const LONG sn = InterlockedIncrement(&snapCount);
                if (sn <= 400)
                {
                    __try
                    {
                        const UINT sx = (UINT)g_pipe.lastX[0] + (UINT)g_pipe.lastW[0] - 24;
                        const UINT sy = (UINT)g_pipe.lastY[0] + (UINT)g_pipe.lastH[0] / 2;
                        unsigned char cSelf[4] = {}, cB0[4] = {}, cB1[4] = {}, cBd[4] = {};
                        const bool okSelf = read_pixel_at(g_rtTex, sx, sy, cSelf);
                        ID3D11Texture2D* b0 = nullptr;
                        ID3D11Texture2D* b1 = nullptr;
                        D3D11_TEXTURE2D_DESC d1 = {};
                        bool okB0 = false, okB1 = false, okBd = false;
                        void* ch = nullptr;
                        if (safe_read_ptr((const char*)self + 0x108, &ch) && ch)
                        {
                            IDXGISwapChain* sc = (IDXGISwapChain*)ch;
                            if (SUCCEEDED(sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&b0)) && b0)
                            {
                                if (b0 == g_rtTex) { memcpy(cB0, cSelf, 4); okB0 = okSelf; }
                                else okB0 = read_pixel_at(b0, sx, sy, cB0);
                            }
                            if (SUCCEEDED(sc->GetBuffer(1, __uuidof(ID3D11Texture2D), (void**)&b1)) && b1)
                            {
                                b1->GetDesc(&d1);
                                if (b1 == g_rtTex) { memcpy(cB1, cSelf, 4); okB1 = okSelf; }
                                else if (b1 == b0) { memcpy(cB1, cB0, 4); okB1 = okB0; }
                                else okB1 = read_pixel_at(b1, sx, sy, cB1);
                            }
                        }
                        ID3D11Texture2D* bt = nullptr;
                        ID3D11RenderTargetView* brv = nullptr;
                        g_ctx->OMGetRenderTargets(1, &brv, nullptr);
                        if (brv)
                        {
                            ID3D11Resource* bres = nullptr;
                            brv->GetResource(&bres);
                            if (bres)
                            {
                                if (SUCCEEDED(bres->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&bt)) && bt)
                                {
                                    if (bt == g_rtTex) { memcpy(cBd, cSelf, 4); okBd = okSelf; }
                                    else if (bt == b1) { memcpy(cBd, cB1, 4); okBd = okB1; }
                                    else okBd = read_pixel_at(bt, sx, sy, cBd);
                                }
                                bres->Release();
                            }
                            brv->Release();
                        }
                        logf("呈现快照 %ld self=%p 自持=%p[%d:%02X%02X%02X] 链0=%p[%d:%02X%02X%02X] 链1=%p %ux%u[%d:%02X%02X%02X] 绑定=%p[%d:%02X%02X%02X]",
                             (long)sn, self, g_rtTex, okSelf ? 1 : 0, cSelf[2], cSelf[1], cSelf[0],
                             b0, okB0 ? 1 : 0, cB0[2], cB0[1], cB0[0],
                             b1, d1.Width, d1.Height, okB1 ? 1 : 0, cB1[2], cB1[1], cB1[0],
                             bt, okBd ? 1 : 0, cBd[2], cBd[1], cBd[0]);
                        if (bt) bt->Release();
                        if (b0) b0->Release();
                        if (b1) b1->Release();
                    }
                    __except (EXCEPTION_EXECUTE_HANDLER)
                    {
                        logf("呈现快照发生异常");
                    }
                }
            }
        }
        if (onCtx && n <= 2)
        {
            probe_backbuffer(self);
        }
        if (onCtx && n <= 6)
        {
            // 只读探测：Present 入口时当前绑定的渲染目标是谁，以及 PostRender 画进自持目标的玻璃
            // 到呈现这一刻是否还在（与源拷贝 source.tex 的同点像素比对）。
            STAGE("present-probe");
            InterlockedExchange(&g_inPayload, 1);
            ID3D11RenderTargetView* rtvNow = nullptr;
            g_ctx->OMGetRenderTargets(1, &rtvNow, nullptr);
            if (rtvNow)
            {
                ID3D11Resource* r = nullptr;
                rtvNow->GetResource(&r);
                ID3D11Texture2D* t = nullptr;
                if (r && SUCCEEDED(r->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&t)) && t)
                {
                    D3D11_TEXTURE2D_DESC d = {};
                    t->GetDesc(&d);
                    logf("Present 入口绑定目标 %p %ux%u 是自持=%d", t, d.Width, d.Height, t == g_rtTex ? 1 : 0);
                    t->Release();
                }
                if (r) r->Release();
                rtvNow->Release();
            }
            const LONG swNow2 = InterlockedCompareExchange(&g_targetSwitches, 0, 0);
            unsigned char p1[4] = {}, p2[4] = {}, q1[4] = {}, q2[4] = {};
            const UINT x1 = (UINT)g_bandX + 706, y1 = (UINT)g_bandY + 30;
            const UINT x2 = (UINT)g_bandX + 482, y2 = (UINT)g_bandY + 102;
            const bool ok1 = g_rtTex && read_pixel_at(g_rtTex, x1, y1, p1);
            const bool ok2 = g_rtTex && read_pixel_at(g_rtTex, x2, y2, p2);
            const bool ok3 = g_pipe.source.tex && read_pixel_at(g_pipe.source.tex, x1, y1, q1);
            const bool ok4 = g_pipe.source.tex && read_pixel_at(g_pipe.source.tex, x2, y2, q2);
            logf("Present 入口采样 切换=%ld 自持[%d:%02X%02X%02X %d:%02X%02X%02X] 源[%d:%02X%02X%02X %d:%02X%02X%02X]",
                 (long)swNow2, ok1 ? 1 : 0, p1[0], p1[1], p1[2], ok2 ? 1 : 0, p2[0], p2[1], p2[2],
                 ok3 ? 1 : 0, q1[0], q1[1], q1[2], ok4 ? 1 : 0, q2[0], q2[1], q2[2]);
            InterlockedExchange(&g_inPayload, 0);
        }
        // 实验：若 CComposition::PostRender 的回调发生在呈现之后，在那里画的玻璃会被下一帧覆盖；
        // 改在 CLegacySwapChain::Present 入口、真正提交呈现之前再画一次，验证玻璃能否随之上一屏。
        // 以交换链后备缓冲为准跟随：它才是真正被扫出上屏的表面（早期取证里它与自持目标是同一张纹理）。
        // 换壁纸时 DWM 会重建呈现资源、换掉后备缓冲，而这次重建的绑定不经过挂钩的绑定槽位；
        // 只靠绑定回调会继续画进已经不上屏的旧纹理，屏幕上玻璃整块消失。
        if (onCtx && g_ctx && g_rtTex && g_dev)
        {
            __try
            {
                void* ch = nullptr;
                if (safe_read_ptr((const char*)self + 0x108, &ch) && ch)
                {
                    IDXGISwapChain* sc = (IDXGISwapChain*)ch;
                    ID3D11Texture2D* bb = nullptr;
                    if (SUCCEEDED(sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
                    {
                        static volatile LONG chProbe = 0;
                        const LONG cp = InterlockedIncrement(&chProbe);
                        if (cp % 200 == 0)
                        {
                            D3D11_TEXTURE2D_DESC bd = {};
                            bb->GetDesc(&bd);
                            logf("呈现 %ld 链缓冲0=%p %ux%u 同自持=%d（自持 %p）", (long)cp, bb, bd.Width, bd.Height,
                                 bb == g_rtTex ? 1 : 0, g_rtTex);
                        }
                        if (bb != g_rtTex)
                        {
                            ID3D11RenderTargetView* rtv = nullptr;
                            if (SUCCEEDED(g_dev->CreateRenderTargetView(bb, nullptr, &rtv)) && rtv)
                            {
                                static volatile LONG followLogs = 0;
                                if (InterlockedIncrement(&followLogs) <= 6)
                                    logf("交换链后备缓冲与自持目标不同，改以后备缓冲为准：%p（旧 %p）", bb, g_rtTex);
                                g_switchSrc = "后备缓冲";
                                if (glass_switch_target(rtv))
                                    InterlockedExchange(&g_lastRealBindTick, (LONG)GetTickCount());
                                rtv->Release();
                            }
                        }
                        bb->Release();
                    }
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                logf("跟随交换链后备缓冲发生异常");
            }
        }
        if (false && onCtx && g_ready && g_ctx && g_rtTex && g_band && !g_inPayload)
        {
            STAGE("present-draw");
            InterlockedExchange(&g_inPayload, 1);
            const bool pd = glass_pipe_frame();
            InterlockedExchange(&g_inPayload, 0);
            static LONG pdLogs = 0;
            if (pdLogs < 12) { pdLogs++; logf("Present 入口绘制 结果=%d", pd ? 1 : 0); }
        }
        // 自持目标上的玻璃条带同步进交换链的另一张后备缓冲：
        // 走 glass_publish_to_target，把玻璃和它的 clean 备份、探测像素一起登记到那张缓冲的槽位，
        // 保证以后 DWM 切到它时能正确还原，不会把残留的玻璃当成桌面背景采样（自我叠加漂移）。
        if (onCtx && g_ready && g_ctx && g_rtTex && g_pipe.lastUsed > 0)
        {
            __try
            {
                void* ch = nullptr;
                if (safe_read_ptr((const char*)self + 0x108, &ch) && ch)
                {
                    InterlockedExchange(&g_inPayload, 1);
                    IDXGISwapChain* sc = (IDXGISwapChain*)ch;
                    static volatile LONG copyLogs = 0;
                    LONG pub = 0;
                    for (UINT idx = 0; idx < 2; idx++)
                    {
                        ID3D11Texture2D* bb = nullptr;
                        if (SUCCEEDED(sc->GetBuffer(idx, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
                        {
                            if (false && bb != g_rtTex && glass_publish_to_target(bb)) pub++;
                            bb->Release();
                        }
                    }
                    const LONG cl = InterlockedIncrement(&copyLogs);
                    if (cl <= 8)
                        logf("Present 入口已把玻璃条带投送到交换链其余缓冲 %ld 张并同步槽位状态 #%ld", (long)pub, (long)cl);
                    InterlockedExchange(&g_inPayload, 0);
                }
            }
            __except (EXCEPTION_EXECUTE_HANDLER)
            {
                InterlockedExchange(&g_inPayload, 0);
                logf("Present 入口拷入交换链缓冲发生异常");
            }
        }
    }
    static bool surfProbed = false;
    if (id == 6 && g_swCapture && !surfProbed)
    {
        surfProbed = true;
        // 纯只读探测：GetPhysicalBackBuffer/FrontBuffer 的 this 是 sw+0x18，直接从其内部的
        // 物理缓冲数组（[this+0x160] 开始）读取元素指针并转储对象头部，不调用任何方法。
        const char* sw18 = (const char*)g_swCapture + 0x18;
        void* arrBegin = nullptr; void* arrEnd = nullptr;
        unsigned long long cntQ = 0, idxBackQ = 0;
        bool ok = true;
        ok = ok && safe_read_ptr(sw18 + 0x160, &arrBegin);
        ok = ok && safe_read_ptr(sw18 + 0x168, &arrEnd);
        ok = ok && safe_read_ptr(sw18 + 0x1d8, &cntQ);
        ok = ok && safe_read_ptr(sw18 + 0x1dc, &idxBackQ);
        unsigned int cnt = (unsigned int)cntQ, idxBack = (unsigned int)idxBackQ, idxFront = 0;
        if (ok)
            idxFront = cnt ? (idxBack + cnt - 1) % cnt : 0;
        // 数组可能处于切换瞬间或对象已陈旧：只读校验通过才认为有效，否则留待下一帧重试。
        void* firstEl = nullptr;
        void* firstVt = nullptr;
        bool valid = ok && arrBegin && arrEnd && (const char*)arrEnd > (const char*)arrBegin &&
                     (size_t)((const char*)arrEnd - (const char*)arrBegin) % 8 == 0 &&
                     (size_t)((const char*)arrEnd - (const char*)arrBegin) <= 64 &&
                     safe_read_ptr(arrBegin, &firstEl) && firstEl && safe_read_ptr(firstEl, &firstVt) && firstVt;
        if (!valid)
        {
            surfProbed = false; // 下一帧重试
            return;
        }
        logf("物理缓冲数组: begin=%p end=%p 数量=%u idxBack=%u idxFront=%u", arrBegin, arrEnd, cnt, idxBack, idxFront);
        {
            const size_t n = (size_t)((const char*)arrEnd - (const char*)arrBegin) / 8;
            for (size_t i = 0; i < n && i < 8; i++)
            {
                void* el = nullptr;
                if (!safe_read_ptr((const char*)arrBegin + i * 8, &el) || !el) { logf("  [%zu]=空", i); continue; }
                unsigned long evr = 0;
                void* evt = nullptr;
                safe_read_ptr(el, &evt);
                const char* em = evt ? which_module(evt, &evr) : nullptr;
                logf("  [%zu]=%p 首字=%p(%s+0x%lX)", i, el, evt, em ? em : "?", evr);
                unsigned long long q[16] = {};
                if (memcmp_safe(el, q, sizeof(q)))
                {
                    for (int a = 0; a < 16; a += 4)
                        logf("    +0x%02X: %016llX %016llX %016llX %016llX", a * 8, q[a], q[a+1], q[a+2], q[a+3]);
                    for (int a = 0; a < 16; a++)
                    {
                        void* v = (void*)q[a];
                        void* vvt = nullptr;
                        unsigned long vvr = 0;
                        const char* vm = (v && safe_read_ptr(v, &vvt)) ? which_module(vvt, &vvr) : nullptr;
                        if (vm) logf("    +0x%02X -> 指向 %s+0x%lX", a * 8, vm, vvr);
                    }
                    // 重点看 +0x20 指向的对象（疑似纹理/表面包装）。
                    void* p20 = (void*)q[4];
                    if (p20)
                    {
                        unsigned long long p20q[12] = {};
                        memcmp_safe(p20, p20q, sizeof(p20q));
                        unsigned long v20r = 0;
                        const char* m20 = which_module((void*)p20q[0], &v20r);
                        logf("    +0x20=%p 首字=%016llX(%s+0x%lX) 与自持目标相同=%d 是纹理虚表=%d",
                             p20, p20q[0], m20 ? m20 : "?", v20r, p20 == g_rtTex ? 1 : 0,
                             g_texVt && (void*)p20q[0] == g_texVt ? 1 : 0);
                        logf("      +0x00: %016llX %016llX %016llX %016llX %016llX %016llX %016llX %016llX",
                             p20q[0], p20q[1], p20q[2], p20q[3], p20q[4], p20q[5], p20q[6], p20q[7]);
                    }
                }
            }
        }
    }
    if (id == 2 && n <= 3)
    {
        // CLegacySwapChain::Present 实际调用的是 [[this+0x28]+0xe0] 的第 +0x68 个虚方法，
        // 并把 [this+0x108] 作为第二个参数传下去；打印这几个对象确认它们是什么。
        void* a = nullptr; void* b = nullptr; void* c = nullptr; void* vtA = nullptr;
        safe_read_ptr((const char*)self + 0x28, &a);
        if (a) { safe_read_ptr(a, &vtA); safe_read_ptr((const char*)a + 0xe0, &b); }
        safe_read_ptr((const char*)self + 0x108, &c);
        unsigned long ra = 0, rb = 0, rvt = 0, rf = 0, rc = 0;
        const char* ma = a ? which_module(a, &ra) : nullptr;
        const char* mb = b ? which_module(b, &rb) : nullptr;
        const char* mvt = vtA ? which_module(vtA, &rvt) : nullptr;
        const char* mc = c ? which_module(c, &rc) : nullptr;
        void* fn = nullptr; void* fvt = nullptr; unsigned long rfv = 0;
        if (b) {
            safe_read_ptr(b, &fvt);
            if (fvt) { if (which_module(fvt, &rfv)) {} safe_read_ptr((const char*)((unsigned char*)fvt + 0x68), &fn); }
        }
        unsigned long rfn = 0, rbf = 0;
        const char* mfn = fn ? which_module(fn, &rfn) : nullptr;
        const char* mbf = fvt ? which_module(fvt, &rbf) : nullptr;
        logf("id2 明细: this+0x28=%p(%s+0x%lX) vt=%s+0x%lX; +0xe0=%p(%s+0x%lX) bvt=%s+0x%lX fn+0x68=%p(%s+0x%lX); this+0x108=%p(%s+0x%lX)",
             a, ma ? ma : "?", ra, mvt ? mvt : "?", rvt, b, mb ? mb : "?", rb,
             mbf ? mbf : "?", rbf, fn, mfn ? mfn : "?", rfn, c, mc ? mc : "?", rc);
        if (b)
        {
            IUnknown* unk = (IUnknown*)b;
            IID iidSC = __uuidof(IDXGISwapChain); IID iidOut = __uuidof(IDXGIOutput); IID iidSurf = __uuidof(IDXGISurface); IID iidTex = __uuidof(ID3D11Texture2D);
            void* o = nullptr;
            if (SUCCEEDED(unk->QueryInterface(iidSC, &o)) && o) { logf("  +0xe0 支持 IDXGISwapChain"); ((IUnknown*)o)->Release(); }
            if (SUCCEEDED(unk->QueryInterface(iidOut, &o)) && o) { logf("  +0xe0 支持 IDXGIOutput"); ((IUnknown*)o)->Release(); }
            if (SUCCEEDED(unk->QueryInterface(iidSurf, &o)) && o) { logf("  +0xe0 支持 IDXGISurface"); ((IUnknown*)o)->Release(); }
            if (SUCCEEDED(unk->QueryInterface(iidTex, &o)) && o) { logf("  +0xe0 支持 ID3D11Texture2D"); ((IUnknown*)o)->Release(); }
        }
        if (c)
        {
            unsigned long long cq[8] = {};
            memcpy(cq, c, sizeof(cq));
            logf("  this+0x108 内容: %016llX %016llX %016llX %016llX %016llX %016llX %016llX %016llX (g_rtTex=%p)",
                 cq[0], cq[1], cq[2], cq[3], cq[4], cq[5], cq[6], cq[7], g_rtTex);
            IUnknown* unk = (IUnknown*)c;
            void* o = nullptr;
            if (SUCCEEDED(unk->QueryInterface(__uuidof(ID3D11Texture2D), &o)) && o) { logf("  this+0x108 支持 ID3D11Texture2D"); ((IUnknown*)o)->Release(); }
            if (SUCCEEDED(unk->QueryInterface(__uuidof(IDXGISurface), &o)) && o) { logf("  this+0x108 支持 IDXGISurface"); ((IUnknown*)o)->Release(); }
        }
    }
    // 验证：在 CLegacySwapChain::Present 入口直接往该交换链自己的两张后备缓冲各写一条品红色带，
    // 若能出现在真实屏幕截图里，说明「交换链缓冲才是上屏表面」，后续就应画到这里而不是自持中间目标。
    if (0 && id == 2 && n <= 60 && g_ctx && g_band &&
        GetCurrentThreadId() == (DWORD)InterlockedCompareExchange(&g_ctxTid, 0, 0))
    {
        static volatile LONG scWriteLogs = 0;
        if (n <= 2000)
        {
            IDXGISwapChain* chain = nullptr;
            safe_read_ptr((const char*)self + 0x108, &chain);
            if (chain)
            {
                for (UINT bi = 0; bi < 2; bi++)
                {
                    ID3D11Texture2D* bb = nullptr;
                    if (SUCCEEDED(chain->GetBuffer(bi, __uuidof(ID3D11Texture2D), (void**)&bb)) && bb)
                    {
                        if (InterlockedIncrement(&scWriteLogs) <= 8)
                        {
                            logf("交换链直写色带：buf%u tex=%p y=%u 与自持目标相同=%d (每帧持续写入)", bi, bb, bi == 0 ? 300u : 600u, bb == g_rtTex ? 1 : 0);
                        }
                        D3D11_BOX mb = {};
                        mb.left = 0; mb.top = 0; mb.front = 0; mb.right = 640; mb.bottom = 96; mb.back = 1;
                        const UINT yy = bi == 0 ? 300 : 600;
                        unsigned char beforePx[4] = {}, afterPx[4] = {};
                        const bool gotB = n <= 3 && read_pixel_at(bb, 700, yy + 20, beforePx);
                        g_ctx->CopySubresourceRegion(bb, 0, 640, yy, 0, g_band, 0, &mb);
                        const bool gotA = n <= 3 && read_pixel_at(bb, 700, yy + 20, afterPx);
                        if (n <= 3)
                            logf("交换链色带回读 buf%u: before=%d:%02X%02X%02X%02X after=%d:%02X%02X%02X%02X",
                                 bi, gotB, beforePx[0], beforePx[1], beforePx[2], beforePx[3],
                                 gotA, afterPx[0], afterPx[1], afterPx[2], afterPx[3]);
                        bb->Release();
                    }
                }
                g_ctx->Flush();
            }
        }
    }
    if (n > 8) return;
    char buf[1400];
    int off = 0;
    off += snprintf(buf + off, sizeof(buf) - off, "发现钩子 id=%d 命中 #%ld self=%p tid=%lu ctxTid=%ld",
                    id, (long)n, self, (unsigned long)GetCurrentThreadId(), (long)g_ctxTid);
    const void* bases[3] = { self, (const void*)g_presentArg1, (const void*)g_presentArg2 };
    for (int pi = 0; pi < 3 && off < (int)sizeof(buf) - 140; pi++)
    {
        const void* base = bases[pi];
        if (!base) continue;
        MEMORY_BASIC_INFORMATION mbi;
        if (VirtualQuery(base, &mbi, sizeof(mbi)) != sizeof(mbi)) continue;
        if (mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) continue;
        const size_t avail = (size_t)((const char*)mbi.BaseAddress + mbi.RegionSize - (const char*)base);
        const size_t limit = pi == 0 ? (avail < 0x2000 ? avail : 0x2000) : 0x40;
        for (size_t o = 0; o + sizeof(void*) <= limit && off < (int)sizeof(buf) - 140; o += sizeof(void*))
        {
            void* v = nullptr;
            if (!safe_read_ptr((const char*)base + o, &v)) continue;
            if (!v || (uintptr_t)v < 0x10000) continue;
            void* vt = nullptr;
            if (!safe_read_ptr(v, &vt)) continue;
            if (g_texVt && vt == g_texVt)
            {
                D3D11_TEXTURE2D_DESC dd = {};
                ((ID3D11Texture2D*)v)->GetDesc(&dd);
                off += snprintf(buf + off, sizeof(buf) - off, " [base%d+0x%zX=%p %ux%u fmt=%u]",
                                pi, o, v, dd.Width, dd.Height, (unsigned)dd.Format);
            }
        }
    }
    logf("%s", buf);
}

static DWORD WINAPI worker(LPVOID)
{
    WaitForSingleObject(g_firstHit, 30000);
    // 只读取停止标志，不能把 g_stop 置 1，否则后面的存活心跳循环会立即退出。
    if (InterlockedCompareExchange(&g_stop, 0, 0) == 1) return 0;

    logf("self=%p", g_self);

    // 上下文由槽位跳板从 dwm 自己的绘制调用里捕获，这里只负责等待与统计。
    for (int i = 0; i < 600 && !g_ctx; i++)
    {
        Sleep(10);
    }

    if (!g_ctx)
    {
        logf("30 秒内没有捕获到上下文，停止");
        return 0;
    }

    // 存活心跳：区分「dwm 进程死了/合成线程停了（心跳也停）」与「只是未再调用 PostRender（心跳继续、g_hits 不增）」。
    for (int i = 0; i < 120 && !g_stop; i++)
    {
        Sleep(2000);
        logf("载荷存活 已运行=%ldms PostRender调用=%ld 写入帧=%ld 就绪=%ld 有上下文=%d 有目标=%d 有条带=%d 呈现=%ld",
             (long)(GetTickCount() - g_t0), (long)InterlockedCompareExchange(&g_hits, 0, 0),
             (long)InterlockedCompareExchange(&g_framesDrawn, 0, 0), (long)InterlockedCompareExchange(&g_ready, 0, 0),
             g_ctx ? 1 : 0, g_rtTex ? 1 : 0, g_band ? 1 : 0, (long)InterlockedCompareExchange(&g_presentId2, 0, 0));
        {
            static long lastPrinted[96] = {};
            char line[512];
            int off = 0;
            for (int k = 1; k < 96; k++)
            {
                const long h = (long)InterlockedCompareExchange(&g_hookHits[k], 0, 0);
                if (h > 0 && h != lastPrinted[k])
                {
                    lastPrinted[k] = h;
                    off += snprintf(line + off, sizeof(line) - off, " %d:%ld", k, h);
                }
            }
            if (off > 0) logf("钩子累计%s", line);
        }
    }

    logf("worker 退出 写入帧=%ld", (long)InterlockedCompareExchange(&g_framesDrawn, 0, 0));
    return 0;
}

static int read_rva(unsigned long* out)
{
    HANDLE h = CreateFileA(CFG_PATH, GENERIC_READ, FILE_SHARE_READ, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return 0;

    char buf[1024] = {};
    DWORD got = 0;
    ReadFile(h, buf, sizeof(buf) - 1, &got, nullptr);
    CloseHandle(h);

    char* sep = strstr(buf, "=0x");
    if (!sep || !(strstr(buf, "PostRender") || strstr(buf, "PreRender"))) return 0;

    unsigned long v = strtoul(sep + 3, nullptr, 16);
    if (!v) return 0;
    *out = v;
    return 1;
}

static unsigned long read_rva_named(const char* name)
{
    HANDLE h = CreateFileA(CFG_PATH, GENERIC_READ, FILE_SHARE_READ, nullptr,
                           OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return 0;
    char buf[8192] = {};
    DWORD got = 0;
    ReadFile(h, buf, sizeof(buf) - 1, &got, nullptr);
    CloseHandle(h);
    const size_t nl = strlen(name);
    char* p = buf;
    while (p && *p)
    {
        if (strncmp(p, name, nl) == 0 && strncmp(p + nl, "=0x", 3) == 0)
            return strtoul(p + nl + 3, nullptr, 16);
        char* e = strchr(p, '\n');
        p = e ? e + 1 : nullptr;
    }
    return 0;
}

static DWORD WINAPI boot(LPVOID)
{
    // 进程级单实例保护：若本 dwm.exe 内已有载荷副本完成初始化，重复 LoadLibrary 进来的新副本直接退出，
    // 不截断日志、不装 MinHook 钩子，防止多份载荷叠钩并发访问 DWM 立即上下文导致合成器崩溃。
    HANDLE singleMutex = CreateMutexW(nullptr, TRUE, L"Local\\ClassIsland.LiquidGlass.DwmPayload.SingleInstance.v1");
    if (GetLastError() == ERROR_ALREADY_EXISTS)
    {
        if (singleMutex) CloseHandle(singleMutex);
        return 0;
    }
    // 句柄随 dwm.exe 生命周期保持打开（互斥体由进程退出自动释放）。
    (void)singleMutex;

    HMODULE self = nullptr;
    GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                       (LPCSTR)&boot, &self);

    g_t0 = GetTickCount();
    g_log = CreateFileA(LOG_PATH, GENERIC_WRITE, FILE_SHARE_READ, nullptr,
                        CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);

    g_firstHit = CreateEventA(nullptr, TRUE, FALSE, nullptr);
    {
        // 记录 dwm.exe 加载的模块，确认实际合成链路可能用到的图形组件（dcomp / d3d12 / d2d 等）。
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, GetCurrentProcessId());
        if (snap != INVALID_HANDLE_VALUE)
        {
            MODULEENTRY32 me = {};
            me.dwSize = sizeof(me);
            if (Module32First(snap, &me))
            {
                int mc = 0;
                do
                {
                    mc++;
                    if (mc <= 160)
                        logf("模块 #%d: %s base=%p size=0x%lX", mc, (const char*)me.szModule, me.modBaseAddr, (unsigned long)me.modBaseSize);
                } while (Module32Next(snap, &me));
                logf("模块总数=%d", mc);
            }
            CloseHandle(snap);
        }
    }
    g_d3d11 = GetModuleHandleA("d3d11.dll");
    HMODULE dwmcore = GetModuleHandleA("dwmcore.dll");
    unsigned long rva = 0;

    if (!g_d3d11 || !dwmcore) { logf("缺少 d3d11.dll 或 dwmcore.dll"); return 0; }
    if (!read_rva(&rva)) { logf("读不到 Render 挂钩点的 RVA"); return 0; }

    void* target = (void*)((unsigned char*)dwmcore + rva);
    logf("target=%p rva=0x%lX", target, rva);

    // MinHook 必须先初始化，之后挂接绘制实现函数才有意义。
    AddVectoredExceptionHandler(1, payload_veh);
    MH_STATUS mhInit = MH_Initialize();
    if (mhInit != MH_OK && mhInit != MH_ERROR_ALREADY_INITIALIZED)
    {
        logf("MH_Initialize 失败 st=%d", (int)mhInit);
        return 0;
    }

    // 先在本进程内建一台自己的设备，取其立即上下文的虚表，读出绘制类方法的实现地址；
    // 同一适配器的上下文共享这些实现，挂钩后 dwm 调用也会经过跳板。
    {
        ID3D11Device* probeDev = nullptr;
        ID3D11DeviceContext* probeCtx = nullptr;
        D3D_FEATURE_LEVEL fl = D3D_FEATURE_LEVEL_11_0;
        HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0,
                                       D3D11_SDK_VERSION, &probeDev, &fl, &probeCtx);
        if (FAILED(hr) || !probeCtx)
        {
            if (probeCtx) { probeCtx->Release(); probeCtx = nullptr; }
            if (probeDev) { probeDev->Release(); probeDev = nullptr; }
            hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0,
                                   D3D11_SDK_VERSION, &probeDev, &fl, &probeCtx);
        }

        logf("探针上下文 hr=0x%08lX ctx=%p", (unsigned long)hr, (void*)probeCtx);
        if (probeCtx)
        {
            // 挂钩实现函数：任何共享同一实现的上下文（含 dwm 的）都会经过跳板。
            hook_context_slots(probeCtx);

            ID3D11DeviceContext1* c1 = nullptr;  // 仅用于确认运行时可用的接口层
            ID3D11DeviceContext2* c2 = nullptr;
            ID3D11DeviceContext3* c3 = nullptr;
            ID3D11DeviceContext4* c4 = nullptr;
            if (SUCCEEDED(probeCtx->QueryInterface(__uuidof(ID3D11DeviceContext1), (void**)&c1)) && c1)
            {
                hook_context_slots((ID3D11DeviceContext*)c1);
            }
            if (SUCCEEDED(probeCtx->QueryInterface(__uuidof(ID3D11DeviceContext2), (void**)&c2)) && c2)
            {
                hook_context_slots((ID3D11DeviceContext*)c2);
            }
            if (SUCCEEDED(probeCtx->QueryInterface(__uuidof(ID3D11DeviceContext3), (void**)&c3)) && c3)
            {
                hook_context_slots((ID3D11DeviceContext*)c3);
            }
            if (SUCCEEDED(probeCtx->QueryInterface(__uuidof(ID3D11DeviceContext4), (void**)&c4)) && c4)
            {
                hook_context_slots((ID3D11DeviceContext*)c4);
            }

            logf("上下文槽位挂钩完成");
        }
    }

    if (MH_CreateHook(target, (LPVOID)&DwmPassThunk, &g_trampoline) != MH_OK)
    {
        logf("MH_CreateHook 失败");
        return 0;
    }
    if (MH_EnableHook(target) != MH_OK) { logf("MH_EnableHook 失败"); return 0; }
    logf("hooked trampoline=%p", g_trampoline);

    {
        // dwm 换壁纸时会重建呈现设备，新设备的上下文要单独挂钩，见 D3D11CreateDeviceThunk。
        HMODULE d3d11Mod = GetModuleHandleA("d3d11.dll");
        void* pCreate = d3d11Mod ? (void*)GetProcAddress(d3d11Mod, "D3D11CreateDevice") : nullptr;
        if (!pCreate) logf("拿不到 d3d11!D3D11CreateDevice，跳过新设备钩子");
        else if (MH_CreateHook(pCreate, (LPVOID)&D3D11CreateDeviceThunk, (LPVOID*)&g_createDeviceOrig) != MH_OK)
            logf("D3D11CreateDevice 挂钩失败");
        else
        {
            const MH_STATUS ds = MH_EnableHook(pCreate);
            logf("D3D11CreateDevice 挂钩启用=%d（跳板 %p）", (int)ds, (void*)g_createDeviceOrig);
        }
    }

    {
        struct DiscSpec { const char* name; void* thunk; void** tramp; };
        DiscSpec specs[] = {
            { "CLegacySwapChain::Present", (void*)&DwmAfterThunk2, &g_discTramp2 },
            { "CLegacySwapChain::PresentDFlip", (void*)&DwmDiscThunk3, &g_discTramp3 },
            { "CD3DDevice::PresentMPO", (void*)&DwmDiscThunk4, &g_discTramp4 },
            { "CComposition::ProcessComposition", (void*)&DwmDiscThunk5, &g_discTramp5 },
            { "COverlayContext::Present", (void*)&DwmDiscThunk6, &g_discTramp6 },
            { "CConversionSwapChain::PresentMPO", (void*)&DwmDiscThunk7, &g_discTramp7 },
            { "CLegacyRenderTarget::RenderAndPresent", (void*)&DwmPresentThunk, &g_presentTrampoline },
            // 真正的屏幕上屏路径候选：DWM 的显示渲染目标 / 显示交换链（CLegacy* 只是旧路径）。
            { "CRenderTargetManager::RenderAndPresent", (void*)&DwmAfterThunk8, &g_discTramp8 },
            // dcomp.dll 里的呈现路径（名字带 dcomp! 前缀，装载地址取 dcomp.dll 基址）。
            { "dcomp!DirectComposition::CDevice::PresentCompositionTextures", (void*)&DwmDiscThunk9, &g_discTramp9 },
            { "dcomp!DirectComposition::CDeviceTextureManagerD3D11::Present", (void*)&DwmDiscThunk10, &g_discTramp10 },
            { "dcomp!DirectComposition::CDeviceTextureManagerBase::Present", (void*)&DwmDiscThunk11, &g_discTramp11 },
            { "dcomp!CPresentationManager::Present", (void*)&DwmDiscThunk12, &g_discTramp12 },
            { "dcomp!Flip::CFlipConsumer::DispatchPresent", (void*)&DwmDiscThunk13, &g_discTramp13 },
            { "CDDisplaySwapChain::Present", (void*)&DwmDiscThunk14, &g_discTramp14 },
            { "CDDisplayRenderTarget::Present", (void*)&DwmDiscThunk15, &g_discTramp15 },
            { "CDDisplayRenderTarget::RenderAndPresent", (void*)&DwmDiscThunk16, &g_discTramp16 },
            { "CDDisplaySwapChain::PrePresent", (void*)&DwmDiscThunk17, &g_discTramp17 },
            { "CDDisplaySwapChain::PostPresent", (void*)&DwmDiscThunk18, &g_discTramp18 },
            { "CRenderTargetManager::AdvanceFrame", (void*)&DwmDiscThunk19, &g_discTramp19 },
            { "CComposition::BeginCompositionFrame", (void*)&DwmDiscThunk20, &g_discTramp20 },
            { "CComposition::ConfirmCompositionFrame", (void*)&DwmDiscThunk21, &g_discTramp21 },
            { "CLegacyRemotingSwapChain::Present", (void*)&DwmDiscThunk22, &g_discTramp22 },
            { "CRemoteRenderTarget::RenderAndPresent", (void*)&DwmDiscThunk23, &g_discTramp23 },
            { "CDDASwapChain::Present", (void*)&DwmDiscThunk24, &g_discTramp24 },
            { "CDDARenderTarget::Present", (void*)&DwmDiscThunk25, &g_discTramp25 },
            { "dcomp!DirectComposition::CDeviceTextureManagerD3D12::Present", (void*)&DwmDiscThunk26, &g_discTramp26 },
            { "dcomp!DirectComposition::CDevice::RenderVisual", (void*)&DwmDiscThunk27, &g_discTramp27 },
            { "dcomp!DirectComposition::CDevice::ForceRender", (void*)&DwmDiscThunk28, &g_discTramp28 },
            { "dcomp!DirectComposition::CDevice::PresentSurfaceFactories", (void*)&DwmAfterThunk29, &g_discTramp29 },
            { "dcomp!DirectComposition::CDxDevice::PresentCompositionBuffers", (void*)&DwmDiscThunk30, &g_discTramp30 },
            { "dcomp!Flip::CFlipProducer::Present", (void*)&DwmDiscThunk31, &g_discTramp31 },
            { "dcomp!Flip::CFlipProducer::PresentCancel", (void*)&DwmDiscThunk32, &g_discTramp32 },
            { "dcomp!Flip::CFlipConsumer::ProcessPresent", (void*)&DwmDiscThunk33, &g_discTramp33 },
            { "dcomp!Flip::CSynchronizationContext::Present", (void*)&DwmDiscThunk34, &g_discTramp34 },
            { "dcomp!CSynchronizationContext11Driverless::Present", (void*)&DwmDiscThunk35, &g_discTramp35 },
            { "dcomp!CSynchronizationContext11Driver::Present", (void*)&DwmDiscThunk36, &g_discTramp36 },
            { "dcomp!CPresentationManager::PresentInternal", (void*)&DwmDiscThunk37, &g_discTramp37 },
            { "dcomp!CPresentationManager::PollPresentProgress", (void*)&DwmDiscThunk38, &g_discTramp38 },
            { "dcomp!CPresentationManager::SetTargetTime", (void*)&DwmDiscThunk39, &g_discTramp39 },
            { "dcomp!CPresentationSurface::PrePresent", (void*)&DwmDiscThunk40, &g_discTramp40 },
            { "dcomp!DirectComposition::CDeviceTextureManager::EnsurePresentationBuffer", (void*)&DwmDiscThunk41, &g_discTramp41 },
            { "dcomp!DirectComposition::CDevice::CreateDDisplayRenderTarget", (void*)&DwmDiscThunk42, &g_discTramp42 },
            { "dcomp!CPresentationManager::AddBuffer", (void*)&DwmDiscThunk43, &g_discTramp43 },
            { "dcomp!DirectComposition::CAtlasSurfacePool::CommitRendering", (void*)&DwmDiscThunk44, &g_discTramp44 },
            { "dcomp!DirectComposition::CSurfaceFactory::Present", (void*)&DwmAfterThunk45, &g_discTramp45 },
            { "CCompSwapChain::Present", (void*)&DwmDiscThunk46, &g_discTramp46 },
            { "CDDisplaySwapChain::ExecutePresent", (void*)&DwmDiscThunk47, &g_discTramp47 },
            { "CConversionSwapChain::Present", (void*)&DwmDiscThunk48, &g_discTramp48 },
            { "CDDisplaySwapChain::PresentMPO", (void*)&DwmDiscThunk49, &g_discTramp49 },
            { "CConversionSwapChain::ConvertDesktopAndAppPlanes", (void*)&DwmDiscThunk50, &g_discTramp50 },
            { "CDDisplaySwapChain::EnsureDisplayBuffers", (void*)&DwmDiscThunk51, &g_discTramp51 },
            { "Present_DFlip", (void*)&DwmDiscThunk52, &g_discTramp52 },
            { "Present_Legacy", (void*)&DwmDiscThunk53, &g_discTramp53 },
            { "CConversionSwapChain::ConvertSingleResource", (void*)&DwmDiscThunk54, &g_discTramp54 },
            // 诊断第三轮：桌面场景树/合成主循环里从未挂过的候选，确认「整帧桌面是在哪个函数里画出来的」。
            { "CComposeTop::FullRender", (void*)&DwmDiscThunk55, &g_discTramp55 },
            { "CComposeTop::RenderWorker", (void*)&DwmDiscThunk56, &g_discTramp56 },
            { "CVisual::RenderContent", (void*)&DwmDiscThunk57, &g_discTramp57 },
            { "CComposition::PreRender", (void*)&DwmDiscThunk58, &g_discTramp58 },
            // 第四轮：CLegacySwapChain 内部子步骤 / CLegacyRenderTarget 渲染子函数 / D2D 提交。
            { "CLegacySwapChain::PrePresent", (void*)&DwmDiscThunk59, &g_discTramp59 },
            { "CLegacySwapChain::PostPresent", (void*)&DwmDiscThunk60, &g_discTramp60 },
            { "CLegacySwapChain::PresentMPO", (void*)&DwmDiscThunk61, &g_discTramp61 },
            { "CLegacyRenderTarget::Present", (void*)&DwmDiscThunk62, &g_discTramp62 },
            { "CLegacyRenderTarget::Render", (void*)&DwmDiscThunk63, &g_discTramp63 },
            { "CLegacyRenderTarget::RenderComposeTop", (void*)&DwmDiscThunk64, &g_discTramp64 },
            { "CLegacyRenderTarget::RenderDirtyRegion", (void*)&DwmDiscThunk65, &g_discTramp65 },
            { "CComposeTop::Render", (void*)&DwmDiscThunk66, &g_discTramp66 },
            { "CD2DContext::SubmitRenderCommand", (void*)&DwmDiscThunk67, &g_discTramp67 },
        };
        HMODULE dcompMod = GetModuleHandleA("dcomp.dll");
        for (int i = 0; i < (int)(sizeof(specs) / sizeof(specs[0])); i++)
        {
            const unsigned long prva = read_rva_named(specs[i].name);
            if (!prva) { logf("配置里没有 %s", specs[i].name); continue; }
            HMODULE targetMod = dwmcore;
            if (strncmp(specs[i].name, "dcomp!", 6) == 0)
            {
                targetMod = dcompMod;
                if (!targetMod) { logf("找不到 dcomp.dll 模块，跳过 %s", specs[i].name); continue; }
            }
            void* ptarget = (void*)((unsigned char*)targetMod + prva);
            MH_STATUS ps = MH_CreateHook(ptarget, (LPVOID)specs[i].thunk, specs[i].tramp);
            if (ps == MH_OK)
            {
                ps = MH_EnableHook(ptarget);
                logf("发现钩子 %s target=%p tramp=%p 启用=%d", specs[i].name, ptarget, *specs[i].tramp, (int)ps);
            }
            else
            {
                logf("发现钩子 %s 创建失败 st=%d", specs[i].name, (int)ps);
            }
        }
    }

    // CLegacySwapChain::Present 内部调用的 d2d1 虚方法（d2d1+0x1F2710）打点。
    // 上一轮（ef4dd8a）直接挂钩导致 DWM 启动即崩，怀疑该 RVA 并非函数入口；这里先用
    // PE 异常目录里的 RUNTIME_FUNCTION 校验它确实是某个函数的首地址，并打印入口字节，确认无误才挂钩。
    {
        HMODULE d2d = GetModuleHandleW(L"d2d1.dll");
        if (d2d)
        {
            const DWORD rva = 0x1F2710;
            void* p = (void*)((unsigned char*)d2d + rva);
            unsigned char code[16] = {};
            __try { memcpy(code, p, 16); } __except (EXCEPTION_EXECUTE_HANDLER) {}
            DWORD64 imgBase = 0;
            PRUNTIME_FUNCTION rf = RtlLookupFunctionEntry((DWORD64)p, &imgBase, nullptr);
            const int isBegin = (rf && rf->BeginAddress == rva) ? 1 : 0;
            logf("d2d1 钩子 校验 rva=0x%X isBegin=%d 首字节=%02X %02X %02X %02X %02X %02X %02X %02X", (unsigned)rva, isBegin,
                 code[0], code[1], code[2], code[3], code[4], code[5], code[6], code[7]);
            // 观测（run 50378853014）：该 RVA 不是函数入口，字节是 `48 81 E9 78 02 00 00 E9` =
            // sub rcx,0x278; jmp rel32——一个 this 调整跳板。跟随跳转取真正的实现函数，校验它是函数入口后再挂钩。
            void* hookAt = nullptr;
            {
                unsigned char* q = (unsigned char*)p;
                if (q[0] == 0x48 && q[1] == 0x81 && q[2] == 0xE9 && q[7] == 0xE9)
                {
                    int rel = 0;
                    memcpy(&rel, q + 8, 4);
                    void* tgt = (void*)(q + 12 + rel);
                    DWORD64 tb = 0;
                    PRUNTIME_FUNCTION trf = RtlLookupFunctionEntry((DWORD64)tgt, &tb, nullptr);
                    const DWORD trva = (DWORD)((unsigned char*)tgt - (unsigned char*)d2d);
                    const int tBegin = (trf && trf->BeginAddress == trva) ? 1 : 0;
                    logf("d2d1 钩子 跳板目标=%p(偏移 0x%X) 是函数入口=%d", tgt, (unsigned)trva, tBegin);
                    if (tBegin) hookAt = tgt;
                }
                else if (isBegin)
                    hookAt = p;
            }
            if (hookAt)
            {
                MH_STATUS s = MH_CreateHook(hookAt, (LPVOID)&DwmD2dHk, &g_d2dTramp);
                if (s == MH_OK)
                {
                    s = MH_EnableHook(hookAt);
                    logf("d2d1 钩子 target=%p tramp=%p 启用=%d", hookAt, g_d2dTramp, (int)s);
                }
                else
                    logf("d2d1 钩子 创建失败 st=%d", (int)s);
            }
            else
                logf("d2d1 钩子 未找到可挂在函数入口上的地址，跳过");
        }
        else
            logf("d2d1 钩子 找不到 d2d1.dll");
    }

    HANDLE w = CreateThread(nullptr, 0, worker, nullptr, 0, nullptr);
    if (w) CloseHandle(w);

    return 0;
}

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_self_module = inst;
        DisableThreadLibraryCalls(inst);
        HANDLE t = CreateThread(nullptr, 0, boot, nullptr, 0, nullptr);
        if (t) CloseHandle(t);
    }
    return TRUE;
}
