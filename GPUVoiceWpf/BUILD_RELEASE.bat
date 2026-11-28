@echo off
setlocal
cd /d "%~dp0"
dotnet publish -c Release -r win-x64 --self-contained true ^
  /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true ^
  /p:DebugType=None /p:DebugSymbols=false
if errorlevel 1 (
  echo.
  echo Build that bai.
  pause
  exit /b 1
)
echo.
echo Build xong: bin\Release\net6.0-windows\win-x64\publish\GPUVoice.exe
pause
