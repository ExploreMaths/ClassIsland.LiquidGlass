/*
 * dwm_payload.c —— DWM 注入可行性探针的载荷
 *
 * 仅用于验证「能否在 dwm.exe 进程内执行我们自己的代码」这一件事：
 * 被加载后立刻在工作线程上写一行标记（进程 pid、模块路径、QPC 时基）到固定路径，
 * 不挂钩任何函数、不申请可见窗口、不改变 DWM 的任何渲染行为。
 *
 * 写入路径按顺序尝试，取第一个可写的：DWM 运行在 DWM-1 虚拟账户下，
 * 用户目录的 %TEMP% 对它不可见，因此不能用环境变量拼路径。
 */

#include <windows.h>
#include <stdio.h>

static const char *kLogPaths[] = {
    "C:\\Windows\\Temp\\dwm-spike-payload.log",
    "C:\\ProgramData\\dwm-spike-payload.log",
    "C:\\dwm-spike-payload.log"
};

static void WriteMarker(void)
{
    char line[512];
    char imagePath[MAX_PATH] = {0};
    LARGE_INTEGER qpc;

    QueryPerformanceCounter(&qpc);
    GetModuleFileNameA(NULL, imagePath, MAX_PATH);

    sprintf_s(line,
              sizeof(line),
              "payload pid=%lu tid=%lu qpc=%I64d tick=%lu parent=%s\r\n",
              (unsigned long)GetCurrentProcessId(),
              (unsigned long)GetCurrentThreadId(),
              qpc.QuadPart,
              (unsigned long)GetTickCount(),
              imagePath);

    for (int i = 0; i < (int)(sizeof(kLogPaths) / sizeof(kLogPaths[0])); ++i)
    {
        HANDLE file = CreateFileA(kLogPaths[i],
                                  FILE_APPEND_DATA,
                                  FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                                  NULL,
                                  OPEN_ALWAYS,
                                  FILE_ATTRIBUTE_NORMAL,
                                  NULL);
        if (file == INVALID_HANDLE_VALUE)
        {
            continue;
        }

        DWORD written = 0;
        WriteFile(file, line, (DWORD)lstrlenA(line), &written, NULL);
        CloseHandle(file);
        break;
    }
}

static DWORD WINAPI WorkerThread(LPVOID unused)
{
    (void)unused;
    WriteMarker();
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    (void)reserved;

    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(instance);
        /* 新线程在 DllMain 返回前不会真正开始执行，因此这里不触碰文件系统。 */
        HANDLE thread = CreateThread(NULL, 0, WorkerThread, NULL, 0, NULL);
        if (thread != NULL)
        {
            CloseHandle(thread);
        }
    }

    return TRUE;
}
