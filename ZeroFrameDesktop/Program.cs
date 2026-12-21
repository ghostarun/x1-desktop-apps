using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO.Compression;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace ZeroFrameDesktop;

internal static class Program
{
    internal static readonly bool IsCanary =
        File.Exists(Path.Combine(AppContext.BaseDirectory, "canary.channel"))
        || string.Equals(Environment.GetEnvironmentVariable("ZEROFRAME_CHANNEL"), "canary", StringComparison.OrdinalIgnoreCase);

    private static string MutexName => IsCanary ? "Global\\ZeroFrameDesktopApp_Canary_v1" : "Global\\ZeroFrameDesktopApp_v1";
    private static string PipeName => IsCanary ? "ZeroFrameDesktopApp_Canary_IPC_v1" : "ZeroFrameDesktopApp_IPC_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        bool startInTray = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        bool showWidgetOnly = args.Any(a => a.Equals("--show-widget", StringComparison.OrdinalIgnoreCase));
        bool requestQuit = args.Any(a => a.Equals("--quit", StringComparison.OrdinalIgnoreCase));

        if (requestQuit)
        {
            SignalExistingInstance("QUIT");
            return;
        }

        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance(showWidgetOnly ? "SHOW_WIDGET" : "SHOW");
            return;
        }

        ApplicationConfiguration.Initialize();
        RegisterGlobalExceptionHandlers();
        try
        {
            using var app = new ZeroFrameTrayContext(startInTray, showWidgetOnly);
            Application.Run(app);
        }
        catch (Exception ex)
        {
            LogCrash("Fatal error during startup/run", ex);
            ShowFriendlyCrashMessage();
        }
    }

    internal static string CrashLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ZeroFrame",
        "zeroframe-desktop-crash.log");

    private static readonly object CrashLogLock = new();
    private static int _crashDialogShown;

    private static void RegisterGlobalExceptionHandlers()
    {
        try
        {
            // Must be set before any control is created; routes WinForms UI-thread exceptions to ThreadException
            // instead of the raw .NET "Continue / Quit" dialog.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) =>
            {
                LogCrash("Unhandled UI-thread exception", e.Exception);
                ShowFriendlyCrashMessage();
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                LogCrash(e.IsTerminating ? "Unhandled fatal exception" : "Unhandled exception", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "unknown"));
                if (e.IsTerminating) ShowFriendlyCrashMessage();
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                LogCrash("Unobserved task exception", e.Exception);
                e.SetObserved();
            };
        }
        catch (Exception ex)
        {
            LogCrash("Registering exception handlers failed", ex);
        }
    }

    internal static void LogCrash(string context, Exception? ex)
    {
        try
        {
            lock (CrashLogLock)
            {
                string path = CrashLogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024)
                {
                    string prev = path + ".1";
                    if (File.Exists(prev)) File.Delete(prev);
                    File.Move(path, prev);
                }
                File.AppendAllText(path,
                    $"[{DateTime.UtcNow:O}] [{(IsCanary ? "canary" : "stable")}] {context}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch
        {
            // logging must never throw
        }
    }

    private static void ShowFriendlyCrashMessage()
    {
        // Show at most one dialog per run so a crash loop can't spam the user
        if (Interlocked.Exchange(ref _crashDialogShown, 1) != 0) return;
        try
        {
            MessageBox.Show(
                "ZeroFrame hit an unexpected problem.\n\n" +
                "Technical details were saved to:\n" + CrashLogPath + "\n\n" +
                "If this keeps happening, please attach that file when you report the issue.",
                "ZeroFrame",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        catch
        {
            // nothing more we can do
        }
    }

    private static void SignalExistingInstance(string command = "SHOW")
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1200);
            using var writer = new StreamWriter(client);
            writer.WriteLine(command);
            writer.Flush();
        }
        catch
        {
            // Existing instance may be exiting
        }
    }

    internal static string PipeChannel => PipeName;
}

internal sealed class ZeroFrameTrayContext : ApplicationContext
{
    private static int DefaultPort => Program.IsCanary ? 4412 : 4410;
    private readonly int Port;
    private readonly string BaseUrl;
    private static readonly HttpClient HealthHttp = new() { Timeout = TimeSpan.FromMilliseconds(450) };
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static string RunValueName => Program.IsCanary ? "ZeroFrameCanary" : "ZeroFrame";

    private readonly NotifyIcon _trayIcon;
    private readonly Icon _appIcon;
    // Game process the controller's GameWatcher reports as active (e.g. "Overwatch.exe"); read by the
    // Studio window's foreground watcher so any ZeroFrame-detected game also triggers auto-hide-to-tray.
    private volatile string? _controllerActiveProcess;
    private readonly ToolStripMenuItem _startupItem;
    private readonly ToolStripMenuItem _micHypeItem;
    private readonly ToolStripMenuItem _gameBoostItem;
    private readonly ToolStripMenuItem _notRecordingAlertItem;
    private readonly ToolStripMenuItem _widgetItem;
    private bool _pendingArmBalloonActive;
    private DateTime _pendingArmBalloonShownUtc = DateTime.MinValue;
    private bool _pendingRehookBalloonActive;
    private DateTime _pendingRehookBalloonShownUtc = DateTime.MinValue;
    private readonly HotkeyMessageWindow? _hotkeyWindow;
    private readonly MicHypeMonitor _micMonitor;
    private readonly SharedRtssReader _rtssReader;
    private readonly ZeroFramePerfLogger _perfLogger;
    private readonly GameBoostService _gameBoost;
    private readonly ZeroFrameTelemetryService _telemetry;
    private readonly ZeroFrameMonitorWidget _monitorWidget;
    private readonly SynchronizationContext _uiSync;
    private readonly CancellationTokenSource _cts = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly HttpClient _saveReplayHttp = new() { Timeout = TimeSpan.FromSeconds(25) };
    private readonly string _appDataDir;
    private readonly string _desktopPrefsPath;
    private readonly string _controllerLogPath;
    private readonly object _logLock = new();
    private readonly string _serverEntry;
    private readonly string _nodeExe;
    private readonly string? _ffmpegDir;
    private readonly JobObject _job = new();
    private readonly object _backendLock = new();
    private readonly Queue<DateTime> _restartHistoryUtc = new();
    private static readonly int[] WatchdogBackoffMs = { 1000, 2000, 5000, 15000 };
    private int _watchdogFailures;
    private Process? _backendProc;
    private ZeroFrameStudioForm? _studioForm;
    private bool _isQuitting;

