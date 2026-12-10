# Rassemble les outils tiers livrés dans le paquet, dans tools\ (non versionné) :
#   tools\argyll\bin\*.exe + License.txt  (ArgyllCMS, AGPL-3.0 : exécutables non modifiés, source chez argyllcms.com)
#   tools\PresentMon-*.exe + PresentMon-LICENSE.txt  (Intel PresentMon, MIT)
# Copie depuis les installations locales (aucun téléchargement) ; chemins modifiables en paramètres.
param(
    [string]$ArgyllDir = "",
    [string]$PresentMonDir = "$env:ProgramFiles\Intel\PresentMon"
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$tools = Join-Path $root "tools"

if (-not $ArgyllDir) {
    $dl = Join-Path $env:APPDATA "DisplayCAL\dl"
    $ArgyllDir = Get-ChildItem $dl -Directory -Filter "Argyll_V*" -ErrorAction SilentlyContinue |
        Sort-Object { [version]($_.Name -replace '^Argyll_V', '') } -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $ArgyllDir -or -not (Test-Path (Join-Path $ArgyllDir "bin\spotread.exe"))) { throw "ArgyllCMS introuvable : passer -ArgyllDir <dossier contenant bin\spotread.exe>" }

# Seulement les outils que LutSwitch lance (et dispwin, utile au dépannage).
$argyllTools = 'spotread', 'dispread', 'dispcal', 'dispwin', 'targen', 'colprof', 'collink'
$dst = Join-Path $tools "argyll\bin"
if (Test-Path (Join-Path $tools "argyll")) { Remove-Item (Join-Path $tools "argyll") -Recurse -Force }
New-Item -ItemType Directory -Force $dst | Out-Null
foreach ($t in $argyllTools) { Copy-Item (Join-Path $ArgyllDir "bin\$t.exe") $dst }
# profils de référence (Rec709.icm, DisplayP3.icm…) : collink en a besoin pour les LUT 3D
Copy-Item (Join-Path $ArgyllDir "ref") (Join-Path $tools "argyll") -Recurse -Force
foreach ($f in 'License.txt', 'ReadMe.txt') { if (Test-Path (Join-Path $ArgyllDir $f)) { Copy-Item (Join-Path $ArgyllDir $f) (Join-Path $tools "argyll") } }
$ver = (Split-Path $ArgyllDir -Leaf) -replace '^Argyll_V', ''
"ArgyllCMS $ver — exécutables non modifiés. Licence : AGPL-3.0 (License.txt).`r`nCode source : https://www.argyllcms.com/ (archive Argyll_V${ver}_src.zip).`r`n" |
    Set-Content (Join-Path $tools "argyll\SOURCE.txt") -Encoding utf8

$pm = Get-ChildItem (Join-Path $PresentMonDir "PresentMonConsoleApplication") -Filter "PresentMon*.exe" -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending | Select-Object -First 1
if (-not $pm) { throw "PresentMon (console) introuvable dans $PresentMonDir\PresentMonConsoleApplication" }
Get-ChildItem $tools -Filter "PresentMon*" -File -ErrorAction SilentlyContinue | Remove-Item -Force
Copy-Item $pm.FullName $tools
Copy-Item (Join-Path $PresentMonDir "LICENSE.txt") (Join-Path $tools "PresentMon-LICENSE.txt")

$size = (Get-ChildItem $tools -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Outils prêts dans tools\ : ArgyllCMS {0} ({1} outils), {2} — {3:0.0} Mo" -f $ver, $argyllTools.Count, $pm.Name, $size) -ForegroundColor Green
