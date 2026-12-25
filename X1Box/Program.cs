using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace X1Box;

internal static class Program
{
    private const string MutexName = "Local\\X1Box_SingleInstance";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "X1Box";
    private const string LegacyRunValueName = "SonarSwitch";
    public const string AppVersion = "2.3.1";

    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => AppConfig.Log($"UI exception: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppConfig.Log($"Unhandled exception: {e.ExceptionObject}");

        var config = AppConfig.Load();

        if (args.Length > 0)
        {
            string cmd = args[0].ToLowerInvariant();
            if (cmd is "--status" or "--check" or "--toggle" or "--check-hotkey" or "--list-devices" or "--battery")
            {
                return RunCli(cmd, config);
            }
        }

        using var mutex = new Mutex(true, MutexName, out bool isNew);
        if (!isNew)
        {
            AppConfig.Log("Another instance is already running; exiting.");
            return 0;
        }

        AppConfig.Log($"Starting X1Box v{AppVersion} (PID {Environment.ProcessId})");
        ApplicationConfiguration.Initialize();
        using var ctx = new TrayAppContext(config);
        Application.Run(ctx);
        AppConfig.Log("X1Box exited cleanly.");
        return 0;
    }

    private static int RunCli(string cmd, AppConfig config)
    {
        using var sonar = new SonarClient();
        Directory.CreateDirectory(AppConfig.ConfigDir);

        if (cmd == "--check-hotkey")
        {
            var (ok, err) = HotkeyWindow.Probe(config.Hotkey);
            string msg = ok ? $"OK: {config.Hotkey} is free" : $"FAIL: {config.Hotkey} -> {err}";
            File.WriteAllText(Path.Combine(AppConfig.ConfigDir, "last-cli.txt"), msg + Environment.NewLine);
            Console.WriteLine(msg);
            return ok ? 0 : 1;
        }

        if (cmd == "--battery")
        {
            var hs = BatteryMonitor.ReadAsync().GetAwaiter().GetResult();
            var ms = RazerMouseMonitor.ReadAsync().GetAwaiter().GetResult();
            string batJson = JsonSerializer.Serialize(new
            {
                headset = new
                {
                    available = hs.Available,
                    online = hs.HeadsetOnline,
                    isCharging = hs.IsCharging,
                    percent = hs.HeadsetPercent,
                    dockPercent = hs.DockPercent,
                    rawDockLevel = hs.RawDockLevel,
                    dockState = hs.DockState,
                    statusByte = $"0x{hs.StatusByte:X2}",
                    rawStatusHex = hs.RawStatusHex,
                    error = hs.Error
                },
                mouse = new
                {
                    available = ms.Available,
                    device = ms.DeviceName,
                    mode = ms.Mode,
                    percent = ms.BatteryPercent,
                    raw = ms.RawBattery,
                    isCharging = ms.IsCharging,
                    dpiX = ms.DpiX,
                    dpiY = ms.DpiY,
                    pollingHz = ms.PollingHz,
                    error = ms.Error
                }
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(AppConfig.ConfigDir, "battery.json"), batJson);
            Console.WriteLine(batJson);
            return (hs.Available || ms.Available) ? 0 : 2;
        }

        var state = sonar.GetStateAsync().GetAwaiter().GetResult();
        if (cmd == "--list-devices")
        {
            var devices = state.Devices
                .Where(d => !d.IsVad)
                .OrderBy(d => d.DataFlow)
                .ThenBy(d => d.FriendlyName)
                .Select(d => new { d.DataFlow, d.State, d.FriendlyName, d.Id });
            string outJson = JsonSerializer.Serialize(new { connected = state.Connected, sonarUrl = state.SonarUrl, devices },
                new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(AppConfig.ConfigDir, "devices.json"), outJson);
            Console.WriteLine(outJson);
            return state.Connected ? 0 : 2;
        }

        if (state.Connected)
            config.AutoSeedIfNeeded(state);

        if (cmd == "--toggle")
        {
            if (!state.Connected)
            {
                File.WriteAllText(Path.Combine(AppConfig.ConfigDir, "last-cli.txt"), $"OFFLINE: {state.Error}");
                return 2;
            }
            string primaryId = config.ResolveDeviceId(config.PrimaryOutput, state, "render");
            string secondaryId = config.ResolveDeviceId(config.SecondaryOutput, state, "render");
            string current = state.GetChannelDevice("game");
            bool isPrimary = string.Equals(current, primaryId, StringComparison.OrdinalIgnoreCase);
            var target = isPrimary ? config.SecondaryOutput : config.PrimaryOutput;
            string targetId = isPrimary ? secondaryId : primaryId;

            if (string.IsNullOrWhiteSpace(targetId))
            {
                File.WriteAllText(Path.Combine(AppConfig.ConfigDir, "last-cli.txt"), "ERROR: Target output device is not configured.");
                return 1;
            }

            var (ok, err) = sonar.SetOutputDevicesAsync(config.OutputChannels, targetId).GetAwaiter().GetResult();
            state = sonar.GetStateAsync().GetAwaiter().GetResult();
            string msg = ok ? $"SWITCHED TO: {target.Label}" : $"ERROR: {err}";
            File.WriteAllText(Path.Combine(AppConfig.ConfigDir, "last-cli.txt"),
                msg + Environment.NewLine + JsonSerializer.Serialize(state.Redirections, new JsonSerializerOptions { WriteIndented = true }));
            return ok ? 0 : 1;
        }

        // --status / --check
        var (hkOk, hkErr) = HotkeyWindow.Probe(config.Hotkey);
        var batStatus = BatteryMonitor.ReadAsync().GetAwaiter().GetResult();
        var mouseStatus = RazerMouseMonitor.ReadAsync().GetAwaiter().GetResult();
        var summary = new
        {
            app = "X1Box",
            version = AppVersion,
            connected = state.Connected,
            sonarUrl = state.SonarUrl,
            error = state.Error,
            hotkey = config.Hotkey,
            hotkeyFree = hkOk,
            hotkeyError = hkErr,
            primaryOutput = config.PrimaryOutput.Label,
            secondaryOutput = config.SecondaryOutput.Label,
            primaryMic = config.PrimaryMic.Label,
            secondaryMic = config.SecondaryMic.Label,
            redirections = state.Redirections,
            micGuardEnabled = config.MicGuardEnabled,
            allowManualSecondaryMic = config.AllowManualSecondaryMic,
            floatingOsdEnabled = config.FloatingOsdEnabled,
            showBatteryOnTrayIcon = config.ShowBatteryOnTrayIcon,
            showMouseTrayIcon = config.ShowMouseTrayIcon,
            batteryAlertsEnabled = config.BatteryAlertsEnabled,
            mouseAlertsEnabled = config.MouseAlertsEnabled,
            autoSwitchOnHeadsetPowerOn = config.AutoSwitchOnHeadsetPowerOn,
            autoSwitchOnHeadsetPowerOff = config.AutoSwitchOnHeadsetPowerOff,
            headsetPowerPollIntervalSeconds = config.HeadsetPowerPollIntervalSeconds,
            headsetOfflineDebounceCount = config.HeadsetOfflineDebounceCount,
            headsetBattery = new
            {
                available = batStatus.Available,
                online = batStatus.HeadsetOnline,
                isCharging = batStatus.IsCharging,
                percent = batStatus.HeadsetPercent,
                dockPercent = batStatus.DockPercent,
                rawDockLevel = batStatus.RawDockLevel,
                dockState = batStatus.DockState,
                error = batStatus.Error
            },
            mouseBattery = new
            {
                available = mouseStatus.Available,
                device = mouseStatus.DeviceName,
                mode = mouseStatus.Mode,
                percent = mouseStatus.BatteryPercent,
                isCharging = mouseStatus.IsCharging,
                dpiX = mouseStatus.DpiX,
                dpiY = mouseStatus.DpiY,
                pollingHz = mouseStatus.PollingHz,
                error = mouseStatus.Error
            },
            startupEnabled = IsStartupEnabled()
        };
        string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(AppConfig.ConfigDir, "last-status.json"), json);
        Console.WriteLine(json);
        return state.Connected ? 0 : 2;
    }

