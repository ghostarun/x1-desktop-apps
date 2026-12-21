using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO.MemoryMappedFiles;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace ZeroFrameDesktop;

internal sealed class WidgetPreferences
{
    public bool Visible { get; set; } = true;
    public bool OnlyShowInGame { get; set; } = true;
    public string TelemetryMode { get; set; } = "monitor_and_store"; // "zero_impact" | "live_metrics" | "monitor_and_store"
    public bool AlwaysOnTop { get; set; } = true;
    public bool CompactMode { get; set; } = false;
    public string PinnedScreen { get; set; } = "auto"; // "auto" | "secondary" | "primary"
    public double Opacity { get; set; } = 1.0;
    public int? X { get; set; }
    public int? Y { get; set; }
    public bool ShowFpsGraph { get; set; } = true;
    public bool ShowCaptureStats { get; set; } = true;
    public bool ShowAudioMeters { get; set; } = true;
    public bool ShowSessionStrip { get; set; } = true;
    public bool ShowQuickActions { get; set; } = true;

    public static WidgetPreferences Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var loaded = JsonSerializer.Deserialize<WidgetPreferences>(File.ReadAllText(path));
                if (loaded != null) return loaded;
            }
        }
        catch
        {
            // fall back to defaults
        }
        return new WidgetPreferences();
    }

    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // ignore write errors
        }
    }
}

internal sealed record RtssReading(
    string AppName,
    double Fps,
    double FrameTimeMs,
    string Source = "rtss",
    double? Low1PctFps = null);

internal sealed record WidgetTroubleshootResult(
    string Action,
    bool Ok,
    string Screen,
    int Monitors,
    string Message,
    bool PrefsChanged);

internal readonly struct FpsSample
{
    public double Fps { get; init; }
    public double FrameTimeMs { get; init; }
    public bool RecordingActive { get; init; }
    public bool FromRtss { get; init; }
    public string Source { get; init; }
}

internal sealed class AudioTrackLevel
{
    public string Name { get; set; } = "";
    public double PeakDb { get; set; } = -100;
}

internal sealed class WidgetTelemetrySnapshot
{
    public bool ControllerOnline { get; set; }
    public bool ObsConnected { get; set; }
    public bool RecordingActive { get; set; }
    public bool ReplayBufferActive { get; set; }
    public string Mode { get; set; } = "full_match";
    public string Game { get; set; } = "overwatch2";
    public string? ActiveGame { get; set; }
    public string? ActiveProcess { get; set; }
    /// <summary>True only when the controller's GameWatcher explicitly reports state == GAME_ACTIVE (never inferred from RTSS).</summary>
    public bool ControllerGameActive { get; set; }
    public string MatchState { get; set; } = "idle";
    /// <summary>"searching" only when the controller confirmed an explicit matchmaking banner; "menu" otherwise.</summary>
    public string? QueuePhase { get; set; }
    /// <summary>UTC time the confirmed matchmaking search started (null unless QueuePhase == "searching").</summary>
    public DateTime? QueueStartedUtc { get; set; }
    public bool MatchDetectorEnabled { get; set; } = true;
    public bool MatchDetectorRunning { get; set; }
    public bool CaptureFrozen { get; set; }
    public DateTime? MatchDetectorLastCheckedUtc { get; set; }
    public bool ValorantWatcherActive { get; set; }
    public bool RtssOw2Conflict { get; set; }
    public bool HealthyFullMatchStandby { get; set; }
    public double ObsFps { get; set; }
    public double ObsFrameTimeMs { get; set; }
    public double RenderLagPct { get; set; }
    public double EncodeLagPct { get; set; }
    public double UsedGb { get; set; }
    public double MaxStorageGb { get; set; } = 40;
    public int TotalClips { get; set; }
    public int SessionClips { get; set; }
    public string? LatestClipTitle { get; set; }
    public double? LatestClipMb { get; set; }
    public string? LastVocalKind { get; set; }
    public string? LastVocalLabel { get; set; }
    public DateTime? LastVocalAtUtc { get; set; }
    public long? InactivityKickEpoch { get; set; }
    public bool AlertMasterEnabled { get; set; }
    public bool NtfyEnabled { get; set; } = true;
    public bool NtfyConfigured { get; set; }
    public bool DiscordEnabled { get; set; } = true;
    public bool DiscordConfigured { get; set; }
    public List<AudioTrackLevel> AudioTracks { get; set; } = new();
    public RtssReading? Rtss { get; set; }
    /// <summary>"competitive_replay" | "full_match" | "session_continuous"</summary>
    public string CaptureMode { get; set; } = "full_match";
    /// <summary>Mirrors settings.maxFpsSuspendOcrInMatch (ultra-light gaming mode).</summary>
    public bool UltraGamingMode { get; set; }
    /// <summary>"ultra_light_0fps" | "balanced" | "high" | "compact" | "low"</summary>
    public string QualityPreset { get; set; } = "ultra_light_0fps";
    public bool WebcamEnabled { get; set; }
    public bool WebcamActuallyActive { get; set; }
    public string? WebcamDevice { get; set; }
    /// <summary>True when a supported game is active with a capture/recording warning (including capture_frozen in standby or recording).</summary>
    public bool NotRecordingAlertActive { get; set; }
    /// <summary>"controller_offline" | "obs_offline" | "not_armed" | "capture_frozen" when NotRecordingAlertActive is true.</summary>
    public string? NotRecordingAlertKind { get; set; }
    public string? AlertSeverity { get; set; }
    public string? AlertTitle { get; set; }
    /// <summary>True when Studio Diagnostic Watch is armed/recording (temporarily forces PerfLogger & RTSS on without overwriting prefs).</summary>
    public bool DiagnosticWatchActive { get; set; }
    /// <summary>True when DXGI ETW fallback could not start due to ERROR_ACCESS_DENIED (requires elevation or Performance Log Users group).</summary>
    public bool EtwPermissionRequired { get; set; }
}

/// <summary>
/// Zero-GPU-tax native WinForms GDI+ 2nd-monitor companion widget for ZeroFrame.
/// Never steals focus from Overwatch 2 (WS_EX_NOACTIVATE), uses 0 WebView2 processes,
/// and supports modular toggleable ZeroFrame telemetry panels.
/// </summary>
internal sealed class ZeroFrameMonitorWidget : Form
{
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    private const int WidgetWidth = 364;
    private const int HistoryCapacity = 120;
    private static readonly string RtssExePath = @"C:\Program Files (x86)\RivaTuner Statistics Server\RTSS.exe";

    // ZeroFrame v6 Astra Matte Charcoal + Warm Coral (#FF9261) + Studio Mint (#89CFAA)
    private static readonly Color ColBg = Color.FromArgb(248, 16, 17, 19);
    private static readonly Color ColCard = Color.FromArgb(255, 32, 33, 36);
    private static readonly Color ColBorder = Color.FromArgb(255, 58, 60, 64);
    private static readonly Color ColText = Color.FromArgb(255, 241, 241, 239);
    private static readonly Color ColMuted = Color.FromArgb(255, 166, 168, 175);
    private static readonly Color ColDim = Color.FromArgb(255, 124, 127, 135);
    private static readonly Color ColRed = Color.FromArgb(255, 255, 117, 90);
    private static readonly Color ColRedSoft = Color.FromArgb(46, 255, 117, 90);
    private static readonly Color ColGreen = Color.FromArgb(255, 137, 207, 170);
    private static readonly Color ColGreenSoft = Color.FromArgb(42, 137, 207, 170);
    private static readonly Color ColBlue = Color.FromArgb(255, 255, 146, 97); // Warm broadcast coral accent
    private static readonly Color ColBlueSoft = Color.FromArgb(46, 255, 146, 97);
    private static readonly Color ColAmber = Color.FromArgb(255, 242, 212, 138);

    private readonly string _prefsPath;
    private readonly ZeroFrameTelemetryService _telemetry;
    private readonly ZeroFramePerfLogger _perfLogger;
    private readonly Func<bool> _isMicHypeEnabled;
    private readonly Action _onOpenStudio;
    private readonly Action _onToggleRecord;
    private readonly Action _onSaveReplay;
    private readonly Action _onDropBookmark;
    private readonly Action<bool> _onVisibilityChanged;

    private readonly List<FpsSample> _history = new(HistoryCapacity);
    private readonly List<(Rectangle Rect, string ActionId)> _hitboxes = new();
    private WidgetPreferences _prefs;

    private WidgetTelemetrySnapshot _snap = new();
    private RtssReading? _lastRtss;
    private DateTime _lastRtssAtUtc = DateTime.MinValue;
    private DateTime? _recStartedUtc;
    private DateTime? _stateStartedUtc;
    private string _lastTrackedMatchState = "";
    private bool _dragging;
    private Point _dragStartMouse;
    private Point _dragStartForm;
    private string? _hoveredAction;
    private readonly bool _rtssInstalled = File.Exists(RtssExePath);
    private bool _rtssRunning;
    private volatile bool _camTogglePending;
    private string? _statusFeedbackText;
    private DateTime _statusFeedbackUntilUtc = DateTime.MinValue;
    private static readonly HttpClient WidgetHttp = new() { Timeout = TimeSpan.FromSeconds(3) };

    // Reusable GDI fonts (disposed cleanly on FormClosed)
    private readonly Font _fBold = new("Segoe UI Semibold", 8.5f);
    private readonly Font _fHero = new("Segoe UI", 20f, FontStyle.Bold);
    private readonly Font _fSmall = new("Segoe UI", 7.8f);
    private readonly Font _fMono = new("Consolas", 8.0f);

