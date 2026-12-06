#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$projectPath = Join-Path $repoRoot 'src\BlrClientUpdate.Launcher\BlrClientUpdate.Launcher.csproj'
$distDir = Join-Path $repoRoot 'dist'
$outputExe = Join-Path $distDir 'BLRC Launcher.exe'
$legacyExe = Join-Path $distDir 'BLRE Launcher.exe'

Write-Host "Publishing standalone single-file BLRC Launcher.exe..." -ForegroundColor Cyan

if (Test-Path -LiteralPath $legacyExe) {
    Remove-Item -LiteralPath $legacyExe -Force
}
if (Test-Path -LiteralPath $outputExe) {
    Remove-Item -LiteralPath $outputExe -Force
}

& dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:PublishDocumentationFiles=false `
    -p:DebugType=embedded `
    -o $distDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path -LiteralPath $outputExe)) {
    throw "Expected single-file output was not created at '$outputExe'."
}

$exeItem = Get-Item -LiteralPath $outputExe
$sizeMb = [Math]::Round($exeItem.Length / 1MB, 2)
$sha256 = (Get-FileHash -LiteralPath $outputExe -Algorithm SHA256).Hash.ToLowerInvariant()

Write-Host ""
Write-Host "Build succeeded:" -ForegroundColor Green
Write-Host "  Path   : $($exeItem.FullName)"
Write-Host ("  Size   : {0:N0} bytes ({1} MB)" -f $exeItem.Length, $sizeMb)
Write-Host "  SHA256 : $sha256"