    private static string GetAppVersion()
    {
        var asm = typeof(ZeroFrameTrayContext).Assembly;
        var infoVer = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            return (plusIdx > 0 ? infoVer[..plusIdx] : infoVer).Trim();
        }
        var v = asm.GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "7.2.0";
    }

    private sealed class DesktopPreferences
    {
        public bool GameBoostEnabled { get; set; } = false; // Opt-in on fresh installs (Friends Beta safe default)
        public bool MicHypeEnabled { get; set; } = false;   // Opt-in OFF by default so Win11 mic privacy indicator stays off (B12)
        public bool NotRecordingAlertEnabled { get; set; } = true; // Safeguard warning if a supported game runs > 12s while OBS is unarmed/offline
    }

    private static void SeedCanaryDataFromStableIfNeeded(string stableDir, string canaryDir)
    {
        try
        {
            string canaryDb = Path.Combine(canaryDir, "zeroframe.sqlite");
            string stableDb = Path.Combine(stableDir, "zeroframe.sqlite");
            if (!File.Exists(canaryDb) && File.Exists(stableDb))
            {
                File.Copy(stableDb, canaryDb, overwrite: false);
                foreach (string suffix in new[] { "-wal", "-shm" })
                {
                    string src = stableDb + suffix;
                    string dst = canaryDb + suffix;
                    if (File.Exists(src) && !File.Exists(dst))
                    {
                        File.Copy(src, dst, overwrite: false);
                    }
                }
            }
            string canaryPrefs = Path.Combine(canaryDir, "widget-prefs.json");
            string stablePrefs = Path.Combine(stableDir, "widget-prefs.json");
            if (!File.Exists(canaryPrefs) && File.Exists(stablePrefs))
            {
                File.Copy(stablePrefs, canaryPrefs, overwrite: false);
            }
        }
        catch
        {
            // Non-fatal: Canary can start with a fresh DB if stable DB is locked or absent
        }
    }

    public ZeroFrameTrayContext(bool startInTray, bool forceShowWidget = false)
    {
        _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _appDataDir = Path.Combine(localAppData, Program.IsCanary ? "ZeroFrame-Canary" : "ZeroFrame");
        Directory.CreateDirectory(_appDataDir);
        if (Program.IsCanary)
        {
            SeedCanaryDataFromStableIfNeeded(Path.Combine(localAppData, "ZeroFrame"), _appDataDir);
        }
        _desktopPrefsPath = Path.Combine(_appDataDir, "desktop-prefs.json");
        _controllerLogPath = Path.Combine(_appDataDir, "logs", "controller.log");

        var desktopPrefs = LoadDesktopPreferences(_desktopPrefsPath);
        Port = ResolveLoopbackPort(DefaultPort);
        BaseUrl = $"http://127.0.0.1:{Port}";
        var cfg = LoadLaunchConfig();
        _serverEntry = cfg.ServerEntry;
        _nodeExe = cfg.NodeExe;
        _ffmpegDir = cfg.FfmpegDir;

        _appIcon = CreateZeroFrameIcon();

        _startupItem = new ToolStripMenuItem("Start in Tray with Windows")
        {
            CheckOnClick = true,
            Checked = IsAutoStartEnabled()
        };
        _startupItem.Click += (_, _) => SetAutoStart(_startupItem.Checked);
        // (SetAutoStart reverts the checkbox + shows a friendly balloon if the registry write is blocked)

        _micHypeItem = new ToolStripMenuItem("Vocal Detector (Laugh / Rage / Hype)")
        {
            CheckOnClick = true,
            Checked = desktopPrefs.MicHypeEnabled
        };
        _micHypeItem.Click += (_, _) =>
        {
            _micMonitor.SetEnabled(_micHypeItem.Checked);
            SaveDesktopPreferences(_desktopPrefsPath, new DesktopPreferences
            {
                GameBoostEnabled = _gameBoostItem.Checked,
                MicHypeEnabled = _micHypeItem.Checked,
                NotRecordingAlertEnabled = _notRecordingAlertItem.Checked
            });
            ShowBalloon("ZeroFrame", _micHypeItem.Checked ? "Vocal detector (Laugh / Rage / Hype) armed." : "Vocal detector paused.");
        };

        _gameBoostItem = new ToolStripMenuItem("Auto Game Boost (Optional Max-FPS)")
        {
            CheckOnClick = true,
            Checked = desktopPrefs.GameBoostEnabled
        };
        _gameBoostItem.Click += (_, _) =>
        {
            _gameBoost.SetEnabled(_gameBoostItem.Checked);
            SaveDesktopPreferences(_desktopPrefsPath, new DesktopPreferences
            {
                GameBoostEnabled = _gameBoostItem.Checked,
                MicHypeEnabled = _micHypeItem.Checked,
                NotRecordingAlertEnabled = _notRecordingAlertItem.Checked
            });
            ShowBalloon("ZeroFrame", _gameBoostItem.Checked
                ? "Auto Game Boost armed (lowers background apps & pauses wallpaper in-game, fully reversible)."
                : "Auto Game Boost off (all priorities restored).");
        };

        _notRecordingAlertItem = new ToolStripMenuItem("Not Recording Warning (In-Game)")
        {
            CheckOnClick = true,
            Checked = desktopPrefs.NotRecordingAlertEnabled
        };
        _notRecordingAlertItem.Click += (_, _) =>
        {
            _telemetry?.SetNotRecordingAlertEnabled(_notRecordingAlertItem.Checked);
            SaveDesktopPreferences(_desktopPrefsPath, new DesktopPreferences
            {
                GameBoostEnabled = _gameBoostItem.Checked,
                MicHypeEnabled = _micHypeItem.Checked,
                NotRecordingAlertEnabled = _notRecordingAlertItem.Checked
            });
            ShowBalloon("ZeroFrame", _notRecordingAlertItem.Checked
                ? "Not Recording safeguard warning enabled (alerts after 12s in-game if unarmed)."
                : "Not Recording safeguard warning muted.");
        };

        _widgetItem = new ToolStripMenuItem("2nd-Monitor Telemetry Widget")
        {
            CheckOnClick = true,
            Checked = true
        };
        _widgetItem.Click += (_, _) =>
        {
            if (_monitorWidget == null) return;
            if (_widgetItem.Checked) _monitorWidget.ShowWidget();
            else _monitorWidget.HideWidget();
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Clips", null, (_, _) => OpenStudioWindow());
        menu.Items.Add(_widgetItem);
        menu.Items.Add("Move Widget to Other Monitor", null, (_, _) => _monitorWidget?.MoveToNextMonitor());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Save Replay Clip (F8)", null, (_, _) => _ = TriggerSaveReplayAsync());
        menu.Items.Add("Toggle Record (F9)", null, (_, _) => _ = TriggerToggleRecordAsync());
        menu.Items.Add("Drop Bookmark (F10)", null, (_, _) => _ = TriggerBookmarkAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_micHypeItem);
        menu.Items.Add(_gameBoostItem);
        menu.Items.Add(_notRecordingAlertItem);
        var trayNtfyItem = new ToolStripMenuItem("Phone Push Alerts (ntfy)") { CheckOnClick = false };
        var trayDiscordItem = new ToolStripMenuItem("Discord Channel Alerts") { CheckOnClick = false };
        trayNtfyItem.Click += (_, _) => _ = ToggleAlertChannelFromTrayAsync("ntfy");
        trayDiscordItem.Click += (_, _) => _ = ToggleAlertChannelFromTrayAsync("discord");
        menu.Opening += (_, _) =>
        {
            var snap = _telemetry?.LatestSnapshot;
            if (snap != null)
            {
                trayNtfyItem.Checked = snap.AlertMasterEnabled && snap.NtfyEnabled;
                trayDiscordItem.Checked = snap.AlertMasterEnabled && snap.DiscordEnabled;
            }
        };
        menu.Items.Add(trayNtfyItem);
        menu.Items.Add(trayDiscordItem);
        menu.Items.Add("Open Clips Folder", null, (_, _) => _ = OpenClipsFolderAsync());
        menu.Items.Add("Open FPS Perf Logs", null, (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_perfLogger.LogDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_perfLogger.LogDirectory}\"") { UseShellExecute = true });
            }
            catch { }
        });
        menu.Items.Add("Export Diagnostics ZIP (Support)", null, (_, _) => _ = ExportDiagnosticsZipAsync());
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit ZeroFrame", null, (_, _) => QuitApp());

        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = Program.IsCanary ? "ZeroFrame Canary — Read-Only Preview" : "ZeroFrame — Gaming Tray Active (F8 Clip)",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => OpenStudioWindow();
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) OpenStudioWindow();
        };
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            if (_pendingRehookBalloonActive && (DateTime.UtcNow - _pendingRehookBalloonShownUtc).TotalMinutes < 5)
            {
                _pendingRehookBalloonActive = false;
                _ = TriggerRehookCaptureAsync();
                return;
            }
            if (_pendingArmBalloonActive && (DateTime.UtcNow - _pendingArmBalloonShownUtc).TotalMinutes < 5)
            {
                _pendingArmBalloonActive = false;
                var snap = _telemetry?.LatestSnapshot;
                if (snap != null && snap.ControllerOnline && snap.ObsConnected && !snap.RecordingActive && !snap.ReplayBufferActive && !snap.CaptureFrozen)
                {
                    _ = TriggerToggleRecordAsync();
                    return;
                }
            }
            OpenStudioWindow();
        };

        // Native Win32 global hotkeys stay alive even when WebView2 UI is completely disposed (NEVER register in Canary!)
        if (!Program.IsCanary)
        {
            _hotkeyWindow = new HotkeyMessageWindow(OnGlobalHotkeyPressed, msg => AppendControllerLog("HOTKEY", msg));
            if (_hotkeyWindow.FailedHotkeys.Count > 0)
            {
                string keys = string.Join(", ", _hotkeyWindow.FailedHotkeys);
                _pendingArmBalloonActive = false;
                ShowBalloon(
                    "ZeroFrame — Hotkey Conflict",
                    $"Hotkey {keys} is already claimed by another app (OBS/NVIDIA/Discord). Close or rebind the conflicting shortcut.",
                    ToolTipIcon.Warning,
                    timeoutMs: 6000
                );
            }
        }

        // Native WinMM microphone vocal emotion detector (only opens audio device when enabled AND game is active — B12;
        // disabled in Canary unless ZEROFRAME_CANARY_MIC=1 is explicitly set so Canary never touches the live mic).
        bool allowMicMonitor = !Program.IsCanary || string.Equals(Environment.GetEnvironmentVariable("ZEROFRAME_CANARY_MIC"), "1", StringComparison.Ordinal);
        _micMonitor = new MicHypeMonitor(evt => _ = SendMicHypeEventAsync(evt));
        _micMonitor.SetEnabled(allowMicMonitor && _micHypeItem.Checked);

        StartIpcListener();
        // Start backend asynchronously so tray UI never freezes at startup
        _ = Task.Run(() => EnsureBackendStarted());

        // Single shared RTSS reader + decoupled background PerfLogger + safe reversible Game Boost + persistent TelemetryService
        _rtssReader = new SharedRtssReader();
        _perfLogger = new ZeroFramePerfLogger(_appDataDir, _rtssReader);
        _gameBoost = new GameBoostService(_appDataDir, enabled: _gameBoostItem.Checked);
        _telemetry = new ZeroFrameTelemetryService(
            BaseUrl,
            _rtssReader,
            _perfLogger,
            _gameBoost,
            () => _backendProc is { HasExited: false } p ? p.Id : null
        );
        _telemetry.SetNotRecordingAlertEnabled(_notRecordingAlertItem.Checked);
        _telemetry.QueueAlertReceived += alert => _uiSync.Post(_ => HandleQueueAlert(alert), null);
        _telemetry.NotRecordingWarningTriggered += (snap, reason) => _uiSync.Post(_ => HandleNotRecordingWarning(snap, reason), null);
        _telemetry.SnapshotUpdated += (snap, gameRunning) =>
        {
            // Privacy: RTSS being present/hooked is NOT a game. Only open the mic when the controller
            // explicitly reports GAME_ACTIVE or a recording is active.
            _micMonitor.SetGameActive(snap.ControllerOnline && (snap.ControllerGameActive || snap.RecordingActive));
            _controllerActiveProcess = snap.ActiveProcess;
        };

        // Zero-GPU-tax native C# GDI+ 2nd-monitor telemetry widget (subscribes to TelemetryService; 0 work when hidden)
        _monitorWidget = new ZeroFrameMonitorWidget(
            Path.Combine(_appDataDir, "widget-prefs.json"),
            _telemetry,
            _perfLogger,
            () => _micHypeItem.Checked,
            () => _uiSync.Post(_ => OpenStudioWindow(), null),
            () => _ = TriggerToggleRecordAsync(),
            () => _ = TriggerSaveReplayAsync(),
            () => _ = TriggerBookmarkAsync(),
            visible => _widgetItem.Checked = visible
        );

        // Ensure handle exists on the UI thread and immediately check for an already-running game
        // so the 2nd-monitor widget appears right away even if Overwatch.exe launched before ZeroFrame!
        _ = _monitorWidget.Handle;
        string? initialLocalGame = SupportedGameDetector.DetectRunningProcess(forceFresh: true);
        var initialSnap = _telemetry.LatestSnapshot;
        bool initialGameRunning = !string.IsNullOrEmpty(initialLocalGame)
            || !string.IsNullOrEmpty(initialSnap.ActiveProcess);
        if (forceShowWidget)
        {
            _monitorWidget.ShowWidget(forceOverrideInGame: true);
        }
        else if (_monitorWidget.ShouldBeVisibleNow(initialGameRunning))
        {
            _monitorWidget.SyncVisibilityForGameState(initialGameRunning);
        }
        else
        {
            // Single-monitor PCs or OnlyShowInGame with no game running: stay hidden until triggered.
            _widgetItem.Checked = _monitorWidget.PrefVisible && !_monitorWidget.IsSuppressedBySingleMonitorGuard;
        }

        if (!startInTray)
        {
            OpenStudioWindow();
        }
        else
        {
            ShowBalloon("ZeroFrame", "Running in tray + 2nd-monitor telemetry widget (0 WebView2).");
        }
    }

    private sealed record LaunchConfig(string ServerEntry, string NodeExe, string? FfmpegDir);

    private static DesktopPreferences LoadDesktopPreferences(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<DesktopPreferences>(File.ReadAllText(path));
                if (loaded != null) return loaded;
            }
        }
        catch
        {
            // ignore corrupted prefs and fall back to safe defaults
        }
        return new DesktopPreferences();
    }

    private static void SaveDesktopPreferences(string path, DesktopPreferences prefs)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(prefs, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // non-fatal
        }
    }

    private static string ResolveRelativePath(string baseDir, string candidate)
    {
        if (Path.IsPathRooted(candidate)) return candidate;
        return Path.GetFullPath(Path.Combine(baseDir, candidate));
    }

    private static LaunchConfig LoadLaunchConfig()
    {
        string exeDir = AppContext.BaseDirectory;
        string cfgPath = Path.Combine(exeDir, "app-config.json");

        // 1. Portable / Installed bundled layout FIRST (zero dev-machine assumptions!)
        string bundledServer = Path.GetFullPath(Path.Combine(exeDir, "app", "controller", "dist", "src", "index.js"));
        string devFallbackServer = Path.GetFullPath(Path.Combine(exeDir, "..", "..", "zeroframe", "controller", "dist", "src", "index.js"));
        string defaultServer = File.Exists(bundledServer) ? bundledServer : devFallbackServer;

        string defaultNode = FindNodeExe(exeDir);
        string? defaultFfmpegDir = FindFfmpegDir(exeDir);

        if (File.Exists(cfgPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                var root = doc.RootElement;
                string s = defaultServer;
                if (root.TryGetProperty("serverEntry", out var se) && se.GetString() is { Length: > 0 } sv)
                {
                    string resolved = ResolveRelativePath(exeDir, sv);
                    if (File.Exists(resolved)) s = resolved;
                }
                string n = defaultNode;
                if (root.TryGetProperty("nodeExe", out var ne) && ne.GetString() is { Length: > 0 } nv)
                {
                    string resolved = ResolveRelativePath(exeDir, nv);
                    if (File.Exists(resolved)) n = resolved;
                }
                string? ff = defaultFfmpegDir;
                if (root.TryGetProperty("ffmpegDir", out var fe) && fe.GetString() is { Length: > 0 } fv)
                {
                    string resolved = ResolveRelativePath(exeDir, fv);
                    if (File.Exists(Path.Combine(resolved, "ffmpeg.exe"))) ff = resolved;
                }
                return new LaunchConfig(s, n, ff);
            }
            catch
            {
                // fallback to bundled defaults
            }
        }

        return new LaunchConfig(defaultServer, defaultNode, defaultFfmpegDir);
    }

    private static string FindNodeExe(string exeDir)
    {
        string[] candidates =
        {
            Path.Combine(exeDir, "runtime", "node", "node.exe"),
            Path.Combine(exeDir, "node.exe"),
            @"C:\Program Files\nodejs\node.exe"
        };
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return "node";
    }

    private static string? FindFfmpegDir(string exeDir)
    {
        string[] candidates =
        {
            Path.Combine(exeDir, "runtime", "ffmpeg"),
            Path.Combine(exeDir, "ffmpeg")
        };
        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "ffmpeg.exe"))) return dir;
        }
        return null;
    }

    private void AppendControllerLog(string stream, string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_logLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_controllerLogPath)!);
                if (File.Exists(_controllerLogPath) && new FileInfo(_controllerLogPath).Length > 512 * 1024)
                {
                    string prev = _controllerLogPath + ".1";
                    if (File.Exists(prev)) File.Delete(prev);
                    File.Move(_controllerLogPath, prev);
                }
                File.AppendAllText(_controllerLogPath, $"[{DateTime.UtcNow:O}] [{stream}] {line}{Environment.NewLine}");
            }
            catch
            {
                // never throw from logging
            }
        }
    }

    private void EnsureBackendStarted()
    {
        if (IsBackendHealthySync()) return;
        if (!File.Exists(_serverEntry))
        {
            MessageBox.Show(
                $"ZeroFrame controller entry not found:\n{_serverEntry}\n\nPlease re-install ZeroFrame or extract the full portable folder.",
                "ZeroFrame",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error
            );
            return;
        }

        string dbPath = Path.Combine(_appDataDir, "zeroframe.sqlite");
        string controllerDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_serverEntry)!, "..", ".."));

        var psi = new ProcessStartInfo
        {
            FileName = _nodeExe,
            Arguments = $"\"{_serverEntry}\"",
            WorkingDirectory = controllerDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["ZEROFRAME_HOST"] = "127.0.0.1";
        psi.Environment["ZEROFRAME_PORT"] = Port.ToString();
        psi.Environment["ZEROFRAME_DB_PATH"] = dbPath;
        psi.Environment["ZEROFRAME_PORTABLE_ROOT"] = AppContext.BaseDirectory.TrimEnd('\\');
        psi.Environment["ZEROFRAME_APP_VERSION"] = GetAppVersion();
        psi.Environment["ZEROFRAME_CHANNEL"] = Program.IsCanary ? "canary" : "stable";
        if (Program.IsCanary)
        {
            string canaryExports = Path.Combine(_appDataDir, "exports");
            string canaryCache = Path.Combine(_appDataDir, "cache");
            Directory.CreateDirectory(canaryExports);
            Directory.CreateDirectory(canaryCache);
            psi.Environment["ZEROFRAME_OUTPUT_ROOT"] = canaryExports;
            psi.Environment["ZEROFRAME_CACHE_ROOT"] = canaryCache;
        }
        psi.Environment["ZEROFRAME_GAME_BOOST_ENABLED"] = _gameBoostItem.Checked ? "true" : "false";
        psi.Environment["SEED_DEMO"] = "false";

        // Prepend bundled runtime/ffmpeg and runtime/node to PATH so ZeroFrame needs ZERO external PATH dependencies
        var pathParts = new List<string>();
        if (!string.IsNullOrEmpty(_ffmpegDir) && Directory.Exists(_ffmpegDir))
        {
            pathParts.Add(_ffmpegDir);
            psi.Environment["ZEROFRAME_FFMPEG_DIR"] = _ffmpegDir;
            string ffBin = Path.Combine(_ffmpegDir, "ffmpeg.exe");
            string fpBin = Path.Combine(_ffmpegDir, "ffprobe.exe");
            if (File.Exists(ffBin)) psi.Environment["ZEROFRAME_FFMPEG_BIN"] = ffBin;
            if (File.Exists(fpBin)) psi.Environment["ZEROFRAME_FFPROBE_BIN"] = fpBin;
        }
        string? nodeDir = Path.GetDirectoryName(_nodeExe);
        if (!string.IsNullOrEmpty(nodeDir) && Directory.Exists(nodeDir))
        {
            pathParts.Add(nodeDir);
        }
        if (pathParts.Count > 0)
        {
            string existingPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = string.Join(";", pathParts) + (string.IsNullOrEmpty(existingPath) ? "" : ";" + existingPath);
        }

        lock (_backendLock)
        {
            if (_backendProc == null || _backendProc.HasExited)
            {
                var proc = Process.Start(psi);
                _backendProc = proc;
                if (proc != null)
                {
                    proc.EnableRaisingEvents = true;
                    proc.OutputDataReceived += (_, e) => AppendControllerLog("OUT", e.Data);
                    proc.ErrorDataReceived += (_, e) => AppendControllerLog("ERR", e.Data);
                    proc.Exited += (_, _) => OnBackendProcessExited(proc);
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    _job.AssignProcess(proc);
                }
            }
        }

        // Wait up to ~12s (handles cold Windows Defender first-run scans on friend PCs)
        for (int i = 0; i < 60; i++)
        {
            if (IsBackendHealthySync())
            {
                _watchdogFailures = 0;
                break;
            }
            if (_backendProc is { HasExited: true }) break;
            Thread.Sleep(200);
        }
    }

    private async Task<bool> WaitForBackendReadyAsync(int maxWaitMs = 15000, CancellationToken ct = default)
    {
        if (await IsBackendHealthyAsync(ct)) return true;
        _ = Task.Run(() => EnsureBackendStarted(), ct);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxWaitMs && !ct.IsCancellationRequested && !_isQuitting)
        {
            if (await IsBackendHealthyAsync(ct))
            {
                _watchdogFailures = 0;
                return true;
            }
            try
            {
                await Task.Delay(200, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        return await IsBackendHealthyAsync(ct);
    }

    private async Task<bool> IsBackendHealthyAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await HealthHttp.GetAsync($"{BaseUrl}/api/health", ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void OnBackendProcessExited(Process exitedProc)
    {
        if (_isQuitting || _cts.IsCancellationRequested) return;
        int exitCode = -1;
        try { exitCode = exitedProc.ExitCode; } catch { }
        AppendControllerLog("WATCHDOG", $"Controller exited unexpectedly (code={exitCode}). Scheduling recovery...");

        int delayMs;
        lock (_backendLock)
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-10);
            while (_restartHistoryUtc.Count > 0 && _restartHistoryUtc.Peek() < cutoff)
            {
                _restartHistoryUtc.Dequeue();
            }
            if (_restartHistoryUtc.Count >= 5)
            {
                AppendControllerLog("WATCHDOG", "Restart budget exhausted (5 restarts in 10 min). Waiting for user action.");
                _uiSync.Post(_ => ShowBalloon("ZeroFrame Controller Stopped", "Controller crashed repeatedly. Export Diagnostics ZIP from the tray menu."), null);
                return;
            }
            _restartHistoryUtc.Enqueue(DateTime.UtcNow);
            int idx = Math.Min(_watchdogFailures, WatchdogBackoffMs.Length - 1);
            delayMs = WatchdogBackoffMs[idx];
            _watchdogFailures++;
        }

        _uiSync.Post(_ => ShowBalloon("ZeroFrame Auto-Recovering", $"Controller restarted after unexpected exit (backoff {delayMs / 1000}s)."), null);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, _cts.Token);
                if (!_isQuitting && !_cts.IsCancellationRequested)
                {
                    EnsureBackendStarted();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppendControllerLog("WATCHDOG", $"Restart attempt failed: {ex.Message}");
            }
        });
    }

    private static int ResolveLoopbackPort(int preferred)
    {
        // Reuse preferred port if our controller is already healthy there
        try
        {
            var resp = HealthHttp.GetAsync($"http://127.0.0.1:{preferred}/api/health").GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode) return preferred;
        }
        catch { }

        // Otherwise find first bindable loopback port starting at 4410 (handles Hyper-V/WSL excluded port ranges)
        for (int candidate = preferred; candidate <= preferred + 15; candidate++)
        {
            try
            {
                using var probe = new TcpListener(IPAddress.Loopback, candidate);
                probe.Start();
                probe.Stop();
                return candidate;
            }
            catch
            {
                // Port reserved or busy; try next
            }
        }
        return preferred;
    }

    private bool IsBackendHealthySync()
    {
        try
        {
            var resp = HealthHttp.GetAsync($"{BaseUrl}/api/health").GetAwaiter().GetResult();
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void StartIpcListener()
    {
        Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        Program.PipeChannel,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous
                    );
                    await server.WaitForConnectionAsync(_cts.Token);
                    using var reader = new StreamReader(server);
                    string? cmd = await reader.ReadLineAsync(_cts.Token);
                    if (cmd == "SHOW")
                    {
                        _uiSync.Post(_ => OpenStudioWindow(), null);
                    }
                    else if (cmd == "SHOW_WIDGET")
                    {
                        _uiSync.Post(_ => _monitorWidget.ShowWidget(), null);
                    }
                    else if (cmd == "QUIT")
                    {
                        _uiSync.Post(_ => QuitApp(), null);
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(250);
                }
            }
        });
    }

    // TRUE Zero-Footprint Gaming Mode:
    // Closing the window disposes the Form & WebView2 completely so 0 MB of Chromium/GPU stays loaded in-game.
    private void OpenStudioWindow()
    {
        if (_isQuitting) return;
        // Kick off backend start asynchronously without freezing the UI thread; ZeroFrameStudioForm shows
        // an instant OLED splash and auto-navigates the exact millisecond /api/health responds 200 OK.
        _ = Task.Run(() => EnsureBackendStarted());

        if (_studioForm == null || _studioForm.IsDisposed)
        {
            _studioForm = new ZeroFrameStudioForm(
                BaseUrl,
                Path.Combine(_appDataDir, "WebView2"),
                _appDataDir,
                _appIcon,
                () => _monitorWidget.ReloadPreferencesFromDisk(),
                ct => WaitForBackendReadyAsync(15000, ct),
                _controllerLogPath,
                () => _ = Task.Run(() => EnsureBackendStarted()),
                action => _monitorWidget.RunTroubleshootAction(action),
                () => _controllerActiveProcess
            );
            _studioForm.FormClosed += (_, _) =>
            {
                _studioForm = null;
            };
        }
        else
        {
            _studioForm.RetryIfNotLoaded();
        }

        if (!_studioForm.Visible) _studioForm.Show();
        if (_studioForm.WindowState == FormWindowState.Minimized)
        {
            _studioForm.WindowState = FormWindowState.Normal;
        }
        _studioForm.Activate();
    }

    private void OnGlobalHotkeyPressed(int hotkeyId)
    {
        if (hotkeyId == HotkeyMessageWindow.IdF8) _ = TriggerSaveReplayAsync();
        else if (hotkeyId == HotkeyMessageWindow.IdF9) _ = TriggerToggleRecordAsync();
        else if (hotkeyId == HotkeyMessageWindow.IdF10) _ = TriggerBookmarkAsync();
        else if (hotkeyId == HotkeyMessageWindow.IdCycleMode) _ = TriggerCycleCaptureModeAsync();
    }

    private void PlayWarningChimeIfEnabled()
    {
        if (_telemetry.CaptureFeedbackStyle != "off")
        {
            QueueAlertDesktopActions.PlayLocalChimeAsync(false, "warning");
        }
    }

    private string? _lastManualRecCueStyle;
    private long _lastManualRecCueTickMs = -100000;
    private long _lastModeCycleTickMs = -100000;
    private int _modeCycleInFlight;

    private async Task TriggerSaveReplayAsync()
    {
        try
        {
            using var content = new StringContent("{\"reason\":\"hotkey_f8\"}", Encoding.UTF8, "application/json");
            using var resp = await _saveReplayHttp.PostAsync($"{BaseUrl}/api/capture/save-replay", content);
            // On success, the controller emits structured clip_saved feedback honoring user chime/toast toggles.
            // Only emit a direct fallback warning if the request failed!
            if (!resp.IsSuccessStatusCode)
            {
                string errMsg = "OBS Replay Buffer not running — open Capture & Setup.";
                try
                {
                    string body = await resp.Content.ReadAsStringAsync();
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("error", out var errProp)
                            && errProp.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(errProp.GetString()))
                        {
                            errMsg = errProp.GetString()!;
                        }
                    }
                }
                catch
                {
                    // keep fallback message
                }
                PlayWarningChimeIfEnabled();
                ShowBalloon("ZeroFrame", errMsg);
            }
        }
        catch (TaskCanceledException)
        {
            PlayWarningChimeIfEnabled();
            ShowBalloon("ZeroFrame", "Save replay timed out — OBS may still be writing the clip.");
        }
        catch
        {
            PlayWarningChimeIfEnabled();
            ShowBalloon("ZeroFrame", "Could not reach capture controller.");
        }
    }

    private async Task TriggerToggleRecordAsync()
    {
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{BaseUrl}/api/capture/record/toggle", content);
            string body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                string errMsg = "OBS not connected — cannot toggle recording.";
                try
                {
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("error", out var errProp)
                            && errProp.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(errProp.GetString()))
                        {
                            errMsg = errProp.GetString()!;
                        }
                    }
                }
                catch
                {
                    // keep fallback message
                }
                PlayWarningChimeIfEnabled();
                _pendingArmBalloonActive = false;
                ShowBalloon("ZeroFrame", errMsg, ToolTipIcon.Warning);
                return;
            }
            bool recordingActive = false;
            try
            {
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("recordingActive", out var recProp)
                        && (recProp.ValueKind == JsonValueKind.True || recProp.ValueKind == JsonValueKind.False))
                    {
                        recordingActive = recProp.GetBoolean();
                    }
                }
            }
            catch
            {
                // keep default
            }
            string cueStyle = recordingActive ? "rec_start" : "rec_stop";
            _lastManualRecCueStyle = cueStyle;
            _lastManualRecCueTickMs = Environment.TickCount64;
            QueueAlertDesktopActions.PlayCaptureFeedbackAsync(
                cueStyle,
                _telemetry.CaptureFeedbackStyle,
                urgent: false,
                playChimeFlag: true,
                kind: recordingActive ? "recording_started" : "recording_stopped"
            );
            ShowBalloon("ZeroFrame", recordingActive ? "Recording started" : "Recording stopped");
        }
        catch (Exception ex)
        {
            PlayWarningChimeIfEnabled();
            _pendingArmBalloonActive = false;
            ShowBalloon("ZeroFrame", $"Could not reach capture controller: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    private async Task TriggerCycleCaptureModeAsync()
    {
        if (Interlocked.CompareExchange(ref _modeCycleInFlight, 1, 0) != 0) return;
        try
        {
            string? currentMode = null;
            var snap = _telemetry.LatestSnapshot;
            bool recentlyCycled = (Environment.TickCount64 - Interlocked.Read(ref _lastModeCycleTickMs)) < 6000;
            if (!recentlyCycled && snap.ControllerOnline && !string.IsNullOrWhiteSpace(snap.Mode))
            {
                currentMode = snap.Mode;
            }
            else
            {
                try
                {
                    string statusJson = await _http.GetStringAsync($"{BaseUrl}/api/widget-status");
                    using var statusDoc = JsonDocument.Parse(statusJson);
                    if (statusDoc.RootElement.TryGetProperty("backend", out var b)
                        && b.ValueKind == JsonValueKind.Object
                        && b.TryGetProperty("mode", out var m)
                        && m.ValueKind == JsonValueKind.String)
                    {
                        currentMode = m.GetString();
                    }
                }
                catch
                {
                    if (!string.IsNullOrWhiteSpace(snap.Mode))
                    {
                        currentMode = snap.Mode;
                    }
                }
            }

            string normalized = (currentMode ?? "").Trim().ToLowerInvariant();
            string nextMode = normalized switch
            {
                "competitive_replay" => "full_match",
                "full_match" => "session_continuous",
                "session_continuous" => "competitive_replay",
                _ => "competitive_replay",
            };

            string payload = JsonSerializer.Serialize(new { mode = nextMode });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{BaseUrl}/api/capture/mode", content);
            string body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                string errMsg = "Could not switch capture mode.";
                try
                {
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("error", out var errProp)
                            && errProp.ValueKind == JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(errProp.GetString()))
                        {
                            errMsg = errProp.GetString()!;
                        }
                    }
                }
                catch
                {
                    // keep fallback message
                }
                PlayWarningChimeIfEnabled();
                ShowBalloon("ZeroFrame", errMsg, ToolTipIcon.Warning);
                return;
            }

            string confirmedMode = nextMode;
            try
            {
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("mode", out var mProp)
                        && mProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(mProp.GetString()))
                    {
                        confirmedMode = mProp.GetString()!.Trim().ToLowerInvariant();
                    }
                    else if (doc.RootElement.TryGetProperty("backend", out var bProp)
                        && bProp.ValueKind == JsonValueKind.Object
                        && bProp.TryGetProperty("mode", out var bmProp)
                        && bmProp.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(bmProp.GetString()))
                    {
                        confirmedMode = bmProp.GetString()!.Trim().ToLowerInvariant();
                    }
                }
            }
            catch
            {
                // keep nextMode
            }

            Interlocked.Exchange(ref _lastModeCycleTickMs, Environment.TickCount64);
            _telemetry.ForceRefreshSlowPoll();

            var (balloonText, speechText) = confirmedMode switch
            {
                "full_match" => ("Mode: Full Match (Auto)", "Full match mode"),
                "session_continuous" => ("Mode: Continuous", "Continuous mode"),
                _ => ("Mode: F8 Clip", "Clip mode"),
            };
            ShowBalloon("ZeroFrame", balloonText);
            if (_telemetry.CaptureFeedbackStyle == "voice")
            {
                QueueAlertDesktopActions.SpeakAsync(speechText);
            }
        }
        catch (Exception ex)
        {
            PlayWarningChimeIfEnabled();
            ShowBalloon("ZeroFrame", $"Could not reach capture controller: {ex.Message}", ToolTipIcon.Warning);
        }
        finally
        {
            Interlocked.Exchange(ref _modeCycleInFlight, 0);
        }
    }

    private async Task SendMicHypeEventAsync(VocalDspEvent evt)
    {
        try
        {
            // Never emit vocal hype clips when no game is running or while full_match is in idle standby
            var snap = _telemetry?.LatestSnapshot;
            if (snap != null)
            {
                if (string.Equals(snap.Mode, "full_match", StringComparison.OrdinalIgnoreCase) && !snap.RecordingActive)
                    return;
                if (string.IsNullOrEmpty(snap.ActiveProcess) && !snap.RecordingActive)
                    return;
            }

            string payload = JsonSerializer.Serialize(new
            {
                kind = evt.Kind,
                peakDb = Math.Round(evt.PeakDb, 1),
                baselineDb = Math.Round(evt.BaselineDb, 1),
                speechAnchorDb = Math.Round(evt.SpeechAnchorDb, 1),
                deltaDb = Math.Round(evt.DeltaOverSpeechDb, 1),
                durationMs = evt.DurationMs,
                burstCount = evt.BurstCount,
                clipRatio = Math.Round(evt.ClipRatio, 4),
                intermittency = Math.Round(evt.Intermittency, 3),
                voicingRatio = Math.Round(evt.VoicingRatio, 3),
                confidence = Math.Round(evt.Confidence, 2),
                eventStartUtc = evt.EventStartUtc.ToString("O"),
                peakUtc = evt.PeakUtc.ToString("O"),
                source = "winmm_vocal_dsp_v2"
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            var resp = await _http.PostAsync($"{BaseUrl}/api/capture/hype-event", content);
            if (resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync();
                if (body.Contains("\"action\":\"scheduled\""))
                {
                    string tag = evt.Kind == "laugh" ? "Laugh" : evt.Kind == "rage" ? "Rage" : "Hype";
                    ShowBalloon("ZeroFrame", $"{tag} detected (+{evt.DeltaOverSpeechDb:F0} dB) — marking clip.");
                }
            }
        }
        catch
        {
            // ignore transient controller disconnect
        }
    }

    private async Task TriggerBookmarkAsync()
    {
        try
        {
            using var content = new StringContent("{\"label\":\"F10 Bookmark\"}", Encoding.UTF8, "application/json");
            var resp = await _http.PostAsync($"{BaseUrl}/api/capture/bookmark", content);
            // On success, the controller emits structured clip_saved feedback honoring user chime/toast toggles.
            if (!resp.IsSuccessStatusCode)
            {
                PlayWarningChimeIfEnabled();
                ShowBalloon("ZeroFrame", "Bookmark failed — check ZeroFrame controller.");
            }
        }
        catch
        {
            // ignore
        }
    }

    private async Task ExportDiagnosticsZipAsync()
    {
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            var resp = await _http.PostAsync($"{BaseUrl}/api/system/diagnostics/export", content);
            if (resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("zipPath", out var zp) && zp.GetString() is { Length: > 0 } zipPath && File.Exists(zipPath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zipPath}\"") { UseShellExecute = true });
                    ShowBalloon("ZeroFrame Diagnostics Ready", $"Saved redacted ZIP ({Path.GetFileName(zipPath)}). Drop it into Discord for support!");
                    return;
                }
            }
        }
        catch
        {
            // Fall through to native offline fallback ZIP builder
        }

        // Offline fallback: package redacted local logs directly in C# even if controller is down
        try
        {
            string outDir = Path.Combine(_appDataDir, "diagnostics");
            Directory.CreateDirectory(outDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string zipPath = Path.Combine(outDir, $"ZeroFrame-Diagnostics-{stamp}.zip");
            string staging = Path.Combine(Path.GetTempPath(), $"zf_diag_{stamp}");
            Directory.CreateDirectory(staging);

            string userName = Environment.UserName ?? "";
            string Redact(string text)
            {
                if (string.IsNullOrEmpty(text)) return text;
                string r = text;
                if (!string.IsNullOrEmpty(userName))
                {
                    r = r.Replace($@"Users\{userName}", @"Users\<REDACTED>", StringComparison.OrdinalIgnoreCase);
                }
                return r;
            }

            string summary = JsonSerializer.Serialize(new
            {
                generatedAt = DateTime.UtcNow.ToString("O"),
                source = "desktop_offline_fallback",
                appVersion = GetAppVersion(),
                os = Environment.OSVersion.VersionString,
                arch = RuntimeInformation.OSArchitecture.ToString(),
                controllerRunning = _backendProc is { HasExited: false },
                nodeBundled = _nodeExe.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase),
                ffmpegBundled = !string.IsNullOrEmpty(_ffmpegDir)
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(staging, "summary.json"), Redact(summary));

            foreach (var src in new[] { _controllerLogPath, _desktopPrefsPath, Path.Combine(_appDataDir, "widget-prefs.json"), Path.Combine(_perfLogger.LogDirectory, "latest-summary.json") })
            {
                if (File.Exists(src))
                {
                    try
                    {
                        File.WriteAllText(Path.Combine(staging, Path.GetFileName(src)), Redact(File.ReadAllText(src)));
                    }
                    catch { }
                }
            }

            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(staging, zipPath, CompressionLevel.Optimal, false);
            try { Directory.Delete(staging, true); } catch { }

            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zipPath}\"") { UseShellExecute = true });
            ShowBalloon("ZeroFrame Diagnostics Ready", $"Saved redacted ZIP ({Path.GetFileName(zipPath)}). Drop it into Discord!");
        }
        catch (Exception ex)
        {
            ShowBalloon("ZeroFrame", $"Could not export diagnostics: {ex.Message}");
        }
    }

    private async Task ToggleAlertChannelFromTrayAsync(string channel)
    {
        try
        {
            var snap = _telemetry.LatestSnapshot;
            bool nextNtfy = snap.AlertMasterEnabled && snap.NtfyEnabled;
            bool nextDiscord = snap.AlertMasterEnabled && snap.DiscordEnabled;
            if (channel == "ntfy") nextNtfy = !nextNtfy;
            else nextDiscord = !nextDiscord;

            string payload = channel == "ntfy"
                ? $"{{\"ntfyEnabled\":{(nextNtfy ? "true" : "false")}}}"
                : $"{{\"discordEnabled\":{(nextDiscord ? "true" : "false")}}}";
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            await _http.PostAsync($"{BaseUrl}/api/alerts/channels", content);
            ShowBalloon("ZeroFrame Alerts", channel == "ntfy"
                ? $"Phone Push (ntfy) {(nextNtfy ? "ON" : "OFF")} for this session"
                : $"Discord Alerts {(nextDiscord ? "ON" : "OFF")} for this session");
        }
        catch { }
    }

    private async Task OpenClipsFolderAsync()
    {
        try
        {
            string json = await _http.GetStringAsync($"{BaseUrl}/api/settings");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("settings", out var s) &&
                s.TryGetProperty("clipsDir", out var dirProp) &&
                dirProp.GetString() is { Length: > 0 } dir)
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
        catch
        {
            // ignore
        }
    }

    private void HandleQueueAlert(DesktopQueueAlertPayload alert)
    {
        try
        {
            string feedbackStyle = QueueAlertDesktopActions.NormalizeFeedbackStyle(
                alert.FeedbackStyle,
                _telemetry.CaptureFeedbackStyle
            );
            string normalizedStyle = (alert.ChimeStyle ?? "").Trim().ToLowerInvariant();
            string normalizedKind = (alert.Kind ?? "").Trim().ToLowerInvariant();
            bool isRecCue = normalizedStyle is "rec_start" or "rec_stop"
                || normalizedKind is "recording_started" or "recording_stopped";
            string recCueKey = normalizedStyle is "rec_start" or "rec_stop"
                ? normalizedStyle
                : (normalizedKind == "recording_started" ? "rec_start" : "rec_stop");
            bool isTestAlert = alert.Body.StartsWith("Test", StringComparison.OrdinalIgnoreCase);
            bool suppressDuplicateManualRecAudio = isRecCue
                && !isTestAlert
                && string.Equals(_lastManualRecCueStyle, recCueKey, StringComparison.Ordinal)
                && (Environment.TickCount64 - _lastManualRecCueTickMs) < 7000;

            if (!suppressDuplicateManualRecAudio)
            {
                QueueAlertDesktopActions.PlayCaptureFeedbackAsync(
                    alert.ChimeStyle,
                    feedbackStyle,
                    alert.UrgentChime,
                    alert.PlayChime,
                    alert.Kind
                );
            }
            if (alert.AutoFocus && !string.IsNullOrWhiteSpace(alert.ActiveProcess))
            {
                QueueAlertDesktopActions.TryAutoFocusGameWindow(alert.ActiveProcess);
            }
            if (alert.ShowToast)
            {
                ShowBalloon(alert.Title, alert.Body);
            }
        }
        catch
        {
            // never disrupt tray host
        }
    }

    private async Task TriggerRehookCaptureAsync()
    {
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync($"{BaseUrl}/api/capture/rehook", content);
            _telemetry?.ForceRefreshSlowPoll();
            if (resp.IsSuccessStatusCode)
            {
                ShowBalloon("ZeroFrame", "Re-hooking OBS game capture…");
            }
            else
            {
                PlayWarningChimeIfEnabled();
                ShowBalloon("ZeroFrame", "Could not re-hook OBS game capture — open Studio to check OBS.", ToolTipIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            PlayWarningChimeIfEnabled();
            ShowBalloon("ZeroFrame", $"Could not reach capture controller: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    private void HandleNotRecordingWarning(WidgetTelemetrySnapshot snap, string reason)
    {
        if (_isQuitting) return;
        if (string.Equals(reason, "capture_frozen", StringComparison.Ordinal))
        {
            _pendingArmBalloonActive = false;
            _pendingRehookBalloonActive = true;
            _pendingRehookBalloonShownUtc = DateTime.UtcNow;
            ShowBalloon(
                "ZeroFrame — Capture Frozen",
                "OBS game capture froze — click to re-hook",
                ToolTipIcon.Warning,
                timeoutMs: 6000
            );
            return;
        }
        if (!_notRecordingAlertItem.Checked) return;
        _pendingRehookBalloonActive = false;
        string gameName = SupportedGameDetector.GetDisplayName(snap.ActiveProcess, snap.Game);
        string body = reason switch
        {
            "controller_offline" => $"ZeroFrame: {gameName} is running and controller is offline — click to open.",
            "obs_offline" => $"ZeroFrame: {gameName} is running and OBS is offline — click to fix.",
            _ => $"ZeroFrame: {gameName} is running but NOT recording — click to arm."
        };
        _pendingArmBalloonActive = true;
        _pendingArmBalloonShownUtc = DateTime.UtcNow;
        ShowBalloon("ZeroFrame — Not Recording", body, ToolTipIcon.Warning, timeoutMs: 5000);
    }

    private void ShowBalloon(string title, string body, ToolTipIcon icon = ToolTipIcon.None, int timeoutMs = 2500)
    {
        if (icon != ToolTipIcon.Warning)
        {
            _pendingArmBalloonActive = false;
            _pendingRehookBalloonActive = false;
        }
        _trayIcon.BalloonTipIcon = icon;
        _trayIcon.BalloonTipTitle = title;
        _trayIcon.BalloonTipText = body;
        _trayIcon.ShowBalloonTip(timeoutMs);
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch (Exception ex)
        {
            Program.LogCrash("Reading autostart registry value failed", ex);
            return false;
        }
    }

    // Returns false (and shows a friendly message) if the registry write was blocked (policy / AV / permissions).
    private bool SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (key == null) throw new InvalidOperationException("Windows startup registry key is unavailable.");
            if (enable)
            {
                string exe = Environment.ProcessPath ?? Application.ExecutablePath;
                key.SetValue(RunValueName, $"\"{exe}\" --tray");
            }
            else
            {
                key.DeleteValue(RunValueName, false);
            }
            return true;
        }
        catch (Exception ex)
        {
            Program.LogCrash("Toggling autostart registry value failed", ex);
            // Revert the checkbox so the UI reflects reality
            _startupItem.Checked = IsAutoStartEnabled();
            ShowBalloon("ZeroFrame", "Couldn't change the Start-with-Windows setting (blocked by Windows policy or security software). Nothing was changed.");
            return false;
        }
    }

    private void QuitApp()
    {
        if (_isQuitting) return; // re-entrant IPC QUIT / tray Exit
        _isQuitting = true;
        // Every step is isolated: one component failing to dispose (seen: NullReferenceException in a
        // disposer) used to abort the whole quit with a crash dialog and leave ZeroFrame running.
        void Step(string name, Action a)
        {
            try { a(); }
            catch (Exception ex) { Program.LogCrash($"QuitApp step '{name}' failed (continuing shutdown)", ex); }
        }
        Step("cts", () => _cts.Cancel());
        Step("telemetry", () => _telemetry?.Dispose());
        Step("gameBoost", () => _gameBoost?.Dispose());
        Step("perfLogger", () => _perfLogger?.Dispose());
        Step("rtssReader", () => _rtssReader?.Dispose());
        Step("micMonitor", () => _micMonitor?.Dispose());
        Step("hotkeyWindow", () => _hotkeyWindow?.Dispose());
        Step("trayIcon", () =>
        {
            if (_trayIcon == null) return;
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        });

        Step("monitorWidget", () =>
        {
            if (_monitorWidget != null && !_monitorWidget.IsDisposed)
            {
                _monitorWidget.Close();
                _monitorWidget.Dispose();
            }
        });

        Step("studioForm", () =>
        {
            // Close() raises FormClosed, whose handler sets _studioForm = null: dispose via a local copy
            // (this was the NullReferenceException behind the "ZeroFrame hit an unexpected problem" on quit).
            var form = _studioForm;
            if (form != null && !form.IsDisposed)
            {
                form.Close();
                if (!form.IsDisposed) form.Dispose();
            }
            _studioForm = null;
        });

        // Ask controller to stop ZeroFrame-started OBS outputs and checkpoint SQLite WAL cleanly before killing (P2)
        try
        {
            if (_backendProc != null && !_backendProc.HasExited)
            {
                try
                {
                    using var shutdownHttp = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1500) };
                    using var empty = new StringContent("{}", Encoding.UTF8, "application/json");
                    shutdownHttp.PostAsync($"{BaseUrl}/api/system/shutdown", empty).GetAwaiter().GetResult();
                    _backendProc.WaitForExit(2000);
                }
                catch
                {
                    // fall back to forced kill below
                }
                if (!_backendProc.HasExited)
                {
                    _backendProc.Kill(true);
                    _backendProc.WaitForExit(1500);
                }
            }
        }
        catch
        {
            // JobObject guarantees cleanup
        }

        Step("http", () => _http.Dispose());
        Step("saveReplayHttp", () => _saveReplayHttp.Dispose());
        Step("job", () => _job.Dispose());
        Step("appIcon", () => _appIcon?.Dispose());
        ExitThread();
    }

    internal static Icon CreateZeroFrameIcon(int size = 32)
    {
        try
        {
            string icoPath = Path.Combine(AppContext.BaseDirectory, "ZeroFrame.ico");
            if (File.Exists(icoPath))
            {
                return new Icon(icoPath, size, size);
            }
            if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                var assoc = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (assoc != null) return assoc;
            }
        }
        catch
        {
            // Fall through to procedural fallback
        }

        using var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(255, 16, 17, 19));
            g.FillRectangle(bg, 4, 4, 56, 56);
            using var border = new Pen(Color.FromArgb(255, 255, 146, 97), 4f);
            g.DrawRectangle(border, 8, 8, 48, 48);
            using var rec = new SolidBrush(Color.FromArgb(255, 255, 146, 97));
            g.FillEllipse(rec, 22, 22, 20, 20);
        }
        IntPtr hIcon = bmp.GetHicon();
        using var tmp = Icon.FromHandle(hIcon);
        var cloned = (Icon)tmp.Clone();
        NativeMethods.DestroyIcon(hIcon);
        return cloned;
    }
}

