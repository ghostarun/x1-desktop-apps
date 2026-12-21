using System.Net.Security;
using System.Text.Json;

namespace SonarSwitch;

internal sealed class SonarAudioDevice
{
    public string Id { get; set; } = string.Empty;
    public string FriendlyName { get; set; } = string.Empty;
    public string DataFlow { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public bool IsVad { get; set; }
}

internal sealed class SonarState
{
    public bool Connected { get; init; }
    public string? SonarUrl { get; init; }
    public Dictionary<string, string> Redirections { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<SonarAudioDevice> Devices { get; init; } = [];
    public string? Error { get; init; }

    public string GetChannelDevice(string channel) =>
        Redirections.TryGetValue(channel, out string? id) ? id : string.Empty;

    public bool HasDevice(string deviceId) =>
        Devices.Any(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));

    public bool IsDeviceActive(string deviceId) =>
        Devices.Any(d =>
            string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(d.State, "active", StringComparison.OrdinalIgnoreCase));

    public string GetDeviceName(string deviceId)
    {
        var match = Devices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
        return match?.FriendlyName ?? deviceId;
    }
}

internal sealed class SonarClient : IDisposable
{
    private static readonly string[] CorePropsPaths =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SteelSeries", "GG", "coreProps.json"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SteelSeries", "SteelSeries Engine 3", "coreProps.json")
    ];

    private readonly HttpClient _ggClient;
    private readonly HttpClient _sonarClient;
    private string? _cachedSonarUrl;

    public SonarClient()
    {
        var ggHandler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (req, _, _, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                string? host = req?.RequestUri?.Host;
                return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
            }
        };

        _ggClient = new HttpClient(ggHandler) { Timeout = TimeSpan.FromSeconds(3) };
        _sonarClient = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    }

    public async Task<string?> ResolveSonarUrlAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && !string.IsNullOrEmpty(_cachedSonarUrl))
            return _cachedSonarUrl;

        string? ggEncrypted = ReadGgEncryptedAddress();
        if (string.IsNullOrWhiteSpace(ggEncrypted))
            return null;

        try
        {
            string json = await _ggClient.GetStringAsync($"https://{ggEncrypted}/subApps", ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("subApps", out var subApps)
                && subApps.TryGetProperty("sonar", out var sonar)
                && sonar.TryGetProperty("metadata", out var meta)
                && meta.TryGetProperty("webServerAddress", out var addrProp))
            {
                string? addr = addrProp.GetString()?.TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(addr))
                {
                    _cachedSonarUrl = addr;
                    return addr;
                }
            }
        }
        catch (Exception ex)
        {
            AppConfig.Log($"ResolveSonarUrl failed: {ex.Message}");
        }

        _cachedSonarUrl = null;
        return null;
    }

    public async Task<SonarState> GetStateAsync(CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string? url = await ResolveSonarUrlAsync(forceRefresh: attempt > 0, ct);
            if (string.IsNullOrEmpty(url))
            {
                return new SonarState
                {
                    Connected = false,
                    Error = "SteelSeries Sonar is not ready yet."
                };
            }

            try
            {
                string redirJson = await _sonarClient.GetStringAsync($"{url}/classicRedirections", ct);
                string devJson = await _sonarClient.GetStringAsync($"{url}/audioDevices", ct);

                var redirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (var doc = JsonDocument.Parse(redirJson))
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        string? id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        string? devId = el.TryGetProperty("deviceId", out var devEl) ? devEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(id))
                            redirs[id] = devId ?? string.Empty;
                    }
                }

                var devices = new List<SonarAudioDevice>();
                using (var doc = JsonDocument.Parse(devJson))
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        devices.Add(new SonarAudioDevice
                        {
                            Id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "",
                            FriendlyName = el.TryGetProperty("friendlyName", out var fnEl) ? fnEl.GetString() ?? "" : "",
                            DataFlow = el.TryGetProperty("dataFlow", out var dfEl) ? dfEl.GetString() ?? "" : "",
                            State = el.TryGetProperty("state", out var stEl) ? stEl.GetString() ?? "" : "",
                            IsVad = el.TryGetProperty("isVad", out var vEl) && vEl.GetBoolean()
                        });
                    }
                }

                return new SonarState
                {
                    Connected = true,
                    SonarUrl = url,
                    Redirections = redirs,
                    Devices = devices
                };
            }
            catch (Exception ex) when (attempt == 0)
            {
                AppConfig.Log($"Sonar state fetch failed on {url}, refreshing port: {ex.Message}");
                _cachedSonarUrl = null;
            }
            catch (Exception ex)
            {
                _cachedSonarUrl = null;
                return new SonarState
                {
                    Connected = false,
                    Error = ex.Message
                };
            }
        }

        return new SonarState { Connected = false, Error = "Unable to reach SteelSeries Sonar." };
    }

    public async Task<(bool Ok, string? Error)> SetChannelDeviceAsync(string channel, string deviceId, CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            string? url = await ResolveSonarUrlAsync(forceRefresh: attempt > 0, ct);
            if (string.IsNullOrEmpty(url))
                return (false, "SteelSeries Sonar is not ready.");

            try
            {
                string encoded = Uri.EscapeDataString(deviceId);
                using var req = new HttpRequestMessage(HttpMethod.Put, $"{url}/classicRedirections/{channel}/deviceId/{encoded}");
                using var resp = await _sonarClient.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                    return (true, null);

                string body = await resp.Content.ReadAsStringAsync(ct);
                return (false, $"HTTP {(int)resp.StatusCode} on {channel}: {body}");
            }
            catch (Exception ex) when (attempt == 0)
            {
                AppConfig.Log($"PUT {channel} failed on {url}, refreshing port: {ex.Message}");
                _cachedSonarUrl = null;
            }
            catch (Exception ex)
            {
                _cachedSonarUrl = null;
                return (false, ex.Message);
            }
        }

        return (false, "Unknown error");
    }

    public async Task<(bool Ok, string? Error)> SetOutputDevicesAsync(IEnumerable<string> channels, string deviceId, CancellationToken ct = default)
    {
        foreach (string ch in channels)
        {
            var (ok, err) = await SetChannelDeviceAsync(ch, deviceId, ct);
            if (!ok)
                return (false, err);
        }
        return (true, null);
    }

    private static string? ReadGgEncryptedAddress()
    {
        foreach (string path in CorePropsPaths)
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("ggEncryptedAddress", out var prop))
                {
                    string? addr = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(addr))
                        return addr;
                }
            }
            catch
            {
                // Try next path.
            }
        }
        return null;
    }

    public void Dispose()
    {
        _ggClient.Dispose();
        _sonarClient.Dispose();
    }
}
