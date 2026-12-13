#Requires -Version 5.1
<#
.SYNOPSIS
    解析 dwmcore.dll 的公开符号，输出合成/呈现相关函数名与其 RVA。

.DESCRIPTION
    仅做只读分析，不注入、不挂钩：
      1. 用符号服务器（msdl.microsoft.com）下载与本机 dwmcore.dll 匹配的 PDB；
      2. 枚举若干关键字命中的函数符号；
      3. 打印 名称 + RVA（相对模块基址），供后续在 dwm 进程内 base+RVA 定位。
    目的是确认「能不能靠公开符号稳定定位 dwmcore 内部函数」，这是挂钩方案的前置条件。

.PARAMETER Masks
    符号名通配符，默认覆盖合成、呈现、帧、视觉树四个方向。

.PARAMETER MaxPerMask
    每个通配符最多打印多少条，防止刷屏。
#>
[CmdletBinding()]
param(
    [string[]]$Masks = @('*Composit*', '*Present*', '*Frame*', '*Render*'),
    [int]$MaxPerMask = 40
)

$ErrorActionPreference = 'Stop'
$modulePath = Join-Path $env:SystemRoot 'System32\dwmcore.dll'
$cacheDir = 'C:\dwm-sym'

function Write-Out {
    param([string]$Message)
    Write-Host $Message
    Add-Content -LiteralPath $outFile -Value $Message -Encoding utf8
}

$outDir = Join-Path (Get-Location).Path 'out'
New-Item -ItemType Directory -Force $outDir | Out-Null
$outFile = Join-Path $outDir 'dwm-symbols.txt'
Set-Content -LiteralPath $outFile -Value '' -Encoding utf8

if (-not (Test-Path -LiteralPath $modulePath)) {
    throw "找不到 dwmcore.dll：$modulePath"
}
Write-Out ('dwmcore.dll = {0}（{1} 字节）' -f $modulePath, (Get-Item $modulePath).Length)

# dbghelp 走符号服务器需要同目录的 symsrv.dll；系统目录通常没有，
# 优先用 Windows SDK 调试工具里的那一套。
$candidates = @(
    (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Debuggers\x64'),
    (Join-Path $env:ProgramFiles 'Windows Kits\10\Debuggers\x64')
)
$debuggerDir = $candidates | Where-Object { Test-Path (Join-Path $_ 'dbghelp.dll') } | Select-Object -First 1

$workDir = Join-Path $env:TEMP 'dwm-sym-host'
New-Item -ItemType Directory -Force $workDir | Out-Null

if ($debuggerDir) {
    Copy-Item (Join-Path $debuggerDir 'dbghelp.dll') $workDir -Force
    if (Test-Path (Join-Path $debuggerDir 'symsrv.dll')) {
        Copy-Item (Join-Path $debuggerDir 'symsrv.dll') $workDir -Force
    }
    Write-Out ('dbghelp 来源：{0}' -f $debuggerDir)
}
else {
    Copy-Item (Join-Path $env:SystemRoot 'System32\dbghelp.dll') $workDir -Force
    $symsrv = Join-Path $env:SystemRoot 'System32\symsrv.dll'
    if (Test-Path $symsrv) { Copy-Item $symsrv $workDir -Force }
    Write-Out '未找到 Windows Kits 调试工具，退回系统目录的 dbghelp.dll'
}
Write-Out ('symsrv 存在：{0}' -f (Test-Path (Join-Path $workDir 'symsrv.dll')))

$dbghelp = Join-Path $workDir 'dbghelp.dll'
[void][System.Runtime.InteropServices.NativeLibrary]::Load($dbghelp)

if (-not ('Sym.Api' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace Sym {

public delegate bool EnumSymCallback(string name, ulong address, uint size, IntPtr context);

public static class Api {
    [DllImport("dbghelp.dll", SetLastError = true)]
    public static extern bool SymInitialize(IntPtr process, string searchPath, bool invade);

    [DllImport("dbghelp.dll", SetLastError = true)]
    public static extern uint SymSetOptions(uint options);

    [DllImport("dbghelp.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern bool SymSetSearchPath(IntPtr process, string searchPath);

    [DllImport("dbghelp.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern ulong SymLoadModuleEx(IntPtr process, IntPtr file, string imageName, string moduleName,
                                              ulong baseOfDll, uint dllSize, IntPtr data, uint flags);

    [DllImport("dbghelp.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern bool SymEnumSymbols(IntPtr process, ulong baseOfDll, string mask, EnumSymCallback callback, IntPtr context);

    [DllImport("dbghelp.dll", SetLastError = true)]
    public static extern ulong SymGetModuleBase64(IntPtr process, ulong address);

    [DllImport("dbghelp.dll", SetLastError = true)]
    public static extern bool SymCleanup(IntPtr process);
}
}
'@
}

$SYMOPT_UNDNAME = 0x2
$SYMOPT_DEFERRED_LOADS = 0x4

$process = [Diagnostics.Process]::GetCurrentProcess().Handle
$symbolPath = ('srv*{0}*https://msdl.microsoft.com/download/symbols' -f $cacheDir)

[void][Sym.Api]::SymSetOptions($SYMOPT_UNDNAME -bor $SYMOPT_DEFERRED_LOADS)
if (-not [Sym.Api]::SymInitialize($process, $null, $false)) {
    throw ('SymInitialize 失败，err={0}' -f [Runtime.InteropServices.Marshal]::GetLastWin32Error())
}
[void][Sym.Api]::SymSetSearchPath($process, $symbolPath)
Write-Out ('符号路径：{0}' -f $symbolPath)

$sw = [Diagnostics.Stopwatch]::StartNew()
$script:loaded = [Sym.Api]::SymLoadModuleEx($process, [IntPtr]::Zero, $modulePath, 'dwmcore', 0, 0, [IntPtr]::Zero, 0)
$loaded = $script:loaded
if ($loaded -eq 0) {
    $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
    throw ('SymLoadModuleEx 失败，err={0}（符号下载可能被网络阻断）' -f $err)
}
$sw.Stop()
Write-Out ('符号加载完成，基址=0x{0:X}，耗时 {1:F1}s' -f $loaded, $sw.Elapsed.TotalSeconds)

$total = 0
foreach ($mask in $Masks) {
    Write-Out ''
    Write-Out ('===== 通配符 {0} =====' -f $mask)
    $script:hits = New-Object System.Collections.Generic.List[string]
    $callback = [Sym.EnumSymCallback] {
        param($name, $address, $size, $context)
        if ($address -ne 0 -and $name) {
            $rva = [uint64]$address - [uint64]$script:loaded
            $script:hits.Add(('{0}  RVA=0x{1:X}' -f $name, $rva))
        }
        return $true
    }
    $ok = [Sym.Api]::SymEnumSymbols($process, $loaded, $mask, $callback, [IntPtr]::Zero)
    if (-not $ok) {
        Write-Out ('  枚举失败，err={0}' -f [Runtime.InteropServices.Marshal]::GetLastWin32Error())
        continue
    }
    Write-Out ('  命中 {0} 条' -f $script:hits.Count)
    $total += $script:hits.Count
    foreach ($hit in ($script:hits | Select-Object -First $MaxPerMask)) { Write-Out ('  ' + $hit) }
}

[void][Sym.Api]::SymCleanup($process)
Write-Out ''
Write-Out ('合计命中符号 {0} 条' -f $total)
if ($total -eq 0) { throw '一个符号都没解析出来，符号服务器不可用或掩码不匹配' }
