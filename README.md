# Shipbreaker Co-op

A co-op multiplayer mod for **Hardspace: Shipbreaker** (Steam). One player hosts their bay, friends join through Steam, and everyone takes apart the same ship together.

**Status:** experimental. Current version: **0.5.4**. Everyone in a session needs the same mod version and game version.

**Download:** see [Releases](https://github.com/ScoutMaester/ShipbreakerCoop/releases).

## Features

- **Shared cutting:** splitsaw, stinger, demo charges, and pieces shattered by explosions.
- **Shared physics:** the host runs the simulation. Whatever you grapple, tether or push is controlled by you while you hold it.
- **Shared salvage:** furnace, processor and barge results, plus anything destroyed. Explosions are shared too.
- **Shared buttons:**
  - Covered: door switches, airlock and depressurize panels, power breaker boxes, space truck part extraction, and pickups (oxygen and fuel cans, medkits, coolant cans, fuses).
  - Refills, shocks and achievements stay with the player who used them.
- **Shared career:** when the host plays a Career shift, friends use the host's upgrades and money and play by Career rules, all billed to the host. Friends' own saves are never touched.
- **Visible teammates:** each teammate appears as an astronaut in their own colour, with their grapple rope, tethers, stinger beam and splitsaw shots drawn using the game's own effects.
- **Automatic save backups:** taken every time the game starts and before every co-op session.
- **Friends-only Steam lobbies:** invites go through the Steam overlay or "Join Game". Up to 4 players by default, configurable up to 8.

## Install

1. In Steam: right-click Hardspace: Shipbreaker > Manage > Browse local files.
2. Extract the release zip into that folder, so that `winhttp.dll` sits in the same folder as `Shipbreaker.exe`.
3. Start the game. The first launch takes a little longer while BepInEx sets up.

Already using BepInEx 5 (x64)? Use the "PluginOnly" zip instead.

**Uninstall:** delete `winhttp.dll` and `doorstop_config.ini` (or the whole `BepInEx` folder). Your saves are not affected.

### How to play

- **Host:** load into a bay (Free Play or your own Career shift), press **F7**, click "Host co-op session", then "Invite friends".
- **Friends:** start Free Play with any ship, then accept the invite. The host's ship replaces yours.
- **Gamepad:** click both sticks (L3+R3) to open or close the window. In a bay, the D-pad moves between the buttons, A presses the highlighted one and B closes the window.

The full player guide is in [`README_ShipbreakerCoop.txt`](https://github.com/ScoutMaester/ShipbreakerCoop/releases), which comes with every release zip.

## What this mod does on your PC

This section is for players and for mod-site reviewers.

### Network

The mod only talks to the other members of the player's own **friends-only Steam lobby**, through Steamworks peer-to-peer networking.

- **Steam calls it uses:**
  - `SteamNetworking.SendP2PPacket` / `ReadP2PPacket` / `AcceptP2PSessionWithUser`
  - `SteamMatchmaking` lobby calls
  - `SteamFriends` (invite overlay, rich presence)
- **Not used:** no other sockets, web requests, servers, auto-updater or telemetry.
- **Where it lives:** `src/Net/SteamNet.cs` holds all Steam calls. Message routing is in `src/CoopManager.cs`. Message formats are in `src/Net/Protocol.cs` and `src/World/*.cs`.
- **Incoming data is untrusted:** it's bounds-checked and size-limited, and connections are only accepted from members of the current lobby.

### Files

The mod writes only these files:

- its settings: `BepInEx/config/com.shipbreakercoop.mod.cfg`
- the BepInEx log
- a temporary copy of the host's ship while joining: `BepInEx/cache/ShipbreakerCoop_ship_*.bin`, deleted after loading
- save backups, in `ShipbreakerCoop Save Backups` next to the game's saves (`src/Saves/SaveBackupCore.cs`)

It only ever **reads** the game's save files. It deletes only its own old backups and its own cache files. The one program it starts is Explorer, and only when you click "Open backups folder".

### Game files

The mod doesn't change any game files. It hooks game methods in memory with HarmonyX (all hooks are in `src/Patches.cs`, `src/World/CareerSync.cs` and `src/World/RemoteActions.cs`). Removing the mod returns the game to normal.

## Building from source

**Requirements:**
- Hardspace: Shipbreaker installed
- BepInEx 5.4.23.5 (x64) in the game folder
- [PowerShell 7](https://aka.ms/powershell), which includes the C# compiler, so no Visual Studio is needed

```powershell
pwsh ./build.ps1
# or, for a different Steam library, and copy the result into the game's plugins folder:
pwsh ./build.ps1 -GameDir "D:\SteamLibrary\steamapps\common\Hardspace Shipbreaker" -Install
```

`build.ps1` compiles every `.cs` file under `src/` against the game's assemblies and BepInEx. The output goes to `bin/ShipbreakerCoop.dll` and the script prints its SHA-256. Builds are deterministic, so the same source and references always give the same file.

**Player model:** release builds embed the player model from `assets/Avatar.bin`. That file is **not** in this repository, because the model's license only allows it to be distributed inside the built mod (see [assets/README.md](assets/README.md)). A build without it works the same, except that other players appear as simple built-in figures.

### Source layout

| Path | What it does |
|---|---|
| `src/Plugin.cs` | BepInEx entry point and settings |
| `src/CoopManager.cs` | Session, peers, message routing |
| `src/Net/` | Steam networking and the message protocol |
| `src/Patches.cs` | Game hooks |
| `src/World/ShipSync.cs` | Sending the host's ship to joining players |
| `src/World/EventSync.cs` | Cuts, joint breaks, destruction, explosions |
| `src/World/PoseSync.cs` | Physics streaming and ownership |
| `src/World/GroupRepair.cs` | Fixing pieces that ended up joined differently |
| `src/World/InteractSync.cs`, `RemoteActions.cs` | Shared buttons and panels |
| `src/World/CareerSync.cs` | Shared career (upgrades, money, rules) |
| `src/Players/` | Other players' astronauts and tool effects |
| `src/Saves/` | Automatic save backups |
| `src/UI/CoopWindow.cs` | The F7 window |

## Credits and licenses

- **This mod:** [MIT License](LICENSE).
- **Astronaut model:** "Low-Poly Astronaut" by levermanteam ([TurboSquid](https://www.turbosquid.com/FullPreview/1882865)), used under the TurboSquid 3D Model License. It is embedded in release builds in a packed form and may not be extracted or reused.
- **Bundled software:**
  - BepInEx, HarmonyX, Harmony, MonoMod and Mono.Cecil (MIT)
  - Unity Doorstop (LGPL-2.1)
  - Full texts are in [licenses/](licenses) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
- **AI disclosure:** the mod's code was written with an AI model (Claude, by Anthropic).

Hardspace: Shipbreaker is a trademark of its owners. This is an unofficial fan mod, not affiliated with or endorsed by Blackbird Interactive or Focus Entertainment.
