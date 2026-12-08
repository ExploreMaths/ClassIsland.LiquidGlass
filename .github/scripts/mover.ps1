# 滑窗：一个无边框、不置顶的小窗口，从屏幕左外匀速滑到右外再回卷。
# 岛是置顶窗口，所以它会从玻璃下面穿过去——玻璃里的内容跟不跟得上，就是这个视频要看的东西。
# 不置顶 → DD 抓屏能拍到它；玻璃窗口在玻璃里采样它。
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$f = New-Object System.Windows.Forms.Form
$f.FormBorderStyle = 'None'
$f.ShowInTaskbar = $false
$f.StartPosition = 'Manual'
$f.Width = 520
$f.Height = 320
$f.BackColor = [System.Drawing.Color]::FromArgb(24, 24, 28)
$f.Location = New-Object System.Drawing.Point(-520, 30)
$f.Opacity = 0.95

$label = New-Object System.Windows.Forms.Label
$label.Text = 'MOVER'
$label.ForeColor = [System.Drawing.Color]::White
$label.BackColor = [System.Drawing.Color]::Transparent
$label.Font = New-Object System.Drawing.Font('Segoe UI', 30, [System.Drawing.FontStyle]::Bold)
$label.AutoSize = $true
$label.Location = New-Object System.Drawing.Point(90, 60)
$f.Controls.Add($label)

$bar = New-Object System.Windows.Forms.Panel
$bar.Width = 520
$bar.Height = 8
$bar.BackColor = [System.Drawing.Color]::FromArgb(0, 200, 255)
$bar.Location = New-Object System.Drawing.Point(0, 312)
$f.Controls.Add($bar)

$f.Show()

# 500 px/s：16ms 走 8px，一帧滞后就是 8px，肉眼在玻璃边缘能看出来。
$x = -520.0
$deadline = [DateTime]::Now.AddSeconds(14)
while ([DateTime]::Now -lt $deadline) {
    $x += 8
    if ($x -gt 1920) { $x = -520 }
    $f.Location = New-Object System.Drawing.Point([int]$x, 30)
    [System.Windows.Forms.Application]::DoEvents()
    Start-Sleep -Milliseconds 16
}
$f.Close()
