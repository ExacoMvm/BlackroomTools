@echo off
rem Builds NameExtractor.exe (GUI + ModelMap) and Blackroom_GameNames.dat (the game's names, packed from
rem tools\ModelMap\Blackroom_modelmap.txt; shipped next to the .exe). CodeWalker is not packed in: the tool loads
rem CodeWalker.Core.dll / SharpDX*.dll from the user's CodeWalker folder at run time.
rem Compiles against tools\ModelMap\bin (copies from CodeWalker: tools\ModelMap\build.bat). .NET Framework compiler.
setlocal
set "FW=C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
set "MM=%~dp0..\ModelMap"
set "OUT=%~dp0bin"
if not exist "%OUT%" mkdir "%OUT%"
"%FW%\csc.exe" /nologo /optimize /platform:x64 /target:winexe /main:Blackroom.NameExtractor /out:"%OUT%\NameExtractor.exe" ^
   /r:"%MM%\bin\CodeWalker.Core.dll" /r:"%MM%\bin\SharpDX.dll" /r:"%MM%\bin\SharpDX.Mathematics.dll" /r:"%FW%\netstandard.dll" ^
   /r:System.Windows.Forms.dll /r:System.Drawing.dll "%~dp0NameExtractor.cs" "%MM%\Program.cs"
if errorlevel 1 exit /b 1
echo Built: %OUT%\NameExtractor.exe
rem Game names list (.dat), packed by the tool itself (needs Blackroom Picker\ModelMap\Blackroom_modelmap.txt from ModelMap.exe)
if not exist "%MM%\Blackroom_modelmap.txt" ( echo Skipped Blackroom_GameNames.dat: no Blackroom_modelmap.txt & exit /b 0 )
"%OUT%\NameExtractor.exe" --pack "%MM%\Blackroom_modelmap.txt" "%OUT%\Blackroom_GameNames.dat"
if errorlevel 1 exit /b 1
if not exist "%OUT%\Blackroom_GameNames.dat" exit /b 1
echo Built: %OUT%\Blackroom_GameNames.dat
