using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO.Pipes;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace LogPoseDesktop;

internal static class Program
{
    private const string MutexName = "Global\\LogPoseDesktopApp_v1";
    private const string PipeName = "LogPoseDesktopApp_IPC_v1";

    [STAThread]
    private static void Main(string[] args)
    {
        bool startMinimized = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance();
            return;
        }

        ApplicationConfiguration.Initialize();
        using var app = new LogPoseTrayContext(startMinimized);
        Application.Run(app);
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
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

    internal static string PipeChannel => PipeName;
}

internal sealed class LogPoseTrayContext : ApplicationContext
{
    private const int Port = 4242;
    private const string BaseUrl = "http://127.0.0.1:4242";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "LogPose";

    private readonly NotifyIcon _trayIcon;
    private readonly Icon _appIcon;
    private readonly ToolStripMenuItem _startupItem;
    private readonly ToolStripMenuItem _nudgeItem;
    private readonly SynchronizationContext _uiSync;
    private readonly System.Windows.Forms.Timer _nudgeTimer;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly CancellationTokenSource _cts = new();
    private readonly string _appDataDir;
    private readonly string _serverEntry;
    private readonly string _nodeExe;
    private readonly JobObject _job = new();
    private Process? _backendProc;
    private LogPoseMainForm? _mainForm;
    private DateTime _lastNudgeUtc = DateTime.MinValue;
    private bool _isQuitting;

    public LogPoseTrayContext(bool startMinimized)
    {
        _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LogPose"
        );
        Directory.CreateDirectory(_appDataDir);

        var cfg = LoadLaunchConfig();
        _serverEntry = cfg.ServerEntry;
        _nodeExe = cfg.NodeExe;

        _appIcon = CreateLogPoseIcon();

