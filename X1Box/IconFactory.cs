using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace X1Box;

internal enum TrayIconKind
{
    Headphones,
    Speakers,
    Offline
}

/// <summary>
/// Native 16x16 pixel-grid tray icons. The device is told by SHAPE, never by colour alone:
///   Headset  = open frame: headband + two bulging earcups around bright digits.
///   Speakers = base-heavy: big digits standing on an amber two-driver soundbar.
///   Mouse    = solid body with a scroll wheel; the digits sit inside the body.
/// A yellow bolt always means charging. Every pixel is fully opaque or fully
/// transparent, so nothing can blur at 100% DPI.
/// </summary>
internal static class IconFactory
{
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const int N = 16;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static readonly Color Dark = Color.FromArgb(255, 14, 18, 24);
    private static readonly Color White = Color.FromArgb(255, 255, 255, 255);
    private static readonly Color HeadsetCyan = Color.FromArgb(255, 30, 190, 255);  // constant identity colour
    private static readonly Color SpeakerAmber = Color.FromArgb(255, 255, 200, 50); // constant identity colour
    private static readonly Color Slate = Color.FromArgb(255, 168, 178, 192);       // offline / asleep / unknown output
    private static readonly Color MouseGreen = Color.FromArgb(255, 74, 230, 105);
    private static readonly Color ChargeGreen = Color.FromArgb(255, 80, 240, 130);
    private static readonly Color BoltYellow = Color.FromArgb(255, 255, 226, 60);
    private static readonly Color LowOrange = Color.FromArgb(255, 255, 146, 30);
    private static readonly Color CriticalRed = Color.FromArgb(255, 255, 76, 76);   // digits on the dark centre
    private static readonly Color CriticalBody = Color.FromArgb(255, 224, 28, 44);  // solid mouse body, white digits

    // Template legend: B = body colour, D = dark, W = white, Y = bolt yellow, '.' = leave as is.
    private static readonly string[] HeadsetFrame =
    [
        "....BBBBBBBB....",
        "..BBBBBBBBBBBB..",
        "..BBBDDDDDDBBB..",
        "..BBDDDDDDDDBB..",
        "..BDDDDDDDDDDB..",
        ".BDDDDDDDDDDDDB.",
        "BBDDDDDDDDDDDDBB",
        "BBDDDDDDDDDDDDBB",
        "BBDDDDDDDDDDDDBB",
        "BBDDDDDDDDDDDDBB",
        "BBDDDDDDDDDDDDBB",
        "BBDDDDDDDDDDDDBB",
        "BBDDDDDDDDDDDDBB",
        "BBDDDDDDDDDDDDBB",
        ".BDDDDDDDDDDDDB.",
        "...DDDDDDDDDD...",
    ];

    private static readonly string[] MouseChargingRim =
    [
        ".....BBBBBB.....",
        "...BBDDDDDDBB...",
        "..BBDDDDDDDDBB..",
        "..BDDDDDDDDDDB..",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        "..BDDDDDDDDDDB..",
        "...BBDDDDDDBB...",
        ".....BBBBBB.....",
    ];

    private static readonly string[] MouseBody =
    [
        ".....BDWWDB.....",
        "...BBBDWWDBBB...",
        "..BBBBDWWDBBBB..",
        "..BBBBDWWDBBBB..",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        "..BBBBBBBBBBBB..",
        "...BBBBBBBBBB...",
        ".....BBBBBB.....",
    ];

    private static readonly string[] SpeakerBase =
    [
        ".DDDDDDDDDDDDDD.",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        "DDDDDDDDDDDDDDDD",
        ".BBBBBBBBBBBBBB.",
        "BDDDBBBBBBBBDDDB",
        "BDBDBBBBBBBBDBDB",
        "BDDDBBBBBBBBDDDB",
        ".BBBBBBBBBBBBBB.",
    ];

