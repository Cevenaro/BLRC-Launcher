#Requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Definition
$projectPath = Join-Path $repoRoot 'src\BlrClientUpdate.Launcher\BlrClientUpdate.Launcher.csproj'
$distDir = Join-Path $repoRoot 'dist'
$appDir = Join-Path $distDir 'BLRC Launcher'
$outputExe = Join-Path $appDir 'BLRC Launcher.exe'
$legacySingleExe = Join-Path $distDir 'BLRC Launcher.exe'
$legacyBlreExe = Join-Path $distDir 'BLRE Launcher.exe'

[xml]$projXml = Get-Content -LiteralPath $projectPath
$version = ($projXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1).Trim()
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "Could not determine <Version> from '$projectPath'."
}
$zipPath = Join-Path $distDir ("BLRC Launcher v{0}.zip" -f $version)

Write-Host "Publishing self-contained BLRC Launcher v$version (clean folder, no compressed single-file overlay)..." -ForegroundColor Cyan

if (-not (Test-Path -LiteralPath $distDir)) {
    New-Item -ItemType Directory -Path $distDir | Out-Null
}

# Preserve existing local launcher.json if present inside appDir, then clean output folder.
$savedSettings = $null
$settingsInApp = Join-Path $appDir 'launcher.json'
if (Test-Path -LiteralPath $settingsInApp) {
    $savedSettings = Get-Content -LiteralPath $settingsInApp -Raw
}

foreach ($stale in @($legacyBlreExe, $legacySingleExe, $zipPath)) {
    if (Test-Path -LiteralPath $stale) {
        Remove-Item -LiteralPath $stale -Force
    }
}
if (Test-Path -LiteralPath $appDir) {
    Remove-Item -LiteralPath $appDir -Recurse -Force
}

& dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:EnableCompressionInSingleFile=false `
    -p:IncludeNativeLibrariesForSelfExtract=false `
    -p:PublishDocumentationFiles=false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $appDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

if (-not (Test-Path -LiteralPath $outputExe)) {
    throw "Expected launcher output was not created at '$outputExe'."
}
$juicePath = Join-Path $appDir 'juice.dll'
if (-not (Test-Path -LiteralPath $juicePath)) {
    throw "Expected side-by-side native library was not found at '$juicePath'."
}

# Remove any accidental launcher.json before zipping so release zip stays clean.
if (Test-Path -LiteralPath $settingsInApp) {
    Remove-Item -LiteralPath $settingsInApp -Force
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $appDir,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $true)

# Restore local launcher.json after creating the clean release zip.
if ($null -ne $savedSettings) {
    Set-Content -LiteralPath $settingsInApp -Value $savedSettings -NoNewline
}

$exeItem = Get-Item -LiteralPath $outputExe
$zipItem = Get-Item -LiteralPath $zipPath
$exeSha = (Get-FileHash -LiteralPath $outputExe -Algorithm SHA256).Hash.ToLowerInvariant()
$zipSha = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$fileCount = (Get-ChildItem -LiteralPath $appDir -Recurse -File).Count

Write-Host ""
Write-Host "Build succeeded:" -ForegroundColor Green
Write-Host "  Folder : $appDir ($fileCount files)"
Write-Host ("  Exe    : {0} ({1:N0} bytes, SHA256 {2})" -f $exeItem.FullName, $exeItem.Length, $exeSha)
Write-Host ("  Zip    : {0} ({1:N0} bytes / {2:N2} MB, SHA256 {3})" -f $zipItem.FullName, $zipItem.Length, ($zipItem.Length / 1MB), $zipSha)
