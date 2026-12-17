/*
 * 挂钩载荷：在 dwm.exe 内把 CComposition::PreRender 的入口改成跳到
 * DwmHookThunk，用于确认合成回调确实每帧可被拦截。
 *
 * 只做旁路计数与日志，不改变任何绘制状态；计数函数返回后由跳板跳回
 * MinHook 生成的 trampoline，原函数语义完全不变。
 */

#include <windows.h>
#include <stdio.h>
#include <stdarg.h>
#include <stdlib.h>
#include <string.h>

#include "MinHook.h"

#define CFG_PATH  "C:\\Windows\\Temp\\dwm-hook-probe.txt"
#define LOG_PATH  "C:\\Windows\\Temp\\dwm-hook-hit.log"
#define RUN_MS    10000
#define LOG_EVERY 10

static volatile LONG  g_hits = 0;
static volatile LONG  g_logged = 0;
static HANDLE         g_file = INVALID_HANDLE_VALUE;
static volatile LONG64 g_first_qpc = 0;

void *g_trampoline = NULL;
void DwmHookThunk(void);

static void tracef(const char *fmt, ...)
{
    char buf[512];
    va_list ap;
    int len;

    if (g_file == INVALID_HANDLE_VALUE) return;

    va_start(ap, fmt);
    len = vsnprintf(buf, sizeof(buf) - 2, fmt, ap);
    va_end(ap);
    if (len < 0) return;
    if (len > (int)sizeof(buf) - 2) len = (int)sizeof(buf) - 2;
    buf[len++] = '\r';
    buf[len++] = '\n';

    DWORD written = 0;
    WriteFile(g_file, buf, (DWORD)len, &written, NULL);
}

/* 由汇编跳板在每个 PreRender 调用时进入；必须保持短小、不抛异常。 */
void DwmHookTick(void)
{
    LONG n = InterlockedIncrement(&g_hits);
    LARGE_INTEGER now;

    if (n == 1) {
        QueryPerformanceCounter(&now);
        g_first_qpc = now.QuadPart;
        tracef("hit n=1 tid=%lu qpc=%lld", (unsigned long)GetCurrentThreadId(), (long long)now.QuadPart);
        InterlockedIncrement(&g_logged);
        return;
    }

    if (n <= 3 || (n % LOG_EVERY) == 0) {
        QueryPerformanceCounter(&now);
        tracef("hit n=%ld tid=%lu qpc=%lld", (long)n, (unsigned long)GetCurrentThreadId(),
             (long long)now.QuadPart);
        InterlockedIncrement(&g_logged);
    }
}

static int read_rva(unsigned long *out_rva)
{
    char line[256];
    FILE *f = NULL;
    int found = 0;

    if (fopen_s(&f, CFG_PATH, "r") != 0 || f == NULL) return 0;

    while (fgets(line, sizeof(line), f)) {
        char *sep = strstr(line, "=0x");
        if (sep && (strstr(line, "PostRender") || strstr(line, "PreRender"))) {
            unsigned long v = strtoul(sep + 3, NULL, 16);
            if (v) { *out_rva = v; found = 1; }
            break;
        }
    }
    fclose(f);
    return found;
}

static DWORD WINAPI hook_thread(LPVOID param)
{
    HMODULE self = NULL;
    HMODULE dwmcore;
    unsigned long rva = 0;
    void *target;
    MH_STATUS st;

    (void)param;

    (void)GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                             (LPCSTR)(void *)&hook_thread, &self);

    g_file = CreateFileA(LOG_PATH, GENERIC_WRITE, FILE_SHARE_READ, NULL,
                         CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);

    if (!read_rva(&rva)) {
        tracef("ERROR 未读到挂钩目标配置 %s", CFG_PATH);
        return 0;
    }

    dwmcore = GetModuleHandleA("dwmcore.dll");
    if (!dwmcore) {
        tracef("ERROR 当前进程未加载 dwmcore.dll");
        return 0;
    }

    target = (void *)((unsigned char *)dwmcore + rva);
    tracef("init base=%p rva=0x%lX target=%p", (void *)dwmcore, rva, target);

    st = MH_Initialize();
    if (st != MH_OK) {
        tracef("ERROR MH_Initialize=%d", (int)st);
        return 0;
    }

    st = MH_CreateHook(target, (LPVOID)&DwmHookThunk, &g_trampoline);
    if (st != MH_OK) {
        tracef("ERROR MH_CreateHook=%d", (int)st);
        return 0;
    }

    st = MH_EnableHook(target);
    if (st != MH_OK) {
        tracef("ERROR MH_EnableHook=%d", (int)st);
        return 0;
    }

    tracef("hooked target=%p trampoline=%p", target, g_trampoline);

    Sleep(RUN_MS);

    st = MH_DisableHook(target);
    tracef("disabled=%d hits=%ld", (int)st, (long)InterlockedCompareExchange(&g_hits, 0, 0));

    if (g_first_qpc) {
        LARGE_INTEGER now, freq;
        QueryPerformanceCounter(&now);
        QueryPerformanceFrequency(&freq);
        if (freq.QuadPart > 0) {
            tracef("window_ms=%lld", (long long)((now.QuadPart - g_first_qpc) * 1000 / freq.QuadPart));
        }
    }

    FlushFileBuffers(g_file);
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(inst);
        HANDLE t = CreateThread(NULL, 0, hook_thread, NULL, 0, NULL);
        if (t) CloseHandle(t);
    }
    return TRUE;
}
