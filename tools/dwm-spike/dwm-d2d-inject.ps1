[CmdletBinding()]
param(
    [ValidateSet('inject', 'unload', 'status')]
    [string]$Action = 'status',
    [string]$DllPath = '',
    [int]$DwmPid = 0,
    [string]$ResultFile = ''
)

$ErrorActionPreference = 'Stop'

function Write-Result($obj) {
    $json = $obj | ConvertTo-Json -Depth 4
    if ($ResultFile) { [IO.File]::WriteAllText($ResultFile, $json, [Text.Encoding]::UTF8) }
    $json | Write-Output
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $outFile = Join-Path $env:TEMP ('dwm-d2d-admin-' + [Guid]::NewGuid().ToString('N') + '.json')
    $scriptPath = $MyInvocation.MyCommand.Path
    $args = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$scriptPath`" -Action $Action -ResultFile `"$outFile`""
    if ($DllPath) { $args += " -DllPath `"$DllPath`"" }
    if ($DwmPid -ne 0) { $args += " -DwmPid $DwmPid" }
    $p = Start-Process -FilePath 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -Verb runas -ArgumentList $args -PassThru -Wait -WindowStyle Hidden
    if (Test-Path $outFile) {
        $txt = [IO.File]::ReadAllText($outFile)
        Remove-Item $outFile -Force -ErrorAction SilentlyContinue
        $txt | Write-Output
        if ($ResultFile) { [IO.File]::WriteAllText($ResultFile, $txt, [Text.Encoding]::UTF8) }
        return
    }
    Write-Result @{ ok = $false; error = "elevated process exited code $($p.ExitCode) without result" }
    return
}

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class DwmRemote {
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr VirtualAllocEx(IntPtr proc, IntPtr addr, UIntPtr size, uint allocType, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool VirtualFreeEx(IntPtr proc, IntPtr addr, UIntPtr size, uint freeType);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool WriteProcessMemory(IntPtr proc, IntPtr addr, byte[] data, UIntPtr size, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr CreateRemoteThread(IntPtr proc, IntPtr attr, UIntPtr stack, IntPtr start, IntPtr param, uint flags, IntPtr tid);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetExitCodeThread(IntPtr h, out uint code);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] public static extern IntPtr GetProcAddress(IntPtr mod, string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll")] public static extern bool FreeLibrary(IntPtr mod);
    [DllImport("psapi.dll", SetLastError = true)] public static extern bool EnumProcessModulesEx(IntPtr proc, [Out] IntPtr[] mods, uint cb, out uint needed, uint filterFlag);
    [DllImport("psapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern uint GetModuleFileNameExW(IntPtr proc, IntPtr mod, StringBuilder name, uint size);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr tok);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool LookupPrivilegeValueW(string sys, string name, out LUID luid);
    [DllImport("advapi32.dll", SetLastError = true)] public static extern bool AdjustTokenPrivileges(IntPtr tok, bool disableAll, ref TOKEN_PRIVILEGES newState, uint len, IntPtr prev, IntPtr retLen);

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)]
    public struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    public static void EnableDebug() {
        IntPtr tok;
        if (OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, 0x28, out tok)) {
            LUID l;
            if (LookupPrivilegeValueW(null, "SeDebugPrivilege", out l)) {
                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = l, Attributes = 2 };
                AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            CloseHandle(tok);
        }
    }

    public static IntPtr FindModuleBase(IntPtr proc, string fileNamePart) {
        IntPtr[] mods = new IntPtr[1024];
        uint needed = 0;
        if (!EnumProcessModulesEx(proc, mods, (uint)(mods.Length * IntPtr.Size), out needed, 3)) return IntPtr.Zero;
        int count = (int)(needed / (uint)IntPtr.Size);
        for (int i = 0; i < count; i++) {
            StringBuilder sb = new StringBuilder(1024);
            if (GetModuleFileNameExW(proc, mods[i], sb, 1024) > 0) {
                if (sb.ToString().IndexOf(fileNamePart, StringComparison.OrdinalIgnoreCase) >= 0) return mods[i];
            }
        }
        return IntPtr.Zero;
    }

    public static IntPtr GetExportOffset(string dllPath, string exportName) {
        IntPtr local = LoadLibraryExW(dllPath, IntPtr.Zero, 1);
        if (local == IntPtr.Zero) throw new Exception("LoadLibraryEx failed err=" + Marshal.GetLastWin32Error());
        try {
            IntPtr fn = GetProcAddress(local, exportName);
            if (fn == IntPtr.Zero) throw new Exception("GetProcAddress failed for " + exportName);
            return new IntPtr(fn.ToInt64() - local.ToInt64());
        } finally { FreeLibrary(local); }
    }
}
'@

try {
    [DwmRemote]::EnableDebug()
    if ($DwmPid -eq 0) {
        $dp = Get-Process dwm -ErrorAction Stop | Select-Object -First 1
        $DwmPid = $dp.Id
    }
    $h = [DwmRemote]::OpenProcess(0x1F0FFF, $false, $DwmPid)
    if ($h -eq [IntPtr]::Zero) { throw "OpenProcess failed err=$([Runtime.InteropServices.Marshal]::GetLastWin32Error()) pid=$DwmPid" }
    try {
        $existing = [DwmRemote]::FindModuleBase($h, 'dwm_d2d_pass.dll')
        if ($Action -eq 'status') {
            $ci = [bool](Get-Process ClassIsland -ErrorAction SilentlyContinue)
            Write-Result @{ ok = $true; dwmPid = $DwmPid; loaded = ($existing -ne [IntPtr]::Zero); base = $existing.ToString('X'); classIslandRunning = $ci }
            return
        }
        if ($Action -eq 'unload') {
            if ($existing -eq [IntPtr]::Zero) {
                Write-Result @{ ok = $true; unloaded = $true; note = 'not loaded' }
                return
            }
            if (-not $DllPath -or -not (Test-Path $DllPath)) { throw "unload needs -DllPath pointing to matching local DLL to locate export RVA" }
            $rva = [DwmRemote]::GetExportOffset($DllPath, 'DwmD2dUnload')
            $start = [IntPtr]::new($existing.ToInt64() + $rva.ToInt64())
            $th = [DwmRemote]::CreateRemoteThread($h, [IntPtr]::Zero, [UIntPtr]::Zero, $start, [IntPtr]::Zero, 0, [IntPtr]::Zero)
            if ($th -eq [IntPtr]::Zero) { throw "CreateRemoteThread(unload) failed err=$([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
            $wr = [DwmRemote]::WaitForSingleObject($th, 15000)
            [DwmRemote]::CloseHandle($th) | Out-Null
            $gone = $false
            for ($i = 0; $i -lt 30; $i++) {
                Start-Sleep -Milliseconds 200
                if ([DwmRemote]::FindModuleBase($h, 'dwm_d2d_pass.dll') -eq [IntPtr]::Zero) { $gone = $true; break }
            }
            $dwmAlive = [bool](Get-Process -Id $DwmPid -ErrorAction SilentlyContinue)
            Write-Result @{ ok = ($gone -and $dwmAlive); unloaded = $gone; dwmAlive = $dwmAlive; waitRes = $wr }
            return
        }
        if ($Action -eq 'inject') {
            if (-not $DllPath -or -not (Test-Path $DllPath)) { throw "DllPath not found: $DllPath" }
            if ($existing -ne [IntPtr]::Zero) { throw "dwm_d2d_pass.dll already loaded at 0x$($existing.ToString('X')) - run unload first" }
            $sha = (Get-FileHash -Algorithm SHA256 $DllPath).Hash.Substring(0, 12).ToLower()
            $stageDir = "C:\ProgramData\LiquidGlassDwm\d2d\$sha"
            New-Item -ItemType Directory -Force $stageDir | Out-Null
            $stageDll = Join-Path $stageDir 'dwm_d2d_pass.dll'
            Copy-Item -LiteralPath $DllPath -Destination $stageDll -Force
            & icacls.exe $stageDir /grant '*S-1-1-0:(OI)(CI)RX' | Out-Null
            & icacls.exe $stageDll /grant '*S-1-1-0:RX' | Out-Null

            $cfg = 'C:\Windows\Temp\dwm-d2d-cfg.txt'
            if (-not (Test-Path $cfg)) { [IO.File]::WriteAllText($cfg, "mode=0`ntarget=1`ndemo=0`n", [Text.Encoding]::ASCII) }

            $bytes = [Text.Encoding]::Unicode.GetBytes($stageDll + [char]0)
            $pRemote = [DwmRemote]::VirtualAllocEx($h, [IntPtr]::Zero, [UIntPtr]::new([uint64]$bytes.Length), 0x1000, 0x04)
            if ($pRemote -eq [IntPtr]::Zero) { throw "VirtualAllocEx failed" }
            $written = [UIntPtr]::Zero
            [DwmRemote]::WriteProcessMemory($h, $pRemote, $bytes, [UIntPtr]::new([uint64]$bytes.Length), [ref]$written) | Out-Null
            $llw = [DwmRemote]::GetProcAddress([DwmRemote]::GetModuleHandleW('kernel32.dll'), 'LoadLibraryW')
            $th = [DwmRemote]::CreateRemoteThread($h, [IntPtr]::Zero, [UIntPtr]::Zero, $llw, $pRemote, 0, [IntPtr]::Zero)
            if ($th -eq [IntPtr]::Zero) { throw "CreateRemoteThread(LoadLibraryW) failed err=$([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }
            $wr = [DwmRemote]::WaitForSingleObject($th, 20000)
            [DwmRemote]::CloseHandle($th) | Out-Null
            [DwmRemote]::VirtualFreeEx($h, $pRemote, [UIntPtr]::Zero, 0x8000) | Out-Null

            $newBase = [IntPtr]::Zero
            for ($i = 0; $i -lt 25; $i++) {
                $newBase = [DwmRemote]::FindModuleBase($h, 'dwm_d2d_pass.dll')
                if ($newBase -ne [IntPtr]::Zero) { break }
                Start-Sleep -Milliseconds 200
            }
            $dwmAlive = [bool](Get-Process -Id $DwmPid -ErrorAction SilentlyContinue)
            $logHead = ''
            if (Test-Path 'C:\Windows\Temp\dwm-d2d-pass.log') {
                Start-Sleep -Milliseconds 600
                $logHead = (Get-Content 'C:\Windows\Temp\dwm-d2d-pass.log' -TotalCount 20 -ErrorAction SilentlyContinue) -join "`n"
            }
            Write-Result @{ ok = ($newBase -ne [IntPtr]::Zero -and $dwmAlive); base = $newBase.ToString('X'); dwmAlive = $dwmAlive; stageDll = $stageDll; logHead = $logHead }
            return
        }
    } finally {
        [DwmRemote]::CloseHandle($h) | Out-Null
    }
} catch {
    Write-Result @{ ok = $false; error = $_.Exception.Message; dwmPid = $DwmPid }
}
