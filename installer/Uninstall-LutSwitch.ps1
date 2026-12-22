# Désinstalle LutSwitch. À faire AVANT : menu de l'icône, « Tout restaurer… » (pipeline NVIDIA neutre, moteur DWM retiré,
# tramage d'origine), puis « Quitter ». Ce script ne touche ni à l'écran ni au pilote : après confirmation, il retire les
# fichiers, le raccourci, la tâche de démarrage et l'entrée « Applications installées ». Les profils et les mesures ne sont
# supprimés que sur demande.
param([string]$Destination = $PSScriptRoot)
$ErrorActionPreference = "Stop"
$fr = (Get-UICulture).TwoLetterISOLanguageName -eq 'fr'
function T([string]$f, [string]$e) { if ($fr) { $f } else { $e } }
function Wait-Close { Read-Host (T "Entrée pour fermer" "Press Enter to close") | Out-Null }
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\LutSwitch'
try {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Destination', "`"$Destination`""
        exit 0
    }
    if (Get-Process LutSwitch -ErrorAction SilentlyContinue) {
        throw (T "LutSwitch est lancé. Dans le menu de l'icône : « Tout restaurer… », puis « Quitter ». Relancez ensuite la désinstallation." "LutSwitch is running. In the icon menu: « Restore everything… », then « Quit ». Then run the uninstaller again.")
    }
    Write-Host (T "Avez-vous fait « Tout restaurer… » dans LutSwitch ? Sinon, la dernière correction reste active jusqu'au redémarrage du PC." "Did you run « Restore everything… » in LutSwitch? If not, the last correction stays active until the PC restarts.") -ForegroundColor Yellow
    if ((Read-Host (T "Désinstaller LutSwitch de $Destination ? (o/N)" "Uninstall LutSwitch from $Destination? (y/N)")) -notmatch '^[oOyY]') { exit 0 }
    $keep = 'lutswitch.json', 'inputs', 'profiles', 'sauvegarde'
    $all = (Read-Host (T "Supprimer aussi la configuration, les profils, les mesures et la sauvegarde de l'état d'origine ($($keep -join ', ')) ? (o/N)" "Also delete the settings, profiles, measurements and the backup of the original state ($($keep -join ', '))? (y/N)")) -match '^[oOyY]'

    # cmd : schtasks écrit sur la sortie d'erreur quand la tâche n'existe pas, ce que Windows PowerShell prend pour une erreur
    cmd /c "schtasks /query /tn LutSwitch_Autostart >nul 2>&1"
    if ($LASTEXITCODE -eq 0) {
        cmd /c "schtasks /delete /tn LutSwitch_Autostart /f >nul 2>&1"
        if ($LASTEXITCODE -eq 0) { Write-Host (T "Tâche de démarrage supprimée." "Startup task removed.") }
        else { Write-Host (T "La tâche de démarrage LutSwitch_Autostart n'a pas pu être supprimée (Planificateur de tâches)." "The LutSwitch_Autostart startup task could not be removed (Task Scheduler).") -ForegroundColor Yellow }
    }
    $lnk = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'LutSwitch.lnk'
    if (Test-Path $lnk) { Remove-Item $lnk -Force; Write-Host (T "Raccourci supprimé." "Shortcut removed.") }

    foreach ($f in 'LutSwitch.exe', 'lutswitch_dwm.dll', 'README.md', 'README.fr.md', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'lutswitch.log') {
        $p = Join-Path $Destination $f; if (Test-Path $p) { Remove-Item $p -Force }
    }
    $tools = Join-Path $Destination 'tools'; if (Test-Path $tools) { Remove-Item $tools -Recurse -Force }
    if ($all) { foreach ($k in $keep) { $p = Join-Path $Destination $k; if (Test-Path $p) { Remove-Item $p -Recurse -Force } } }

    # copie du moteur DWM et des LUT actives : verrouillée tant que le moteur est chargé dans DWM
    $data = Join-Path $env:ProgramData 'LutSwitch'
    if (Test-Path $data) {
        try { Remove-Item $data -Recurse -Force }
        catch { Write-Host (T "$data est encore utilisé par Windows : supprimez ce dossier après un redémarrage." "$data is still in use by Windows: delete this folder after a restart.") -ForegroundColor Yellow }
    }
    # seulement si l'entrée est bien celle de ce dossier
    $entry = Get-ItemProperty $uninstallKey -ErrorAction SilentlyContinue
    if ($entry -and $entry.InstallLocation -eq $Destination) { Remove-Item $uninstallKey -Recurse -Force }

    Remove-Item (Join-Path $Destination 'Uninstall-LutSwitch.ps1') -Force -ErrorAction SilentlyContinue
    Set-Location $env:SystemRoot
    if (-not (Get-ChildItem $Destination -Force)) { Remove-Item $Destination -ErrorAction SilentlyContinue }
    else { Write-Host (T "Fichiers gardés dans $Destination." "Files kept in $Destination.") }
    Write-Host (T "LutSwitch est désinstallé." "LutSwitch is uninstalled.") -ForegroundColor Green
} catch {
    Write-Host ""
    Write-Host ((T "Échec : " "Failed: ") + $_.Exception.Message) -ForegroundColor Red
    Wait-Close
    exit 1
}
Wait-Close
