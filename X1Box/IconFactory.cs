using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace X1Box;

internal enum TrayIconKind
{
    Headphones,
    Speakers,
    Offline
}

internal static class IconFactory
{
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    // Hand-tuned 6x10 pixel-grid digits for ultra-crisp 1080p (16x16 native) legibility — zero font blur.
    private static readonly Dictionary<char, string[]> Glyphs6x10 = new()
    {
        ['0'] = [".####.", "######", "##..##", "##..##", "##..##", "##..##", "##..##", "##..##", "######", ".####."],
        ['1'] = ["..##..", ".###..", "####..", "..##..", "..##..", "..##..", "..##..", "..##..", "######", "######"],
        ['2'] = [".####.", "######", "##..##", "....##", "...##.", "..##..", ".##...", "##....", "######", "######"],
        ['3'] = [".####.", "######", "....##", "....##", ".####.", ".####.", "....##", "....##", "######", ".####."],
        ['4'] = ["...##.", "..###.", ".####.", "##.##.", "##.##.", "######", "######", "...##.", "...##.", "...##."],
        ['5'] = ["######", "######", "##....", "##....", "#####.", "######", "....##", "....##", "######", ".####."],
        ['6'] = [".####.", "######", "##....", "##....", "#####.", "######", "##..##", "##..##", "######", ".####."],
        ['7'] = ["######", "######", "....##", "...##.", "...##.", "..##..", "..##..", ".##...", ".##...", ".##..."],
        ['8'] = [".####.", "######", "##..##", "##..##", ".####.", ".####.", "##..##", "##..##", "######", ".####."],
        ['9'] = [".####.", "######", "##..##", "##..##", "######", ".#####", "....##", "....##", "######", ".####."],
    };

    private static readonly Dictionary<char, string[]> GlyphsCompact = new()
    {
        ['1'] = [".##", "###", ".##", ".##", ".##", ".##", ".##", ".##", "###", "###"],
        ['0'] = [".###.", "##.##", "##.##", "##.##", "##.##", "##.##", "##.##", "##.##", "##.##", ".###."],
    };

    public static Icon Create(TrayIconKind kind, int? batteryPercent = null, bool isCharging = false, bool showBatteryNumber = false)
    {
        int targetW = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
        int targetH = Math.Max(16, GetSystemMetrics(SM_CYSMICON));

        if (showBatteryNumber && batteryPercent.HasValue)
        {
            using var native16 = RenderBattery16(kind, Math.Clamp(batteryPercent.Value, 0, 100), isCharging);
            return ScaleAndWrap(native16, targetW, targetH);
        }

        // Vector fallback when headset is offline or battery number overlay is disabled.
        using var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            Color bg = kind switch
            {
                TrayIconKind.Headphones => Color.FromArgb(255, 22, 138, 173),
                TrayIconKind.Speakers => Color.FromArgb(255, 234, 132, 32),
                _ => Color.FromArgb(255, 88, 96, 108)
            };

            using (var brush = new SolidBrush(bg))
                g.FillEllipse(brush, 1, 1, 30, 30);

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
        return BitmapToIcon(bmp);
    }

    public static Icon CreateMouse(int? batteryPercent, bool isCharging)
    {
        int targetW = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
        int targetH = Math.Max(16, GetSystemMetrics(SM_CYSMICON));
        using var bmp = new Bitmap(16, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);

        if (batteryPercent.HasValue)
        {
            int pct = Math.Clamp(batteryPercent.Value, 0, 100);
            Color fg = isCharging
                ? Color.FromArgb(255, 52, 232, 158)        // emerald charging
                : pct <= 10
                    ? Color.FromArgb(255, 255, 77, 77)     // critical red
                    : pct <= 20
                        ? Color.FromArgb(255, 255, 148, 36) // low orange
                        : Color.FromArgb(255, 90, 240, 120); // Razer green normal

            DrawBatteryDigits(bmp, pct, dy: 4, fg, Color.FromArgb(190, 0, 0, 0));

            // Distinct mouse cue: split left/right button top arc + white center scroll wheel
            for (int x = 3; x <= 6; x++) bmp.SetPixel(x, 0, fg);
            for (int x = 9; x <= 12; x++) bmp.SetPixel(x, 0, fg);
            bmp.SetPixel(2, 1, fg); bmp.SetPixel(13, 1, fg);
            bmp.SetPixel(7, 1, Color.White); bmp.SetPixel(8, 1, Color.White);
            bmp.SetPixel(7, 2, fg); bmp.SetPixel(8, 2, fg);

            if (isCharging)
            {
                Color chg = Color.FromArgb(255, 52, 232, 158);
                for (int x = 3; x <= 12; x++) bmp.SetPixel(x, 15, chg);
            }
        }
        else
        {
            // Offline / asleep slate mouse silhouette
            Color fg = Color.FromArgb(255, 150, 160, 174);
            for (int x = 6; x <= 9; x++) { bmp.SetPixel(x, 2, fg); bmp.SetPixel(x, 13, fg); }
            for (int y = 4; y <= 11; y++) { bmp.SetPixel(4, y, fg); bmp.SetPixel(11, y, fg); }
            bmp.SetPixel(5, 3, fg); bmp.SetPixel(10, 3, fg);
            bmp.SetPixel(5, 12, fg); bmp.SetPixel(10, 12, fg);
            for (int x = 5; x <= 10; x++) bmp.SetPixel(x, 6, fg);
            bmp.SetPixel(7, 4, fg); bmp.SetPixel(8, 4, fg);
            bmp.SetPixel(7, 5, fg); bmp.SetPixel(8, 5, fg);
        }

        return ScaleAndWrap(bmp, targetW, targetH);
    }

