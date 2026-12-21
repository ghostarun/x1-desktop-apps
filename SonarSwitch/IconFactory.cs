using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SonarSwitch;

internal enum TrayIconKind
{
    Headphones,
    Speakers,
    Offline
}

internal static class IconFactory
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public static Icon Create(TrayIconKind kind, int? batteryPercent = null, bool isCharging = false, bool showBatteryNumber = false)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            Color modeRing = kind switch
            {
                TrayIconKind.Headphones => Color.FromArgb(255, 34, 184, 214), // bright cyan
                TrayIconKind.Speakers => Color.FromArgb(255, 245, 158, 48),   // bright amber
                _ => Color.FromArgb(255, 110, 120, 134)                       // slate
            };

            if (showBatteryNumber && batteryPercent.HasValue)
            {
                int pct = Math.Clamp(batteryPercent.Value, 0, 100);
                Color fill = isCharging
                    ? Color.FromArgb(255, 18, 92, 54)      // emerald charging
                    : pct <= 15
                        ? Color.FromArgb(255, 185, 32, 32) // critical red
                        : pct <= 25
                            ? Color.FromArgb(255, 180, 82, 16) // low orange
                            : Color.FromArgb(255, 16, 22, 32); // crisp dark slate

                using var path = BuildRoundedRect(1, 1, 30, 30, 7);
                using (var fillBrush = new SolidBrush(fill))
                    g.FillPath(fillBrush, path);

                using (var ringPen = new Pen(modeRing, 2.6f))
                    g.DrawPath(ringPen, path);

                // Subtle bottom battery bar inside the pill
                float barMaxW = 22f;
                float barW = Math.Max(2f, barMaxW * (pct / 100f));
                Color barColor = isCharging
                    ? Color.FromArgb(255, 52, 211, 153)
                    : pct <= 15
                        ? Color.FromArgb(255, 255, 110, 100)
                        : pct <= 25
                            ? Color.FromArgb(255, 255, 190, 64)
                            : modeRing;
                using (var barBg = new SolidBrush(Color.FromArgb(90, 255, 255, 255)))
                    g.FillRectangle(barBg, 5, 25, barMaxW, 3);
                using (var barFg = new SolidBrush(barColor))
                    g.FillRectangle(barFg, 5, 25, barW, 3);

                // Bold centered battery number
                string text = pct >= 100 ? "100" : pct.ToString();
                float fontSize = pct >= 100 ? 11f : 14.5f;
                using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
                using var textBrush = new SolidBrush(Color.White);
                var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(text, font, textBrush, new RectangleF(0, 1, size, 24), sf);
            }
            else
            {
                Color bg = kind switch
                {
                    TrayIconKind.Headphones => Color.FromArgb(255, 22, 138, 173),
                    TrayIconKind.Speakers => Color.FromArgb(255, 234, 132, 32),
                    _ => Color.FromArgb(255, 88, 96, 108)
                };

                using (var brush = new SolidBrush(bg))
                {
                    g.FillEllipse(brush, 1, 1, 30, 30);
                }

                using var whitePen = new Pen(Color.White, 2.6f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                };
                using var whiteBrush = new SolidBrush(Color.White);

                if (kind == TrayIconKind.Headphones)
                {
                    g.DrawArc(whitePen, 7, 7, 18, 18, 180, 180);
                    using var l = BuildRoundedRect(5.5f, 15f, 5.5f, 9f, 2f);
                    using var r = BuildRoundedRect(21f, 15f, 5.5f, 9f, 2f);
                    g.FillPath(whiteBrush, l);
                    g.FillPath(whiteBrush, r);
                }
                else if (kind == TrayIconKind.Speakers)
                {
                    g.FillRectangle(whiteBrush, 7, 12, 5, 8);
                    PointF[] cone =
                    [
                        new PointF(11, 12),
                        new PointF(17, 7.5f),
                        new PointF(17, 24.5f),
                        new PointF(11, 20)
                    ];
                    g.FillPolygon(whiteBrush, cone);
                    using var wavePen = new Pen(Color.White, 2.2f)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round
                    };
                    g.DrawArc(wavePen, 16.5f, 11.5f, 6, 9, -45, 90);
                    g.DrawArc(wavePen, 18.5f, 8.5f, 8, 15, -45, 90);
                }
                else
                {
                    g.FillEllipse(whiteBrush, 10, 14, 3.5f, 3.5f);
                    g.FillEllipse(whiteBrush, 14.5f, 14, 3.5f, 3.5f);
                    g.FillEllipse(whiteBrush, 19, 14, 3.5f, 3.5f);
                }
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath BuildRoundedRect(float x, float y, float w, float h, float r)
    {
        float d = r * 2f;
        var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
