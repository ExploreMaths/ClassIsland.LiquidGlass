# 把「图标候选」渲染成一张 PNG：用系统自带的 Segoe 图标字体绘制，
# 保证用户看到的字形与插件里装配的字形一致（浏览器缺字体时页面会空白）。
# 由 .github/workflows/icons.yml 手动触发，产物上传为 artifact。

param(
    [string]$Out = "out/icons.png"
)

Add-Type -AssemblyName System.Drawing

$items = @(
    @{ Title = "材质 / 自定义材质"; Current = "E790"; Codes = @(
        @("E790", "Color"), @("F354", "ColorSolid"), @("EB3C", "Design"),
        @("E7E6", "Highlight"), @("EB25", "Glasses2"), @("EC87", "Draw")) },
    @{ Title = "材质预设"; Current = "E81E"; Codes = @(
        @("E81E", "MapLayers"), @("ECA5", "Tiles"), @("F0E2", "GridView"),
        @("E8F1", "Library"), @("E8A9", "ViewAll"), @("E7AA", "PhotoCollection")) },
    @{ Title = "边缘折射"; Current = "E9D9"; Codes = @(
        @("ECE8", "ZoomMode"), @("E71E", "Zoom"), @("E8A3", "ZoomIn"),
        @("E71F", "ZoomOut"), @("E833", "SemanticZoom")) },
    @{ Title = "边缘反射"; Current = "E793"; Codes = @(
        @("E793", "Light"), @("E7E6", "Highlight"), @("EA80", "Lightbulb"),
        @("E781", "LEDLight"), @("E7A1", "Contrast"), @("F1BA", "SquareSparkle")) },
    @{ Title = "边缘彩色"; Current = "F4A5"; Codes = @(
        @("F354", "ColorSolid"), @("E790", "Color"), @("EE56", "PenPalette"),
        @("E7A1", "Contrast"), @("EB3C", "Design"), @("F4A5", "SpecialEffectSize")) },
    @{ Title = "背景分组"; Current = "E771"; Codes = @(
        @("E771", "Personalize"), @("E91B", "Photo"), @("E8B9", "Picture"),
        @("EF1F", "BackgroundToggle"), @("EAC7", "DesktopLeafTwo"), @("EB9F", "Photo2")) },
    @{ Title = "巡检频率"; Current = "E895"; Codes = @(
        @("E916", "Stopwatch"), @("E917", "Clock"), @("E72C", "Refresh"),
        @("E895", "Sync"), @("EC4A", "SpeedHigh"), @("EC49", "SpeedMedium")) },
    @{ Title = "行为分组"; Current = "E713"; Codes = @(
        @("E713", "Settings"), @("F8B0", "SettingsSolid"), @("EC12", "ToggleBorder"),
        @("EC11", "ToggleFilled"), @("EF58", "PlayerSettings"), @("EC7A", "DeveloperTools")) },
    @{ Title = "透明化行背景"; Current = "E7B8"; Codes = @(
        @("E81E", "MapLayers"), @("EF1F", "BackgroundToggle"), @("EC12", "ToggleBorder"),
        @("E7A1", "Contrast"), @("E894", "Clear"), @("E7B8", "Package")) },
    @{ Title = "诊断日志"; Current = "EA37"; Codes = @(
        @("E8A5", "Document"), @("E9F9", "ReportDocument"), @("E9D9", "Diagnostic"),
        @("EBE8", "Bug"), @("EA37", "List"), @("EC7A", "DeveloperTools")) },
    @{ Title = "行设置液态玻璃开关"; Current = "E7F4"; Codes = @(
        @("EB25", "Glasses2"), @("EC11", "ToggleFilled"), @("EC12", "ToggleBorder"),
        @("E7E6", "Highlight"), @("E81E", "MapLayers"), @("E7F4", "TVMonitor")) }
)

$families = [System.Drawing.FontFamily]::Families | ForEach-Object { $_.Name }
$iconFont = if ($families -contains "Segoe Fluent Icons") { "Segoe Fluent Icons" }
            elseif ($families -contains "Segoe MDL2 Assets") { "Segoe MDL2 Assets" }
            else { throw "没有 Segoe 图标字体" }
$textFont = if ($families -contains "Microsoft YaHei") { "Microsoft YaHei" } else { "Segoe UI" }

Write-Host "图标字体：$iconFont"
Write-Host "文本字体：$textFont"

$tileW = 168
$tileH = 132
$padX = 40
$titleH = 92
$rowGap = 18
$cols = 6
$width = $padX * 2 + $tileW * $cols

$height = 110
foreach ($it in $items) { $height += $titleH + $tileH + $rowGap }
$height += 40

$bmp = New-Object System.Drawing.Bitmap($width, $height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
$g.Clear([System.Drawing.Color]::FromArgb(13, 15, 18))

$bgTile = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(27, 31, 38))
$fgTitle = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(232, 236, 242))
$fgDim = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(139, 151, 168))
$fgCode = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(110, 168, 254))
$fgGlyph = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(223, 231, 243))
$linePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(38, 43, 51), 1)

$fHeader = New-Object System.Drawing.Font($textFont, 15, [System.Drawing.FontStyle]::Bold)
$fTitle = New-Object System.Drawing.Font($textFont, 12, [System.Drawing.FontStyle]::Bold)
$fSmall = New-Object System.Drawing.Font($textFont, 9)
$fCode = New-Object System.Drawing.Font("Consolas", 10, [System.Drawing.FontStyle]::Regular)
$fGlyph = New-Object System.Drawing.Font($iconFont, 34, [System.Drawing.FontStyle]::Regular)

$g.DrawString("液态玻璃 · 图标候选（同插件字体渲染）", $fHeader, $fgTitle, $padX, 34)
$g.DrawString("每项第一个为当前图标；选好后回复「项名 → 序号或码位」", $fSmall, $fgDim, $padX, 66)
$g.DrawLine($linePen, $padX, 96, $width - $padX, 96)

$y = 110
$n = 0
foreach ($it in $items) {
    $n++
    $g.DrawString(("{0}. {1}" -f $n, $it.Title), $fTitle, $fgTitle, $padX, $y)
    $g.DrawString(("当前 {0}" -f $it.Current), $fSmall, $fgDim, $padX + 300, $y + 4)

    $y += 34
    $x = $padX
    $idx = 0
    foreach ($pair in $it.Codes) {
        $code = $pair[0]
        $name = $pair[1]
        $idx++

        $rect = New-Object System.Drawing.Rectangle($x, $y, $tileW - 8, $tileH - 8)
        $g.FillRectangle($bgTile, $rect)

        $glyph = [string][char]([Convert]::ToInt32($code, 16))
        $size = $g.MeasureString($glyph, $fGlyph)
        $gx = $x + [int](($tileW - 8 - $size.Width) / 2)
        $g.DrawString($glyph, $fGlyph, $fgGlyph, $gx, $y + 14)

        $g.DrawString(("{0}  {1}" -f $idx, $code), $fCode, $fgCode, $x + 12, $y + 78)
        $g.DrawString($name, $fSmall, $fgDim, $x + 12, $y + 96)

        $x += $tileW
    }

    $y += $tileH
}

$dir = Split-Path -Parent $Out
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose()
$bmp.Dispose()
Write-Host "已生成 $Out"
