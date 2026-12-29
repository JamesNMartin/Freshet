# Runs the real setup program: installs, updates from WinTorrent 0.5.0, and uninstalls, each time looking at what is left.
# It installs into this Windows account and deletes the settings of Freshet and WinTorrent, so it is meant for a throwaway
# machine such as GitHub's runners. Needs PowerShell 7.
param(
    [Parameter(Mandatory)][string]$Setup,       # Freshet-<version>-x64-Setup.exe
    [Parameter(Mandatory)][string]$Zip,         # Freshet-<version>-win-x64.zip, which holds the same files
    [Parameter(Mandatory)][string]$FormerSetup, # WinTorrent-0.5.0-x64-Setup.exe
    [switch]$DeleteMySettings
)
$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS -and -not $DeleteMySettings) { throw 'This deletes the settings of Freshet and WinTorrent on this computer. Pass -DeleteMySettings if that is fine.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.IO.Compression.FileSystem, System.Security.Cryptography.ProtectedData

$local = [Environment]::GetFolderPath('LocalApplicationData')
$startMenu = [Environment]::GetFolderPath('Programs')
$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$scratch = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "installer-test-$PID")).FullName
$downloads = (New-Item -ItemType Directory "$scratch/downloads").FullName
$version = ([IO.Path]::GetFileName($Setup) -split '-')[1]
$port = 18080
$script:failed = @()

function Step([string]$Text) { Write-Host "`n== $Text" }

function Check([string]$What, $Passed) {
    if ($Passed) { Write-Host "  ok    $What"; return }
    Write-Host "  WRONG $What"
    if ($env:GITHUB_ACTIONS) { Write-Host "::error title=Installer::$What" }
    $script:failed += $What
}

function WaitFor([scriptblock]$Condition, [int]$Seconds = 60) {
    $until = (Get-Date).AddSeconds($Seconds)
    while (-not (& $Condition)) {
        if ((Get-Date) -gt $until) { return $false }
        Start-Sleep -Milliseconds 300
    }
    $true
}

# ---- Programs ----------------------------------------------------------------------------------------------------

function Start-Program([string]$File, [string]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($File, $Arguments)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $scratch
    [Diagnostics.Process]::Start($start)
}

# Waits for the program alone. Start-Process -Wait would also wait for the helper that an uninstall leaves behind.
function Invoke-Program([string]$File, [string]$Arguments) {
    $process = Start-Program $File $Arguments
    if (-not $process.WaitForExit(180000)) { $process.Kill($true); throw "$File $Arguments did not end." }
    $process.ExitCode
}

# Starts a command from the registry the way Windows does.
function Split-Command([string]$Command) {
    if ($Command -notmatch '^"([^"]+)" (.+)$') { throw "Not a usable command: $Command" }
    $Matches[1], $Matches[2]
}

