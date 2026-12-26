[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Target,
    [Parameter(Mandatory = $true)][string]$OutFile,
    [switch]$NoSelfElevate
)

# Read-only capability check for DWM payload injection.
# Uses OpenProcess + VirtualAllocEx (immediately freed) + module base comparison ONLY.
# Never calls WriteProcessMemory or CreateRemoteThread.
# Pure ASCII on purpose: Windows PowerShell 5.1 mis-decodes UTF-8-no-BOM non-ASCII scripts.

$ErrorActionPreference = 'Continue'

# Hide own console window immediately (covers ShellExecute runas elevation and Windows Terminal hosting).
try {
    if (-not ('DwmCap.ConsoleHider' -as [type])) {
        Add-Type -Namespace DwmCap -Name ConsoleHider -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
public static extern System.IntPtr GetConsoleWindow();
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool ShowWindow(System.IntPtr hWnd, int nCmdShow);
'@
    }
    $conHwnd = [DwmCap.ConsoleHider]::GetConsoleWindow()
    if ($conHwnd -ne [System.IntPtr]::Zero) { [void][DwmCap.ConsoleHider]::ShowWindow($conHwnd, 0) }
} catch { }

$result = [ordered]@{
    elevated = $false
    dwmFound = $false
    dwmPid = 0
    dwmSessionId = -1
    openProcessOk = $false
    openProcessErr = 0
    kernel32Match = $false
    localKernel32 = '0x0'
    remoteKernel32 = '0x0'
    moduleEnumOk = $false
    moduleCount = 0
    allocOk = $false
    allocErr = 0
    errorMessage = ''
}

function Save-Result {
    $dir = Split-Path -Parent $OutFile
    if ($dir -and -not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
    }
    $json = $result | ConvertTo-Json -Depth 4
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($OutFile, $json, $utf8NoBom)
}

try {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($id)
    $result.elevated = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
} catch {
    $result.errorMessage = $_.Exception.Message
}

if (-not $result.elevated) {
    if (-not $result.errorMessage) { $result.errorMessage = 'Administrator token required.' }
    Save-Result
    exit 2
}

# Same proven P/Invoke declarations as dwm-spike.ps1 (namespace-qualified type guard).
if (-not ('DwmCap.Api' -as [type])) {
    try {
        Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;

namespace DwmCap {

public static class Api {
    public const uint PROCESS_CREATE_THREAD     = 0x0002;
    public const uint PROCESS_VM_OPERATION      = 0x0008;
    public const uint PROCESS_VM_READ           = 0x0010;
    public const uint PROCESS_VM_WRITE          = 0x0020;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr VirtualAllocEx(IntPtr h, IntPtr addr, UIntPtr size, uint type, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool VirtualFreeEx(IntPtr h, IntPtr addr, UIntPtr size, uint type);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr GetModuleHandleW(string name);

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool EnumProcessModules(IntPtr process, IntPtr[] modules, int size, out int needed);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetModuleBaseNameW(IntPtr process, IntPtr module, StringBuilder name, int size);

    public static IntPtr OpenProcessChecked(uint access, int pid, out uint err) {
        IntPtr h = OpenProcess(access, false, pid);
        err = (h == IntPtr.Zero) ? (uint)Marshal.GetLastWin32Error() : 0;
        return h;
    }

    public static bool TestAlloc(IntPtr h, out uint err) {
        IntPtr mem = VirtualAllocEx(h, IntPtr.Zero, new UIntPtr((uint)128), 0x3000, 0x04);
        if (mem == IntPtr.Zero) {
            err = (uint)Marshal.GetLastWin32Error();
            return false;
        }
        VirtualFreeEx(h, mem, UIntPtr.Zero, 0x8000);
        err = 0;
        return true;
    }

    public static IntPtr FindModule(IntPtr process, string name, out int count, out bool enumOk) {
        IntPtr[] buffer = new IntPtr[1024];
        int needed = 0;
        enumOk = EnumProcessModules(process, buffer, buffer.Length * IntPtr.Size, out needed);
        count = 0;
        if (!enumOk) return IntPtr.Zero;
        count = needed / IntPtr.Size;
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
'@ -ErrorAction Stop
    } catch {
        $result.errorMessage = 'Add-Type failed: ' + $_.Exception.Message
        Save-Result
        exit 2
    }
}

$curSession = (Get-Process -Id $PID).SessionId
$allDwm = @(Get-Process -Name dwm -ErrorAction SilentlyContinue)
$sessionDwm = @($allDwm | Where-Object { $_.SessionId -eq $curSession })
$dwm = $null
if ($sessionDwm.Count -gt 0) { $dwm = $sessionDwm[0] } elseif ($allDwm.Count -gt 0) { $dwm = $allDwm[0] }

if ($null -eq $dwm) {
    $result.errorMessage = 'dwm.exe process not found.'
    Save-Result
    exit 2
}

$result.dwmFound = $true
$result.dwmPid = [int]$dwm.Id
$result.dwmSessionId = [int]$dwm.SessionId

$access = [DwmCap.Api]::PROCESS_CREATE_THREAD -bor
          [DwmCap.Api]::PROCESS_VM_OPERATION -bor
          [DwmCap.Api]::PROCESS_VM_WRITE -bor
          [DwmCap.Api]::PROCESS_VM_READ -bor
          [DwmCap.Api]::PROCESS_QUERY_INFORMATION

$openErr = [uint32]0
$hProcess = [DwmCap.Api]::OpenProcessChecked([uint32]$access, [int]$dwm.Id, [ref]$openErr)
if ($null -eq $hProcess -or $hProcess -eq [IntPtr]::Zero) {
    $result.openProcessErr = [int]$openErr
    $result.errorMessage = "OpenProcess failed, Win32 error $openErr"
    Save-Result
    exit 2
}

try {
    $result.openProcessOk = $true

    $allocErr = [uint32]0
    $result.allocOk = [bool][DwmCap.Api]::TestAlloc($hProcess, [ref]$allocErr)
    $result.allocErr = [int]$allocErr
    if (-not $result.allocOk) {
        $result.errorMessage = "VirtualAllocEx failed, Win32 error $allocErr"
    }

    $localKernel32 = [DwmCap.Api]::GetModuleHandleW('kernel32.dll')
    $result.localKernel32 = ('0x{0:X}' -f $localKernel32.ToInt64())

    $modCount = 0
    $enumOk = $false
    $remoteKernel32 = [DwmCap.Api]::FindModule($hProcess, 'kernel32.dll', [ref]$modCount, [ref]$enumOk)
    $result.moduleCount = $modCount
    $result.moduleEnumOk = [bool]$enumOk
    $result.remoteKernel32 = ('0x{0:X}' -f $remoteKernel32.ToInt64())
    $result.kernel32Match = ($null -ne $remoteKernel32 -and $remoteKernel32 -ne [IntPtr]::Zero -and $remoteKernel32 -eq $localKernel32)
} finally {
    [void][DwmCap.Api]::CloseHandle($hProcess)
}

$ok = $result.openProcessOk -and $result.allocOk -and $result.kernel32Match
Save-Result
if ($ok) { exit 0 } else { exit 2 }
