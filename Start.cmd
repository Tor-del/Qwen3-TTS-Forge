@echo off
setlocal
set "STUDIO_EXE=%~dp0Studio\bin\Release\net10.0-windows10.0.19041.0\win-x64\Qwen3TtsForge.exe"
if not exist "%STUDIO_EXE%" (
    echo Build missing. Run Setup.ps1 first.
    pause
    exit /b 1
)
start "" "%STUDIO_EXE%"