    // Number-free pictograms: battery unknown, asleep, or number overlay disabled.
    private static readonly string[] HeadsetPictogram =
    [
        "................",
        "....BBBBBBBB....",
        "..BBBBBBBBBBBB..",
        ".BBB........BBB.",
        ".BB..........BB.",
        ".BB..........BB.",
        ".BB..........BB.",
        ".BBBB......BBBB.",
        "BBBBB......BBBBB",
        "BBBBB......BBBBB",
        "BBBBB......BBBBB",
        "BBBBB......BBBBB",
        "BBBBB......BBBBB",
        ".BBBB......BBBB.",
        "..BB........BB..",
        "................",
    ];

    private static readonly string[] SpeakerPictogram =
    [
        "................",
        "......BB........",
        ".....BBB....BB..",
        "....BBBB.....BB.",
        "...BBBBB..B...BB",
        "BBBBBBBB..BB..BB",
        "BBBBBBBB...BB.BB",
        "BBBBBBBB...BB.BB",
        "BBBBBBBB...BB.BB",
        "BBBBBBBB...BB.BB",
        "BBBBBBBB..BB..BB",
        "...BBBBB..B...BB",
        "....BBBB.....BB.",
        ".....BBB....BB..",
        "......BB........",
        "................",
    ];

    private static readonly string[] MousePictogram =
    [
        ".....BBBBBB.....",
        "...BBDDBBDDBB...",
        "..BDDDDBBDDDDB..",
        "..BDDDDBBDDDDB..",
        ".BBDDDDBBDDDDBB.",
        ".BDDDDDBBDDDDDB.",
        ".BBBBBBBBBBBBBB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BDDDDDDDDDDDDB.",
        ".BBDDDDDDDDDDBB.",
        "..BDDDDDDDDDDB..",
        "..BBDDDDDDDDBB..",
        "...BBBDDDDBBB...",
        ".....BBBBBB.....",
    ];

    // Charging bolt. Its dark surround keeps it readable on any body colour.
    private static readonly string[] Bolt =
    [
        "DDDYYD",
        "DDYYDD",
        "DYYYYD",
        "DDYYDD",
        ".YY...",
    ];

    // Same cue for the soundbar: a full dark cut-out, because yellow on amber would melt together.
    private static readonly string[] SoundbarBolt =
    [
        "DDDDYYDD",
        "DDDYYDDD",
        "DDYYYYDD",
        "DDDYYDDD",
        "DDYYDDDD",
    ];

    // 5x9 digits: two of them plus a 2px gap fill the 12px opening of the headset and mouse.
    private static readonly string[][] Digits5x9 =
    [
        [".###.", "#####", "##.##", "##.##", "##.##", "##.##", "##.##", "#####", ".###."],
        ["..##.", ".###.", "####.", "..##.", "..##.", "..##.", "..##.", "#####", "#####"],
        ["####.", "#####", "...##", "...##", ".###.", "##...", "##...", "#####", "#####"],
        ["####.", "#####", "...##", "...##", ".###.", "...##", "...##", "#####", "####."],
        ["##.##", "##.##", "##.##", "##.##", "#####", "#####", "...##", "...##", "...##"],
        ["#####", "#####", "##...", "####.", "#####", "...##", "...##", "#####", "####."],
        [".####", "#####", "##...", "####.", "#####", "##.##", "##.##", "#####", ".###."],
        ["#####", "#####", "...##", "...##", "..##.", "..##.", ".##..", ".##..", ".##.."],
        [".###.", "#####", "##.##", "##.##", ".###.", "##.##", "##.##", "#####", ".###."],
        [".###.", "#####", "##.##", "##.##", "#####", ".####", "...##", "#####", "####."],
    ];

