using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace SonarSwitch;

internal static class Program
{
    private const string MutexName = "Local\\SonarSwitch_SingleInstance";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SonarSwitch";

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
            if (cmd is "--status" or "--check" or "--toggle" or "--check-hotkey" or "--list-devices")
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

        AppConfig.Log($"Starting SonarSwitch v1.0.0 (PID {Environment.ProcessId})");
        ApplicationConfiguration.Initialize();
        using var ctx = new TrayAppContext(config);
        Application.Run(ctx);
        AppConfig.Log("SonarSwitch exited cleanly.");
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
        var summary = new
        {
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
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly Icon _iconHeadphones;
    private readonly Icon _iconSpeakers;
    private readonly Icon _iconOffline;

    private readonly ToolStripMenuItem _headerItem;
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
    private readonly ToolStripMenuItem _notificationsItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly Dictionary<string, ToolStripMenuItem> _hotkeyItems = new(StringComparer.OrdinalIgnoreCase);

    private bool _busy;
    private SonarState _lastState = new();

    public TrayAppContext(AppConfig config)
    {
        _config = config;
        _iconHeadphones = IconFactory.Create(TrayIconKind.Headphones);
        _iconSpeakers = IconFactory.Create(TrayIconKind.Speakers);
        _iconOffline = IconFactory.Create(TrayIconKind.Offline);

        _headerItem = new ToolStripMenuItem("Connecting to SteelSeries Sonar...") { Enabled = false };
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

        _notificationsItem = new ToolStripMenuItem("Notifications on switch", null, (_, _) =>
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
            new ToolStripSeparator(),
            _toggleItem,
            _primaryOutItem,
            _secondaryOutItem,
            new ToolStripSeparator(),
            configOutMenu,
            micMenu,
            hkMenu,
            _notificationsItem,
            _startupItem,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Refresh Status", null, async (_, _) => await RefreshStateAsync(enforceMic: true)),
            new ToolStripMenuItem("Open Config Folder", null, (_, _) => OpenConfigFolder()),
            new ToolStripMenuItem("Exit", null, (_, _) => ExitThread())
        ]);

        _tray = new NotifyIcon
        {
            Icon = _iconOffline,
            Text = "SonarSwitch — Connecting...",
            ContextMenuStrip = menu,
            Visible = true
        };

        _tray.MouseClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                await ToggleOutputAsync();
        };

        _hotkey.HotkeyPressed += async () => await ToggleOutputAsync();
        RegisterConfiguredHotkey(showToastOnFail: true);
        UpdateMenuChecks();

