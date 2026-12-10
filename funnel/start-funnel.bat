@echo off
rem Thin wrapper so the script can still be double-clicked. All the work is in start-funnel.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-funnel.ps1" %*
if errorlevel 1 pause
