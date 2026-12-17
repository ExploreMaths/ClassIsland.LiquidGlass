# E2E 用的彩色背景：整屏无边框窗口，铺一张蓝绿渐变，永远压在最底层（HWND_BOTTOM）。
#
# 为什么不用桌面壁纸：GitHub Actions 的 Windows runner 上 SystemParametersInfo(SPI_SETDESKWALLPAPER)
# 不生效，桌面始终是纯白。玻璃在纯白上不透明度再低也看不出磨砂与折射，录出来的帧全是白带。
# 这里改为自己放一个窗口当背景：桌面复制（DD）与 GDI 截屏都会把它当成真实背景抓进去，
# 于是玻璃背后终于有颜色，弹簧形变、模糊与高光都能被录到。
param([int]$W = 1920, [int]$H = 1080)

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

[System.Windows.Forms.Application]::Run($form)