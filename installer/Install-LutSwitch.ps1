# Installe LutSwitch dans %ProgramFiles%\LutSwitch (à lancer depuis le dossier du zip).
#   Garde la configuration existante (lutswitch.json), les profils et les sauvegardes.
#   Ne modifie ni le registre ni l'écran : seulement des fichiers + un raccourci du menu Démarrer.
param([string]$Destination = "$env:ProgramFiles\LutSwitch")
$ErrorActionPreference = "Stop"
$src = $PSScriptRoot
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Destination', "`"$Destination`""
    return
}
if (Get-Process LutSwitch -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Destination*" }) {
    throw "LutSwitch est lancé depuis $Destination : quitte-le (menu du tray → Quitter) puis relance l'installation."
}
New-Item -ItemType Directory -Force $Destination | Out-Null
foreach ($f in 'LutSwitch.exe', 'lutswitch_dwm.dll', 'README.md', 'README.fr.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'Uninstall-LutSwitch.ps1') {
    Copy-Item (Join-Path $src $f) $Destination -Force
}
# outils livrés (ArgyllCMS, PresentMon) : remplacés à chaque installation
$tsrc = Join-Path $src 'tools'
if (Test-Path $tsrc) {
    $tdst = Join-Path $Destination 'tools'
    if (Test-Path $tdst) { Remove-Item $tdst -Recurse -Force }
    Copy-Item $tsrc $tdst -Recurse
}
foreach ($d in 'inputs', 'profiles') { New-Item -ItemType Directory -Force (Join-Path $Destination $d) | Out-Null }
$lnk = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'LutSwitch.lnk'
$sh = New-Object -ComObject WScript.Shell
$s = $sh.CreateShortcut($lnk); $s.TargetPath = Join-Path $Destination 'LutSwitch.exe'; $s.WorkingDirectory = $Destination; $s.Save()
Write-Host "LutSwitch installé dans $Destination (raccourci : menu Démarrer → LutSwitch)." -ForegroundColor Green
Write-Host "Démarrage avec Windows : menu du tray → « Démarrer avec Windows »."
