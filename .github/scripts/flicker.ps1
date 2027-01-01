# E2E 用的运动背景：无边框全宽窗口，每 16ms 换一次颜色（12 色循环，不是两色交替）。
#
# 为什么是独立进程 + Application.Run：Windows.Forms 的定时器要靠消息循环才会走。
# 在同一个脚本里 Show() 之后没有消息泵，颜色会永远停在第一帧（实测就是这样卡在红色，
# 画面变化量一直 0.0，抓屏退避到 66ms，整段统计全是静止态）。
#
# 颜色每变一次按秒记一行到 $env:FLICKER_LOG，用来确认背景真的在动。
param([string]$Mode = 'color', [int]$Height = 420, [int]$IntervalMs = 16)

# Mode = 'bw'：黑/白整块慢速交替（默认 2s 一换），专门验证「文字反色与玻璃帧同帧」——
# 亮度会真的跨过 0.42/0.60 两个阈值，而且不是 12 色高速循环那种平均值恒定的情况。

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$script:palette = @(
    [System.Drawing.Color]::FromArgb(230, 30, 30),
    [System.Drawing.Color]::FromArgb(30, 200, 30),
    [System.Drawing.Color]::FromArgb(40, 80, 255),
    [System.Drawing.Color]::FromArgb(250, 230, 20),
    [System.Drawing.Color]::FromArgb(20, 220, 220),
    [System.Drawing.Color]::FromArgb(230, 30, 200),
    [System.Drawing.Color]::FromArgb(255, 255, 255),
    [System.Drawing.Color]::FromArgb(10, 10, 10),
    [System.Drawing.Color]::FromArgb(255, 140, 20),
    [System.Drawing.Color]::FromArgb(140, 60, 220),
    [System.Drawing.Color]::FromArgb(20, 200, 140),
    [System.Drawing.Color]::FromArgb(120, 120, 120)
)

if ($Mode -eq 'bw') {
    $script:palette = @([System.Drawing.Color]::FromArgb(12, 12, 12), [System.Drawing.Color]::FromArgb(255, 255, 255))
    if ($IntervalMs -lt 500) { $IntervalMs = 2000 }
}

# Mode = 'split'：静态左白右黑（在 44% 处切分，切过顶部时钟文本），用于验证同一 TextBlock 内逐字独立反色。
if ($Mode -eq 'split') {
    $script:palette = @([System.Drawing.Color]::FromArgb(255, 255, 255), [System.Drawing.Color]::FromArgb(0, 0, 0))
}

$script:index = 0
$script:lastLog = [DateTime]::MinValue

$script:form = New-Object System.Windows.Forms.Form
$script:form.FormBorderStyle = 'None'
$script:form.StartPosition = 'Manual'
$script:form.Location = New-Object System.Drawing.Point(0, 0)
$script:form.Size = New-Object System.Drawing.Size([System.Windows.Forms.Screen]::PrimaryScreen.Bounds.Width, $Height)
$script:form.TopMost = $true
$script:form.ShowInTaskbar = $false
$script:form.BackColor = $script:palette[0]

$script:timer = New-Object System.Windows.Forms.Timer
$script:timer.Interval = $IntervalMs
$script:timer.Add_Tick({
    $script:index = ($script:index + 1) % $script:palette.Count
    $script:form.BackColor = $script:palette[$script:index]
    if ($env:FLICKER_LOG -and ([DateTime]::Now - $script:lastLog).TotalSeconds -ge 1) {
        $script:lastLog = [DateTime]::Now
        Add-Content -Path $env:FLICKER_LOG -Value ("{0:HH:mm:ss.fff} 换色 {1} {2}" -f [DateTime]::Now, $script:index, $script:form.BackColor.Name)
    }
})

if ($Mode -eq 'split') {
    $script:form.BackColor = [System.Drawing.Color]::FromArgb(0, 0, 0)
    $script:form.Add_Paint({
        param($sender, $e)
        $w = $sender.ClientSize.Width
        $h = $sender.ClientSize.Height
        $split = [int]($w * 0.44)
        $e.Graphics.FillRectangle([System.Drawing.Brushes]::White, 0, 0, $split, $h)
        $e.Graphics.FillRectangle([System.Drawing.Brushes]::Black, $split, 0, $w - $split, $h)
    })
}

$script:form.Show()
if ($Mode -ne 'split') {
    $script:timer.Start()
}
[System.Windows.Forms.Application]::Run($script:form)