    public ZeroFrameMonitorWidget(
        string prefsPath,
        ZeroFrameTelemetryService telemetry,
        ZeroFramePerfLogger perfLogger,
        Func<bool> isMicHypeEnabled,
        Action onOpenStudio,
        Action onToggleRecord,
        Action onSaveReplay,
        Action onDropBookmark,
        Action<bool> onVisibilityChanged)
    {
        _prefsPath = prefsPath;
        _telemetry = telemetry;
        _perfLogger = perfLogger;
        _isMicHypeEnabled = isMicHypeEnabled;
        _onOpenStudio = onOpenStudio;
        _onToggleRecord = onToggleRecord;
        _onSaveReplay = onSaveReplay;
        _onDropBookmark = onDropBookmark;
        _onVisibilityChanged = onVisibilityChanged;

        _prefs = WidgetPreferences.Load(_prefsPath);
        _prefsLastWriteUtc = File.Exists(_prefsPath) ? File.GetLastWriteTimeUtc(_prefsPath) : DateTime.MinValue;
        _telemetry.SetTelemetryMode(_prefs.TelemetryMode);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        BackColor = Color.FromArgb(16, 17, 19);
        // Solid opaque window (Opacity = 1.0) avoids WS_EX_LAYERED DWM multi-monitor compositing contention on 320Hz displays!
        Opacity = 1.0;
        TopMost = _prefs.AlwaysOnTop;
        Width = WidgetWidth;
        Height = ComputeDesiredHeight();
        ContextMenuStrip = BuildContextMenu();

        ApplyInitialPlacement();

        MouseDown += OnWidgetMouseDown;
        MouseMove += OnWidgetMouseMove;
        MouseUp += OnWidgetMouseUp;
        MouseLeave += (_, _) =>
        {
            if (_hoveredAction != null)
            {
                _hoveredAction = null;
                Cursor = Cursors.Default;
                Invalidate();
            }
        };
        VisibleChanged += (_, _) =>
        {
            _isWidgetVisible = Visible;
            _telemetry.SetControlStateWanted(Visible);
            if (Visible)
            {
                _telemetry.InvalidateControlState();
                ApplySnapshotOnUi(_telemetry.LatestSnapshot, _rtssRunning, syncFullHistory: true);
            }
            _onVisibilityChanged(Visible);
        };

        // Ensure the Win32 handle exists BEFORE subscribing to TelemetryService,
        // so even the very first background snapshot can BeginInvoke to auto-show on game launch.
        CreateHandle();
        _cachedScreenCount = Screen.AllScreens.Length;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        // Subscribe to persistent background TelemetryService (widget does 0 HTTP / 0 RTSS work when hidden!)
        _telemetry.SnapshotUpdated += OnTelemetrySnapshotUpdated;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (IsDisposed) return;
        try
        {
            if (IsHandleCreated)
            {
                BeginInvoke(() =>
                {
                    _cachedScreenCount = Screen.AllScreens.Length;
                    SyncVisibilityForGameState(_lastKnownGameRunning);
                });
            }
        }
        catch { }
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExToolWindow | WsExNoActivate;
            return cp;
        }
    }

    public bool PrefVisible => _prefs.Visible;
    public bool OnlyShowInGame => _prefs.OnlyShowInGame;
    public string TelemetryMode => _prefs.TelemetryMode;
    private DateTime _prefsLastWriteUtc = DateTime.MinValue;
    private volatile bool _lastKnownGameRunning;
    private volatile bool _isWidgetVisible;
    private volatile int _cachedScreenCount = 1;
    private bool _lastNotRecordingBannerShown;
    private DateTime _testPreviewUntilUtc = DateTime.MinValue;
    private System.Windows.Forms.Timer? _testPreviewTimer;

    private bool IsTestPreviewActive() => DateTime.UtcNow < _testPreviewUntilUtc;

    // Single-monitor guard: on a 1-display PC the widget would sit on top of the user's fullscreen game,
    // so it is NEVER auto-shown there. It appears only after an explicit "Show Widget" (tray / UI / --show-widget).
    private volatile bool _userRequestedShow;

    public bool IsSingleMonitor => Screen.AllScreens.Length < 2;

    private bool IsSingleMonitorCached => _cachedScreenCount < 2;

    /// <summary>True when the widget is suppressed purely by the single-monitor guard (for tray checkbox state).</summary>
    public bool IsSuppressedBySingleMonitorGuard => IsSingleMonitor && !_userRequestedShow && !IsTestPreviewActive();

    public bool ShouldBeVisibleNow(bool gameRunning) => ShouldBeVisibleCore(gameRunning, IsSingleMonitor);

    private bool ShouldBeVisibleCore(bool gameRunning, bool singleMonitor)
    {
        if (IsTestPreviewActive()) return true;
        if (singleMonitor)
        {
            // Explicit user request only; ignore auto-show-on-game-detected entirely.
            return _userRequestedShow && _prefs.Visible;
        }
        return _prefs.Visible && (!_prefs.OnlyShowInGame || gameRunning);
    }

    private bool IsZeroImpact() =>
        string.Equals(_prefs.TelemetryMode, "zero_impact", StringComparison.OrdinalIgnoreCase);

    private void StartTransientPreview(int seconds = 10)
    {
        _testPreviewUntilUtc = DateTime.UtcNow.AddSeconds(seconds);
        if (_testPreviewTimer == null)
        {
            _testPreviewTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _testPreviewTimer.Tick += (_, _) =>
            {
                if (!IsTestPreviewActive())
                {
                    _testPreviewTimer?.Stop();
                    SyncVisibilityForGameState(_lastKnownGameRunning);
                }
            };
        }
        _testPreviewTimer.Start();
    }

    public void SyncVisibilityForGameState(bool gameRunning)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => SyncVisibilityForGameState(gameRunning));
            return;
        }
        _lastKnownGameRunning = gameRunning;
        var screens = Screen.AllScreens;
        _cachedScreenCount = screens.Length;
        bool previewing = IsTestPreviewActive();
        bool want = ShouldBeVisibleCore(gameRunning, screens.Length < 2);
        if (want)
        {
            EnsureOnValidScreen(preferSecondary: gameRunning);
            if (!IsHandleCreated) CreateHandle();
            bool wasHidden = !Visible || !IsWindowVisible(Handle);

            // Never pin HWND_TOPMOST over a fullscreen game on a single-monitor setup during normal gameplay
            bool onPrimary = Screen.FromControl(this).Primary;
            bool safeForTopMost = _prefs.AlwaysOnTop && (previewing || !gameRunning || (screens.Length >= 2 && !onPrimary));
            if (TopMost != safeForTopMost)
            {
                TopMost = safeForTopMost;
            }
            if (wasHidden)
            {
                if (!Visible)
                {
                    Show();
                }
                // Guarantee Win32 visibility even if WinForms Visible state desynced from IsWindowVisible(Handle),
                // strictly without activation or focus steal (SW_SHOWNOACTIVATE + SWP_NOACTIVATE).
                if (!IsWindowVisible(Handle))
                {
                    ShowWindow(Handle, SwShowNoActivate);
                }
            }
            // Assert Win32 visibility & Z-order strictly with SWP_NOACTIVATE on hidden->visible transition or active preview
            // (zero focus steal, zero alt-tab, zero per-tick Z-order churn!)
            if (IsHandleCreated && (wasHidden || (previewing && safeForTopMost)))
            {
                SetWindowPos(
                    Handle,
                    safeForTopMost ? HwndTopMost : HwndNoTopMost,
                    0,
                    0,
                    0,
                    0,
                    SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
            }
            if (wasHidden)
            {
                _isWidgetVisible = IsHandleCreated && IsWindowVisible(Handle);
                Invalidate();
            }
        }
        else if (Visible || (IsHandleCreated && IsWindowVisible(Handle)))
        {
            Hide();
            if (IsHandleCreated && IsWindowVisible(Handle))
            {
                ShowWindow(Handle, SwHide);
            }
            _isWidgetVisible = false;
        }
    }

    public WidgetTroubleshootResult RunTroubleshootAction(string action)
    {
        if (IsDisposed)
        {
            return new WidgetTroubleshootResult(action, false, "none", Screen.AllScreens.Length, "Widget is disposed.", false);
        }
        if (InvokeRequired)
        {
            return (WidgetTroubleshootResult)Invoke(() => RunTroubleshootAction(action));
        }

        var screens = Screen.AllScreens;
        int monitors = screens.Length;
        var secondary = screens.FirstOrDefault(s => !s.Primary);
        var primary = Screen.PrimaryScreen ?? screens.FirstOrDefault();

        if (string.Equals(action, "snap_secondary", StringComparison.OrdinalIgnoreCase))
        {
            if (secondary == null)
            {
                return new WidgetTroubleshootResult(
                    action,
                    false,
                    "primary",
                    monitors,
                    "Only 1 monitor detected — connect a 2nd display to snap there.",
                    false);
            }
            _prefs.PinnedScreen = "secondary";
            AnchorToScreenTopRight(secondary);
            SaveCurrentPosition();
            StartTransientPreview(10);
            SyncVisibilityForGameState(_lastKnownGameRunning);
            return new WidgetTroubleshootResult(
                action,
                true,
                "secondary",
                monitors,
                $"Snapped widget to 2nd monitor top-right ({monitors} displays). Previewing for 10s without changing Auto-Hide.",
                true);
        }

        if (string.Equals(action, "snap_primary", StringComparison.OrdinalIgnoreCase))
        {
            if (primary == null)
            {
                return new WidgetTroubleshootResult(action, false, "none", monitors, "No primary display detected.", false);
            }
            _prefs.PinnedScreen = "primary";
            AnchorToScreenTopRight(primary);
            SaveCurrentPosition();
            StartTransientPreview(10);
            SyncVisibilityForGameState(_lastKnownGameRunning);
            return new WidgetTroubleshootResult(
                action,
                true,
                "primary",
                monitors,
                "Pinned widget to Primary monitor top-right (won't auto-move while gaming). Previewing for 10s.",
                true);
        }

        if (string.Equals(action, "reset_defaults", StringComparison.OrdinalIgnoreCase))
        {
            _prefs.X = null;
            _prefs.Y = null;
            _prefs.Opacity = 1.0;
            _prefs.AlwaysOnTop = true;
            _prefs.Visible = true;
            _prefs.OnlyShowInGame = true;
            _prefs.PinnedScreen = "auto";
            _prefs.Save(_prefsPath);
            _prefsLastWriteUtc = File.Exists(_prefsPath) ? File.GetLastWriteTimeUtc(_prefsPath) : DateTime.UtcNow;
            ApplyInitialPlacement();
            StartTransientPreview(10);
            SyncVisibilityForGameState(_lastKnownGameRunning);
            string screenName = secondary != null ? "secondary" : "primary";
            return new WidgetTroubleshootResult(
                action,
                true,
                screenName,
                monitors,
                "Restored true defaults (Auto-Hide: ON, Screen: Auto). Previewing for 10s.",
                true);
        }

        // Default "test_spawn": transient 10s preview with ZERO permanent pref mutation
        EnsureOnValidScreen(preferSecondary: false);
        StartTransientPreview(10);
        SyncVisibilityForGameState(_lastKnownGameRunning);
        bool onSec = !Screen.FromControl(this).Primary;
        return new WidgetTroubleshootResult(
            action,
            true,
            onSec ? "secondary" : "primary",
            monitors,
            $"Widget preview active for 10s on {(onSec ? "2nd" : "primary")} monitor ({monitors} display{(monitors == 1 ? "" : "s")}). Auto-Hide setting unchanged.",
            false);
    }

    public void ReloadPreferencesFromDisk() => ReloadPreferencesFromDisk(gameRunningOverride: null);

    public void ReloadPreferencesFromDisk(bool? gameRunningOverride)
    {
        if (IsDisposed) return;
        try
        {
            if (InvokeRequired)
            {
                BeginInvoke(() => ReloadPreferencesFromDisk(gameRunningOverride));
                return;
            }
            var loaded = WidgetPreferences.Load(_prefsPath);
            _prefsLastWriteUtc = File.Exists(_prefsPath) ? File.GetLastWriteTimeUtc(_prefsPath) : DateTime.MinValue;
            _prefs = loaded;
            _telemetry.SetTelemetryMode(_prefs.TelemetryMode);
            Opacity = Math.Clamp(_prefs.Opacity, 0.5, 1.0);
            RefreshLayoutHeight();
            SyncVisibilityForGameState(gameRunningOverride ?? _lastKnownGameRunning);
        }
        catch
        {
            // non-fatal
        }
    }

    public void ShowWidget(bool forceOverrideInGame = false)
    {
        _userRequestedShow = true;
        _prefs.Visible = true;
        if (forceOverrideInGame)
        {
            _prefs.OnlyShowInGame = false;
        }
        _prefs.Save(_prefsPath);
        _prefsLastWriteUtc = File.Exists(_prefsPath) ? File.GetLastWriteTimeUtc(_prefsPath) : DateTime.UtcNow;
        SyncVisibilityForGameState(_lastKnownGameRunning || !_prefs.OnlyShowInGame);
    }

    public void HideWidget()
    {
        _userRequestedShow = false;
        _prefs.Visible = false;
        _prefs.Save(_prefsPath);
        _prefsLastWriteUtc = File.Exists(_prefsPath) ? File.GetLastWriteTimeUtc(_prefsPath) : DateTime.UtcNow;
        if (Visible || (IsHandleCreated && IsWindowVisible(Handle)))
        {
            Hide();
            if (IsHandleCreated && IsWindowVisible(Handle))
            {
                ShowWindow(Handle, SwHide);
            }
        }
        _isWidgetVisible = false;
    }

    public void MoveToNextMonitor()
    {
        var screens = Screen.AllScreens;
        if (screens.Length == 0) return;

        var current = Screen.FromControl(this);
        int idx = Array.FindIndex(screens, s => s.DeviceName == current.DeviceName);
        var next = screens[(idx + 1) % screens.Length];
        AnchorToScreenTopRight(next);
        SaveCurrentPosition();
    }

    private void ApplyInitialPlacement()
    {
        var secondary = Screen.AllScreens.FirstOrDefault(s => !s.Primary);
        if (_prefs.X.HasValue && _prefs.Y.HasValue)
        {
            var savedRect = new Rectangle(_prefs.X.Value, _prefs.Y.Value, Width, Height);
            // If dual monitors exist and saved coords fell onto the primary monitor (or barely grazed secondary),
            // automatically snap cleanly onto the secondary monitor!
            if (secondary != null)
            {
                EnsureRectOnScreen(secondary, savedRect, out var placed);
                Location = placed;
                if (placed.X != _prefs.X.Value || placed.Y != _prefs.Y.Value) SaveCurrentPosition();
                return;
            }
            var matching = Screen.AllScreens.FirstOrDefault(s => s.WorkingArea.IntersectsWith(savedRect));
            if (matching != null)
            {
                EnsureRectOnScreen(matching, savedRect, out var placed);
                Location = placed;
                if (placed.X != _prefs.X.Value || placed.Y != _prefs.Y.Value) SaveCurrentPosition();
                return;
            }
        }

        // Default to secondary monitor if available (Tarun's dual-monitor setup!)
        var target = secondary ?? Screen.PrimaryScreen;
        if (target != null)
        {
            AnchorToScreenTopRight(target);
            SaveCurrentPosition();
        }
    }

    private void EnsureOnValidScreen(bool preferSecondary = false)
    {
        var rect = new Rectangle(Location, Size);
        var secondary = Screen.AllScreens.FirstOrDefault(s => !s.Primary);
        string pin = (_prefs.PinnedScreen ?? "auto").ToLowerInvariant();
        // Respect explicit user pin to primary monitor; only auto-snap to secondary when pin is "secondary" or "auto"
        bool wantSecondary = pin == "secondary" || (pin == "auto" && preferSecondary);
        if (wantSecondary && secondary != null)
        {
            if (EnsureRectOnScreen(secondary, rect, out var placed))
            {
                Location = placed;
                SaveCurrentPosition();
            }
            return;
        }
        var current = Screen.AllScreens.FirstOrDefault(s => s.WorkingArea.IntersectsWith(rect));
        if (current == null)
        {
            var target = pin == "primary" ? (Screen.PrimaryScreen ?? secondary) : (secondary ?? Screen.PrimaryScreen);
            if (target != null)
            {
                AnchorToScreenTopRight(target);
                SaveCurrentPosition();
            }
        }
        else if (EnsureRectOnScreen(current, rect, out var placed))
        {
            Location = placed;
            SaveCurrentPosition();
        }
    }

    private static bool EnsureRectOnScreen(Screen target, Rectangle rect, out Point placed)
    {
        var wa = target.WorkingArea;
        if (wa.Contains(rect))
        {
            placed = rect.Location;
            return false;
        }
        var overlap = Rectangle.Intersect(wa, rect);
        if (!overlap.IsEmpty && overlap.Width >= rect.Width / 2 && overlap.Height >= rect.Height / 2)
        {
            int maxLeft = Math.Max(wa.Left, wa.Right - rect.Width);
            int maxTop = Math.Max(wa.Top, wa.Bottom - rect.Height);
            placed = new Point(Math.Clamp(rect.Left, wa.Left, maxLeft), Math.Clamp(rect.Top, wa.Top, maxTop));
            return placed != rect.Location;
        }
        int x = wa.Right - rect.Width - 20;
        int y = wa.Top + 20;
        placed = new Point(Math.Max(wa.Left + 8, x), Math.Max(wa.Top + 8, y));
        return true;
    }

    private void AnchorToScreenTopRight(Screen screen)
    {
        int x = screen.WorkingArea.Right - Width - 20;
        int y = screen.WorkingArea.Top + 20;
        Location = new Point(Math.Max(screen.WorkingArea.Left + 8, x), Math.Max(screen.WorkingArea.Top + 8, y));
    }

    private void SaveCurrentPosition()
    {
        _prefs.X = Left;
        _prefs.Y = Top;
        _prefs.Save(_prefsPath);
    }

    private bool HasActiveInactivityBanner() =>
        _snap.InactivityKickEpoch.HasValue &&
        _snap.InactivityKickEpoch.Value > DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private bool HasActiveNotRecordingBanner() => _snap.NotRecordingAlertActive;

    private const int ControlsGridHeight = 82;

    private int ComputeDesiredHeight()
    {
        int extra = 0;
        if (HasActiveNotRecordingBanner()) extra += 32;
        if (HasActiveInactivityBanner()) extra += 30;
        // Mid-game 3x2 control grid: 3 rows x 24px + 2 x 5px row gaps + 6px lead-in spacing
        if (_prefs.ShowQuickActions) extra += ControlsGridHeight + 6;
        if (IsZeroImpact()) return 90 + extra;
        if (_prefs.CompactMode) return 108 + extra;
        int h = 44 + extra; // header + optional live inactivity countdown chip
        if (_prefs.ShowFpsGraph) h += 134;
        if (_prefs.ShowCaptureStats) h += 58;
        if (_prefs.ShowAudioMeters) h += 64;
        if (_prefs.ShowSessionStrip) h += 52;
        else h += 38; // Always keep lightweight clips-count strip visible during game
        if (_prefs.ShowQuickActions) h += 68;
        return Math.Max(90, h + 10);
    }

    private void RefreshLayoutHeight()
    {
        int desired = ComputeDesiredHeight();
        if (Height != desired)
        {
            Height = desired;
            UpdateRoundedRegion();
        }
        ContextMenuStrip = BuildContextMenu();
        Invalidate();
    }

    private void UpdateRoundedRegion()
    {
        // Intentionally no non-rectangular Region: avoids Windows 11 DWM software region compositing on mixed-refresh dual monitors
    }

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open ZeroFrame Clips", null, (_, _) => _onOpenStudio());
        menu.Items.Add("Toggle Record (F9)", null, (_, _) => _onToggleRecord());
        menu.Items.Add("Save Replay Clip (F8)", null, (_, _) => _onSaveReplay());
        menu.Items.Add("Drop Bookmark (F10)", null, (_, _) => _onDropBookmark());
        menu.Items.Add(new ToolStripSeparator());

        AddToggle(menu, "Module: FPS & Rec Graph", _prefs.ShowFpsGraph, v => _prefs.ShowFpsGraph = v);
        AddToggle(menu, "Module: Capture Stats", _prefs.ShowCaptureStats, v => _prefs.ShowCaptureStats = v);
        AddToggle(menu, "Module: 4-Track Audio Meters", _prefs.ShowAudioMeters, v => _prefs.ShowAudioMeters = v);
        AddToggle(menu, "Module: Session & Storage", _prefs.ShowSessionStrip, v => _prefs.ShowSessionStrip = v);
        AddToggle(menu, "Module: Quick Action Bar", _prefs.ShowQuickActions, v => _prefs.ShowQuickActions = v);

        menu.Items.Add(new ToolStripSeparator());
        AddToggle(menu, "Only Show While Game Is Active", _prefs.OnlyShowInGame, v =>
        {
            _prefs.OnlyShowInGame = v;
            SyncVisibilityForGameState(_lastKnownGameRunning);
        });

        var modeMenu = new ToolStripMenuItem("Telemetry & Impact Mode");
        foreach (var (mId, mLabel) in new[]
        {
            ("zero_impact", "Zero Impact (Widget Off · No Logging)"),
            ("live_metrics", "Live Metrics Only (No Disk Storage)"),
            ("monitor_and_store", "Monitor & Store (Post-Game Analysis)")
        })
        {
            var mi = new ToolStripMenuItem(mLabel)
            {
                Checked = string.Equals(_prefs.TelemetryMode, mId, StringComparison.OrdinalIgnoreCase)
            };
            mi.Click += (_, _) =>
            {
                _prefs.TelemetryMode = mId;
                _prefs.Save(_prefsPath);
                _prefsLastWriteUtc = File.Exists(_prefsPath) ? File.GetLastWriteTimeUtc(_prefsPath) : DateTime.UtcNow;
                _telemetry.SetTelemetryMode(mId);
                ContextMenuStrip = BuildContextMenu();
                SyncVisibilityForGameState(_lastKnownGameRunning);
            };
            modeMenu.DropDownItems.Add(mi);
        }
        menu.Items.Add(modeMenu);

        AddToggle(menu, "Compact Mode", _prefs.CompactMode, v => _prefs.CompactMode = v);
        AddToggle(menu, "Always on Top", _prefs.AlwaysOnTop, v =>
        {
            _prefs.AlwaysOnTop = v;
            TopMost = v;
        });

        var opMenu = new ToolStripMenuItem("Opacity");
        foreach (double opVal in new[] { 1.0, 0.96, 0.88, 0.78 })
        {
            var oi = new ToolStripMenuItem($"{(int)Math.Round(opVal * 100)}%")
            {
                Checked = Math.Abs(_prefs.Opacity - opVal) < 0.03
            };
            oi.Click += (_, _) =>
            {
                _prefs.Opacity = opVal;
                Opacity = opVal;
                _prefs.Save(_prefsPath);
                ContextMenuStrip = BuildContextMenu();
            };
            opMenu.DropDownItems.Add(oi);
        }
        menu.Items.Add(opMenu);

        if (Screen.AllScreens.Length > 1)
        {
            menu.Items.Add("Move to Other Monitor", null, (_, _) => MoveToNextMonitor());
        }
        menu.Items.Add("Reset FPS Graph History", null, (_, _) =>
        {
            _telemetry.ClearHistory();
            _history.Clear();
            Invalidate();
        });
        menu.Items.Add("Open Perf Logs Folder", null, (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(_perfLogger.LogDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_perfLogger.LogDirectory}\"") { UseShellExecute = true });
            }
            catch { }
        });
        menu.Items.Add(new ToolStripSeparator());
        var ntfyMenuItem = new ToolStripMenuItem("Phone Push Alerts (ntfy)")
        {
            Checked = _snap.AlertMasterEnabled && _snap.NtfyEnabled,
            CheckOnClick = false
        };
        ntfyMenuItem.Click += (_, _) => _ = ToggleAlertChannelAsync("ntfy");
        menu.Items.Add(ntfyMenuItem);

        var discordMenuItem = new ToolStripMenuItem("Discord Channel Alerts")
        {
            Checked = _snap.AlertMasterEnabled && _snap.DiscordEnabled,
            CheckOnClick = false
        };
        discordMenuItem.Click += (_, _) => _ = ToggleAlertChannelAsync("discord");
        menu.Items.Add(discordMenuItem);

        menu.Opening += (_, _) =>
        {
            ntfyMenuItem.Checked = _snap.AlertMasterEnabled && _snap.NtfyEnabled;
            discordMenuItem.Checked = _snap.AlertMasterEnabled && _snap.DiscordEnabled;
        };

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Hide Widget", null, (_, _) => HideWidget());
        return menu;
    }

    private void AddToggle(ContextMenuStrip menu, string label, bool isChecked, Action<bool> setter)
    {
        var item = new ToolStripMenuItem(label) { Checked = isChecked, CheckOnClick = true };
        item.Click += (_, _) =>
        {
            setter(item.Checked);
            _prefs.Save(_prefsPath);
            RefreshLayoutHeight();
        };
        menu.Items.Add(item);
    }

    private void OnTelemetrySnapshotUpdated(WidgetTelemetrySnapshot next, bool rtssRunning)
    {
        if (IsDisposed) return;

        // Detect edits made from Studio Capture tab to widget-prefs.json
        bool prefsChanged = false;
        try
        {
            if (File.Exists(_prefsPath))
            {
                var mtime = File.GetLastWriteTimeUtc(_prefsPath);
                if (mtime > _prefsLastWriteUtc) prefsChanged = true;
            }
        }
        catch { }

        bool knownGameProcess = !string.IsNullOrEmpty(next.ActiveProcess);
        bool gameRunning = knownGameProcess || next.Rtss != null;
        bool wantVisible = ShouldBeVisibleCore(gameRunning, IsSingleMonitorCached);

        // If hidden, no prefs changed, game state unchanged, and still shouldn't show: do 0 UI work!
        // Never touch WinForms Control.Visible or Screen.AllScreens on this background thread.
        if (!_isWidgetVisible && !wantVisible && !prefsChanged && gameRunning == _lastKnownGameRunning)
        {
            return;
        }

        try
        {
            if (IsHandleCreated)
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed) return;
                    if (prefsChanged) ReloadPreferencesFromDisk(gameRunning);
                    bool wasVisible = Visible && IsWindowVisible(Handle);
                    SyncVisibilityForGameState(gameRunning);
                    if (Visible)
                    {
                        ApplySnapshotOnUi(next, rtssRunning, syncFullHistory: !wasVisible);
                    }
                });
            }
        }
        catch
        {
            // Ignore shutdown race
        }
    }

    private void ApplySnapshotOnUi(WidgetTelemetrySnapshot next, bool rtssRunning, bool syncFullHistory)
    {
        if (IsDisposed) return;

        _rtssRunning = rtssRunning;
        _snap = next;

        if (next.RecordingActive)
        {
            _recStartedUtc ??= DateTime.UtcNow;
        }
        else
        {
            _recStartedUtc = null;
        }

        string stateKey = string.IsNullOrWhiteSpace(next.ActiveProcess)
            ? "no_game"
            : (next.MatchState == "menu_or_queue" && next.QueuePhase == "searching" ? "queue_searching" : next.MatchState);
        if (stateKey != _lastTrackedMatchState)
        {
            _lastTrackedMatchState = stateKey;
            _stateStartedUtc = DateTime.UtcNow;
        }

        if (syncFullHistory)
        {
            _history.Clear();
            _history.AddRange(_telemetry.GetHistoryCopy());
        }
        else if (next.Rtss != null)
        {
            double sampleFps = next.Rtss.Fps;
            double sampleFt = next.Rtss.FrameTimeMs;
            if (sampleFps > 0.1)
            {
                _history.Add(new FpsSample
                {
                    Fps = sampleFps,
                    FrameTimeMs = sampleFt,
                    RecordingActive = next.RecordingActive,
                    FromRtss = true,
                    Source = next.Rtss.Source
                });
                if (_history.Count > HistoryCapacity)
                {
                    _history.RemoveAt(0);
                }
            }
        }

        if (next.Rtss != null)
        {
            _lastRtss = next.Rtss;
            _lastRtssAtUtc = DateTime.UtcNow;
        }
        else if (string.IsNullOrEmpty(next.ActiveProcess))
        {
            _lastRtss = null;
        }

        bool gameRunning = next.Rtss != null || !string.IsNullOrEmpty(next.ActiveProcess);
        bool onSecondary = Screen.AllScreens.Length > 1 && !Screen.FromControl(this).Primary;
        bool wantTopMost = _prefs.AlwaysOnTop && (IsTestPreviewActive() || !gameRunning || onSecondary);
        if (TopMost != wantTopMost) TopMost = wantTopMost;

        bool bannerNow = HasActiveNotRecordingBanner();
        if (bannerNow != _lastNotRecordingBannerShown)
        {
            _lastNotRecordingBannerShown = bannerNow;
            RefreshLayoutHeight();
            return;
        }

        if (Visible)
        {
            Invalidate();
        }
    }

    private void OnWidgetMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;

        foreach (var (rect, actionId) in _hitboxes)
        {
            if (rect.Contains(e.Location))
            {
                HandleActionClick(actionId);
                return;
            }
        }

        _dragging = true;
        _dragStartMouse = Cursor.Position;
        _dragStartForm = Location;
    }

    private void OnWidgetMouseMove(object? sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            Point cur = Cursor.Position;
            Location = new Point(_dragStartForm.X + (cur.X - _dragStartMouse.X), _dragStartForm.Y + (cur.Y - _dragStartMouse.Y));
            return;
        }

        string? hit = null;
        foreach (var (rect, actionId) in _hitboxes)
        {
            if (rect.Contains(e.Location))
            {
                hit = actionId;
                break;
            }
        }

        if (hit != _hoveredAction)
        {
            _hoveredAction = hit;
            Cursor = hit != null ? Cursors.Hand : Cursors.SizeAll;
            Invalidate();
        }
    }

    private void OnWidgetMouseUp(object? sender, MouseEventArgs e)
    {
        if (_dragging)
        {
            _dragging = false;
            SaveCurrentPosition();
        }
    }

    private void HandleActionClick(string actionId)
    {
        switch (actionId)
        {
            case "open_studio":
                _onOpenStudio();
                break;
            case "hide":
                HideWidget();
                break;
            case "toggle_rec":
                _onToggleRecord();
                break;
            case "rehook_capture":
                _statusFeedbackText = "Re-hooking OBS game capture…";
                _statusFeedbackUntilUtc = DateTime.UtcNow.AddSeconds(4);
                Invalidate();
                _ = RehookCaptureAsync();
                break;
            case "arm_recording":
                if (string.Equals(_snap.NotRecordingAlertKind, "capture_frozen", StringComparison.Ordinal))
                {
                    _statusFeedbackText = "Re-hooking OBS game capture…";
                    _statusFeedbackUntilUtc = DateTime.UtcNow.AddSeconds(4);
                    Invalidate();
                    _ = RehookCaptureAsync();
                }
                else if (_snap.ControllerOnline && _snap.ObsConnected && !_snap.RecordingActive && !_snap.ReplayBufferActive)
                {
                    _onToggleRecord();
                }
                else
                {
                    _onOpenStudio();
                }
                break;
            case "save_replay":
                _onSaveReplay();
                break;
            case "bookmark":
                _onDropBookmark();
                break;
            case "cycle_fps":
                CycleFpsTrackerMode();
                break;
            case "toggle_ultra":
                _ = ToggleUltraModeAsync();
                break;
            case "cycle_quality":
                _ = CycleQualityPresetAsync();
                break;
            case "toggle_cam":
                _ = ToggleWebcamAsync();
                break;
            case "cycle_clip_mode":
                _ = CycleCaptureModeAsync();
                break;
            case "toggle_ntfy":
                _ = ToggleAlertChannelAsync("ntfy");
                break;
            case "toggle_discord":
                _ = ToggleAlertChannelAsync("discord");
                break;
            case "next_monitor":
                MoveToNextMonitor();
                break;
            case "launch_rtss":
                try
                {
                    if (File.Exists(RtssExePath))
                    {
                        Process.Start(new ProcessStartInfo(RtssExePath) { UseShellExecute = true });
                    }
                }
                catch
                {
                    // ignore
                }
                break;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        _hitboxes.Clear();

        // Outer matte shell + peripheral-vision top accent bar (Amber = Capture Frozen/Offline, Red = REC or Not Recording Alert, Green = Ready/Idle)
        var outerRect = new Rectangle(0, 0, Width - 1, Height - 1);
        bool notRecAlert = HasActiveNotRecordingBanner();
        bool isCaptureFrozen = notRecAlert && string.Equals(_snap.NotRecordingAlertKind, "capture_frozen", StringComparison.Ordinal);
        Color accentCol = isCaptureFrozen
            ? ColAmber
            : notRecAlert
                ? ColRed
                : !_snap.ControllerOnline || !_snap.ObsConnected
                    ? ColAmber
                    : _snap.RecordingActive
                        ? ColRed
                        : ColGreen;

        using (var bgBrush = new SolidBrush(ColBg))
        using (var borderPen = new Pen(isCaptureFrozen ? ColAmber : (notRecAlert ? ColRed : ColBorder), notRecAlert ? 1.5f : 1.2f))
        using (var outerPath = CreateRoundedRect(outerRect, 12))
        {
            g.FillPath(bgBrush, outerPath);
            using (var accentBrush = new SolidBrush(accentCol))
            {
                g.FillRectangle(accentBrush, 14, 0, Width - 28, 3);
            }
            g.DrawPath(borderPen, outerPath);
        }

        int pad = 12;
        int innerW = Width - pad * 2;
        int y = 11;

        // ─── HEADER BAR (Always shows live Recording Status + Match State) ───
        y = DrawHeader(g, pad, y, innerW);

        // Unmissable safeguard banner (amber = capture_frozen click to rehook; red = not armed/offline)
        if (notRecAlert)
        {
            bool showFeedback = isCaptureFrozen
                && DateTime.UtcNow < _statusFeedbackUntilUtc
                && !string.IsNullOrEmpty(_statusFeedbackText);
            string bannerText = showFeedback
                ? _statusFeedbackText!
                : _snap.NotRecordingAlertKind switch
                {
                    "capture_frozen" => "⚠ CAPTURE FROZEN · CLICK TO REHOOK",
                    "controller_offline" => "⚠ NOT RECORDING · CONTROLLER OFFLINE",
                    "obs_offline" => "⚠ OBS OFFLINE · NOT RECORDING — CLICK",
                    _ => "⚠ NOT RECORDING · OBS NOT ARMED — CLICK"
                };
            string bannerAction = isCaptureFrozen ? "rehook_capture" : "arm_recording";
            var nrRect = new Rectangle(pad, y + 4, innerW, 26);
            _hitboxes.Add((nrRect, bannerAction));
            bool hovered = _hoveredAction == bannerAction;
            Color fillCol = isCaptureFrozen
                ? (hovered ? Color.FromArgb(245, 204, 118, 20) : Color.FromArgb(238, 172, 92, 14))
                : (hovered ? Color.FromArgb(245, 200, 34, 42) : Color.FromArgb(238, 168, 22, 32));
            Color strokeCol = isCaptureFrozen
                ? ColAmber
                : Color.FromArgb(255, 255, 130, 120);
            using var nrBg = new SolidBrush(fillCol);
            using var nrBorder = new Pen(strokeCol, 1.4f);
            using var nrPath = CreateRoundedRect(nrRect, 6);
            g.FillPath(nrBg, nrPath);
            g.DrawPath(nrBorder, nrPath);
            TextRenderer.DrawText(
                g,
                bannerText,
                _fBold,
                nrRect,
                Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
            );
            y += 32;
        }

        // Live OW2 Inactivity Kickout Countdown Banner Chip (if active)
        if (_snap.InactivityKickEpoch.HasValue)
        {
            long rem = Math.Max(0, _snap.InactivityKickEpoch.Value - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (rem > 0)
            {
                using var warnBg = new SolidBrush(Color.FromArgb(230, 145, 22, 34));
                using var warnBorder = new Pen(ColRed, 1.2f);
                var warnRect = new Rectangle(pad, y + 4, innerW, 24);
                using var warnPath = CreateRoundedRect(warnRect, 6);
                g.FillPath(warnBg, warnPath);
                g.DrawPath(warnBorder, warnPath);
                TextRenderer.DrawText(
                    g,
                    $"⚠ INACTIVITY WARNING · KICKOUT IN {rem}s — MOVE IN-GAME!",
                    _fBold,
                    warnRect,
                    Color.White,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
                );
                y += 30;
            }
        }

        if (IsZeroImpact())
        {
            int zy = DrawClipsStatusStrip(g, pad, y + 6, innerW, modeTag: "ZERO IMPACT");
            if (_prefs.ShowQuickActions) DrawMidGameControls(g, pad, zy + 6, innerW);
            return;
        }

        if (_prefs.CompactMode)
        {
            DrawCompactStrip(g, pad, y + 6, innerW);
            if (_prefs.ShowQuickActions) DrawMidGameControls(g, pad, y + 6 + 56 + 6, innerW);
            return;
        }

        // ─── MODULE 1: LIVE FPS & REC ON/OFF GRAPH ─────────────────────────
        if (_prefs.ShowFpsGraph)
        {
            y = DrawFpsGraphModule(g, pad, y + 6, innerW);
        }

        // ─── MODULE 2: RECORDING & CAPTURE STATS ───────────────────────────
        if (_prefs.ShowCaptureStats)
        {
            y = DrawCaptureStatsModule(g, pad, y + 6, innerW);
        }

        // ─── MODULE 3: LIVE 4-TRACK AUDIO METERS ───────────────────────────
        if (_prefs.ShowAudioMeters)
        {
            y = DrawAudioModule(g, pad, y + 6, innerW);
        }

        // ─── MODULE 4: SESSION & STORAGE STRIP (or compact clips-count strip) ───
        if (_prefs.ShowSessionStrip)
        {
            y = DrawSessionModule(g, pad, y + 6, innerW);
        }
        else
        {
            string tag = string.Equals(_prefs.TelemetryMode, "live_metrics", StringComparison.OrdinalIgnoreCase)
                ? "LIVE METRICS"
                : "STORE ON";
            y = DrawClipsStatusStrip(g, pad, y + 6, innerW, modeTag: tag);
        }

        // ─── MODULE 5: QUICK ACTION BAR ────────────────────────────────────
        if (_prefs.ShowQuickActions)
        {
            DrawQuickActionsModule(g, pad, y + 6, innerW);
            // Quick actions occupy 30 + 6 + 24 = 60px
            DrawMidGameControls(g, pad, y + 6 + 60 + 6, innerW);
        }
    }

    private int DrawClipsStatusStrip(Graphics g, int x, int y, int w, string modeTag)
    {
        var box = new Rectangle(x, y, w, 34);
        DrawCard(g, box);

        string clipSummary = $"{_snap.SessionClips} session  ·  {_snap.TotalClips} total clips";
        using var txt = new SolidBrush(ColText);
        using var mut = new SolidBrush(ColMuted);
        g.DrawString(clipSummary, _fBold, txt, x + 10, y + 9);

        var tagSize = g.MeasureString(modeTag, _fSmall);
        int tagW = (int)Math.Ceiling(tagSize.Width) + 12;
        var tagRect = new Rectangle(x + w - tagW - 8, y + 7, tagW, 20);
        using var tagBg = new SolidBrush(Color.FromArgb(28, 30, 36));
        using var tagPen = new Pen(ColBorder, 1f);
        using var tagPath = CreateRoundedRect(tagRect, 5);
        g.FillPath(tagBg, tagPath);
        g.DrawPath(tagPen, tagPath);
        g.DrawString(modeTag, _fSmall, mut, tagRect.X + 6, tagRect.Y + 3);

        return y + 36;
    }

    private int DrawHeader(Graphics g, int x, int y, int w)
    {
        // Recording / Standby status badge
        Color dotCol;
        Color pillBg;
        string statusText;

        if (!_snap.ControllerOnline)
        {
            dotCol = ColAmber;
            pillBg = Color.FromArgb(40, 245, 158, 11);
            statusText = "STARTING...";
        }
        else if (!_snap.ObsConnected)
        {
            dotCol = ColAmber;
            pillBg = Color.FromArgb(40, 245, 158, 11);
            statusText = "OBS OFFLINE";
        }
        else if (_snap.RecordingActive)
        {
            dotCol = ColRed;
            pillBg = ColRedSoft;
            var elapsed = _recStartedUtc.HasValue ? DateTime.UtcNow - _recStartedUtc.Value : TimeSpan.Zero;
            statusText = $"REC  {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2}";
        }
        else if (_snap.ReplayBufferActive)
        {
            dotCol = ColGreen;
            pillBg = ColGreenSoft;
            statusText = "F8 CLIP READY";
        }
        else if (string.Equals(_snap.NotRecordingAlertKind, "capture_frozen", StringComparison.Ordinal))
        {
            dotCol = ColAmber;
            pillBg = Color.FromArgb(46, 242, 212, 138);
            statusText = "CAPTURE FROZEN";
        }
        else if (HasActiveNotRecordingBanner())
        {
            dotCol = ColRed;
            pillBg = ColRedSoft;
            statusText = "NOT RECORDING";
        }
        else if (_snap.HealthyFullMatchStandby)
        {
            dotCol = ColGreen;
            pillBg = ColGreenSoft;
            statusText = "STANDBY · AUTO";
        }
        else
        {
            dotCol = ColGreen;
            pillBg = ColGreenSoft;
            statusText = "IDLE · 0% GPU";
        }

        var badgeRect = new Rectangle(x, y, 128, 24);
        using (var bBrush = new SolidBrush(pillBg))
        using (var bPath = CreateRoundedRect(badgeRect, 7))
        {
            g.FillPath(bBrush, bPath);
        }
        using (var dotBrush = new SolidBrush(dotCol))
        {
            g.FillEllipse(dotBrush, x + 8, y + 8, 8, 8);
        }
        using (var txtBrush = new SolidBrush(dotCol == ColRed ? Color.FromArgb(255, 254, 202, 202) : ColText))
        {
            g.DrawString(statusText, _fBold, txtBrush, x + 21, y + 4);
        }

        // Match / Game state pill with live elapsed timer (QUEUE 01:24 / IN MATCH 04:12)
        string matchLabel = FormatMatchBadge();
        int maxBadgeW = w - 134 - 54;
        int matchW = Math.Min(maxBadgeW, (int)g.MeasureString(matchLabel, _fSmall).Width + 14);
        var matchRect = new Rectangle(x + 134, y + 1, Math.Max(64, matchW), 22);
        using (var mBrush = new SolidBrush(ColCard))
        using (var mPen = new Pen(_snap.MatchState == "in_match" ? Color.FromArgb(140, 34, 197, 94) : ColBorder, 1f))
        using (var mPath = CreateRoundedRect(matchRect, 6))
        {
            g.FillPath(mBrush, mPath);
            g.DrawPath(mPen, mPath);
        }
        bool queueSearching = _snap.MatchState == "menu_or_queue" && string.Equals(_snap.QueuePhase, "searching", StringComparison.OrdinalIgnoreCase);
        using (var mTxt = new SolidBrush(_snap.MatchState == "in_match" ? ColGreen : (queueSearching ? ColBlue : ColMuted)))
        {
            g.DrawString(matchLabel, _fSmall, mTxt, matchRect.X + 7, matchRect.Y + 4);
        }

        // Top-right mini icon buttons: Studio & Hide
        var hideRect = new Rectangle(x + w - 22, y + 1, 22, 22);
        var monRect = new Rectangle(x + w - 48, y + 1, 22, 22);
        DrawMiniButton(g, monRect, "⇄", "next_monitor");
        DrawMiniButton(g, hideRect, "×", "hide");

        return y + 28;
    }

    private void DrawCompactStrip(Graphics g, int x, int y, int w)
    {
        var box = new Rectangle(x, y, w, 56);
        DrawCard(g, box);

        bool usingCachedRtss =
            _snap.Rtss == null &&
            _lastRtss != null &&
            !string.IsNullOrEmpty(_snap.ActiveProcess) &&
            (DateTime.UtcNow - _lastRtssAtUtc).TotalMinutes < 5;
        var activeRtss = _snap.Rtss ?? (usingCachedRtss ? _lastRtss : null);

        double curFps = activeRtss?.Fps ?? _snap.ObsFps;
        double curFt = activeRtss?.FrameTimeMs ?? _snap.ObsFrameTimeMs;
        bool isEtw = activeRtss != null && string.Equals(activeRtss.Source, "etw", StringComparison.OrdinalIgnoreCase);
        string fpsText = curFps > 0.1 ? $"{curFps:F0}" : "--";
        string unitText = activeRtss != null ? (isEtw ? "ETW" : "FPS") : "OBS";

        using var txt = new SolidBrush(ColText);
        using var mut = new SolidBrush(ColMuted);
        g.DrawString(fpsText, _fHero, txt, x + 10, y + 8);
        float compactHeroW = g.MeasureString(fpsText, _fHero).Width;
        float compactRightX = Math.Max(x + 78, x + 12 + compactHeroW);
        g.DrawString(unitText, _fSmall, mut, compactRightX, y + 10);
        g.DrawString($"{curFt:F1} ms  ·  {_snap.SessionClips}s / {_snap.TotalClips} clips", _fSmall, mut, compactRightX, y + 28);

        var sparkRect = new Rectangle(x + w - 102, y + 10, 92, 36);
        DrawSparkline(g, sparkRect);
    }

    private int DrawFpsGraphModule(Graphics g, int x, int y, int w)
    {
        int h = 128;
        var card = new Rectangle(x, y, w, h);
        DrawCard(g, card);

        bool usingCachedRtss =
            _snap.Rtss == null &&
            _lastRtss != null &&
            !string.IsNullOrEmpty(_snap.ActiveProcess) &&
            (DateTime.UtcNow - _lastRtssAtUtc).TotalMinutes < 5;
        var activeRtss = _snap.Rtss ?? (usingCachedRtss ? _lastRtss : null);

        double curFps = activeRtss?.Fps ?? _snap.ObsFps;
        double curFt = activeRtss?.FrameTimeMs ?? _snap.ObsFrameTimeMs;

        // Compute stats over rolling history
        double avgFps = 0;
        double low1Fps = 0;
        double? avgRecOn = null;
        double? avgRecOff = null;

        if (_history.Count > 0)
        {
            avgFps = _history.Average(s => s.Fps);
            var sorted = _history.Select(s => s.Fps).OrderBy(v => v).ToArray();
            int idx1 = Math.Max(0, (int)Math.Floor(sorted.Length * 0.05));
            low1Fps = sorted[idx1];

            var onList = _history.Where(s => s.RecordingActive).Select(s => s.Fps).ToList();
            var offList = _history.Where(s => !s.RecordingActive).Select(s => s.Fps).ToList();
            if (onList.Count >= 2) avgRecOn = onList.Average();
            if (offList.Count >= 2) avgRecOff = offList.Average();
        }

        using var txt = new SolidBrush(ColText);
        using var mut = new SolidBrush(ColMuted);
        using var dim = new SolidBrush(ColDim);

        bool isLiveEtw = _snap.Rtss != null && string.Equals(_snap.Rtss.Source, "etw", StringComparison.OrdinalIgnoreCase);
        bool isCachedEtw = usingCachedRtss && _lastRtss != null && string.Equals(_lastRtss.Source, "etw", StringComparison.OrdinalIgnoreCase);
        string heroStr = curFps > 0.1 ? $"{curFps:F0}" : "--";
        g.DrawString(heroStr, _fHero, txt, x + 10, y + 6);
        float heroW = g.MeasureString(heroStr, _fHero).Width;
        string unitTag = _snap.Rtss != null
            ? (isLiveEtw ? "FPS · ETW" : "GAME FPS")
            : usingCachedRtss
                ? (isCachedEtw ? "LAST · ETW" : "LAST GAME")
                : "OBS";
        using (var unitBrush = new SolidBrush(_snap.Rtss != null ? ColGreen : (usingCachedRtss ? ColAmber : ColMuted)))
        {
            g.DrawString(unitTag, _fBold, unitBrush, x + 10 + heroW, y + 11);
        }
        g.DrawString(curFt > 0.01 ? $"{curFt:F2} ms" : "waiting", _fMono, dim, x + 10 + heroW, y + 26);

        // Right-aligned source / 1-click Launch RTSS pill & AVG/LOW
        if (activeRtss == null && _snap.EtwPermissionRequired)
        {
            string srcTag = "ETW · Admin Needed";
            float srcW = g.MeasureString(srcTag, _fSmall).Width;
            using var srcBrush = new SolidBrush(ColAmber);
            g.DrawString(srcTag, _fSmall, srcBrush, x + w - srcW - 10, y + 8);
        }
        else if (activeRtss == null && _rtssInstalled && !_rtssRunning)
        {
            var rtssRect = new Rectangle(x + w - 92, y + 7, 82, 18);
            DrawActionButton(g, rtssRect, "Start RTSS", "launch_rtss", false);
        }
        else
        {
            bool rtssOw2Hint = _snap.RtssOw2Conflict && !HasActiveNotRecordingBanner();
            string srcTag = _snap.Rtss != null
                ? (isLiveEtw
                    ? $"ETW · {TrimLabel(_snap.Rtss.AppName, 16)}"
                    : (rtssOw2Hint
                        ? "RTSS · OW2 (exclude in RTSS)"
                        : $"RTSS · {TrimLabel(_snap.Rtss.AppName, 16)}"))
                : usingCachedRtss
                    ? (isCachedEtw ? "ETW · Alt-Tabbed" : "RTSS · Alt-Tabbed")
                    : (_snap.ObsConnected ? "OBS Capture" : "No Signal");
            float srcW = g.MeasureString(srcTag, _fSmall).Width;
            Color srcCol = _snap.Rtss != null
                ? (isLiveEtw ? ColGreen : (rtssOw2Hint ? ColAmber : ColBlue))
                : ColMuted;
            using var srcBrush = new SolidBrush(srcCol);
            g.DrawString(srcTag, _fSmall, srcBrush, x + w - srcW - 10, y + 8);
        }

        string statRow = _history.Count > 0
            ? $"AVG {avgFps:F0}   LOW {low1Fps:F0}"
            : "AVG --   LOW --";
        float stW = g.MeasureString(statRow, _fMono).Width;
        g.DrawString(statRow, _fMono, mut, x + w - stW - 10, y + 27);

        // Graph plot region
        var plot = new Rectangle(x + 10, y + 46, w - 20, 58);
        DrawSparkline(g, plot);

        // Footer comparison strip: Recording ON vs OFF live delta (or RTSS OW2 conflict warning)
        string footer;
        Color footerColor = ColMuted;
        if (_snap.RtssOw2Conflict && !HasActiveNotRecordingBanner())
        {
            footer = "RTSS hooked OW2 — disable OW2 in RTSS to prevent Alt-Tab freeze";
            footerColor = ColAmber;
        }
        else if (avgRecOn.HasValue && avgRecOff.HasValue && avgRecOff.Value > 1)
        {
            double pct = ((avgRecOn.Value - avgRecOff.Value) / avgRecOff.Value) * 100.0;
            footer = $"REC ON {avgRecOn.Value:F0} fps  vs  OFF {avgRecOff.Value:F0} fps  ({pct:+0.0;-0.0;0.0}%)";
        }
        else if (avgRecOn.HasValue)
        {
            footer = $"REC ON avg {avgRecOn.Value:F0} fps  ·  Red = Recording  ·  Green = Idle";
        }
        else if (_snap.Rtss == null && _snap.EtwPermissionRequired)
        {
            footer = "DXGI ETW needs Admin or Performance Log Users group";
        }
        else if (_snap.Rtss == null)
        {
            footer = _rtssRunning && !string.IsNullOrEmpty(_snap.ActiveProcess)
                ? "Waiting for game FPS via DXGI ETW (anti-cheat safe)..."
                : "Click 'Start RTSS' above for live 320 Hz OW2 game FPS";
        }
        else
        {
            footer = "Red = Recording ON  ·  Green = Recording OFF";
        }
        using var footerBrush = new SolidBrush(footerColor);
        g.DrawString(footer, _fSmall, footerBrush, x + 10, y + 108);

        return y + h;
    }

    private void DrawSparkline(Graphics g, Rectangle plot)
    {
        using (var pBg = new SolidBrush(Color.FromArgb(255, 14, 16, 20)))
        using (var pPen = new Pen(Color.FromArgb(255, 34, 39, 49), 1f))
        using (var path = CreateRoundedRect(plot, 6))
        {
            g.FillPath(pBg, path);
            g.DrawPath(pPen, path);
        }

        // Subtle mid grid line
        using (var gridPen = new Pen(Color.FromArgb(30, 255, 255, 255), 1f) { DashStyle = DashStyle.Dot })
        {
            g.DrawLine(gridPen, plot.Left + 4, plot.Top + plot.Height / 2, plot.Right - 4, plot.Top + plot.Height / 2);
        }

        if (_history.Count < 2)
        {
            using var dim = new SolidBrush(ColDim);
            g.DrawString("Collecting live samples...", _fSmall, dim, plot.Left + 10, plot.Top + plot.Height / 2 - 7);
            return;
        }

        double rawMin = _history.Min(s => s.Fps);
        double rawMax = _history.Max(s => s.Fps);
        double minV = Math.Max(0, Math.Floor(rawMin * 0.85));
        double maxV = Math.Max(minV + 20, Math.Ceiling(rawMax * 1.1));
        double span = maxV - minV;

        float dx = (float)(plot.Width - 10) / Math.Max(1, HistoryCapacity - 1);
        int startIdx = HistoryCapacity - _history.Count;

        for (int i = 1; i < _history.Count; i++)
        {
            var a = _history[i - 1];
            var b = _history[i];
            float x1 = plot.Left + 5 + (startIdx + i - 1) * dx;
            float x2 = plot.Left + 5 + (startIdx + i) * dx;
            float y1 = plot.Bottom - 5 - (float)((a.Fps - minV) / span) * (plot.Height - 10);
            float y2 = plot.Bottom - 5 - (float)((b.Fps - minV) / span) * (plot.Height - 10);

            Color segCol = b.RecordingActive ? ColRed : ColGreen;
            using var fillBrush = new SolidBrush(Color.FromArgb(32, segCol));
            g.FillPolygon(fillBrush, new[]
            {
                new PointF(x1, y1),
                new PointF(x2, y2),
                new PointF(x2, plot.Bottom - 2),
                new PointF(x1, plot.Bottom - 2)
            });

            using var linePen = new Pen(segCol, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(linePen, x1, y1, x2, y2);
        }

        // Scale labels
        using var scaleBrush = new SolidBrush(ColDim);
        g.DrawString($"{maxV:F0}", _fSmall, scaleBrush, plot.Left + 5, plot.Top + 2);
        g.DrawString($"{minV:F0}", _fSmall, scaleBrush, plot.Left + 5, plot.Bottom - 14);
    }

    private int DrawCaptureStatsModule(Graphics g, int x, int y, int w)
    {
        int h = 52;
        int gap = 6;
        int tileW = (w - gap * 3) / 4;

        string modeVal = _snap.Mode switch
        {
            "full_match" => "Full Match",
            "session_continuous" => "Continuous",
            _ => "Replay"
        };
        string lagVal = $"{Math.Max(_snap.RenderLagPct, _snap.EncodeLagPct):F2}%";
        Color lagCol = Math.Max(_snap.RenderLagPct, _snap.EncodeLagPct) >= 1.0 ? ColAmber : ColGreen;
        string obsFpsVal = _snap.ObsFps > 0.1 ? $"OBS {_snap.ObsFps:F0}" : "Auto";

        var (samples, drops, _, logActive) = _perfLogger.GetCompactStats();
        string logVal = drops > 0 ? $"{drops} drops" : (logActive ? $"1Hz ({samples})" : "Armed");
        Color logCol = drops > 0 ? ColRed : (logActive ? ColGreen : ColMuted);

        DrawStatTile(g, new Rectangle(x, y, tileW, h), "MODE", modeVal, ColText);
        DrawStatTile(g, new Rectangle(x + (tileW + gap), y, tileW, h), "OBS FPS", obsFpsVal, ColText);
        DrawStatTile(g, new Rectangle(x + (tileW + gap) * 2, y, tileW, h), "OBS LAG", lagVal, lagCol);
        DrawStatTile(g, new Rectangle(x + (tileW + gap) * 3, y, tileW, h), "PERF LOG", logVal, logCol);

        return y + h;
    }

    private int DrawAudioModule(Graphics g, int x, int y, int w)
    {
        int h = 58;
        var card = new Rectangle(x, y, w, h);
        DrawCard(g, card);

        using var mut = new SolidBrush(ColMuted);
        using var txt = new SolidBrush(ColText);
        g.DrawString("AUDIO TRACKS", _fSmall, mut, x + 10, y + 7);

        var tracks = _snap.AudioTracks.Count > 0
            ? _snap.AudioTracks.Take(3).ToList()
            : new List<AudioTrackLevel>
            {
                new() { Name = "Game", PeakDb = -100 },
                new() { Name = "Discord", PeakDb = -100 },
                new() { Name = "Mic", PeakDb = -100 }
            };

        int gap = 8;
        int colW = (w - 20 - gap * (tracks.Count - 1)) / tracks.Count;
        for (int i = 0; i < tracks.Count; i++)
        {
            var tr = tracks[i];
            int cx = x + 10 + i * (colW + gap);
            int cy = y + 23;
            double pct = Math.Clamp((tr.PeakDb + 80.0) / 80.0, 0.0, 1.0);
            bool active = tr.PeakDb > -75;

            g.DrawString(tr.Name, _fSmall, txt, cx, cy);
            string dbStr = active ? $"{tr.PeakDb:F0}dB" : "quiet";
            float dbW = g.MeasureString(dbStr, _fSmall).Width;
            g.DrawString(dbStr, _fSmall, mut, cx + colW - dbW, cy);

            var barBg = new Rectangle(cx, cy + 16, colW, 6);
            using (var bg = new SolidBrush(Color.FromArgb(255, 14, 16, 20)))
            using (var p = CreateRoundedRect(barBg, 3))
            {
                g.FillPath(bg, p);
            }
            int fillW = (int)Math.Round(colW * pct);
            if (fillW >= 3)
            {
                var barFill = new Rectangle(cx, cy + 16, fillW, 6);
                Color barCol = tr.PeakDb > -6 ? ColRed : (active ? ColGreen : ColDim);
                using var fb = new SolidBrush(barCol);
                using var fp = CreateRoundedRect(barFill, 3);
                g.FillPath(fb, fp);
            }
        }

        return y + h;
    }

    private int DrawSessionModule(Graphics g, int x, int y, int w)
    {
        int h = 46;
        var card = new Rectangle(x, y, w, h);
        DrawCard(g, card);

        using var txt = new SolidBrush(ColText);
        using var mut = new SolidBrush(ColMuted);

        string leftTop = $"Clips: {_snap.TotalClips} total ({_snap.SessionClips} session)";
        string rightTop = $"{_snap.UsedGb:F1} / {_snap.MaxStorageGb:F0} GB";
        g.DrawString(leftTop, _fBold, txt, x + 10, y + 7);
        float rw = g.MeasureString(rightTop, _fMono).Width;
        g.DrawString(rightTop, _fMono, mut, x + w - rw - 10, y + 8);

        string latest;
        Color latestCol = ColMuted;
        if (_snap.LastVocalAtUtc.HasValue &&
            (DateTime.UtcNow - _snap.LastVocalAtUtc.Value).TotalSeconds < 45 &&
            !string.IsNullOrWhiteSpace(_snap.LastVocalLabel))
        {
            latest = $"Vocal: {_snap.LastVocalLabel}";
            latestCol = _snap.LastVocalKind == "laugh"
                ? ColAmber
                : _snap.LastVocalKind == "rage"
                    ? ColRed
                    : ColBlue;
        }
        else if (!string.IsNullOrWhiteSpace(_snap.LatestClipTitle))
        {
            latest = $"Last: {TrimLabel(_snap.LatestClipTitle!, 30)}{(_snap.LatestClipMb.HasValue ? $" ({_snap.LatestClipMb.Value:F0} MB)" : "")}";
        }
        else
        {
            latest = "Ready — F8 Replay · F9 Record · F10 Bookmark";
        }
        using var latestBrush = new SolidBrush(latestCol);
        g.DrawString(latest, _fSmall, latestBrush, x + 10, y + 25);

        return y + h;
    }

    private async Task ToggleAlertChannelAsync(string channel)
    {
        bool nextNtfy = _snap.AlertMasterEnabled && _snap.NtfyEnabled;
        bool nextDiscord = _snap.AlertMasterEnabled && _snap.DiscordEnabled;
        if (channel == "ntfy") nextNtfy = !nextNtfy;
        else if (channel == "discord") nextDiscord = !nextDiscord;

        // Optimistic immediate repaint on UI thread
        _snap.AlertMasterEnabled = nextNtfy || nextDiscord;
        _snap.NtfyEnabled = nextNtfy;
        _snap.DiscordEnabled = nextDiscord;
        Invalidate();

        try
        {
            string payload = channel == "ntfy"
                ? $"{{\"ntfyEnabled\":{(nextNtfy ? "true" : "false")}}}"
                : $"{{\"discordEnabled\":{(nextDiscord ? "true" : "false")}}}";
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            await WidgetHttp.PostAsync($"{_telemetry.BaseUrl}/api/alerts/channels", content);
        }
        catch
        {
            // Next telemetry poll reconciles state automatically
        }
    }

    private void CycleFpsTrackerMode()
    {
        string next = _prefs.TelemetryMode switch
        {
            "zero_impact" => "live_metrics",
            "live_metrics" => "monitor_and_store",
            _ => "zero_impact"
        };
        _prefs.TelemetryMode = next;
        _prefs.Save(_prefsPath);
        _prefsLastWriteUtc = File.Exists(_prefsPath) ? File.GetLastWriteTimeUtc(_prefsPath) : DateTime.UtcNow;
        _telemetry.SetTelemetryMode(next);
        RefreshLayoutHeight();
        SyncVisibilityForGameState(_lastKnownGameRunning);
    }

    private async Task RehookCaptureAsync()
    {
        try
        {
            using var content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var resp = await WidgetHttp.PostAsync($"{_telemetry.BaseUrl}/api/capture/rehook", content).ConfigureAwait(false);
            _telemetry.ForceRefreshSlowPoll();
            await _telemetry.PollOnceAsync().ConfigureAwait(false);
            if (!IsDisposed && IsHandleCreated)
            {
                try
                {
                    BeginInvoke(() =>
                    {
                        if (IsDisposed) return;
                        _statusFeedbackText = resp.IsSuccessStatusCode
                            ? "Re-hook requested — refreshing capture…"
                            : "Re-hook failed — open Studio to check OBS";
                        _statusFeedbackUntilUtc = DateTime.UtcNow.AddSeconds(3);
                        if (Visible) Invalidate();
                    });
                }
                catch { }
            }
        }
        catch
        {
            if (!IsDisposed && IsHandleCreated)
            {
                try
                {
                    BeginInvoke(() =>
                    {
                        if (IsDisposed) return;
                        _statusFeedbackText = "Could not reach controller to re-hook";
                        _statusFeedbackUntilUtc = DateTime.UtcNow.AddSeconds(3);
                        if (Visible) Invalidate();
                    });
                }
                catch { }
            }
        }
    }

    private async Task SendControlAsync(HttpMethod method, string path, string json)
    {
        try
        {
            using var req = new HttpRequestMessage(method, $"{_telemetry.BaseUrl}{path}")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            using var resp = await WidgetHttp.SendAsync(req).ConfigureAwait(false);
        }
        catch
        {
            // Next throttled poll reconciles state
        }
        _telemetry.InvalidateControlState();
    }

    private Task ToggleUltraModeAsync()
    {
        bool next = !_snap.UltraGamingMode;
        _snap.UltraGamingMode = next; // optimistic
        Invalidate();
        return Task.Run(() => SendControlAsync(HttpMethod.Patch, "/api/settings", $"{{\"maxFpsSuspendOcrInMatch\":{(next ? "true" : "false")}}}"));
    }

    private Task ToggleWebcamAsync()
    {
        if (_camTogglePending) return Task.CompletedTask;
        bool next = !_snap.WebcamEnabled;
        _camTogglePending = true;
        Invalidate();
        return Task.Run(async () =>
        {
            try
            {
                await SendControlAsync(HttpMethod.Post, "/api/capture/av/webcam", $"{{\"enabled\":{(next ? "true" : "false")}}}").ConfigureAwait(false);
                _telemetry.ForceRefreshSlowPoll();
                await _telemetry.PollOnceAsync().ConfigureAwait(false);
            }
            catch
            {
                // Keep widget responsive; next telemetry poll reconciles state
            }
            finally
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    try
                    {
                        BeginInvoke(() =>
                        {
                            _camTogglePending = false;
                            if (!IsDisposed && Visible) Invalidate();
                        });
                    }
                    catch
                    {
                        _camTogglePending = false;
                    }
                }
                else
                {
                    _camTogglePending = false;
                }
            }
        });
    }

    private Task CycleCaptureModeAsync()
    {
        string next = _snap.CaptureMode switch
        {
            "competitive_replay" => "full_match",
            "full_match" => "session_continuous",
            _ => "competitive_replay"
        };
        _snap.CaptureMode = next;
        _snap.Mode = next;
        Invalidate();
        return Task.Run(() => SendControlAsync(HttpMethod.Post, "/api/capture/mode", $"{{\"mode\":\"{next}\"}}"));
    }

    private Task CycleQualityPresetAsync()
    {
        string next = _snap.QualityPreset switch
        {
            "ultra_light_0fps" => "balanced",
            "balanced" => "high",
            _ => "ultra_light_0fps"
        };
        _snap.QualityPreset = next;
        Invalidate();
        return Task.Run(async () =>
        {
            await SendControlAsync(HttpMethod.Post, "/api/capture/video-settings", $"{{\"qualityPreset\":\"{next}\"}}").ConfigureAwait(false);
            _telemetry.ForceRefreshSlowPoll();
        });
    }

    /// <summary>3x2 mid-game control grid (82px): Capture mode, Primary action (Save Clip / Start-Stop Rec), Webcam, FPS telemetry log, Ultra FPS, Quality preset.</summary>
    private void DrawMidGameControls(Graphics g, int x, int y, int w)
    {
        int gap = 6, rowGap = 5, pillH = 24;
        int pillW = (w - gap) / 2;
        int row2 = y + pillH + rowGap;
        int row3 = row2 + pillH + rowGap;

        string modeLabel = _snap.CaptureMode switch
        {
            "competitive_replay" => "Mode: F8 Clip",
            "session_continuous" => "Mode: Continuous",
            _ => "Mode: Full Match"
        };
        DrawAlertTogglePill(g, new Rectangle(x, y, pillW, pillH), modeLabel, "cycle_clip_mode", true, ColBlue);

        bool isReplayMode = string.Equals(_snap.CaptureMode, "competitive_replay", StringComparison.OrdinalIgnoreCase);
        if (isReplayMode)
        {
            DrawAlertTogglePill(g, new Rectangle(x + pillW + gap, y, pillW, pillH), "Save Clip (F8)", "save_replay", _snap.ReplayBufferActive, ColGreen);
        }
        else if (_snap.RecordingActive)
        {
            DrawAlertTogglePill(g, new Rectangle(x + pillW + gap, y, pillW, pillH), "Stop Rec (F9)", "toggle_rec", true, ColRed);
        }
        else
        {
            DrawAlertTogglePill(g, new Rectangle(x + pillW + gap, y, pillW, pillH), "Start Rec (F9)", "toggle_rec", true, ColGreen);
        }

        string camLabel;
        bool camActive;
        Color camInk;
        if (_camTogglePending)
        {
            camLabel = "… Cam";
            camActive = false;
            camInk = ColMuted;
        }
        else if (_snap.WebcamActuallyActive && _snap.ObsConnected)
        {
            camLabel = "● Cam LIVE";
            camActive = true;
            camInk = ColGreen;
        }
        else if (_snap.WebcamEnabled)
        {
            camLabel = "◐ Cam ARMED";
            camActive = true;
            camInk = ColAmber;
        }
        else
        {
            camLabel = "○ Cam OFF";
            camActive = false;
            camInk = ColMuted;
        }
        DrawAlertTogglePill(g, new Rectangle(x, row2, pillW, pillH), camLabel, "toggle_cam", camActive, camInk);

        bool watchOverride = _snap.DiagnosticWatchActive && _prefs.TelemetryMode != "monitor_and_store";
        string fpsLabel = watchOverride
            ? "FPS Log: Watch"
            : _prefs.TelemetryMode switch
            {
                "zero_impact" => "FPS Log: Off",
                "live_metrics" => "FPS Log: Live",
                _ => "FPS Log: Save"
            };
        DrawAlertTogglePill(g, new Rectangle(x + pillW + gap, row2, pillW, pillH), fpsLabel, "cycle_fps", !IsZeroImpact() || _snap.DiagnosticWatchActive, ColBlue);

        bool ultra = _snap.UltraGamingMode;
        DrawAlertTogglePill(g, new Rectangle(x, row3, pillW, pillH), ultra ? "Ultra FPS: ON" : "Ultra FPS: OFF", "toggle_ultra", true, ultra ? ColGreen : ColAmber);

        string qualLabel = _snap.QualityPreset switch
        {
            "balanced" => "Qual: Balanced",
            "high" => "Qual: High",
            "compact" => "Qual: Compact",
            "low" => "Qual: Low",
            _ => "Qual: Ultra-Light"
        };
        Color qualCol = _snap.QualityPreset switch
        {
            "balanced" => ColBlue,
            "high" => ColAmber,
            _ => ColGreen
        };
        DrawAlertTogglePill(g, new Rectangle(x + pillW + gap, row3, pillW, pillH), qualLabel, "cycle_quality", true, qualCol);
    }

    private void DrawQuickActionsModule(Graphics g, int x, int y, int w)
    {
        int h = 30;
        int gap = 6;
        int btnW = (w - gap * 3) / 4;

        DrawActionButton(g, new Rectangle(x, y, btnW, h), _snap.RecordingActive ? "Stop F9" : "Rec F9", "toggle_rec", _snap.RecordingActive);
        DrawActionButton(g, new Rectangle(x + (btnW + gap), y, btnW, h), "Clip F8", "save_replay", false);
        DrawActionButton(g, new Rectangle(x + (btnW + gap) * 2, y, btnW, h), "Mark F10", "bookmark", false);
        DrawActionButton(g, new Rectangle(x + (btnW + gap) * 3, y, btnW, h), "Studio ↗", "open_studio", false);

        // Row 2: Instant 1-click ntfy Phone Push & Discord channel session toggles
        int row2Y = y + h + 6;
        int pillH = 24;
        int pillW = (w - gap) / 2;
        bool ntfyActive = _snap.AlertMasterEnabled && _snap.NtfyEnabled;
        bool discordActive = _snap.AlertMasterEnabled && _snap.DiscordEnabled;
        DrawAlertTogglePill(g, new Rectangle(x, row2Y, pillW, pillH), ntfyActive ? "● Phone ntfy · ON" : "○ Phone ntfy · OFF", "toggle_ntfy", ntfyActive, ColGreen);
        DrawAlertTogglePill(g, new Rectangle(x + pillW + gap, row2Y, pillW, pillH), discordActive ? "● Discord · ON" : "○ Discord · OFF", "toggle_discord", discordActive, Color.FromArgb(255, 169, 184, 255));
    }

    private void DrawAlertTogglePill(Graphics g, Rectangle rect, string label, string actionId, bool active, Color activeInk)
    {
        _hitboxes.Add((rect, actionId));
        bool hovered = _hoveredAction == actionId;
        Color fill = active
            ? Color.FromArgb(36, activeInk.R, activeInk.G, activeInk.B)
            : (hovered ? Color.FromArgb(255, 44, 46, 52) : ColCard);
        Color border = active ? activeInk : (hovered ? ColBlue : ColBorder);
        Color ink = active ? activeInk : ColMuted;

        using var bg = new SolidBrush(fill);
        using var pen = new Pen(border, 1f);
        using var path = CreateRoundedRect(rect, 6);
        g.FillPath(bg, path);
        g.DrawPath(pen, path);

        using var brush = new SolidBrush(ink);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(label, _fSmall, brush, rect, sf);
    }

    private void DrawCard(Graphics g, Rectangle rect)
    {
        using var bg = new SolidBrush(ColCard);
        using var pen = new Pen(ColBorder, 1f);
        using var path = CreateRoundedRect(rect, 8);
        g.FillPath(bg, path);
        g.DrawPath(pen, path);
    }

    private void DrawStatTile(Graphics g, Rectangle rect, string label, string value, Color valueColor)
    {
        DrawCard(g, rect);
        using var mut = new SolidBrush(ColDim);
        using var val = new SolidBrush(valueColor);
        g.DrawString(label, _fSmall, mut, rect.X + 7, rect.Y + 7);
        g.DrawString(value, _fBold, val, rect.X + 7, rect.Y + 25);
    }

    private void DrawMiniButton(Graphics g, Rectangle rect, string glyph, string actionId)
    {
        _hitboxes.Add((rect, actionId));
        bool hover = _hoveredAction == actionId;
        using (var bg = new SolidBrush(hover ? Color.FromArgb(255, 42, 48, 60) : ColCard))
        using (var path = CreateRoundedRect(rect, 6))
        {
            g.FillPath(bg, path);
        }
        using var txt = new SolidBrush(hover ? ColText : ColMuted);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(glyph, _fBold, txt, rect, sf);
    }

    private void DrawActionButton(Graphics g, Rectangle rect, string label, string actionId, bool active)
    {
        _hitboxes.Add((rect, actionId));
        bool hover = _hoveredAction == actionId;
        Color fill = active
            ? ColRedSoft
            : (hover ? Color.FromArgb(255, 36, 42, 54) : ColCard);
        Color border = active ? ColRed : (hover ? ColBlue : ColBorder);

        using (var bg = new SolidBrush(fill))
        using (var pen = new Pen(border, 1f))
        using (var path = CreateRoundedRect(rect, 7))
        {
            g.FillPath(bg, path);
            g.DrawPath(pen, path);
        }
        using var txt = new SolidBrush(active ? Color.FromArgb(255, 254, 202, 202) : ColText);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(label, _fSmall, txt, rect, sf);
    }

    private string FormatMatchBadge()
    {
        if (string.IsNullOrWhiteSpace(_snap.ActiveProcess)) return "NO GAME";
        string timer = "";
        if (_stateStartedUtc.HasValue)
        {
            var el = DateTime.UtcNow - _stateStartedUtc.Value;
            timer = $" {(int)el.TotalMinutes:D2}:{el.Seconds:D2}";
        }
        // Only a controller-confirmed matchmaking search gets a QUEUE timer; plain menus never do.
        bool queueConfirmed = _snap.MatchState == "menu_or_queue"
            && string.Equals(_snap.QueuePhase, "searching", StringComparison.OrdinalIgnoreCase);
        if (queueConfirmed && _snap.QueueStartedUtc.HasValue)
        {
            var qel = DateTime.UtcNow - _snap.QueueStartedUtc.Value;
            if (qel < TimeSpan.Zero) qel = TimeSpan.Zero;
            timer = $" {(int)qel.TotalMinutes:D2}:{qel.Seconds:D2}";
        }
        return _snap.MatchState switch
        {
            "in_match" => $"IN MATCH{timer}",
            "match_ending" => "MATCH END",
            "practice_range" => "PRACTICE",
            "menu_or_queue" => queueConfirmed ? $"QUEUE{timer}" : "IN MENU",
            _ => TrimLabel(_snap.ActiveProcess.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).ToUpperInvariant(), 14)
        };
    }

    private static string ShortTrackName(string name)
    {
        if (name.Contains("Game", StringComparison.OrdinalIgnoreCase)) return "Game";
        if (name.Contains("Discord", StringComparison.OrdinalIgnoreCase)) return "Discord";
        if (name.Contains("Mic", StringComparison.OrdinalIgnoreCase)) return "Mic";
        return TrimLabel(name, 8);
    }

    private static string TrimLabel(string text, int maxLen)
    {
        if (text.Length <= maxLen) return text;
        return text[..(maxLen - 1)] + "…";
    }

    private static bool GetBool(JsonElement el, string prop, bool fallback = false) =>
        el.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : fallback;

    private static string GetStr(JsonElement el, string prop, string fallback) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? fallback)
            : fallback;

    private static string? GetNullableStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static double GetDouble(JsonElement el, string prop, double fallback = 0) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : fallback;

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _telemetry.SnapshotUpdated -= OnTelemetrySnapshotUpdated;
            _testPreviewTimer?.Stop();
            _testPreviewTimer?.Dispose();
            _fBold.Dispose();
            _fHero.Dispose();
            _fSmall.Dispose();
            _fMono.Dispose();
        }
        base.Dispose(disposing);
    }
}
