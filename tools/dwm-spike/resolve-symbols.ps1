#Requires -Version 5.1
<#
.SYNOPSIS
    解析 dwmcore.dll 的公开符号，输出合成/呈现相关函数名与 RVA。

.DESCRIPTION
    只读分析，不注入、不挂钩：
      1. 编译 tools/dwm-spike/symdump（.NET 8，x64）；
      2. 把 Windows SDK 自带的 dbghelp.dll / symsrv.dll 放到它旁边，
         使其能走微软符号服务器下载与本机 dwmcore.dll 匹配的 PDB；
      3. 枚举若干关键字命中的函数符号，输出名称与 RVA。

    符号定位是后续挂钩方案的前置条件：如果这一步在系统更新后仍然稳定，
    挂钩才有可能做成可维护的功能；如果不能，就该在这个阶段停手。
#>
[CmdletBinding()]
param(
    [string]$Masks = '*Composit*,*Present*,*Frame*,*Render*',
    [int]$MaxPerMask = 40,
    [string]$Module = 'C:\Windows\System32\dwmcore.dll',
    [string]$OutFile = 'out\dwm-symbols.txt',
    [string]$SymDir = 'C:\dwm-sym'
)

$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
$outDir = Join-Path $root 'out'
$toolDir = Join-Path $root 'tools\dwm-spike\symdump'
$binDir = Join-Path $outDir 'symdump'
$reportPath = Join-Path $root $OutFile

New-Item -ItemType Directory -Force $outDir | Out-Null

Write-Host '===== 编译符号解析工具 ====='
dotnet build $toolDir -c Release -o $binDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "symdump 编译失败，退出码 $LASTEXITCODE" }

# dbghelp 走符号服务器必须配同目录的 symsrv.dll，系统目录通常没有这一份。
$kitsDirs = @(
    (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\Debuggers\x64'),
    (Join-Path $env:ProgramFiles 'Windows Kits\10\Debuggers\x64')
)
$kitsDir = $kitsDirs | Where-Object { Test-Path (Join-Path $_ 'dbghelp.dll') } | Select-Object -First 1

if ($kitsDir) {
    Copy-Item (Join-Path $kitsDir 'dbghelp.dll') $binDir -Force
    if (Test-Path (Join-Path $kitsDir 'symsrv.dll')) {
        Copy-Item (Join-Path $kitsDir 'symsrv.dll') $binDir -Force
    }
    Write-Host ("dbghelp 来源：{0}" -f $kitsDir)
}
else {
    Write-Host '未找到 Windows Kits 调试工具，符号服务器将不可用（仅能解析本地已有 PDB）'
}

$exe = Join-Path $binDir 'symdump.exe'
if (-not (Test-Path $exe)) { throw "未生成 symdump.exe：$exe" }

Write-Host ''
Write-Host '===== 解析符号 ====='
& $exe $Module $SymDir $Masks $MaxPerMask 2>&1 |
    Tee-Object -FilePath $reportPath
$code = $LASTEXITCODE

if (-not (Test-Path $reportPath)) { throw '没有生成符号报告' }
if ($code -ne 0) { throw "符号解析失败，退出码 $code" }
