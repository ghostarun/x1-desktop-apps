# Changelog — X1 Native Desktop Wrappers (`desktop-apps`)

All notable changes to native C# .NET 11 Windows desktop hosts (`ZeroFrameDesktop`, `LogPoseDesktop`) are documented in this file.

This repository tracks per-app SemVer tags (`zeroframe-vX.Y.Z`, `logpose-vX.Y.Z`) alongside [`zeroframe/CHANGELOG.md`](../zeroframe/CHANGELOG.md).

---

## [Unreleased]

- Optional native C# WinRT in-memory OCR helper to eliminate PowerShell worker process overhead.

---

## [X1Box 2.3.1] — 2026-12-25

**Git tag:** `x1box-v2.3.1`

### Fixed & Added (Headset Alert Parity with Mouse)
- **Headset HID Cross-Process Mutex & Consistent Rounding (`BatteryMonitor.cs`):** Added `Local\X1Box_NovaHidMutex` matching the Razer mouse fix so CLI `--battery`/`--status` never collides with the 3s background poll, and switched `MapStepToPercent` to `MidpointRounding.AwayFromZero` (`1/8` = `13%` instead of banker-rounded `12%`).
- **Headset Charging / Unplugged / Dock / Swap Alerts (`Program.cs`):** Added **`HEADSET CHARGING`** / **`HEADSET UNPLUGGED`** OSD + tray balloon transitions, **`DOCK CHARGING SPARE`** alert when a depleted battery drops into the base station, broader hot-swap detection (`≥ 35%` jump to `≥ 75%`), and balloon fallbacks on **`BATTERY SWAPPED`**, **`DOCK BATTERY FULL`**, and **`Test Low-Battery Toast`**.
- **Consistent Yellow Charging Cue (`IconFactory.cs`):** Headset charging now uses crisp **yellow digits + clean top yellow bar** inside the cyan earcup frame (matching the mouse yellow charging palette, zero cramped bolt overlap).

## [X1Box 2.3.0] — 2026-12-25

**Git tag:** `x1box-v2.3.0`

### Fixed & Added
- **Razor-Sharp Mouse Charging Icon (`IconFactory.cs`):** Replaced the cramped top-notch bolt that overlapped digits on 1080p with a clean **dark mouse body + bright green rim + yellow scroll wheel + bright yellow digits** — zero overlap and unmistakably charging at a glance on both `#6E6E6E` tray flyout and dark taskbar.
- **Razer HID Race Fix (`RazerMouseMonitor.cs`):** Added cross-process mutex (`Local\X1Box_RazerHidMutex`) and strict command-echo matching (`resp[7] == cmdClass && resp[8] == cmdId`, retrying on `Busy`) so background polling and CLI `--battery`/`--status` never return stale `0%` or bogus DPI values.
- **Mouse Charging / Unplugged & Stronger Low-Battery Alerts (`Program.cs`):** Added live **`MOUSE CHARGING`** / **`MOUSE UNPLUGGED`** floating OSD transition alerts, extended low/critical OSD duration to `5.5s` with Windows tray balloon fallback so alerts aren't missed mid-game, and added **`Test Mouse Low-Battery Toast`** under `Mouse (Viper V3 Pro)`.
- **Arctis Nova Pro Dock Spare Battery Status (`BatteryMonitor.cs`, `Program.cs`):** Exposed `rawDockLevel`, `dockState` (`Full` / `Charging` / `Empty`), and `rawStatusHex` (bytes `0..15`) in `--battery` and `--status`, surfaced **`Dock Spare`** prominently in the tray menu & tooltip even when the headset is powered off, and added a **`DOCK BATTERY FULL`** OSD alert when the spare battery reaches `100%`.

## [X1Box 2.2.0] — 2026-12-25

**Git tag:** `x1box-v2.2.0`

### Added
- **Auto-Switch on Arctis Nova Pro Power-On (`Program.cs`, `AppConfig.cs`):** Detects the real hardware `offline (0x01) → online (0x08/0x02)` transition directly from the base station every 3s (`HeadsetPowerPollIntervalSeconds = 3`, `HeadsetOfflineDebounceCount = 2` to ignore brief RF flickers) and automatically switches all Sonar output channels (`game`, `chat`, `media`, `aux`) to `PrimaryOutput` with a **`HEADSET CONNECTED`** floating OSD — even when Windows keeps the USB base station endpoint perpetually `active`.
- **Manual Override Friendly & Boot-Race Safe:** Leaves output alone if you manually toggle to Speakers while the headset stays on, remembers startup state without yanking mid-session, and retries if Sonar is still coming up at boot.
- **Tray Menu Toggles (`Headset Battery` submenu):** Added **`Auto-switch to Headset on power-on`** (ON by default) and **`Auto-switch to Speakers on power-off`** (opt-in, OFF by default).
- **Transient HID Read Protection:** Preserves last known headset state on occasional HID timeouts instead of flickering to offline.

