@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0fake-vmrun.ps1" %*
exit /b %errorlevel%
