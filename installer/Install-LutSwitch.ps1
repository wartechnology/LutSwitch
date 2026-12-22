# Installe LutSwitch dans %ProgramFiles%\LutSwitch (à lancer depuis le dossier du zip).
#   Garde la configuration existante (lutswitch.json), les profils et les sauvegardes. Ne touche pas à l'écran.
#   Registre : une seule clé, celle qui affiche LutSwitch dans Paramètres > Applications installées
#   (HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\LutSwitch), retirée par Uninstall-LutSwitch.ps1.
param([string]$Destination = "$env:ProgramFiles\LutSwitch")
$ErrorActionPreference = "Stop"
$fr = (Get-UICulture).TwoLetterISOLanguageName -eq 'fr'
function T([string]$f, [string]$e) { if ($fr) { $f } else { $e } }
function Wait-Close { Read-Host (T "Entrée pour fermer" "Press Enter to close") | Out-Null }
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\LutSwitch'
$src = $PSScriptRoot
try {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Destination', "`"$Destination`""
        exit 0
    }
    if (Get-Process LutSwitch -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Destination\*" }) {
        throw (T "LutSwitch est lancé depuis $Destination. Quittez-le (menu de l'icône, Quitter), puis relancez l'installation." "LutSwitch is running from $Destination. Quit it (icon menu, Quit), then run the installer again.")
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
    $exe = Join-Path $Destination 'LutSwitch.exe'
    $lnk = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'LutSwitch.lnk'
    $s = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk); $s.TargetPath = $exe; $s.WorkingDirectory = $Destination; $s.Save()

    # entrée dans « Applications installées »
    $size = [int]((Get-ChildItem $Destination -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
    New-Item -Path $uninstallKey -Force | Out-Null
    $values = @{
        DisplayName = 'LutSwitch'; DisplayVersion = ((Get-Item $exe).VersionInfo.ProductVersion -split '\+')[0]; Publisher = 'LutSwitch'
        DisplayIcon = $exe; InstallLocation = $Destination
        UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $Destination 'Uninstall-LutSwitch.ps1')`""
    }
    foreach ($k in $values.Keys) { New-ItemProperty -Path $uninstallKey -Name $k -Value $values[$k] -PropertyType String -Force | Out-Null }
    foreach ($n in @{ NoModify = 1; NoRepair = 1; EstimatedSize = $size }.GetEnumerator()) { New-ItemProperty -Path $uninstallKey -Name $n.Key -Value $n.Value -PropertyType DWord -Force | Out-Null }

    Write-Host (T "LutSwitch est installé dans $Destination (raccourci dans le menu Démarrer)." "LutSwitch is installed in $Destination (shortcut in the Start menu).") -ForegroundColor Green
    Write-Host (T "Démarrage avec Windows : menu de l'icône LutSwitch, « Démarrer avec Windows »." "Start with Windows: LutSwitch icon menu, « Start with Windows ».")
    Write-Host (T "Désinstallation : Paramètres > Applications installées." "Uninstall: Settings > Installed apps.")
} catch {
    Write-Host ""
    Write-Host ((T "Échec : " "Failed: ") + $_.Exception.Message) -ForegroundColor Red
    Wait-Close
    exit 1
}
Wait-Close