    // 6x10 digits: two of them fill the full 16px width above the soundbar.
    private static readonly string[][] Digits6x10 =
    [
        [".####.", "######", "##..##", "##..##", "##..##", "##..##", "##..##", "##..##", "######", ".####."],
        ["..##..", ".###..", "####..", "..##..", "..##..", "..##..", "..##..", "..##..", "######", "######"],
        [".####.", "######", "##..##", "....##", "...##.", "..##..", ".##...", "##....", "######", "######"],
        [".####.", "######", "....##", "....##", ".####.", ".####.", "....##", "....##", "######", ".####."],
        ["...##.", "..###.", ".####.", "##.##.", "##.##.", "######", "######", "...##.", "...##.", "...##."],
        ["######", "######", "##....", "##....", "#####.", "######", "....##", "....##", "######", ".####."],
        [".####.", "######", "##....", "##....", "#####.", "######", "##..##", "##..##", "######", ".####."],
        ["######", "######", "....##", "...##.", "...##.", "..##..", "..##..", ".##...", ".##...", ".##..."],
        [".####.", "######", "##..##", "##..##", ".####.", ".####.", "##..##", "##..##", "######", ".####."],
        [".####.", "######", "##..##", "##..##", "######", ".#####", "....##", "....##", "######", ".####."],
    ];

    // "100" is drawn as one tuned block per digit area.
    private static readonly string[] Hundred12x9 =
    [
        "##..##...##.",
        "##.####.####",
        "##.#..#.#..#",
        "##.#..#.#..#",
        "##.#..#.#..#",
        "##.#..#.#..#",
        "##.#..#.#..#",
        "##.####.####",
        "##..##...##.",
    ];

    private static readonly string[] Hundred15x10 =
    [
        ".##..###...###.",
        "###.#####.#####",
        "###.##.##.##.##",
        ".##.##.##.##.##",
        ".##.##.##.##.##",
        ".##.##.##.##.##",
        ".##.##.##.##.##",
        ".##.##.##.##.##",
        ".##.#####.#####",
        ".##..###...###.",
    ];

    public static Icon Create(TrayIconKind kind, int? batteryPercent = null, bool isCharging = false, bool showBatteryNumber = false)
    {
        using var native16 = RenderAudio16(kind, showBatteryNumber ? batteryPercent : null, isCharging);
        return ScaleAndWrap(native16);
    }

    public static Icon CreateMouse(int? batteryPercent, bool isCharging)
    {
        using var native16 = RenderMouse16(batteryPercent, isCharging);
        return ScaleAndWrap(native16);
    }

    private static Bitmap RenderAudio16(TrayIconKind kind, int? batteryPercent, bool isCharging)
    {
        var bmp = NewCanvas();
        bool speakers = kind == TrayIconKind.Speakers;
        Color body = kind switch
        {
            TrayIconKind.Headphones => HeadsetCyan,
            TrayIconKind.Speakers => SpeakerAmber,
            _ => Slate
        };

        if (batteryPercent is not int raw)
        {
            Stamp(bmp, speakers ? SpeakerPictogram : HeadsetPictogram, 0, 0, body);
            return bmp;
        }

        // The frame keeps its identity colour in every state; only the digits carry urgency.
        // Yellow digits = charging (consistent across both headset and mouse!).
        int pct = Math.Clamp(raw, 0, 100);
        Color digits = isCharging ? BoltYellow
            : pct <= 15 ? CriticalRed
            : pct <= 25 ? LowOrange
            : White;

        if (speakers)
        {
            Stamp(bmp, SpeakerBase, 0, 0, body);
            if (isCharging) Stamp(bmp, SoundbarBolt, 4, 11, body);
            DrawWideNumber(bmp, pct, 0, digits);
        }
        else
        {
            Stamp(bmp, HeadsetFrame, 0, 0, body);
            if (isCharging)
            {
                // Clean yellow charging top strip (matches mouse yellow charging cue, zero digit overlap).
                for (int x = 5; x <= 10; x++) bmp.SetPixel(x, 0, BoltYellow);
                for (int x = 5; x <= 10; x++) bmp.SetPixel(x, 1, BoltYellow);
            }
            DrawNumber(bmp, pct, 6, digits);
        }
        return bmp;
    }

