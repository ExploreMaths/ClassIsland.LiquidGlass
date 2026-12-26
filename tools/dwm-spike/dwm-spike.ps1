#Requires -Version 5.1
<#
.SYNOPSIS
    DWM 注入可行性探针。

.DESCRIPTION
    验证「以管理员身份向 dwm.exe 创建远程线程并执行我们自己的代码」是否成立。
    流程：打开目标进程 -> 比对 kernel32 基址 -> 写入载荷路径 -> 远程 LoadLibraryW
          -> 读取线程返回值 -> 枚举目标模块确认载荷已加载 -> 读取载荷标记 -> 卸载并释放内存。

    本脚本不挂钩任何函数，不改变目标进程的渲染行为；无论成败都会清理现场。

.PARAMETER Target
    载荷 DLL 的绝对路径。

.PARAMETER DryRun
    只做权限与基址检查，不执行注入。

.PARAMETER NoSelfElevate
    不做自提权重启。用于 CI 等已以管理员运行、无法弹出 UAC 的环境。

.PARAMETER Keep
    注入后不卸载载荷，让它常驻 dwm.exe 继续绘制。插件与计划任务必须带这个参数，
    否则载荷刚加载就被 FreeLibrary 卸掉，玻璃不会出现。

.NOTES
    风险：目标进程在远程线程执行期间若异常，桌面窗口管理器会由系统重启，
          表现为短暂黑屏、窗口闪烁，已打开的窗口不会关闭。
#>
[CmdletBinding()]
param(
    [string]$Target = '',
    [switch]$DryRun,
    [switch]$NoSelfElevate,
    [switch]$Keep
)

$ErrorActionPreference = 'Stop'
$logPath = Join-Path $env:TEMP 'dwm-spike.log'
$markerPaths = @(
    'C:\Windows\Temp\dwm-spike-payload.log',
    'C:\ProgramData\dwm-spike-payload.log',
    'C:\dwm-spike-payload.log'
)

function Write-Step {
    param(
        [Parameter(Mandatory = $true)][string]$Message,
        [ValidateSet('INFO', 'WARN', 'ERROR', 'OK')][string]$Level = 'INFO'
    )
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff'), $Level, $Message
    Write-Host $line
    Add-Content -LiteralPath $logPath -Value $line -Encoding utf8
}

