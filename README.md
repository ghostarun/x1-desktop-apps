# X1 Desktop Apps — Native Windows Hosts (`.NET` / WebView2)

Native Windows desktop wrappers and lightweight WebView2 hosts powering **ZeroFrame**, **Log Pose / Ikuzo**, and the **X1 local apps suite**.

## Folder Structure

```text
desktop-apps/
├── ZeroFrameDesktop/   # ZeroFrame native tray host, 2nd-monitor widget, RTSS PerfLogger & GameBoost
├── LogPoseDesktop/     # Native WebView2 tray host with JobObject lifecycle & break reminders
├── X1AppHost/          # Generic single-instance native WebView2 launcher host (app-config.json)
├── X1Box/              # Unified SteelSeries Sonar switcher, Arctis Nova Pro & Razer Viper V3 Pro tray suite
├── docs/patches/       # Release & patch index
├── CHANGELOG.md        # Per-app SemVer changelog
└── LICENSE             # MIT License
```

## Components

| Host | Target App | Highlights |
| :--- | :--- | :--- |
| **`ZeroFrameDesktop`** | [ZeroFrame](https://github.com/ghostarun/zeroframe) | System tray host, opaque 2nd-monitor status widget, shared `RTSSSharedMemoryV2` reader, buffered `PerfLogger`, crash-journaled opt-in `GameBoostService`, and `CALLBACK_EVENT` `MicHypeMonitor`. |
| **`LogPoseDesktop`** | Log Pose / Ikuzo | Single-instance WebView2 desktop host with Win32 `JobObject` cleanup (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) and gaming-aware break nudges. |
| **`X1AppHost`** | Any local web app | Config-driven (`app-config.json`) single-instance WebView2 host: probes existing local port before spawning silently (`CreateNoWindow`), dark title bar, custom `.ico`, `--check` headless verification, `Ctrl+Shift+O` open-in-browser. |
| **`X1Box`** | SteelSeries Sonar + Viper V3 Pro | *(formerly SonarSwitch)* Unified zero-FPS-overhead tray utility: Sonar output switcher + Win32 global hotkey (`Alt+F12`), floating click-through OSD (2nd monitor / topmost primary), crisp 16×16 pixel-grid battery % tray icons for **Arctis Nova Pro Wireless** & **Razer Viper V3 Pro** (zero Synapse), auto low-battery alerts, and Mic Guard. See [X1Box/README.md](./X1Box/README.md). |

## Prerequisites
- Windows 10 / 11 (`x64`)
- [.NET 11 SDK](https://dotnet.microsoft.com/) (or target framework SDK configured in each `.csproj`)
- Microsoft Edge WebView2 Runtime (pre-installed on Windows 11)

## Build & Publish (Windows PowerShell 5.1)

```powershell
# ZeroFrame native host (self-contained single-file win-x64)
dotnet publish .\ZeroFrameDesktop\ZeroFrame.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\out\ZeroFrame

# Generic X1AppHost launcher
dotnet publish .\X1AppHost\X1AppHost.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o .\out\X1AppHost

# X1Box (build, register startup, migrate SonarSwitch & launch detached)
.\X1Box\install.ps1
```

## Changelog & License
- **Changelog:** [CHANGELOG.md](./CHANGELOG.md) · [docs/patches/README.md](./docs/patches/README.md)
- **License:** [MIT License](./LICENSE)
