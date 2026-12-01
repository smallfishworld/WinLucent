param(
    [string]$Configuration = "Release",
    [string]$Version = "0.1.0",
    [string]$OutputRoot = "artifacts"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$appProject = Join-Path $repoRoot "src\WinLucent.App\WinLucent.App.csproj"
$outDir = Join-Path $repoRoot $OutputRoot
$portableStage = Join-Path $outDir "stage-portable"
$liteStage = Join-Path $outDir "stage-lite"

if (Test-Path $outDir) {
    Remove-Item -Recurse -Force $outDir
}
New-Item -ItemType Directory -Path $portableStage, $liteStage | Out-Null

Write-Host "==> Publishing portable (self-contained single-file compressed, win-x64)..."
dotnet publish $appProject `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $portableStage
if ($LASTEXITCODE -ne 0) {
    Write-Host "::error::dotnet publish (portable) failed with exit code $LASTEXITCODE"
    exit $LASTEXITCODE
}

Write-Host "==> Publishing lite (framework-dependent, win-x64)..."
dotnet publish $appProject `
    -c $Configuration `
    -r win-x64 `
    --self-contained false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $liteStage
if ($LASTEXITCODE -ne 0) {
    Write-Host "::error::dotnet publish (lite) failed with exit code $LASTEXITCODE"
    exit $LASTEXITCODE
}

$portableZip = Join-Path $outDir "WinLucent-$Version-win-x64-portable.zip"
$liteZip = Join-Path $outDir "WinLucent-$Version-win-x64-lite.zip"

Compress-Archive -Path (Join-Path $portableStage "*") -DestinationPath $portableZip -Force
Compress-Archive -Path (Join-Path $liteStage "*") -DestinationPath $liteZip -Force

$portableSizeMiB = [Math]::Round((Get-Item $portableZip).Length / 1MB, 2)
$liteBytes = (Get-Item $liteZip).Length
$liteSizeMiB = [Math]::Round($liteBytes / 1MB, 2)

Write-Host "Portable archive: $portableZip ($portableSizeMiB MiB)"
Write-Host "Lite archive:     $liteZip ($liteSizeMiB MiB)"

$maxLiteBytes = 5 * 1024 * 1024
if ($liteBytes -ge $maxLiteBytes) {
    Write-Host "::error::Lite package exceeded 5 MiB budget: $liteSizeMiB MiB ($liteBytes bytes)"
    throw "Lite package exceeded 5 MiB budget: $liteSizeMiB MiB"
}

Write-Host "==> Dual-artifact publish verified successfully."
