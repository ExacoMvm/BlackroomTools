# Blackroom Tools

Helper tools for the Blackroom ReShade add-on (GTA V Legacy / FiveM). Each folder holds one tool's source code
and its build script. Ready-to-use files are on the [Releases](../../releases) page.

| Folder | What it is | Release file |
| --- | --- | --- |
| `Blackroom Weather` | Weather Preset Maker: turns a timecycle mod into a weather preset (`.dat`) for Blackroom's Weather Detection | `Blackroom-Weather.zip` |
| `Blackroom Picker` | Blackroom Probe add-on: the material / model picker that Blackroom's Advanced Mode picker needs | `Blackroom-Picker.zip` |
| `Blackroom Picker/Model Name Extractor` | Builds the picker's name lists (game names, and names from your mods) for Fill By Name | in `Blackroom-Picker.zip` |

None of the tools bundle CodeWalker. The Weather Preset Maker and the Model Name Extractor ask for your own
CodeWalker folder the first time they run and load `CodeWalker.Core.dll` / `SharpDX*.dll` from there.

## Install

### Blackroom Weather

1. Unzip `Blackroom-Weather.zip` anywhere and run `Blackroom Weather\WeatherPreset.exe`.
2. Pick your CodeWalker folder, your GTA V folder and a timecycle mod (`.rpf`, or a folder with `w_*.xml` / `.rpf` files).
3. It writes `<name>.dat` into `FiveM.app\plugins\Blackroom\Weather\`. In game, Blackroom's Weather Detection lists every
   `.dat` in that folder by name.

Weathers the mod doesn't change are read from GTA V's own files. The tool only reads game and mod files.

### Blackroom Picker

1. Unzip `Blackroom-Picker.zip`.
2. Copy the contents of `Blackroom Picker\FiveM.app\plugins` into your `FiveM.app\plugins` folder (next to `Blackroom.addon64`).
   That adds `BlackroomProbe.addon64` and `Blackroom\Blackroom_GameNames.dat`.
3. Start the game. The picker shows in Blackroom's Advanced Mode.
4. Optional, for modded models and textures: run `Model Name Extractor\NameExtractor.exe`, pick your CodeWalker folder and
   your mods folder. It writes `Blackroom_ModNames.dat` into `plugins\Blackroom\`, so Fill By Name also finds mod names.

Probe hotkeys: Shift+F9 pick (logs every draw under the crosshair), Shift+F10 summary, Shift+F11 hide mode,
Shift+F12 next pick target. The log goes to `plugins\Blackroom\Blackroom_probe.txt`.

## Building from source

Needs Windows with Visual Studio 2022 Build Tools (C++ workload) for the add-on and the .NET Framework 4 compiler
(`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`, part of Windows) for the C# tools.
Build outputs (`build\`, `bin\`) are not committed.

1. `Blackroom Picker\ModelMap\build.bat "<CodeWalker folder>"`
   Builds ModelMap.exe and copies CodeWalker's DLLs into `ModelMap\bin`. The two C# tools compile against those
   copies, so run this first. You can also set `CODEWALKER` instead of passing the folder.
2. `Blackroom Picker\build.bat` builds `Blackroom Picker\build\BlackroomProbe.addon64`
   (ReShade 6.7.3 add-on API and Dear ImGui headers are in `Blackroom Picker\deps`).
3. `Blackroom Picker\Model Name Extractor\build.bat` builds `NameExtractor.exe`. It also packs
   `Blackroom_GameNames.dat` when `Blackroom Picker\ModelMap\Blackroom_modelmap.txt` exists
   (make it with `ModelMap.exe <GTA V folder> Blackroom_modelmap.txt`).
4. `Blackroom Weather\build.bat` builds `WeatherPreset.exe`.

`Blackroom Picker\ShaderMap` (optional, `build.bat "<CodeWalker folder>"`) writes `Blackroom_shadermap.txt`, which
gives the probe log pixel shader names instead of hashes.

## Licence

Copyright the Blackroom author, all rights reserved. Third-party parts: ReShade add-on headers (BSD 3-Clause,
`Blackroom Picker\deps\reshade\LICENSE.md`) and Dear ImGui (MIT, `Blackroom Picker\deps\imgui\LICENSE.txt`).
CodeWalker is not included.
