# Fabrique le paquet de distribution : release\LutSwitch-<version>-win-x64.zip (+ .sha256).
# Contient uniquement l'application, les scripts d'installation, README et licences (aucune config, mesure ni journal).
param([switch]$NoBuild)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
if (-not $NoBuild) { & .\build.ps1 -Publish }
if (-not (Test-Path tools\argyll\bin\spotread.exe) -or -not (Get-ChildItem tools -Filter "PresentMon*.exe" -ErrorAction SilentlyContinue)) { & .\installer\fetch-tools.ps1 }
$ver = ([xml](Get-Content src\LutSwitch\LutSwitch.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$stage = Join-Path $root "release\LutSwitch-$ver"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item dist\LutSwitch.exe, dist\lutswitch_dwm.dll, README.md, README.fr.md, LICENSE, THIRD_PARTY_NOTICES.md, installer\Install-LutSwitch.ps1, installer\Uninstall-LutSwitch.ps1, "installer\Installer LutSwitch.cmd" $stage
Copy-Item tools (Join-Path $stage "tools") -Recurse
$zip = Join-Path $root "release\LutSwitch-$ver-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path "$stage\*" -DestinationPath $zip
(Get-FileHash $zip -Algorithm SHA256).Hash.ToLower() + "  " + (Split-Path $zip -Leaf) | Set-Content "$zip.sha256" -Encoding ascii
Remove-Item $stage -Recurse -Force
Write-Host "Paquet : $zip" -ForegroundColor Green