internal sealed class ZeroFrameStudioForm : Form
{
    private readonly WebView2 _webView;
    private readonly string _url;
    private readonly string _userDataFolder;
    private readonly string _appDataDir;
    private readonly Action? _onWidgetPrefsUpdated;
    private readonly Func<string, WidgetTroubleshootResult>? _onWidgetTroubleshoot;
    private readonly Func<CancellationToken, Task<bool>>? _waitForBackendReady;
    private readonly string? _controllerLogPath;
    private readonly Action? _onRetryBackend;
    private readonly CancellationTokenSource _formCts = new();
    private readonly Icon _smallIcon;
    private readonly Icon _bigIcon;
    private bool _webViewInitialized;
    private bool _loadedLiveApp;
    private CoreWebView2? _fullScreenCore;
    private FormBorderStyle _preFullScreenBorderStyle = FormBorderStyle.Sizable;
    private FormWindowState _preFullScreenWindowState = FormWindowState.Normal;
    private Rectangle _preFullScreenBounds;
    private bool _isWebViewFullScreen;

    // ---- True Zero-Frame Gaming Mode: auto-hide to tray + suspend WebView2 when a game takes focus ----
    // Polls GetForegroundWindow every 1.5s ONLY while this window is visible (timer stops on Hide → 0 overhead in tray).
    private static readonly HashSet<string> KnownGameProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Overwatch",
        "VALORANT-Win64-Shipping",
        "Discovery",
        "Discovery-e",
        "Discovery-d",
        "Discovery-Win64-Shipping",
        "Marvel-Win64-Shipping",
    };
    private readonly Func<string?>? _getControllerActiveProcess;
    private readonly System.Windows.Forms.Timer _gameFocusTimer = new() { Interval = 1500 };
    private bool _webViewSuspended;
    private bool _suspendInFlight;

    private static bool IsSameOrigin(string candidateUrl, Uri allowedUri)
    {
        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out var parsed)) return false;
        return string.Equals(parsed.Scheme, allowedUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(parsed.Authority, allowedUri.Authority, StringComparison.OrdinalIgnoreCase);
    }

    public ZeroFrameStudioForm(
        string url,
        string userDataFolder,
        string appDataDir,
        Icon icon,
        Action? onWidgetPrefsUpdated = null,
        Func<CancellationToken, Task<bool>>? waitForBackendReady = null,
        string? controllerLogPath = null,
        Action? onRetryBackend = null,
        Func<string, WidgetTroubleshootResult>? onWidgetTroubleshoot = null,
        Func<string?>? getControllerActiveProcess = null)
    {
        _url = url;
        _getControllerActiveProcess = getControllerActiveProcess;
        _userDataFolder = userDataFolder;
        _appDataDir = appDataDir;
        _onWidgetPrefsUpdated = onWidgetPrefsUpdated;
        _onWidgetTroubleshoot = onWidgetTroubleshoot;
        _waitForBackendReady = waitForBackendReady;
        _controllerLogPath = controllerLogPath;
        _onRetryBackend = onRetryBackend;
        _smallIcon = ZeroFrameTrayContext.CreateZeroFrameIcon(16);
        _bigIcon = ZeroFrameTrayContext.CreateZeroFrameIcon(48);

        Text = Program.IsCanary ? "ZeroFrame [CANARY]" : "ZeroFrame";
        Icon = _bigIcon;
        Width = 1260;
        Height = 820;
        MinimumSize = new Size(860, 560);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(0, 0, 0);

        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black };
        Controls.Add(_webView);

        HandleCreated += (_, _) =>
        {
            NativeMethods.SetImmersiveDarkMode(Handle, true);
            // Explicitly push crisp 16x16 + 48x48 icons to Win32 taskbar & titlebar
            NativeMethods.SendMessage(Handle, NativeMethods.WmSetIcon, (IntPtr)NativeMethods.IconSmall, _smallIcon.Handle);
            NativeMethods.SendMessage(Handle, NativeMethods.WmSetIcon, (IntPtr)NativeMethods.IconBig, _bigIcon.Handle);
        };
        FormClosed += (_, _) =>
        {
            if (_fullScreenCore != null)
            {
                try { _fullScreenCore.ContainsFullScreenElementChanged -= OnWebViewFullScreenChanged; } catch { }
                _fullScreenCore = null;
            }
            _gameFocusTimer.Stop();
            _gameFocusTimer.Dispose();
            _formCts.Cancel();
            _formCts.Dispose();
            _smallIcon.Dispose();
            _bigIcon.Dispose();
        };
        Resize += (_, _) =>
        {
            // Minimizing disposes to zero-footprint tray too so it never lingers on taskbar or holds WebView2 GPU RAM
            if (WindowState == FormWindowState.Minimized)
            {
                BeginInvoke(Close);
            }
        };
        _gameFocusTimer.Tick += (_, _) => CheckForegroundGame();
        VisibleChanged += (_, _) =>
        {
            if (IsDisposed) return;
            if (Visible)
            {
                ResumeWebViewIfSuspended();
                _gameFocusTimer.Start();
            }
            else
            {
                // Already in tray: no polling at all.
                _gameFocusTimer.Stop();
            }
        };
        Load += async (_, _) => await InitWebViewAsync();
    }

    private bool IsGameProcess(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        if (KnownGameProcesses.Contains(processName)) return true;
        string? reported = _getControllerActiveProcess?.Invoke();
        if (string.IsNullOrWhiteSpace(reported)) return false;
        string reportedStem = Path.GetFileNameWithoutExtension(reported.Trim());
        return string.Equals(reportedStem, processName, StringComparison.OrdinalIgnoreCase);
    }

    private void CheckForegroundGame()
    {
        if (IsDisposed || !Visible || _suspendInFlight) return;
        try
        {
            IntPtr hwnd = NativeMethods.GetForegroundWindow();
            if (hwnd == IntPtr.Zero || hwnd == Handle) return;
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return;
            string name;
            using (var proc = Process.GetProcessById((int)pid))
            {
                name = proc.ProcessName;
            }
            if (IsGameProcess(name))
            {
                _ = HideToTrayAndSuspendAsync();
            }
        }
        catch
        {
            // Foreground process exited / access denied: ignore this tick.
        }
    }

    /// <summary>
    /// Hides Studio to the tray (tray icon + hotkeys keep running) and suspends WebView2 so Chromium
    /// releases GPU compositing and throttles JS timers while the game has focus.
    /// </summary>
    private async Task HideToTrayAndSuspendAsync()
    {
        if (IsDisposed || _suspendInFlight) return;
        _suspendInFlight = true;
        bool closeForm = false;
        try
        {
            _gameFocusTimer.Stop();
            Hide();
            // TrySuspendAsync requires the controller to be invisible; hide the control explicitly.
            _webView.Visible = false;
            var core = _webView.CoreWebView2;
            if (core != null && !core.IsSuspended)
            {
                _webViewSuspended = await core.TrySuspendAsync();
                if (!_webViewSuspended) closeForm = true;
            }
        }
        catch
        {
            // Strict quiet mode: suspension failed while a game is focused -> fully close Studio.
            closeForm = true;
        }
        finally
        {
            _suspendInFlight = false;
            if (closeForm && !IsDisposed && !Visible)
            {
                // Closing disposes WebView2 (tray, hotkeys and controller live outside this form).
                try { Close(); } catch { }
            }
            // The user may have restored the window while TrySuspendAsync was pending.
            else if (!IsDisposed && Visible) ResumeWebViewIfSuspended();
        }
    }

    private void ResumeWebViewIfSuspended()
    {
        if (IsDisposed) return;
        try
        {
            if (!_webView.Visible) _webView.Visible = true;
            var core = _webView.CoreWebView2;
            if (core != null && (_webViewSuspended || core.IsSuspended))
            {
                core.Resume();
            }
        }
        catch
        {
            // Ignore: navigation/visibility also resumes WebView2 implicitly.
        }
        finally
        {
            _webViewSuspended = false;
        }
    }

    public void RetryIfNotLoaded()
    {
        if (_webViewInitialized && !_loadedLiveApp && !IsDisposed)
        {
            _ = WaitAndNavigateAsync();
        }
    }

    private string ReadRecentLogTail(int maxLines = 8)
    {
        try
        {
            if (string.IsNullOrEmpty(_controllerLogPath) || !File.Exists(_controllerLogPath))
                return "(No controller.log entries written yet)";
            var lines = File.ReadLines(_controllerLogPath).Reverse().Take(maxLines).Reverse().ToArray();
            return lines.Length > 0 ? string.Join("\n", lines) : "(controller.log is empty)";
        }
        catch
        {
            return "(Unable to read controller.log)";
        }
    }

    private string BuildSplashHtml(bool failed)
    {
        string safeLog = WebUtility.HtmlEncode(_controllerLogPath ?? "%LOCALAPPDATA%\\ZeroFrame\\logs\\controller.log");
        if (!failed)
        {
            return """
                <!doctype html>
                <html><body style="margin:0;height:100vh;background:#000;color:#e6e8ec;font-family:'Segoe UI',sans-serif;display:flex;align-items:center;justify-content:center;flex-direction:column;gap:12px;">
                  <div style="width:28px;height:28px;border:3px solid rgba(255,146,97,0.22);border-top-color:#ff9261;border-radius:50%;animation:s 0.8s linear infinite;"></div>
                  <div style="font-size:15px;font-weight:600;letter-spacing:0.3px;">Starting ZeroFrame…</div>
                  <div style="font-size:12px;color:#8a9099;">Launching local capture controller</div>
                  <style>@keyframes s{to{transform:rotate(360deg)}}</style>
                </body></html>
                """;
        }
        string safeTail = WebUtility.HtmlEncode(ReadRecentLogTail(8));
        return $$"""
            <!doctype html>
            <html><body style="margin:0;height:100vh;background:#000;color:#e6e8ec;font-family:'Segoe UI',sans-serif;display:flex;align-items:center;justify-content:center;flex-direction:column;gap:12px;padding:24px;text-align:center;">
              <div style="font-size:16px;font-weight:700;color:#ff9261;">ZeroFrame Controller Didn't Respond Yet</div>
              <div style="font-size:12.5px;color:#9aa1ab;max-width:520px;line-height:1.5;">
                First launch can take a few extra seconds while Windows Defender scans the local server.<br/>
                Log path: <code style="color:#d6dbe2;">{{safeLog}}</code>
              </div>
              <pre style="margin:4px 0;padding:10px 12px;max-width:640px;width:100%;max-height:150px;overflow:auto;text-align:left;background:#0c0e12;border:1px solid rgba(255,255,255,0.12);border-radius:8px;color:#b8c0cc;font-size:11px;line-height:1.45;white-space:pre-wrap;word-break:break-all;">{{safeTail}}</pre>
              <div style="display:flex;gap:10px;margin-top:4px;">
                <button onclick="window.chrome.webview.postMessage({type:'splashRetry'})" style="padding:8px 18px;border-radius:8px;border:none;background:#ff9261;color:#0b0c0e;font-weight:700;cursor:pointer;font-size:13px;">
                  Retry Connection
                </button>
                <button onclick="window.chrome.webview.postMessage({type:'openLogFolder'})" style="padding:8px 14px;border-radius:8px;border:1px solid rgba(255,255,255,0.2);background:#14171c;color:#e6e8ec;font-weight:600;cursor:pointer;font-size:13px;">
                  Open Log Folder
                </button>
              </div>
            </body></html>
            """;
    }

    private async Task WaitAndNavigateAsync()
    {
        if (IsDisposed || _webView.CoreWebView2 == null) return;
        _webView.CoreWebView2.NavigateToString(BuildSplashHtml(failed: false));

        bool ready = true;
        if (_waitForBackendReady != null)
        {
            ready = await _waitForBackendReady(_formCts.Token);
        }

        if (IsDisposed || _formCts.IsCancellationRequested || _webView.CoreWebView2 == null) return;
        if (ready)
        {
            _loadedLiveApp = true;
            _webView.CoreWebView2.Navigate(_url);
        }
        else
        {
            _webView.CoreWebView2.NavigateToString(BuildSplashHtml(failed: true));
        }
    }

    private async Task InitWebViewAsync()
    {
        try
        {
            string? runtimeVer = null;
            try { runtimeVer = CoreWebView2Environment.GetAvailableBrowserVersionString(); } catch { }
            if (string.IsNullOrWhiteSpace(runtimeVer))
            {
                throw new WebView2RuntimeNotFoundException();
            }

            Directory.CreateDirectory(_userDataFolder);
            var env = await CoreWebView2Environment.CreateAsync(null, _userDataFolder);
            await _webView.EnsureCoreWebView2Async(env);
            _webViewInitialized = true;

            _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;

            _fullScreenCore = _webView.CoreWebView2;
            _fullScreenCore.ContainsFullScreenElementChanged += OnWebViewFullScreenChanged;

            var allowedUri = new Uri(_url);
            _webView.CoreWebView2.NavigationStarting += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Uri) &&
                    !IsSameOrigin(e.Uri, allowedUri) &&
                    !e.Uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase) &&
                    !e.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                }
            };
            _webView.CoreWebView2.WebMessageReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Source) &&
                    IsSameOrigin(e.Source, allowedUri))
                {
                    HandleWebMessage(e.WebMessageAsJson);
                }
                else if (string.IsNullOrEmpty(e.Source) ||
                    e.Source.Equals("about:blank", StringComparison.OrdinalIgnoreCase) ||
                    e.Source.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase))
                {
                    HandleSplashWebMessage(e.WebMessageAsJson);
                }
            };

            await WaitAndNavigateAsync();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            var choice = MessageBox.Show(
                "Microsoft Edge WebView2 Runtime is required for the built-in ZeroFrame Studio window.\n\n" +
                "Click YES to open ZeroFrame Studio in your regular browser right now (works immediately!), or NO to open Microsoft's official WebView2 download page.",
                "ZeroFrame — WebView2 Runtime Needed",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Information
            );
            if (choice == DialogResult.Yes)
            {
                Process.Start(new ProcessStartInfo(_url) { UseShellExecute = true });
            }
            else if (choice == DialogResult.No)
            {
                Process.Start(new ProcessStartInfo("https://go.microsoft.com/fwlink/p/?LinkId=2124703") { UseShellExecute = true });
            }
            BeginInvoke(Close);
        }
        catch (Exception ex)
        {
            Program.LogCrash("WebView2 initialization failed", ex);
            try
            {
                var choice = MessageBox.Show(
                    "ZeroFrame Studio could not start its built-in browser (WebView2).\n\n" +
                    "Click YES to open ZeroFrame Studio in your regular browser instead, or NO to close this window. " +
                    "ZeroFrame keeps running in the tray either way.\n\nDetails were saved to:\n" + Program.CrashLogPath,
                    "ZeroFrame — Studio Window Problem",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning
                );
                if (choice == DialogResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(_url) { UseShellExecute = true });
                }
                if (!IsDisposed) BeginInvoke(Close);
            }
            catch
            {
                // never let the fallback prompt itself crash the host
            }
        }
    }

    private void OnWebViewFullScreenChanged(object? sender, object e)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => OnWebViewFullScreenChanged(sender, e)); } catch { }
            return;
        }
        var core = _webView.CoreWebView2;
        if (IsDisposed || core == null) return;
        ApplyWebViewFullScreen(core.ContainsFullScreenElement);
    }

    private void ApplyWebViewFullScreen(bool enterFullScreen)
    {
        if (enterFullScreen)
        {
            if (!_isWebViewFullScreen)
            {
                _preFullScreenBorderStyle = FormBorderStyle;
                _preFullScreenWindowState = WindowState;
                _preFullScreenBounds = Bounds;
            }

            FormBorderStyle = FormBorderStyle.None;
            if (WindowState == FormWindowState.Maximized)
            {
                // Standard WinForms quirk: cycle Normal -> Maximized after removing the border so it covers the taskbar cleanly.
                WindowState = FormWindowState.Normal;
            }
            WindowState = FormWindowState.Maximized;
            _isWebViewFullScreen = true;
        }
        else if (_isWebViewFullScreen)
        {
            _isWebViewFullScreen = false;
            FormBorderStyle = _preFullScreenBorderStyle;
            if (_preFullScreenWindowState == FormWindowState.Normal)
            {
                WindowState = FormWindowState.Normal;
                if (!_preFullScreenBounds.IsEmpty)
                {
                    Bounds = _preFullScreenBounds;
                }
            }
            else if (_preFullScreenWindowState == FormWindowState.Maximized && WindowState == FormWindowState.Maximized)
            {
                WindowState = FormWindowState.Normal;
                WindowState = FormWindowState.Maximized;
            }
            else
            {
                WindowState = _preFullScreenWindowState;
            }
        }
    }

    private void HandleSplashWebMessage(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            string? type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "splashRetry")
            {
                _onRetryBackend?.Invoke();
                BeginInvoke(() => _ = WaitAndNavigateAsync());
            }
            else if (type == "openLogFolder" && !string.IsNullOrEmpty(_controllerLogPath))
            {
                string? dir = Path.GetDirectoryName(_controllerLogPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
                }
            }
        }
        catch
        {
            // ignore malformed splash messages
        }
    }

    private void HandleWebMessage(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

            if (type == "minimizeToTray")
            {
                BeginInvoke(Close);
            }
            else if (type == "widgetPrefsUpdated")
            {
                _onWidgetPrefsUpdated?.Invoke();
            }
            else if (type == "copyFileToClipboard" && root.TryGetProperty("path", out var p1) && p1.GetString() is { Length: > 0 } filePath)
            {
                if (File.Exists(filePath))
                {
                    var list = new StringCollection { filePath };
                    Clipboard.SetFileDropList(list);
                }
            }
            else if (type == "revealInExplorer" && root.TryGetProperty("path", out var p2) && p2.GetString() is { Length: > 0 } target)
            {
                if (File.Exists(target))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
                }
                else if (Directory.Exists(target))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true });
                }
            }
            else if (type == "openExternalUrl" && root.TryGetProperty("url", out var uProp) && uProp.GetString() is { Length: > 0 } extUrl)
            {
                var localUri = new Uri(_url);
                bool allowed =
                    IsSameOrigin(extUrl, localUri) ||
                    extUrl.StartsWith("https://obsproject.com/", StringComparison.OrdinalIgnoreCase) ||
                    extUrl.StartsWith("https://www.guru3d.com/", StringComparison.OrdinalIgnoreCase) ||
                    extUrl.StartsWith("https://www.msi.com/", StringComparison.OrdinalIgnoreCase) ||
                    extUrl.StartsWith("https://github.com/ghostarun/zeroframe-releases", StringComparison.OrdinalIgnoreCase) ||
                    extUrl.StartsWith("https://ntfy.sh/", StringComparison.OrdinalIgnoreCase) ||
                    extUrl.StartsWith("https://play.google.com/store/apps/details?id=io.heckel.ntfy", StringComparison.OrdinalIgnoreCase) ||
                    extUrl.StartsWith("https://apps.apple.com/app/ntfy/", StringComparison.OrdinalIgnoreCase) ||
                    extUrl.StartsWith("https://support.discord.com/hc/en-us/articles/", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extUrl, "ms-settings:gaming-gamemode", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extUrl, "ms-settings:display-advancedgraphics", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extUrl, "ms-settings:sound", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extUrl, "ms-settings:powersleep", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extUrl, "ms-settings:startupapps", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extUrl, "ms-settings:display", StringComparison.OrdinalIgnoreCase);
                if (allowed)
                {
                    Process.Start(new ProcessStartInfo(extUrl) { UseShellExecute = true });
                }
            }
            else if (type == "widgetTroubleshoot" && root.TryGetProperty("action", out var actProp) && actProp.GetString() is { Length: > 0 } wAct)
            {
                var result = _onWidgetTroubleshoot?.Invoke(wAct);
                if (result != null)
                {
                    string resp = JsonSerializer.Serialize(new
                    {
                        type = "widgetTroubleshootResult",
                        action = result.Action,
                        ok = result.Ok,
                        screen = result.Screen,
                        monitors = result.Monitors,
                        message = result.Message,
                        prefsChanged = result.PrefsChanged
                    });
                    _webView.CoreWebView2?.PostWebMessageAsJson(resp);
                }
            }
            else if (type == "launchInstaller" && root.TryGetProperty("path", out var instProp) && instProp.GetString() is { Length: > 0 } instPath)
            {
                string expectedDir = Path.GetFullPath(Path.Combine(
                    _appDataDir,
                    "updates"
                )).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string fullInst = Path.GetFullPath(instPath);
                string? expectedSha = root.TryGetProperty("sha256", out var shaProp) ? shaProp.GetString()?.Trim().ToLowerInvariant() : null;
                if (File.Exists(fullInst) &&
                    fullInst.StartsWith(expectedDir, StringComparison.OrdinalIgnoreCase) &&
                    fullInst.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(expectedSha) &&
                    expectedSha.Length == 64)
                {
                    // Re-verify SHA-256 on disk right before launching (B8)
                    using var fs = File.OpenRead(fullInst);
                    string actualSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
                    if (string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        Process.Start(new ProcessStartInfo(fullInst) { UseShellExecute = true });
                    }
                }
            }
            else if (type == "pickVideoFile")
            {
                using var dlg = new OpenFileDialog
                {
                    Title = "Import Video Clip",
                    Filter = "Video Files (*.mkv;*.mp4;*.mov;*.webm)|*.mkv;*.mp4;*.mov;*.webm|All Files (*.*)|*.*"
                };
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    string resp = JsonSerializer.Serialize(new { type = "videoFilePicked", path = dlg.FileName });
                    _webView.CoreWebView2?.PostWebMessageAsJson(resp);
                }
            }
            else if (type == "pickFolder")
            {
                using var dlg = new FolderBrowserDialog
                {
                    Description = "Choose ZeroFrame Clips Folder",
                    UseDescriptionForTitle = true
                };
                if (root.TryGetProperty("currentPath", out var cp) && cp.GetString() is { Length: > 0 } cur && Directory.Exists(cur))
                {
                    dlg.InitialDirectory = cur;
                }
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    string resp = JsonSerializer.Serialize(new { type = "folderPicked", path = dlg.SelectedPath });
                    _webView.CoreWebView2?.PostWebMessageAsJson(resp);
                }
            }
        }
        catch
        {
            // ignore malformed messages
        }
    }
}

