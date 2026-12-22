@echo off
rem Double-clic : installe LutSwitch (demande les droits administrateur). Aucun prerequis a installer.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-LutSwitch.ps1"
rem 0 = fait, 1 = erreur deja affichee par le script ; autre = PowerShell n'a pas pu lancer le script
if not "%errorlevel%"=="0" if not "%errorlevel%"=="1" pause
