#Requires -Version 5.1
<#
.SYNOPSIS
    注册或移除「登录时自动注入合成器载荷」的计划任务。

.DESCRIPTION
    载荷寄居在 dwm.exe 内，dwm 重启或注销后随之消失。手工注入每次都要点一次，
    这里用一个最高权限的登录触发任务把它接上：一次授权，之后重启、注销都由任务接管。

    任务本体调用 dwm-spike.ps1 的 -NoSelfElevate 分支（任务本身已是最高权限，
    再自提权会多弹一次 UAC 并破坏非交互会话）。

.PARAMETER Dll
    载荷 DLL 的绝对路径。注册时必填。

.PARAMETER Remove
    删除计划任务，不做注册。

.NOTES
    计划任务只在登录时触发。dwm 自行崩溃重启不触发，那种情况仍需手动注入。
#>
param(
    [string]$Dll = '',
    [switch]$Remove
)

$ErrorActionPreference = 'Stop'
$taskName = 'ClassIsland.LiquidGlass.DwmPayload'
$logPath = Join-Path $env:TEMP 'dwm-auto-inject.log'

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

if (-not (Test-Elevated)) {
    $exe = (Get-Process -Id $PID).Path
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath)
    if ($Dll) { $argList += @('-Dll', $Dll) }
    if ($Remove) { $argList += '-Remove' }
    Write-Step '需要管理员权限，正在提权重启本脚本。'
    Start-Process -FilePath $exe -Verb RunAs -ArgumentList $argList | Out-Null
    return
}

if ($Remove) {
    $existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if ($existing) {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
        Write-Step ("已删除计划任务 {0}" -f $taskName) 'OK'
    }
    else {
        Write-Step '计划任务不存在，无需删除'
    }
    exit 0
}

if (-not $Dll -or -not (Test-Path -LiteralPath $Dll)) {
    Write-Step ("载荷不存在：{0}" -f $Dll) 'ERROR'
    exit 1
}

$injector = Join-Path $PSScriptRoot 'dwm-spike.ps1'
if (-not (Test-Path -LiteralPath $injector)) {
    Write-Step ("注入脚本缺失：{0}" -f $injector) 'ERROR'
    exit 1
}

$arguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}" -Target "{1}" -NoSelfElevate -Keep' -f $injector, $Dll
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $arguments
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::FromMinutes(5)) -StartWhenAvailable
$principal = New-ScheduledTaskPrincipal -UserId ([Security.Principal.WindowsIdentity]::GetCurrent().Name) -RunLevel Highest

Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings `
    -Principal $principal -Force | Out-Null
Write-Step ("已注册计划任务 {0}，登录后自动注入载荷" -f $taskName) 'OK'
