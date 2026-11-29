@echo off
rem Builds WeatherPreset.exe (Weather Preset Maker: timecycle .rpf -> plugins\Blackroom\Weather\<name>.dat).
rem CodeWalker is not packed in: the tool loads CodeWalker.Core.dll / SharpDX*.dll from the user's CodeWalker folder at
rem run time. Compiles against tools\ModelMap\bin (copies from CodeWalker: tools\ModelMap\build.bat). .NET Framework compiler.
setlocal
set "FW=C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
set "MM=%~dp0..\Blackroom Picker\ModelMap"
set "OUT=%~dp0bin"
if not exist "%OUT%" mkdir "%OUT%"
"%FW%\csc.exe" /nologo /optimize /platform:x64 /target:winexe /main:Blackroom.WeatherPreset /out:"%OUT%\WeatherPreset.exe" ^
   /r:"%MM%\bin\CodeWalker.Core.dll" /r:"%MM%\bin\SharpDX.dll" /r:"%MM%\bin\SharpDX.Mathematics.dll" /r:"%FW%\netstandard.dll" ^
   /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll "%~dp0WeatherPreset.cs"
if errorlevel 1 exit /b 1
echo Built: %OUT%\WeatherPreset.exe
