param(
  [Parameter(Mandatory = $true)][string]$ProductDir,
  [Parameter(Mandatory = $false)][string]$OutDir = ".\out",
  [Parameter(Mandatory = $false)][int]$RunSeconds = 30,
  [Parameter(Mandatory = $false)][string]$Dotnet = ""
)
$ErrorActionPreference = "Stop"
if (-not (Test-Path $ProductDir)) { throw "ProductDir 不存在: $ProductDir" }
$ProductDirAbs = (Resolve-Path $ProductDir).Path
$dll = Join-Path $ProductDirAbs "感官.dll"
if (-not (Test-Path $dll)) { throw "找不到 $dll（先 build.ps1）" }
if (-not $Dotnet) {
  $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
  if ($cmd) { $Dotnet = $cmd.Source }
  elseif ($env:DOTNET_ROOT) { $Dotnet = Join-Path $env:DOTNET_ROOT "dotnet.exe" }
  else { throw "找不到 dotnet；安装 .NET 8 或传 -Dotnet <dotnet.exe>" }
}
if (-not (Test-Path $Dotnet)) { throw "dotnet 不存在: $Dotnet" }
$outAbs = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $OutDir))
New-Item -ItemType Directory -Force -Path $outAbs | Out-Null
$so = Join-Path $outAbs "sensor.stdout.txt"
$se = Join-Path $outAbs "sensor.stderr.txt"
$probe = Join-Path $outAbs "probe.txt"

Write-Host "[demo] dotnet=$Dotnet"
Write-Host "[demo] 启动 感官.dll $RunSeconds（50Hz 写共享内存槽）"
$p = Start-Process -FilePath $Dotnet -ArgumentList @($dll, "$RunSeconds") -WorkingDirectory $ProductDirAbs -RedirectStandardOutput $so -RedirectStandardError $se -PassThru
try {
  $ready = $false
  for ($i = 0; $i -lt 15; $i++) {
    Start-Sleep -Seconds 1
    if ($p.HasExited) { break }
    & $Dotnet $dll 读 1 *> $probe
    if ($LASTEXITCODE -eq 0) { $ready = $true; break }
  }
  if (-not $ready) {
    throw "共享内存未就绪；看 $so / $se / $probe"
  }
  # 等环填满一段再读，否则只剩刚启动的几槽
  Start-Sleep -Seconds 6
  $csv = Join-Path $outAbs "last5.csv"
  Write-Host "[demo] 读取最近 5 秒槽 CSV -> $csv"
  & $Dotnet $dll 读 5 | Out-File -Encoding utf8 $csv
  if ($LASTEXITCODE -ne 0) { throw "读 5 failed: $LASTEXITCODE" }
  Write-Host "[demo] 完成：$csv"
} finally {
  if (-not $p.HasExited) {
    Write-Host "[demo] 停止"
    try { Stop-Process -Id $p.Id -Force } catch {}
  }
}