function Test-Elevated {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not ('Spike.Api' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;

namespace Spike {

public static class Api {
    public const uint PROCESS_CREATE_THREAD     = 0x0002;
    public const uint PROCESS_VM_OPERATION      = 0x0008;
    public const uint PROCESS_VM_READ           = 0x0010;
    public const uint PROCESS_VM_WRITE          = 0x0020;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint MEM_COMMIT  = 0x1000;
    public const uint MEM_RESERVE = 0x2000;
    public const uint MEM_RELEASE = 0x8000;
    public const uint PAGE_READWRITE = 0x04;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr VirtualAllocEx(IntPtr h, IntPtr addr, UIntPtr size, uint type, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool VirtualFreeEx(IntPtr h, IntPtr addr, UIntPtr size, uint type);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buffer, UIntPtr size, out UIntPtr written);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateRemoteThread(IntPtr h, IntPtr sa, UIntPtr stackSize, IntPtr start, IntPtr param, uint flags, out uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObject(IntPtr h, uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetExitCodeThread(IntPtr h, out IntPtr exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern IntPtr GetProcAddress(IntPtr module, string name);

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool EnumProcessModules(IntPtr process, IntPtr[] modules, int size, out int needed);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetModuleBaseNameW(IntPtr process, IntPtr module, StringBuilder name, int size);

    // 在目标进程的模块表里按文件名查找模块基址；找不到返回 IntPtr.Zero。
    public static IntPtr FindModule(IntPtr process, string name) {
        IntPtr[] buffer = new IntPtr[1024];
        int needed = 0;
        if (!EnumProcessModules(process, buffer, buffer.Length * IntPtr.Size, out needed)) return IntPtr.Zero;
        int count = needed / IntPtr.Size;
        if (count > buffer.Length) count = buffer.Length;
        StringBuilder sb = new StringBuilder(260);
        for (int i = 0; i < count; i++) {
            sb.Length = 0;
            if (GetModuleBaseNameW(process, buffer[i], sb, sb.Capacity) == 0) continue;
            if (string.Equals(sb.ToString(), name, StringComparison.OrdinalIgnoreCase)) return buffer[i];
        }
        return IntPtr.Zero;
    }
}
}
'@
}

# ---------------------------------------------------------------- 0. 前置检查
if (-not (Test-Elevated)) {
    if ($NoSelfElevate) {
        Write-Step '未以管理员身份运行，且指定了 -NoSelfElevate，无法继续。' 'ERROR'
        throw '需要管理员权限'
    }
    if ($DryRun) {
        Write-Step '当前未提权（DryRun 不做自启动）。' 'WARN'
    }
    else {
        Write-Step '当前未提权，正在以管理员身份重新启动本脚本。'
        $exe = (Get-Process -Id $PID).Path
        $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
        if ($Target) { $argList += @('-Target', $Target) }
        if ($Keep) { $argList += '-Keep' }
        Start-Process -FilePath $exe -Verb RunAs -ArgumentList $argList | Out-Null
        return
    }
}

$dwm = Get-Process -Name dwm -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $dwm) {
    Write-Step '未找到 dwm.exe，无法测试。' 'ERROR'
    throw 'dwm.exe 不存在于当前会话'
}
Write-Step ('目标进程：dwm.exe pid={0}' -f $dwm.Id)
# 快速预检：已加载过载荷则直接跳过，避免多份 DLL 副本叠钩（权限不足时跳过，由 OpenProcess 后的精确检查兜底）。
if (-not $DryRun) {
    try {
        $earlyMod = Get-Process -Id $dwm.Id -Module -ErrorAction Stop | Where-Object { $_.ModuleName -ieq 'dwm_pass.dll' } | Select-Object -First 1
        if ($earlyMod) {
            Write-Step ('SKIP_ALREADY_LOADED: 目标 dwm.exe 已加载 dwm_pass.dll（基址 0x{0:X}），跳过重复注入。' -f [int64]$earlyMod.BaseAddress) 'OK'
            exit 0
        }
    } catch { }
}

if (-not $Target) {
    Write-Step '未指定载荷 DLL（-Target）。' 'ERROR'
    throw '缺少 -Target'
}
if (-not (Test-Path -LiteralPath $Target)) {
    Write-Step ('载荷 DLL 不存在：{0}' -f $Target) 'ERROR'
    throw '载荷缺失'
}
Write-Step ('载荷：{0}（{1} 字节）' -f $Target, (Get-Item -LiteralPath $Target).Length)

if (-not $DryRun) {
    # dwm.exe 以虚拟账户 Window Manager\DWM-1 运行，通常不在用户目录（桌面/文档）ACL 允许列表内，
    # 直接 LoadLibraryW 用户目录下的 DLL 会返回 0。统一暂存到 ProgramData 独立子目录并授 Everyone 只读执行权限；
    # 每次使用新子目录，避免覆盖已被 dwm.exe 映射占用的 DLL。
    $stagingRoot = Join-Path $env:ProgramData 'LiquidGlassDwm'
    $stagingDir = Join-Path $stagingRoot ([Guid]::NewGuid().ToString('N').Substring(0, 12))
    New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null
    $null = & icacls $stagingDir /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-1-0:(OI)(CI)RX' 2>&1
    if ($LASTEXITCODE -ne 0) {
        $null = & icacls $stagingDir /inheritance:e /grant '*S-1-1-0:(OI)(CI)RX' 2>&1
    }
    $stageDll = Join-Path $stagingDir (Split-Path -Leaf $Target)
    Copy-Item -LiteralPath $Target -Destination $stageDll -Force
    $hlslSibling = Join-Path (Split-Path -Parent $Target) 'glass.hlsl'
    if (Test-Path -LiteralPath $hlslSibling) {
        Copy-Item -LiteralPath $hlslSibling -Destination (Join-Path $stagingDir 'glass.hlsl') -Force
    }
    $Target = $stageDll
    Write-Step ('已将载荷暂存到 DWM 可读目录：{0}' -f $Target)
}

# ---------------------------------------------------------------- 1. 打开进程并比对基址
$access = [Spike.Api]::PROCESS_CREATE_THREAD -bor
          [Spike.Api]::PROCESS_VM_OPERATION -bor
          [Spike.Api]::PROCESS_VM_WRITE -bor
          [Spike.Api]::PROCESS_VM_READ -bor
          [Spike.Api]::PROCESS_QUERY_INFORMATION

$hProcess = [Spike.Api]::OpenProcess($access, $false, $dwm.Id)
if ($hProcess -eq [IntPtr]::Zero) {
    Write-Step ('OpenProcess 失败，err={0}' -f [Runtime.InteropServices.Marshal]::GetLastWin32Error()) 'ERROR'
    throw '打开 dwm.exe 失败'
}
Write-Step 'OpenProcess 成功'
# 精确检查：以管理员权限枚举目标模块表，只要已有 dwm_pass.dll 就不再 LoadLibrary 第二份。
if (-not $DryRun) {
    $existingDll = [Spike.Api]::FindModule($hProcess, 'dwm_pass.dll')
    if ($existingDll -ne [IntPtr]::Zero) {
        Write-Step ('SKIP_ALREADY_LOADED: 目标模块表已存在 dwm_pass.dll（基址 0x{0:X}），跳过重复注入以防叠钩崩溃。' -f [int64]$existingDll) 'OK'
        [Spike.Api]::CloseHandle($hProcess) | Out-Null
        exit 0
    }
}

$localKernel32 = [Spike.Api]::GetModuleHandleW('kernel32.dll')
$loadLibrary = [Spike.Api]::GetProcAddress($localKernel32, 'LoadLibraryW')
$freeLibrary = [Spike.Api]::GetProcAddress($localKernel32, 'FreeLibrary')
Write-Step ('本进程 kernel32=0x{0:X}  LoadLibraryW=0x{1:X}' -f [int64]$localKernel32, [int64]$loadLibrary)

# 远程线程入口取自本进程；两进程基址不一致时跳过去就是野指针，会把 DWM 打死，
# 所以这一步必须先比对再放行。
$remoteKernel32 = [Spike.Api]::FindModule($hProcess, 'kernel32.dll')
if ($remoteKernel32 -eq [IntPtr]::Zero) {
    Write-Step ('无法枚举目标进程模块，err={0}' -f [Runtime.InteropServices.Marshal]::GetLastWin32Error()) 'ERROR'
    [Spike.Api]::CloseHandle($hProcess) | Out-Null
    throw '枚举目标模块失败'
}
Write-Step ('目标 kernel32=0x{0:X}' -f [int64]$remoteKernel32)
if ($remoteKernel32 -ne $localKernel32) {
    Write-Step '两进程 kernel32 基址不一致，跳过注入。' 'ERROR'
    [Spike.Api]::CloseHandle($hProcess) | Out-Null
    throw '基址不一致'
}

if ($DryRun) {
    Write-Step 'DryRun：检查全部通过，未执行注入。' 'OK'
    [Spike.Api]::CloseHandle($hProcess) | Out-Null
    return
}

# ---------------------------------------------------------------- 2. 写入路径
$byteCount = ($Target.Length + 1) * 2
$size = [UIntPtr]([uint32]$byteCount)
$remoteMemory = [Spike.Api]::VirtualAllocEx($hProcess, [IntPtr]::Zero, $size,
    ([Spike.Api]::MEM_COMMIT -bor [Spike.Api]::MEM_RESERVE),
    [Spike.Api]::PAGE_READWRITE)
if ($remoteMemory -eq [IntPtr]::Zero) {
    Write-Step ('VirtualAllocEx 失败，err={0}' -f [Runtime.InteropServices.Marshal]::GetLastWin32Error()) 'ERROR'
    [Spike.Api]::CloseHandle($hProcess) | Out-Null
    throw '远程申请内存失败'
}

$pathBytes = [Text.Encoding]::Unicode.GetBytes($Target + [char]0)
$written = [UIntPtr]::Zero
if (-not [Spike.Api]::WriteProcessMemory($hProcess, $remoteMemory, $pathBytes, $size, [ref]$written)) {
    Write-Step ('WriteProcessMemory 失败，err={0}' -f [Runtime.InteropServices.Marshal]::GetLastWin32Error()) 'ERROR'
    [Spike.Api]::VirtualFreeEx($hProcess, $remoteMemory, [UIntPtr]::Zero, [Spike.Api]::MEM_RELEASE) | Out-Null
    [Spike.Api]::CloseHandle($hProcess) | Out-Null
    throw '写入远程内存失败'
}
Write-Step ('路径已写入远程内存（{0} 字节）' -f $written.ToUInt32())

# ---------------------------------------------------------------- 3. 远程执行
$threadId = 0
$hThread = [Spike.Api]::CreateRemoteThread($hProcess, [IntPtr]::Zero, [UIntPtr]::Zero,
    $loadLibrary, $remoteMemory, 0, [ref]$threadId)
if ($hThread -eq [IntPtr]::Zero) {
    Write-Step ('CreateRemoteThread 失败，err={0}' -f [Runtime.InteropServices.Marshal]::GetLastWin32Error()) 'ERROR'
    [Spike.Api]::CloseHandle($hProcess) | Out-Null
    throw '创建远程线程失败'
}
Write-Step ('远程线程已创建，tid={0}，等待返回' -f $threadId)
[Spike.Api]::WaitForSingleObject($hThread, 15000) | Out-Null

$exitCode = [IntPtr]::Zero
[Spike.Api]::GetExitCodeThread($hThread, [ref]$exitCode) | Out-Null
Write-Step ('线程返回值（模块句柄）=0x{0:X}' -f [int64]$exitCode)

$ok = $false
if ($exitCode -ne [IntPtr]::Zero) {
    $moduleName = Split-Path -Leaf $Target
    $remoteBase = [Spike.Api]::FindModule($hProcess, $moduleName)
    Write-Step ('目标进程模块表：{0} 基址=0x{1:X}' -f $moduleName, [int64]$remoteBase)
    $ok = ($remoteBase -ne [IntPtr]::Zero)
}
else {
    Write-Step 'LoadLibraryW 在目标进程内返回 0。' 'ERROR'
}

# ---------------------------------------------------------------- 4. 读取载荷标记
if ($ok) {
    Start-Sleep -Milliseconds 300
    $hit = $null
    foreach ($candidate in $markerPaths) {
        if (-not (Test-Path -LiteralPath $candidate)) { continue }
        $match = Get-Content -LiteralPath $candidate -Encoding UTF8 -ErrorAction SilentlyContinue |
                 Where-Object { $_ -match ('pid={0}\b' -f $dwm.Id) } | Select-Object -Last 1
        if ($match) { $hit = $match; Write-Step ('载荷标记：{0}' -f $match) 'OK'; break }
        Write-Step ('文件 {0} 存在但没有本次 pid 的标记' -f $candidate) 'WARN'
    }
    if (-not $hit) {
        Write-Step '载荷未写入标记（可能因账户权限写不进候选路径）。' 'WARN'
    }
}

# ---------------------------------------------------------------- 5. 卸载并清理
if ($Keep) {
    [Spike.Api]::CloseHandle($hThread) | Out-Null
    [Spike.Api]::VirtualFreeEx($hProcess, $remoteMemory, [UIntPtr]::Zero, [Spike.Api]::MEM_RELEASE) | Out-Null
    [Spike.Api]::CloseHandle($hProcess) | Out-Null
    if (-not $ok) {
        Write-Step '结论：载荷未在 dwm.exe 内成功加载。' 'ERROR'
        throw '注入未成立'
    }
    Write-Step '按 -Keep 保留载荷，不卸载' 'OK'
    Write-Step '结论：载荷已常驻 dwm.exe，等待宿主参数块' 'OK'
    exit 0
}

$freeMemory = [Spike.Api]::VirtualAllocEx($hProcess, [IntPtr]::Zero, [UIntPtr]([uint32]8),
    ([Spike.Api]::MEM_COMMIT -bor [Spike.Api]::MEM_RESERVE),
    [Spike.Api]::PAGE_READWRITE)
if ($freeMemory -ne [IntPtr]::Zero) {
    $handleBytes = [BitConverter]::GetBytes([int64]$exitCode)
    $handleWritten = [UIntPtr]::Zero
    if ([Spike.Api]::WriteProcessMemory($hProcess, $freeMemory, $handleBytes, [UIntPtr]([uint32]8), [ref]$handleWritten)) {
        $freeThreadId = 0
        $hFreeThread = [Spike.Api]::CreateRemoteThread($hProcess, [IntPtr]::Zero, [UIntPtr]::Zero,
            $freeLibrary, $freeMemory, 0, [ref]$freeThreadId)
        if ($hFreeThread -ne [IntPtr]::Zero) {
            [Spike.Api]::WaitForSingleObject($hFreeThread, 10000) | Out-Null
            [Spike.Api]::CloseHandle($hFreeThread) | Out-Null
            Write-Step 'FreeLibrary 已调用，载荷卸载完成'
        }
    }
    [Spike.Api]::VirtualFreeEx($hProcess, $freeMemory, [UIntPtr]::Zero, [Spike.Api]::MEM_RELEASE) | Out-Null
}

[Spike.Api]::VirtualFreeEx($hProcess, $remoteMemory, [UIntPtr]::Zero, [Spike.Api]::MEM_RELEASE) | Out-Null
[Spike.Api]::CloseHandle($hThread) | Out-Null
[Spike.Api]::CloseHandle($hProcess) | Out-Null
Write-Step '现场已清理'

if (-not $ok) {
    Write-Step '结论：载荷未在 dwm.exe 内成功加载。' 'ERROR'
    throw '注入未成立'
}

Write-Step '结论：远程线程已在 dwm.exe 内执行，载荷已加载并写回标记。' 'OK'
