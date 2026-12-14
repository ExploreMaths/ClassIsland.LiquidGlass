/*
 * dwm_hookprobe.c —— 挂钩前的地址对齐校验
 *
 * 在 dwm.exe 进程内做三件事，全部只读：
 *   1. 取 dwmcore.dll 的运行时基址；
 *   2. 对配置里给出的每个 RVA，算出运行时地址，读其前 16 字节；
 *   3. 把同一 RVA 在磁盘映像里的字节取出来比对，并报告该页的内存保护属性。
 *
 * 目的：确认「符号给出的 RVA」在运行中的进程里确实指向同一段代码，
 * 且落在可执行页上。这是放置 detour 之前必须成立的前提。
 * 比对不一致说明符号与映像不匹配（系统刚更新、PDB 版本不符），此时绝不能再挂。
 *
 * 配置来自 C:\Windows\Temp\dwm-hook-probe.txt，每行格式：名称=0xRVA
 * 结果写到 C:\Windows\Temp\dwm-hook-probe.log
 */

#include <windows.h>
#include <stdio.h>
#include <string.h>

#define MAX_ENTRIES 8
#define PROBE_BYTES 16

typedef struct
{
    char name[96];
    unsigned long long rva;
} ProbeEntry;

static const char *kConfigPath = "C:\\Windows\\Temp\\dwm-hook-probe.txt";
static const char *kLogPath = "C:\\Windows\\Temp\\dwm-hook-probe.log";

static int ParseConfig(ProbeEntry *entries, int capacity)
{
    HANDLE file = CreateFileA(kConfigPath, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE)
    {
        return -1;
    }

    char buffer[4096] = {0};
    DWORD read = 0;
    ReadFile(file, buffer, sizeof(buffer) - 1, &read, NULL);
    CloseHandle(file);

    int count = 0;
    char *line = buffer;
    while (line && *line && count < capacity)
    {
        char *next = line;
        while (*next && *next != '\n' && *next != '\r') { next++; }
        char saved = *next;
        *next = 0;

        char *eq = line;
        while (*eq && *eq != '=') { eq++; }
        if (*eq == '=')
        {
            *eq = 0;
            unsigned long long rva = 0;
            const char *value = eq + 1;
            if (value[0] == '0' && (value[1] == 'x' || value[1] == 'X')) { value += 2; }
            for (const char *p = value; *p; p++)
            {
                int digit;
                if (*p >= '0' && *p <= '9') { digit = *p - '0'; }
                else if (*p >= 'a' && *p <= 'f') { digit = *p - 'a' + 10; }
                else if (*p >= 'A' && *p <= 'F') { digit = *p - 'A' + 10; }
                else { break; }
                rva = rva * 16 + (unsigned long long)digit;
            }
            lstrcpynA(entries[count].name, line, sizeof(entries[count].name));
            entries[count].rva = rva;
            count++;
        }

        if (!saved) { break; }
        *next = saved;
        line = next;
        while (*line == '\n' || *line == '\r') { line++; }
    }

    return count;
}

/* RVA -> 文件偏移；失败返回 0xFFFFFFFF */
static DWORD RvaToOffset(const BYTE *image, unsigned long long rva)
{
    const IMAGE_DOS_HEADER *dos = (const IMAGE_DOS_HEADER *)image;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE)
    {
        return 0xFFFFFFFF;
    }

    const IMAGE_NT_HEADERS64 *nt = (const IMAGE_NT_HEADERS64 *)(image + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE)
    {
        return 0xFFFFFFFF;
    }

    const IMAGE_SECTION_HEADER *section = IMAGE_FIRST_SECTION(nt);
    for (WORD i = 0; i < nt->FileHeader.NumberOfSections; i++, section++)
    {
        unsigned long long start = section->VirtualAddress;
        unsigned long long end = start + section->Misc.VirtualSize;
        if (rva >= start && rva < end)
        {
            return section->PointerToRawData + (DWORD)(rva - start);
        }
    }

    return 0xFFFFFFFF;
}

static void WriteReport(const char *text)
{
    HANDLE file = CreateFileA(kLogPath, FILE_APPEND_DATA,
                              FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL,
                              OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE)
    {
        return;
    }

    DWORD written = 0;
    WriteFile(file, text, (DWORD)lstrlenA(text), &written, NULL);
    CloseHandle(file);
}

static void RunProbe(void)
{
    ProbeEntry entries[MAX_ENTRIES];
    int count = ParseConfig(entries, MAX_ENTRIES);

    char line[768];
    sprintf_s(line, sizeof(line), "hookprobe pid=%lu tid=%lu entries=%d\r\n",
              (unsigned long)GetCurrentProcessId(), (unsigned long)GetCurrentThreadId(), count);
    WriteReport(line);

    HMODULE core = GetModuleHandleA("dwmcore.dll");
    sprintf_s(line, sizeof(line), "dwmcore base=%p\r\n", (void *)core);
    WriteReport(line);
    if (core == NULL || count <= 0)
    {
        return;
    }

    HANDLE file = CreateFileA("C:\\Windows\\System32\\dwmcore.dll", GENERIC_READ,
                              FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file == INVALID_HANDLE_VALUE)
    {
        WriteReport("无法打开磁盘映像\r\n");
        return;
    }

    HANDLE mapping = CreateFileMappingA(file, NULL, PAGE_READONLY, 0, 0, NULL);
    const BYTE *image = (const BYTE *)MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 0);
    if (image == NULL)
    {
        WriteReport("无法映射磁盘映像\r\n");
        CloseHandle(mapping);
        CloseHandle(file);
        return;
    }

    for (int i = 0; i < count; i++)
    {
        const BYTE *address = (const BYTE *)core + entries[i].rva;
        DWORD offset = RvaToOffset(image, entries[i].rva);

        MEMORY_BASIC_INFORMATION info = {0};
        DWORD protect = 0;
        if (VirtualQuery(address, &info, sizeof(info)) != 0)
        {
            protect = info.Protect;
        }

        BOOL identical = FALSE;
        char memHex[PROBE_BYTES * 3 + 1] = {0};
        char fileHex[PROBE_BYTES * 3 + 1] = {0};

        __try
        {
            for (int b = 0; b < PROBE_BYTES; b++)
            {
                sprintf_s(memHex + b * 3, 4, "%02X ", address[b]);
            }
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            lstrcpyA(memHex, "<读取异常>");
        }

        if (offset != 0xFFFFFFFF)
        {
            for (int b = 0; b < PROBE_BYTES; b++)
            {
                sprintf_s(fileHex + b * 3, 4, "%02X ", image[offset + b]);
            }
            identical = (memcmp(address, image + offset, PROBE_BYTES) == 0);
        }
        else
        {
            lstrcpyA(fileHex, "<RVA 不在任何节内>");
        }

        sprintf_s(line, sizeof(line),
                  "name=%s rva=0x%llX addr=%p prot=0x%X offset=0x%X match=%s\r\n  mem =%s\r\n  file=%s\r\n",
                  entries[i].name, entries[i].rva, (const void *)address, protect, offset,
                  identical ? "yes" : "no", memHex, fileHex);
        WriteReport(line);
    }

    UnmapViewOfFile(image);
    CloseHandle(mapping);
    CloseHandle(file);
}

static DWORD WINAPI WorkerThread(LPVOID unused)
{
    (void)unused;
    RunProbe();
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    (void)reserved;

    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(instance);
        HANDLE thread = CreateThread(NULL, 0, WorkerThread, NULL, 0, NULL);
        if (thread != NULL)
        {
            CloseHandle(thread);
        }
    }

    return TRUE;
}
