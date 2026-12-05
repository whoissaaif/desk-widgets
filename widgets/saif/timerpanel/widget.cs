using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Media;
using DeskWidgets;
using DeskWidgets.Widgets;

// A timer across one card: the time left in big figures with a Stop pill on the left, and a ring
// on the right whose middle is the play / pause button. The ring is the share of the set time
// still to run.
//
// The end time is kept in settings as a UTC tick count, so the countdown survives a restart and
// nothing has to tick while the PC is asleep.
[DeskWidget(Name = "Timer Panel", Description = "A countdown and a ring you start and stop from the card")]
public sealed class TimerPanel : CardWidget
{
    static readonly int[] Lengths = { 5, 10, 20, 25, 45, 60 };

    sealed class Look
    {
        public Color Panel, Tile, Ink, Soft, Pill, PillInk, Track, Ring, Knob, KnobInk;
    }

    static readonly Look DarkLook = new Look
    {
        Panel = Rgb(0x1C1C1E), Tile = Rgb(0x11465F), Ink = Color.White, Soft = Rgb(0x98989F),
        Pill = Rgb(0x2C2C2E), PillInk = Color.White, Track = Rgb(0x1B6382), Ring = Rgb(0x32D8F0),
        Knob = Rgb(0x0B2A3A), KnobInk = Color.White
    };

    static readonly Look LightLook = new Look
    {
        Panel = Color.White, Tile = Rgb(0xDFF3FA), Ink = Rgb(0x1D1D1F), Soft = Rgb(0x6E6E73),
        Pill = Rgb(0xF2F2F7), PillInk = Rgb(0x1D1D1F), Track = Rgb(0xA9D9E8), Ring = Rgb(0x0A6E88),
        Knob = Color.White, KnobInk = Rgb(0x0A6E88)
    };

    // Colour: the app's own accent instead of the cyan, for people who keep one hue on screen.
    static readonly Look ColourLook = new Look
    {
        Panel = Rgb(0x1C1C1E), Tile = Rgb(0x3A2A12), Ink = Color.White, Soft = Rgb(0x98989F),
        Pill = Rgb(0x2C2C2E), PillInk = Color.White, Track = Rgb(0x5E4316), Ring = Rgb(0xFF9F0A),
        Knob = Rgb(0x241804), KnobInk = Color.White
    };

    public TimerPanel(Section settings) : base(settings, true) { }

    int LengthMin { get { return Settings.GetInt("length", 20); } }
    int LengthSec { get { return LengthMin * 60; } }
    bool Running { get { return Settings.Get("ends", "").Length > 0; } }

    int SecondsLeft
    {
        get
        {
            if (Running)
            {
                long ends;
                if (!long.TryParse(Settings.Get("ends", ""), out ends)) return 0;
                return Math.Max(0, (int)Math.Ceiling((new DateTime(ends, DateTimeKind.Utc) - DateTime.UtcNow).TotalSeconds));
            }
            return Math.Min(LengthSec, Settings.GetInt("left", LengthSec));
        }
    }

    protected override string[][] AppearanceChoices
    {
        get
        {
            return new[]
            {
                new[] { "dark", "Dark" },
                new[] { "light", "Light" },
                new[] { "colour", "Colour" },
                new[] { "vibrant", "Vibrant" }
            };
        }
    }

    Look Style
    {
        get
        {
            if (Face == "light") return LightLook;
            if (Face == "colour") return ColourLook;
            return DarkLook;
        }
    }

    protected override Color CardBackground(Palette pal)
    {
        return IsVibrant ? pal.Bg : Style.Panel;
    }

    // ---------- running it ----------
    void Start()
    {
        int left = SecondsLeft;
        if (left == 0) left = LengthSec;
        Settings.Remove("left");
        Settings.Set("ends", DateTime.UtcNow.AddSeconds(left).Ticks);
        Render();
    }

    void Pause()
    {
        int left = SecondsLeft;
        Settings.Remove("ends");
        Settings.Set("left", left);
        Render();
    }

    void Stop()
    {
        Settings.Remove("ends");
        Settings.Remove("left");
        Render();
    }

    void SetLength(int minutes)
    {
        Settings.Set("length", minutes);
        Stop();
    }

