using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace X1AppHost;

internal sealed class AppLaunchConfig
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "x1-app";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "X1 App";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 4000;

    [JsonPropertyName("url")]
    public string Url { get; set; } = "http://127.0.0.1:4000";

    [JsonPropertyName("cwd")]
    public string Cwd { get; set; } = "";

    [JsonPropertyName("command")]
    public string Command { get; set; } = "";

    [JsonPropertyName("args")]
    public string[] Args { get; set; } = Array.Empty<string>();

    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; set; }

    [JsonPropertyName("iconFile")]
    public string? IconFile { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; } = 1360;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 860;

    [JsonPropertyName("darkTitleBar")]
    public bool DarkTitleBar { get; set; } = true;
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string configPath = Path.Combine(AppContext.BaseDirectory, "app-config.json");
        bool checkOnly = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                configPath = args[++i];
            }
            else if (args[i].Equals("--check", StringComparison.OrdinalIgnoreCase))
            {
                checkOnly = true;
            }
        }

        if (!File.Exists(configPath))
        {
            if (!checkOnly)
            {
                MessageBox.Show(
                    $"Missing app-config.json next to executable:\n{configPath}",
                    "X1 App Host",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
            }
            return 2;
        }

        AppLaunchConfig? cfg;
        try
        {
            cfg = JsonSerializer.Deserialize<AppLaunchConfig>(File.ReadAllText(configPath));
        }
        catch (Exception ex)
        {
            if (!checkOnly)
            {
                MessageBox.Show($"Invalid app-config.json:\n{ex.Message}", "X1 App Host", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 3;
        }

        if (cfg is null || string.IsNullOrWhiteSpace(cfg.Id) || string.IsNullOrWhiteSpace(cfg.Url))
        {
            return 4;
        }

        if (checkOnly)
        {
            bool cwdOk = string.IsNullOrWhiteSpace(cfg.Cwd) || Directory.Exists(cfg.Cwd);
            bool cmdOk = string.IsNullOrWhiteSpace(cfg.Command) || File.Exists(cfg.Command);
            return (cwdOk && cmdOk) ? 0 : 5;
        }

        string safeId = new string(cfg.Id.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
        string mutexName = $"Global\\X1AppHost_{safeId}_v1";
        string pipeName = $"X1AppHost_IPC_{safeId}_v1";

        using var mutex = new Mutex(true, mutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance(pipeName);
            return 0;
        }

        ApplicationConfiguration.Initialize();
        using var form = new AppHostForm(cfg, pipeName);
        Application.Run(form);
        return 0;
    }

    private static void SignalExistingInstance(string pipeName)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(1200);
            using var writer = new StreamWriter(client);
            writer.WriteLine("SHOW");
            writer.Flush();
        }
        catch
        {
            // Ignore if existing instance is closing
        }
    }
}

internal sealed class AppHostForm : Form
{
    private readonly AppLaunchConfig _cfg;
    private readonly string _pipeName;
    private readonly string _userDataFolder;
    private readonly JobObject _job = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly WebView2 _webView;
    private readonly Label _statusLabel;
    private Process? _backendProc;
    private Icon? _loadedIcon;

    public AppHostForm(AppLaunchConfig cfg, string pipeName)
    {
        _cfg = cfg;
        _pipeName = pipeName;
        _userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "X1Apps",
            cfg.Id,
            "WebView2"
        );

        Text = cfg.Name;
        Width = Math.Clamp(cfg.Width, 640, 2200);
        Height = Math.Clamp(cfg.Height, 480, 1400);
        MinimumSize = new Size(480, 420);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(17, 18, 21);
        ForeColor = Color.FromArgb(228, 228, 231);
        KeyPreview = true;

