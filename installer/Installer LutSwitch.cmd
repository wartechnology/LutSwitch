@echo off
rem Double-clic : installe LutSwitch (demande les droits administrateur). Aucun prerequis a installer.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-LutSwitch.ps1"
if errorlevel 1 pause

