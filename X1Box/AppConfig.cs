using System.Text.Json;

namespace X1Box;

internal sealed class OutputTarget
{
    public string Label { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string MatchName { get; set; } = string.Empty;

    public bool HasBinding => !string.IsNullOrWhiteSpace(DeviceId) || !string.IsNullOrWhiteSpace(MatchName);
}

internal sealed class AppConfig
{
    public OutputTarget PrimaryOutput { get; set; } = new();
    public OutputTarget SecondaryOutput { get; set; } = new();
    public OutputTarget PrimaryMic { get; set; } = new();
    public OutputTarget SecondaryMic { get; set; } = new();

    public List<string> BlockedMicIds { get; set; } = [];
    public List<string> BlockedMicNames { get; set; } = [];
    public List<string> OutputChannels { get; set; } = ["game", "chat", "media", "aux"];
    public string Hotkey { get; set; } = "Alt+F12";
    public bool MicGuardEnabled { get; set; } = true;
    public bool AllowManualSecondaryMic { get; set; } = false;
    public bool ShowNotifications { get; set; } = true;
    public bool FloatingOsdEnabled { get; set; } = true;
    public bool OsdPreferSecondaryMonitor { get; set; } = true;
    public int OsdDurationMs { get; set; } = 2000;
    public bool ShowBatteryOnTrayIcon { get; set; } = true;
    public bool BatteryAlertsEnabled { get; set; } = true;
    public int BatteryPollIntervalSeconds { get; set; } = 30;
    public bool AutoSwitchOnHeadsetPowerOn { get; set; } = true;
    public bool AutoSwitchOnHeadsetPowerOff { get; set; } = false;
    public int HeadsetPowerPollIntervalSeconds { get; set; } = 3;
    public int HeadsetOfflineDebounceCount { get; set; } = 2;
    public List<int> LowBatteryThresholds { get; set; } = [25, 13, 0];

    // Razer Viper V3 Pro mouse monitoring
    public bool ShowMouseTrayIcon { get; set; } = true;
    public bool MouseAlertsEnabled { get; set; } = true;
    public int MousePollIntervalSeconds { get; set; } = 45;
    public List<int> MouseLowBatteryThresholds { get; set; } = [20, 10, 5];

    public int PollIntervalSeconds { get; set; } = 5;

    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "X1Box");

    private static string LegacySonarSwitchConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SonarSwitch", "config.json");

    public static string ConfigPath => Path.Combine(ConfigDir, "config.json");
    public static string LogPath => Path.Combine(ConfigDir, "x1box.log");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppConfig Load()
    {
        try
        {
            if (!File.Exists(ConfigPath) && File.Exists(LegacySonarSwitchConfigPath))
            {
                Directory.CreateDirectory(ConfigDir);
                File.Copy(LegacySonarSwitchConfigPath, ConfigPath, overwrite: false);
                Log("Migrated config.json from SonarSwitch -> X1Box.");
            }

            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    cfg.Normalize();
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"Config load failed, using defaults: {ex.Message}");
        }

