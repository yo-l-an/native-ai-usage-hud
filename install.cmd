@echo off
rem Double-click friendly wrapper: build + install AI Usage HUD for the current user.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
if errorlevel 1 pause