internal sealed record VocalDspEvent(
    string Kind,
    double PeakDb,
    double BaselineDb,
    double SpeechAnchorDb,
    double DeltaOverSpeechDb,
    int DurationMs,
    int BurstCount,
    double ClipRatio,
    double Intermittency,
    double VoicingRatio,
    double Confidence,
    DateTime EventStartUtc,
    DateTime PeakUtc
);

internal sealed class BiquadDsp
{
    private double _x1, _x2, _y1, _y2;
    private readonly double _b0, _b1, _b2, _a1, _a2;

    public BiquadDsp(bool highpass, double cutoffHz, int sampleRate, double q = 0.7071067811865476)
    {
        double w0 = 2.0 * Math.PI * Math.Clamp(cutoffHz, 20.0, sampleRate * 0.45) / sampleRate;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        double a0 = 1.0 + alpha;
        if (highpass)
        {
            _b0 = (1.0 + cosW0) / 2.0 / a0;
            _b1 = -(1.0 + cosW0) / a0;
            _b2 = (1.0 + cosW0) / 2.0 / a0;
        }
        else
        {
            _b0 = (1.0 - cosW0) / 2.0 / a0;
            _b1 = (1.0 - cosW0) / a0;
            _b2 = (1.0 - cosW0) / 2.0 / a0;
        }
        _a1 = (-2.0 * cosW0) / a0;
        _a2 = (1.0 - alpha) / a0;
    }

