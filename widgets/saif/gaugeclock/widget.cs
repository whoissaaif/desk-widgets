using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using DeskWidgets;
using DeskWidgets.Widgets;

// A clock drawn as an instrument. The dial is half again as wide as the card and it is the dial
// that turns: the needle never moves, the scale comes to it, and only the part of the scale near
// the needle is sharp. Everything further round lies under frosted glass, which is what keeps a
// dial this size from filling the card with clutter.
//
// Three scales. On 12 hours the needle reads the time on its own. On 60 minutes, the one it
// starts on, the dial turns once an hour. On 60 seconds the figures in the corner carry the time
// and the dial becomes the second hand. Sweep moves it continuously; Step snaps it to whole
// units, which is one redraw a second at most and the cheapest way to run it.
[DeskWidget(Name = "Gauge Clock",
    Description = "A clock whose dial turns behind frosted glass while the needle stays put")]
public sealed class GaugeClock : CardWidget
{
    // ---------- the layout, in points on the 170 pt square card ----------
    const float Design = 170;
    const float CX = 58, CY = 59.5f;            // the dial's centre: a third in, a third down
    const float ROuter = 114, RMajor = 99, RMinor = 107, RNumber = 90;
    const float RSpokeIn = 13, RSpokeOut = 84;
    const float NeedleAngle = 125;              // where the needle points, always
    const float NeedleBack = 1.5f, NeedleTip = 59, AccentFrom = 17, AccentTo = 50;
    const float HubR = 5.25f, Inset = 11, PillH = 22, Pad = 7.5f, DotR = 2;

    sealed class Look
    {
        public Color Card, Glow, Mark, Spoke, Number, Needle, Hub, Pill, PillInk, Dot;
    }

    static readonly Look WhiteLook = new Look
    {
        Card = Rgb(0xDBDAE0), Glow = Color.FromArgb(165, 255, 255, 255), Mark = Rgb(0xC3C2CB),
        Spoke = Rgb(0xD1D0D8), Number = Rgb(0xACABB5), Needle = Color.White, Hub = Color.White,
        Pill = Color.FromArgb(235, 255, 255, 255), PillInk = Rgb(0x1D1D1F), Dot = Rgb(0xFF9500)
    };

    static readonly Look BlackLook = new Look
    {
        Card = Rgb(0x0D0D0E), Glow = Color.FromArgb(26, 255, 255, 255), Mark = Rgb(0x44444A),
        Spoke = Rgb(0x232326), Number = Rgb(0x6A6A71), Needle = Rgb(0xF7F7F8), Hub = Rgb(0x2E2E31),
        Pill = Rgb(0x1B1B1D), PillInk = Color.White, Dot = Rgb(0xFF9F0A)
    };

    static readonly string[][] Accents =
    {
        new[] { "lime", "Lime", "8BD34A" },
        new[] { "green", "Green", "30D158" },
        new[] { "orange", "Orange", "FF9F0A" },
        new[] { "blue", "Blue", "0A84FF" }
    };

    public GaugeClock(Section settings) : base(settings, CardSize.Small) { }

    protected override string DefaultFace { get { return "light"; } }
    protected override bool SquareResize { get { return true; } }

    protected override string[][] AppearanceChoices
    {
        get
        {
            return new[]
            {
                new[] { "light", "White" },
                new[] { "dark", "Black" },
                new[] { "vibrant", "Vibrant" }
            };
        }
    }

    Look Style { get { return Face == "dark" ? BlackLook : WhiteLook; } }
    string Dial { get { return Settings.Get("dial", "minute"); } }
    bool Step { get { return Settings.Get("motion", "sweep") == "step"; } }