        var defaults = new AppConfig();
        defaults.Save();
        return defaults;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            string temp = ConfigPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(temp, ConfigPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log($"Config save failed: {ex.Message}");
        }
    }

    public string ResolveDeviceId(OutputTarget target, SonarState state, string dataFlow)
    {
        if (!string.IsNullOrWhiteSpace(target.DeviceId) && state.HasDevice(target.DeviceId))
            return target.DeviceId;

        if (!string.IsNullOrWhiteSpace(target.MatchName))
        {
            var byName = state.Devices.FirstOrDefault(d =>
                !d.IsVad &&
                string.Equals(d.DataFlow, dataFlow, StringComparison.OrdinalIgnoreCase) &&
                d.FriendlyName.Contains(target.MatchName, StringComparison.OrdinalIgnoreCase));
            if (byName != null)
            {
                if (!string.Equals(target.DeviceId, byName.Id, StringComparison.OrdinalIgnoreCase))
                {
                    target.DeviceId = byName.Id;
                    Save();
                }
                return byName.Id;
            }
        }

        return target.DeviceId;
    }

    public bool IsMicBlocked(string deviceId, string friendlyName)
    {
        if (BlockedMicIds.Any(b => string.Equals(b, deviceId, StringComparison.OrdinalIgnoreCase)))
            return true;

        return BlockedMicNames.Any(pattern =>
            !string.IsNullOrWhiteSpace(pattern) &&
            friendlyName.Contains(pattern, StringComparison.OrdinalIgnoreCase));
    }

    public bool AutoSeedIfNeeded(SonarState state)
    {
        if (!state.Connected) return false;
        bool changed = false;

        var renderDevices = state.Devices
            .Where(d => !d.IsVad && string.Equals(d.DataFlow, "render", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(d.State, "active", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var captureDevices = state.Devices
            .Where(d => !d.IsVad && string.Equals(d.DataFlow, "capture", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(d.State, "active", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!PrimaryOutput.HasBinding && renderDevices.Count > 0)
        {
            string currentGame = state.GetChannelDevice("game");
            var pick = renderDevices.FirstOrDefault(d => string.Equals(d.Id, currentGame, StringComparison.OrdinalIgnoreCase))
                       ?? renderDevices[0];
            PrimaryOutput = new OutputTarget
            {
                Label = pick.FriendlyName,
                DeviceId = pick.Id,
                MatchName = pick.FriendlyName
            };
            changed = true;
            Log($"Auto-detected PrimaryOutput: {pick.FriendlyName} ({pick.Id})");
        }

        if (!SecondaryOutput.HasBinding && renderDevices.Count > 1)
        {
            var pick = renderDevices.FirstOrDefault(d =>
                !string.Equals(d.Id, PrimaryOutput.DeviceId, StringComparison.OrdinalIgnoreCase));
            if (pick != null)
            {
                SecondaryOutput = new OutputTarget
                {
                    Label = pick.FriendlyName,
                    DeviceId = pick.Id,
                    MatchName = pick.FriendlyName
                };
                changed = true;
                Log($"Auto-detected SecondaryOutput: {pick.FriendlyName} ({pick.Id})");
            }
        }

        if (!PrimaryMic.HasBinding && captureDevices.Count > 0)
        {
            string currentMic = state.GetChannelDevice("mic");
            var pick = captureDevices.FirstOrDefault(d => string.Equals(d.Id, currentMic, StringComparison.OrdinalIgnoreCase))
                       ?? captureDevices[0];
            PrimaryMic = new OutputTarget
            {
                Label = pick.FriendlyName,
                DeviceId = pick.Id,
                MatchName = pick.FriendlyName
            };
            changed = true;
            Log($"Auto-detected PrimaryMic: {pick.FriendlyName} ({pick.Id})");
        }

        if (changed)
            Save();

        return changed;
    }

    private void Normalize()
    {
        PrimaryOutput ??= new();
        SecondaryOutput ??= new();
        PrimaryMic ??= new();
        SecondaryMic ??= new();
        OutputChannels = (OutputChannels == null || OutputChannels.Count == 0)
            ? ["game", "chat", "media", "aux"]
            : OutputChannels;
        BlockedMicIds ??= [];
        BlockedMicNames ??= [];
        if (PollIntervalSeconds < 2) PollIntervalSeconds = 2;
        if (PollIntervalSeconds > 60) PollIntervalSeconds = 60;
        if (BatteryPollIntervalSeconds < 10) BatteryPollIntervalSeconds = 10;
        if (BatteryPollIntervalSeconds > 300) BatteryPollIntervalSeconds = 300;
        if (HeadsetPowerPollIntervalSeconds < 2) HeadsetPowerPollIntervalSeconds = 2;
        if (HeadsetPowerPollIntervalSeconds > 30) HeadsetPowerPollIntervalSeconds = 30;
        if (HeadsetOfflineDebounceCount < 1) HeadsetOfflineDebounceCount = 1;
        if (HeadsetOfflineDebounceCount > 10) HeadsetOfflineDebounceCount = 10;
        if (MousePollIntervalSeconds < 15) MousePollIntervalSeconds = 15;
        if (MousePollIntervalSeconds > 300) MousePollIntervalSeconds = 300;
        if (OsdDurationMs < 800) OsdDurationMs = 800;
        if (OsdDurationMs > 8000) OsdDurationMs = 8000;
        if (LowBatteryThresholds == null || LowBatteryThresholds.Count == 0)
            LowBatteryThresholds = [25, 13, 0];
        if (MouseLowBatteryThresholds == null || MouseLowBatteryThresholds.Count == 0)
            MouseLowBatteryThresholds = [20, 10, 5];
        if (string.IsNullOrWhiteSpace(Hotkey)) Hotkey = "Alt+F12";
    }

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var info = new FileInfo(LogPath);
            if (info.Exists && info.Length > 512 * 1024)
            {
                string backup = LogPath + ".old";
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(LogPath, backup);
            }
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging must never crash the tray app.
        }
    }
}