    public static bool IsStartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartupEnabled(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
            if (enable)
            {
                string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (!string.IsNullOrWhiteSpace(exe))
                    key.SetValue(RunValueName, $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            AppConfig.Log($"SetStartupEnabled({enable}) failed: {ex.Message}");
        }
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private readonly AppConfig _config;
    private readonly SonarClient _sonar = new();
    private readonly HotkeyWindow _hotkey = new();
    private readonly OsdToastForm _osd = new();
    private readonly NotifyIcon _tray;
    private readonly NotifyIcon _mouseTray;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _batteryTimer;
    private readonly System.Windows.Forms.Timer _mouseTimer;

    private readonly ToolStripMenuItem _headerItem;
    private readonly ToolStripMenuItem _batteryItem;
    private readonly ToolStripMenuItem _mouseItem;
    private readonly ToolStripMenuItem _toggleItem;
    private readonly ToolStripMenuItem _primaryOutItem;
    private readonly ToolStripMenuItem _secondaryOutItem;
    private readonly ToolStripMenuItem _setPrimaryOutMenu;
    private readonly ToolStripMenuItem _setSecondaryOutMenu;
    private readonly ToolStripMenuItem _primaryMicItem;
    private readonly ToolStripMenuItem _secondaryMicItem;
    private readonly ToolStripMenuItem _setPrimaryMicMenu;
    private readonly ToolStripMenuItem _setSecondaryMicMenu;
    private readonly ToolStripMenuItem _blockedMicsMenu;
    private readonly ToolStripMenuItem _micGuardItem;
    private readonly ToolStripMenuItem _osdToggleItem;
    private readonly ToolStripMenuItem _batteryIconToggleItem;
    private readonly ToolStripMenuItem _batteryAlertsToggleItem;
    private readonly ToolStripMenuItem _autoSwitchOnItem;
    private readonly ToolStripMenuItem _autoSwitchOffItem;
    private readonly ToolStripMenuItem _mouseIconToggleItem;
    private readonly ToolStripMenuItem _mouseAlertsToggleItem;
    private readonly ToolStripMenuItem _notificationsItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly Dictionary<string, ToolStripMenuItem> _hotkeyItems = new(StringComparer.OrdinalIgnoreCase);

    private bool _busy;
    private bool _batteryBusy;
    private bool _mouseBusy;
    private SonarState _lastState = new();
    private BatterySnapshot _lastBattery = new();
    private MouseBatterySnapshot _lastMouse = new();
    private int? _lastAlertedThreshold;
    private int? _lastSeenHeadsetPercent;
    private bool? _lastHeadsetCharging;
    private int? _lastMouseAlertedThreshold;
    private bool _mouseFullNotified;
    private bool? _lastMouseCharging;
    private int? _lastDockPercent;
    private bool _dockFullNotified;
    private bool? _headsetOnlineState;
    private int _consecutiveOfflineReads;
    private bool _autoSwitchOnPending;
    private bool _autoSwitchOffPending;

    private Icon? _currentIcon;
    private (TrayIconKind Kind, int? Pct, bool Charging, bool ShowNum)? _currentIconKey;

    private Icon? _currentMouseIcon;
    private (int? Pct, bool Charging)? _currentMouseIconKey;

    public TrayAppContext(AppConfig config)
    {
        _config = config;

        _headerItem = new ToolStripMenuItem("X1Box — Connecting to Sonar...") { Enabled = false };
        _batteryItem = new ToolStripMenuItem("Headset: Reading Arctis Nova Pro...") { Enabled = false };
        _mouseItem = new ToolStripMenuItem("Mouse: Reading Viper V3 Pro...") { Enabled = false };
        _toggleItem = new ToolStripMenuItem($"⇄ Toggle Output  ({_config.Hotkey})", null, async (_, _) => await ToggleOutputAsync())
        {
            Font = new Font(Control.DefaultFont, FontStyle.Bold)
        };
        _primaryOutItem = new ToolStripMenuItem(DisplayLabel(_config.PrimaryOutput, "Primary Output (unset)"), null,
            async (_, _) => await SwitchOutputAsync(_config.PrimaryOutput));
        _secondaryOutItem = new ToolStripMenuItem(DisplayLabel(_config.SecondaryOutput, "Secondary Output (unset)"), null,
            async (_, _) => await SwitchOutputAsync(_config.SecondaryOutput));

        var configOutMenu = new ToolStripMenuItem("Configure Outputs");
        _setPrimaryOutMenu = new ToolStripMenuItem("Set Primary Output");
        _setSecondaryOutMenu = new ToolStripMenuItem("Set Secondary Output");
        configOutMenu.DropDownItems.AddRange([_setPrimaryOutMenu, _setSecondaryOutMenu]);

        var micMenu = new ToolStripMenuItem("Microphone");
        _primaryMicItem = new ToolStripMenuItem($"{DisplayLabel(_config.PrimaryMic, "Primary Mic (unset)")} (Primary)", null,
            async (_, _) => await SwitchMicAsync(_config.PrimaryMic, manualSecondary: false));
        _secondaryMicItem = new ToolStripMenuItem($"{DisplayLabel(_config.SecondaryMic, "Secondary Mic (unset)")} (Secondary)", null,
            async (_, _) => await SwitchMicAsync(_config.SecondaryMic, manualSecondary: true));
        _micGuardItem = new ToolStripMenuItem("Auto-guard Mic (block unwanted)", null, (_, _) =>
        {
            _config.MicGuardEnabled = !_config.MicGuardEnabled;
            _config.Save();
            UpdateMenuChecks();
            var _t = RefreshStateAsync(enforceMic: _config.MicGuardEnabled);
        });
        _setPrimaryMicMenu = new ToolStripMenuItem("Set Primary Mic");
        _setSecondaryMicMenu = new ToolStripMenuItem("Set Secondary Mic");
        _blockedMicsMenu = new ToolStripMenuItem("Blocked Mics");
        micMenu.DropDownItems.AddRange(
        [
            _primaryMicItem,
            _secondaryMicItem,
            new ToolStripSeparator(),
            _micGuardItem,
            new ToolStripSeparator(),
            _setPrimaryMicMenu,
            _setSecondaryMicMenu,
            _blockedMicsMenu
        ]);

        var hkMenu = new ToolStripMenuItem("Hotkey");
        foreach (string preset in HotkeyWindow.Presets)
        {
            string label = preset == "Pause" ? "Pause / Break" : preset;
            var item = new ToolStripMenuItem(label, null, (_, _) => ChangeHotkey(preset));
            _hotkeyItems[preset] = item;
            hkMenu.DropDownItems.Add(item);
        }

        var batteryMenu = new ToolStripMenuItem("Headset Battery");
        _batteryIconToggleItem = new ToolStripMenuItem("Show Headset % on tray icon", null, (_, _) =>
        {
            _config.ShowBatteryOnTrayIcon = !_config.ShowBatteryOnTrayIcon;
            _config.Save();
            ApplyUiState(_lastState);
        });
        _batteryAlertsToggleItem = new ToolStripMenuItem("Auto low-battery alerts", null, (_, _) =>
        {
            _config.BatteryAlertsEnabled = !_config.BatteryAlertsEnabled;
            _config.Save();
            UpdateMenuChecks();
        });
        _autoSwitchOnItem = new ToolStripMenuItem("Auto-switch to Headset on power-on", null, (_, _) =>
        {
            _config.AutoSwitchOnHeadsetPowerOn = !_config.AutoSwitchOnHeadsetPowerOn;
            if (!_config.AutoSwitchOnHeadsetPowerOn) _autoSwitchOnPending = false;
            _config.Save();
            UpdateMenuChecks();
        });
        _autoSwitchOffItem = new ToolStripMenuItem("Auto-switch to Speakers on power-off", null, (_, _) =>
        {
            _config.AutoSwitchOnHeadsetPowerOff = !_config.AutoSwitchOnHeadsetPowerOff;
            if (!_config.AutoSwitchOnHeadsetPowerOff) _autoSwitchOffPending = false;
            _config.Save();
            UpdateMenuChecks();
        });
        batteryMenu.DropDownItems.AddRange(
        [
            _batteryIconToggleItem,
            _batteryAlertsToggleItem,
            new ToolStripSeparator(),
            _autoSwitchOnItem,
            _autoSwitchOffItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Refresh Headset Now", null, async (_, _) => await RefreshBatteryAsync(allowAlerts: true)),
            new ToolStripMenuItem("Test Low-Battery Toast", null, (_, _) =>
            {
                string sub = FormatDockText(_lastBattery) is string d ? $"{d} · Swap battery soon!" : "Swap battery soon!";
                ShowOsd("LOW HEADSET BATTERY (TEST)", "Arctis Nova Pro Wireless · 13%", sub,
                    OsdAccent.BatteryLow, durationMs: 5500, batteryBadge: 13, forceOsd: true);
                if (_config.ShowNotifications)
                    _tray.ShowBalloonTip(5500, "LOW HEADSET BATTERY (TEST)", $"Arctis Nova Pro Wireless · 13% — {sub}", ToolTipIcon.Warning);
            })
        ]);

        var mouseMenu = new ToolStripMenuItem("Mouse (Viper V3 Pro)");
        _mouseIconToggleItem = new ToolStripMenuItem("Show Mouse % tray icon", null, (_, _) =>
        {
            _config.ShowMouseTrayIcon = !_config.ShowMouseTrayIcon;
            _config.Save();
            ApplyMouseUi();
        });
        _mouseAlertsToggleItem = new ToolStripMenuItem("Auto low-battery alerts", null, (_, _) =>
        {
            _config.MouseAlertsEnabled = !_config.MouseAlertsEnabled;
            _config.Save();
            UpdateMenuChecks();
        });
        mouseMenu.DropDownItems.AddRange(
        [
            _mouseIconToggleItem,
            _mouseAlertsToggleItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Refresh Mouse Now", null, async (_, _) => await RefreshMouseAsync(allowAlerts: true)),
            new ToolStripMenuItem("Show Mouse Status Toast", null, (_, _) => ShowMouseStatusOsd("VIPER V3 PRO")),
            new ToolStripMenuItem("Test Mouse Low-Battery Toast", null, (_, _) =>
                ShowOsd("LOW MOUSE BATTERY (TEST)", "Razer Viper V3 Pro · 12%",
                    "Plug in to charge soon!", OsdAccent.BatteryLow, durationMs: 5500, batteryBadge: 12, forceOsd: true))
        ]);

        _osdToggleItem = new ToolStripMenuItem("Floating OSD on switch", null, (_, _) =>
        {
            _config.FloatingOsdEnabled = !_config.FloatingOsdEnabled;
            _config.Save();
            UpdateMenuChecks();
        });

        _notificationsItem = new ToolStripMenuItem("Windows balloon fallback", null, (_, _) =>
        {
            _config.ShowNotifications = !_config.ShowNotifications;
            _config.Save();
            UpdateMenuChecks();
        });

        _startupItem = new ToolStripMenuItem("Start with Windows", null, (_, _) =>
        {
            bool next = !Program.IsStartupEnabled();
            Program.SetStartupEnabled(next);
            UpdateMenuChecks();
        });

        var menu = new ContextMenuStrip();
        menu.Opening += (_, _) => PopulateDevicePickers();
        menu.Items.AddRange(
        [
            _headerItem,
            _batteryItem,
            _mouseItem,
            new ToolStripSeparator(),
            _toggleItem,
            _primaryOutItem,
            _secondaryOutItem,
            new ToolStripSeparator(),
            configOutMenu,
            micMenu,
            batteryMenu,
            mouseMenu,
            hkMenu,
            _osdToggleItem,
            new ToolStripMenuItem("Test Floating Notification", null, (_, _) => ShowCurrentStateOsd("X1BOX STATUS")),
            _notificationsItem,
            _startupItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Refresh All", null, async (_, _) =>
            {
                await RefreshBatteryAsync(allowAlerts: false);
                await RefreshMouseAsync(allowAlerts: false);
                await RefreshStateAsync(enforceMic: true);
            }),
            new ToolStripMenuItem("Open Config Folder", null, (_, _) => OpenConfigFolder()),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitThread())
        ]);

        _currentIcon = IconFactory.Create(TrayIconKind.Offline);
        _currentIconKey = (TrayIconKind.Offline, null, false, false);

        _tray = new NotifyIcon
        {
            Icon = _currentIcon,
            Text = "X1Box — Connecting...",
            ContextMenuStrip = menu,
            Visible = true
        };

        _tray.MouseClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                await ToggleOutputAsync();
        };