    Color Accent
    {
        get
        {
            string want = Settings.Get("accent", "lime");
            foreach (string[] a in Accents)
                if (a[0] == want) return Rgb(int.Parse(a[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            return Rgb(0x8BD34A);
        }
    }

    protected override Color CardBackground(Palette pal)
    {
        return IsVibrant ? pal.Bg : Style.Card;
    }

    protected override void BuildWidgetMenu(PopupMenu menu)
    {
        var dial = menu.AddSubmenu("Dial");
        string nowDial = Dial;
        dial.AddChoice("12 Hours", nowDial == "hour", delegate { Settings.Set("dial", "hour"); Changed(); });
        dial.AddChoice("60 Minutes", nowDial == "minute", delegate { Settings.Set("dial", "minute"); Changed(); });
        dial.AddChoice("60 Seconds", nowDial == "second", delegate { Settings.Set("dial", "second"); Changed(); });

        var motion = menu.AddSubmenu("Motion");
        bool step = Step;
        motion.AddChoice("Sweep", !step, delegate { Settings.Set("motion", "sweep"); Changed(); });
        motion.AddChoice("Step", step, delegate { Settings.Set("motion", "step"); Changed(); });

        var colour = menu.AddSubmenu("Dial Colour");
        string nowAccent = Settings.Get("accent", "lime");
        foreach (string[] a in Accents)
        {
            string id = a[0];
            colour.AddChoice(a[1], nowAccent == id, delegate { Settings.Set("accent", id); Changed(); });
        }
    }

    // ---------- when to draw ----------
    // Only as often as the dial actually moves, and not at all while something covers the widget.
    protected override int NextFrameDelay()
    {
        if (!IsHandleCreated) return -1;
        if (IsCovered()) return 1000;
        DateTime now = DateTime.Now;
        int toSecond = 1000 - now.Millisecond + 10;
        int toMinute = (59 - now.Second) * 1000 + toSecond;
        string dial = Dial;
        if (Step) return dial == "second" ? toSecond : toMinute;
        if (dial == "second") return 110;          // six degrees a second: worth a frame
        if (dial == "minute") return 1000;         // a tenth of a degree a second
        return toMinute;                           // the hour dial moves half a degree a minute
    }

    // ---------- the frosted glass ----------
    // GDI+ has no blur, so the dial is drawn once into a bitmap, shrunk, and drawn back enlarged:
    // the same trick the app uses for the frosted wallpaper. Over that goes the sharp copy with
    // its alpha multiplied by a fixed ramp, so the scale comes out of the fog towards the needle.
    Bitmap sharp, soft;
    Graphics sharpG, softG;
    ImageAttributes faded;
    byte[] ramp, pixels;
    int builtFor;

    void Ensure(int w, int h)
    {
        int key = w * 65536 + h;
        if (builtFor == key && sharp != null) return;
        Release();
        sharp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        sharpG = Graphics.FromImage(sharp);
        int sw = Math.Max(6, w / 3), sh = Math.Max(6, h / 3);
        soft = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
        softG = Graphics.FromImage(soft);
        softG.InterpolationMode = InterpolationMode.HighQualityBilinear;

        // The ramp runs across the card from the far corner to the needle: nothing at the start,
        // a quarter at four tenths of the way, everything by the end.
        ramp = new byte[w * h];
        float ax = 0.08f * w, ay = 0.05f * h, bx = 0.78f * w, by = 0.95f * h;
        float dx = bx - ax, dy = by - ay, len = dx * dx + dy * dy;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float t = len > 0 ? ((x - ax) * dx + (y - ay) * dy) / len : 1f;
                if (t < 0) t = 0; else if (t > 1) t = 1;
                float v = t <= 0.4f ? t / 0.4f * 0.26f : 0.26f + (t - 0.4f) / 0.6f * 0.74f;
                ramp[y * w + x] = (byte)(v * 255);
            }

        var matrix = new ColorMatrix();
        matrix.Matrix33 = 0.55f;               // the blurred copy, a little over half there
        faded = new ImageAttributes();
        faded.SetColorMatrix(matrix, ColorMatrixFlag.Default, ColorAdjustType.Bitmap);
        builtFor = key;
    }

    void Release()
    {
        if (sharpG != null) { sharpG.Dispose(); sharpG = null; }
        if (softG != null) { softG.Dispose(); softG = null; }
        if (sharp != null) { sharp.Dispose(); sharp = null; }
        if (soft != null) { soft.Dispose(); soft = null; }
        if (faded != null) { faded.Dispose(); faded = null; }
        ramp = null;
        builtFor = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { Release(); if (numbers != null) { numbers.Dispose(); numbers = null; } }
        base.Dispose(disposing);
    }

    // Multiply the bitmap's alpha by the ramp. One pass over the card at most once a second.
    void Fade(Bitmap bm)
    {
        BitmapData d = bm.LockBits(new Rectangle(0, 0, bm.Width, bm.Height),
            ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int w = bm.Width, h = bm.Height, stride = d.Stride, n = stride * h;
            if (pixels == null || pixels.Length < n) pixels = new byte[n];
            Marshal.Copy(d.Scan0, pixels, 0, n);
            for (int y = 0; y < h; y++)
            {
                int row = y * stride, mask = y * w;
                for (int x = 0; x < w; x++)
                {
                    int i = row + x * 4;
                    int a = pixels[i + 3];
                    if (a != 0) pixels[i + 3] = (byte)(a * ramp[mask + x] / 255);
                }
            }
            Marshal.Copy(pixels, 0, d.Scan0, n);
        }
        finally { bm.UnlockBits(d); }
    }

    // ---------- drawing ----------
    Font numbers;
    float unit;                                 // pixels to a design point
    float ox, oy;                               // the card's own margin when it is not square

    PointF At(float angle, float radius)
    {
        double t = angle * Math.PI / 180;
        return new PointF(CX + radius * (float)Math.Sin(t), CY - radius * (float)Math.Cos(t));
    }

    protected override void DrawContent(Graphics g, Palette pal)
    {
        int w = (int)Math.Round(W), h = (int)Math.Round(H);
        if (w < 24 || h < 24) return;
        Ensure(w, h);

        unit = Math.Min(w, h) / Design;
        ox = (w - unit * Design) / 2;
        oy = (h - unit * Design) / 2;
        if (numbers == null) numbers = new Font("Segoe UI", 12f, FontStyle.Regular, GraphicsUnit.Pixel);

        Look look = Style;
        Color mark = IsVibrant ? Color.FromArgb(150, 255, 255, 255) : look.Mark;
        Color spoke = IsVibrant ? Color.FromArgb(60, 255, 255, 255) : look.Spoke;
        Color number = IsVibrant ? Color.FromArgb(190, 255, 255, 255) : look.Number;

        DateTime now = IsHandleCreated ? DateTime.Now : new DateTime(2026, 1, 1, 4, 45, 20);
        string dial = Dial;
        double units, perTurn;
        if (dial == "hour") { units = (now.Hour % 12) + now.Minute / 60.0 + now.Second / 3600.0; perTurn = 12; }
        else if (dial == "second") { units = now.Second + now.Millisecond / 1000.0; perTurn = 60; }
        else { units = now.Minute + now.Second / 60.0; perTurn = 60; }
        if (Step) units = Math.Floor(units);
        float angle = (float)(NeedleAngle - units / perTurn * 360);

        if (!IsVibrant) Glow(g, look);

        sharpG.Clear(Color.Transparent);
        PaintDial(sharpG, angle, dial, mark, spoke, number);

        softG.Clear(Color.Transparent);
        softG.DrawImage(sharp, new Rectangle(0, 0, soft.Width, soft.Height));

        InterpolationMode was = g.InterpolationMode;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(soft, new Rectangle(0, 0, w, h), 0, 0, soft.Width, soft.Height, GraphicsUnit.Pixel, faded);
        g.InterpolationMode = was;

        Fade(sharp);
        g.DrawImage(sharp, 0, 0, w, h);

        Needle(g, look);
        Corner(g, look, now);
    }

    // The card's own material: light coming in over the top left corner.
    void Glow(Graphics g, Look look)
    {
        using (GraphicsPath card = CardPath())
        using (var brush = new PathGradientBrush(card))
        {
            brush.CenterPoint = new PointF(W * 0.3f, H * 0.22f);
            brush.CenterColor = look.Glow;
            brush.SurroundColors = new[] { Color.FromArgb(0, look.Glow) };
            g.FillPath(brush, card);
        }
    }

    void PaintDial(Graphics g, float angle, string dial, Color mark, Color spoke, Color number)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        GraphicsState st = g.Save();
        g.TranslateTransform(ox, oy);
        g.ScaleTransform(unit, unit);
        g.TranslateTransform(CX, CY);
        g.RotateTransform(angle);
        g.TranslateTransform(-CX, -CY);

        // Twelve numbered bars; between them seven fine marks on the hour dial, and one for every
        // minute or second on the other two.
        int marks = dial == "hour" ? 96 : 60, every = dial == "hour" ? 8 : 5;
        using (var thin = new Pen(spoke, 0.45f))
        using (var fine = new Pen(mark, 1.2f))
        using (var bar = new Pen(Accent, 2.8f))
        {
            fine.StartCap = LineCap.Round; fine.EndCap = LineCap.Round;
            bar.StartCap = LineCap.Round; bar.EndCap = LineCap.Round;
            for (int i = 0; i < marks; i++)
            {
                float a = i * 360f / marks;
                if (i % every == 0)
                {
                    Line(g, bar, a, RMajor, ROuter);
                    Line(g, thin, a, RSpokeIn, RSpokeOut);
                }
                else Line(g, fine, a, RMinor, ROuter);
            }
        }

        using (var ink = new SolidBrush(number))
        using (var centred = new StringFormat())
        {
            centred.Alignment = StringAlignment.Center;
            centred.LineAlignment = StringAlignment.Center;
            for (int i = 1; i <= 12; i++)
            {
                float a = (i % 12) * 30f;
                PointF p = At(a, RNumber);
                GraphicsState num = g.Save();
                g.TranslateTransform(p.X, p.Y);
                g.RotateTransform(a);
                g.DrawString(dial == "hour" ? i.ToString(CultureInfo.InvariantCulture)
                    : (i * 5).ToString(CultureInfo.InvariantCulture), numbers, ink, 0, 0, centred);
                g.Restore(num);
            }
        }
        g.Restore(st);
    }

    static void Line(Graphics g, Pen pen, float angle, float r1, float r2)
    {
        double t = angle * Math.PI / 180;
        float sin = (float)Math.Sin(t), cos = (float)Math.Cos(t);
        g.DrawLine(pen, CX + r1 * sin, CY - r1 * cos, CX + r2 * sin, CY - r2 * cos);
    }

    void Needle(Graphics g, Look look)
    {
        float hx = ox + CX * unit, hy = oy + CY * unit;
        GraphicsState st = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(hx, hy);
        g.RotateTransform(NeedleAngle);

        // A white needle on a white card is invisible without something under it. Three passes of
        // a wide, barely-there line stand in for a soft shadow, which GDI+ has no filter for.
        for (int pass = 2; pass >= 1; pass--)
        {
            using (var shade = new Pen(Color.FromArgb(13, 0, 0, 0), (2.9f + pass * 1.4f) * unit))
            {
                shade.StartCap = LineCap.Round; shade.EndCap = LineCap.Round;
                g.DrawLine(shade, pass * 0.25f * unit, NeedleBack * unit,
                    pass * 0.25f * unit, -NeedleTip * unit);
            }
        }

        using (var shaft = new Pen(IsVibrant ? Color.White : look.Needle, 2.9f * unit))
        using (var tip = new Pen(Accent, 2.9f * unit))
        {
            shaft.StartCap = LineCap.Round; shaft.EndCap = LineCap.Round;
            tip.StartCap = LineCap.Round; tip.EndCap = LineCap.Round;
            g.DrawLine(shaft, 0, NeedleBack * unit, 0, -NeedleTip * unit);
            g.DrawLine(tip, 0, -AccentFrom * unit, 0, -AccentTo * unit);
        }
        g.Restore(st);

        FillCircle(g, Color.FromArgb(18, 0, 0, 0), hx + unit * 0.5f, hy + unit * 0.8f, (HubR + 1.6f) * unit);
        FillCircle(g, IsVibrant ? Color.White : look.Hub, hx, hy, HubR * unit);
    }

    // The figures and the half of the day, in two pills across the top.
    void Corner(Graphics g, Look look, DateTime now)
    {
        float pt = unit / Zoom;                                  // design points to type points
        Font digits = F(Round(11 * pt), "semibold");
        Font letter = F(Round(9 * pt), "semibold");
        Color pill = IsVibrant ? Color.FromArgb(70, 0, 0, 0) : look.Pill;
        Color ink = IsVibrant ? Color.White : look.PillInk;

        int hour = now.Hour % 12 == 0 ? 12 : now.Hour % 12;
        string time = hour.ToString("00", CultureInfo.InvariantCulture) + " "
            + now.Minute.ToString("00", CultureInfo.InvariantCulture);
        float h = PillH * unit, r = h / 2, pad = Pad * unit, gap = pad * 0.6f;
        float text = TextWidth(g, time, digits);
        float width = pad * 2 + text + gap + DotR * 2 * unit;
        float x = ox + Inset * unit, y = oy + Inset * unit;

        FillRound(g, pill, new RectangleF(x, y, width, h), r);
        Label(g, time, digits, ink, x + pad, y + (h - digits.GetHeight()) / 2, text + unit, StringAlignment.Near);
        FillCircle(g, IsVibrant ? Color.White : look.Dot, x + pad + text + gap + DotR * unit, y + h / 2, DotR * unit);

        float bx = ox + (Design - Inset) * unit - h;
        FillRound(g, pill, new RectangleF(bx, y, h, h), r);
        Label(g, now.Hour < 12 ? "A" : "P", letter, ink, bx + h / 2, y + (h - letter.GetHeight()) / 2,
            h, StringAlignment.Center);
    }

    // Type is cached by size, so a drag only ever asks for whole and half points.
    static float Round(float pt) { return (float)Math.Round(pt * 2, MidpointRounding.AwayFromZero) / 2; }
}
