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

#include <windows.h>
#include <d3d11_4.h>
#include <cstdio>
#include <cstdarg>
#include <cstdint>

#include "MinHook.h"

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")

#define CFG_PATH "C:\\Windows\\Temp\\dwm-hook-probe.txt"
#define LOG_PATH "C:\\Windows\\Temp\\dwm-pass.log"

static HANDLE g_log = INVALID_HANDLE_VALUE;
static volatile LONG g_hits = 0;
static volatile LONG g_framesDrawn = 0;
static volatile LONG g_ready = 0;
static volatile LONG g_stop = 0;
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
extern "C" { ULONG_PTR g_slotArg0 = 0; ULONG_PTR g_slotArg1 = 0; }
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
static int g_bandX = 0;
static int g_bandY = 0;

// 跳板由汇编定义，符号不带 C++ 修饰，必须按 C 链接名声明。
extern "C" {
void* g_trampoline = nullptr;
void DwmPassThunk(void);

// 上下文捕获跳板与各自保存的原实现地址（方案与汇编中的 g_ctxOrigNN 对应）。
void DwmCtxThunk12(void);
void DwmCtxThunk13(void);
void DwmCtxThunk33(void);
void DwmCtxThunk34(void);
void* g_ctxOrig12 = nullptr;
void* g_ctxOrig13 = nullptr;
void* g_ctxOrig33 = nullptr;
void* g_ctxOrig34 = nullptr;
}

