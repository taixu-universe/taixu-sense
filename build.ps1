param(
  [Parameter(Mandatory = $true)][string]$SourceDir,
  [Parameter(Mandatory = $false)][string]$OutDir = ".\out",
  [Parameter(Mandatory = $false)][string]$Configuration = "Release"
)
$ErrorActionPreference = "Stop"
if (-not (Test-Path $SourceDir)) { throw "SourceDir not found: $SourceDir" }
$src = (Resolve-Path $SourceDir).Path
$outAbs = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $OutDir))
$csproj = Get-ChildItem -Path $src -Filter *.csproj -File | Select-Object -First 1
if (-not $csproj) { throw "No .csproj found in: $src" }
Write-Host "[build] project=$($csproj.Name) out=$outAbs config=$Configuration"
Push-Location $src
try {
  dotnet restore
  if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed" }
  dotnet build -c $Configuration --no-restore
  if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
  $bin = Join-Path $src "bin\$Configuration\net8.0"
  if (-not (Test-Path $bin)) { throw "Build output not found: $bin" }
  New-Item -ItemType Directory -Force -Path $outAbs | Out-Null
  Copy-Item (Join-Path $bin "*") $outAbs -Recurse -Force
  Write-Host "[build] done: $outAbs"
} finally {
  Pop-Location
}
