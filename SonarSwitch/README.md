# SonarSwitch

Lightweight native Windows tray app + global hotkey switcher for **SteelSeries GG / Sonar**—no Electron UI needed, no forking or patching SteelSeries binaries, and zero changes to Windows default audio roles.

## What It Solves

- **No need to open SteelSeries GG manually:** GG launches headless on startup (`-auto=true`), and Sonar already exposes a live localhost HTTP API (`coreProps.json` → `/subApps` → `webServerAddress`). SonarSwitch talks directly to that API even with the GG window closed.
- **Reliable OS-level global hotkey:** Uses Win32 `RegisterHotKey` (`MOD_NOREPEAT`), completely independent of SteelSeries GG's buggy shortcut sync.
- **Keeps Sonar routing intact:** Switches Sonar's internal redirection targets (`game`, `chat`, `media`, `aux`) instead of changing Windows' default playback device.
- **Mic Guard:** Locks your preferred primary mic (with an optional permanent secondary) and auto-restores it if Sonar's fallback ever switches to a webcam or unwanted mic.
- **Portable across PCs:** Auto-detects active devices on first run, falls back to device friendly names if Windows regenerates GUIDs, and includes interactive device pickers right inside the tray menu.

## Quick Install (Any Windows 10/11 PC)

Requires **SteelSeries GG (Sonar enabled)** and **.NET 11 Desktop Runtime** (or pass `-SelfContained` for a zero-dependency build).

```powershell
cd SonarSwitch
.\install.ps1
```

Options:
```powershell
.\install.ps1 -InstallDir "D:\Tools\SonarSwitch"
.\install.ps1 -Hotkey "Pause"
.\install.ps1 -SelfContained
.\install.ps1 -NoStartup
.\install.ps1 -NoLaunch
```

`install.ps1` stops any running instance, publishes a single-file `SonarSwitch.exe`, optionally registers `HKCU:\...\Run\SonarSwitch`, launches it detached, and verifies it is running.

## Everyday Usage

- **Left-click tray icon** or press the global hotkey (default: **`Alt+F12`**) → toggles all output channels (`game`, `chat`, `media`, `aux`) between Primary and Secondary outputs.
- **Right-click tray icon:**
  - Switch directly between Primary and Secondary output.
  - **Configure Outputs** → pick Primary / Secondary render devices from Sonar's live device list.
  - **Microphone** → switch between Primary / Secondary mic, toggle **Auto-guard Mic**, assign Primary / Secondary mics, or check off **Blocked Mics**.
  - **Hotkey** → pick any preset (`Alt+F12`, `Ctrl+F12`, `Alt+O`, ``Alt+` ``, `Alt+F11`, `Alt+End`, `Win+F12`, `Pause / Break`, `ScrollLock`, `Ctrl+Alt+F12`, `Disabled`).
  - Toggle **Notifications on switch** and **Start with Windows**.

> **Windows 11 tip:** Newly added tray icons start tucked inside the taskbar overflow chevron (`^`). Drag the headphones/speaker icon onto the taskbar once to pin it permanently.

## CLI Diagnostics

```powershell
SonarSwitch.exe --status        # Prints live Sonar URL, hotkey check, redirections -> %LOCALAPPDATA%\SonarSwitch\last-status.json
SonarSwitch.exe --list-devices  # Lists non-VAD render/capture devices -> %LOCALAPPDATA%\SonarSwitch\devices.json
SonarSwitch.exe --toggle        # Performs one live output toggle
SonarSwitch.exe --check-hotkey  # Tests whether the configured hotkey is free
```

## Config & Logs

- Config: `%LOCALAPPDATA%\SonarSwitch\config.json` (auto-created on first run; supports custom `Hotkey` strings and `MatchName` fallbacks)
- Log: `%LOCALAPPDATA%\SonarSwitch\sonarswitch.log` (auto-rotated at 512 KB)

## Uninstall

1. Right-click tray icon → uncheck **Start with Windows** → **Exit**.
2. Delete the install directory (`%LOCALAPPDATA%\Programs\SonarSwitch` by default) and optionally `%LOCALAPPDATA%\SonarSwitch`.
