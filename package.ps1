# Builds what people download, into artifacts/: a setup program and a zip. Both bring .NET and the Windows App SDK along.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$out = Join-Path $root 'artifacts'
$work = Join-Path $out 'build'
$version = ([xml](Get-Content "$root/Directory.Build.props")).Project.PropertyGroup.Version
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory -Force $work | Out-Null

function Publish([string]$Project, [string]$Folder, [string[]]$More) {
    dotnet publish "$root/src/$Project" -c Release -r win-x64 --self-contained -o $Folder -v q -nologo @More
    if ($LASTEXITCODE) { throw "Publishing $Project failed." }
}

$app = Join-Path $work 'WinTorrent'
Publish 'WinTorrent.App' $app @('-p:Platform=x64')
if (-not (Test-Path "$app/WinTorrent.exe")) { throw 'WinTorrent.exe was not built.' }
Copy-Item "$root/README.md", "$root/THIRD-PARTY-NOTICES.md" $app

Add-Type -AssemblyName System.IO.Compression.FileSystem
$payload = Join-Path $work 'program.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($app, $payload, 'Optimal', $false)
Publish 'WinTorrent.Setup' "$work/setup" @("-p:Payload=$payload")
Copy-Item "$work/setup/WinTorrent-Setup.exe" "$out/WinTorrent-$version-x64-Setup.exe" -Force

$zip = "$out/WinTorrent-$version-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip }
[IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, 'Optimal', $true)
Remove-Item -Recurse -Force $work
Get-ChildItem $out -File -Filter "WinTorrent-$version-*" | ForEach-Object { '{0}  {1:N1} MB  SHA-256 {2}' -f $_.Name, ($_.Length / 1MB), (Get-FileHash $_).Hash }
