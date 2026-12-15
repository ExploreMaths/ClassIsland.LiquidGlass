# E2E 用的彩色背景：整屏无边框窗口，铺一张蓝绿渐变，永远压在最底层（HWND_BOTTOM）。
#
# 为什么不用桌面壁纸：GitHub Actions 的 Windows runner 上 SystemParametersInfo(SPI_SETDESKWALLPAPER)
# 不生效，桌面始终是纯白。玻璃在纯白上不透明度再低也看不出磨砂与折射，录出来的帧全是白带。
# 这里改为自己放一个窗口当背景：桌面复制（DD）与 GDI 截屏都会把它当成真实背景抓进去，
# 于是玻璃背后终于有颜色，弹簧形变、模糊与高光都能被录到。
# -Flash：底窗在「中暗」与「中亮」两档之间每 PeriodMs 交替一次。
# 用途是让玻璃背后的画面真的变化：亮度约 0.30 ↔ 0.65 正好跨越文字反色的
# 0.42/0.60 阈值带，玻璃与文字都应当拍点即换，而窗口始终压在 HWND_BOTTOM，
# 于是桌面复制抓得到它（玻璃采样得真实变化），GDI 截屏也拍得到它。
param([int]$W = 1920, [int]$H = 1080, [switch]$Flash, [int]$PeriodMs = 2000)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type -Namespace BgWall -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetWindowPos(System.IntPtr h, System.IntPtr after, int x, int y, int cx, int cy, uint flags);
'@

$bmp = New-Object System.Drawing.Bitmap $W, $H
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$rect = New-Object System.Drawing.Rectangle 0, 0, $W, $H
$lg = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    $rect,
    [System.Drawing.Color]::FromArgb(26, 86, 214),
    [System.Drawing.Color]::FromArgb(40, 214, 190),
    22)
$g.FillRectangle($lg, $rect)
# 三块柔光：给磨砂与折射一点低频结构，玻璃边缘的亮/暗边才看得出来
$g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(110, 8, 34, 128))), -240, -320, 1200, 980)
$g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(80, 255, 255, 255))), 1280, 560, 980, 760)
$g.FillEllipse((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(70, 0, 128, 116))), 640, 820, 1100, 720)
$g.Dispose()

function New-ToneBitmap([int]$r0, [int]$g0, [int]$b0, [int]$r1, [int]$g1, [int]$b1) {
    $tb = New-Object System.Drawing.Bitmap $W, $H
    $tg = [System.Drawing.Graphics]::FromImage($tb)
    $tg.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $pb = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Rectangle 0, 0, $W, $H),
        [System.Drawing.Color]::FromArgb(255, $r0, $g0, $b0),
        [System.Drawing.Color]::FromArgb(255, $r1, $g1, $b1),
        22)
    $tg.FillRectangle($pb, 0, 0, $W, $H)
    $pb.Dispose()
    $tg.Dispose()
    return $tb
}

$form = New-Object System.Windows.Forms.Form
$form.FormBorderStyle = 'None'
$form.StartPosition = 'Manual'
$form.Location = New-Object System.Drawing.Point(0, 0)
$form.Size = New-Object System.Drawing.Size($W, $H)
$form.ShowInTaskbar = $false
$form.TopMost = $false
$form.BackgroundImage = $bmp
$form.BackgroundImageLayout = 'Stretch'

$form.Add_Load({
    # HWND_BOTTOM(1)：压在玻璃与岛屿之下，DD 抓到的就是它
    [BgWall.Native]::SetWindowPos($form.Handle, [IntPtr]1, 0, 0, $W, $H, 0x0000) | Out-Null
})

if ($Flash) {
    $darkBmp = New-ToneBitmap 92 97 108 52 56 66
    $lightBmp = New-ToneBitmap 176 182 192 132 140 154
    $form.BackgroundImage = $darkBmp
    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = $PeriodMs
    $script:flip = $false
    $timer.Add_Tick({
        $script:flip = -not $script:flip
        $form.BackgroundImage = if ($script:flip) { $lightBmp } else { $darkBmp }
    })
    $timer.Start()
    Write-Host ("底窗闪烁已启用：{0}ms 一档，中暗↔中亮" -f $PeriodMs)
}

[System.Windows.Forms.Application]::Run($form)