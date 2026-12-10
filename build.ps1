# Compile tout LutSwitch : moteur DWM natif (C++) + C# + tests. Ne touche pas au système.
#   .\build.ps1            compile (Release) et lance les tests
#   .\build.ps1 -Publish   + publie l'application dans dist\ (exe + lutswitch_dwm.dll)
#   .\build.ps1 -NoTests
param([switch]$Publish, [switch]$NoTests, [string]$Configuration = "Release")
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find "MSBuild\**\Bin\amd64\MSBuild.exe" | Select-Object -First 1
if (-not $msbuild) { throw "MSBuild + outils C++ (v143) introuvables : installer Visual Studio 2022 « Développement Desktop en C++ »." }

Write-Host "== moteur DWM (native/lutdwm, x64) ==" -ForegroundColor Cyan
& $msbuild native\lutdwm\lutdwm.vcxproj /p:Configuration=$Configuration /p:Platform=x64 /m /v:minimal /nologo
if ($LASTEXITCODE) { throw "échec compilation lutdwm" }

Write-Host "== C# ==" -ForegroundColor Cyan
dotnet build LutSwitch.sln -c $Configuration --nologo -v q
if ($LASTEXITCODE) { throw "échec compilation C#" }

if (-not $NoTests) {
    Write-Host "== tests (aucun accès au matériel) ==" -ForegroundColor Cyan
    dotnet test tests\LutSwitch.Tests\LutSwitch.Tests.csproj -c $Configuration --no-build --nologo
    if ($LASTEXITCODE) { throw "tests en échec" }
}

if ($Publish) {
    dotnet publish src\LutSwitch\LutSwitch.csproj -c $Configuration -o dist --nologo
    if (Test-Path tools) { Copy-Item tools dist -Recurse -Force }   # outils livrés (installer\fetch-tools.ps1)
    Copy-Item "artifacts\native\$Configuration\lutswitch_dwm.dll" dist\ -Force
    Write-Host "publié dans dist\" -ForegroundColor Green
}
