# Centerline Guard

[한국어](README.ko.md) · [Paradox Mods](https://mods.paradoxplaza.com/mods/171235/Windows)

Centerline Guard is a Cities: Skylines II code mod that prevents road vehicles from crossing a painted centerline when entering or leaving a building. A hearse leaving a cemetery uses the lane on its side of the road. Traffic heading the other way can follow a route through a junction.

The same rules apply to emergency vehicles, garbage and postal trucks, maintenance vehicles, buses leaving depots, and ordinary motorists. Junction turns follow the game's lane connections, including connections configured by traffic mods.

## Use

Add the mod to the active playset and load a city. It works automatically with existing roads and updates as the road network changes. If a facility has only a centerline-crossing connection, give it an entrance on an accessible side of the street.

The mod detects the game's painted centerline elements, including dashed highway markings and Road Builder roads that reuse those elements. Custom paint placed as a decorative decal falls outside that detection. A vehicle already using a crossing connector may complete that maneuver. Vehicles with a crossing ahead can ask the game for a replacement route. The mod stores no custom city save data.

## 1.0.4

When all original start candidates cross the centerline, the fallback skips prohibited lanes and vehicles marked for deletion or used in editing previews.

## 1.0.3

The endpoint check also covers a vehicle requesting a different driving mode from the one originally registered for the crossing lane. Deleted roads and temporary road previews cannot serve as fallback origins.

## 1.0.2

- Filters restricted crossing lanes from the game's start and destination candidates. This addresses repeated reroutes that could leave a vehicle stopped with a flashing route at a driveway.
- If the game offers only restricted starts, an eligible lane the vehicle already occupies can serve as the starting point. Junction turns and road access continue to use the game's rules.

In a save snapshot, three stationary vehicles had a crossing lane as their first path segment. Each driveway also had a same-side exit. Those cases informed the endpoint fix.

## 1.0.1

- Detects a crossing later on the same curve after an endpoint touch or an elevated crossing.
- Filters out curves that cannot cross before running the intersection test. Graph batches keep the game's edge IDs, so a road edit can restore an existing route.
- Rechecks full stored vehicle paths when new restrictions appear. Removing a restriction keeps the regular short look-ahead check.

## Build and verify

Use Windows, PowerShell 7, and an installation of Cities: Skylines II. The source was built and checked against game version **1.7.0f1**. If Steam uses another game directory, pass `-GamePath` to both scripts.

Download the official Harmony 2.2.2 release, then extract its enclosed `Lib.Harmony.2.2.2.nupkg` as an archive. The build verifies the .NET Framework 4.8 assembly and copies the dependency notices into the output. [Harmony release](https://github.com/pardeike/Harmony/releases/tag/v2.2.2.0) · [Third-party notices](THIRD-PARTY-NOTICES.txt)

```powershell
./build.ps1 -HarmonyPackageDirectory ../Lib.Harmony.2.2.2
./verify.ps1
```

The verifier checks the compiled marking detector, motor-routing restrictions, and their references to the installed game. For a manual installation, close the game and copy `dist/CenterlineGuard` into `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`.