    public double Process(double x)
    {
        double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        _x2 = _x1;
        _x1 = x;
        _y2 = _y1;
        _y1 = y;
        return y;
    }

    public void Reset()
    {
        _x1 = _x2 = _y1 = _y2 = 0;
    }
}

/// <summary>
/// Pure, deterministic scalar C# Engine A DSP core (zero native handle coupling, unit-testable via recorded PCM).
/// Uses a 180-3800 Hz vocal bandpass, 40ms pitch/voicing window (20ms hop), active speech-level anchor
/// (fixing talk-as-laugh on gated mics), voicing-intermittency laugh scoring, and exact eventStartUtc timestamps.
/// </summary>
internal sealed class VocalDspCore
{
    public const int SampleRate = 16000;
    public const int HopMs = 20;
    public const int HopSamples = SampleRate * HopMs / 1000; // 320
    public const int PitchWinSamples = HopSamples * 2;        // 640 (40ms -> >=3.4 periods @ 85Hz)

    private readonly struct SubFrame
    {
        public double RmsDb { get; init; }
        public double RawPeakDb { get; init; }
        public double RawClipRatio { get; init; }
        public double Zcr { get; init; }
        public bool Voiced { get; init; }
        public DateTime Utc { get; init; }
    }

    private readonly BiquadDsp _hpf = new(true, 95.0, SampleRate);
    private readonly BiquadDsp _lpf = new(false, 3800.0, SampleRate);
    private readonly double[] _prevHopFiltered = new double[HopSamples];
    private readonly double[] _pitchBuf = new double[PitchWinSamples];
    private readonly double[] _noiseRing = new double[500];
    private readonly double[] _speechRing = new double[600];
    private readonly List<SubFrame> _eventFrames = new(90);

