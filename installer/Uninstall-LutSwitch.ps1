# Désinstalle LutSwitch. À faire AVANT : menu du tray → « Tout restaurer… » (pipeline NVIDIA neutre, moteur DWM retiré,
# tramage d'origine), puis « Quitter ». Ce script ne touche ni à l'écran ni au pilote : il retire les fichiers,
# le raccourci et la tâche de démarrage, après confirmation. Les profils/mesures ne sont supprimés que si tu le demandes.
param([string]$Destination = $PSScriptRoot)
$ErrorActionPreference = "Stop"
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Start-Process pwsh -Verb RunAs -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Destination', "`"$Destination`""
    return
}
if (Get-Process LutSwitch -ErrorAction SilentlyContinue) { throw "LutSwitch est lancé : « Tout restaurer… » puis « Quitter » dans le menu du tray, ensuite relance ce script." }
Write-Host "Avant de continuer : as-tu fait « Tout restaurer… » dans LutSwitch ? (sinon la dernière calibration reste active jusqu'au redémarrage)" -ForegroundColor Yellow
if ((Read-Host "Désinstaller LutSwitch de $Destination ? (o/N)") -notmatch '^[oOyY]') { return }
schtasks /query /tn LutSwitch_Autostart *> $null; if ($LASTEXITCODE -eq 0) { schtasks /delete /tn LutSwitch_Autostart /f | Out-Null; "tâche de démarrage supprimée" }
$lnk = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'LutSwitch.lnk'; if (Test-Path $lnk) { Remove-Item $lnk; "raccourci supprimé" }
foreach ($f in 'LutSwitch.exe', 'lutswitch_dwm.dll', 'README.md', 'README.fr.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'lutswitch.log') {
    $p = Join-Path $Destination $f; if (Test-Path $p) { Remove-Item $p -Force }
}
$keep = 'lutswitch.json', 'inputs', 'profiles', 'sauvegarde'
if ((Read-Host "Supprimer aussi la configuration, les profils, les mesures et la sauvegarde d'état ($($keep -join ', ')) ? (o/N)") -match '^[oOyY]') {
    foreach ($k in $keep) { $p = Join-Path $Destination $k; if (Test-Path $p) { Remove-Item $p -Recurse -Force } }
}
$tools = Join-Path $Destination 'tools'; if (Test-Path $tools) { Remove-Item $tools -Recurse -Force }
Remove-Item (Join-Path $Destination 'Uninstall-LutSwitch.ps1') -Force
if (-not (Get-ChildItem $Destination -Force)) { Remove-Item $Destination }
Write-Host "LutSwitch désinstallé." -ForegroundColor Green
