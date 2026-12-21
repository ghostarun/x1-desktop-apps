using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace X1Box;

internal enum OsdAccent
{
    Headphones,
    Speakers,
    Mic,
    Mouse,
    BatteryGood,
    BatteryLow,
    Warning
}

/// <summary>
/// Transient, click-through, non-activating floating OSD toast.
/// Shows on the secondary monitor when present; otherwise topmost on the primary monitor
/// superseding any window on top without stealing focus.
/// </summary>
internal sealed class OsdToastForm : Form
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_LAYERED = 0x00080000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private readonly System.Windows.Forms.Timer _animTimer;
    private string _kicker = string.Empty;
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private OsdAccent _accent = OsdAccent.Headphones;
    private int? _batteryBadge;
    private bool _isCharging;

    private enum AnimPhase { Idle, FadeIn, Hold, FadeOut }
    private AnimPhase _phase = AnimPhase.Idle;
    private long _holdUntilTick;
    private double _targetOpacity = 0.96;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_LAYERED;
            return cp;
        }
    }

    public OsdToastForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(20, 24, 32);
        Size = new Size(340, 82);
        Opacity = 0;

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimTick;

        // Ensure native handle exists early for clean non-activating show.
        _ = Handle;
        UpdateRoundedRegion();
    }

    public void ShowToast(string kicker, string title, string subtitle, OsdAccent accent,
        bool preferSecondaryMonitor = true, int durationMs = 2000, int? batteryBadge = null, bool isCharging = false)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowToast(kicker, title, subtitle, accent, preferSecondaryMonitor, durationMs, batteryBadge, isCharging));
            return;
        }

        _kicker = kicker;
        _title = title;
        _subtitle = subtitle;
        _accent = accent;
        _batteryBadge = batteryBadge;
        _isCharging = isCharging;

        int desiredWidth = string.IsNullOrWhiteSpace(subtitle) ? 310 : 346;
        int desiredHeight = string.IsNullOrWhiteSpace(subtitle) ? 70 : 84;
        if (Size.Width != desiredWidth || Size.Height != desiredHeight)
        {
            Size = new Size(desiredWidth, desiredHeight);
            UpdateRoundedRegion();
        }

        PositionOnTargetScreen(preferSecondaryMonitor);
        Invalidate();

        if (!Visible)
        {
            Opacity = 0.05;
            Show();
        }

        // Re-assert topmost without stealing focus (essential when primary monitor hosts fullscreen/topmost windows).
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

        _phase = AnimPhase.FadeIn;
        _holdUntilTick = Environment.TickCount64 + Math.Max(800, durationMs);
        _animTimer.Start();
    }

    private void PositionOnTargetScreen(bool preferSecondary)
    {
        Screen target;
        if (preferSecondary)
        {
            target = Screen.AllScreens.FirstOrDefault(s => !s.Primary)
                     ?? Screen.PrimaryScreen
                     ?? Screen.AllScreens[0];
        }
        else
        {
            target = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        }

        var wa = target.WorkingArea;
        const int margin = 24;
        int x = wa.Right - Width - margin;
        int y = wa.Top + margin;
        Location = new Point(x, y);
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        switch (_phase)
        {
            case AnimPhase.FadeIn:
                Opacity = Math.Min(_targetOpacity, Opacity + 0.16);
                if (Opacity >= _targetOpacity)
                    _phase = AnimPhase.Hold;
                break;

            case AnimPhase.Hold:
                if (Environment.TickCount64 >= _holdUntilTick)
                    _phase = AnimPhase.FadeOut;
                break;

            case AnimPhase.FadeOut:
                Opacity = Math.Max(0, Opacity - 0.08);
                if (Opacity <= 0.01)
                {
                    _phase = AnimPhase.Idle;
                    _animTimer.Stop();
                    Hide();
                }
                break;

            default:
                _animTimer.Stop();
                break;
        }
    }

    private void UpdateRoundedRegion()
    {
        using var path = BuildRoundedPath(new RectangleF(0, 0, Width, Height), 14f);
        Region?.Dispose();
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

        Color accentColor = _accent switch
        {
            OsdAccent.Headphones => Color.FromArgb(34, 184, 214),
            OsdAccent.Speakers => Color.FromArgb(245, 158, 48),
            OsdAccent.Mic => Color.FromArgb(99, 179, 237),
            OsdAccent.Mouse => Color.FromArgb(90, 240, 120),
            OsdAccent.BatteryGood => Color.FromArgb(52, 211, 153),
            OsdAccent.BatteryLow => Color.FromArgb(248, 81, 73),
            _ => Color.FromArgb(250, 204, 21)
        };

        using (var bgBrush = new LinearGradientBrush(ClientRectangle,
                   Color.FromArgb(22, 27, 36),
                   Color.FromArgb(14, 18, 25),
                   LinearGradientMode.Vertical))
        {
            g.FillRectangle(bgBrush, ClientRectangle);
        }

        // Left accent stripe + subtle outer border
        using (var stripeBrush = new SolidBrush(accentColor))
        {
            g.FillRectangle(stripeBrush, 0, 0, 5, Height);
        }

        using (var borderPen = new Pen(Color.FromArgb(120, accentColor), 1.5f))
        using (var borderPath = BuildRoundedPath(new RectangleF(0.75f, 0.75f, Width - 1.5f, Height - 1.5f), 14f))
        {
            g.DrawPath(borderPen, borderPath);
        }

        // Icon badge on left
        int badgeSize = 44;
        int badgeX = 18;
        int badgeY = (Height - badgeSize) / 2;
        using (var badgeBrush = new SolidBrush(Color.FromArgb(42, accentColor)))
        using (var badgePen = new Pen(Color.FromArgb(140, accentColor), 1.25f))
        {
            g.FillEllipse(badgeBrush, badgeX, badgeY, badgeSize, badgeSize);
            g.DrawEllipse(badgePen, badgeX, badgeY, badgeSize, badgeSize);
        }

        DrawOsdIcon(g, new RectangleF(badgeX, badgeY, badgeSize, badgeSize), accentColor);

        // Text stack
        int textX = badgeX + badgeSize + 14;
        int textW = Width - textX - 16;

        using var kickerFont = new Font("Segoe UI", 7.5f, FontStyle.Bold);
        using var titleFont = new Font("Segoe UI", 11f, FontStyle.Bold);
        using var subFont = new Font("Segoe UI", 8.5f, FontStyle.Regular);
        using var kickerBrush = new SolidBrush(accentColor);
        using var titleBrush = new SolidBrush(Color.FromArgb(245, 248, 252));
        using var subBrush = new SolidBrush(Color.FromArgb(170, 182, 198));

        var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };

        float topY = string.IsNullOrWhiteSpace(_subtitle) ? 14f : 12f;
        g.DrawString(_kicker.ToUpperInvariant(), kickerFont, kickerBrush, new RectangleF(textX, topY, textW, 16), sf);
        g.DrawString(_title, titleFont, titleBrush, new RectangleF(textX, topY + 15, textW, 24), sf);
        if (!string.IsNullOrWhiteSpace(_subtitle))
        {
            g.DrawString(_subtitle, subFont, subBrush, new RectangleF(textX, topY + 40, textW, 20), sf);
        }
    }

    private void DrawOsdIcon(Graphics g, RectangleF box, Color accent)
    {
        using var pen = new Pen(accent, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var brush = new SolidBrush(accent);
        float cx = box.X + box.Width / 2f;
        float cy = box.Y + box.Height / 2f;

        if (_accent == OsdAccent.Headphones)
        {
            g.DrawArc(pen, cx - 9, cy - 9, 18, 18, 180, 180);
            g.FillRectangle(brush, cx - 10.5f, cy, 4.5f, 8.5f);
            g.FillRectangle(brush, cx + 6f, cy, 4.5f, 8.5f);
        }
        else if (_accent == OsdAccent.Speakers)
        {
            g.FillRectangle(brush, cx - 9, cy - 4, 4.5f, 8);
            PointF[] cone = [new(cx - 5, cy - 4), new(cx + 1, cy - 9), new(cx + 1, cy + 9), new(cx - 5, cy + 4)];
            g.FillPolygon(brush, cone);
            g.DrawArc(pen, cx + 0.5f, cy - 5, 6, 10, -45, 90);
            g.DrawArc(pen, cx + 2.5f, cy - 8, 8, 16, -45, 90);
        }
        else if (_accent == OsdAccent.Mouse)
        {
            // Minimalist mouse silhouette with center scroll wheel
            var body = new RectangleF(cx - 7, cy - 10, 14, 20);
            using var mp = BuildRoundedPath(body, 6.5f);
            g.DrawPath(pen, mp);
            g.DrawLine(pen, cx - 7, cy - 2, cx + 7, cy - 2);
            g.DrawLine(pen, cx, cy - 7, cx, cy - 3);
        }
        else if (_accent is OsdAccent.BatteryLow or OsdAccent.BatteryGood)
        {
            // Draw crisp battery outline + live % number inside/centered
            var rect = new RectangleF(cx - 11, cy - 7, 20, 14);
            g.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
            g.FillRectangle(brush, rect.Right + 1, cy - 3, 2.5f, 6);
            int pct = _batteryBadge ?? (_accent == OsdAccent.BatteryGood ? 100 : 13);
            float fillW = Math.Max(2f, (rect.Width - 4f) * (Math.Clamp(pct, 0, 100) / 100f));
            g.FillRectangle(brush, rect.X + 2, rect.Y + 2, fillW, rect.Height - 4);
            if (_isCharging)
            {
                using var boltFont = new Font("Segoe UI", 8f, FontStyle.Bold);
                using var white = new SolidBrush(Color.White);
                g.DrawString("+", boltFont, white, rect.X + 4, rect.Y - 1);
            }
        }
        else
        {
            // Mic / warning circle
            g.FillEllipse(brush, cx - 4, cy - 8, 8, 12);
            g.DrawArc(pen, cx - 7, cy - 2, 14, 10, 0, 180);
            g.DrawLine(pen, cx, cy + 8, cx, cy + 11);
        }
    }

    private static GraphicsPath BuildRoundedPath(RectangleF rect, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animTimer.Stop();
            _animTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
