@echo off
rem Builds the development probe (tools\Probe\build\BlackroomProbe.addon64). Never shipped.
setlocal
set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
for /f "usebackq tokens=*" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VSPATH=%%i"
if "%VSPATH%"=="" (
    echo MSVC x64 tools not found.
    exit /b 1
)
call "%VSPATH%\VC\Auxiliary\Build\vcvars64.bat" >nul
cd /d "%~dp0"
if not exist build mkdir build
cl /nologo /std:c++17 /O2 /MT /EHsc /W3 /utf-8 ^
   /DNOMINMAX /DWIN32_LEAN_AND_MEAN /D_CRT_SECURE_NO_WARNINGS ^
   /I"deps\reshade\include" /I"deps\imgui" ^
   br_probe.cpp /Fo"build\\" /Fe"build\BlackroomProbe.addon64" ^
   /LD /link /DLL user32.lib d3d11.lib cabinet.lib
if errorlevel 1 exit /b 1
del /q build\*.obj build\*.exp build\*.lib 2>nul
echo Built: %~dp0build\BlackroomProbe.addon64