        _startupItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = IsAutoStartEnabled()
        };
        _startupItem.Click += (_, _) => SetAutoStart(_startupItem.Checked);

        _nudgeItem = new ToolStripMenuItem("Gentle Hydration & Break Nudges")
        {
            CheckOnClick = true,
            Checked = true
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Log Pose", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Copy Local URL", null, (_, _) =>
        {
            Clipboard.SetText(BaseUrl);
            ShowBalloon("Log Pose", $"Copied {BaseUrl}");
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_nudgeItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit Log Pose", null, (_, _) => QuitApp());

        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "Log Pose",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ShowMainWindow();
        };

        StartIpcListener();
        EnsureBackendStarted();

        // Gentle 30-minute gaming-aware hydration & standing break check (never interrupts active games or quiet hours)
        _nudgeTimer = new System.Windows.Forms.Timer { Interval = 30 * 60 * 1000 };
        _nudgeTimer.Tick += async (_, _) => await CheckGentleNudgeAsync();
        _nudgeTimer.Start();

        if (!startMinimized)
        {
            ShowMainWindow();
        }
    }

    private static bool IsCompetitiveGameRunning()
    {
        string[] games = { "Overwatch", "VALORANT-Win64-Shipping", "Marvel-Win64-Shipping" };
        foreach (var g in games)
        {
            try
            {
                if (Process.GetProcessesByName(g).Length > 0) return true;
            }
            catch
            {
                // ignore
            }
        }
        return false;
    }

    private async Task CheckGentleNudgeAsync()
    {
        if (!_nudgeItem.Checked || _isQuitting) return;
        if ((DateTime.UtcNow - _lastNudgeUtc).TotalMinutes < 55) return;
        if (IsCompetitiveGameRunning()) return;

        // Respect quiet hours (01:00 - 07:30 local)
        int hour = DateTime.Now.Hour;
        if (hour >= 1 && hour < 8) return;

        try
        {
            string json = await _http.GetStringAsync($"{BaseUrl}/api/sync/snapshot");
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("hydration", out var hyd))
            {
                int ml = hyd.TryGetProperty("ml", out var m) ? m.GetInt32() : 0;
                int goal = hyd.TryGetProperty("goalMl", out var g) ? g.GetInt32() : 2500;
                if (ml < goal)
                {
                    _lastNudgeUtc = DateTime.UtcNow;
                    ShowBalloon("Log Pose — Hydration & Stretch", $"Water at {ml} / {goal} ml. Quick glass + 2-min stand break?");
                }
            }
        }
        catch
        {
            // ignore transient server hiccup
        }
    }

    private sealed record LaunchConfig(string ServerEntry, string NodeExe);

    private static LaunchConfig LoadLaunchConfig()
    {
        string exeDir = AppContext.BaseDirectory;
        string cfgPath = Path.Combine(exeDir, "app-config.json");
        string defaultServer = Path.GetFullPath(
            Path.Combine(exeDir, "..", "..", "log-pose", "server", "dist", "index.js")
        );
        string defaultNode = FindNodeExe();

        if (File.Exists(cfgPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                var root = doc.RootElement;
                string s = root.TryGetProperty("serverEntry", out var se) && se.GetString() is { Length: > 0 } sv
                    ? sv
                    : defaultServer;
                string n = root.TryGetProperty("nodeExe", out var ne) && ne.GetString() is { Length: > 0 } nv && File.Exists(nv)
                    ? nv
                    : defaultNode;
                return new LaunchConfig(s, n);
            }
            catch
            {
                // Fall back to defaults
            }
        }

        return new LaunchConfig(defaultServer, defaultNode);
    }

    private static string FindNodeExe()
    {
        string[] candidates =
        {
            @"G:\dev\scoop\apps\nodejs-lts\current\node.exe",
            @"C:\Program Files\nodejs\node.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"scoop\shims\node.exe")
        };
        foreach (var c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return "node";
    }

    private void EnsureBackendStarted()
    {
        if (IsBackendHealthySync()) return;
        if (!File.Exists(_serverEntry))
        {
            MessageBox.Show(
                $"Log Pose server entry not found:\n{_serverEntry}",
                "Log Pose",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error
            );
            return;
        }

        string dbPath = Path.Combine(_appDataDir, "log-pose.sqlite");
        string serverDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(_serverEntry)!, ".."));

        var psi = new ProcessStartInfo
        {
            FileName = _nodeExe,
            Arguments = $"\"{_serverEntry}\"",
            WorkingDirectory = serverDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["HOST"] = "127.0.0.1";
        psi.Environment["PORT"] = Port.ToString();
        psi.Environment["DB_PATH"] = dbPath;
        psi.Environment["AUTH_DISABLED"] = "true";
        psi.Environment["LOG_POSE_SEED_TASKS"] = "false";
        psi.Environment["PUBLIC_URL"] = "https://tarun-x1.tailc872b0.ts.net";

        _backendProc = Process.Start(psi);
        if (_backendProc != null)
        {
            _backendProc.BeginOutputReadLine();
            _backendProc.BeginErrorReadLine();
            _job.AssignProcess(_backendProc);
        }

        // Wait briefly for server startup
        for (int i = 0; i < 40; i++)
        {
            if (IsBackendHealthySync()) break;
            Thread.Sleep(150);
        }
    }

    private static bool IsBackendHealthySync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(450) };
            var resp = http.GetAsync($"{BaseUrl}/api/health").GetAwaiter().GetResult();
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
                        _uiSync.Post(_ => ShowMainWindow(), null);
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

    private void ShowMainWindow()
    {
        if (_isQuitting) return;
        EnsureBackendStarted();

        if (_mainForm == null || _mainForm.IsDisposed)
        {
            _mainForm = new LogPoseMainForm(
                BaseUrl,
                Path.Combine(_appDataDir, "WebView2"),
                _appIcon,
                (title, body) => ShowBalloon(title, body)
            );
            _mainForm.FormClosing += (_, e) =>
            {
                if (!_isQuitting)
                {
                    e.Cancel = true;
                    _mainForm.Hide();
                }
            };
        }

        if (!_mainForm.Visible) _mainForm.Show();
        if (_mainForm.WindowState == FormWindowState.Minimized)
        {
            _mainForm.WindowState = FormWindowState.Normal;
        }
        _mainForm.Activate();
    }

    private void ShowBalloon(string title, string body)
    {
        _trayIcon.BalloonTipTitle = title;
        _trayIcon.BalloonTipText = body;
        _trayIcon.ShowBalloonTip(3500);
    }

    private static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
        return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
    }

    private static void SetAutoStart(bool enable)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
        if (key == null) return;
        if (enable)
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            key.SetValue(RunValueName, $"\"{exe}\" --tray");
        }
        else
        {
            key.DeleteValue(RunValueName, false);
        }
    }

    private void QuitApp()
    {
        _isQuitting = true;
        _cts.Cancel();
        _nudgeTimer.Stop();
        _nudgeTimer.Dispose();
        _http.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();

        if (_mainForm != null && !_mainForm.IsDisposed)
        {
            _mainForm.Close();
            _mainForm.Dispose();
        }

        try
        {
            if (_backendProc != null && !_backendProc.HasExited)
            {
                _backendProc.Kill(true);
                _backendProc.WaitForExit(1500);
            }
        }
        catch
        {
            // JobObject guarantees cleanup
        }

        _job.Dispose();
        _appIcon.Dispose();
        ExitThread();
    }

    private static Icon CreateLogPoseIcon()
    {
        using var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bg = new SolidBrush(Color.FromArgb(255, 24, 24, 27));
            g.FillEllipse(bg, 4, 4, 56, 56);
            using var ring = new Pen(Color.FromArgb(255, 228, 228, 231), 3.5f);
            g.DrawEllipse(ring, 13, 13, 38, 38);
            using var dot = new SolidBrush(Color.FromArgb(255, 59, 130, 246));
            g.FillEllipse(dot, 25, 25, 14, 14);
        }
        IntPtr hIcon = bmp.GetHicon();
        using var tmp = Icon.FromHandle(hIcon);
        var cloned = (Icon)tmp.Clone();
        NativeMethods.DestroyIcon(hIcon);
        return cloned;
    }
}