---

## [X1Box 2.1.0] — 2026-12-23

**Git tag:** `x1box-v2.1.0`

### Changed (Opus 5.6 High Icon Revamp)
- **Shape-First `16×16` Tray Icons (`IconFactory.cs`):** Redesigned all three X1Box tray icons so device identity is carried by **shape** and battery urgency is carried by **color** (never ambiguous when both mouse and headset turn orange/red):
  - **Headset:** constant **cyan** headband + bulging earcups around a dark center with razor-sharp digits (normal white, low orange, critical red, charging green + yellow bolt).
  - **Speakers:** full-width digits standing on a constant **amber** two-driver soundbar (cut-out yellow bolt while charging).
  - **Mouse:** solid rounded **mouse body** with scroll wheel and dark digits inside (green normal, orange low, deep red + white digits critical, yellow bolt charging, hollow slate asleep/offline).
- **Zero-Blur Native Output:** Every pixel is fully opaque or fully transparent on a `16×16` grid (`SM_CXSMICON`), nearest-neighbor scaled at higher DPIs.

---

## [X1Box 2.0.0] — 2026-12-21 *(Renamed from SonarSwitch)*

**Git tag:** `x1box-v2.0.0`

### Added & Changed
- **Renamed `SonarSwitch/` → `X1Box/` (`X1Box.exe`):** Unified lightweight tray utility with automatic `%LOCALAPPDATA%\SonarSwitch\config.json` migration and automatic cleanup of the legacy `HKCU:\...\Run\SonarSwitch` startup entry.
- **Zero-Synapse Razer Viper V3 Pro Monitor (`RazerMouseMonitor.cs`):** Direct shared-access Win32 HID feature-report reader (`VID 0x1532`, PIDs `0x00C0`/`0x00C1`/`0x00DE`/`0x00DF`, `access=0`) reporting live battery %, charging state, DPI, and legacy polling rate with zero Synapse processes required.
- **Dual Crisp `16×16` Pixel-Grid Tray Icons (`IconFactory.cs`):** Added dedicated mouse battery tray icon (Razer green + split button arc & white scroll wheel, emerald charging bar, orange ≤ 20%, red ≤ 10%) alongside the cyan/amber headset/speakers icon.
- **Mouse Low-Battery & Charged Alerts (`Program.cs`, `AppConfig.cs`):** Hysteresis-guarded OSD alerts (`[20, 10, 5]`%), one-shot 100% charged toast, **`Mouse (Viper V3 Pro)`** tray submenu, sleep-safe battery caching, and combined `--battery` / `--status` JSON output.

---

## [SonarSwitch 1.1.1] — 2026-12-21

**Git tag:** `sonarswitch-v1.1.1`

