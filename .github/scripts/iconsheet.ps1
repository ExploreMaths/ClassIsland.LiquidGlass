# 把「图标候选」渲染成一张 PNG：用系统自带的 Segoe 图标字体绘制，
# 保证字形与插件里装配的一致（浏览器缺这套字体时页面上的图标是空白）。
# 每项带一句用途说明，每格带一句「为什么合适」，方便直接挑。
# 由 .github/workflows/icons.yml 手动触发，产物上传为 artifact。

param(
    [string]$Out = "out/icons.png"
)

Add-Type -AssemblyName System.Drawing

$items = @(
    @{
        Title = "材质 / 自定义材质"
        Current = "E790"
        Desc = "最上面的分组标题「材质」，以及「自定义材质」展开卡共用这个图标。材质指玻璃自身的外观参数：模糊、饱和度、表面着色、边光、内阴影、投影、晃动。"
        Codes = @(
            @("E790", "Color", "调色板，通用外观"),
            @("F354", "ColorSolid", "实心色块，材质填充"),
            @("EB3C", "Design", "设计工具，偏绘图"),
            @("E7E6", "Highlight", "荧光笔，玻璃反光"),
            @("EB25", "Glasses2", "眼镜，glass 双关"),
            @("EC87", "Draw", "画笔，偏绘制"))
    },
    @{
        Title = "材质预设"
        Current = "E81E"
        Desc = "顶部下拉框：Transparent / Surface / Adaptive / Adaptive Full / 自定义。图标要表达「一组现成的参数组合」，而不是某一项参数。"
        Codes = @(
            @("E81E", "MapLayers", "层叠，参数叠成一套"),
            @("ECA5", "Tiles", "图块，几档并列"),
            @("F0E2", "GridView", "网格，几档并列"),
            @("E8F1", "Library", "书架，预置内容集合"),
            @("E8A9", "ViewAll", "四格总览"),
            @("E7AA", "PhotoCollection", "相册堆，组合感"))
    },
    @{
        Title = "边缘折射"
        Current = "E9D9"
        Desc = "边缘折射开关：玻璃边缘把背景向内弯折，形成透镜边与厚度感，只对 Transparent / Adaptive 生效。系统里没有「折射」图标，缩放/形变类最接近。"
        Codes = @(
            @("ECE8", "ZoomMode", "箭头压线，位移感"),
            @("E71E", "Zoom", "放大镜，边缘被拉伸"),
            @("E8A3", "ZoomIn", "向内放大，对应向内弯折"),
            @("E71F", "ZoomOut", "向外放大，方向相反"),
            @("E833", "SemanticZoom", "一条横杠，看不出意思"))
    },
    @{
        Title = "边缘反射"
        Current = "E793"
        Desc = "边缘反射开关：在折射之上再叠一层向心位移，让边缘看起来凸起、高光聚边。必须「边缘折射」开启才生效。属光感类。"
        Codes = @(
            @("E793", "Light", "太阳，光的来源"),
            @("E7E6", "Highlight", "荧光笔，边缘亮线"),
            @("EA80", "Lightbulb", "灯泡，凸起受光"),
            @("E781", "LEDLight", "灯，但形状不易辨认"),
            @("E7A1", "Contrast", "半明半暗，厚度明暗"),
            @("F1BA", "SquareSparkle", "星芒，高光点"))
    },
    @{
        Title = "边缘彩色"
        Current = "F4A5"
        Desc = "边缘彩色开关：边缘出现彩虹状色散。必须「边缘折射」开启才生效。现用的 SpecialEffectSize 是特效尺寸，和色散无关。"
        Codes = @(
            @("F354", "ColorSolid", "实心纯色，色散"),
            @("E790", "Color", "调色板，多色混合"),
            @("EE56", "PenPalette", "调色笔，画出彩虹"),
            @("E7A1", "Contrast", "只表现明暗，不是彩色"),
            @("EB3C", "Design", "设计工具，偏抽象"),
            @("F4A5", "SpecialEffectSize", "特效，勉强沾边"))
    },
    @{
        Title = "背景分组"
        Current = "E771"
        Desc = "设置页的分组标题「背景」，它本身不是一个开关。这一组下面是玻璃下面显示什么内容；2.x 只剩桌面复制一条路，所以组里现在只有「巡检频率」一项。图标要有桌面/屏幕意象。"
        Codes = @(
            @("E771", "Personalize", "个性化画笔，偏主题"),
            @("E91B", "Photo", "照片，壁纸感"),
            @("E8B9", "Picture", "图片，壁纸感"),
            @("EF1F", "BackgroundToggle", "窗口状，不像背景"),
            @("EAC7", "DesktopLeafTwo", "显示器加叶片，桌面壁纸"),
            @("EB9F", "Photo2", "照片，壁纸感"))
    },
    @{
        Title = "巡检频率"
        Current = "E895"
        Desc = "巡检频率滑块（5~60）。它不是画面刷新率，而是每秒重新量几次主界面行的位置与尺寸；玻璃本身仍按合成器节拍上屏。"
        Codes = @(
            @("E916", "Stopwatch", "秒表，按秒计"),
            @("E917", "Clock", "时钟"),
            @("E72C", "Refresh", "循环箭头，刷新"),
            @("E895", "Sync", "双向箭头，同步"),
            @("EC4A", "SpeedHigh", "仪表，偏高速"),
            @("EC49", "SpeedMedium", "仪表，偏中速"))
    },
    @{
        Title = "行为分组"
        Current = "E713"
        Desc = "设置页的分组标题「行为」。组内两项都是插件行为开关：透明化行背景、诊断日志。齿轮或开关都说得通。"
        Codes = @(
            @("E713", "Settings", "齿轮，设置"),
            @("F8B0", "SettingsSolid", "实心齿轮，设置"),
            @("EC12", "ToggleBorder", "空胶囊，开关关"),
            @("EC11", "ToggleFilled", "实心胶囊，开关开"),
            @("EF58", "PlayerSettings", "人加齿轮，偏账号"),
            @("EC7A", "DeveloperTools", "螺丝刀扳手，工具"))
    },
    @{
        Title = "透明化行背景"
        Current = "E7B8"
        Desc = "「透明化主界面行背景」开关：插件直接把每行的底色、边框、圆角清掉，让玻璃透出来，不依赖主题包。现用 Package 是「包裹」，完全不搭。"
        Codes = @(
            @("E81E", "MapLayers", "图层，底色是一层"),
            @("EF1F", "BackgroundToggle", "背景切换"),
            @("EC12", "ToggleBorder", "开关，偏通用"),
            @("E7A1", "Contrast", "明暗，透出背景"),
            @("E894", "Clear", "叉号，清除底色"),
            @("E7B8", "Package", "盒子，不搭"))
    },
    @{
        Title = "诊断日志"
        Current = "EA37"
        Desc = "「诊断日志」按钮：点一下打开当天的日志文件，排查抓屏失败、窗口排除、背景抖动这类问题。"
        Codes = @(
            @("E8A5", "Document", "文档，日志文件"),
            @("E9F9", "ReportDocument", "带折角的报告"),
            @("E9D9", "Diagnostic", "波形，诊断"),
            @("EBE8", "Bug", "虫子，缺陷"),
            @("EA37", "List", "列表，偏中性"),
            @("EC7A", "DeveloperTools", "工具"))
    },
    @{
        Title = "行设置液态玻璃开关"
        Current = "E7F4"
        Desc = "ClassIsland 主界面「行设置」抽屉里，每一行多出来的那个「液态玻璃」开关：只决定这一行有没有玻璃，和任何透明度设置无关。现用 TVMonitor 是显示器，不搭。"
        Codes = @(
            @("EB25", "Glasses2", "眼镜，glass 双关"),
            @("EC11", "ToggleFilled", "开关开"),
            @("EC12", "ToggleBorder", "开关关"),
            @("E7E6", "Highlight", "高亮，玻璃感"),
            @("E81E", "MapLayers", "图层，玻璃层"),
            @("E7F4", "TVMonitor", "显示器，不搭"))
    }
)

