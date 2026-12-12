# 点击穿透验证：在玻璃窗口覆盖的区域内放一个普通窗口，若点击能落到它身上，
# 说明玻璃窗口没有吞掉鼠标。玻璃窗口铺满屏幕顶部一整条，普通窗口位于其下方。
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -Namespace U32Probe -Name Pr -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
'@

$form = New-Object System.Windows.Forms.Form
$form.FormBorderStyle = 'None'
$form.StartPosition = 'Manual'
$form.Location = New-Object System.Drawing.Point(300, 220)
$form.Size = New-Object System.Drawing.Size(700, 400)
$form.BackColor = [System.Drawing.Color]::SeaGreen
$form.TopMost = $false
$script:clicks = 0
$form.Add_Click({ $script:clicks++ })
$form.Show()
[System.Windows.Forms.Application]::DoEvents()
Start-Sleep -Milliseconds 800

function Send-Click([int]$x, [int]$y) {
    [U32Probe.Pr]::SetCursorPos($x, $y) | Out-Null
    Start-Sleep -Milliseconds 200
    [U32Probe.Pr]::mouse_event(0x0002, 0, 0, 0, [UIntPtr]::Zero)
    [U32Probe.Pr]::mouse_event(0x0004, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 400
    [System.Windows.Forms.Application]::DoEvents()
}

# 对照组：把探针窗口移到玻璃带之外（屏幕下部），确认探针本身能收到点击
$form.Location = New-Object System.Drawing.Point(300, 700)
[System.Windows.Forms.Application]::DoEvents()
Start-Sleep -Milliseconds 500
$before = $script:clicks
Send-Click 650 900
$outside = $script:clicks - $before

# 实验组：把探针窗口移回玻璃带内，点击必须同样落到它身上
$form.Location = New-Object System.Drawing.Point(300, 220)
[System.Windows.Forms.Application]::DoEvents()
Start-Sleep -Milliseconds 500
$before = $script:clicks
Send-Click 650 400
$inGlass = $script:clicks - $before

$form.Close()
Write-Host "clickprobe: 玻璃带外命中=$outside，玻璃带内命中=$inGlass"
if ($outside -lt 1) {
    Write-Host "FAIL: 对照组未命中，探针本身不可信"
    exit 2
}
if ($inGlass -lt 1) {
    Write-Host "FAIL: 玻璃带内的点击被玻璃窗口吞掉"
    exit 1
}
Write-Host "PASS: 玻璃带内点击已穿透到下层窗口"
exit 0
