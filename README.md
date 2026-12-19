# BDArmory Plus LMP fix

BDArmory Plus 1.13.1 combat in sync over Luna Multiplayer 0.29.2.

## Install
1. Close KSP and remove any old BDArmory folders from `GameData`.
2. Copy this repo's `GameData` folder into your KSP folder.
3. Every player on the server needs the same files.

Needs Harmony 2 (`GameData/000_Harmony`) and Luna Multiplayer 0.29.2.

## What's here
- `GameData/BDArmory`: BDArmory Plus 1.13.1 with the "Multiplayer Renewed 0.1" DLL.
- `GameData/BDAMultiplayerFix`: the fix (Harmony, no files changed on disk). Options in `settings.cfg`.
- `source`: the fix's source. Build with `dotnet build -c Release -p:KSP=<your KSP folder>`.

BDArmory is CC BY-SA 2.0 (`GameData/BDArmory/License.txt`).
