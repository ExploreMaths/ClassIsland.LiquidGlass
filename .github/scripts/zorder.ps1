# 验证两件事：
# 1) 启动瞬间不会自折射——首次绘制必须发生在「玻璃窗口自身已排除出捕获」之后；
# 2) 玻璃窗口始终位于岛屿窗口之下——否则会瞬间盖住文字。
$ErrorActionPreference = 'Stop'

# 日志按天分文件，取当天最新写入的那一个。
$diagDir = Join-Path $env:LOCALAPPDATA 'ClassIsland'
$log = Get-ChildItem $diagDir -Filter 'liquidglass-diag-*.log' -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $log) { throw "找不到诊断日志：$diagDir\liquidglass-diag-*.log" }
$log = $log.FullName
$lines = Get-Content $log -Encoding UTF8
$excludeAt = ($lines | Select-String -Pattern '\[CAP\] 自身已排除' | Select-Object -First 1).LineNumber
$firstDrawAt = ($lines | Select-String -Pattern '\[DRAW\] 合成' | Select-Object -First 1).LineNumber
if (-not $excludeAt) { throw "日志里没有捕获排除生效记录" }
if (-not $firstDrawAt) { throw "日志里没有首次绘制记录" }
Write-Host "启动顺序：排除生效在第 $excludeAt 行，首次绘制在第 $firstDrawAt 行"
if ($firstDrawAt -lt $excludeAt) { throw "首次绘制早于捕获排除生效：启动瞬间会折射到自身" }

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class ZOrder {
    delegate bool EnumProc(IntPtr h, IntPtr p);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    public static void RaiseToTop(IntPtr h) { SetWindowPos(h, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); }

    public static List<string> List() {
        var result = new List<string>();
        EnumWindows((h, p) => {
            if (!IsWindowVisible(h)) return true;
            uint pid; GetWindowThreadProcessId(h, out pid);
            var sb = new StringBuilder(256); GetClassName(h, sb, 256);
            result.Add(pid + "|" + sb.ToString() + "|" + h.ToInt64());
            return true;
        }, IntPtr.Zero);
        return result;
    }
}
'@

$wins = [ZOrder]::List()
$islandProc = Get-Process | Where-Object { $_.ProcessName -like 'ClassIsland*' -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
$islandPid = if ($islandProc) { $islandProc.Id } else { 0 }
if (-not $islandPid) { throw "ClassIsland 未运行" }

$glassIndex = -1
$islandIndex = -1
for ($i = 0; $i -lt $wins.Count; $i++) {
    $parts = $wins[$i].Split('|')
    if ($parts[1] -eq 'LiquidGlassDcomp') { $glassIndex = $i }
    if ($parts[0] -eq "$islandPid" -and $islandIndex -lt 0 -and $parts[1] -ne 'LiquidGlassDcomp') { $islandIndex = $i }
}
Write-Host "z 序（0 为最上层）：玻璃=$glassIndex 岛屿=$islandIndex"
if ($glassIndex -lt 0) { throw "没找到玻璃窗口" }
if ($islandIndex -lt 0) { throw "没找到岛屿窗口" }
if ($glassIndex -lt $islandIndex) { throw "玻璃窗口位于岛屿之上：会盖住文字" }
# 主动把玻璃窗口提到最上层，模拟「被重新插入」的情况，确认插件会自动纠正回来
$glassHwnd = [IntPtr]::Zero
foreach ($w in $wins) {
    $parts = $w.Split('|')
    if ($parts[1] -eq 'LiquidGlassDcomp') { $glassHwnd = [IntPtr][int64]$parts[2] }
}
if ($glassHwnd -eq [IntPtr]::Zero) { throw "找不到玻璃窗口句柄" }
Write-Host ("玻璃窗口句柄=" + $glassHwnd)
[ZOrder]::RaiseToTop($glassHwnd)
# 100ms：远小于旧的 500ms 轮询周期，也小于典型一帧的 3 倍。此处能回到底部，
# 说明纠正来自独立的 z 序看门狗线程，而不是帧循环或轮询。
Start-Sleep -Milliseconds 100
$wins2 = [ZOrder]::List()
$glass2 = -1
$island2 = -1
for ($i = 0; $i -lt $wins2.Count; $i++) {
    $parts = $wins2[$i].Split('|')
    if ($parts[1] -eq 'LiquidGlassDcomp') { $glass2 = $i }
    if ($parts[0] -eq "$islandPid" -and $island2 -lt 0 -and $parts[1] -ne 'LiquidGlassDcomp') { $island2 = $i }
}
Write-Host "强制置顶后 z 序：玻璃=$glass2 岛屿=$island2"
if ($glass2 -lt $island2) { throw "玻璃被提到上层后没有自动回到岛屿下方" }
if (-not (($lines -join "`n") -match '\[CAP\] 窗口重排监听已装')) { throw "没有安装窗口重排监听" }
Write-Host "[ZOrder] 重排监听已安装"
if (-not (($lines -join "`n") -match '\[CAP\] z 序看门狗启动')) { throw "没有启动 z 序看门狗" }
Write-Host "[ZOrder] z 序看门狗已启动"

Write-Host "PASS: 玻璃窗口在岛屿之下，且被提到上层后 100ms 内自动回到下方"