    private int _noiseIdx, _noiseCount;
    private int _speechIdx, _speechCount;
    private int _quietBridgeFrames;
    private DateTime _lastFiredUtc = DateTime.MinValue;

    public void Reset()
    {
        _hpf.Reset();
        _lpf.Reset();
        Array.Clear(_prevHopFiltered);
        Array.Clear(_pitchBuf);
        Array.Clear(_noiseRing);
        Array.Clear(_speechRing);
        _eventFrames.Clear();
        _noiseIdx = _noiseCount = 0;
        _speechIdx = _speechCount = 0;
        _quietBridgeFrames = 0;
        _lastFiredUtc = DateTime.MinValue;
    }

    public VocalDspEvent? FeedHop(ReadOnlySpan<short> hopPcm, DateTime frameUtc)
    {
        if (hopPcm.Length < HopSamples) return null;

        double sumSq = 0;
        int rawMaxAbs = 0;
        int rawClipped = 0;
        int zc = 0;
        int prevSign = 0;

        // Shift previous 20ms hop into first half of 40ms pitch window
        Array.Copy(_prevHopFiltered, 0, _pitchBuf, 0, HopSamples);

        for (int i = 0; i < HopSamples; i++)
        {
            short raw = hopPcm[i];
            int absRaw = raw < 0 ? -raw : raw;
            if (absRaw > rawMaxAbs) rawMaxAbs = absRaw;
            if (absRaw >= 30500) rawClipped++;

            double norm = raw / 32768.0;
            double v = _lpf.Process(_hpf.Process(norm));
            _prevHopFiltered[i] = v;
            _pitchBuf[HopSamples + i] = v;

            sumSq += v * v;
            int sign = v >= 0 ? 1 : -1;
            if (i > 0 && sign != prevSign && Math.Abs(v) > 0.008) zc++;
            prevSign = sign;
        }

        double rms = Math.Sqrt(sumSq / HopSamples);
        double rawPeak = rawMaxAbs / 32768.0;
        double rmsDb = rms > 1e-6 ? 20.0 * Math.Log10(rms) : -96.0;
        double rawPeakDb = rawPeak > 1e-6 ? 20.0 * Math.Log10(rawPeak) : -96.0;
        double voicing = rmsDb > -44.0 ? ComputeVoicing40Ms(_pitchBuf) : 0.0;

        var sf = new SubFrame
        {
            RmsDb = rmsDb,
            RawPeakDb = rawPeakDb,
            RawClipRatio = (double)rawClipped / HopSamples,
            Zcr = (double)zc / HopSamples,
            Voiced = voicing >= 0.34,
            Utc = frameUtc
        };

        double noiseFloor = ComputePercentile(_noiseRing, _noiseCount, 0.25, -64.0, -32.0);
        double speechAnchor = _speechCount >= 25
            ? ComputePercentile(_speechRing, _speechCount, 0.55, -32.0, -14.0)
            : -24.0;

        double entryDb = Math.Max(-26.0, speechAnchor + 3.5);
        bool elevated = rmsDb >= entryDb;

        if (elevated)
        {
            _eventFrames.Add(sf);
            _quietBridgeFrames = 0;
            if (_eventFrames.Count >= 85)
            {
                return EvaluateSegment(noiseFloor, speechAnchor);
            }
        }
        else if (_eventFrames.Count > 0)
        {
            _quietBridgeFrames++;
            _eventFrames.Add(sf);
            if (_quietBridgeFrames > 13)
            {
                int trimEnd = Math.Max(0, _eventFrames.Count - _quietBridgeFrames);
                if (trimEnd < _eventFrames.Count)
                {
                    _eventFrames.RemoveRange(trimEnd, _eventFrames.Count - trimEnd);
                }
                return EvaluateSegment(noiseFloor, speechAnchor);
            }
        }
        else
        {
            if (rmsDb > -80.0)
            {
                _noiseRing[_noiseIdx] = rmsDb;
                _noiseIdx = (_noiseIdx + 1) % _noiseRing.Length;
                if (_noiseCount < _noiseRing.Length) _noiseCount++;
            }
            if (rmsDb >= -34.0 && sf.Voiced)
            {
                _speechRing[_speechIdx] = rmsDb;
                _speechIdx = (_speechIdx + 1) % _speechRing.Length;
                if (_speechCount < _speechRing.Length) _speechCount++;
            }
        }

        return null;
    }

