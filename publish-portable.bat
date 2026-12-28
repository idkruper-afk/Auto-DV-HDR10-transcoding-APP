@echo off
setlocal
cd /d "%~dp0"
echo Publishing self-contained portable HDRDeck (win-x64)...
dotnet publish HDRDeck.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o publish\HDRDeck-win-x64
if errorlevel 1 (
    echo.
    echo Publish failed! Make sure the .NET 8 SDK is installed.
    pause
    exit /b 1
)
echo.
echo Done! Copy the folder "publish\HDRDeck-win-x64" to any Windows x64 PC.
echo On first launch, HDRDeck will auto-check VC++ Runtime and download ffmpeg, dovi_tool, and hdr10plus_tool.
pause
