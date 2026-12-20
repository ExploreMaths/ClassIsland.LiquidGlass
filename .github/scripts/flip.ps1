# E2E 同帧判定用的整屏翻转背景：无边框、非置顶、铺满主屏，在红/蓝两块高对比纯色间整块切换（默认 700ms）。
#
# 为什么非置顶：ClassIsland 主窗在置顶模式下会自动抢回 Z 序顶部（见 MainWindow.ReCheckTopmostState），
# 背景窗保持在它下面，玻璃带内折射到的就是这块背景；玻璃带外（壁纸列）直接采到它的纯色。
# 写法照搬 .github/scripts/flicker.ps1（跑通过的样本）：变量统一 $script: 前缀、Show() 后显式 Start 定时器。
# 就绪文件（$env:LG_FLIP_READY）、出错文件（同路径 + .err）都写到 C:\Windows\Temp，方便上层排查。
param([int]$IntervalMs = 700, [int]$Height = 0)

$script:readyPath = $env:LG_FLIP_READY
try {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing

    $script:red = [System.Drawing.Color]::FromArgb(230, 20, 20)
    $script:blue = [System.Drawing.Color]::FromArgb(20, 40, 230)
    $script:flipIndex = 0

    $script:form = New-Object System.Windows.Forms.Form
    $script:form.FormBorderStyle = 'None'
    $script:form.StartPosition = 'Manual'
    $script:form.Location = New-Object System.Drawing.Point(0, 0)
    $script:bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    # Height>0 时只铺顶部一条横带（覆盖玻璃带与裸壁纸列即可）：整屏重绘在 CI 虚拟显示上太慢，
    # 100ms 的翻转间隔实际只能翻到 ~1Hz；缩成窄带后重绘面积只有整屏的几分之一。
    $script:fillH = if ($Height -gt 0) { [Math]::Min($Height, $script:bounds.Height) } else { $script:bounds.Height }
    $script:form.Size = New-Object System.Drawing.Size($script:bounds.Width, $script:fillH)
    $script:form.TopMost = $false
    $script:form.ShowInTaskbar = $false
    $script:form.BackColor = $script:red

    $script:timer = New-Object System.Windows.Forms.Timer
    $script:timer.Interval = $IntervalMs
    $script:timer.Add_Tick({
        $script:flipIndex = 1 - $script:flipIndex
        if ($script:flipIndex -eq 1) { $script:form.BackColor = $script:blue } else { $script:form.BackColor = $script:red }
    })

    $script:form.Show()
    $script:timer.Start()
    if ($script:readyPath) { [System.IO.File]::WriteAllText($script:readyPath, 'ready') }
    [System.Windows.Forms.Application]::Run($script:form)
}
catch {
    if ($script:readyPath) {
        try { [System.IO.File]::WriteAllText($script:readyPath + '.err', ($_ | Out-String) + "`n" + $_.ScriptStackTrace) } catch {}
    }
    exit 1
}