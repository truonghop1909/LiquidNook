@echo off
title Liquid Nook Installer
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\Install-LiquidNook.ps1"
if %ERRORLEVEL% NEQ 0 (
    echo.
    echo [Loi] Cai dat khong thanh cong. Nhan phim bat ky de dong...
    pause >nul
)
