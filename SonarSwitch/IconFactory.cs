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

    public static Icon Create(TrayIconKind kind)
    {
        const int size = 32;
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            Color bg = kind switch
            {
                TrayIconKind.Headphones => Color.FromArgb(255, 22, 138, 173), // crisp cyan-teal
                TrayIconKind.Speakers => Color.FromArgb(255, 234, 132, 32),   // warm amber
                _ => Color.FromArgb(255, 88, 96, 108)                         // muted slate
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
                // Headband arc
                g.DrawArc(whitePen, 7, 7, 18, 18, 180, 180);
                // Earcups
                g.FillRoundedRectangleCompat(whiteBrush, 5.5f, 15f, 5.5f, 9f, 2f);
                g.FillRoundedRectangleCompat(whiteBrush, 21f, 15f, 5.5f, 9f, 2f);
            }
            else if (kind == TrayIconKind.Speakers)
            {
                // Speaker body + cone
                g.FillRectangle(whiteBrush, 7, 12, 5, 8);
                PointF[] cone =
                [
                    new PointF(11, 12),
                    new PointF(17, 7.5f),
                    new PointF(17, 24.5f),
                    new PointF(11, 20)
                ];
                g.FillPolygon(whiteBrush, cone);
                // Sound waves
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
                // Simple slash/wait indicator
                g.FillEllipse(whiteBrush, 10, 14, 3.5f, 3.5f);
                g.FillEllipse(whiteBrush, 14.5f, 14, 3.5f, 3.5f);
                g.FillEllipse(whiteBrush, 19, 14, 3.5f, 3.5f);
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

    private static void FillRoundedRectangleCompat(this Graphics g, Brush brush, float x, float y, float w, float h, float r)
    {
        float d = r * 2;
        using var path = new GraphicsPath();
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        g.FillPath(brush, path);
    }
}
