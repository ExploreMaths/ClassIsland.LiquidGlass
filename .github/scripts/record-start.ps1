param(
  [string]$OutPath,
  [string]$Record = '0',
  [string]$RecSec = '',
  [string]$RecFps = ''
)
# 由 Launch step dot-source 调用：$doRecord/$doMag/$doTri/$moverProc 等变量保留在调用作用域。
$outPath = $OutPath
$doRecord = '$Record' -in @('1','2')
$doMag = '$Record' -eq '3'
$doTri = '$Record' -eq '4'
if ($doTri) {
  # 三角诊断：插件自己解除排除抓真实整屏（含玻璃+文本+移动方块）
  $env:LG_TRI_REC = (Join-Path $outPath 'tri')
  New-Item -ItemType Directory -Force $env:LG_TRI_REC | Out-Null
  $moverProc = Start-Process pwsh -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Resolve-Path ".github/scripts/triprobe.ps1").Path) -PassThru -WindowStyle Hidden
  Write-Host "三角滑窗 pid=$($moverProc.Id)"
}
if ($doMag) {
  # Magnification 整屏录制：唯一能拍到被排除的 DComp 玻璃的方式。
  & dotnet build .github/tools/magrec/magrec.csproj -c Release --nologo -v q
  $magExe = Resolve-Path '.github/tools/magrec/bin/Release/net8.0-windows/magrec.exe'
  New-Item -ItemType Directory -Force (Join-Path $outPath 'mag') | Out-Null
  $magProc = Start-Process $magExe -ArgumentList @((Join-Path $outPath 'mag'), '700', '100', '200', '50') -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $outPath 'mag.log') -RedirectStandardError (Join-Path $outPath 'mag.err')
  Write-Host "放大镜录制 pid=$($magProc.Id)"
  Start-Sleep -Milliseconds 800
  $moverProc = Start-Process pwsh -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Resolve-Path ".github/scripts/triprobe.ps1").Path) -PassThru -WindowStyle Hidden
  Write-Host "三角滑窗 pid=$($moverProc.Id)"
}
$moverProc = $null
if ($doRecord) {
  $env:LG_RECORD = '1'
  $env:LG_RECORD_DIR = (Join-Path $outPath 'rec')
  # 给了 recsec / recfps 就按它们定帧数与间隔，否则用默认的 180 帧 / 8ms。
  $rsec = 0; $rfps = 0
  if ('$RecSec' -match '^[0-9]+$') { $rsec = [int]'$RecSec' }
  if ('$RecFps' -match '^[0-9]+$') { $rfps = [int]'$RecFps' }
  if ($rsec -gt 0 -and $rfps -gt 0) {
    $env:LG_RECORD_MAX = [string]($rsec * $rfps)
    $env:LG_RECORD_INTERVAL = [string][Math]::Max(8, [int](1000 / $rfps))
  } else {
    $env:LG_RECORD_MAX = '180'
    $env:LG_RECORD_INTERVAL = '8'
  }
  Remove-Item $env:LG_RECORD_DIR -Recurse -Force -ErrorAction SilentlyContinue
  New-Item -ItemType Directory -Force $env:LG_RECORD_DIR | Out-Null
  $moverScript = if ('$Record' -eq '2') { 'triprobe.ps1' } else { 'mover.ps1' }
  $moverProc = Start-Process pwsh -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Resolve-Path ".github/scripts/$moverScript").Path) -PassThru -WindowStyle Hidden
  Write-Host "滑窗进程 pid=$($moverProc.Id)"
  Start-Sleep -Milliseconds 600
}


