# X1 Native Desktop Wrappers — Patch Update Logs & Release Process

This directory indexes releases for `desktop-apps` (`ZeroFrameDesktop` and `LogPoseDesktop`).

## Patch Index

| App & Version | Date | Scope | Git Tag | Detailed Patch Log |
| :--- | :---: | :--- | :--- | :--- |
| **X1Box v2.3.1** | 2026-12-25 | Headset Alert Parity (Nova HID Mutex, Charge/Unplug/Dock/Swap Alerts, Balloon Fallback, Yellow Charging Cue) | `x1box-v2.3.1` | [`X1Box/README.md`](../../X1Box/README.md) · [`CHANGELOG.md`](../../CHANGELOG.md) |
| **X1Box v2.3.0** | 2026-12-25 | Clearer Mouse Charging Icon (Dark+Yellow), Razer HID Mutex/Echo Fix, Charge/Unplug & 5.5s Low-Battery Alerts, Dock Spare Battery Status | `x1box-v2.3.0` | [`X1Box/README.md`](../../X1Box/README.md) · [`CHANGELOG.md`](../../CHANGELOG.md) |
| **X1Box v2.2.0** | 2026-12-25 | Auto-Switch to Arctis Nova Pro Wireless on Hardware Power-On (3s HID Edge Detection + 2-Read Debounce + Optional Power-Off Toggle) | `x1box-v2.2.0` | [`X1Box/README.md`](../../X1Box/README.md) · [`CHANGELOG.md`](../../CHANGELOG.md) |
| **X1Box v2.1.0** | 2026-12-23 | Opus 5.6 Shape-First `16×16` Tray Icons (Cyan Earcup Headset, Amber Soundbar Speakers, Solid Mouse Body + Scroll Wheel) | `x1box-v2.1.0` | [`X1Box/README.md`](../../X1Box/README.md) · [`CHANGELOG.md`](../../CHANGELOG.md) |
| **X1Box v2.0.0** | 2026-12-21 | Renamed from SonarSwitch; added zero-Synapse **Razer Viper V3 Pro** battery monitor, 2nd crisp 16×16 tray icon, low-battery/charged alerts & auto-migration | `x1box-v2.0.0` | [`X1Box/README.md`](../../X1Box/README.md) · [`CHANGELOG.md`](../../CHANGELOG.md) |
| **SonarSwitch v1.1.1** | 2026-12-21 | Razor-Sharp Native 16×16 Pixel-Grid Tray Battery % Icon with Headphone Arc / Soundbar Cue | `sonarswitch-v1.1.1` | [`SonarSwitch/README.md`](../../SonarSwitch/README.md) · [`CHANGELOG.md`](../../CHANGELOG.md) |
| **SonarSwitch v1.1.0** | 2026-12-21 | Floating OSD Toast (2nd Monitor / Topmost Primary), Direct-HID Arctis Nova Pro Battery %, Tray Icon Badge & Low-Battery Alerts | `sonarswitch-v1.1.0` | [`SonarSwitch/README.md`](../../SonarSwitch/README.md) · [`CHANGELOG.md`](../../CHANGELOG.md) |
| **SonarSwitch v1.0.0** | 2026-12-21 | SteelSeries Sonar Tray Switcher, Global Hotkey, Mic Guard, Live Device Pickers & Portable `install.ps1` | `sonarswitch-v1.0.0` | [`SonarSwitch/README.md`](../../SonarSwitch/README.md) · [`CHANGELOG.md`](../../CHANGELOG.md) |
| **ZeroFrameDesktop v6.7.0** | 2026-12-14 | Synthesized Local Audio Chime, Opt-In Read-Only Auto-Focus Game Window & Widget Live Inactivity Kickout Countdown | `zeroframe-v6.7.0` | [`zeroframe/docs/patches/v6.7.0-read-only-match-found-and-queue-alerts.md`](../../../zeroframe/docs/patches/v6.7.0-read-only-match-found-and-queue-alerts.md) |
| **ZeroFrameDesktop v6.6.0** | 2026-12-14 | Self-Contained `.NET 11` Friends Beta Packaging, Relative Bundled Runtime, Inno Setup Installer, Opt-In GameBoost Default OFF & Tray Diagnostics ZIP | `zeroframe-v6.6.0` | [`zeroframe/docs/patches/v6.6.0-friends-beta-packaging-preflight-diagnostics.md`](../../../zeroframe/docs/patches/v6.6.0-friends-beta-packaging-preflight-diagnostics.md) |
| **ZeroFrameDesktop v6.5.6** | 2026-12-14 | Widget Recording Status & Clips Count in All 3 Modes + Native 32-Bit DIB Taskbar Icon | `zeroframe-v6.5.6` | [`zeroframe/docs/patches/v6.5.6-widget-all-modes-and-taskbar-icon.md`](../../../zeroframe/docs/patches/v6.5.6-widget-all-modes-and-taskbar-icon.md) |
| **X1AppHost v1.0.0** | 2026-12-14 | Generic Native WebView2 Launcher Host for All 7 Web Apps + Desktop `X1 Apps` Suite Installer | `x1-apphost-v1.0.0` | `desktop-apps/CHANGELOG.md` |
| **ZeroFrameDesktop v6.4.0** | 2026-12-14 | Vanguard-Safe GameBoost (`vgtray`/`vgc`, `RiotClient*` skip in Valorant), OneDrive OW2 Config Audit & SemVer Assembly Metadata | `zeroframe-v6.4.0` | [`zeroframe/docs/patches/v6.4.0-valorant-parity-and-studio-v6.md`](../../../zeroframe/docs/patches/v6.4.0-valorant-parity-and-studio-v6.md) |
| **ZeroFrameDesktop v6.3.0** | 2026-12-14 | Decoupled `TelemetryService` + `SharedRtssReader`, Journaled `GameBoostService`, Buffered `PerfLogger`, Deadlock-Safe `MicHypeMonitor` | included in `zeroframe-v6.4.0` | [`zeroframe/docs/patches/v6.3.0-max-fps-backend.md`](../../../zeroframe/docs/patches/v6.3.0-max-fps-backend.md) |
| **ZeroFrameDesktop v6.2.0** | 2026-12-14 | Opaque `DISPLAY2` Widget, `PerfLogger`, Focus-Steal Autopsy & `MicHypeMonitor` Baseline | `zeroframe-v6.2.0` | Baseline commit (`13aba3b`) |
| **LogPoseDesktop v5.1.0** | 2026-12-14 | Native WebView2 Tray Host, JobObject Lifecycle & Gaming-Aware Hydration Reminders Baseline | `logpose-v5.1.0` | [`log-pose/docs/patches/v5.1.0-baseline-and-changelog.md`](../../../log-pose/docs/patches/v5.1.0-baseline-and-changelog.md) |

---

## Mandatory Release & Version Control Workflow

1. Sync `<Version>`, `<AssemblyVersion>`, `<FileVersion>`, and `<InformationalVersion>` in the target `.csproj`.
2. Update `desktop-apps/CHANGELOG.md`, add a row to this index, and update the root `CHANGELOG.md` fleet matrix.
3. Publish (only when no game is running) to `G:\dev\projects\t3\x1-local-repair\release\<App>`.
4. Commit and create an app-scoped annotated tag (`zeroframe-vX.Y.Z` or `logpose-vX.Y.Z`), then `git push origin main --tags`.