    private static Bitmap RenderMouse16(int? batteryPercent, bool isCharging)
    {
        var bmp = NewCanvas();
        if (batteryPercent is not int raw)
        {
            Stamp(bmp, MousePictogram, 0, 0, Slate); // hollow = asleep / not detected
            return bmp;
        }

        int pct = Math.Clamp(raw, 0, 100);
        bool critical = !isCharging && pct <= 10;
        Color body = isCharging ? MouseGreen
            : critical ? CriticalBody
            : pct <= 20 ? LowOrange
            : MouseGreen;

        if (isCharging)
        {
            // Zero-overlap high-contrast charging state: dark body + green rim + yellow wheel & digits.
            Stamp(bmp, MouseChargingRim, 0, 0, MouseGreen);
            bmp.SetPixel(7, 1, BoltYellow);
            bmp.SetPixel(8, 1, BoltYellow);
            bmp.SetPixel(7, 2, BoltYellow);
            bmp.SetPixel(8, 2, BoltYellow);
            DrawNumber(bmp, pct, 5, BoltYellow);
            return bmp;
        }

        Stamp(bmp, MouseBody, 0, 0, body);
        DrawNumber(bmp, pct, 5, critical ? White : Dark);
        return bmp;
    }

    /// <summary>Draws 0-100 in the 12x9 area starting at column 2.</summary>
    private static void DrawNumber(Bitmap bmp, int pct, int y, Color color)
    {
        if (pct >= 100)
        {
            Stamp(bmp, Hundred12x9, 2, y, color);
        }
        else if (pct >= 10)
        {
            Stamp(bmp, Digits5x9[pct / 10], 2, y, color);
            Stamp(bmp, Digits5x9[pct % 10], 9, y, color);
        }
        else
        {
            Stamp(bmp, Digits6x10[pct], 5, y, color, skipRow: 3); // 6x9: wider than a paired digit
        }
    }

    /// <summary>Draws 0-100 in the full-width 16x10 area.</summary>
    private static void DrawWideNumber(Bitmap bmp, int pct, int y, Color color)
    {
        if (pct >= 100)
        {
            Stamp(bmp, Hundred15x10, 0, y, color);
        }
        else if (pct >= 10)
        {
            Stamp(bmp, Digits6x10[pct / 10], 1, y, color);
            Stamp(bmp, Digits6x10[pct % 10], 9, y, color);
        }
        else
        {
            Stamp(bmp, Digits6x10[pct], 5, y, color);
        }
    }

    private static Bitmap NewCanvas() => new(N, N, PixelFormat.Format32bppArgb);

    private static void Stamp(Bitmap bmp, string[] rows, int ox, int oy, Color color, int skipRow = -1)
    {
        int y = oy;
        for (int r = 0; r < rows.Length; r++)
        {
            if (r == skipRow) continue;
            string row = rows[r];
            for (int c = 0; c < row.Length; c++)
            {
                Color? px = row[c] switch
                {
                    'B' or '#' => color,
                    'D' => Dark,
                    'W' => White,
                    'Y' => BoltYellow,
                    _ => null
                };
                int x = ox + c;
                if (px is Color p && x >= 0 && x < N && y >= 0 && y < N)
                    bmp.SetPixel(x, y, p);
            }
            y++;
        }
    }

    private static Icon ScaleAndWrap(Bitmap native16)
    {
        int targetW = Math.Max(N, GetSystemMetrics(SM_CXSMICON));
        int targetH = Math.Max(N, GetSystemMetrics(SM_CYSMICON));
        if (targetW == N && targetH == N)
            return BitmapToIcon(native16);

        using var scaled = ScaleNearest(native16, targetW, targetH);
        return BitmapToIcon(scaled);
    }

    private static Bitmap ScaleNearest(Bitmap native16, int targetW, int targetH)
    {
        var scaled = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(scaled);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(native16, new Rectangle(0, 0, targetW, targetH), 0, 0, N, N, GraphicsUnit.Pixel);
        return scaled;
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
}