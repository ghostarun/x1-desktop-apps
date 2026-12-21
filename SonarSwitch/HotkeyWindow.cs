using System.Runtime.InteropServices;

namespace SonarSwitch;

internal sealed class HotkeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HOTKEY_ID = 0x51A7;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public static readonly string[] Presets =
    [
        "Alt+F12",
        "Ctrl+F12",
        "Alt+O",
        "Alt+`",
        "Alt+F11",
        "Alt+End",
        "Win+F12",
        "Pause",
        "ScrollLock",
        "Ctrl+Alt+F12",
        "Disabled"
    ];

    public event Action? HotkeyPressed;
    public string ActiveHotkey { get; private set; } = "Disabled";
    public bool IsRegistered { get; private set; }

    public HotkeyWindow()
    {
        CreateHandle(new CreateParams());
    }

    public (bool Ok, string? Error) Register(string hotkeySpec)
    {
        Unregister();

        if (string.IsNullOrWhiteSpace(hotkeySpec) ||
            string.Equals(hotkeySpec, "Disabled", StringComparison.OrdinalIgnoreCase))
        {
            ActiveHotkey = "Disabled";
            return (true, null);
        }

        if (!TryParse(hotkeySpec, out uint mods, out uint vk))
            return (false, $"Unrecognized hotkey: {hotkeySpec}");

        bool ok = RegisterHotKey(Handle, HOTKEY_ID, mods | MOD_NOREPEAT, vk);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            return (false, $"Hotkey '{hotkeySpec}' is already in use (Win32 error {err}).");
        }

        IsRegistered = true;
        ActiveHotkey = hotkeySpec;
        return (true, null);
    }

    public static (bool Ok, string? Error) Probe(string hotkeySpec)
    {
        if (string.IsNullOrWhiteSpace(hotkeySpec) ||
            string.Equals(hotkeySpec, "Disabled", StringComparison.OrdinalIgnoreCase))
            return (true, null);

        if (!TryParse(hotkeySpec, out uint mods, out uint vk))
            return (false, $"Unrecognized hotkey: {hotkeySpec}");

        bool ok = RegisterHotKey(IntPtr.Zero, HOTKEY_ID + 1, mods | MOD_NOREPEAT, vk);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            return (false, $"In use (Win32 error {err})");
        }
        UnregisterHotKey(IntPtr.Zero, HOTKEY_ID + 1);
        return (true, null);
    }

    public void Unregister()
    {
        if (IsRegistered)
        {
            UnregisterHotKey(Handle, HOTKEY_ID);
            IsRegistered = false;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_ID)
        {
            HotkeyPressed?.Invoke();
            return;
        }
        base.WndProc(ref m);
    }

    public static bool TryParse(string spec, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;

        string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        foreach (string raw in parts)
        {
            string p = raw.ToLowerInvariant();
            switch (p)
            {
                case "ctrl":
                case "control":
                    modifiers |= MOD_CONTROL;
                    break;
                case "alt":
                    modifiers |= MOD_ALT;
                    break;
                case "shift":
                    modifiers |= MOD_SHIFT;
                    break;
                case "win":
                    modifiers |= MOD_WIN;
                    break;
                case "pause":
                case "break":
                case "pause/break":
                    vk = 0x13; // VK_PAUSE
                    break;
                case "scrolllock":
                case "scroll":
                    vk = 0x91; // VK_SCROLL
                    break;
                case "end":
                    vk = 0x23;
                    break;
                case "home":
                    vk = 0x24;
                    break;
                case "insert":
                case "ins":
                    vk = 0x2D;
                    break;
                case "space":
                    vk = 0x20;
                    break;
                case "`":
                case "~":
                case "backtick":
                case "tilde":
                case "oem3":
                    vk = 0xC0; // VK_OEM_3
                    break;
                case "\\":
                case "backslash":
                case "oem5":
                    vk = 0xDC; // VK_OEM_5
                    break;
                default:
                    if (p.Length == 1 && char.IsLetterOrDigit(p[0]))
                    {
                        vk = char.ToUpperInvariant(p[0]);
                    }
                    else if (p.StartsWith('f') && int.TryParse(p[1..], out int fn) && fn >= 1 && fn <= 24)
                    {
                        vk = (uint)(0x70 + (fn - 1));
                    }
                    else if (Enum.TryParse<Keys>(raw, ignoreCase: true, out var key))
                    {
                        vk = (uint)key;
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }
        }

        return vk != 0;
    }

    public void Dispose()
    {
        Unregister();
        DestroyHandle();
    }
}
