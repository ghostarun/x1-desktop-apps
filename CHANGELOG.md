# Changelog — X1 Native Desktop Wrappers (`desktop-apps`)

All notable changes to native C# .NET 11 Windows desktop hosts (`ZeroFrameDesktop`, `LogPoseDesktop`) are documented in this file.

This repository tracks per-app SemVer tags (`zeroframe-vX.Y.Z`, `logpose-vX.Y.Z`) alongside [`zeroframe/CHANGELOG.md`](../zeroframe/CHANGELOG.md).

---

## [Unreleased]

- Optional native C# WinRT in-memory OCR helper to eliminate PowerShell worker process overhead.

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
