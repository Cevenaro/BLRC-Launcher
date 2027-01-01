#Requires -Version 7
# Lets a real launcher update itself to the next version, on a Windows desktop:
#   1. a damaged download is refused and the old launcher stays,
#   2. a new launcher that closes at once is rolled back,
#   3. a good one replaces the old one and starts.
# It builds its own launchers and uses a server on this computer in place of GitHub. Nothing is published.
param([Parameter(Mandatory)][string]$WorkDir, [int]$Port = 18080)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing

$repo = Split-Path -Parent $PSScriptRoot
$site = Join-Path $WorkDir 'site'
$app = Join-Path $WorkDir 'app\BLRC-Launcher-BETA.exe'
New-Item -ItemType Directory -Force -Path "$site\files", (Split-Path $app) | Out-Null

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

# PowerShell 7 sees the button of a message box as a plain window without a click action, so it gets a click message.
Add-Type -Namespace Win32 -Name Native -MemberDefinition '[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);'
function Close-MessageBox($OkButton) {
    $click = 0xF5
    [Win32.Native]::PostMessage([IntPtr]$OkButton.Current.NativeWindowHandle, $click, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
}

function Invoke-Button($Element) {
    $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

# Asks again until it is gone, because the window ignores this while a message box is still closing.
function Close-Launcher {
    Wait-Until { Get-Launchers | ForEach-Object { $_.CloseMainWindow() | Out-Null }; -not (Get-Launchers) } 'the launcher to close' | Out-Null
}

# Puts a launcher where GitHub would have it. With -Damaged the download no longer matches the release.
function Publish-Launcher([string]$Exe, [string]$Version, [switch]$Damaged) {
    Copy-Item -LiteralPath $Exe -Destination "$site\files\launcher.exe" -Force
    $asset = @{
        name = 'BLRC-Launcher-BETA.exe'; size = (Get-Item -LiteralPath $Exe).Length; digest = "sha256:$(Get-Hash $Exe)"
        browser_download_url = "http://127.0.0.1:$Port/download/launcher.exe"
    }
    ConvertTo-Json -Depth 5 -InputObject @(@{ tag_name = "v$Version"; draft = $false; prerelease = $true; assets = @($asset) }) |
        Set-Content -LiteralPath "$site\releases.json"
    if ($Damaged) {
        $stream = [IO.File]::OpenWrite("$site\files\launcher.exe"); $stream.WriteByte(0); $stream.Dispose()
    }
}

$builds = @{}
foreach ($version in '90.0.0-beta.1', '90.0.0-beta.2') {
    $out = Join-Path $WorkDir "build-$version"
    Invoke-Dotnet publish "$repo\src\BlrClientUpdate.Launcher\BlrClientUpdate.Launcher.csproj" -c Release -r win-x64 --self-contained true `
        "-p:PublishSingleFile=true" "-p:IncludeNativeLibrariesForSelfExtract=true" "-p:IncludeAllContentForSelfExtract=true" `
        "-p:DebugType=none" "-p:Version=$version" "-p:LauncherReleasesUrl=http://127.0.0.1:$Port/releases.json" -o $out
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
# Redirects /download/ to /files/, because GitHub redirects its downloads too.
@'
import http.server, sys
class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *args): super().__init__(*args, directory=sys.argv[2])
    def do_GET(self):
        if not self.path.startswith('/download/'): return super().do_GET()
        self.send_response(302)
        self.send_header('Location', self.path.replace('/download/', '/files/', 1))
        self.send_header('Content-Length', '0')
        self.end_headers()
http.server.ThreadingHTTPServer(('127.0.0.1', int(sys.argv[1])), Handler).serve_forever()
'@ | Set-Content -LiteralPath "$WorkDir\server.py"
$server = Start-Process python -ArgumentList "`"$WorkDir\server.py`"", $Port, "`"$site`"" -PassThru -WindowStyle Hidden

try {
    # --- 1. Damaged download ---
    Publish-Launcher $builds['90.0.0-beta.2'] '90.0.0-beta.2' -Damaged

    Start-Process -FilePath $app
    $first = Wait-Until { Get-Launchers | Select-Object -First 1 } 'the launcher'
    $button = Wait-Until { Find-Element $first.Id AutomationId LauncherUpdateButton } 'the launcher update button'
    Save-Screenshot '1-update-offered'
    $window = [System.Windows.Automation.AutomationElement]::FromHandle((Get-Process -Id $first.Id).MainWindowHandle).Current.BoundingRectangle
    # Each page, and what has to fit on it. The window is at its highest here, with both bars.
    $pages = [ordered]@{
        PlayTab          = 'LauncherTitleText', 'BackToLiveButton', 'LauncherUpdateButton', 'FindGameButton', 'PlayButton'
        ModsTab          = 'ModsGrid', 'AccountButton'
        NodeTab          = , 'InstallButton'
        SettingsTab      = , 'LocateButton'
        FilesSettingsTab = , 'FilesDataGrid'
        ServersSettingsTab = , 'ServersTextBox'
        UpdateSettingsTab = , 'UpdateUrlBox'
    }
    foreach ($page in $pages.Keys) {
        (Find-Element $first.Id AutomationId $page).GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Seconds 1
        foreach ($id in $pages[$page]) {
            $box = (Find-Element $first.Id AutomationId $id).Current.BoundingRectangle
            Assert ($box.Height -gt 15 -and $window.Contains($box)) "$id is fully visible ($box)"
        }
        Save-Screenshot "1-$page"
    }
    Invoke-Button $button
    $ok = Wait-Until { Find-Element $first.Id Name OK } 'the message about the damaged download'
    Save-Screenshot '2-damaged-download-refused'
    Assert ((Get-Hash $app) -eq $oldHash) 'a damaged download does not replace the launcher'
    Close-MessageBox $ok

    # --- 2. New launcher that closes at once ---
    Publish-Launcher "$stub\out\stub.exe" '90.0.0-beta.2'
    Close-Launcher
    Start-Process -FilePath $app
    $first = Wait-Until { Get-Launchers | Select-Object -First 1 } 'the launcher'
    Invoke-Button (Wait-Until { Find-Element $first.Id AutomationId LauncherUpdateButton } 'the launcher update button')
    $ok = Wait-Until { Find-Element $first.Id Name OK } 'the message about the new launcher that closed'
    Save-Screenshot '3-broken-launcher-rolled-back'
    Assert ((Get-Hash $app) -eq $oldHash) 'the old launcher is back after the new one closed at once'
    Close-MessageBox $ok
    Close-Launcher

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