        _pollTimer = new System.Windows.Forms.Timer
        {
            Interval = _config.PollIntervalSeconds * 1000
        };
        _pollTimer.Tick += async (_, _) => await RefreshStateAsync(enforceMic: true);
        _pollTimer.Start();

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
                Notify("SonarSwitch", $"Primary output → {d.FriendlyName}", ToolTipIcon.Info, 1800);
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
                Notify("SonarSwitch", $"Secondary output → {d.FriendlyName}", ToolTipIcon.Info, 1800);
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
                Notify("SonarSwitch", $"Primary mic → {d.FriendlyName}", ToolTipIcon.Info, 1800);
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
                Notify("SonarSwitch", $"Secondary mic → {d.FriendlyName}", ToolTipIcon.Info, 1800);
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
                Notify("SonarSwitch Hotkey", err ?? "Could not register hotkey.", ToolTipIcon.Warning);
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
            Notify("SonarSwitch Hotkey", err ?? "Hotkey already in use.", ToolTipIcon.Warning);
            return;
        }
        _config.Hotkey = preset;
        _config.Save();
        UpdateMenuChecks();
        _toggleItem.Text = preset == "Disabled" ? "⇄ Toggle Output" : $"⇄ Toggle Output  ({preset})";
        Notify("SonarSwitch Hotkey", preset == "Disabled" ? "Global hotkey disabled." : $"Hotkey set to {preset}.", ToolTipIcon.Info);
    }

    private async Task ToggleOutputAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var state = await _sonar.GetStateAsync();
            if (!state.Connected)
            {
                _lastState = state;
                ApplyUiState(state);
                Notify("SonarSwitch", "SteelSeries Sonar isn't running yet.", ToolTipIcon.Warning);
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
                Notify("SonarSwitch", "Right-click tray → Configure Outputs to pick both devices.", ToolTipIcon.Warning);
                return;
            }

            await SwitchOutputCoreAsync(state, target, targetId);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SwitchOutputAsync(OutputTarget target)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var state = await _sonar.GetStateAsync();
            if (!state.Connected)
            {
                Notify("SonarSwitch", "SteelSeries Sonar isn't running yet.", ToolTipIcon.Warning);
                return;
            }
            string targetId = _config.ResolveDeviceId(target, state, "render");
            if (string.IsNullOrWhiteSpace(targetId))
            {
                Notify("SonarSwitch", "Right-click tray → Configure Outputs to pick this device.", ToolTipIcon.Warning);
                return;
            }
            await SwitchOutputCoreAsync(state, target, targetId);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task SwitchOutputCoreAsync(SonarState state, OutputTarget target, string targetId)
    {
        if (!state.IsDeviceActive(targetId))
        {
            AppConfig.Log($"Target inactive: {target.Label} ({targetId})");
            Notify("SonarSwitch", $"{target.Label} is disconnected or unavailable.", ToolTipIcon.Warning);
            return;
        }

        var (ok, err) = await _sonar.SetOutputDevicesAsync(_config.OutputChannels, targetId);
        if (!ok)
        {
            AppConfig.Log($"Switch failed -> {target.Label}: {err}");
            Notify("SonarSwitch", $"Failed to switch to {target.Label}: {err}", ToolTipIcon.Error);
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

        Notify("SonarSwitch", $"Output → {target.Label}", ToolTipIcon.Info, timeoutMs: 1800);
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
                Notify("SonarSwitch", "SteelSeries Sonar isn't running yet.", ToolTipIcon.Warning);
                return;
            }
            string micId = _config.ResolveDeviceId(mic, state, "capture");
            if (string.IsNullOrWhiteSpace(micId))
            {
                Notify("SonarSwitch", "Right-click tray → Microphone to configure this mic.", ToolTipIcon.Warning);
                return;
            }
            if (!state.IsDeviceActive(micId))
            {
                Notify("SonarSwitch", $"{mic.Label} is disconnected or unavailable.", ToolTipIcon.Warning);
                return;
            }
            var (ok, err) = await _sonar.SetChannelDeviceAsync("mic", micId);
            if (!ok)
            {
                Notify("SonarSwitch", $"Failed to switch mic: {err}", ToolTipIcon.Error);
                return;
            }
            _config.AllowManualSecondaryMic = manualSecondary;
            _config.Save();
            AppConfig.Log($"Switched mic -> {mic.Label} (manualSecondary={manualSecondary})");
            var after = await _sonar.GetStateAsync();
            _lastState = after;
            ApplyUiState(after);
            Notify("SonarSwitch", $"Mic → {mic.Label}", ToolTipIcon.Info, timeoutMs: 1800);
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
            Notify("SonarSwitch Mic Guard", $"Restored mic from {currentName} → {rescue.Label}", ToolTipIcon.Info, timeoutMs: 2500);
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

        if (!state.Connected)
        {
            _tray.Icon = _iconOffline;
            _tray.Text = TruncateTooltip("SonarSwitch — Waiting for Sonar...");
            _headerItem.Text = "Waiting for SteelSeries Sonar...";
            _primaryOutItem.Checked = false;
            _secondaryOutItem.Checked = false;
            _primaryMicItem.Checked = false;
            _secondaryMicItem.Checked = false;
            return;
        }

        string gameDev = state.GetChannelDevice("game");
        string micDev = state.GetChannelDevice("mic");

        bool onPrimary = !string.IsNullOrWhiteSpace(_config.PrimaryOutput.DeviceId) &&
                         string.Equals(gameDev, _config.PrimaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase);
        bool onSecondary = !string.IsNullOrWhiteSpace(_config.SecondaryOutput.DeviceId) &&
                           string.Equals(gameDev, _config.SecondaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase);

        if (onPrimary)
        {
            _tray.Icon = _iconHeadphones;
            _tray.Text = TruncateTooltip($"SonarSwitch — {_config.PrimaryOutput.Label} ({_config.Hotkey})");
            _headerItem.Text = $"Output: {_config.PrimaryOutput.Label}";
        }
        else if (onSecondary)
        {
            _tray.Icon = _iconSpeakers;
            _tray.Text = TruncateTooltip($"SonarSwitch — {_config.SecondaryOutput.Label} ({_config.Hotkey})");
            _headerItem.Text = $"Output: {_config.SecondaryOutput.Label}";
        }
        else
        {
            _tray.Icon = _iconOffline;
            string name = state.GetDeviceName(gameDev);
            _tray.Text = TruncateTooltip($"SonarSwitch — {name}");
            _headerItem.Text = $"Output: {name}";
        }

        _primaryOutItem.Checked = onPrimary;
        _secondaryOutItem.Checked = onSecondary;
        _primaryMicItem.Checked = !string.IsNullOrWhiteSpace(_config.PrimaryMic.DeviceId) &&
                                  string.Equals(micDev, _config.PrimaryMic.DeviceId, StringComparison.OrdinalIgnoreCase);
        _secondaryMicItem.Checked = !string.IsNullOrWhiteSpace(_config.SecondaryMic.DeviceId) &&
                                    string.Equals(micDev, _config.SecondaryMic.DeviceId, StringComparison.OrdinalIgnoreCase);
        UpdateMenuChecks();
    }

    private void UpdateMenuChecks()
    {
        _micGuardItem.Checked = _config.MicGuardEnabled;
        _notificationsItem.Checked = _config.ShowNotifications;
        _startupItem.Checked = Program.IsStartupEnabled();
        foreach (var (preset, item) in _hotkeyItems)
        {
            item.Checked = string.Equals(preset, _config.Hotkey, StringComparison.OrdinalIgnoreCase);
        }
    }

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
        _hotkey.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _iconHeadphones.Dispose();
        _iconSpeakers.Dispose();
        _iconOffline.Dispose();
        _sonar.Dispose();
        base.ExitThreadCore();
    }
}