    // While it runs the figures change every second; otherwise nothing moves at all.
    protected override int NextFrameDelay()
    {
        if (!Running || !IsHandleCreated) return -1;
        long ends;
        long.TryParse(Settings.Get("ends", ""), out ends);
        double ms = (new DateTime(ends, DateTimeKind.Utc) - DateTime.UtcNow).TotalMilliseconds;
        if (ms <= 0) return 0;
        return (int)(ms % 1000) + 15;
    }

    protected override void Draw(Graphics g)
    {
        if (Running && SecondsLeft == 0)
        {
            Settings.Remove("ends");
            Settings.Set("left", 0);
            if (IsHandleCreated) SystemSounds.Asterisk.Play();
        }
        base.Draw(g);
    }

    // ---------- where things are ----------
    // The 364 x 170 pt card: 12 pt margins, the figures on the bare panel to the left, and a
    // 146 pt square tile on the right holding the ring.
    RectangleF R(float x, float y, float w, float h) { return new RectangleF(P(x), P(y), P(w), P(h)); }

    // Everything is laid out on that card whatever size the window is. When it has been dragged
    // to another size the drawing is scaled to fit and centred, so a bigger card holds a bigger
    // panel rather than more empty space. At the stock size the scale is exactly 1.
    const float DesignW = 364, DesignH = 170;
    float Fit { get { return Math.Min(W / P(DesignW), H / P(DesignH)); } }
    PointF Origin
    {
        get { float f = Fit; return new PointF((W - P(DesignW) * f) / 2, (H - P(DesignH) * f) / 2); }
    }

    // Clicks arrive in real pixels; the buttons live in the layout, so map one to the other.
    Point Unfit(Point p)
    {
        float f = Fit;
        PointF o = Origin;
        return new Point((int)Math.Round((p.X - o.X) / f), (int)Math.Round((p.Y - o.Y) / f));
    }

    RectangleF TileBox { get { return R(206, 12, 146, 146); } }
    RectangleF PillBox { get { return R(26, 112, 84, 30); } }
    PointF KnobCentre { get { RectangleF t = TileBox; return new PointF(t.X + t.Width / 2, t.Y + t.Height / 2); } }
    float KnobRadius { get { return P(34); } }

    static bool Within(Point p, PointF c, float r)
    {
        float dx = p.X - c.X, dy = p.Y - c.Y;
        return dx * dx + dy * dy <= r * r;
    }

    bool OnPill(Point p) { return SecondsLeft != LengthSec && PillBox.Contains(p); }

    protected override bool IsButton(Point p)
    {
        p = Unfit(p);
        return Within(p, KnobCentre, KnobRadius) || OnPill(p);
    }

    protected override void OnWidgetClick(Point p)
    {
        p = Unfit(p);
        if (Within(p, KnobCentre, KnobRadius)) { if (Running) Pause(); else Start(); }
        else if (OnPill(p)) Stop();
    }

    protected override void BuildWidgetMenu(PopupMenu menu)
    {
        menu.Add(Running ? "Pause" : SecondsLeft == 0 ? "Start Again" : "Start", delegate { if (Running) Pause(); else Start(); });
        menu.Add("Stop", Stop);
        var length = menu.AddSubmenu("Length");
        int now = LengthMin;
        foreach (int m in Lengths)
        {
            int minutes = m;
            length.AddChoice(minutes + " minutes", now == minutes, delegate { SetLength(minutes); });
        }
        length.AddSeparator();
        length.Add("Other…", AskLength);
    }

