# 三角复现：一个深色方块贴着玻璃中线（竖直中心与玻璃一致）匀速横穿，
# 速度从 240 px/s 逐档升到 2400 px/s，每档一来回。方块高度小于玻璃带，
# 因此「方块左/右侧中间被切掉一块」只可能来自折射采样错位，不是玻璃形状。
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$f = New-Object System.Windows.Forms.Form
$f.FormBorderStyle = 'None'
$f.ShowInTaskbar = $false
$f.StartPosition = 'Manual'
$f.Width = 160
$f.Height = 44
$f.BackColor = [System.Drawing.Color]::FromArgb(16, 16, 20)
$f.Opacity = 1.0

# 纯白描边：缺口（被玻璃背景色替换）在深色块上最显眼
$bar = New-Object System.Windows.Forms.Panel
$bar.Width = 160
$bar.Height = 2
$bar.BackColor = [System.Drawing.Color]::White
$bar.Location = New-Object System.Drawing.Point(0, 21)
$f.Controls.Add($bar)

$f.Show()

# 玻璃带在屏幕顶部居中（2228×380 的玻璃窗口，带高 64px，中心 y≈185）。
# 把方块的竖直中心对齐到玻璃带中心，左右横穿整屏。
$centerY = 163
$sw = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width
$speeds = @(240, 480, 960, 1600, 2400)
$log = $env:MOVER_LOG
foreach ($spd in $speeds) {
    foreach ($dir in @(1, -1)) {
        $x = $(if ($dir -gt 0) { -160.0 } else { [double]$sw })
        $t0 = [DateTime]::Now
        $step = $spd * 0.016 * $dir
        while (($dir -gt 0 -and $x -lt $sw) -or ($dir -lt 0 -and $x -gt -160)) {
            $x += $step
            $f.Location = New-Object System.Drawing.Point([int]$x, $centerY)
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 16
        }
        if ($log) { Add-Content $log ("speed=$spd dir=$dir elapsed=" + ([DateTime]::Now - $t0).TotalSeconds) }
    }
}
$f.Close()
