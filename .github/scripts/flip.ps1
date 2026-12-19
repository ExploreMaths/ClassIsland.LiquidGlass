# E2E 同帧判定用的整屏翻转背景：无边框、非置顶、铺满主屏，在红/蓝两块高对比纯色间整块切换（默认 700ms）。
#
# 为什么非置顶：ClassIsland 主窗在置顶模式下会自动抢回 Z 序顶部（见 MainWindow.ReCheckTopmostState），
# 背景窗保持在它下面，玻璃带内折射到的就是这块背景；玻璃带外（壁纸列）直接采到它的纯色。
# 窗体真正显示后写就绪标志（$env:LG_FLIP_READY），避免上层按固定时间盲等。
param([int]$IntervalMs = 700)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$red = [System.Drawing.Color]::FromArgb(230, 20, 20)
$blue = [System.Drawing.Color]::FromArgb(20, 40, 230)

$form = New-Object System.Windows.Forms.Form
$form.FormBorderStyle = [System.Windows.Forms.FormBorderStyle]::None
$form.StartPosition = [System.Windows.Forms.FormStartPosition]::Manual
$form.Location = New-Object System.Drawing.Point(0, 0)
$b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$form.Size = New-Object System.Drawing.Size($b.Width, $b.Height)
$form.TopMost = $false
$form.ShowInTaskbar = $false
$form.BackColor = $red

$script:flipIndex = 0
$script:flipTimer = New-Object System.Windows.Forms.Timer
$script:flipTimer.Interval = $IntervalMs
$script:flipTimer.Add_Tick({
    $script:flipIndex = 1 - $script:flipIndex
    if ($script:flipIndex -eq 1) { $form.BackColor = $blue } else { $form.BackColor = $red }
})
$form.Add_Shown({
    $script:flipTimer.Start()
    if ($env:LG_FLIP_READY) { [System.IO.File]::WriteAllText($env:LG_FLIP_READY, 'ready') }
})

[System.Windows.Forms.Application]::Run($form)