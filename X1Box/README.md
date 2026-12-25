# X1Box *(formerly SonarSwitch)*

Ultra-lightweight native Windows tray utility for **SteelSeries GG / Sonar**, **Arctis Nova Pro Wireless**, and **Razer Viper V3 Pro** — zero Electron UI, zero Razer Synapse required, zero game FPS overhead, and zero changes to Windows default audio roles.

## What It Does

- **Instant Sonar Output Switcher + OS Global Hotkey:** Switches `game`, `chat`, `media`, and `aux` via Sonar's local API (`coreProps.json` → `/subApps` → `webServerAddress`) with a reliable Win32 hotkey (default **`Alt+F12`**, plus 2-key/1-key presets).
- **Floating OSD Toast (Zero Focus Steal):** Click-through dark-OLED notification on your **secondary monitor** when present, or **topmost on your primary monitor** (superseding any window on top) on single-monitor setups.
- **Arctis Nova Pro Wireless Auto-Switch & Battery % (Direct HID):** Shared-access reader (`VID 0x1038`, `PID 0x12E0`/`0x12E5`, UsagePage `0xFFC0`, report `0x06 0xB0`) polling every 3s for power-on edges — **automatically switches Sonar output to your headset when you turn it on** (with 2-read offline debounce so RF blips won't hijack speakers, and respects manual `Alt+F12` overrides while it stays on; optional power-off switch to speakers in the tray menu!). Also reads live headset & dock battery %, charging state, low-battery alerts (`25%`, `13%`, `0%`), and hot-swap notifications.
- **Razer Viper V3 Pro Battery % (Zero Synapse):** Direct Win32 `HidD_SetFeature` / `HidD_GetFeature` reader (`VID 0x1532`, `PID 0x00C0` Wired / `0x00C1` Wireless / `0x00DE`/`0x00DF` SE) for live battery %, charging state, DPI, polling rate, and low-battery alerts (`20%`, `10%`, `5%`) + charged-to-100% alert.
- **Razor-Sharp 1080p Tray Icons (`16×16` Shape-First Pixel-Grid):** Device identity by silhouette (never confused with FanControl or each other even when orange/red!): **cyan earcup frame** with dark center (headset), **amber two-driver soundbar** (speakers), and **solid mouse body with scroll wheel** (mouse). Color strictly shows state, and a **yellow bolt** always means charging.
- **Mic Guard:** Locks your preferred primary mic (with optional permanent secondary) and auto-restores it if Sonar's fallback ever jumps to an unwanted webcam mic.
- **Portable Across PCs:** Auto-detects active Sonar devices on first run, supports `MatchName` fallbacks, and provides live device pickers in the tray menu. Automatically migrates existing `%LOCALAPPDATA%\SonarSwitch\config.json`.

## Quick Install (Any Windows 10/11 PC)

```powershell
cd X1Box
.\install.ps1
```

Options:
```powershell
.\install.ps1 -InstallDir "D:\Tools\X1Box"
.\install.ps1 -Hotkey "Alt+O"
.\install.ps1 -SelfContained
.\install.ps1 -NoStartup
.\install.ps1 -NoLaunch
```

## Tray Icons & Controls

- **Headset icon** — Left-click toggles audio output; Right-click opens the full **X1Box** menu.
- **Mouse icon** — Left-click shows a live Viper V3 Pro OSD (battery %, mode, DPI, polling rate); Right-click opens the menu. *(Toggleable under `Mouse (Viper V3 Pro) → Show Mouse % tray icon`.)*

> **Windows 11 tip:** Newly added tray icons start tucked inside the taskbar overflow chevron (`^`). Drag both icons onto the taskbar once to pin them permanently.

## CLI Diagnostics

```powershell
X1Box.exe --status        # Sonar, hotkey, headset & mouse battery -> %LOCALAPPDATA%\X1Box\last-status.json
X1Box.exe --battery       # Live headset + mouse HID readings -> %LOCALAPPDATA%\X1Box\battery.json
X1Box.exe --list-devices  # Non-VAD Sonar render/capture devices -> %LOCALAPPDATA%\X1Box\devices.json
X1Box.exe --toggle        # Performs one live output toggle
X1Box.exe --check-hotkey  # Checks whether the configured hotkey is free
```

## Config & Logs

- Config: `%LOCALAPPDATA%\X1Box\config.json` (auto-migrated from `SonarSwitch` if present)
- Log: `%LOCALAPPDATA%\X1Box\x1box.log` (auto-rotated at 512 KB)

## Uninstall

1. Right-click either tray icon → uncheck **Start with Windows** → **Exit**.
2. Delete `%LOCALAPPDATA%\Programs\X1Box` (or your custom install folder) and optionally `%LOCALAPPDATA%\X1Box`.
