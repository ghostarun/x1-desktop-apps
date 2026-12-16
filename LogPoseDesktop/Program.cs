using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO.Pipes;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace IkuzoDesktop;

internal static class Program
{
    private const string MutexName = "Global\\IkuzoDesktopApp_v10";
    private const string PipeName = "IkuzoDesktopApp_IPC_v10";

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
        using var app = new IkuzoTrayContext(startMinimized);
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

internal sealed class IkuzoTrayContext : ApplicationContext
{
    private static readonly string[] DefaultCandidateUrls =
    {
        "http://thuli.tailc872b0.ts.net:4242",
        "http://100.74.245.103:4242",
        "http://192.168.68.50:4242",
        "http://192.168.0.156:4242",
    };

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "Ikuzo";
    private const string LegacyRunValueName = "LogPose";

    private readonly NotifyIcon _trayIcon;
    private readonly Icon _appIcon;
    private readonly ToolStripMenuItem _startupItem;
    private readonly ToolStripMenuItem _statusItem;
    private readonly SynchronizationContext _uiSync;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _appDataDir;
    private readonly string[] _candidateUrls;
    private string _activeUrl;
    private IkuzoMainForm? _mainForm;
    private HotkeyWindow? _hotkeyWindow;
    private bool _isQuitting;

    public IkuzoTrayContext(bool startMinimized)
    {
        _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ikuzo"
        );
        Directory.CreateDirectory(_appDataDir);

        _candidateUrls = LoadCandidateUrls();
        _activeUrl = _candidateUrls[0];
        _appIcon = CreateIkuzoIcon();

        // Clean up legacy LogPose autostart entry if still registered
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            key?.DeleteValue(LegacyRunValueName, false);
        }
        catch { }