### Fixed
- **Razor-Sharp 1080p Tray Battery Icon (`IconFactory.cs`):** Replaced the blurred downscaled 32×32 rounded-box icon with a **native `16×16` (`SM_CXSMICON`) hand-tuned pixel-grid digit renderer** on a transparent background (matching FanControl's sharpness!), with a slim **top headphone headband arc** for Headphones (cyan) or **bottom soundbar bar** for Speakers (amber), red/orange low-battery coloring, and emerald charging state. Nearest-neighbor scales cleanly at higher DPIs.

---

## [SonarSwitch 1.1.0] — 2026-12-21

**Git tag:** `sonarswitch-v1.1.0`

### Added
- **Floating Switch OSD (`OsdToastForm.cs`):** Borderless, dark-OLED, click-through, non-activating (`WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST`) floating notification that appears on the **secondary monitor** when present, or **topmost on the primary monitor** superseding any window on top when single-monitor.
- **Direct-HID Arctis Nova Pro Wireless Battery Reader (`BatteryMonitor.cs`):** Shared-access Win32 HID reader (`VID 0x1038`, `PID 0x12E0`/`0x12E5`, UsagePage `0xFFC0`, report `0x06 0xB0`) reading live headset %, charging flag, and dock/spare battery % without conflicting with SteelSeries GG.
- **Instant Taskbar Battery % Icon (`IconFactory.cs`):** Renders bold live battery percentage directly on the tray icon with an outer mode ring (cyan = Headphones, amber = Speakers), bottom fill bar, red/orange low-battery fill, and emerald charging state, plus tooltip and menu readout.
- **Auto Low-Battery Alerts & Hot-Swap Detection (`Program.cs`, `AppConfig.cs`):** Configurable hysteresis alerts (`[25, 13, 0]`%), automatic reset when charged/swapped, **`Battery & Alerts`** tray submenu, **`Test Floating Notification`** / **`Test Low-Battery Toast`**, and `--battery` CLI flag.
- **Hardening:** Removed last device-specific tooltip label so every machine uses its configured `SecondaryOutput.Label`.

---

## [SonarSwitch 1.0.0] — 2026-12-21

**Git tag:** `sonarswitch-v1.0.0`

### Added
- **`SonarSwitch/` (`.NET 11.0-windows`, zero extra NuGet deps):** Lightweight system-tray switcher and OS-level Win32 global hotkey (`Alt+F12` default + 2-key/1-key spare presets) for SteelSeries GG / Sonar.
- **Dynamic Sonar API Discovery:** Resolves `coreProps.json` → `/subApps` → `webServerAddress` automatically on startup and after port changes; switches `game`/`chat`/`media`/`aux` redirections via `PUT /classicRedirections/{channel}/deviceId/{id}` without touching Windows default audio roles or opening the heavy GG Electron UI.
- **Mic Guard & Portable Secondary-PC Setup:** Auto-seeds active devices on first run (zero hardcoded machine GUIDs in source), supports `MatchName` fallback, exposes live tray pickers for Primary/Secondary outputs, Primary/Secondary mics, and Blocked Mics, and includes `SonarSwitch/install.ps1` + `SonarSwitch/README.md` for one-command installation on secondary PCs.
- **CLI Diagnostics:** `--status`, `--list-devices`, `--toggle`, and `--check-hotkey`.
- **Hardening:** Single-instance mutex, global exception logging to `%LOCALAPPDATA%\SonarSwitch\sonarswitch.log`, and detached startup via `Win32_Process.Create` in `install.ps1`.

---

## [ZeroFrameDesktop 7.6.0] — 2026-12-16 *(Release Candidate Branch `release/7.6.0` — Promotion Gate Hardening)*

**Matching controller/studio release:** `zeroframe` `release/7.6.0` (`v7.6.0`)

### Fixed & Hardened (Opus High Promotion Gate)
- **Clean Release Branch & Version Sync (`ZeroFrame.csproj`, `ZeroFrame-Setup.iss`):** Cherry-picked strictly ZeroFrame commits onto `release/7.6.0` (excluding unrelated LogPose/Ikuzo commits) and synced all 4 `.csproj` version fields + Inno Setup `AppVersion` to **`7.6.0`**.
- **Widget Troubleshooter Safety & Verified Native Ack (`MonitorWidget.cs`, `Program.cs`):**
  - Made `test_spawn`, `snap_secondary`, and `snap_primary` use a **transient 10-second preview** with zero permanent mutation of `OnlyShowInGame`.
  - Fixed `reset_defaults` to restore true defaults (`OnlyShowInGame = true`, `PinnedScreen = "auto"`).
  - Added `PinnedScreen` (`"auto" | "secondary" | "primary"`) so `Pin to Primary` is never undone by telemetry ticks during gameplay; added single-monitor guard refusing `snap_secondary` honestly and preventing `HWND_TOPMOST` over fullscreen games on 1-monitor PCs.
  - Eliminated per-tick `SetWindowPos(HWND_TOPMOST)` Z-order churn (now only asserted on hidden→visible transition or active preview) and stopped counting idle desktop recording as gameplay unless a known game process is active.
  - Posted verified `widgetTroubleshootResult` JSON back to WebView2 so Studio displays exact native outcomes and refreshes `widgetPrefs` when changed.
- **Origin & Update Path Hardening (`Program.cs`):** Tightened loopback origin checks to exact `Uri.Authority` comparison (preventing port prefix matches like `:44100`) and derived `launchInstaller`'s update directory from `_appDataDir`.

---

## [ZeroFrameDesktop 7.6.0-canary.5] — 2026-12-16 *(Canary Branch `exp/hallucination` — 2nd-Monitor Widget Auto-Spawn Fix, Troubleshooter & Windows Settings Deep-Links)*

**Matching controller/studio release:** `zeroframe` `exp/hallucination` (`v7.6.0-canary.5`)

### Fixed & Added
- **2nd-Monitor Widget Auto-Spawn Reliability (`MonitorWidget.cs`):**
  - Added thread-safe `InvokeRequired` marshaling and Win32 `SetWindowPos(HWND_TOPMOST, SWP_NOACTIVATE | SWP_SHOWWINDOW)` inside `SyncVisibilityForGameState` so fullscreen games never bury the widget and focus is never stolen.
  - Updated `EnsureOnValidScreen(preferSecondary: gameRunning)` to rescue widgets stranded on the primary display back onto the secondary monitor when gameplay or recording starts.
  - Added `RunTroubleshootAction` (`test_spawn`, `snap_secondary`, `snap_primary`, `reset_defaults`) exposed to Studio via the `widgetTroubleshoot` WebView2 IPC message.
- **Direct Windows Settings Deep-Links (`Program.cs`):** Allowlisted 6 exact read-safe `ms-settings:` URIs (`gaming-gamemode`, `display-advancedgraphics`, `sound`, `powersleep`, `startupapps`, `display`) in `openExternalUrl` for 1-click OS navigation from Studio's Optimizer and Widget Troubleshooter.

---

## [ZeroFrameDesktop 7.6.0-canary.4] — 2026-12-16 *(Canary Branch `exp/hallucination` — Engine A Live Vocal DSP v2 & Device Safety)*

**Matching controller/studio release:** `zeroframe` `exp/hallucination` (`v7.6.0-canary.4`)

### Added & Fixed
- **Pure Testable `VocalDspCore` (`Program.cs`):** Upgraded `MicHypeMonitor` with a 95–3800 Hz Butterworth vocal bandpass, 40 ms pitch/voicing window (`20 ms` hop), active voiced speech-level anchor, voicing-intermittency laugh gate, and exact `eventStartUtc` / `peakUtc` timestamp reporting (fixing P0-1's 8–10s late marker lag).
- **Canary & WinMM Lifecycle Hardening (`Program.cs`):** Gated live mic monitoring behind `!Program.IsCanary || ZEROFRAME_CANARY_MIC=1`, reset DSP state on `Start()`, hardened `StopLocked()` to stop WinMM & join worker deterministically before freeing pinned `GCHandle` buffers, and added 5s stall recovery for headset unplug/switch events.

---

## [ZeroFrameDesktop 7.6.0-canary.3] — 2026-12-16 *(Canary Branch `exp/hallucination` — Canary Hotkey & Tray Isolation Lockdown)*

**Matching controller/studio release:** `zeroframe` `exp/hallucination` (`v7.6.0-canary.3`)

### Fixed
- **Zero Hotkey Stealing in Canary (`Program.cs`):** Gated Win32 global hotkey registration (`F8`/`F9`/`F10`) behind `!Program.IsCanary` so Canary never competes with or intercepts stable ZeroFrame's live capture hotkeys, and updated the Canary tray tooltip to **`ZeroFrame Canary — Read-Only Preview`**.

---

## [ZeroFrameDesktop 7.6.0-canary.2] — 2026-12-16 *(Canary Branch `exp/hallucination` — Side-by-Side Isolated Canary Host)*

**Matching controller/studio release:** `zeroframe` `exp/hallucination` (`v7.6.0-canary.2`)

### Added & Fixed
- **Isolated Side-by-Side Canary Channel (`Program.cs`):** Added `canary.channel` marker detection running Canary cleanly alongside `v7.5.0-stable` on dedicated port `4412`, isolated mutex/IPC pipe/startup registry key, `%LOCALAPPDATA%\ZeroFrame-Canary` data directory, and one-time DB seeding from stable.
- **Read-Only Stable VOD Library Isolation (`Program.cs`):** Injected `ZEROFRAME_CHANNEL=canary`, `ZEROFRAME_OUTPUT_ROOT=%LOCALAPPDATA%\ZeroFrame-Canary\exports`, and `ZEROFRAME_CACHE_ROOT=%LOCALAPPDATA%\ZeroFrame-Canary\cache` into the Canary controller child process so Canary never writes outputs/caches into or deletes VODs from the stable clips folder.

---

## [ZeroFrameDesktop 7.5.0] — 2026-12-16 *(Core Gate — Tagged `zeroframe-v7.5.0-stable`)*

**Git tag:** `zeroframe-v7.5.0-stable` · **Matching controller/studio release:** `zeroframe` `v7.5.0-stable`

### Added & Fixed
- **Synthesized Capture Feedback Chimes & Optional Toasts (`Program.cs`):** Added lightweight synthesized audio chimes (`rec_start`, `rec_stop`, `clip_saved`, `warning`) and optional Windows tray notifications wired to SSE capture lifecycle events with instant settings opt-out.
- **Honest Game FPS & True 1% Low (`TelemetryService.cs`):** Stopped falling back to OBS's `60 fps` canvas rate as game FPS when RTSS is absent; `fps_sessions` now persists genuine RTSS game telemetry only and computes `1% Low FPS = 1000 / P99(frametime_ms)` from actual frametime samples rather than the 5th percentile of per-poll FPS averages.
- **Actionable Cold-Start Splash Recovery (`Program.cs`):** Splash timeout screen now displays the last 8 lines of `controller.log`, wires **`Retry Connection`** through `EnsureBackendStarted()` + `WaitAndNavigateAsync()` (instead of raw `window.location.href`), and adds an **`Open Log Folder`** button.

---

## [ZeroFrameDesktop 7.4.2] — 2026-12-16

**Git tag:** `zeroframe-v7.4.2` · **Matching controller/studio release:** `zeroframe` `v7.4.2`

### Fixed
- **P0 Desktop Cold-Launch Race (`Program.cs`, `ZeroFrame-Setup.iss`):** Fixed startup race where launching `ZeroFrame.exe` from the Desktop icon opened WebView2 before the async `node.exe` controller bound port `4410` (`ERR_CONNECTION_REFUSED`). `ZeroFrameStudioForm` now opens immediately with an OLED **"Starting ZeroFrame…"** splash, awaits `/api/health` asynchronously (up to 15s for cold Windows Defender scans), auto-navigates the exact millisecond the server is live, and retries cleanly on re-activation; added explicit `WorkingDir: "{app}"` on shortcuts.

---

## [ZeroFrameDesktop 7.4.1] — 2026-12-15

**Git tag:** `zeroframe-v7.4.1` · **Matching controller/studio release:** `zeroframe` `v7.4.1`

### Fixed
- **Version-Gated Installer Upgrade (`ZeroFrame-Setup.iss`):** `PrepareToInstall` now checks `GetVersionNumbers >= 7.4.0` before invoking `ZeroFrame.exe --quit`, preventing installer hangs for friends upgrading from `v6.9.2` / `v7.1.1` / `v7.3.0`.
- **Dynamic Port Consistency (`TelemetryService.cs`, `MonitorWidget.cs`, `Program.cs`):** Replaced final two hardcoded `:4410` URLs with dynamic `BaseUrl` / local origin.

---

## [ZeroFrameDesktop 7.4.0] — 2026-12-15

**Git tag:** `zeroframe-v7.4.0` · **Matching controller/studio release:** `zeroframe` `v7.4.0`

### Added & Hardened
- **Clean Running-App Upgrades (`Program.cs`, `ZeroFrame-Setup.iss`):** Added `--quit` CLI + `QUIT` IPC pipe command invoked by `PrepareToInstall`, `[InstallDelete]` wiping stale `{app}\app` and `{app}\runtime` cleanly on upgrade, and guaranteed HKCU startup key removal on uninstall.
- **Desktop Host Resilience & Security (`Program.cs`):** Async non-blocking controller startup with shared `HealthHttp`, dynamic loopback port fallback (`4410→4425`), WebView2 origin verification + loopback navigation lock, and `MOD_NOREPEAT` hotkeys with conflict logging.

---

## [ZeroFrameDesktop 7.3.0] — 2026-12-15

**Git tag:** `zeroframe-v7.3.0` · **Matching controller/studio release:** `zeroframe` `v7.3.0`

### Changed
- **Version Sync (`ZeroFrame.csproj`, `ZeroFrame-Setup.iss`):** Synced native host assembly version and installer version to `7.3.0` alongside ZeroFrame v7.3.0 (Review Flow & Storage Accuracy).

---

## [ZeroFrameDesktop 7.2.0] — 2026-12-15

**Git tag:** `zeroframe-v7.2.0` · **Matching controller/studio release:** `zeroframe` `v7.2.0`

### Fixed & Added
- **Assembly Version Propagation (`Program.cs`, `ZeroFrame.csproj`):** Replaced hardcoded `ZEROFRAME_APP_VERSION = "6.8.0"` with live assembly version (`7.2.0`), resolving the infinite update loop.
- **Controller Auto-Restart Watchdog & Graceful Quit (`Program.cs`):** Auto-restarts crashed `node.exe` with `1s→2s→5s→15s` backoff (max 5/10m) and tray notification; `QuitApp` requests loopback `POST /api/system/shutdown` before fallback kill.
- **Mic Privacy Default & On-Disk Updater SHA-256 Re-Check (`Program.cs`):** `MicHypeEnabled` defaults OFF and opens WinMM mic device strictly while enabled AND a game is active; `launchInstaller` enforces trailing-separator `updates\` check and re-verifies SHA-256 before launch.

---

## [ZeroFrameDesktop 7.1.1] — 2026-12-15

**Git tag:** `zeroframe-v7.1.1` · **Matching controller/studio release:** `zeroframe` `v7.1.1`

### Changed
- **Friends Beta Installer & Version Sync (`ZeroFrame.csproj`, `ZeroFrame-Setup.iss`):** Synced native self-contained `.NET 11` host and Inno Setup installer to `v7.1.1` (`ZeroFrame-Setup-v7.1.1.exe` + Portable ZIP + `SHA256SUMS.txt`).

---

## [ZeroFrameDesktop 7.1.0] — 2026-12-15

**Git tag:** `zeroframe-v7.1.0` · **Matching controller/studio release:** `zeroframe` `v7.1.0`

### Changed
- **Version Sync (`ZeroFrame.csproj`):** Synced native host assembly version to `7.1.0.0` to ship alongside ZeroFrame v7.1.0 (Opt-In `ZeroFrame Stream` First-Party Extension with 0% OFF overhead).

---

## [ZeroFrameDesktop 7.0.0] — 2026-12-15

**Git tag:** `zeroframe-v7.0.0` · **Matching controller/studio release:** `zeroframe` `v7.0.0`

### Changed
- **Version Sync (`ZeroFrame.csproj`):** Synced native host assembly version to `7.0.0.0` to ship alongside ZeroFrame v7.0.0 (Sessions Simple/Detailed UX, Exclusive `★ Favorites`, Multi-Res Zoomed Filmstrip, Scoped Reel Builder & Smart Storage Protection).

---

## [ZeroFrameDesktop 6.10.0] — 2026-12-15

**Git tag:** `zeroframe-v6.10.0` · **Matching controller/studio release:** `zeroframe` `v6.10.0`

### Added
- **Widget & System Tray `ntfy` / `Discord` Session Toggles (`MonitorWidget.cs`, `TelemetryService.cs`, `Program.cs`):**
  - Added clickable `● Phone ntfy · ON/OFF` and `● Discord · ON/OFF` toggle pills directly inside the 2nd-monitor widget (zero focus steal via `WS_EX_NOACTIVATE`), plus checkable toggles in the widget right-click menu and Windows System Tray menu.

---

## [ZeroFrameDesktop 6.9.2] — 2026-12-15

**Git tag:** `zeroframe-v6.9.2` · **Matching controller/studio release:** `zeroframe` `v6.9.2`

### Changed
- **Version Sync & Friends Beta Installer (`ZeroFrame.csproj`):** Synced native host assembly version to `6.9.2.0` to match the `v6.9.2` mid-match OCR timeout fix release package.

---

## [ZeroFrameDesktop 6.9.1] — 2026-12-15

**Git tag:** `zeroframe-v6.9.1` · **Matching controller/studio release:** `zeroframe` `v6.9.1`

### Changed
- **Transparent Symbol-Only `ZeroFrame.ico`:** Rebuilt 6-size 32-bit RGBA `.ico` (16/24/32/48/64/256px) with un-premultiplied transparent alpha — no black square background on taskbar, tray, or desktop shortcuts.

---

## [ZeroFrameDesktop 6.9.0] — 2026-12-15

**Git tag:** `zeroframe-v6.9.0` · **Matching controller/studio release:** `zeroframe` `v6.9.0`

### Added
- **THE FINALS Native Host Support:**
  - Protected `Discovery`, `Discovery-e`, `Discovery-d`, `Discovery-Win64-Shipping`, and `EasyAntiCheat_EOS` in `GameBoostService.cs`.
  - Added `Discovery*` binaries to RTSS preferred game detection (`TelemetryService.cs`) and read-only Match Found auto-focus allowlist (`QueueAlertService.cs`).

---

## [X1AppHost 1.0.0] — 2026-12-14

**Git tag:** `x1-apphost-v1.0.0`

### Added
- **`X1AppHost/` (`.NET 11.0-windows`, WebView2):** Generic single-instance native Windows desktop host powering standalone `.exe` launchers for Control Center, DentoBot Glass-Box, T-Floor, Stream Kit, Chennai Cycling, Hammond's Arena, and Merit.gg India under `release/<App>/`.
- **Smart Backend Lifecycle:** Probes `127.0.0.1:<port>` first (reuses already-running servers without killing them on exit), or spawns the app's local Node/Vite server silently (`CreateNoWindow = true`) bound to a Win32 `JobObject` (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`) for guaranteed clean shutdown.
- **Native UX:** Immersive dark title bar, custom `.ico` window/taskbar icon, single-instance Named Pipe window focus, `--check` headless config validator, `Ctrl+Shift+O` open-in-browser shortcut, and automatic localhost mic/camera permissions for T-Floor.
- **Desktop Suite Installer (`release/install-desktop-suite.ps1`):** Generates per-app `.exe`, `app-config.json`, custom 64×64 `.ico` artwork, and installs all 9 shortcuts into `Desktop\X1 Apps\`.

---

## [ZeroFrameDesktop 6.8.0] — 2026-12-14

**Git tag:** `zeroframe-v6.8.0` · **Matching controller/studio release:** `zeroframe` `v6.8.0`

### Added
- **Allowlisted External Download & Verified Installer Bridge (`Program.cs`):** Added strict allowlist for official OBS, RTSS, ntfy, and `ghostarun/zeroframe-releases` links plus `launchInstaller` bridge restricted strictly to `%LOCALAPPDATA%\ZeroFrame\updates\*.exe` for 1-click SHA-256 verified updates.

---

## [ZeroFrameDesktop 6.7.1] — 2026-12-14

**Git tag:** `zeroframe-v6.7.1` · **Matching controller/studio release:** `zeroframe` `v6.7.1`

### Changed
- Synced assembly/runtime version to `6.7.1` and rebuilt self-contained Friends Beta installer & Portable ZIP (`ZeroFrame-Setup-v6.7.1.exe` / `ZeroFrame-Portable-v6.7.1-win-x64.zip`) including Read-Only Match Found & Queue Alerts + 1-click friend setup UX.

---

## [ZeroFrameDesktop 6.7.0] — 2026-12-14

**Git tag:** `zeroframe-v6.7.0` · **Matching controller/studio release:** `zeroframe` `v6.7.0`

### Added
- **Read-Only Match Found & Queue Alert Desktop Actions (`QueueAlertService.cs`, `TelemetryService.cs`, `MonitorWidget.cs`, `Program.cs`):**
  - Added synthesized 44.1 kHz 16-bit PCM **Local Windows Chime** (normal Match Found + urgent 3-tone OW2 Inactivity Warning) playing via Windows default audio even when game audio is muted.
  - Added opt-in **Auto-Focus Game Window** (`ShowWindow(SW_RESTORE)` + `SetForegroundWindow` + `FlashWindowEx` fallback) for `Overwatch.exe` and `VALORANT-Win64-Shipping.exe` with **zero keyboard/mouse input injection**.
  - Added live **`⚠ INACTIVITY WARNING · KICKOUT IN Xs`** countdown banner chip inside the 2nd-monitor widget when OW2's inactivity banner is detected.

---

## [ZeroFrameDesktop 6.6.0] — 2026-12-14

**Git tag:** `zeroframe-v6.6.0` · **Matching controller/studio release:** `zeroframe` `v6.6.0`

### Added
- **Zero-Dependency Portable & Inno Setup Packaging (`ZeroFrame-Setup.iss`, `Program.cs`, `ZeroFrame.csproj`):**
  - Switched release distribution to self-contained `.NET 11` `win-x64` (`ZeroFrame.exe`) with relative-first discovery for bundled `runtime\node\node.exe`, `runtime\ffmpeg\`, and `app\controller\dist\src\index.js` (zero hardcoded Scoop/dev paths).
  - Added Inno Setup 6/7 installer (`ZeroFrame-Setup-v6.6.0.exe`) with WebView2 Runtime check, Desktop/Start Menu shortcuts, and clean uninstaller preserving clips & SQLite DB.
  - Added rotating controller daemon log (`%LOCALAPPDATA%\ZeroFrame\logs\controller.log`), graceful WebView2 missing-runtime prompt (with instant browser fallback), and Tray menu **`Export Diagnostics ZIP (Support)`** (calls controller endpoint with native C# redacted fallback).

### Changed
- **Friends Beta Safe Defaults (`Program.cs`, `GameBoostService.cs`):** Defaulted `Auto Game Boost` to **OFF** on fresh installs (persisted in `%LOCALAPPDATA%\ZeroFrame\desktop-prefs.json` when opted in) and removed hardcoded `E:\OneDrive` fallback.

---

## [ZeroFrameDesktop 6.5.6] — 2026-12-14

**Git tag:** `zeroframe-v6.5.6` · **Matching controller/studio release:** `zeroframe` `v6.5.6`

### Fixed
- **In-Game Recording Status & Clips Count in All 3 Telemetry Modes (`MonitorWidget.cs`):** `Zero Impact` now shows a lightweight 90px recording-status + clips-count strip during gameplay (0 RTSS / 0 PerfLogger); Compact and modular views always retain clips count alongside recording status.
- **Windows 11 Taskbar Icon (`ZeroFrame.ico`, `Program.cs`):** Rebuilt `ZeroFrame.ico` with uncompressed 32-bit DIB frames (`16/24/32/48/64px`) + `256px` PNG and explicitly pushed `WM_SETICON` (`ICON_SMALL` + `ICON_BIG`) on `ZeroFrameStudioForm.HandleCreated` + refreshed shell icon cache.

---

## [ZeroFrameDesktop 6.5.5] — 2026-12-14

**Git tag:** `zeroframe-v6.5.5` · **Matching controller/studio release:** `zeroframe` `v6.5.5`

### Added
- **In-Game-Only Widget & 3-Tier Telemetry Impact Modes (`MonitorWidget.cs`, `TelemetryService.cs`, `PerfLogger.cs`, `Program.cs`):**
  - Added `OnlyShowInGame` (default `true`) and `TelemetryMode` (`zero_impact`, `live_metrics`, `monitor_and_store`) to `WidgetPreferences`.
  - Widget now stays hidden on desktop at startup/idle and auto-shows only when a game launches (and auto-hides on game exit).
  - `ZeroFramePerfLogger.SetEnabled(bool)` pauses all RTSS/CPU/disk work in `zero_impact` and `live_metrics` modes; `TelemetryService` skips RTSS entirely and slows polling to 8s in `zero_impact`.
  - Added live reload from `widget-prefs.json` + WebView2 `widgetPrefsUpdated` bridge so Studio Capture tab controls apply in <50ms, plus `Only Show While Game Is Active` and `Telemetry & Impact Mode` in the widget right-click menu.

---

## [ZeroFrameDesktop 6.5.4] — 2026-12-14

**Git tag:** `zeroframe-v6.5.4` · **Matching controller/studio release:** `zeroframe` `v6.5.4`

### Changed
- **Crimson Aperture Native App Icon (`ZeroFrameDesktop/ZeroFrame.ico`, `ZeroFrame.csproj`, `Program.cs`):** Embedded multi-resolution (`16/32/48/256px`) Logo 2 `.ico` via `<ApplicationIcon>` and updated `CreateZeroFrameIcon()` to load `ZeroFrame.ico` (with `ExtractAssociatedIcon` and procedural fallbacks) for the Windows `.exe`, taskbar, tray icon, and Studio window titlebar.

---

## [ZeroFrameDesktop 6.5.3] — 2026-12-14

**Git tag:** `zeroframe-v6.5.3` · **Matching controller/studio release:** `zeroframe` `v6.5.3`

### Fixed
- **Off-Game Mic Hype Guard (`ZeroFrameDesktop/Program.cs`):** `SendMicHypeEventAsync` now checks `_telemetry.LatestSnapshot` and silently skips posting vocal hype events when no game is running (`ActiveProcess` empty) or while `full_match` mode is in idle standby (`!RecordingActive`).

---

## [ZeroFrameDesktop 6.5.0] — 2026-12-14

**Git tag:** `zeroframe-v6.5.0` · **Matching controller/studio release:** `zeroframe` `v6.5.0`

### Changed
- **Version Metadata Sync (`ZeroFrameDesktop/ZeroFrame.csproj`):** Synchronized SemVer `6.5.0` (`AssemblyVersion`, `FileVersion`, `InformationalVersion`) alongside ZeroFrame v6.5.0 Smart Event Clips & Idle Analysis Scheduler release.

---

## [ZeroFrameDesktop 6.4.0] — 2026-12-14

**Git tag:** `zeroframe-v6.4.0` · **Matching controller/studio release:** `zeroframe` `v6.4.0`

### Added
- **Vanguard-Safe Game Boost Rules (`ZeroFrameDesktop/GameBoostService.cs`):**
  - Added `vgtray` and `vgc` to `ProtectedProcesses`.
  - Game-aware launcher protection: skips lowering/EcoQoS on `RiotClientServices`, `RiotClientUx`, and `RiotClientUxRender` while Valorant is active.
  - Added OneDrive-redirected Documents path detection (`%OneDrive%\Documents`, `E:\OneDrive\Documents`) to read-only `CheckOw2SettingsWarnings()`.
- **Assembly & Package Versioning (`ZeroFrameDesktop/ZeroFrame.csproj`):** Embedded SemVer `6.4.0` (`AssemblyVersion`, `FileVersion`, `InformationalVersion`).

---

## [ZeroFrameDesktop 6.3.0] — 2026-12-14

**Included in Git tag:** `zeroframe-v6.4.0`

### Added
- **`TelemetryService.cs`:** Persistent background `ZeroFrameTelemetryService` polling `/api/widget-status` (5s in-game / 2s idle) + `SharedRtssReader` (single cached `RTSSSharedMemoryV2` mapping across the app). Decouples `PerfLogger` and `GameBoostService` from widget visibility.
- **`GameBoostService.cs`:** Safe, reversible, zero-admin Max-FPS boost with crash-recovery journal (`%LOCALAPPDATA%\ZeroFrame\boost-journal.json`), lowering non-essential launchers/browsers/dev tools + Node controller to `BelowNormal` (EcoQoS on launchers/browsers) and pausing `wallpaper64.exe` during gameplay — strictly protecting `audiodg`, Sonar, OBS, Discord, RTSS, Afterburner, Vanguard, and games.
- Tray menu toggle `Auto Game Boost (Max-FPS)`.

### Changed
- **`MonitorWidget.cs`:** Removed embedded HTTP polling loop and duplicate RTSS reads; subscribes to `ZeroFrameTelemetryService` only while visible (0 HTTP / 0 RTSS / 0 paint when hidden).
- **`PerfLogger.cs`:** Switched to `SharedRtssReader`, added 5s pre-drop ring buffer + rolling tracked-process CPU attribution, removed `<40 MB` culprit blind spot with `Stopwatch`-measured elapsed ms + PID reporting, and buffered JSONL/summary writes to 30s during gameplay.

### Fixed
- **`Program.cs` (`MicHypeMonitor`):** Migrated WinMM audio capture from `CALLBACK_FUNCTION` (where calling `waveInAddBuffer` risked deadlock) to `CALLBACK_EVENT` + dedicated `BelowNormal` worker thread.

---

## [ZeroFrameDesktop 6.2.0 / LogPoseDesktop 5.1.0] — 2026-12-14

**Git tag:** `zeroframe-v6.2.0` (`13aba3b`) · **Baseline**

### Added
- Initial native C# .NET 11 WinForms/WebView2 desktop wrappers for ZeroFrame (`ZeroFrame.exe` v6.2 with opaque `DISPLAY2` widget, `PerfLogger`, focus-steal autopsy, `MicHypeMonitor`) and Log Pose (`LogPose.exe` v5.1).