internal sealed class LogPoseMainForm : Form
{
    private readonly WebView2 _webView;
    private readonly string _url;
    private readonly string _userDataFolder;
    private readonly Action<string, string> _onNotify;

    public LogPoseMainForm(
        string url,
        string userDataFolder,
        Icon icon,
        Action<string, string> onNotify
    )
    {
        _url = url;
        _userDataFolder = userDataFolder;
        _onNotify = onNotify;

        Text = "Log Pose";
        Icon = icon;
        Width = 1080;
        Height = 760;
        MinimumSize = new Size(440, 560);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(250, 249, 246);

        _webView = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(_webView);

        Load += async (_, _) => await InitWebViewAsync();
    }

    private async Task InitWebViewAsync()
    {
        Directory.CreateDirectory(_userDataFolder);
        var env = await CoreWebView2Environment.CreateAsync(null, _userDataFolder);
        await _webView.EnsureCoreWebView2Async(env);

        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
        _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
        _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        _webView.CoreWebView2.WebMessageReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var root = doc.RootElement;
                string? type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "themeChanged")
                {
                    bool dark = root.TryGetProperty("mode", out var m) && m.GetString() == "dark";
                    NativeMethods.SetImmersiveDarkMode(Handle, dark);
                    BackColor = dark ? Color.FromArgb(19, 19, 22) : Color.FromArgb(250, 249, 246);
                }
                else if (type == "notify")
                {
                    string title = root.TryGetProperty("title", out var ti) ? ti.GetString() ?? "Log Pose" : "Log Pose";
                    string body = root.TryGetProperty("body", out var bo) ? bo.GetString() ?? "" : "";
                    _onNotify(title, body);
                }
            }
            catch
            {
                // ignore malformed message
            }
        };

        _webView.CoreWebView2.Navigate(_url);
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
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool DestroyIcon(IntPtr hIcon);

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
