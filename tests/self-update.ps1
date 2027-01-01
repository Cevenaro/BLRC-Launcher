#Requires -Version 7
# Lets a real launcher update itself to the next version, on a Windows desktop:
#   1. a damaged download is refused and the old launcher stays,
#   2. a new launcher that closes at once is rolled back,
#   3. a good one replaces the old one and starts.
# It builds its own launchers with a throwaway key and a server on this computer. Nothing is published.
param([Parameter(Mandatory)][string]$WorkDir, [int]$Port = 18080)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

$repo = Split-Path -Parent $PSScriptRoot
$site = Join-Path $WorkDir 'site'
$key = Join-Path $WorkDir 'launcher-key.json'
$app = Join-Path $WorkDir 'app\BLRC-Launcher-BETA.exe'
New-Item -ItemType Directory -Force -Path $site, (Split-Path $app) | Out-Null

function Invoke-Dotnet { dotnet @args; if ($LASTEXITCODE) { throw "dotnet $($args[0]) failed." } }
function Assert($Condition, [string]$Message) { if (-not $Condition) { throw "FAILED: $Message" }; Write-Host "ok: $Message" }
function Get-Hash([string]$Path) { (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Wait-Until([scriptblock]$Test, [string]$What, [int]$Seconds = 90) {
    $end = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $end) {
        $result = & $Test
        if ($result) { return $result }
        Start-Sleep -Milliseconds 500
    }
    Save-Screenshot 'timeout'
    throw "FAILED: timed out waiting for $What."
}

function Save-Screenshot([string]$Name) {
    $bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
    $bitmap = [System.Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
    $bitmap.Save((Join-Path $WorkDir "$Name.png"))
    $graphics.Dispose(); $bitmap.Dispose()
}

function Get-Launchers { @(Get-Process | Where-Object { $_.ProcessName -like 'BLRC-Launcher-BETA*' }) }

function Find-Element([int]$ProcessId, [string]$Property, [string]$Value) {
    $automation = [System.Windows.Automation.AutomationElement]
    $byProcess = [System.Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $ProcessId)
    $wanted = [System.Windows.Automation.PropertyCondition]::new($automation::"${Property}Property", $Value)
    foreach ($window in $automation::RootElement.FindAll('Children', $byProcess)) {
        $element = $window.FindFirst('Descendants', $wanted)
        if ($element) { return $element }
    }
}

# The OK button of a message box. "Name" alone also finds its text on some Windows versions.
function Find-Ok([int]$ProcessId) {
    $automation = [System.Windows.Automation.AutomationElement]
    $wanted = [System.Windows.Automation.AndCondition]::new(
        [System.Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $ProcessId),
        [System.Windows.Automation.PropertyCondition]::new($automation::NameProperty, 'OK'),
        [System.Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button))
    $automation::RootElement.FindFirst('Descendants', $wanted)
}

function Invoke-Button($Element) {
    $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Publish-Launcher([string]$Exe, [string]$Version) {
    Invoke-Dotnet run --project "$repo\src\BlrClientUpdate.Cli" -c Release -- launcher-release `
        --exe $Exe --version $Version --channel beta --notes 'Self-update test' --out $site --key $key
}

Invoke-Dotnet run --project "$repo\src\BlrClientUpdate.Cli" -c Release -- keygen --out $key
$publicKey = (Get-Content -LiteralPath $key -Raw | ConvertFrom-Json).public_key

$builds = @{}
foreach ($version in '90.0.0-beta.1', '90.0.0-beta.2') {
    $out = Join-Path $WorkDir "build-$version"
    Invoke-Dotnet publish "$repo\src\BlrClientUpdate.Launcher\BlrClientUpdate.Launcher.csproj" -c Release -r win-x64 --self-contained true `
        "-p:PublishSingleFile=true" "-p:IncludeNativeLibrariesForSelfExtract=true" "-p:IncludeAllContentForSelfExtract=true" `
        "-p:DebugType=none" "-p:Version=$version" "-p:LauncherUpdateUrl=http://127.0.0.1:$Port" "-p:LauncherUpdateKey=$publicKey" -o $out
    $builds[$version] = Join-Path $out 'BLRC Launcher.exe'
}

# Stands in for a new launcher that closes at once.
$stub = Join-Path $WorkDir 'stub'
New-Item -ItemType Directory -Force -Path $stub | Out-Null
'return 1;' | Set-Content -LiteralPath "$stub\Program.cs"
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net9.0</TargetFramework>
    <Version>90.0.0-beta.2</Version>
    <IncludeSourceRevisionInInformationalVersion>false</IncludeSourceRevisionInInformationalVersion>
  </PropertyGroup>
</Project>
'@ | Set-Content -LiteralPath "$stub\stub.csproj"
Invoke-Dotnet publish "$stub\stub.csproj" -c Release -r win-x64 --self-contained true "-p:PublishSingleFile=true" -o "$stub\out"

Copy-Item -LiteralPath $builds['90.0.0-beta.1'] -Destination $app
$oldHash = Get-Hash $app
$server = Start-Process python -ArgumentList '-m', 'http.server', $Port, '--bind', '127.0.0.1', '--directory', "`"$site`"" -PassThru -WindowStyle Hidden

try {
    # --- 1. Damaged download ---
    Publish-Launcher $builds['90.0.0-beta.2'] '90.0.0-beta.2'
    $file = Get-ChildItem -LiteralPath "$site\v1\files" | Select-Object -First 1
    $stream = [IO.File]::OpenWrite($file.FullName); $stream.WriteByte(0); $stream.Dispose()

    Start-Process -FilePath $app
    $first = Wait-Until { Get-Launchers | Select-Object -First 1 } 'the launcher'
    $button = Wait-Until { Find-Element $first.Id AutomationId LauncherUpdateButton } 'the launcher update button'
    Save-Screenshot '1-update-offered'
    $window = [System.Windows.Automation.AutomationElement]::FromHandle((Get-Process -Id $first.Id).MainWindowHandle).Current.BoundingRectangle
    foreach ($id in 'LauncherTitleText', 'BackToLiveButton', 'LauncherUpdateButton', 'LocateButton', 'FilesDataGrid', 'PlayButton') {
        $box = (Find-Element $first.Id AutomationId $id).Current.BoundingRectangle
        Assert ($box.Height -gt 15 -and $window.Contains($box)) "$id is fully visible ($box)"
    }
    Invoke-Button $button
    $ok = Wait-Until { Find-Ok $first.Id } 'the message about the damaged download'
    Save-Screenshot '2-damaged-download-refused'
    Assert ((Get-Hash $app) -eq $oldHash) 'a damaged download does not replace the launcher'
    Invoke-Button $ok

    # --- 2. New launcher that closes at once ---
    Publish-Launcher "$stub\out\stub.exe" '90.0.0-beta.2'
    $first.CloseMainWindow() | Out-Null
    Wait-Until { -not (Get-Launchers) } 'the launcher to close' | Out-Null
    Start-Process -FilePath $app
    $first = Wait-Until { Get-Launchers | Select-Object -First 1 } 'the launcher'
    Invoke-Button (Wait-Until { Find-Element $first.Id AutomationId LauncherUpdateButton } 'the launcher update button')
    $ok = Wait-Until { Find-Ok $first.Id } 'the message about the new launcher that closed'
    Save-Screenshot '3-broken-launcher-rolled-back'
    Assert ((Get-Hash $app) -eq $oldHash) 'the old launcher is back after the new one closed at once'
    Invoke-Button $ok
    $first.CloseMainWindow() | Out-Null
    Wait-Until { -not (Get-Launchers) } 'the launcher to close' | Out-Null

    # --- 3. Good update ---
    Publish-Launcher $builds['90.0.0-beta.2'] '90.0.0-beta.2'
    Start-Process -FilePath $app
    $first = Wait-Until { Get-Launchers | Select-Object -First 1 } 'the launcher'
    Invoke-Button (Wait-Until { Find-Element $first.Id AutomationId LauncherUpdateButton } 'the launcher update button')
    $second = Wait-Until { Get-Launchers | Where-Object { $_.Id -ne $first.Id } | Select-Object -First 1 } 'the new launcher' 180
    Wait-Until { -not (Get-Process -Id $first.Id -ErrorAction SilentlyContinue) } 'the old launcher to exit' | Out-Null
    Wait-Until { -not (Test-Path -LiteralPath "$app.old") } 'the old program file to be deleted' | Out-Null
    Assert ((Get-Hash $app) -eq (Get-Hash $builds['90.0.0-beta.2'])) 'the new launcher has replaced the old one'
    Assert (Get-Process -Id $second.Id -ErrorAction SilentlyContinue) 'the new launcher keeps running'
    $title = (Get-Process -Id $second.Id).MainWindowTitle
    Assert ($title -like '*v90.0.0 BETA 2') "the new launcher shows its version ($title)"
    Start-Sleep -Seconds 5
    $button = Find-Element $second.Id AutomationId LauncherUpdateButton
    Assert (-not $button -or $button.Current.IsOffscreen) 'the same version is not offered again'
    Save-Screenshot '4-updated'
    Assert ((Get-ChildItem -LiteralPath (Split-Path $app)).Name -join ',' -eq 'BLRC-Launcher-BETA.exe,launcher-beta.json') 'nothing else is left in the folder'
}
finally {
    Get-Launchers | Stop-Process -Force
    Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue
}