        _currentMouseIcon = IconFactory.CreateMouse(null, false);
        _currentMouseIconKey = (null, false);

        _mouseTray = new NotifyIcon
        {
            Icon = _currentMouseIcon,
            Text = "X1Box · Viper V3 Pro — Reading...",
            ContextMenuStrip = menu,
            Visible = _config.ShowMouseTrayIcon
        };

        _mouseTray.MouseClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                await RefreshMouseAsync(allowAlerts: false);
                ShowMouseStatusOsd("VIPER V3 PRO");
            }
        };

        _hotkey.HotkeyPressed += async () => await ToggleOutputAsync();
        RegisterConfiguredHotkey(showToastOnFail: true);
        UpdateMenuChecks();

        _pollTimer = new System.Windows.Forms.Timer { Interval = _config.PollIntervalSeconds * 1000 };
        _pollTimer.Tick += async (_, _) => await RefreshStateAsync(enforceMic: true);
        _pollTimer.Start();

        _batteryTimer = new System.Windows.Forms.Timer { Interval = _config.HeadsetPowerPollIntervalSeconds * 1000 };
        _batteryTimer.Tick += async (_, _) => await RefreshBatteryAsync(allowAlerts: true);
        _batteryTimer.Start();

        _mouseTimer = new System.Windows.Forms.Timer { Interval = _config.MousePollIntervalSeconds * 1000 };
        _mouseTimer.Tick += async (_, _) => await RefreshMouseAsync(allowAlerts: true);
        _mouseTimer.Start();

        var _initBat = RefreshBatteryAsync(allowAlerts: true);
        var _initMouse = RefreshMouseAsync(allowAlerts: true);
        var _init = RefreshStateAsync(enforceMic: true);
    }

    private void PopulateDevicePickers()
    {
        _setPrimaryOutMenu.DropDownItems.Clear();
        _setSecondaryOutMenu.DropDownItems.Clear();
        _setPrimaryMicMenu.DropDownItems.Clear();
        _setSecondaryMicMenu.DropDownItems.Clear();
        _blockedMicsMenu.DropDownItems.Clear();

        if (!_lastState.Connected)
        {
            foreach (var m in new[] { _setPrimaryOutMenu, _setSecondaryOutMenu, _setPrimaryMicMenu, _setSecondaryMicMenu, _blockedMicsMenu })
                m.DropDownItems.Add(new ToolStripMenuItem("(Waiting for Sonar...)") { Enabled = false });
            return;
        }

        var renders = _lastState.Devices
            .Where(d => !d.IsVad && string.Equals(d.DataFlow, "render", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => string.Equals(d.State, "active", StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.FriendlyName)
            .ToList();

        var captures = _lastState.Devices
            .Where(d => !d.IsVad && string.Equals(d.DataFlow, "capture", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => string.Equals(d.State, "active", StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.FriendlyName)
            .ToList();

        foreach (var d in renders)
        {
            string label = string.Equals(d.State, "active", StringComparison.OrdinalIgnoreCase)
                ? d.FriendlyName
                : $"{d.FriendlyName} (offline)";

            var p = new ToolStripMenuItem(label, null, (_, _) =>
            {
                _config.PrimaryOutput = new OutputTarget { Label = d.FriendlyName, DeviceId = d.Id, MatchName = d.FriendlyName };
                _config.Save();
                ApplyUiState(_lastState);
                ShowOsd("PRIMARY OUTPUT SET", d.FriendlyName, FormatBatterySummary(_lastBattery), OsdAccent.Headphones);
            })
            {
                Checked = string.Equals(d.Id, _config.PrimaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase)
            };
            _setPrimaryOutMenu.DropDownItems.Add(p);

            var s = new ToolStripMenuItem(label, null, (_, _) =>
            {
                _config.SecondaryOutput = new OutputTarget { Label = d.FriendlyName, DeviceId = d.Id, MatchName = d.FriendlyName };
                _config.Save();
                ApplyUiState(_lastState);
                ShowOsd("SECONDARY OUTPUT SET", d.FriendlyName, FormatBatterySummary(_lastBattery), OsdAccent.Speakers);
            })
            {
                Checked = string.Equals(d.Id, _config.SecondaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase)
            };
            _setSecondaryOutMenu.DropDownItems.Add(s);
        }

        foreach (var d in captures)
        {
            string label = string.Equals(d.State, "active", StringComparison.OrdinalIgnoreCase)
                ? d.FriendlyName
                : $"{d.FriendlyName} (offline)";

            var pm = new ToolStripMenuItem(label, null, (_, _) =>
            {
                _config.PrimaryMic = new OutputTarget { Label = d.FriendlyName, DeviceId = d.Id, MatchName = d.FriendlyName };
                _config.AllowManualSecondaryMic = false;
                _config.Save();
                ApplyUiState(_lastState);
                ShowOsd("PRIMARY MIC SET", d.FriendlyName, "", OsdAccent.Mic);
            })
            {
                Checked = string.Equals(d.Id, _config.PrimaryMic.DeviceId, StringComparison.OrdinalIgnoreCase)
            };
            _setPrimaryMicMenu.DropDownItems.Add(pm);

            var sm = new ToolStripMenuItem(label, null, (_, _) =>
            {
                _config.SecondaryMic = new OutputTarget { Label = d.FriendlyName, DeviceId = d.Id, MatchName = d.FriendlyName };
                _config.Save();
                ApplyUiState(_lastState);
                ShowOsd("SECONDARY MIC SET", d.FriendlyName, "", OsdAccent.Mic);
            })
            {
                Checked = string.Equals(d.Id, _config.SecondaryMic.DeviceId, StringComparison.OrdinalIgnoreCase)
            };
            _setSecondaryMicMenu.DropDownItems.Add(sm);

            var bm = new ToolStripMenuItem(label, null, (_, _) =>
            {
                int idx = _config.BlockedMicIds.FindIndex(id => string.Equals(id, d.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                    _config.BlockedMicIds.RemoveAt(idx);
                else
                    _config.BlockedMicIds.Add(d.Id);
                _config.Save();
                var _t = RefreshStateAsync(enforceMic: true);
            })
            {
                Checked = _config.IsMicBlocked(d.Id, d.FriendlyName)
            };
            _blockedMicsMenu.DropDownItems.Add(bm);
        }
    }

    private void RegisterConfiguredHotkey(bool showToastOnFail)
    {
        var (ok, err) = _hotkey.Register(_config.Hotkey);
        if (!ok)
        {
            AppConfig.Log($"Hotkey registration failed: {err}");
            if (showToastOnFail)
                Notify("X1Box Hotkey", err ?? "Could not register hotkey.", ToolTipIcon.Warning);
        }
        else
        {
            AppConfig.Log($"Hotkey active: {_hotkey.ActiveHotkey}");
        }
        _toggleItem.Text = _config.Hotkey == "Disabled"
            ? "⇄ Toggle Output"
            : $"⇄ Toggle Output  ({_config.Hotkey})";
    }

    private void ChangeHotkey(string preset)
    {
        string previous = _config.Hotkey;
        var (ok, err) = _hotkey.Register(preset);
        if (!ok)
        {
            _hotkey.Register(previous);
            ShowOsd("HOTKEY IN USE", preset, err ?? "Already claimed by another app.", OsdAccent.Warning, durationMs: 2600);
            return;
        }
        _config.Hotkey = preset;
        _config.Save();
        UpdateMenuChecks();
        _toggleItem.Text = preset == "Disabled" ? "⇄ Toggle Output" : $"⇄ Toggle Output  ({preset})";
        ShowOsd("HOTKEY UPDATED", preset == "Disabled" ? "Disabled" : preset, "Output toggle shortcut", OsdAccent.Mic, durationMs: 1800);
    }

    private async Task ToggleOutputAsync()
    {
        if (_busy) return;
        _autoSwitchOnPending = false;
        _autoSwitchOffPending = false;
        _busy = true;
        try
        {
            var state = await _sonar.GetStateAsync();
            if (!state.Connected)
            {
                _lastState = state;
                ApplyUiState(state);
                ShowOsd("SONAR OFFLINE", "SteelSeries Sonar isn't ready", "Waiting for background service...", OsdAccent.Warning, durationMs: 2200);
                return;
            }

            _config.AutoSeedIfNeeded(state);
            string primaryId = _config.ResolveDeviceId(_config.PrimaryOutput, state, "render");
            string secondaryId = _config.ResolveDeviceId(_config.SecondaryOutput, state, "render");

            string currentGame = state.GetChannelDevice("game");
            bool onPrimary = string.Equals(currentGame, primaryId, StringComparison.OrdinalIgnoreCase);
            var target = onPrimary ? _config.SecondaryOutput : _config.PrimaryOutput;
            string targetId = onPrimary ? secondaryId : primaryId;

            if (string.IsNullOrWhiteSpace(targetId))
            {
                ShowOsd("SETUP NEEDED", "Configure outputs in tray menu", "Right-click tray → Configure Outputs", OsdAccent.Warning, durationMs: 2600);
                return;
            }

            await SwitchOutputCoreAsync(state, target, targetId, isPrimaryTarget: !onPrimary);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SwitchOutputAsync(OutputTarget target)
    {
        if (_busy) return;
        _autoSwitchOnPending = false;
        _autoSwitchOffPending = false;
        _busy = true;
        try
        {
            var state = await _sonar.GetStateAsync();
            if (!state.Connected)
            {
                ShowOsd("SONAR OFFLINE", "SteelSeries Sonar isn't ready", "Waiting for background service...", OsdAccent.Warning, durationMs: 2200);
                return;
            }
            string targetId = _config.ResolveDeviceId(target, state, "render");
            if (string.IsNullOrWhiteSpace(targetId))
            {
                ShowOsd("SETUP NEEDED", "Configure outputs in tray menu", "Right-click tray → Configure Outputs", OsdAccent.Warning, durationMs: 2600);
                return;
            }
            bool isPrimary = string.Equals(targetId, _config.PrimaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase);
            await SwitchOutputCoreAsync(state, target, targetId, isPrimaryTarget: isPrimary);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SwitchOutputCoreAsync(SonarState state, OutputTarget target, string targetId, bool isPrimaryTarget)
    {
        if (!state.IsDeviceActive(targetId))
        {
            AppConfig.Log($"Target inactive: {target.Label} ({targetId})");
            ShowOsd("DEVICE UNAVAILABLE", target.Label, "Disconnected or powered off", OsdAccent.Warning, durationMs: 2400);
            return;
        }

        var (ok, err) = await _sonar.SetOutputDevicesAsync(_config.OutputChannels, targetId);
        if (!ok)
        {
            AppConfig.Log($"Switch failed -> {target.Label}: {err}");
            ShowOsd("SWITCH FAILED", target.Label, err ?? "Sonar API error", OsdAccent.BatteryLow, durationMs: 2800);
            return;
        }

        AppConfig.Log($"Switched output -> {target.Label}");
        var after = await _sonar.GetStateAsync();
        if (after.Connected)
        {
            await EnforceMicGuardIfNeededAsync(after);
            after = await _sonar.GetStateAsync();
            _lastState = after;
            ApplyUiState(after);
        }

        string sub = FormatBatterySummary(_lastBattery);
        if (_lastMouse.Available && _lastMouse.BatteryPercent.HasValue)
        {
            string mPart = $"Mouse {_lastMouse.BatteryPercent}%{(_lastMouse.IsCharging ? "+" : "")}";
            sub = string.IsNullOrWhiteSpace(sub) ? mPart : $"{sub} · {mPart}";
        }
        if (string.IsNullOrWhiteSpace(sub))
            sub = $"Hotkey: {_config.Hotkey}";

        ShowOsd(
            kicker: "OUTPUT SWITCHED",
            title: target.Label,
            subtitle: sub,
            accent: isPrimaryTarget ? OsdAccent.Headphones : OsdAccent.Speakers,
            durationMs: _config.OsdDurationMs,
            batteryBadge: _lastBattery.HeadsetPercent,
            isCharging: _lastBattery.IsCharging
        );
    }

    private async Task SwitchMicAsync(OutputTarget mic, bool manualSecondary)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var state = await _sonar.GetStateAsync();
            if (!state.Connected)
            {
                ShowOsd("SONAR OFFLINE", "SteelSeries Sonar isn't ready", "", OsdAccent.Warning, durationMs: 2200);
                return;
            }
            string micId = _config.ResolveDeviceId(mic, state, "capture");
            if (string.IsNullOrWhiteSpace(micId))
            {
                ShowOsd("SETUP NEEDED", "Configure mic in tray menu", "Right-click tray → Microphone", OsdAccent.Warning, durationMs: 2400);
                return;
            }
            if (!state.IsDeviceActive(micId))
            {
                ShowOsd("MIC UNAVAILABLE", mic.Label, "Disconnected or powered off", OsdAccent.Warning, durationMs: 2200);
                return;
            }
            var (ok, err) = await _sonar.SetChannelDeviceAsync("mic", micId);
            if (!ok)
            {
                ShowOsd("MIC SWITCH FAILED", mic.Label, err ?? "Sonar API error", OsdAccent.BatteryLow, durationMs: 2400);
                return;
            }
            _config.AllowManualSecondaryMic = manualSecondary;
            _config.Save();
            AppConfig.Log($"Switched mic -> {mic.Label} (manualSecondary={manualSecondary})");
            var after = await _sonar.GetStateAsync();
            _lastState = after;
            ApplyUiState(after);
            ShowOsd("MIC SWITCHED", mic.Label, manualSecondary ? "Secondary (manual override)" : "Primary (guarded)", OsdAccent.Mic, durationMs: _config.OsdDurationMs);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task RefreshStateAsync(bool enforceMic)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var state = await _sonar.GetStateAsync();
            if (state.Connected)
            {
                _config.AutoSeedIfNeeded(state);
                if (enforceMic)
                {
                    bool rescued = await EnforceMicGuardIfNeededAsync(state);
                    if (rescued)
                        state = await _sonar.GetStateAsync();
                }
            }
            _lastState = state;
            ApplyUiState(state);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task RefreshBatteryAsync(bool allowAlerts)
    {
        if (_batteryBusy) return;
        _batteryBusy = true;
        try
        {
            var snap = await BatteryMonitor.ReadAsync();

            bool changed = snap.Available != _lastBattery.Available
                           || snap.HeadsetOnline != _lastBattery.HeadsetOnline
                           || snap.IsCharging != _lastBattery.IsCharging
                           || snap.HeadsetPercent != _lastBattery.HeadsetPercent
                           || snap.DockPercent != _lastBattery.DockPercent;

            // Preserve last good state on transient HID read timeouts instead of flickering.
            if (snap.Available && snap.Error == null)
            {
                _lastBattery = snap;

                if (snap.HeadsetOnline && snap.HeadsetPercent.HasValue)
                {
                    int pct = snap.HeadsetPercent.Value;
                    if (allowAlerts && _config.BatteryAlertsEnabled)
                        EvaluateHeadsetAlerts(snap, pct);
                    _lastSeenHeadsetPercent = pct;
                }

                if (allowAlerts && _config.BatteryAlertsEnabled && snap.DockPercent.HasValue)
                    EvaluateDockAlerts(snap);

                EvaluateHeadsetPowerEdge(snap);
            }
            else if (!_lastBattery.Available)
            {
                _lastBattery = snap;
            }

            if (changed || _autoSwitchOnPending || _autoSwitchOffPending)
                ApplyUiState(_lastState);

            if (_autoSwitchOnPending)
            {
                bool handled = await TryAutoSwitchOutputAsync(_config.PrimaryOutput, "HEADSET CONNECTED", isPrimaryTarget: true);
                if (handled) _autoSwitchOnPending = false;
            }
            else if (_autoSwitchOffPending)
            {
                bool handled = await TryAutoSwitchOutputAsync(_config.SecondaryOutput, "HEADSET OFF", isPrimaryTarget: false);
                if (handled) _autoSwitchOffPending = false;
            }
        }
        finally
        {
            _batteryBusy = false;
        }
    }

    private void EvaluateHeadsetPowerEdge(BatterySnapshot snap)
    {
        if (!snap.HeadsetOnline)
        {
            _consecutiveOfflineReads++;

            if (_headsetOnlineState == null && _consecutiveOfflineReads >= _config.HeadsetOfflineDebounceCount)
            {
                _headsetOnlineState = false;
                return;
            }

            if (_headsetOnlineState == true && _consecutiveOfflineReads >= _config.HeadsetOfflineDebounceCount)
            {
                _headsetOnlineState = false;
                _autoSwitchOnPending = false;
                AppConfig.Log($"Headset powered off / disconnected (autoSwitchOff={_config.AutoSwitchOnHeadsetPowerOff}).");
                if (_config.AutoSwitchOnHeadsetPowerOff)
                    _autoSwitchOffPending = true;
            }
            return;
        }

        // Headset reports online (0x08 wireless or 0x02 cable charging).
        _consecutiveOfflineReads = 0;

        if (_headsetOnlineState == null)
        {
            // Startup baseline: remember current state without unexpectedly overriding output.
            _headsetOnlineState = true;
            return;
        }

        if (_headsetOnlineState == false)
        {
            _headsetOnlineState = true;
            _autoSwitchOffPending = false;
            AppConfig.Log($"Headset powered on / connected (autoSwitchOn={_config.AutoSwitchOnHeadsetPowerOn}).");
            if (_config.AutoSwitchOnHeadsetPowerOn)
                _autoSwitchOnPending = true;
        }
    }

    private async Task<bool> TryAutoSwitchOutputAsync(OutputTarget target, string kicker, bool isPrimaryTarget)
    {
        if (_busy) return false;
        _busy = true;
        try
        {
            var state = await _sonar.GetStateAsync();
            if (!state.Connected)
                return false; // Retry on next tick (e.g. Windows boot race).

            _config.AutoSeedIfNeeded(state);
            string targetId = _config.ResolveDeviceId(target, state, "render");
            if (string.IsNullOrWhiteSpace(targetId) || !state.IsDeviceActive(targetId))
                return true; // Nothing valid to switch to; don't spin forever.

            string currentGame = state.GetChannelDevice("game");
            if (string.Equals(currentGame, targetId, StringComparison.OrdinalIgnoreCase))
                return true; // Already routed to target.

            var (ok, err) = await _sonar.SetOutputDevicesAsync(_config.OutputChannels, targetId);
            if (!ok)
            {
                AppConfig.Log($"Auto-switch failed -> {target.Label}: {err}");
                return false;
            }

            AppConfig.Log($"Auto-switched output -> {target.Label} ({kicker})");
            var after = await _sonar.GetStateAsync();
            if (after.Connected)
            {
                await EnforceMicGuardIfNeededAsync(after);
                after = await _sonar.GetStateAsync();
                _lastState = after;
                ApplyUiState(after);
            }

            string sub = FormatBatterySummary(_lastBattery);
            if (_lastMouse.Available && _lastMouse.BatteryPercent.HasValue)
            {
                string mPart = $"Mouse {_lastMouse.BatteryPercent}%{(_lastMouse.IsCharging ? "+" : "")}";
                sub = string.IsNullOrWhiteSpace(sub) ? mPart : $"{sub} · {mPart}";
            }

            ShowOsd(
                kicker: kicker,
                title: target.Label,
                subtitle: sub,
                accent: isPrimaryTarget ? OsdAccent.Headphones : OsdAccent.Speakers,
                durationMs: _config.OsdDurationMs,
                batteryBadge: _lastBattery.HeadsetPercent,
                isCharging: _lastBattery.IsCharging
            );
            return true;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task RefreshMouseAsync(bool allowAlerts)
    {
        if (_mouseBusy) return;
        _mouseBusy = true;
        try
        {
            var snap = await RazerMouseMonitor.ReadAsync();

            // Preserve last good % if mouse is temporarily asleep/idle instead of flickering to blank.
            if (!snap.BatteryPercent.HasValue && _lastMouse.BatteryPercent.HasValue && snap.Available)
            {
                _lastMouse = new MouseBatterySnapshot
                {
                    Available = snap.Available,
                    DeviceName = snap.DeviceName,
                    Mode = snap.Mode,
                    BatteryPercent = _lastMouse.BatteryPercent,
                    RawBattery = _lastMouse.RawBattery,
                    IsCharging = _lastMouse.IsCharging,
                    DpiX = _lastMouse.DpiX,
                    DpiY = _lastMouse.DpiY,
                    PollingHz = _lastMouse.PollingHz,
                    Error = snap.Error
                };
            }
            else
            {
                _lastMouse = snap;
            }

            if (snap.Available && snap.BatteryPercent.HasValue && allowAlerts && _config.MouseAlertsEnabled)
                EvaluateMouseAlerts(snap, snap.BatteryPercent.Value);

            ApplyMouseUi();
        }
        finally
        {
            _mouseBusy = false;
        }
    }

    private void EvaluateHeadsetAlerts(BatterySnapshot snap, int pct)
    {
        // Detect headset USB cable charging / unplug transitions (matching mouse parity).
        if (_lastHeadsetCharging.HasValue && _lastHeadsetCharging.Value != snap.IsCharging)
        {
            if (snap.IsCharging)
            {
                AppConfig.Log($"Headset started charging at {pct}%.");
                ShowOsd("HEADSET CHARGING", $"Arctis Nova Pro · {pct}%",
                    FormatDockText(snap) ?? "Cable charging", OsdAccent.BatteryGood,
                    durationMs: 3500, batteryBadge: pct, isCharging: true, forceOsd: true);
                if (_config.ShowNotifications)
                    _tray.ShowBalloonTip(3500, "Headset Charging", $"Arctis Nova Pro · {pct}% (cable charging)", ToolTipIcon.Info);
            }
            else
            {
                AppConfig.Log($"Headset unplugged at {pct}%.");
                ShowOsd("HEADSET UNPLUGGED", $"Arctis Nova Pro · {pct}%",
                    "Wireless mode", OsdAccent.Headphones,
                    durationMs: 2600, batteryBadge: pct, isCharging: false, forceOsd: true);
            }
        }
        _lastHeadsetCharging = snap.IsCharging;

        if (snap.IsCharging)
        {
            if (pct > _config.LowBatteryThresholds.Max())
                _lastAlertedThreshold = null;
            return;
        }

        // Catch any real hot-swap / recharge jump (e.g., 12%->100%, 25%->100%, 38%->100%, 50%->100%).
        if (_lastSeenHeadsetPercent.HasValue && pct - _lastSeenHeadsetPercent.Value >= 35 && pct >= 75)
        {
            _lastAlertedThreshold = null;
            AppConfig.Log($"Headset battery swapped/recovered: {_lastSeenHeadsetPercent}% -> {pct}%");
            ShowOsd("BATTERY SWAPPED", $"Arctis Nova Pro · {pct}%",
                FormatDockText(snap) ?? "Ready to go!", OsdAccent.BatteryGood,
                durationMs: 3500, batteryBadge: pct, isCharging: snap.IsCharging, forceOsd: true);
            if (_config.ShowNotifications)
                _tray.ShowBalloonTip(3500, "Headset Battery Swapped", $"Arctis Nova Pro now at {pct}%.", ToolTipIcon.Info);
            return;
        }

        var sortedAsc = _config.LowBatteryThresholds.OrderBy(t => t).ToList();
        int highestThreshold = sortedAsc[^1];

        if (pct > highestThreshold)
        {
            _lastAlertedThreshold = null;
            return;
        }

        int? matched = sortedAsc.Cast<int?>().FirstOrDefault(t => pct <= t!.Value);
        if (!matched.HasValue)
            return;

        if (!_lastAlertedThreshold.HasValue || matched.Value < _lastAlertedThreshold.Value)
        {
            _lastAlertedThreshold = matched.Value;
            AppConfig.Log($"Headset low battery alert: {pct}% (<= {matched.Value}%)");
            string kicker = pct <= 13 ? "CRITICAL HEADSET BATTERY" : "LOW HEADSET BATTERY";
            string sub = FormatDockText(snap) is string d
                ? $"{d} · Swap battery soon!"
                : "Swap or charge Arctis Nova Pro soon!";
            ShowOsd(kicker, $"Arctis Nova Pro · {pct}%", sub, OsdAccent.BatteryLow,
                durationMs: 5500, batteryBadge: pct, isCharging: snap.IsCharging, forceOsd: true);
            if (_config.ShowNotifications)
                _tray.ShowBalloonTip(5500, kicker, $"Arctis Nova Pro · {pct}% — {sub}", ToolTipIcon.Warning);
        }
    }

    private void EvaluateDockAlerts(BatterySnapshot snap)
    {
        int dockPct = snap.DockPercent!.Value;
        if (_lastDockPercent.HasValue && _lastDockPercent.Value >= 95 && dockPct <= 75)
        {
            AppConfig.Log($"Dock spare battery charging started: {dockPct}% (from {_lastDockPercent}%).");
            ShowOsd("DOCK CHARGING SPARE", $"Arctis Dock · {dockPct}%",
                "Charging spare battery", OsdAccent.BatteryGood,
                durationMs: 3200, batteryBadge: dockPct, isCharging: true, forceOsd: true);
        }
        else if (_lastDockPercent.HasValue && _lastDockPercent.Value < 100 && dockPct >= 100 && !_dockFullNotified)
        {
            _dockFullNotified = true;
            AppConfig.Log($"Dock spare battery reached 100% (from {_lastDockPercent}%).");
            ShowOsd("DOCK BATTERY FULL", "Arctis Spare Battery · 100%",
                "Charged and ready to swap", OsdAccent.BatteryGood,
                durationMs: 4000, batteryBadge: 100, isCharging: false, forceOsd: true);
            if (_config.ShowNotifications)
                _tray.ShowBalloonTip(4000, "Dock Spare Battery Full", "Arctis spare battery reached 100% — ready to swap.", ToolTipIcon.Info);
        }
        else if (dockPct < 95)
        {
            _dockFullNotified = false;
        }
        _lastDockPercent = dockPct;
    }

    private void EvaluateMouseAlerts(MouseBatterySnapshot snap, int pct)
    {
        // Detect plug-in / unplug transitions immediately
        if (_lastMouseCharging.HasValue && _lastMouseCharging.Value != snap.IsCharging)
        {
            if (snap.IsCharging)
            {
                AppConfig.Log($"Mouse started charging at {pct}%.");
                ShowOsd("MOUSE CHARGING", $"{snap.DeviceName} · {pct}%",
                    $"{snap.Mode} · Charging", OsdAccent.BatteryGood,
                    durationMs: 3500, batteryBadge: pct, isCharging: true, forceOsd: true);
            }
            else
            {
                AppConfig.Log($"Mouse unplugged at {pct}%.");
                ShowOsd("MOUSE UNPLUGGED", $"{snap.DeviceName} · {pct}%",
                    "Switched to wireless", OsdAccent.Mouse,
                    durationMs: 2600, batteryBadge: pct, isCharging: false, forceOsd: true);
            }
        }
        _lastMouseCharging = snap.IsCharging;

        if (snap.IsCharging)
        {
            if (pct > _config.MouseLowBatteryThresholds.Max())
                _lastMouseAlertedThreshold = null;

            if (pct >= 100 && !_mouseFullNotified)
            {
                _mouseFullNotified = true;
                AppConfig.Log("Mouse battery reached 100%.");
                ShowOsd("MOUSE CHARGED", $"{snap.DeviceName} · 100%", "Ready to unplug", OsdAccent.BatteryGood,
                    durationMs: 4000, batteryBadge: 100, isCharging: true, forceOsd: true);
                if (_config.ShowNotifications)
                    _tray.ShowBalloonTip(4000, "Mouse Charged", $"{snap.DeviceName} reached 100%.", ToolTipIcon.Info);
            }
            return;
        }

        if (pct < 95)
            _mouseFullNotified = false;

        var sortedAsc = _config.MouseLowBatteryThresholds.OrderBy(t => t).ToList();
        int highest = sortedAsc[^1];
        if (pct > highest)
        {
            _lastMouseAlertedThreshold = null;
            return;
        }

        int? matched = sortedAsc.Cast<int?>().FirstOrDefault(t => pct <= t!.Value);
        if (!matched.HasValue)
            return;

        if (!_lastMouseAlertedThreshold.HasValue || matched.Value < _lastMouseAlertedThreshold.Value)
        {
            _lastMouseAlertedThreshold = matched.Value;
            AppConfig.Log($"Mouse low battery alert: {pct}% (<= {matched.Value}%)");
            string kicker = pct <= 10 ? "CRITICAL MOUSE BATTERY" : "LOW MOUSE BATTERY";
            ShowOsd(kicker, $"{snap.DeviceName} · {pct}%", "Plug in to charge soon!", OsdAccent.BatteryLow,
                durationMs: 5500, batteryBadge: pct, isCharging: false, forceOsd: true);
            if (_config.ShowNotifications)
                _tray.ShowBalloonTip(5500, kicker, $"{snap.DeviceName} · {pct}% — Plug in to charge soon!", ToolTipIcon.Warning);
        }
    }

    private async Task<bool> EnforceMicGuardIfNeededAsync(SonarState state)
    {
        if (!_config.MicGuardEnabled || !state.Connected)
            return false;

        string primaryId = _config.ResolveDeviceId(_config.PrimaryMic, state, "capture");
        string secondaryId = _config.ResolveDeviceId(_config.SecondaryMic, state, "capture");
        if (string.IsNullOrWhiteSpace(primaryId) && string.IsNullOrWhiteSpace(secondaryId))
            return false;

        string currentMic = state.GetChannelDevice("mic");
        string currentName = state.GetDeviceName(currentMic);

        bool isPrimary = !string.IsNullOrWhiteSpace(primaryId) &&
                         string.Equals(currentMic, primaryId, StringComparison.OrdinalIgnoreCase);
        bool isSecondary = !string.IsNullOrWhiteSpace(secondaryId) &&
                           string.Equals(currentMic, secondaryId, StringComparison.OrdinalIgnoreCase);
        bool isBlocked = _config.IsMicBlocked(currentMic, currentName);

        bool primaryActive = !string.IsNullOrWhiteSpace(primaryId) && state.IsDeviceActive(primaryId);
        bool secondaryActive = !string.IsNullOrWhiteSpace(secondaryId) && state.IsDeviceActive(secondaryId);

        if (isPrimary)
            return false;

        if (isSecondary && _config.AllowManualSecondaryMic)
            return false;

        if (isSecondary && !primaryActive)
            return false;

        OutputTarget? rescue = null;
        string rescueId = string.Empty;
        if (primaryActive)
        {
            rescue = _config.PrimaryMic;
            rescueId = primaryId;
        }
        else if (secondaryActive)
        {
            rescue = _config.SecondaryMic;
            rescueId = secondaryId;
        }

        if (rescue == null || string.IsNullOrWhiteSpace(rescueId))
            return false;

        if (!isBlocked && !isSecondary && string.IsNullOrWhiteSpace(currentMic))
            return false;

        var (ok, err) = await _sonar.SetChannelDeviceAsync("mic", rescueId);
        if (ok)
        {
            AppConfig.Log($"Mic guard restored '{currentName}' -> '{rescue.Label}'");
            if (string.Equals(rescueId, primaryId, StringComparison.OrdinalIgnoreCase))
            {
                _config.AllowManualSecondaryMic = false;
                _config.Save();
            }
            ShowOsd("MIC GUARD RESTORED", rescue.Label, $"Blocked switch from {currentName}", OsdAccent.Mic, durationMs: 2600);
            return true;
        }

        AppConfig.Log($"Mic guard failed: {err}");
        return false;
    }

    private void ApplyUiState(SonarState state)
    {
        _primaryOutItem.Text = DisplayLabel(_config.PrimaryOutput, "Primary Output (unset)");
        _secondaryOutItem.Text = DisplayLabel(_config.SecondaryOutput, "Secondary Output (unset)");
        _primaryMicItem.Text = $"{DisplayLabel(_config.PrimaryMic, "Primary Mic (unset)")} (Primary)";
        _secondaryMicItem.Text = $"{DisplayLabel(_config.SecondaryMic, "Secondary Mic (unset)")} (Secondary)";
        _secondaryMicItem.Enabled = _config.SecondaryMic.HasBinding;
        _batteryItem.Text = FormatBatteryMenuText(_lastBattery);

        TrayIconKind kind = TrayIconKind.Offline;
        string outputShort = "Offline";

        if (!state.Connected)
        {
            _headerItem.Text = "X1Box — Waiting for SteelSeries Sonar...";
            _primaryOutItem.Checked = false;
            _secondaryOutItem.Checked = false;
            _primaryMicItem.Checked = false;
            _secondaryMicItem.Checked = false;
        }
        else
        {
            string gameDev = state.GetChannelDevice("game");
            string micDev = state.GetChannelDevice("mic");

            bool onPrimary = !string.IsNullOrWhiteSpace(_config.PrimaryOutput.DeviceId) &&
                             string.Equals(gameDev, _config.PrimaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase);
            bool onSecondary = !string.IsNullOrWhiteSpace(_config.SecondaryOutput.DeviceId) &&
                               string.Equals(gameDev, _config.SecondaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase);

            if (onPrimary)
            {
                kind = TrayIconKind.Headphones;
                outputShort = "Headphones";
                _headerItem.Text = $"Output: {_config.PrimaryOutput.Label}";
            }
            else if (onSecondary)
            {
                kind = TrayIconKind.Speakers;
                outputShort = _config.SecondaryOutput.Label.Length <= 18
                    ? _config.SecondaryOutput.Label
                    : "Speakers";
                _headerItem.Text = $"Output: {_config.SecondaryOutput.Label}";
            }
            else
            {
                kind = TrayIconKind.Offline;
                string name = state.GetDeviceName(gameDev);
                outputShort = name;
                _headerItem.Text = $"Output: {name}";
            }

            _primaryOutItem.Checked = onPrimary;
            _secondaryOutItem.Checked = onSecondary;
            _primaryMicItem.Checked = !string.IsNullOrWhiteSpace(_config.PrimaryMic.DeviceId) &&
                                      string.Equals(micDev, _config.PrimaryMic.DeviceId, StringComparison.OrdinalIgnoreCase);
            _secondaryMicItem.Checked = !string.IsNullOrWhiteSpace(_config.SecondaryMic.DeviceId) &&
                                        string.Equals(micDev, _config.SecondaryMic.DeviceId, StringComparison.OrdinalIgnoreCase);
        }

        int? pct = _lastBattery.HeadsetOnline ? _lastBattery.HeadsetPercent : null;
        bool showNum = _config.ShowBatteryOnTrayIcon && pct.HasValue;
        var key = (kind, pct, _lastBattery.IsCharging, showNum);

        if (_currentIconKey != key)
        {
            var nextIcon = IconFactory.Create(kind, pct, _lastBattery.IsCharging, showNum);
            var prev = _currentIcon;
            _currentIcon = nextIcon;
            _currentIconKey = key;
            _tray.Icon = nextIcon;
            prev?.Dispose();
        }

        string batTag = pct.HasValue
            ? (_lastBattery.IsCharging ? $" · {pct}%+" : $" · {pct}%")
            : (_lastBattery.Available && !_lastBattery.HeadsetOnline
                ? (_lastBattery.DockPercent.HasValue ? $" · Off | Dock {_lastBattery.DockPercent}%" : " · HS Off")
                : "");
        _tray.Text = TruncateTooltip($"X1Box · {outputShort}{batTag} ({_config.Hotkey})");
        UpdateMenuChecks();
    }

    private void ApplyMouseUi()
    {
        _mouseItem.Text = FormatMouseMenuText(_lastMouse);
        _mouseTray.Visible = _config.ShowMouseTrayIcon;

        var key = (_lastMouse.BatteryPercent, _lastMouse.IsCharging);
        if (_currentMouseIconKey != key)
        {
            var nextIcon = IconFactory.CreateMouse(_lastMouse.BatteryPercent, _lastMouse.IsCharging);
            var prev = _currentMouseIcon;
            _currentMouseIcon = nextIcon;
            _currentMouseIconKey = key;
            _mouseTray.Icon = nextIcon;
            prev?.Dispose();
        }

        if (_lastMouse.BatteryPercent.HasValue)
        {
            string mode = string.IsNullOrWhiteSpace(_lastMouse.Mode) ? "" : $" · {_lastMouse.Mode}";
            string chg = _lastMouse.IsCharging ? " (chg)" : "";
            string dpi = _lastMouse.DpiX.HasValue ? $" · {_lastMouse.DpiX} DPI" : "";
            _mouseTray.Text = TruncateTooltip($"X1Box · Viper V3 Pro {_lastMouse.BatteryPercent}%{chg}{mode}{dpi}");
        }
        else
        {
            _mouseTray.Text = TruncateTooltip(_lastMouse.Available
                ? "X1Box · Viper V3 Pro (asleep)"
                : "X1Box · Viper V3 Pro not detected");
        }
        UpdateMenuChecks();
    }

    private void ShowCurrentStateOsd(string kicker)
    {
        bool onPrimary = _lastState.Connected &&
                         string.Equals(_lastState.GetChannelDevice("game"), _config.PrimaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase);
        string title = _lastState.Connected
            ? (onPrimary ? _config.PrimaryOutput.Label : _config.SecondaryOutput.Label)
            : "Waiting for SteelSeries Sonar";
        string sub = FormatBatterySummary(_lastBattery);
        if (_lastMouse.BatteryPercent.HasValue)
        {
            string m = $"Mouse {_lastMouse.BatteryPercent}%{(_lastMouse.IsCharging ? "+" : "")}";
            sub = string.IsNullOrWhiteSpace(sub) ? m : $"{sub} · {m}";
        }
        var accent = !_lastState.Connected ? OsdAccent.Warning : (onPrimary ? OsdAccent.Headphones : OsdAccent.Speakers);
        ShowOsd(kicker, title, sub, accent,
            durationMs: _config.OsdDurationMs, batteryBadge: _lastBattery.HeadsetPercent, isCharging: _lastBattery.IsCharging, forceOsd: true);
    }

    private void ShowMouseStatusOsd(string kicker)
    {
        if (!_lastMouse.BatteryPercent.HasValue)
        {
            ShowOsd(kicker, _lastMouse.DeviceName, _lastMouse.Available ? "Asleep or waking up" : "Not detected", OsdAccent.Warning, forceOsd: true);
            return;
        }
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(_lastMouse.Mode)) parts.Add(_lastMouse.Mode);
        if (_lastMouse.IsCharging) parts.Add("Charging");
        if (_lastMouse.DpiX.HasValue) parts.Add($"{_lastMouse.DpiX} DPI");
        if (_lastMouse.PollingHz.HasValue) parts.Add($"{_lastMouse.PollingHz} Hz");
        ShowOsd(kicker, $"{_lastMouse.DeviceName} · {_lastMouse.BatteryPercent}%", string.Join(" · ", parts),
            OsdAccent.Mouse, durationMs: 2600, batteryBadge: _lastMouse.BatteryPercent, isCharging: _lastMouse.IsCharging, forceOsd: true);
    }

    private void ShowOsd(string kicker, string title, string subtitle, OsdAccent accent,
        int durationMs = 2000, int? batteryBadge = null, bool isCharging = false, bool forceOsd = false)
    {
        if (forceOsd || _config.FloatingOsdEnabled)
        {
            _osd.ShowToast(kicker, title, subtitle, accent,
                preferSecondaryMonitor: _config.OsdPreferSecondaryMonitor,
                durationMs: durationMs,
                batteryBadge: batteryBadge,
                isCharging: isCharging);
        }
        else if (_config.ShowNotifications)
        {
            string body = string.IsNullOrWhiteSpace(subtitle) ? title : $"{title} — {subtitle}";
            _tray.ShowBalloonTip(durationMs, kicker, body, accent == OsdAccent.BatteryLow ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }
    }

    private void UpdateMenuChecks()
    {
        _micGuardItem.Checked = _config.MicGuardEnabled;
        _osdToggleItem.Checked = _config.FloatingOsdEnabled;
        _batteryIconToggleItem.Checked = _config.ShowBatteryOnTrayIcon;
        _batteryAlertsToggleItem.Checked = _config.BatteryAlertsEnabled;
        _autoSwitchOnItem.Checked = _config.AutoSwitchOnHeadsetPowerOn;
        _autoSwitchOffItem.Checked = _config.AutoSwitchOnHeadsetPowerOff;
        _mouseIconToggleItem.Checked = _config.ShowMouseTrayIcon;
        _mouseAlertsToggleItem.Checked = _config.MouseAlertsEnabled;
        _notificationsItem.Checked = _config.ShowNotifications;
        _startupItem.Checked = Program.IsStartupEnabled();
        foreach (var (preset, item) in _hotkeyItems)
        {
            item.Checked = string.Equals(preset, _config.Hotkey, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string FormatBatteryMenuText(BatterySnapshot snap)
    {
        if (!snap.Available)
            return "Headset: Nova Pro DAC not detected";
        string dockStr = snap.DockPercent.HasValue
            ? $" · Dock Spare {snap.DockPercent}% ({snap.DockState})"
            : "";
        if (!snap.HeadsetOnline)
            return $"Headset: Off{dockStr}";
        string hs = snap.HeadsetPercent.HasValue
            ? $"{snap.HeadsetPercent}%{(snap.IsCharging ? " (charging)" : "")}"
            : "Connected";
        return $"Headset: {hs}{dockStr}";
    }

    private static string FormatMouseMenuText(MouseBatterySnapshot snap)
    {
        if (!snap.Available)
            return "Mouse: Viper V3 Pro not detected";
        if (!snap.BatteryPercent.HasValue)
            return "Mouse: Viper V3 Pro (asleep)";
        string chg = snap.IsCharging ? " (charging)" : "";
        string mode = string.IsNullOrWhiteSpace(snap.Mode) ? "" : $" · {snap.Mode}";
        string dpi = snap.DpiX.HasValue ? $" · {snap.DpiX} DPI" : "";
        return $"Mouse: {snap.BatteryPercent}%{chg}{mode}{dpi}";
    }

    private static string FormatBatterySummary(BatterySnapshot snap)
    {
        if (!snap.Available) return string.Empty;
        if (!snap.HeadsetOnline)
            return snap.DockPercent.HasValue ? $"Headset off · Dock {snap.DockPercent}%" : "Headset off";
        string hs = snap.HeadsetPercent.HasValue
            ? $"Headset {snap.HeadsetPercent}%{(snap.IsCharging ? " (charging)" : "")}"
            : "Headset online";
        string dock = snap.DockPercent.HasValue ? $" · Dock {snap.DockPercent}%" : "";
        return hs + dock;
    }

    private static string? FormatDockText(BatterySnapshot snap) =>
        snap.DockPercent.HasValue ? $"Dock battery: {snap.DockPercent}%" : null;

    private static string DisplayLabel(OutputTarget t, string fallback) =>
        string.IsNullOrWhiteSpace(t.Label) ? fallback : t.Label;

    private void Notify(string title, string text, ToolTipIcon icon, int timeoutMs = 2000)
    {
        if (!_config.ShowNotifications && icon == ToolTipIcon.Info)
            return;
        _tray.ShowBalloonTip(timeoutMs, title, text, icon);
    }

    private static string TruncateTooltip(string s) => s.Length <= 63 ? s : s[..63];

    private static void OpenConfigFolder()
    {
        try
        {
            Directory.CreateDirectory(AppConfig.ConfigDir);
            Process.Start(new ProcessStartInfo("explorer.exe", AppConfig.ConfigDir) { UseShellExecute = true });
        }
        catch { }
    }

    protected override void ExitThreadCore()
    {
        _pollTimer.Stop();
        _pollTimer.Dispose();
        _batteryTimer.Stop();
        _batteryTimer.Dispose();
        _mouseTimer.Stop();
        _mouseTimer.Dispose();
        _hotkey.Dispose();
        _osd.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _mouseTray.Visible = false;
        _mouseTray.Dispose();
        _currentIcon?.Dispose();
        _currentMouseIcon?.Dispose();
        _sonar.Dispose();
        base.ExitThreadCore();
    }
}