$families = [System.Drawing.FontFamily]::Families | ForEach-Object { $_.Name }
$iconFont = if ($families -contains "Segoe Fluent Icons") { "Segoe Fluent Icons" }
            elseif ($families -contains "Segoe MDL2 Assets") { "Segoe MDL2 Assets" }
            else { throw "没有 Segoe 图标字体" }
$textFont = if ($families -contains "Microsoft YaHei") { "Microsoft YaHei" } else { "Segoe UI" }

Write-Host "图标字体：$iconFont"
Write-Host "文本字体：$textFont"

$tileW = 176
$tileH = 182
$padX = 40
$cols = 6
$width = $padX * 2 + $tileW * $cols
$contentW = $width - $padX * 2

$fHeader = New-Object System.Drawing.Font($textFont, 15, [System.Drawing.FontStyle]::Bold)
$fTitle = New-Object System.Drawing.Font($textFont, 12.5, [System.Drawing.FontStyle]::Bold)
$fDesc = New-Object System.Drawing.Font($textFont, 9.5)
$fSmall = New-Object System.Drawing.Font($textFont, 8.5)
$fReason = New-Object System.Drawing.Font($textFont, 8.5)
$fCode = New-Object System.Drawing.Font("Consolas", 9.5)
$fGlyph = New-Object System.Drawing.Font($iconFont, 32)

