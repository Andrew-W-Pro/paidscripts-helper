@echo off
rem Builds PaidscriptsHelper.exe (one file, nothing to install) into the "dist" folder.
rem Needs the .NET 8 SDK. Run "py ..\multifunplayer\build_plugin.py" first if you changed the plugin.
cd /d "%~dp0"
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist
pause
