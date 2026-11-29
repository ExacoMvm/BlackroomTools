@echo off
rem Builds ShaderMap.exe with the .NET Framework compiler (no .NET SDK needed).
rem Usage: build.bat [CodeWalker folder]
setlocal
set "CW=%~1"
if "%CW%"=="" set "CW=%CODEWALKER%"
if "%CW%"=="" ( echo Usage: build.bat "CodeWalker folder"  ^(or set CODEWALKER^) & exit /b 1 )
set "FW=C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
set "OUT=%~dp0bin"
if not exist "%OUT%" mkdir "%OUT%"
copy /y "%CW%\CodeWalker.Core.dll" "%OUT%" >nul
copy /y "%CW%\SharpDX*.dll" "%OUT%" >nul
"%FW%\csc.exe" /nologo /optimize /platform:x64 /out:"%OUT%\ShaderMap.exe" /r:"%OUT%\CodeWalker.Core.dll" /r:"%OUT%\SharpDX.dll" /r:"%OUT%\SharpDX.Mathematics.dll" /r:"%FW%\netstandard.dll" "%~dp0Program.cs"
if errorlevel 1 exit /b 1
echo Built: %OUT%\ShaderMap.exe