        if (!string.IsNullOrWhiteSpace(cfg.IconFile))
        {
            string iconFullPath = Path.IsPathRooted(cfg.IconFile)
                ? cfg.IconFile
                : Path.Combine(AppContext.BaseDirectory, cfg.IconFile);
            if (File.Exists(iconFullPath))
            {
                try
                {
                    _loadedIcon = new Icon(iconFullPath);
                    Icon = _loadedIcon;
                }
                catch
                {
                    // Fall back to default icon
                }
            }
        }

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Text = $"Starting {cfg.Name}...",
            Font = new Font("Segoe UI", 11f, FontStyle.Regular),
            ForeColor = Color.FromArgb(161, 161, 170),
            BackColor = Color.FromArgb(17, 18, 21),
        };

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            Visible = false,
            DefaultBackgroundColor = Color.FromArgb(17, 18, 21),
        };

        Controls.Add(_webView);
        Controls.Add(_statusLabel);

        HandleCreated += (_, _) =>
        {
            if (_cfg.DarkTitleBar)
            {
                NativeMethods.SetImmersiveDarkMode(Handle, true);
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.Control && e.Shift && e.KeyCode == Keys.O)
            {
                OpenInBrowser(_cfg.Url);
                e.Handled = true;
            }
        };

        Load += async (_, _) => await StartAppAsync();
        FormClosing += (_, _) => Cleanup();
    }

    private async Task StartAppAsync()
    {
        StartIpcListener();

        try
        {
            bool alreadyUp = await IsPortOpenAsync(_cfg.Port);
            if (!alreadyUp && !string.IsNullOrWhiteSpace(_cfg.Command))
            {
                StartBackendProcess();
            }

            bool ready = await WaitForServerReadyAsync(_cfg.Url, _cfg.Port, TimeSpan.FromSeconds(18), _cts.Token);
            if (!ready && !_cts.IsCancellationRequested)
            {
                _statusLabel.Text = $"{_cfg.Name} failed to respond at {_cfg.Url}.\nCheck that the build is up to date.";
                return;
            }

            if (_cts.IsCancellationRequested) return;

            Directory.CreateDirectory(_userDataFolder);
            var env = await CoreWebView2Environment.CreateAsync(null, _userDataFolder);
            await _webView.EnsureCoreWebView2Async(env);

            var core = _webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsStatusBarEnabled = false;

            core.PermissionRequested += (_, e) =>
            {
                if (e.Uri.StartsWith("http://127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
                    e.Uri.StartsWith("http://localhost:", StringComparison.OrdinalIgnoreCase))
                {
                    if (e.PermissionKind is CoreWebView2PermissionKind.Microphone
                        or CoreWebView2PermissionKind.Camera
                        or CoreWebView2PermissionKind.ClipboardRead
                        or CoreWebView2PermissionKind.Notifications)
                    {
                        e.State = CoreWebView2PermissionState.Allow;
                    }
                }
            };

            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var target) &&
                    (target.Scheme == Uri.UriSchemeHttp || target.Scheme == Uri.UriSchemeHttps))
                {
                    OpenInBrowser(e.Uri);
                }
            };

            core.NavigationCompleted += (_, _) =>
            {
                _webView.Visible = true;
                _statusLabel.Visible = false;
            };

            core.Navigate(_cfg.Url);
        }
        catch (OperationCanceledException)
        {
            // Closing
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested)
            {
                _statusLabel.Text = $"Could not start {_cfg.Name}:\n{ex.Message}";
            }
        }
    }

    private void StartBackendProcess()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _cfg.Command,
            WorkingDirectory = string.IsNullOrWhiteSpace(_cfg.Cwd) ? AppContext.BaseDirectory : _cfg.Cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string arg in _cfg.Args)
        {
            psi.ArgumentList.Add(arg);
        }

        if (_cfg.Env is not null)
        {
            foreach (var kv in _cfg.Env)
            {
                psi.Environment[kv.Key] = kv.Value;
            }
        }

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, _) => { };
        proc.ErrorDataReceived += (_, _) => { };
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _job.AssignProcess(proc);
        _backendProc = proc;
    }

    private async Task<bool> WaitForServerReadyAsync(string url, int port, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && !ct.IsCancellationRequested)
        {
            if (_backendProc is not null && _backendProc.HasExited)
            {
                return false;
            }

            if (await IsPortOpenAsync(port))
            {
                try
                {
                    using var resp = await _http.GetAsync(url, ct);
                    if ((int)resp.StatusCode < 500)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Keep waiting briefly until HTTP answers
                }
            }

            await Task.Delay(200, ct);
        }
        return false;
    }

    private static async Task<bool> IsPortOpenAsync(int port)
    {
        try
        {
            using var tcp = new TcpClient();
            var connectTask = tcp.ConnectAsync("127.0.0.1", port);
            var completed = await Task.WhenAny(connectTask, Task.Delay(250));
            return completed == connectTask && tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    private void StartIpcListener()
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(_cts.Token);
                    using var reader = new StreamReader(server);
                    string? msg = await reader.ReadLineAsync(_cts.Token);
                    if (string.Equals(msg?.Trim(), "SHOW", StringComparison.OrdinalIgnoreCase))
                    {
                        BeginInvoke(() =>
                        {
                            if (WindowState == FormWindowState.Minimized)
                            {
                                WindowState = FormWindowState.Normal;
                            }
                            Show();
                            Activate();
                            BringToFront();
                        });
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

    private static void OpenInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch error
        }
    }

    private void Cleanup()
    {
        try { _cts.Cancel(); } catch { }
        try
        {
            if (_backendProc is not null && !_backendProc.HasExited)
            {
                _backendProc.Kill(entireProcessTree: true);
                _backendProc.WaitForExit(1500);
            }
        }
        catch { }
        _backendProc?.Dispose();
        _job.Dispose();
        _http.Dispose();
        _loadedIcon?.Dispose();
    }
}

internal sealed class JobObject : IDisposable
{
    private IntPtr _handle;

    public JobObject()
    {
        _handle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
        var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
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
