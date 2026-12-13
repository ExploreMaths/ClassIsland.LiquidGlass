# 把「圆角矩形」候选图标渲染成一张 PNG：用 runner 自带的 Segoe Fluent Icons 绘制，
# 每行一个字形，左侧 96 像素大字、右侧代号与官方名称，便于直接对照选择。
# 由 .github/workflows/rr-icons.yml 手动触发，产物上传为 artifact。

param(
    [string]$Out = "out/roundedrect.png"
)

Add-Type -AssemblyName System.Drawing

$glyphs = @(
    @{ Code = "E7FB"; Name = "DeviceMonitorNoPic"; Note = "当前使用：空显示器外框，小字号读作圆角矩形" },
    @{ Code = "EB33"; Name = "StatusSquareOuter";   Note = "方形外框，四角更方" },
    @{ Code = "F407"; Name = "RectangularClipping"; Note = "带四角标记的裁剪框" },
    @{ Code = "EC12"; Name = "ToggleBorder";        Note = "开关边框，偏圆头长条" },
    @{ Code = "E7F9"; Name = "DeviceMonitorRightPic"; Note = "显示器右侧带内容，有内部装饰" },
    @{ Code = "F158"; Name = "DialShape3";          Note = "圆形系列，形状参考" }
)

$rowHeight = 160
$width = 900
$height = 40 + $rowHeight * $glyphs.Count

$bmp = New-Object System.Drawing.Bitmap($width, $height)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.Clear([System.Drawing.Color]::FromArgb(255, 24, 24, 28))
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAlias
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias

$iconFont = New-Object System.Drawing.Font("Segoe Fluent Icons", 96, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$labelFont = New-Object System.Drawing.Font("Microsoft YaHei", 22, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$smallFont = New-Object System.Drawing.Font("Microsoft YaHei", 16, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)
$brush = [System.Drawing.Brushes]::White
$dim = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 170, 176, 190))

$y = 40
foreach ($it in $glyphs) {
    $ch = [char][Convert]::ToInt32($it.Code, 16)
    $g.DrawString([string]$ch, $iconFont, $brush, 40, ($y + 20))

    $g.DrawString(("{0}  {1}" -f $it.Code, $it.Name), $labelFont, $brush, 220, ($y + 26))
    $g.DrawString($it.Note, $smallFont, $dim, 220, ($y + 74))

    # 24 像素的实际显示效果，便于判断行设置里的大小
    $g.DrawString([string]$ch, (New-Object System.Drawing.Font("Segoe Fluent Icons", 24, [System.Drawing.FontStyle]::Regular, [System.Drawing.GraphicsUnit]::Pixel)), $brush, 220 + 470, ($y + 40))

    $g.DrawLine((New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 48, 48, 56))), 40, ($y + $rowHeight - 12), ($width - 40), ($y + $rowHeight - 12))
    $y += $rowHeight
}

$dir = Split-Path -Parent $Out
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force $dir | Out-Null }

$full = Join-Path (Resolve-Path -LiteralPath $dir).Path (Split-Path -Leaf $Out)
$bmp.Save($full, [System.Drawing.Imaging.ImageFormat]::Png)

$g.Dispose()
$bmp.Dispose()
Write-Host ("已生成 {0}" -f $Out)
