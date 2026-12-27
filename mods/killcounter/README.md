# Kill Counter

Displays the Prison Waygate map-device kill counter HUD permanently in both **maps** and **hideouts**, regardless of which map device you have placed — with zero native memory hooks (`"rawAccess": false`).

## Features

- Works with **any** hideout map device (no need to place the Prison Waygate Map Device).
- Tracks **Normal**, **Magic**, **Rare**, and **Unique** monster kills per character in the current map run using the server's built-in `S→C 0x0091` map-device tracker.
- Automatically resets when opening a new map.
- With LECE, renders a **click-through, pixel-matched Prison Waygate HUD panel and bottom-right toggle button** consistently across both **maps** and **hideouts** (preserving any natively placed kill-board MTX device, with instant rapid-click toggling).
- Graceful fallback on vanilla clients without LECE (server half still activates the stock native HUD widget inside maps and provides `/killcounter`).

## Compatibility

- **LocalExile:** `0.10.0-beta`
- **Client (optional, recommended):** [LocalExile-ClientExtender (LECE)](https://github.com/LocalExile/LocalExile-ClientExtender) `>= 1.7.0 < 2.0.0` on Path of Exile `3.29.3c` and `3.29.3d`.
  - Required for hideout display, the rebindable **Options → Input** keybind, the top-right HUD toggle button, and Pause Menu **Mods** integration.
  - Pure managed IL-only mod (`"rawAccess": false`, zero native memory hooks, zero unsafe code).

## Controls & Toggling

- **Hotkey:** `Alt+K` by default — rebindable under **Options → Input → Toggle Kill Counter**.
- **Toggle button:** Round Prison Waygate icon button below the Kill Counter (matching the native map device button; can be hidden via `showHudToggleButton`).
- **Native widget button (in maps):** The stock counter's own built-in expand/collapse icon button continues to work as normal.
- **Pause Menu → Mods:** Edit all settings live in-game with LECE.
- **Chat command:** `/killcounter` (also works on vanilla clients).

## Chat Commands

| Command | Description |
|---|---|
| `/killcounter` | Toggle Kill Counter on/off |
| `/killcounter on` | Enable Kill Counter |
| `/killcounter off` | Disable Kill Counter |
| `/killcounter maps` | Toggle display inside map areas |
| `/killcounter hideout` | Toggle display inside your hideout |
| `/killcounter status` | Print current on/off status |

## Settings

| Setting | Type | Default | Description |
|---|---|---|---|
| `enabled` | `bool` | `true` | Show the Kill Counter HUD regardless of which map device is placed. |
| `showInMaps` | `bool` | `true` | Display the Kill Counter HUD while inside map areas. |
| `showInHideout` | `bool` | `true` | Display the Kill Counter HUD while inside your hideout. |
| `showHudToggleButton` | `bool` | `true` | Display the round Kill Counter toggle button below the Kill Counter (matching the native map device button). |

## Building from Source

- **Server half:** `Server/KillCounter.csproj` (outputs `killcounter.dll` to `Mods/Binaries/killcounter/`).
- **Client half:** `Client/KillCounter.Client.csproj` (outputs `killcounter.Client.dll` to `Client/Mods/killcounter/` when `LocalExile.Client.Sdk` is available via `NativeModsRoot`, `ClientSdkFeed`, or `Client/nativemods-host/LocalExile.Client.Sdk.dll`).
