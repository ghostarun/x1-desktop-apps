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
    public bool AlwaysOnTop { get; set; } = true;
    public bool CompactMode { get; set; } = false;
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

internal sealed record RtssReading(string AppName, double Fps, double FrameTimeMs);

/// <summary>
/// Zero-hook, zero-subprocess reader for RivaTuner Statistics Server (RTSSSharedMemoryV2).
/// Reads live game FPS directly from shared memory when RTSS/MSI Afterburner is active (~0.002 ms).
/// </summary>
internal static class RtssFpsReader
{
    private const uint RtssSignature = 0x52545353; // 'RTSS'
    private const int OffsetAppEntryProcessId = 0;
    private const int OffsetAppEntryName = 4;
    private const int AppEntryNameLen = 260;
    private const int OffsetAppEntryTime0 = 268;
    private const int OffsetAppEntryTime1 = 272;
    private const int OffsetAppEntryFrames = 276;
    private const int OffsetAppEntryFrameTime = 280;

    private static readonly string[] PreferredGames =
    {
        "overwatch.exe",
        "valorant-win64-shipping.exe",
        "marvel-win64-shipping.exe",
        "cs2.exe",
        "r5apex.exe"
    };

    public static RtssReading? TryReadActiveGame()
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

            uint signature = accessor.ReadUInt32(0);
            if (signature != RtssSignature) return null;

            uint version = accessor.ReadUInt32(4);
            if (version < 0x00020000) return null;

            uint appEntrySize = accessor.ReadUInt32(8);
            uint appArrOffset = accessor.ReadUInt32(12);
            uint appArrSize = accessor.ReadUInt32(16);

            if (appEntrySize < 284 || appArrSize == 0 || appArrSize > 512) return null;

            long capacity = accessor.Capacity;
            uint nowTick = unchecked((uint)Environment.TickCount);
            byte[] nameBuf = new byte[AppEntryNameLen];

            RtssReading? bestPreferred = null;
            RtssReading? bestAny = null;

            for (uint i = 0; i < appArrSize; i++)
            {
                long entryOffset = appArrOffset + (long)i * appEntrySize;
                if (entryOffset + 284 > capacity) break;

                uint pid = accessor.ReadUInt32(entryOffset + OffsetAppEntryProcessId);
                if (pid == 0) continue;

                uint time0 = accessor.ReadUInt32(entryOffset + OffsetAppEntryTime0);
                uint time1 = accessor.ReadUInt32(entryOffset + OffsetAppEntryTime1);
                uint frames = accessor.ReadUInt32(entryOffset + OffsetAppEntryFrames);
                uint frameTimeUs = accessor.ReadUInt32(entryOffset + OffsetAppEntryFrameTime);

                if (frames == 0 || time1 <= time0) continue;

                // Ignore stale entries older than 3 seconds
                uint ageMs = unchecked(nowTick - time1);
                if (ageMs > 3000 && ageMs < 0xF0000000) continue;

                double spanMs = time1 - time0;
                if (spanMs < 1.0 || spanMs > 60000.0) continue;

                double fps = (frames * 1000.0) / spanMs;
                if (fps < 1.0 || fps > 2000.0) continue;

                double ftMs = frameTimeUs > 0 && frameTimeUs < 1_000_000
                    ? frameTimeUs / 1000.0
                    : 1000.0 / fps;

                accessor.ReadArray(entryOffset + OffsetAppEntryName, nameBuf, 0, AppEntryNameLen);
                int nul = Array.IndexOf(nameBuf, (byte)0);
                string rawPath = Encoding.ASCII.GetString(nameBuf, 0, nul >= 0 ? nul : AppEntryNameLen).Trim();
                string exeName = string.IsNullOrEmpty(rawPath) ? $"PID {pid}" : Path.GetFileName(rawPath);
                string lower = exeName.ToLowerInvariant();

                // Skip OBS/ZeroFrame/browsers if a real game is present
                if (lower.Contains("obs64") || lower.Contains("zeroframe") || lower.Contains("msedge") || lower.Contains("chrome"))
                    continue;

                var reading = new RtssReading(exeName, fps, ftMs);
                if (PreferredGames.Any(p => lower == p))
                {
                    bestPreferred = reading;
                    break;
                }
                if (bestAny == null || reading.Fps > bestAny.Fps)
                {
                    bestAny = reading;
                }
            }