    private VocalDspEvent? EvaluateSegment(double noiseFloor, double speechAnchor)
    {
        int count = _eventFrames.Count;
        int durMs = count * HopMs;
        if (durMs < 200 || count == 0)
        {
            _eventFrames.Clear();
            _quietBridgeFrames = 0;
            return null;
        }

        DateTime eventStartUtc = _eventFrames[0].Utc;
        DateTime peakUtc = eventStartUtc;

        double maxPeakDb = -96;
        double maxRmsDb = -96;
        double sumRmsDb = 0;
        double sumClip = 0;
        double maxClip = 0;
        double sumZcr = 0;
        int voicedFrames = 0;
        int voicedTransitions = 0;
        int sustainedHighFrames = 0;

        for (int i = 0; i < count; i++)
        {
            var f = _eventFrames[i];
            if (f.RawPeakDb > maxPeakDb) maxPeakDb = f.RawPeakDb;
            if (f.RmsDb > maxRmsDb)
            {
                maxRmsDb = f.RmsDb;
                peakUtc = f.Utc;
            }
            sumRmsDb += f.RmsDb;
            sumClip += f.RawClipRatio;
            if (f.RawClipRatio > maxClip) maxClip = f.RawClipRatio;
            sumZcr += f.Zcr;
            if (f.Voiced) voicedFrames++;
            if (i > 0 && f.Voiced != _eventFrames[i - 1].Voiced) voicedTransitions++;
            if (f.RmsDb >= speechAnchor + 7.0) sustainedHighFrames++;
        }

        double avgRmsDb = sumRmsDb / count;
        double avgClip = sumClip / count;
        double avgZcr = sumZcr / count;
        double deltaOverSpeech = maxRmsDb - speechAnchor;
        double avgDeltaOverSpeech = avgRmsDb - speechAnchor;
        int sustainedHighMs = sustainedHighFrames * HopMs;
        double voicingRatio = (double)voicedFrames / count;
        double intermittency = count > 2 ? (double)voicedTransitions / (count - 1) : 0.0;

        var peakIdx = new List<int>(12);
        double burstFloor = speechAnchor + 2.0;
        for (int i = 1; i < count - 1; i++)
        {
            double prev = _eventFrames[i - 1].RmsDb;
            double cur = _eventFrames[i].RmsDb;
            double next = _eventFrames[i + 1].RmsDb;
            if (cur >= prev && cur > next && cur >= burstFloor)
            {
                if (peakIdx.Count == 0) peakIdx.Add(i);
                else
                {
                    int last = peakIdx[^1];
                    int gapMs = (i - last) * HopMs;
                    if (gapMs >= 80)
                    {
                        double trough = cur;
                        for (int k = last; k <= i; k++)
                        {
                            if (_eventFrames[k].RmsDb < trough) trough = _eventFrames[k].RmsDb;
                        }
                        if (Math.Min(_eventFrames[last].RmsDb, cur) - trough >= 4.8) peakIdx.Add(i);
                        else if (cur > _eventFrames[last].RmsDb) peakIdx[^1] = i;
                    }
                    else if (cur > _eventFrames[last].RmsDb) peakIdx[^1] = i;
                }
            }
        }

        int rhythmicGaps = 0;
        for (int i = 1; i < peakIdx.Count; i++)
        {
            int gapMs = (peakIdx[i] - peakIdx[i - 1]) * HopMs;
            if (gapMs >= 80 && gapMs <= 320) rhythmicGaps++;
        }

        int burstCount = peakIdx.Count;
        _eventFrames.Clear();
        _quietBridgeFrames = 0;

        // 2.5s anti-bounce only (controller handles Replay Buffer cooldown; Full Match drops all distinct moments)
        if ((eventStartUtc - _lastFiredUtc).TotalSeconds < 2.5) return null;
        if (voicingRatio < 0.08 && avgClip < 0.04 && sustainedHighMs < 240) return null;

        bool isClippedRage = (avgClip >= 0.025 || maxClip >= 0.09) && maxPeakDb >= -8.5 && deltaOverSpeech >= 6.5 && sustainedHighMs >= 240;
        bool isSustainedRage = sustainedHighMs >= 440 && avgDeltaOverSpeech >= 6.5 && deltaOverSpeech >= 8.5 && avgZcr >= 0.13 && intermittency < 0.22 && rhythmicGaps < 2;
        bool isLaugh = burstCount >= 4 && rhythmicGaps >= 3 && durMs >= 500 && deltaOverSpeech >= 4.0 && maxPeakDb >= -18.0 && avgClip < 0.035 && intermittency >= 0.11;
        bool isHype = deltaOverSpeech >= 8.0 && maxPeakDb >= -14.0 && sustainedHighMs >= 200 && voicingRatio >= 0.22;

        if (!isClippedRage && !isSustainedRage && !isLaugh && !isHype) return null;

        string kind;
        double confidence;
        if (isClippedRage || isSustainedRage)
        {
            kind = "rage";
            confidence = Math.Clamp(0.62 + Math.Min(0.18, avgClip * 2.4) + Math.Min(0.14, Math.Max(0, deltaOverSpeech - 7.0) / 18.0), 0.58, 0.94);
        }
        else if (isLaugh)
        {
            kind = "laugh";
            confidence = Math.Clamp(0.60 + Math.Min(0.18, (burstCount - 3) * 0.045) + Math.Min(0.12, intermittency * 0.35), 0.58, 0.92);
        }
        else
        {
            kind = "hype";
            confidence = Math.Clamp(0.58 + Math.Min(0.26, Math.Max(0, deltaOverSpeech - 7.0) / 16.0), 0.56, 0.92);
        }

        _lastFiredUtc = eventStartUtc;
        return new VocalDspEvent(
            kind,
            maxPeakDb,
            noiseFloor,
            speechAnchor,
            deltaOverSpeech,
            durMs,
            burstCount,
            avgClip,
            intermittency,
            voicingRatio,
            confidence,
            eventStartUtc,
            peakUtc
        );
    }

