[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Target,
    [Parameter(Mandatory = $true)][string]$OutFile,
    [switch]$NoSelfElevate
)

# Read-only capability check for DWM payload injection.
# Performs OpenProcess + VirtualAllocEx (immediately freed) + module base comparison ONLY.
# Never writes DLL paths and never calls CreateRemoteThread.
# Pure ASCII by design: Windows PowerShell 5.1 mis-decodes UTF-8-no-BOM non-ASCII scripts.

$ErrorActionPreference = 'Continue'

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

$src = @"
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class DwmCapNative {
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern bool EnumProcessModules(IntPtr hProcess, [Out] IntPtr[] lphModule, uint cb, out uint lpcbNeeded);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint GetModuleBaseNameW(IntPtr hProcess, IntPtr hModule, StringBuilder lpBaseName, uint nSize);
}
"@

try {
    Add-Type -TypeDefinition $src -ErrorAction Stop
} catch {
    # Type may already exist if invoked in-process
}

$rights = 0x0002 -bor 0x0008 -bor 0x0020 -bor 0x0010 -bor 0x0400
$h = [DwmCapNative]::OpenProcess([uint32]$rights, $false, [uint32]$dwm.Id)
if ($h -eq [IntPtr]::Zero) {
    $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
    $result.openProcessErr = [int]$err
    $result.errorMessage = "OpenProcess failed, Win32 error $err"
    Save-Result
    exit 2
}

try {
    $result.openProcessOk = $true

    $mem = [DwmCapNative]::VirtualAllocEx($h, [IntPtr]::Zero, [UIntPtr]128, [uint32]0x3000, [uint32]0x04)
    if ($mem -ne [IntPtr]::Zero) {
        $result.allocOk = $true
        [void][DwmCapNative]::VirtualFreeEx($h, $mem, [UIntPtr]::Zero, [uint32]0x8000)
    } else {
        $result.allocErr = [int][Runtime.InteropServices.Marshal]::GetLastWin32Error()
        $result.errorMessage = "VirtualAllocEx failed, Win32 error $($result.allocErr)"
    }

    $local = [DwmCapNative]::GetModuleHandleW('kernel32.dll')
    $result.localKernel32 = ('0x{0:X}' -f $local.ToInt64())

    $modules = New-Object IntPtr[] 1024
    $needed = [uint32]0
    if ([DwmCapNative]::EnumProcessModules($h, $modules, [uint32]($modules.Length * 8), [ref]$needed)) {
        $count = [Math]::Min([int]($needed / 8), $modules.Length)
        for ($i = 0; $i -lt $count; $i++) {
            $sb = New-Object System.Text.StringBuilder 512
            [void][DwmCapNative]::GetModuleBaseNameW($h, $modules[$i], $sb, 512)
            if ($sb.ToString() -ieq 'kernel32.dll') {
                $result.remoteKernel32 = ('0x{0:X}' -f $modules[$i].ToInt64())
                $result.kernel32Match = ($modules[$i] -eq $local)
                break
            }
        }
    } else {
        $result.errorMessage = "EnumProcessModules failed, Win32 error $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
    }
} finally {
    [void][DwmCapNative]::CloseHandle($h)
}

$ok = $result.openProcessOk -and $result.allocOk -and $result.kernel32Match
Save-Result
if ($ok) { exit 0 } else { exit 2 }