# 画布先给足高度，画完按内容裁剪（GDI+ 对纯中文不会按矩形自动折行，故自行折行）
$bmp = New-Object System.Drawing.Bitmap($width, 4200)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
$g.Clear([System.Drawing.Color]::FromArgb(13, 15, 18))

$bgTile = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(27, 31, 38))
$fgTitle = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(232, 236, 242))
$fgDim = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(150, 161, 176))
$fgCode = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(110, 168, 254))
$fgGlyph = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(223, 231, 243))
$linePen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(38, 43, 51), 1)

# GDI+ 默认不会在中文之间断行，这里按实际像素宽度逐字折行，返回下一个可用 y。
function Draw-Wrapped {
    param($g, $text, $font, $brush, $x, $y, $maxW)
    $line = ""
    foreach ($ch in $text.ToCharArray()) {
        $try = $line + $ch
        if ($line.Length -gt 0 -and $g.MeasureString($try, $font).Width -gt $maxW) {
            $g.DrawString($line, $font, $brush, $x, $y)
            $y += [int]$g.MeasureString($line, $font).Height
            $line = [string]$ch
        }
        else {
            $line = $try
        }
    }
    if ($line.Length -gt 0) {
        $g.DrawString($line, $font, $brush, $x, $y)
        $y += [int]$g.MeasureString($line, $font).Height
    }
    return $y
}

$g.DrawString("液态玻璃 · 图标候选（用插件同款字体渲染）", $fHeader, $fgTitle, $padX, 30)
$g.DrawString("每组第 1 个是当前图标；点选后回复「组号 → 序号」，例如「3 → 2」", $fSmall, $fgDim, $padX, 62)
$g.DrawLine($linePen, $padX, 88, $width - $padX, 88)

$y = 106
$n = 0
foreach ($it in $items) {
    $n++
    $g.DrawString(("{0}. {1}" -f $n, $it.Title), $fTitle, $fgTitle, $padX, $y)
    $g.DrawString(("当前 {0}" -f $it.Current), $fSmall, $fgDim, $padX + 420, $y + 4)

    $y += 28
    $y = Draw-Wrapped $g $it.Desc $fDesc $fgDim $padX $y $contentW
    $y += 8

    $x = $padX
    $idx = 0
    foreach ($triple in $it.Codes) {
        $code = $triple[0]
        $name = $triple[1]
        $reason = $triple[2]
        $idx++

        $rect = New-Object System.Drawing.Rectangle($x, $y, $tileW - 10, $tileH - 10)
        $g.FillRectangle($bgTile, $rect)

        $glyph = [string][char]([Convert]::ToInt32($code, 16))
        $size = $g.MeasureString($glyph, $fGlyph)
        $gx = $x + [int](($tileW - 10 - $size.Width) / 2)
        $g.DrawString($glyph, $fGlyph, $fgGlyph, $gx, $y + 12)

        $g.DrawString(("{0}  {1}" -f $idx, $code), $fCode, $fgCode, $x + 12, $y + 70)
        $g.DrawString($name, $fSmall, $fgDim, $x + 12, $y + 90)

        $null = Draw-Wrapped $g $reason $fReason $fgDim ($x + 12) ($y + 108) ($tileW - 30)

        $x += $tileW
    }

    $y += $tileH + 4
    $g.DrawLine($linePen, $padX, $y, $width - $padX, $y)
    $y += 22
}

$dir = Split-Path -Parent $Out
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose()
$bmp.Dispose()
Write-Host "已生成 $Out"