    private static double ComputeVoicing40Ms(double[] buf)
    {
        const int minLag = 35;  // ~457 Hz @ 16kHz
        const int maxLag = 188; // ~85 Hz @ 16kHz
        double e0 = 0;
        for (int i = 0; i < buf.Length; i++) e0 += buf[i] * buf[i];
        if (e0 < 1e-7) return 0;

        double best = 0;
        for (int lag = minLag; lag <= maxLag; lag += 2)
        {
            double dot = 0, eA = 0, eB = 0;
            int n = buf.Length - lag;
            for (int i = 0; i < n; i++)
            {
                double a = buf[i];
                double b = buf[i + lag];
                dot += a * b;
                eA += a * a;
                eB += b * b;
            }
            double denom = Math.Sqrt(eA * eB);
            if (denom > 1e-9)
            {
                double r = dot / denom;
                if (r > best) best = r;
            }
        }
        return Math.Clamp(best, 0, 1);
    }

    private static double ComputePercentile(double[] ring, int count, double p, double minVal, double maxVal)
    {
        if (count == 0) return minVal;
        double[] copy = new double[count];
        Array.Copy(ring, 0, copy, 0, count);
        Array.Sort(copy);
        int idx = Math.Clamp((int)Math.Floor(count * p), 0, count - 1);
        return Math.Clamp(copy[idx], minVal, maxVal);
    }
}

internal sealed class MicHypeMonitor : IDisposable
{
    private const int SampleRate = VocalDspCore.SampleRate;
    private const int ChunkMs = 100;
    private const int SamplesPerChunk = SampleRate * ChunkMs / 1000;
    private const int BufferCount = 3;
    private const uint CallbackEvent = 0x00050000;
    private const uint WhdrDone = 0x00000001;

    private readonly Action<VocalDspEvent> _onVocalEvent;
    private readonly VocalDspCore _dsp = new();
    private readonly object _deviceLock = new();
    private volatile bool _enabled = false;
    private volatile bool _gameActive = false;
    private volatile bool _running = false;
    private volatile bool _disposed;
    private DateTime _lastBufferUtc = DateTime.UtcNow;

    private IntPtr _hWaveIn = IntPtr.Zero;
    private AutoResetEvent? _waveEvent;
    private Thread? _workerThread;
    private readonly List<(GCHandle HeaderHandle, GCHandle DataHandle)> _buffers = new();

    public MicHypeMonitor(Action<VocalDspEvent> onVocalEvent)
    {
        _onVocalEvent = onVocalEvent;
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        SyncDeviceState();
    }

    public void SetGameActive(bool gameActive)
    {
        _gameActive = gameActive;
        SyncDeviceState();
    }

    private void SyncDeviceState()
    {
        if (_disposed) return;
        bool shouldRun = _enabled && _gameActive;
        if (shouldRun && !_running) Start();
        else if (!shouldRun && _running) Stop();
    }

    public void Start()
    {
        lock (_deviceLock)
        {
            if (_disposed || _running || _hWaveIn != IntPtr.Zero) return;
            try
            {
                _dsp.Reset();
                _lastBufferUtc = DateTime.UtcNow;

                var fmt = new NativeMethods.WAVEFORMATEX
                {
                    wFormatTag = 1,
                    nChannels = 1,
                    nSamplesPerSec = SampleRate,
                    wBitsPerSample = 16,
                    nBlockAlign = 2,
                    nAvgBytesPerSec = SampleRate * 2,
                    cbSize = 0
                };

                _waveEvent = new AutoResetEvent(false);
                IntPtr eventHandle = _waveEvent.SafeWaitHandle.DangerousGetHandle();
                uint res = NativeMethods.waveInOpenEvent(out _hWaveIn, uint.MaxValue, ref fmt, eventHandle, IntPtr.Zero, CallbackEvent);
                if (res != 0 || _hWaveIn == IntPtr.Zero)
                {
                    _waveEvent.Dispose();
                    _waveEvent = null;
                    return;
                }

                int headerSize = Marshal.SizeOf<NativeMethods.WAVEHDR>();
                for (int i = 0; i < BufferCount; i++)
                {
                    byte[] pcm = new byte[SamplesPerChunk * 2];
                    var dataHandle = GCHandle.Alloc(pcm, GCHandleType.Pinned);
                    var hdr = new NativeMethods.WAVEHDR
                    {
                        lpData = dataHandle.AddrOfPinnedObject(),
                        dwBufferLength = (uint)pcm.Length
                    };
                    var hdrHandle = GCHandle.Alloc(hdr, GCHandleType.Pinned);
                    NativeMethods.waveInPrepareHeader(_hWaveIn, hdrHandle.AddrOfPinnedObject(), (uint)headerSize);
                    NativeMethods.waveInAddBuffer(_hWaveIn, hdrHandle.AddrOfPinnedObject(), (uint)headerSize);
                    _buffers.Add((hdrHandle, dataHandle));
                }

                _running = true;
                _workerThread = new Thread(RunAudioLoop)
                {
                    IsBackground = true,
                    Name = "ZeroFrameMicHype",
                    Priority = ThreadPriority.BelowNormal
                };
                _workerThread.Start();
                NativeMethods.waveInStart(_hWaveIn);
            }
            catch
            {
                StopLocked();
            }
        }
    }

    public void Stop()
    {
        lock (_deviceLock)
        {
            StopLocked();
        }
    }

    private void StopLocked()
    {
        _running = false;
        // Stop WinMM device FIRST so pending buffers return immediately and worker exits cleanly BEFORE freeing GCHandles!
        if (_hWaveIn != IntPtr.Zero)
        {
            try { NativeMethods.waveInReset(_hWaveIn); } catch { }
        }
        try { _waveEvent?.Set(); } catch { }
        bool joined = true;
        try
        {
            if (_workerThread != null && _workerThread.IsAlive && _workerThread != Thread.CurrentThread)
            {
                joined = _workerThread.Join(1500);
            }
        }
        catch { }
        _workerThread = null;

        if (_hWaveIn != IntPtr.Zero)
        {
            try
            {
                int headerSize = Marshal.SizeOf<NativeMethods.WAVEHDR>();
                foreach (var (hdrHandle, _) in _buffers)
                {
                    NativeMethods.waveInUnprepareHeader(_hWaveIn, hdrHandle.AddrOfPinnedObject(), (uint)headerSize);
                }
                NativeMethods.waveInClose(_hWaveIn);
            }
            catch { }
            _hWaveIn = IntPtr.Zero;
        }
        _waveEvent?.Dispose();
        _waveEvent = null;

        // Only free pinned GCHandles when worker has deterministically exited (prevents native AV on shutdown)
        if (joined)
        {
            foreach (var (hdrHandle, dataHandle) in _buffers)
            {
                if (hdrHandle.IsAllocated) hdrHandle.Free();
                if (dataHandle.IsAllocated) dataHandle.Free();
            }
        }
        _buffers.Clear();
    }

    private void RunAudioLoop()
    {
        int headerSize = Marshal.SizeOf<NativeMethods.WAVEHDR>();
        short[] hopScratch = new short[VocalDspCore.HopSamples];

        while (!_disposed && _running && _waveEvent != null)
        {
            if (!_waveEvent.WaitOne(250))
            {
                // Device unplug / switch recovery: if silent for >5s while armed, schedule a clean device reopen
                if (_running && !_disposed && (DateTime.UtcNow - _lastBufferUtc).TotalSeconds >= 5.0)
                {
                    _lastBufferUtc = DateTime.UtcNow;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            Stop();
                            Thread.Sleep(350);
                            SyncDeviceState();
                        }
                        catch { }
                    });
                    break;
                }
                continue;
            }
            if (_disposed || !_running || _hWaveIn == IntPtr.Zero) break;

            for (int b = 0; b < _buffers.Count; b++)
            {
                if (_disposed || !_running || _hWaveIn == IntPtr.Zero) break;
                IntPtr hdrPtr = _buffers[b].HeaderHandle.AddrOfPinnedObject();
                try
                {
                    var hdr = Marshal.PtrToStructure<NativeMethods.WAVEHDR>(hdrPtr);
                    if ((hdr.dwFlags & WhdrDone) == 0) continue;

                    DateTime chunkEndUtc = DateTime.UtcNow;
                    _lastBufferUtc = chunkEndUtc;
                    int bytes = (int)hdr.dwBytesRecorded;
                    if (_enabled && bytes >= VocalDspCore.HopSamples * 2 && hdr.lpData != IntPtr.Zero)
                    {
                        int totalSamples = bytes / 2;
                        int subCount = totalSamples / VocalDspCore.HopSamples;
                        for (int sf = 0; sf < subCount; sf++)
                        {
                            int start = sf * VocalDspCore.HopSamples;
                            Marshal.Copy(IntPtr.Add(hdr.lpData, start * 2), hopScratch, 0, VocalDspCore.HopSamples);
                            // Back-date each 20ms hop accurately relative to chunk arrival
                            int offsetMs = (subCount - 1 - sf) * VocalDspCore.HopMs;
                            DateTime hopUtc = chunkEndUtc.AddMilliseconds(-offsetMs);
                            var evt = _dsp.FeedHop(hopScratch, hopUtc);
                            if (evt != null)
                            {
                                _onVocalEvent(evt);
                            }
                        }
                    }

                    if (!_disposed && _running && _hWaveIn != IntPtr.Zero)
                    {
                        NativeMethods.waveInAddBuffer(_hWaveIn, hdrPtr, (uint)headerSize);
                    }
                }
                catch
                {
                    // ignore shutdown race
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}

internal sealed class HotkeyMessageWindow : NativeWindow, IDisposable
{
    public const int IdCycleMode = 0x1004;
    public const int IdF8 = 0x1008;
    public const int IdF9 = 0x1009;
    public const int IdF10 = 0x1010;
    private const int WmHotkey = 0x0312;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkF8 = 0x77;
    private const uint VkF9 = 0x78;
    private const uint VkF10 = 0x79;

    private readonly Action<int> _callback;
    public List<string> FailedHotkeys { get; } = new();

    public HotkeyMessageWindow(Action<int> callback, Action<string>? onConflictLog = null)
    {
        _callback = callback;
        CreateHandle(new CreateParams());
        foreach (var (id, mods, vk, label) in new[]
        {
            (IdF8, ModNoRepeat, VkF8, "F8"),
            (IdF9, ModNoRepeat, VkF9, "F9"),
            (IdF10, ModNoRepeat, VkF10, "F10"),
            (IdCycleMode, ModShift | ModNoRepeat, VkF9, "Shift+F9"),
        })
        {
            if (!NativeMethods.RegisterHotKey(Handle, id, mods, vk))
            {
                FailedHotkeys.Add(label);
                onConflictLog?.Invoke($"Global hotkey {label} could not be registered (already claimed by another app such as OBS/NVIDIA/Discord).");
            }
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey)
        {
            _callback(m.WParam.ToInt32());
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            NativeMethods.UnregisterHotKey(Handle, IdF8);
            NativeMethods.UnregisterHotKey(Handle, IdF9);
            NativeMethods.UnregisterHotKey(Handle, IdF10);
            NativeMethods.UnregisterHotKey(Handle, IdCycleMode);
            DestroyHandle();
        }
    }
}

internal sealed class JobObject : IDisposable
{
    private IntPtr _handle;

    public JobObject()
    {
        _handle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x2000;
        int length = Marshal.SizeOf(typeof(NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
        IntPtr ptr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            NativeMethods.SetInformationJobObject(_handle, 9, ptr, (uint)length);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public void AssignProcess(Process process)
    {
        if (_handle != IntPtr.Zero)
        {
            NativeMethods.AssignProcessToJobObject(_handle, process.Handle);
        }
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }
}

internal static class NativeMethods
{
    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool DestroyIcon(IntPtr hIcon);

    internal delegate void WaveInProc(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    internal struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [DllImport("winmm.dll")]
    internal static extern uint waveInOpen(out IntPtr hWaveIn, uint uDeviceID, ref WAVEFORMATEX lpFormat, WaveInProc dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll", EntryPoint = "waveInOpen")]
    internal static extern uint waveInOpenEvent(out IntPtr hWaveIn, uint uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr hEvent, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    internal static extern uint waveInPrepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    internal static extern uint waveInAddBuffer(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    internal static extern uint waveInStart(IntPtr hWaveIn);

    [DllImport("winmm.dll")]
    internal static extern uint waveInReset(IntPtr hWaveIn);

    [DllImport("winmm.dll")]
    internal static extern uint waveInUnprepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    internal static extern uint waveInClose(IntPtr hWaveIn);

    internal const int WmSetIcon = 0x0080;
    internal const int IconSmall = 0;
    internal const int IconBig = 1;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    internal static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal static void SetImmersiveDarkMode(IntPtr hwnd, bool enabled)
    {
        int val = enabled ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, 20, ref val, sizeof(int));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll")]
    internal static extern bool SetInformationJobObject(
        IntPtr hJob,
        int infoType,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength
    );

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