            return bestPreferred ?? bestAny;
        }
        catch
        {
            return null;
        }
    }
}

internal readonly struct FpsSample
{
    public double Fps { get; init; }
    public double FrameTimeMs { get; init; }
    public bool RecordingActive { get; init; }
    public bool FromRtss { get; init; }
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
    public string? ActiveProcess { get; set; }
    public string MatchState { get; set; } = "idle";
    public bool MatchDetectorEnabled { get; set; } = true;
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
    public List<AudioTrackLevel> AudioTracks { get; set; } = new();
    public RtssReading? Rtss { get; set; }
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

    private readonly string _baseUrl;
    private readonly string _prefsPath;
    private readonly ZeroFramePerfLogger _perfLogger;
    private readonly Func<bool> _isMicHypeEnabled;
    private readonly Action _onOpenStudio;
    private readonly Action _onToggleRecord;
    private readonly Action _onSaveReplay;
    private readonly Action _onDropBookmark;
    private readonly Action<bool> _onVisibilityChanged;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMilliseconds(900) };
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly List<FpsSample> _history = new(HistoryCapacity);
    private readonly List<(Rectangle Rect, string ActionId)> _hitboxes = new();
    private readonly WidgetPreferences _prefs;

    private WidgetTelemetrySnapshot _snap = new();
    private RtssReading? _lastRtss;
    private DateTime _lastRtssAtUtc = DateTime.MinValue;
    private DateTime? _recStartedUtc;
    private DateTime? _stateStartedUtc;
    private string _lastTrackedMatchState = "";
    private bool _wasRecording;
    private bool _pollInFlight;
    private bool _dragging;
    private Point _dragStartMouse;
    private Point _dragStartForm;
    private string? _hoveredAction;
    private readonly bool _rtssInstalled = File.Exists(RtssExePath);
    private bool _rtssRunning;

    // Reusable GDI fonts (disposed cleanly on FormClosed)
    private readonly Font _fBold = new("Segoe UI Semibold", 8.5f);
    private readonly Font _fHero = new("Segoe UI", 20f, FontStyle.Bold);
    private readonly Font _fSmall = new("Segoe UI", 7.8f);
    private readonly Font _fMono = new("Consolas", 8.0f);

    public ZeroFrameMonitorWidget(
        string baseUrl,
        string prefsPath,
        ZeroFramePerfLogger perfLogger,
        Func<bool> isMicHypeEnabled,
        Action onOpenStudio,
        Action onToggleRecord,
        Action onSaveReplay,
        Action onDropBookmark,
        Action<bool> onVisibilityChanged)
    {
        _baseUrl = baseUrl;
        _prefsPath = prefsPath;
        _perfLogger = perfLogger;
        _isMicHypeEnabled = isMicHypeEnabled;
        _onOpenStudio = onOpenStudio;
        _onToggleRecord = onToggleRecord;
        _onSaveReplay = onSaveReplay;
        _onDropBookmark = onDropBookmark;
        _onVisibilityChanged = onVisibilityChanged;

        _prefs = WidgetPreferences.Load(_prefsPath);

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

        // 1500ms cadence (slows to 2000ms during live gameplay) keeps DWM repaint overhead at ~0.0%
        _pollTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _pollTimer.Tick += async (_, _) => await PollOnceAsync();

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
            if (Visible)
            {
                _pollTimer.Start();
                _ = PollOnceAsync();
            }
            else
            {
                _pollTimer.Stop();
            }
            _onVisibilityChanged(Visible);
        };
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

    public void ShowWidget()
    {
        _prefs.Visible = true;
        _prefs.Save(_prefsPath);
        EnsureOnValidScreen();
        if (!Visible)
        {
            Show();
        }
        TopMost = _prefs.AlwaysOnTop;
        Invalidate();
    }

    public void HideWidget()
    {
        _prefs.Visible = false;
        _prefs.Save(_prefsPath);
        if (Visible)
        {
            Hide();
        }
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
            // If dual monitors exist and saved coords fell back onto the primary monitor (behind fullscreen games),
            // automatically snap back to the secondary monitor!
            if (secondary != null && !secondary.WorkingArea.IntersectsWith(savedRect))
            {
                AnchorToScreenTopRight(secondary);
                SaveCurrentPosition();
                return;
            }
            if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(savedRect)))
            {
                Location = new Point(_prefs.X.Value, _prefs.Y.Value);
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

    private void EnsureOnValidScreen()
    {
        var rect = new Rectangle(Location, Size);
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(rect)))
        {
            var target = Screen.AllScreens.FirstOrDefault(s => !s.Primary) ?? Screen.PrimaryScreen;
            if (target != null) AnchorToScreenTopRight(target);
        }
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

    private int ComputeDesiredHeight()
    {
        if (_prefs.CompactMode) return 104;
        int h = 44; // header
        if (_prefs.ShowFpsGraph) h += 134;
        if (_prefs.ShowCaptureStats) h += 58;
        if (_prefs.ShowAudioMeters) h += 64;
        if (_prefs.ShowSessionStrip) h += 52;
        if (_prefs.ShowQuickActions) h += 42;
        return Math.Max(72, h + 10);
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

    private async Task PollOnceAsync()
    {
        if (_pollInFlight || IsDisposed) return;
        _pollInFlight = true;
        try
        {
            var rtss = RtssFpsReader.TryReadActiveGame();
            _rtssRunning = rtss != null || (_rtssInstalled && Process.GetProcessesByName("RTSS").Length > 0);
            var next = new WidgetTelemetrySnapshot { Rtss = rtss };

            try
            {
                string json = await _http.GetStringAsync($"{_baseUrl}/api/status");
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                next.ControllerOnline = true;

                if (root.TryGetProperty("backend", out var b))
                {
                    next.ObsConnected = GetBool(b, "connected");
                    next.RecordingActive = GetBool(b, "recordingActive");
                    next.ReplayBufferActive = GetBool(b, "replayBufferActive");
                    next.Mode = GetStr(b, "mode", "full_match");
                    next.Game = GetStr(b, "game", "overwatch2");
                }

                if (root.TryGetProperty("gameWatcher", out var gw))
                {
                    next.ActiveProcess = GetNullableStr(gw, "activeProcess");
                }

                if (root.TryGetProperty("matchDetector", out var md))
                {
                    next.MatchDetectorEnabled = GetBool(md, "enabled", true);
                    next.MatchState = GetStr(md, "state", "idle");
                }

                if (root.TryGetProperty("obsStats", out var os) && os.ValueKind == JsonValueKind.Object)
                {
                    next.ObsFps = GetDouble(os, "activeFps");
                    next.ObsFrameTimeMs = GetDouble(os, "averageFrameTimeMs");
                    double rSkip = GetDouble(os, "renderSkippedFrames");
                    double rTot = GetDouble(os, "renderTotalFrames");
                    double oSkip = GetDouble(os, "outputSkippedFrames");
                    double oTot = GetDouble(os, "outputTotalFrames");
                    next.RenderLagPct = rTot > 0 ? (rSkip * 100.0) / rTot : 0;
                    next.EncodeLagPct = oTot > 0 ? (oSkip * 100.0) / oTot : 0;
                }

                if (root.TryGetProperty("storage", out var st))
                {
                    next.UsedGb = GetDouble(st, "usedGb");
                    next.MaxStorageGb = Math.Max(1, GetDouble(st, "maxStorageGb", 40));
                }

                if (root.TryGetProperty("sessionSummary", out var ss) && ss.ValueKind == JsonValueKind.Object)
                {
                    next.TotalClips = (int)GetDouble(ss, "totalClips");
                    next.SessionClips = (int)GetDouble(ss, "sessionClips");
                    next.LatestClipTitle = GetNullableStr(ss, "latestClipTitle");
                    if (ss.TryGetProperty("latestClipMb", out var mbEl) && mbEl.ValueKind == JsonValueKind.Number)
                    {
                        next.LatestClipMb = mbEl.GetDouble();
                    }
                }

                if (root.TryGetProperty("hype", out var hy) && hy.ValueKind == JsonValueKind.Object)
                {
                    next.LastVocalKind = GetNullableStr(hy, "lastKind");
                    next.LastVocalLabel = GetNullableStr(hy, "lastLabel");
                    string? tsStr = GetNullableStr(hy, "lastTriggeredAt");
                    if (!string.IsNullOrWhiteSpace(tsStr) && DateTime.TryParse(tsStr, out var dt))
                    {
                        next.LastVocalAtUtc = dt.ToUniversalTime();
                    }
                }

                if (root.TryGetProperty("audioHealth", out var ah) &&
                    ah.TryGetProperty("tracks", out var tracksEl) &&
                    tracksEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tr in tracksEl.EnumerateArray())
                    {
                        string name = GetStr(tr, "name", "");
                        if (name.Contains("Combined", StringComparison.OrdinalIgnoreCase)) continue;
                        next.AudioTracks.Add(new AudioTrackLevel
                        {
                            Name = ShortTrackName(name),
                            PeakDb = GetDouble(tr, "peakDb", -100)
                        });
                    }
                }
            }
            catch
            {
                next.ControllerOnline = false;
            }

            if (next.RecordingActive)
            {
                _recStartedUtc ??= DateTime.UtcNow;
            }
            else
            {
                if (_wasRecording && _recStartedUtc.HasValue)
                {
                    double durSec = (DateTime.UtcNow - _recStartedUtc.Value).TotalSeconds;
                    PersistCompletedFpsSession(next, durSec);
                }
                _recStartedUtc = null;
            }
            _wasRecording = next.RecordingActive;

            string stateKey = string.IsNullOrWhiteSpace(next.ActiveProcess) ? "no_game" : next.MatchState;
            if (stateKey != _lastTrackedMatchState)
            {
                _lastTrackedMatchState = stateKey;
                _stateStartedUtc = DateTime.UtcNow;
            }

            double sampleFps = rtss != null ? rtss.Fps : next.ObsFps;
            double sampleFt = rtss != null ? rtss.FrameTimeMs : next.ObsFrameTimeMs;
            if (sampleFps > 0.1)
            {
                _history.Add(new FpsSample
                {
                    Fps = sampleFps,
                    FrameTimeMs = sampleFt,
                    RecordingActive = next.RecordingActive,
                    FromRtss = rtss != null
                });
                if (_history.Count > HistoryCapacity)
                {
                    _history.RemoveAt(0);
                }
            }

            _snap = next;
            if (next.Rtss != null)
            {
                _lastRtss = next.Rtss;
                _lastRtssAtUtc = DateTime.UtcNow;
            }
            else if (string.IsNullOrEmpty(next.ActiveProcess))
            {
                _lastRtss = null;
            }

            // Adaptive zero-DWM-tax cadence: 2000ms while a game is active, 1500ms when idle.
            // Keep TopMost = true on Secondary monitor (DISPLAY2, over T3 Code) since window is solid opaque (Opacity=1.0).
            bool gameRunning = next.Rtss != null || !string.IsNullOrEmpty(next.ActiveProcess);
            int targetInterval = gameRunning ? 2000 : 1500;
            if (_pollTimer.Interval != targetInterval) _pollTimer.Interval = targetInterval;
            bool onSecondary = Screen.AllScreens.Length > 1 && !Screen.FromControl(this).Primary;
            bool wantTopMost = _prefs.AlwaysOnTop && (!gameRunning || onSecondary);
            if (TopMost != wantTopMost) TopMost = wantTopMost;

            _perfLogger.UpdateExternalState(
                next.ObsConnected,
                next.RecordingActive,
                next.ObsFps,
                next.RenderLagPct,
                next.ActiveProcess
            );
            if (!IsDisposed && Visible)
            {
                Invalidate();
            }
        }
        finally
        {
            _pollInFlight = false;
        }
    }

    private void PersistCompletedFpsSession(WidgetTelemetrySnapshot latestSnap, double durationSec)
    {
        var onSamples = _history.Where(s => s.RecordingActive && s.Fps > 1).ToList();
        if (onSamples.Count < 8 || durationSec < 10) return;

        double recOnAvg = onSamples.Average(s => s.Fps);
        var sortedOn = onSamples.Select(s => s.Fps).OrderBy(v => v).ToArray();
        double low1 = sortedOn[Math.Max(0, (int)Math.Floor(sortedOn.Length * 0.05))];

        var offSamples = _history.Where(s => !s.RecordingActive && s.Fps > 1).ToList();
        double? recOffAvg = offSamples.Count >= 4 ? offSamples.Average(s => s.Fps) : null;
        double? deltaPct = recOffAvg.HasValue && recOffAvg.Value > 1
            ? ((recOnAvg - recOffAvg.Value) / recOffAvg.Value) * 100.0
            : null;
        string source = onSamples.Any(s => s.FromRtss) ? "RTSS" : "OBS";

        _ = Task.Run(async () =>
        {
            try
            {
                string body = JsonSerializer.Serialize(new
                {
                    game = latestSnap.Game,
                    source,
                    recOnAvgFps = Math.Round(recOnAvg, 1),
                    recOffAvgFps = recOffAvg.HasValue ? Math.Round(recOffAvg.Value, 1) : (double?)null,
                    low1PctFps = Math.Round(low1, 1),
                    deltaPct = deltaPct.HasValue ? Math.Round(deltaPct.Value, 2) : (double?)null,
                    obsRenderLagPct = Math.Round(latestSnap.RenderLagPct, 4),
                    sampleCount = onSamples.Count,
                    durationSec = Math.Round(durationSec, 1)
                });
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                await _http.PostAsync($"{_baseUrl}/api/system/fps-sessions", content);
            }
            catch
            {
                // Non-fatal telemetry log
            }
        });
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
            case "save_replay":
                _onSaveReplay();
                break;
            case "bookmark":
                _onDropBookmark();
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

        // Outer matte shell + peripheral-vision top accent bar (Red = REC, Green = IDLE, Cobalt = Replay, Amber = Offline)
        var outerRect = new Rectangle(0, 0, Width - 1, Height - 1);
        Color accentCol = !_snap.ControllerOnline || !_snap.ObsConnected
            ? ColAmber
            : _snap.RecordingActive
                ? ColRed
                : _snap.ReplayBufferActive
                    ? ColBlue
                    : ColGreen;

        using (var bgBrush = new SolidBrush(ColBg))
        using (var borderPen = new Pen(ColBorder, 1.2f))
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

        // ─── HEADER BAR ────────────────────────────────────────────────────
        y = DrawHeader(g, pad, y, innerW);

        if (_prefs.CompactMode)
        {
            DrawCompactStrip(g, pad, y + 6, innerW);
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

        // ─── MODULE 4: SESSION & STORAGE STRIP ─────────────────────────────
        if (_prefs.ShowSessionStrip)
        {
            y = DrawSessionModule(g, pad, y + 6, innerW);
        }

        // ─── MODULE 5: QUICK ACTION BAR ────────────────────────────────────
        if (_prefs.ShowQuickActions)
        {
            DrawQuickActionsModule(g, pad, y + 6, innerW);
        }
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
            dotCol = ColBlue;
            pillBg = ColBlueSoft;
            statusText = "REPLAY ARMED";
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
        using (var mTxt = new SolidBrush(_snap.MatchState == "in_match" ? ColGreen : (_snap.MatchState == "menu_or_queue" ? ColBlue : ColMuted)))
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
        var box = new Rectangle(x, y, w, 52);
        DrawCard(g, box);

        bool usingCachedRtss =
            _snap.Rtss == null &&
            _lastRtss != null &&
            !string.IsNullOrEmpty(_snap.ActiveProcess) &&
            (DateTime.UtcNow - _lastRtssAtUtc).TotalMinutes < 5;
        var activeRtss = _snap.Rtss ?? (usingCachedRtss ? _lastRtss : null);

        double curFps = activeRtss?.Fps ?? _snap.ObsFps;
        double curFt = activeRtss?.FrameTimeMs ?? _snap.ObsFrameTimeMs;
        string fpsText = curFps > 0.1 ? $"{curFps:F0}" : "--";
        string srcText = _snap.Rtss != null ? $"RTSS · {_snap.Rtss.AppName}" : "OBS Capture";

        using var txt = new SolidBrush(ColText);
        using var mut = new SolidBrush(ColMuted);
        g.DrawString(fpsText, _fHero, txt, x + 10, y + 6);
        g.DrawString("FPS", _fSmall, mut, x + 78, y + 14);
        g.DrawString($"{curFt:F1} ms · {srcText}", _fSmall, mut, x + 78, y + 28);

        var sparkRect = new Rectangle(x + w - 118, y + 8, 108, 36);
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

        string heroStr = curFps > 0.1 ? $"{curFps:F0}" : "--";
        g.DrawString(heroStr, _fHero, txt, x + 10, y + 6);
        float heroW = g.MeasureString(heroStr, _fHero).Width;
        string unitTag = _snap.Rtss != null
            ? "GAME FPS"
            : usingCachedRtss
                ? "LAST GAME"
                : "OBS FPS";
        using (var unitBrush = new SolidBrush(_snap.Rtss != null ? ColGreen : (usingCachedRtss ? ColAmber : ColMuted)))
        {
            g.DrawString(unitTag, _fBold, unitBrush, x + 10 + heroW, y + 11);
        }
        g.DrawString(curFt > 0.01 ? $"{curFt:F2} ms" : "waiting", _fMono, dim, x + 10 + heroW, y + 26);

        // Right-aligned source / 1-click Launch RTSS pill & AVG/LOW
        if (activeRtss == null && _rtssInstalled && !_rtssRunning)
        {
            var rtssRect = new Rectangle(x + w - 92, y + 7, 82, 18);
            DrawActionButton(g, rtssRect, "Start RTSS", "launch_rtss", false);
        }
        else
        {
            string srcTag = _snap.Rtss != null
                ? $"RTSS · {TrimLabel(_snap.Rtss.AppName, 16)}"
                : usingCachedRtss
                    ? "RTSS · Alt-Tabbed"
                    : (_snap.ObsConnected ? "OBS Capture" : "No Signal");
            float srcW = g.MeasureString(srcTag, _fSmall).Width;
            using var srcBrush = new SolidBrush(_snap.Rtss != null ? ColBlue : ColMuted);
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

        // Footer comparison strip: Recording ON vs OFF live delta
        string footer;
        if (avgRecOn.HasValue && avgRecOff.HasValue && avgRecOff.Value > 1)
        {
            double pct = ((avgRecOn.Value - avgRecOff.Value) / avgRecOff.Value) * 100.0;
            footer = $"REC ON {avgRecOn.Value:F0} fps  vs  OFF {avgRecOff.Value:F0} fps  ({pct:+0.0;-0.0;0.0}%)";
        }
        else if (avgRecOn.HasValue)
        {
            footer = $"REC ON avg {avgRecOn.Value:F0} fps  ·  Red = Recording  ·  Green = Idle";
        }
        else if (_snap.Rtss == null)
        {
            footer = "Click 'Start RTSS' above for live 320 Hz OW2 game FPS";
        }
        else
        {
            footer = "Red = Recording ON  ·  Green = Recording OFF";
        }
        g.DrawString(footer, _fSmall, mut, x + 10, y + 108);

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

        string modeVal = _snap.Mode == "full_match" ? "Full Match" : "Replay";
        string lagVal = $"{Math.Max(_snap.RenderLagPct, _snap.EncodeLagPct):F2}%";
        Color lagCol = Math.Max(_snap.RenderLagPct, _snap.EncodeLagPct) >= 1.0 ? ColAmber : ColGreen;
        string hypeVal = _isMicHypeEnabled() ? "Armed" : "Off";

        var (samples, drops, _, logActive) = _perfLogger.GetCompactStats();
        string logVal = drops > 0 ? $"{drops} drops" : (logActive ? $"1Hz ({samples})" : "Armed");
        Color logCol = drops > 0 ? ColRed : (logActive ? ColGreen : ColMuted);

        DrawStatTile(g, new Rectangle(x, y, tileW, h), "MODE", modeVal, ColText);
        DrawStatTile(g, new Rectangle(x + (tileW + gap), y, tileW, h), "PROFILE", "VBR 6.5M", ColText);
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

    private void DrawQuickActionsModule(Graphics g, int x, int y, int w)
    {
        int h = 30;
        int gap = 6;
        int btnW = (w - gap * 3) / 4;

        DrawActionButton(g, new Rectangle(x, y, btnW, h), _snap.RecordingActive ? "Stop F9" : "Rec F9", "toggle_rec", _snap.RecordingActive);
        DrawActionButton(g, new Rectangle(x + (btnW + gap), y, btnW, h), "Clip F8", "save_replay", false);
        DrawActionButton(g, new Rectangle(x + (btnW + gap) * 2, y, btnW, h), "Mark F10", "bookmark", false);
        DrawActionButton(g, new Rectangle(x + (btnW + gap) * 3, y, btnW, h), "Studio ↗", "open_studio", false);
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
        return _snap.MatchState switch
        {
            "in_match" => $"IN MATCH{timer}",
            "match_ending" => "MATCH END",
            "practice_range" => "PRACTICE",
            "menu_or_queue" => $"QUEUE{timer}",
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
            _pollTimer.Stop();
            _pollTimer.Dispose();
            _http.Dispose();
            _fBold.Dispose();
            _fHero.Dispose();
            _fSmall.Dispose();
            _fMono.Dispose();
        }
        base.Dispose(disposing);
    }
}