    void AskLength()
    {
        var values = InputDialog.Ask("Timer length", "How many minutes should the timer run for?",
            new[] { new InputDialog.Field { Label = "Minutes", Value = LengthMin.ToString(CultureInfo.InvariantCulture) } }, "Set");
        if (values == null) return;
        int minutes;
        if (int.TryParse(values[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) && minutes > 0)
            SetLength(Math.Min(minutes, 24 * 60));
    }

    // ---------- drawing ----------
    protected override void DrawContent(Graphics g, Palette pal)
    {
        PointF origin = Origin;
        float fit = Fit;
        GraphicsState fitted = g.Save();
        g.TranslateTransform(origin.X, origin.Y);
        g.ScaleTransform(fit, fit);

        Look s = Style;
        Color ink = IsVibrant ? pal.Fg : s.Ink;
        Color soft = IsVibrant ? pal.Fg2 : s.Soft;
        int left = IsHandleCreated ? SecondsLeft : 975;
        int total = IsHandleCreated ? LengthSec : 20 * 60;
        bool running = IsHandleCreated ? Running : true;   // the preview shows one mid-run

        string state = left == 0 ? "Done" : running ? "Timer" : left == total ? "Timer" : "Paused";
        Label(g, state, F(13, "regular"), soft, P(26), P(26), P(170), StringAlignment.Near);
        Label(g, Clock(left), F(44, "light"), ink, P(24), P(48), P(176), StringAlignment.Near);

        // The Stop pill only exists once there is something to stop.
        if (left != total)
        {
            RectangleF pill = PillBox;
            FillRound(g, IsVibrant ? Color.FromArgb(46, 255, 255, 255) : s.Pill, pill, pill.Height / 2);
            Label(g, "Stop", F(13, "semibold"), IsVibrant ? pal.Fg : s.PillInk,
                pill.X + pill.Width / 2, pill.Y + P(6), pill.Width, StringAlignment.Center);
        }

        DrawRing(g, pal, s, left, total, running);
        g.Restore(fitted);
    }

    void DrawRing(Graphics g, Palette pal, Look s, int left, int total, bool running)
    {
        RectangleF tile = TileBox;
        FillRound(g, IsVibrant ? Color.FromArgb(46, 255, 255, 255) : s.Tile, tile, P(22));

        float cx = tile.X + tile.Width / 2, cy = tile.Y + tile.Height / 2;
        float r = P(52), width = P(11);
        var box = new RectangleF(cx - r, cy - r, r * 2, r * 2);
        SmoothingMode old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        using (var track = new Pen(IsVibrant ? Color.FromArgb(70, 255, 255, 255) : s.Track, width))
            g.DrawArc(track, box, 0, 360);

        float part = total > 0 ? Math.Max(0f, Math.Min(1f, left / (float)total)) : 0f;
        float sweep = part * 360f;
        if (sweep > 0.5f)
        {
            using (var ring = new Pen(IsVibrant ? Color.White : s.Ring, width))
            {
                ring.StartCap = LineCap.Round;
                ring.EndCap = LineCap.Round;
                g.DrawArc(ring, box, -90, sweep);
            }
        }

        // The middle is the button: a filled disc with the play or pause glyph in it.
        float kr = KnobRadius;
        FillCircle(g, IsVibrant ? Color.FromArgb(90, 0, 0, 0) : s.Knob, cx, cy, kr);
        Color glyph = IsVibrant ? Color.White : s.KnobInk;
        if (running)
        {
            float bw = P(4.5f), bh = P(19), gap = P(5);
            FillRound(g, glyph, new RectangleF(cx - gap / 2 - bw, cy - bh / 2, bw, bh), bw / 2);
            FillRound(g, glyph, new RectangleF(cx + gap / 2, cy - bh / 2, bw, bh), bw / 2);
        }
        else
        {
            using (var play = new GraphicsPath())
            using (var b = new SolidBrush(glyph))
            {
                float h = P(21), w = P(18);
                play.AddPolygon(new[]
                {
                    new PointF(cx - w * 0.36f, cy - h / 2),
                    new PointF(cx + w * 0.64f, cy),
                    new PointF(cx - w * 0.36f, cy + h / 2)
                });
                g.FillPath(b, play);
            }
        }
        g.SmoothingMode = old;
    }

    static string Clock(int seconds)
    {
        int h = seconds / 3600, m = seconds / 60 % 60, sec = seconds % 60;
        if (h > 0)
            return h.ToString(CultureInfo.InvariantCulture) + ":" + m.ToString("00", CultureInfo.InvariantCulture)
                + ":" + sec.ToString("00", CultureInfo.InvariantCulture);
        return m.ToString("00", CultureInfo.InvariantCulture) + ":" + sec.ToString("00", CultureInfo.InvariantCulture);
    }
}