function Get-Uninstall([string]$Name) { Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$Name" -ErrorAction Ignore }
function Get-Default([string]$Key) { (Get-Item "HKCU:\Software\Classes\$Key" -ErrorAction Ignore)?.GetValue('') }
function Get-RunValue([string]$Name) { (Get-Item $run -ErrorAction Ignore)?.GetValue($Name) }

# ---- The running app, over its web interface ---------------------------------------------------------------------

function Invoke-Api([string]$Action, $Form) {
    $address = "http://127.0.0.1:$port/api/v2/$Action"
    if ($null -eq $Form) { Invoke-RestMethod $address -TimeoutSec 20 } else { Invoke-RestMethod $address -Method Post -Form $Form -TimeoutSec 20 }
}

function Start-App([string]$Name) {
    $script:app = Start-Program "$local\Programs\$Name\$Name.exe" '--minimized'
    if (-not (WaitFor { try { $script:appVersion = Invoke-Api 'app/version'; $true } catch { $false } } 90)) {
        Get-Content "$local\$Name\log.txt" -ErrorAction Ignore | Write-Host
        throw "$Name did not start."
    }
}

function Stop-App {
    Invoke-Api 'app/shutdown' @{ now = '1' } | Out-Null
    if (-not $script:app.WaitForExit(40000)) { $script:app.Kill(); throw 'The app did not close.' }
}

# Settings with a web interface to drive the app by, and a saved VPN. The network stays "VPN only" and the VPN off, so nothing is transferred.
function Write-Data([string]$Folder) {
    New-Item -ItemType Directory $Folder | Out-Null
    @{ WebEnabled = $true; WebBypassLocalhost = $true; WebPort = $port; WebPasswordHash = 'none'; VpnAutoConnect = $false; ShowCountries = $false; StartWithWindows = $true; MaxActiveDownloads = 7 } |
        ConvertTo-Json | Set-Content "$Folder/settings.json"
    $vpn = @{ ActiveId = 'test'; Items = @(@{ Id = 'test'; Kind = 3; Name = 'Installer test'; Location = ''; Files = @(@{ Name = 'nowhere'; Text = "[Interface]`n[Peer]`n" }) }) } | ConvertTo-Json -Depth 5 -Compress
    [IO.File]::WriteAllBytes("$Folder/vpn.dat", [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($vpn), [Text.Encoding]::UTF8.GetBytes('WinTorrent.Mullvad.v1'), 'CurrentUser'))
}

# A torrent of one file with 16 KiB of zeros, which is already in the download folder.
function Add-Torrent {
    $content = [byte[]]::new(16384)
    [IO.File]::WriteAllBytes("$downloads/zeros.bin", $content)
    $latin = [Text.Encoding]::Latin1
    $pieces = $latin.GetString([Security.Cryptography.SHA1]::HashData($content))
    [IO.File]::WriteAllBytes("$scratch/zeros.torrent", $latin.GetBytes("d4:infod6:lengthi16384e4:name9:zeros.bin12:piece lengthi16384e6:pieces20:${pieces}7:privatei1eee"))
    Invoke-Api 'torrents/add' @{ torrents = Get-Item "$scratch/zeros.torrent"; savepath = $downloads; category = 'kept'; stopped = 'true' } | Out-Null
}

function Test-Data([string]$Api) {
    $torrents = @(Invoke-Api 'torrents/info')
    Check 'the torrent is still listed, with its folder and category' ($torrents.Count -eq 1 -and $torrents[0].name -eq 'zeros.bin' -and $torrents[0].category -eq 'kept' -and $torrents[0].save_path.TrimEnd('\') -eq $downloads)
    Check 'a changed setting is still there' ((Invoke-Api 'app/preferences').max_active_downloads -eq 7)
    Check 'the VPN sign-in can still be read' ((Invoke-Api "$Api/vpn").state -eq 'Disconnected')
}

# ---- What an installation adds -----------------------------------------------------------------------------------

function Get-Files([string]$Folder) { @(Get-ChildItem -LiteralPath $Folder -Recurse -File -Force | ForEach-Object { [IO.Path]::GetRelativePath($Folder, $_.FullName) }) }

function Test-Installed([string]$Folder) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    $expected = @($archive.Entries | Where-Object Name | ForEach-Object { '{0} {1}' -f ($_.FullName -replace '^Freshet[\\/]' -replace '/', '\'), $_.Length }) | Sort-Object
    $archive.Dispose()
    $found = @(Get-ChildItem -LiteralPath $Folder -Recurse -File -Force | Where-Object Name -ne 'installed-files.txt' | ForEach-Object { '{0} {1}' -f [IO.Path]::GetRelativePath($Folder, $_.FullName), $_.Length }) | Sort-Object
    Check "all $($expected.Count) files are installed" ($expected.Count -gt 50 -and -not (Compare-Object $expected $found))
    $entry = Get-Uninstall Freshet
    Check 'Windows lists the app' ($entry.DisplayName -eq 'Freshet' -and $entry.DisplayVersion -eq $version -and $entry.InstallLocation -eq $Folder -and $entry.EstimatedSize -gt 0)
    Check 'the uninstall commands are registered' ($entry.UninstallString -eq "`"$Folder\Freshet.exe`" --uninstall" -and $entry.QuietUninstallString -eq "`"$Folder\Freshet.exe`" --uninstall --silent")
    Check 'the Start menu has a shortcut to it' ((Test-Path "$startMenu\Freshet.lnk") -and (New-Object -ComObject WScript.Shell).CreateShortcut("$startMenu\Freshet.lnk").TargetPath -eq "$Folder\Freshet.exe")
    Check 'the desktop has none' (-not (Test-Path "$desktop\Freshet.lnk"))
    foreach ($type in 'Freshet.Torrent', 'Freshet.Magnet') { Check "$type opens with it" ((Get-Default "$type\shell\open\command") -eq "`"$Folder\Freshet.exe`" --open `"%1`"") }
    Check 'it is offered as a default app' ((Get-Item 'HKCU:\Software\RegisteredApplications').GetValue('Freshet') -eq 'Software\Freshet\Capabilities' -and (Test-Path 'HKCU:\Software\Freshet\Capabilities\UrlAssociations'))
    Check 'the unpacked setup files are gone' (WaitFor { -not (Get-ChildItem ([IO.Path]::GetTempPath()) -Directory -Filter "Freshet-Setup-*") } 10)
}

function Test-Unregistered([string]$Name) {
    Check "Windows no longer lists $Name" (-not (Get-Uninstall $Name))
    Check "the $Name shortcuts are gone" (-not (Test-Path "$startMenu\$Name.lnk") -and -not (Test-Path "$desktop\$Name.lnk"))
    Check "$Name no longer starts with Windows" ($null -eq (Get-RunValue $Name))
    $left = @("HKCU:\Software\Classes\$Name.Torrent", "HKCU:\Software\Classes\$Name.Magnet", "HKCU:\Software\$Name" | Where-Object { Test-Path $_ })
    if ((Get-Item 'HKCU:\Software\RegisteredApplications' -ErrorAction Ignore)?.GetValue($Name)) { $left += 'RegisteredApplications' }
    if ((Get-Item 'HKCU:\Software\Classes\.torrent\OpenWithProgids' -ErrorAction Ignore)?.GetValueNames() -contains "$Name.Torrent") { $left += '.torrent' }
    Check "nothing of $Name is left in the registry $left" (-not $left)
}

function Test-FolderGone([string]$Folder, [int]$Seconds = 60) {
    $gone = WaitFor { -not (Test-Path -LiteralPath $Folder) } $Seconds
    if (-not $gone) { $left = Get-Files $Folder; Write-Host "  $($left.Count) files left: $($left | Select-Object -First 10)" }
    Check "the program folder is gone" $gone
}

function Install-Freshet([string]$Arguments = '--silent') { Check 'the setup succeeds' ((Invoke-Program $Setup $Arguments) -eq 0) }

function Uninstall-Quietly {
    $file, $arguments = Split-Command (Get-Uninstall Freshet).QuietUninstallString
    Check 'the uninstall succeeds' ((Invoke-Program $file $arguments) -eq 0)
}

# Puts back the program when a check has failed, so that the next one starts from a known state.
function Clear-Program([string]$Folder) { if (Test-Path -LiteralPath $Folder) { Start-Sleep 20; Remove-Item -LiteralPath $Folder -Recurse -Force } }

# ---- The uninstall window ----------------------------------------------------------------------------------------

function Find-Control($Window, [string]$Id) {
    $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
    $script:control = $null
    if (-not (WaitFor { $script:control = $Window.FindFirst('Descendants', $condition); $script:control } 20)) { throw "The window has no $Id." }
    $script:control
}

function Click($Window, [string]$Id) { (Find-Control $Window $Id).GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }

# Clicks through the window that Windows' settings open. Returns what the window says at the end.
function Uninstall-InWindow([bool]$DeleteData, [int]$StaySeconds = 0) {
    $file, $arguments = Split-Command (Get-Uninstall Freshet).UninstallString
    $process = Start-Program $file $arguments
    $mine = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
    $script:window = $null
    if (-not (WaitFor { $script:window = [Windows.Automation.AutomationElement]::RootElement.FindFirst('Children', $mine); $script:window } 60)) { $process.Kill(); throw 'The uninstall window did not open.' }
    $window = $script:window
    $box = (Find-Control $window 'RemoveData').GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    Check 'deleting the settings is off at first' ($box.Current.ToggleState -eq 'Off')
    if ($DeleteData) { $box.Toggle() }
    Click $window 'Main'
    Check 'the window says that it is done' (WaitFor { (Find-Control $window 'Headline').Current.Name -eq 'Freshet was uninstalled' } 60)
    $text = (Find-Control $window 'Intro').Current.Name
    Start-Sleep $StaySeconds
    Check 'the window stays open until it is closed' (-not $process.HasExited)
    Click $window 'CloseButton'
    if (-not $process.WaitForExit(30000)) { $process.Kill(); Check 'the window closes' $false }
    $text
}

# ==================================================================================================================

$program, $data = "$local\Programs\Freshet", "$local\Freshet"
$formerProgram, $formerData = "$local\Programs\WinTorrent", "$local\WinTorrent"
foreach ($folder in $program, $data, $formerProgram, $formerData) { if (Test-Path $folder) { if ($DeleteMySettings) { Remove-Item $folder -Recurse -Force } else { throw "$folder exists already." } } }

Step 'Install on a clean computer'
Install-Freshet
Test-Installed $program
Check 'it does not start with Windows by itself' ($null -eq (Get-RunValue Freshet))

Step 'Use the app, then uninstall it silently'
Write-Data $data
Start-App Freshet
Check "version $version runs" ($appVersion -eq "v$version")
Add-Torrent
Test-Data freshet
Check 'uninstalling is refused while the app runs' ((Invoke-Program "$program\Freshet.exe" '--uninstall --silent') -eq 1 -and (Get-Uninstall Freshet) -and (Test-Path "$program\Freshet.exe"))
Stop-App
if (-not (Test-Path $run)) { New-Item $run -Force | Out-Null }
Set-ItemProperty $run Freshet "`"$program\Freshet.exe`" --minimized" # as the setting in the app does
$before = Get-Files $data
Uninstall-Quietly
Test-Unregistered Freshet
Test-FolderGone $program
Check 'the settings stay' ($before.Count -gt 3 -and -not (Compare-Object $before (Get-Files $data)))
Clear-Program $program

Step 'Install into a folder with an unusual name, and keep a foreign file there'
$odd = "$scratch\My [apps] & Ünï"
Install-Freshet "--silent --folder `"$odd`""
Test-Installed $odd
Set-Content -LiteralPath "$odd\Assets\mine.txt" 'mine'
Uninstall-Quietly
Test-Unregistered Freshet
Check 'only the foreign file is left' (WaitFor { "$(Get-ChildItem -LiteralPath $odd -Recurse -File -Force | ForEach-Object Name)" -eq 'mine.txt' })

Step 'Uninstall in the window and keep the settings'
Install-Freshet
$text = Uninstall-InWindow $false
Check "the window says that the settings are kept: $text" ($text -like 'Your settings are still there*')
Test-Unregistered Freshet
Test-FolderGone $program
Check 'the settings stay' (-not (Compare-Object $before (Get-Files $data)))
Clear-Program $program

Step 'Uninstall in the window and delete the settings, leaving the window open for a while'
Install-Freshet
$text = Uninstall-InWindow $true 150
Check "the window says that the settings are deleted: $text" ($text -eq 'Your settings were deleted too.')
Test-Unregistered Freshet
Test-FolderGone $program
Check 'the settings are gone' (-not (Test-Path $data))
Check 'the downloaded file stays' (Test-Path "$downloads\zeros.bin")
Clear-Program $program

Step 'Install and use WinTorrent 0.5.0'
Check 'the setup succeeds' ((Invoke-Program $FormerSetup '--silent') -eq 0)
Check 'Windows lists it' ((Get-Uninstall WinTorrent).DisplayVersion -eq '0.5.0' -and (Test-Path "$startMenu\WinTorrent.lnk") -and (Get-Default 'WinTorrent.Torrent\shell\open\command'))
Write-Data $formerData
Start-App WinTorrent
Check 'version 0.5.0 runs' ($appVersion -eq 'v0.5.0')
Add-Torrent
Test-Data wintorrent

Step 'Update it to Freshet'
Check 'the setup refuses while WinTorrent runs' ((Invoke-Program $Setup '--silent') -eq 1 -and (Test-Path "$formerProgram\WinTorrent.exe") -and (Get-Uninstall WinTorrent) -and -not (Get-Uninstall Freshet))
Stop-App
Set-ItemProperty $run WinTorrent "`"$formerProgram\WinTorrent.exe`" --minimized"
$before = Get-Files $formerData
Copy-Item $formerData "$scratch\former" -Recurse
Install-Freshet
Test-Installed $program
Test-Unregistered WinTorrent
Check 'the program folder of WinTorrent is gone' (-not (Test-Path $formerProgram))
Check 'Freshet starts with Windows instead' ((Get-RunValue Freshet) -eq "`"$program\Freshet.exe`" --minimized")
Check 'the settings wait for the first start' (-not (Compare-Object $before (Get-Files $formerData)) -and -not (Test-Path $data))
Start-App Freshet
Check 'the settings moved' (-not (Test-Path $formerData) -and -not (Compare-Object $before (Get-Files $data) | Where-Object SideIndicator -eq '<='))
Test-Data freshet
Stop-App
Uninstall-Quietly
Test-Unregistered Freshet
Test-FolderGone $program
Check 'the settings stay' (Test-Path "$data\settings.json")
Clear-Program $program

Step 'Delete the settings of WinTorrent when Freshet was never opened'
Remove-Item $data -Recurse -Force
Copy-Item "$scratch\former" $formerData -Recurse
Install-Freshet
$text = Uninstall-InWindow $true
Check "the window says that the settings are deleted: $text" ($text -eq 'Your settings were deleted too.')
Test-FolderGone $program
Check 'the settings are gone under both names' (-not (Test-Path $data) -and -not (Test-Path $formerData))

Remove-Item -LiteralPath $scratch -Recurse -Force
if ($failed) { throw "$($failed.Count) checks failed:`n$($failed -join "`n")" }
"`nEverything passed."
