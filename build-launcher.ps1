#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$projectPath = Join-Path $repoRoot 'src\BlrClientUpdate.Launcher\BlrClientUpdate.Launcher.csproj'
$distDir = Join-Path $repoRoot 'dist'
$outputExe = Join-Path $distDir 'BLRC Launcher.exe'
$legacyBlreExe = Join-Path $distDir 'BLRE Launcher.exe'
$legacyFolder = Join-Path $distDir 'BLRC Launcher'

$version = "$(& dotnet msbuild $projectPath -getProperty:Version)".Trim()
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Could not determine <Version> from '$projectPath'."
}
$legacyZip = Join-Path $distDir ("BLRC Launcher v{0}.zip" -f $version)

Write-Host "Publishing single-file uncompressed BLRC Launcher v$version..." -ForegroundColor Cyan

if (-not (Test-Path -LiteralPath $distDir)) {
    New-Item -ItemType Directory -Path $distDir | Out-Null
}

foreach ($stale in @($legacyBlreExe, $outputExe, $legacyZip)) {
    if (Test-Path -LiteralPath $stale) {
        Remove-Item -LiteralPath $stale -Force
    }
}
if (Test-Path -LiteralPath $legacyFolder) {
    Remove-Item -LiteralPath $legacyFolder -Recurse -Force
}

# The server behind "Localhost" goes into the launcher. This needs Python and git.
& python (Join-Path $repoRoot 'local-main\package.py') (Join-Path $repoRoot 'local-main\dist\local-main.zip')
if ($LASTEXITCODE -ne 0) {
    throw "local-main\package.py failed with exit code $LASTEXITCODE."
}

& dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:IncludeAllContentForSelfExtract=true `
    -p:EnableCompressionInSingleFile=false `
    -p:PublishDocumentationFiles=false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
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