        _statusItem = new ToolStripMenuItem("Server: connecting…") { Enabled = false };
        _startupItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = IsAutoStartEnabled()
        };
        _startupItem.Click += (_, _) => SetAutoStart(_startupItem.Checked);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Ikuzo (Ctrl+Alt+I)", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Reconnect to thuli", null, async (_, _) => await ReconnectAsync(showToast: true));
        menu.Items.Add("Copy Active URL", null, (_, _) =>
        {
            Clipboard.SetText(_activeUrl);
            if (!IsCompetitiveGameRunning()) ShowBalloon("Ikuzo", $"Copied {_activeUrl}");
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_statusItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit Ikuzo", null, (_, _) => QuitApp());

        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "Ikuzo",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) ToggleMainWindow();
        };

        _hotkeyWindow = new HotkeyWindow(() => ToggleMainWindow());
        StartIpcListener();

        // Resolve live thuli URL quickly before opening window
        _activeUrl = ResolveBestServerUrlSync(_candidateUrls);
        UpdateStatusLabel();

        if (!startMinimized)
        {
            ShowMainWindow();
        }
    }

    private static bool IsCompetitiveGameRunning()
    {
        string[] games = { "Overwatch", "VALORANT-Win64-Shipping", "Discovery", "Marvel-Win64-Shipping" };
        foreach (var g in games)
        {
            try
            {
                if (Process.GetProcessesByName(g).Length > 0) return true;
            }
            catch { }
        }
        return false;
    }

    private static string[] LoadCandidateUrls()
    {
        string cfgPath = Path.Combine(AppContext.BaseDirectory, "app-config.json");
        if (File.Exists(cfgPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                var root = doc.RootElement;
                var list = new List<string>();
                if (root.TryGetProperty("serverUrl", out var single) && single.GetString() is { Length: > 0 } su)
                {
                    list.Add(su.TrimEnd('/'));
                }
                if (root.TryGetProperty("serverUrls", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        if (el.GetString() is { Length: > 0 } u) list.Add(u.TrimEnd('/'));
                    }
                }
                if (list.Count > 0) return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            catch { }
        }
        return DefaultCandidateUrls;
    }

    private static string ResolveBestServerUrlSync(string[] candidates)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(1200) };
        foreach (var url in candidates)
        {
            try
            {
                var resp = http.GetAsync($"{url}/api/health").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode) return url;
            }
            catch { }
        }
        return candidates[0];
    }

    private async Task ReconnectAsync(bool showToast)
    {
        string best = await Task.Run(() => ResolveBestServerUrlSync(_candidateUrls));
        _activeUrl = best;
        UpdateStatusLabel();
        _mainForm?.NavigateTo(_activeUrl);
        if (showToast && !IsCompetitiveGameRunning())
        {
            ShowBalloon("Ikuzo", $"Connected to {_activeUrl}");
        }
    }

    private void UpdateStatusLabel()
    {
        try
        {
            var uri = new Uri(_activeUrl);
            _statusItem.Text = $"Synced: {uri.Host}:{uri.Port}";
        }
        catch
        {
            _statusItem.Text = $"Synced: {_activeUrl}";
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

    private void ToggleMainWindow()
    {
        if (_mainForm != null && !_mainForm.IsDisposed && _mainForm.Visible && _mainForm.WindowState != FormWindowState.Minimized)
        {
            _mainForm.Hide();
            return;
        }
        ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        if (_isQuitting) return;

        if (_mainForm == null || _mainForm.IsDisposed)
        {
            _mainForm = new IkuzoMainForm(
                _activeUrl,
                Path.Combine(_appDataDir, "WebView2"),
                _appIcon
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
        _trayIcon.ShowBalloonTip(3000);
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
        _hotkeyWindow?.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();

        if (_mainForm != null && !_mainForm.IsDisposed)
        {
            _mainForm.Close();
            _mainForm.Dispose();
        }

        _appIcon.Dispose();
        ExitThread();
    }

    internal static Icon CreateIkuzoIcon()
    {
        using var bmp = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Black);

            // Crimson left slash (#ff2042)
            using var b1 = new SolidBrush(Color.FromArgb(255, 255, 32, 66));
            g.FillPolygon(b1, new[]
            {
                new PointF(23f, 12f), new PointF(32f, 12f),
                new PointF(22f, 52f), new PointF(13f, 52f),
            });

            // Electric Violet right slash (#a855f7)
            using var b2 = new SolidBrush(Color.FromArgb(255, 168, 85, 247));
            g.FillPolygon(b2, new[]
            {
                new PointF(41f, 12f), new PointF(50f, 12f),
                new PointF(40f, 52f), new PointF(31f, 52f),
            });

            using var rim = new Pen(Color.FromArgb(110, 255, 32, 66), 2f);
            g.DrawRectangle(rim, 2, 2, 59, 59);
        }
        IntPtr hIcon = bmp.GetHicon();
        using var tmp = Icon.FromHandle(hIcon);
        var cloned = (Icon)tmp.Clone();
        NativeMethods.DestroyIcon(hIcon);
        return cloned;
    }
}

internal sealed class IkuzoMainForm : Form
{
    private readonly WebView2 _webView;
    private string _url;
    private readonly string _userDataFolder;

    public IkuzoMainForm(string url, string userDataFolder, Icon icon)
    {
        _url = url;
        _userDataFolder = userDataFolder;

        Text = "Ikuzo";
        Icon = icon;
        Width = 1220;
        Height = 820;
        MinimumSize = new Size(420, 680);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.Black;

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Black,
        };
        Controls.Add(_webView);

        HandleCreated += (_, _) => NativeMethods.SetImmersiveDarkMode(Handle, true);
        Load += async (_, _) => await InitWebViewAsync();
    }

    public void NavigateTo(string url)
    {
        _url = url;
        if (_webView.CoreWebView2 != null)
        {
            _webView.CoreWebView2.Navigate(_url);
        }
    }

    private async Task InitWebViewAsync()
    {
        NativeMethods.SetImmersiveDarkMode(Handle, true);
        Directory.CreateDirectory(_userDataFolder);
        var env = await CoreWebView2Environment.CreateAsync(null, _userDataFolder);
        await _webView.EnsureCoreWebView2Async(env);

        _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
        _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
        _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
        _webView.CoreWebView2.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
        _webView.CoreWebView2.Navigate(_url);
    }
}

internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0x494B; // "IK"
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint VK_I = 0x49;

    private readonly Action _onTrigger;

    public HotkeyWindow(Action onTrigger)
    {
        _onTrigger = onTrigger;
        CreateHandle(new CreateParams());
        NativeMethods.RegisterHotKey(Handle, HOTKEY_ID, MOD_CONTROL | MOD_ALT, VK_I);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
        {
            _onTrigger();
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        try { NativeMethods.UnregisterHotKey(Handle, HOTKEY_ID); } catch { }
        DestroyHandle();
    }
}

internal static class NativeMethods
{
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    internal static void SetImmersiveDarkMode(IntPtr hwnd, bool enabled)
    {
        int val = enabled ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, 20, ref val, sizeof(int));
        int border = 0x00000000; // pure OLED black title/caption
        _ = DwmSetWindowAttribute(hwnd, 35, ref border, sizeof(int));
    }
}