static void logf(const char* fmt, ...)
{
    if (g_log == INVALID_HANDLE_VALUE) return;
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    int len = vsnprintf(buf, sizeof(buf) - 2, fmt, ap);
    va_end(ap);
    if (len < 0) return;
    if (len > (int)sizeof(buf) - 2) len = (int)sizeof(buf) - 2;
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

static bool prepare(ID3D11RenderTargetView* bound);

extern "C" void DwmCtxTick(void* self, int slot)
{
    if (!self || slot < 0 || slot >= 64) return;

    const LONG n = InterlockedIncrement(&g_ctxHits[slot]);
    if (n == 1)
    {
        logf("槽位 %d 首次命中（this=%p）", slot, self);
    }

    const ULONG_PTR numViews = g_slotArg0;
    const ULONG_PTR viewArray = g_slotArg1;

    if (!g_ctx)
    {
        g_ctx = (ID3D11DeviceContext*)self;
        InterlockedExchange(&g_ready, 1);
        logf("捕获到 dwm 的立即上下文 %p（来自槽位 %d，线程 %lu，视图数 %llu）",
             self, slot, (unsigned long)GetCurrentThreadId(), (unsigned long long)numViews);
    }

    // 绑定渲染目标的那一刻参数里就有视图数组，直接取用，比事后再问上下文更可靠。
    if (g_rtTex || !viewArray || numViews < 1) return;
    if (slot != 33 && slot != 34) return;

    ID3D11RenderTargetView* rtv = *(ID3D11RenderTargetView**)viewArray;
    if (!rtv) return;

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

/// 只能在 dwm 的合成线程上调用：立即上下文不是线程安全的，
/// 从工作线程访问会与 dwm 自身的绘制并发，可能直接崩掉桌面。
static bool prepare(ID3D11RenderTargetView* bound)
{
    if (!g_ctx) return false;

    ID3D11RenderTargetView* rtv = bound;
    const bool owned = bound != nullptr;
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
    logf("rt=%ux%u fmt=%u mip=%u array=%u sample=%ux%u",
         g_rtDesc.Width, g_rtDesc.Height, (unsigned)g_rtDesc.Format, g_rtDesc.MipLevels,
         g_rtDesc.ArraySize, g_rtDesc.SampleDesc.Count, g_rtDesc.SampleDesc.Quality);

    res->GetDevice(&g_dev);
    res->Release();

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

/// 从渲染目标回读 4×4 像素，确认刚才那次拷贝确实写进去了。
static void verify_readback()
{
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
        return;
    }

    D3D11_BOX box = {};
    box.left = (UINT)g_bandX + 2;
    box.top = (UINT)g_bandY + 2;
    box.front = 0;
    box.right = box.left + 4;
    box.bottom = box.top + 4;
    box.back = 1;
    g_ctx->CopySubresourceRegion(stage, 0, 0, 0, 0, g_rtTex, 0, &box);
    g_ctx->Flush();

    D3D11_MAPPED_SUBRESOURCE m = {};
    hr = g_ctx->Map(stage, 0, D3D11_MAP_READ, 0, &m);
    if (FAILED(hr))
    {
        logf("回读映射失败 hr=0x%08lX", (unsigned long)hr);
        stage->Release();
        return;
    }

    const unsigned char* row = (const unsigned char*)m.pData;
    logf("readback bgra=%02X%02X%02X%02X", row[0], row[1], row[2], row[3]);
    g_ctx->Unmap(stage, 0);
    stage->Release();
}

/// 由跳板每次 PreRender 调用进入。必须保持轻量。
extern "C" void DwmPassTick(void* self)
{
    const LONG n = InterlockedIncrement(&g_hits);
    if (n == 1)
    {
        g_self = self;
        if (g_firstHit) SetEvent(g_firstHit);
    }

    if (InterlockedCompareExchange(&g_ready, 0, 0) == 0) return;
    if (!g_ctx) return;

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

    const LONG frame = InterlockedIncrement(&g_framesDrawn);
    if (frame > 180) return;

    D3D11_BOX src = {};
    src.left = 0;
    src.top = 0;
    src.front = 0;
    src.right = 640;
    src.bottom = 96;
    src.back = 1;

    g_ctx->CopySubresourceRegion(g_rtTex, 0, (UINT)g_bandX, (UINT)g_bandY, 0, g_band, 0, &src);

    if (frame == 1)
    {
        g_ctx->Flush();
        verify_readback();
        logf("首帧写入完成");
    }

    if (frame == 180)
    {
        logf("写入结束 共 %ld 帧", (long)frame);
    }
}

static DWORD WINAPI worker(LPVOID)
{
    WaitForSingleObject(g_firstHit, 30000);
    if (InterlockedCompareExchange(&g_stop, 1, 0) == 1) return 0;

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

    for (int i = 0; i < 80 && !g_stop; i++)
    {
        Sleep(50);
        if (InterlockedCompareExchange(&g_framesDrawn, 0, 0) >= 180) break;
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
    if (!sep || !strstr(buf, "PreRender")) return 0;

    unsigned long v = strtoul(sep + 3, nullptr, 16);
    if (!v) return 0;
    *out = v;
    return 1;
}

static DWORD WINAPI boot(LPVOID)
{
    HMODULE self = nullptr;
    GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                       (LPCSTR)&boot, &self);

    g_log = CreateFileA(LOG_PATH, GENERIC_WRITE, FILE_SHARE_READ, nullptr,
                        CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);

    g_firstHit = CreateEventA(nullptr, TRUE, FALSE, nullptr);
    g_d3d11 = GetModuleHandleA("d3d11.dll");
    HMODULE dwmcore = GetModuleHandleA("dwmcore.dll");
    unsigned long rva = 0;

    if (!g_d3d11 || !dwmcore) { logf("缺少 d3d11.dll 或 dwmcore.dll"); return 0; }
    if (!read_rva(&rva)) { logf("读不到 PreRender 的 RVA"); return 0; }

    void* target = (void*)((unsigned char*)dwmcore + rva);
    logf("target=%p rva=0x%lX", target, rva);

    // MinHook 必须先初始化，之后挂接绘制实现函数才有意义。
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

    HANDLE w = CreateThread(nullptr, 0, worker, nullptr, 0, nullptr);
    if (w) CloseHandle(w);

    return 0;
}

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(inst);
        HANDLE t = CreateThread(nullptr, 0, boot, nullptr, 0, nullptr);
        if (t) CloseHandle(t);
    }
    return TRUE;
}