    private static Bitmap RenderBattery16(TrayIconKind kind, int pct, bool isCharging)
    {
        var bmp = new Bitmap(16, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        Color shadow = Color.FromArgb(190, 0, 0, 0);

        bool isHeadphones = kind == TrayIconKind.Headphones;

        // State color: instant distinction from FanControl's green/blue temps + clear battery urgency
        Color fg = isCharging
            ? Color.FromArgb(255, 52, 232, 158)       // emerald = charging
            : pct <= 15
                ? Color.FromArgb(255, 255, 77, 77)    // red = critical
                : pct <= 25
                    ? Color.FromArgb(255, 255, 148, 36) // orange = low
                    : isHeadphones
                        ? Color.FromArgb(255, 56, 225, 255) // bright cyan = headphones
                        : kind == TrayIconKind.Speakers
                            ? Color.FromArgb(255, 255, 188, 40) // bright amber = speakers
                            : Color.FromArgb(255, 210, 218, 230); // neutral slate

        // Giant pixel-crisp digits on transparent background
        int dy = isHeadphones ? 4 : 1;
        DrawBatteryDigits(bmp, pct, dy, fg, shadow);

        // Unmistakable headset cue: slim top headphone headband OR slim bottom soundbar bar
        if (isHeadphones)
        {
            for (int x = 3; x <= 12; x++) bmp.SetPixel(x, 0, fg);
            bmp.SetPixel(1, 1, fg); bmp.SetPixel(2, 1, fg);
            bmp.SetPixel(13, 1, fg); bmp.SetPixel(14, 1, fg);
            bmp.SetPixel(1, 2, fg); bmp.SetPixel(2, 2, fg);
            bmp.SetPixel(13, 2, fg); bmp.SetPixel(14, 2, fg);
        }
        else
        {
            for (int x = 2; x <= 13; x++) bmp.SetPixel(x, 15, fg);
            for (int x = 4; x <= 11; x++) bmp.SetPixel(x, 14, fg);
        }

        if (isCharging && isHeadphones)
        {
            Color chg = Color.FromArgb(255, 52, 232, 158);
            for (int x = 3; x <= 12; x++) bmp.SetPixel(x, 15, chg);
        }

        return bmp;
    }

    private static Icon ScaleAndWrap(Bitmap native16, int targetW, int targetH)
    {
        if (targetW == 16 && targetH == 16)
            return BitmapToIcon(native16);

        using var scaled = new Bitmap(targetW, targetH, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.Clear(Color.Transparent);
            g.DrawImage(native16, 0, 0, targetW, targetH);
        }
        return BitmapToIcon(scaled);
    }

    private static void DrawBatteryDigits(Bitmap bmp, int pct, int dy, Color fg, Color shadow)
    {
        if (pct >= 100)
        {
            DrawGlyph(bmp, GlyphsCompact['1'], 0, dy, fg, shadow);
            DrawGlyph(bmp, GlyphsCompact['0'], 4, dy, fg, shadow);
            DrawGlyph(bmp, GlyphsCompact['0'], 10, dy, fg, shadow);
        }
        else if (pct >= 10)
        {
            string s = pct.ToString();
            DrawGlyph(bmp, Glyphs6x10[s[0]], 1, dy, fg, shadow);
            DrawGlyph(bmp, Glyphs6x10[s[1]], 9, dy, fg, shadow);
        }
        else
        {
            DrawGlyph(bmp, Glyphs6x10[pct.ToString()[0]], 5, dy, fg, shadow);
        }
    }

    private static void DrawGlyph(Bitmap bmp, string[] rows, int ox, int oy, Color color, Color shadow)
    {
        for (int r = 0; r < rows.Length; r++)
        {
            string line = rows[r];
            for (int c = 0; c < line.Length; c++)
            {
                if (line[c] == '#')
                {
                    int sx = ox + c + 1, sy = oy + r + 1;
                    if (sx >= 0 && sx < bmp.Width && sy >= 0 && sy < bmp.Height && bmp.GetPixel(sx, sy).A == 0)
                        bmp.SetPixel(sx, sy, shadow);
                }
            }
        }
        for (int r = 0; r < rows.Length; r++)
        {
            string line = rows[r];
            for (int c = 0; c < line.Length; c++)
            {
                if (line[c] == '#')
                {
                    int px = ox + c, py = oy + r;
                    if (px >= 0 && px < bmp.Width && py >= 0 && py < bmp.Height)
                        bmp.SetPixel(px, py, color);
                }
            }
        }
    }

    private static Icon BitmapToIcon(Bitmap bmp)
    {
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
