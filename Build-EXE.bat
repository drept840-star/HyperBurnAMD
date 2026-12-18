@echo off
title Building HyperBurnAMD.exe (Standalone Windows x64)
echo ============================================================
echo   HYPERBURN AMD - Building Standalone Windows .EXE
echo ============================================================
echo.

where dotnet >nul 2>nul
if %errorlevel% neq 0 (
    echo [!] .NET 8 SDK not found!
    echo     Install it cleanly via PowerShell / Winget:
    echo       winget install Microsoft.DotNet.SDK.8
    echo     Then double-click Build-EXE.bat again.
    echo.
    pause
    exit /b 1
)

dotnet publish HyperBurnAMD.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true ^
  -o ".\dist"

if %errorlevel% neq 0 (
    echo.
    echo [X] Build failed. Check errors above.
    pause
    exit /b 1
)

echo.
echo ============================================================
echo   SUCCESS! Your standalone EXE is ready:
echo   %cd%\dist\HyperBurnAMD.exe
echo ============================================================
start "" explorer.exe "%cd%\dist"
pause
