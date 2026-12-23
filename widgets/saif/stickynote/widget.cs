using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;
using DeskWidgets;
using DeskWidgets.Widgets;

// A pad of paper notes on the desktop.
//
// The first line of a sheet is its title; a line starting "- " is a bullet, and "[ ]" or "[x]" a
// box you tick. Click the paper to write on it, click the stacked edges to turn to the next sheet,
// and drag the curled corner to peel the top sheet off as a note of its own, dropped where you let
// go. Nothing is fetched and nothing runs on a timer: the sheets live in the widget's own settings,
// which is also the only file a backup carries.
//
// The in-place text box follows the Notes widget's approach, because a layered window cannot host
// a real control: a borderless form in the paper's own colours is laid exactly over the text.
[DeskWidget(Name = "Sticky Note", Description = "A pad of paper notes; peel one off and stick it anywhere")]
public sealed class StickyNote : CardWidget
{
    sealed class Paper
    {
        public Color Fill, Fold, Ink, Edge;
    }

    static readonly string[][] PaperList =
    {
        new[] { "canary", "Canary" }, new[] { "pink", "Pink" }, new[] { "mint", "Mint" },
        new[] { "sky", "Sky" }, new[] { "lilac", "Lilac" }, new[] { "slate", "Slate" }
    };

    static readonly Dictionary<string, Paper> Papers = new Dictionary<string, Paper>
    {
        { "canary", new Paper { Fill = Rgb(0xFFF07A), Fold = Rgb(0xE7D25C), Ink = Rgb(0x3A3118), Edge = Rgb(0xF4E170) } },
        { "pink",   new Paper { Fill = Rgb(0xFFA6C9), Fold = Rgb(0xEC8BB1), Ink = Rgb(0x4A1C33), Edge = Rgb(0xF79CBF) } },
        { "mint",   new Paper { Fill = Rgb(0xA9E8C2), Fold = Rgb(0x8CD1A8), Ink = Rgb(0x143D28), Edge = Rgb(0x9FDDB8) } },
        { "sky",    new Paper { Fill = Rgb(0xA6D8F7), Fold = Rgb(0x88BFE5), Ink = Rgb(0x0E3350), Edge = Rgb(0x9CCFEE) } },
        { "lilac",  new Paper { Fill = Rgb(0xCBB6F2), Fold = Rgb(0xB09BDF), Ink = Rgb(0x2B1A4C), Edge = Rgb(0xC0ABE8) } },
        { "slate",  new Paper { Fill = Rgb(0x2C2C30), Fold = Rgb(0x1D1D21), Ink = Rgb(0xEFEFF2), Edge = Rgb(0x232327) } }
    };

    // ---- state that isn't saved ----
    NoteEditor editor;
    bool editing;

    bool peeling;        // the curl is under the pointer with the button down
    Point peelFrom;
    float peel;          // 0 flat, 1 far enough to come away
    int snapAt;          // tick the snap-back began, 0 when idle
    float snapFrom;

    int crushAt;         // tick the crumple began, 0 when idle
    bool crushEnding;

    readonly List<RectangleF> boxes = new List<RectangleF>(); // tick boxes from the last paint
    readonly List<int> boxLines = new List<int>();

    public StickyNote(Section settings) : base(settings, false) { }

    // ---- paper and settings ----
    protected override string DefaultFace { get { return "canary"; } }
    protected override string[][] AppearanceChoices { get { return PaperList; } }

    Paper Sheet
    {
        get { Paper p; return Papers.TryGetValue(Face, out p) ? p : Papers["canary"]; }
    }

    // Nearly transparent rather than nothing: the paper is drawn inside the card, and the window's
    // own corners have to keep taking the mouse for moving, resizing and the menu.
    protected override Color CardBackground(Palette pal) { return Color.FromArgb(1, 0, 0, 0); }

    bool Hand { get { return Settings.GetBool("hand", true); } }
    bool Ruled { get { return Settings.GetBool("ruled", false); } }
    bool Tilted { get { return Settings.GetBool("tilt", true); } }

    int Count { get { return Math.Max(1, Settings.GetInt("count", 1)); } }

    // A library or gallery card is drawn before the widget is ever on screen and has nothing
    // written on it yet, so it shows what a note looks like instead of an invitation to click.
    const string SampleText = "Saturday\n[ ] call mum\n[x] book tickets\n- oat milk and bread";
    bool Sample { get { return !IsHandleCreated && GetNote(TopSheet).Trim().Length == 0; } }
    int TopSheet { get { return Math.Max(0, Math.Min(Settings.GetInt("top", 0), Count - 1)); } }

    static string Key(string stem, int i) { return stem + i.ToString(CultureInfo.InvariantCulture); }

    string GetNote(int i) { return Settings.GetText(Key("text.", i), ""); }

    void SetNote(int i, string text)
    {
        Settings.SetText(Key("text.", i), text);
        Settings.Set(Key("edited.", i), DateTime.Now.Ticks);
    }

    long GetEdited(int i)
    {
        long v;
        long.TryParse(Settings.Get(Key("edited.", i), ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        return v;
    }

    // ---- the pad ----
    void NewSheet()
    {
        int n = Count;
        Settings.Set("count", n + 1);
        Settings.SetText(Key("text.", n), "");
        Settings.Set("top", n);
        Render();
        BeginEdit();
    }

    // Takes one sheet out and closes the gap. The pad keeps a sheet: taking the last one leaves a
    // blank, so there is never an empty pad to explain.
    void DropSheet(int i)
    {
        int n = Count;
        if (n <= 1)
        {
            Settings.SetText("text.0", "");
            Settings.Remove("edited.0");
            Settings.Set("top", 0);
            Render();
            return;
        }
        for (int k = i; k < n - 1; k++)
        {
            Settings.SetText(Key("text.", k), GetNote(k + 1));
            long edited = GetEdited(k + 1);
            if (edited > 0) Settings.Set(Key("edited.", k), edited);
            else Settings.Remove(Key("edited.", k));
        }
        Settings.Remove(Key("text.", n - 1));
        Settings.Remove(Key("edited.", n - 1));
        Settings.Set("count", n - 1);
        Settings.Set("top", Math.Min(i, n - 2));
        Render();
    }

    void Turn(int by)
    {
        int n = Count;
        if (n <= 1) return;
        Settings.Set("top", ((TopSheet + by) % n + n) % n);
        Render();
    }

    void Toggle(int line)
    {
        string[] lines = GetNote(TopSheet).Split('\n');
        if (line < 0 || line >= lines.Length) return;
        string raw = lines[line];
        int cut = raw.IndexOf(']') + 1;
        if (cut <= 0) return;
        bool done = raw.Length > 1 && (raw[1] == 'x' || raw[1] == 'X');
        string body = raw.Substring(cut).TrimStart();
        lines[line] = (done ? "[ ] " : "[x] ") + body;
        SetNote(TopSheet, string.Join("\n", lines));
        Render();
    }

    // ---- geometry ----
    float Inset { get { return P(10); } }
    float Radius { get { return P(3); } }
    float Inner { get { return P(14); } }
    float Fold { get { return P(20) + peel * P(44); } }

    RectangleF PaperRect
    {
        get { float m = Inset; return new RectangleF(m, m, W - m * 2, H - m * 2 - P(3)); }
    }

    RectangleF CurlRect
    {
        get
        {
            RectangleF r = PaperRect;
            float s = Math.Max(P(26), Fold);
            return new RectangleF(r.Right - s, r.Bottom - s, s, s);
        }
    }

    // The sheets underneath peek out above and to the left, so the curl keeps the other corner.
    RectangleF EdgeRect
    {
        get
        {
            RectangleF r = PaperRect;
            float b = P(9);
            return new RectangleF(r.X - b, r.Y - b, r.Width * 0.55f, b + P(4));
        }
    }

    // Each widget leans a little differently, the same way every time: its settings name decides.
    // A sheet being written on or screwed up straightens, because the text box cannot be turned.
    float Angle
    {
        get
        {
            if (!Tilted || editing || crushAt != 0) return 0f;
            int h = 0;
            string n = Settings.Name;
            for (int i = 0; i < n.Length; i++) h = h * 31 + n[i];
            return (Math.Abs(h) % 9 - 4) * 0.45f;
        }
    }

    static RectangleF Grow(RectangleF r, float by)
    {
        RectangleF c = r;
        c.Inflate(by, by);
        return c;
    }

    // ---- handwriting ----
    // Ink Free ships with Windows 10 1803 and later, Segoe Print with everything older; the probe is
    // the one the race bar uses for Bahnschrift. "Plain" in the menu asks for Segoe UI instead.
    static string inkFamily;
    readonly Dictionary<string, Font> inkFonts = new Dictionary<string, Font>();
    float inkZoom;

    Font InkFont(float pt, bool bold, bool strike)
    {
        if (inkZoom != Zoom)
        {
            foreach (var f in inkFonts.Values) f.Dispose();
            inkFonts.Clear();
            inkZoom = Zoom;
        }
        if (inkFamily == null)
        {
            inkFamily = "Segoe UI";
            string[] wanted = { "Ink Free", "Segoe Print" };
            for (int i = 0; i < wanted.Length; i++)
                using (var probe = new Font(wanted[i], 10f))
                    if (probe.Name == wanted[i]) { inkFamily = wanted[i]; break; }
        }
        string key = pt.ToString("0.0", CultureInfo.InvariantCulture) + (bold ? "b" : "") + (strike ? "s" : "") + (Hand ? "h" : "p");
        Font font;
        if (!inkFonts.TryGetValue(key, out font))
        {
            FontStyle style = FontStyle.Regular;
            if (bold) style |= FontStyle.Bold;
            if (strike) style |= FontStyle.Strikeout;
            font = new Font(Hand ? inkFamily : "Segoe UI", P(pt), style, GraphicsUnit.Pixel);
            inkFonts[key] = font;
        }
        return font;
    }

    static Color Fade(Color c, int alpha) { return Color.FromArgb(alpha, c); }

    // ---- drawing ----
    protected override void DrawContent(Graphics g, Palette pal)
    {
        StepAnimations();

        Paper paper = Sheet;
        RectangleF r = PaperRect;
        int total = Sample ? 3 : Count;
        float centreX = r.X + r.Width / 2, centreY = r.Y + r.Height / 2;

        GraphicsState state = g.Save();

        float angle = Angle;
        if (angle != 0f)
        {
            g.TranslateTransform(centreX, centreY);
            g.RotateTransform(angle);
            g.TranslateTransform(-centreX, -centreY);
        }

        float crush = CrushProgress;
        if (crushAt != 0)
        {
            // Screwed up: it tightens, turns and is tossed aside, all inside the card — a widget
            // may only paint within its own window.
            float eased = crush * crush;
            g.TranslateTransform(centreX + eased * r.Width * 0.30f, centreY + eased * r.Height * 0.22f);
            g.RotateTransform(215f * crush);
            float s = 1f - 0.70f * crush;
            g.ScaleTransform(s, s);
            g.TranslateTransform(-centreX, -centreY);
        }

        // The sheets below, as paper edges.
        if (total > 1 && crushAt == 0)
        {
            int edges = Math.Min(2, total - 1);
            for (int i = edges; i >= 1; i--)
            {
                RectangleF back = r;
                back.Offset(-P(2.6f) * i, -P(3f) * i);
                Shadow(g, back, 0.45f);
                using (var path = SheetPath(back, P(12)))
                using (var b = new SolidBrush(i == 1 ? paper.Edge : paper.Fold))
                    g.FillPath(b, path);
            }
        }

        // The sheet below shows through the cut corner while the top one is lifted.
        if (total > 1 && peel > 0.01f && crushAt == 0)
        {
            float f = Fold;
            using (var b = new SolidBrush(paper.Edge))
                g.FillPolygon(b, new[]
                {
                    new PointF(r.Right - f, r.Bottom), new PointF(r.Right, r.Bottom - f), new PointF(r.Right, r.Bottom)
                });
        }

        using (var path = crushAt != 0 && crush > 0.06f ? CrumplePath(r, crush) : SheetPath(r, Fold))
        {
            Shadow(g, r, 1f + peel);
            int alpha = crush > 0.75f ? (int)(255 * (1f - (crush - 0.75f) / 0.25f)) : 255;
            alpha = Math.Max(0, Math.Min(255, alpha));
            using (var b = new SolidBrush(Fade(paper.Fill, alpha))) g.FillPath(b, path);

            GraphicsState inside = g.Save();
            g.SetClip(path, CombineMode.Intersect);
            if (crushAt == 0) DrawSheet(g, paper, r, total);
            else DrawCreases(g, paper, r, crush);
            g.Restore(inside);
        }

        if (crushAt == 0) DrawCurl(g, paper, r);

        g.Restore(state);
    }

    // A rounded sheet with the bottom right corner cut away, which is what makes the fold read as
    // paper rather than a notch.
    GraphicsPath SheetPath(RectangleF r, float fold)
    {
        float d = Radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddLine(r.Right, r.Y + Radius, r.Right, r.Bottom - fold);
        p.AddLine(r.Right, r.Bottom - fold, r.Right - fold, r.Bottom);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // Corners and edge midpoints pulled towards the middle by different amounts: a square becomes
    // something faceted, which is as close to crumpled paper as a few points get.
    static GraphicsPath CrumplePath(RectangleF r, float c)
    {
        float[] pull = { 0.10f, 0.28f, 0.07f, 0.22f, 0.15f, 0.31f, 0.09f, 0.24f };
        var pts = new PointF[8];
        float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
        PointF[] around =
        {
            new PointF(r.X, r.Y), new PointF(cx, r.Y), new PointF(r.Right, r.Y), new PointF(r.Right, cy),
            new PointF(r.Right, r.Bottom), new PointF(cx, r.Bottom), new PointF(r.X, r.Bottom), new PointF(r.X, cy)
        };
        for (int i = 0; i < 8; i++)
        {
            float k = pull[i] * c;
            pts[i] = new PointF(around[i].X + (cx - around[i].X) * k, around[i].Y + (cy - around[i].Y) * k);
        }
        var p = new GraphicsPath();
        p.AddPolygon(pts);
        return p;
    }

    void DrawCreases(Graphics g, Paper paper, RectangleF r, float c)
    {
        if (c < 0.12f) return;
        float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2;
        int alpha = (int)(70 * Math.Min(1f, c * 1.6f));
        using (var pen = new Pen(Fade(paper.Fold, alpha), Math.Max(1f, P(1.2f))))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            g.DrawLine(pen, r.X + r.Width * 0.22f, r.Y + r.Height * 0.30f, cx, cy);
            g.DrawLine(pen, cx, cy, r.Right - r.Width * 0.18f, r.Y + r.Height * 0.62f);
            g.DrawLine(pen, r.X + r.Width * 0.30f, r.Bottom - r.Height * 0.24f, cx, cy);
        }
    }

    // GDI+ has no blur, so a soft shadow is a few rounded rectangles, each wider, lower and fainter.
    void Shadow(Graphics g, RectangleF r, float strength)
    {
        for (int i = 6; i >= 1; i--)
        {
            int alpha = (int)(strength * (17 - i * 1.9f));
            if (alpha <= 0) continue;
            RectangleF s = r;
            s.Inflate(P(0.9f) * i, P(0.9f) * i);
            s.Offset(0, P(0.55f) * i);
            using (var path = RoundRect(s, Radius + P(0.9f) * i))
            using (var b = new SolidBrush(Color.FromArgb(Math.Min(alpha, 255), 0, 0, 0)))
                g.FillPath(b, path);
        }
    }

    // The lifted corner: the triangle folded back over its own diagonal, which is where a dog-ear
    // puts it, with the tip drawn further in as the corner comes up.
    void DrawCurl(Graphics g, Paper paper, RectangleF r)
    {
        float f = Fold;
        float lift = peel * f * 0.35f;
        var flap = new[]
        {
            new PointF(r.Right - f, r.Bottom),
            new PointF(r.Right, r.Bottom - f),
            new PointF(r.Right - f - lift, r.Bottom - f - lift)
        };
        using (var b = new SolidBrush(paper.Fold)) g.FillPolygon(b, flap);
        using (var pen = new Pen(Color.FromArgb(45, 0, 0, 0), Math.Max(1f, P(0.8f))))
            g.DrawLine(pen, flap[0], flap[1]);
    }

    void DrawSheet(Graphics g, Paper paper, RectangleF r, int total)
    {
        boxes.Clear();
        boxLines.Clear();

        float pad = Inner;
        float x = r.X + pad, right = r.Right - pad;
        float width = right - x;
        float stampH = P(13);
        float bottom = r.Bottom - pad - (total > 1 || GetEdited(TopSheet) > 0 ? stampH : 0);
        float y = r.Y + pad * 0.8f;

        Font body = InkFont(13.5f, false, false);
        Font bodyDone = InkFont(13.5f, false, true);
        Font title = InkFont(13.5f, true, false);
        float lineH = body.GetHeight(g);

        if (Ruled)
            using (var pen = new Pen(Fade(paper.Ink, 28), 1f))
                for (float ly = y + lineH * 1.9f; ly < bottom; ly += lineH)
                    g.DrawLine(pen, x, ly, right, ly);

        string text = Sample ? SampleText : GetNote(TopSheet);
        if (text.Trim().Length == 0)
        {
            using (var b = new SolidBrush(Fade(paper.Ink, 115)))
                g.DrawString(editing ? "" : "Click to write…", body, b, x, y);
        }
        else
        {
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length && y < bottom; i++)
            {
                string raw = lines[i];
                if (i == 0)
                {
                    y = Wrapped(g, raw, title, paper.Ink, x, y, width, bottom);
                    Underline(g, paper, x, y, Math.Min(width, TextWidth(g, raw, title)));
                    y += P(3);
                    continue;
                }

                bool check = raw.Length > 2 && raw[0] == '[' && raw[2] == ']';
                bool done = check && (raw[1] == 'x' || raw[1] == 'X');
                bool bullet = !check && raw.Length >= 2 && raw[0] == '-' && raw[1] == ' ';
                float indent = 0f;

                if (check)
                {
                    float s = lineH * 0.62f;
                    var box = new RectangleF(x, y + lineH * 0.22f, s, s);
                    using (var pen = new Pen(Fade(paper.Ink, 165), Math.Max(1.3f, P(1.4f))))
                    using (var path = RoundRect(box, P(2)))
                        g.DrawPath(pen, path);
                    if (done)
                        using (var pen = new Pen(Fade(paper.Ink, 215), Math.Max(1.6f, P(1.8f))))
                        {
                            pen.StartCap = LineCap.Round;
                            pen.EndCap = LineCap.Round;
                            pen.LineJoin = LineJoin.Round;
                            g.DrawLines(pen, new[]
                            {
                                new PointF(box.X + s * 0.18f, box.Y + s * 0.52f),
                                new PointF(box.X + s * 0.42f, box.Y + s * 0.76f),
                                new PointF(box.X + s * 0.84f, box.Y + s * 0.20f)
                            });
                        }
                    boxes.Add(box);
                    boxLines.Add(i);
                    indent = s + P(6);
                    raw = raw.Substring(3).TrimStart();
                }
                else if (bullet)
                {
                    FillCircle(g, Fade(paper.Ink, 150), x + P(3), y + lineH * 0.52f, P(1.9f));
                    indent = P(10);
                    raw = raw.Substring(2);
                }

                Color ink = done ? Fade(paper.Ink, 120) : Fade(paper.Ink, 235);
                y = Wrapped(g, raw, done ? bodyDone : body, ink, x + indent, y, width - indent, bottom);
            }
        }

        // Which sheet this is, and when it was last written on.
        string stamp = "";
        if (total > 1)
            stamp = (TopSheet + 1).ToString(CultureInfo.InvariantCulture) + " of " + total.ToString(CultureInfo.InvariantCulture);
        long ticks = GetEdited(TopSheet);
        if (ticks > 0)
        {
            var t = new DateTime(ticks);
            string when = t.Date == DateTime.Today ? t.ToString("t") : t.ToString("d MMM");
            stamp = stamp.Length > 0 ? stamp + " · " + when : when;
        }
        if (stamp.Length > 0)
            Label(g, stamp, F(9, "regular"), Fade(paper.Ink, 130), x, r.Bottom - pad - stampH * 0.9f);
    }

    // One written line, wrapped inside the paper, returning where the next one starts.
    //
    // GenericTypographic carries LineLimit, which draws only the lines that fit the box whole. Sized
    // to the measured height, that quietly dropped the last line — a title, being one line, vanished
    // altogether — so the flag goes and the sheet's own clip keeps the text on the paper.
    float Wrapped(Graphics g, string s, Font f, Color c, float x, float y, float maxWidth, float maxY)
    {
        if (s.Length == 0) return y + f.GetHeight(g) * 0.55f;
        using (var fmt = (StringFormat)StringFormat.GenericTypographic.Clone())
        {
            fmt.Trimming = StringTrimming.None;
            fmt.FormatFlags &= ~StringFormatFlags.LineLimit;
            SizeF size = g.MeasureString(s, f, (int)Math.Max(1f, maxWidth), fmt);
            var box = new RectangleF(x, y, maxWidth, Math.Max(0f, maxY - y));
            using (var b = new SolidBrush(c)) g.DrawString(s, f, b, box, fmt);
            return y + size.Height;
        }
    }

    // A stroke under the title, drawn with a slight bow so it looks pulled by hand.
    void Underline(Graphics g, Paper paper, float x, float y, float width)
    {
        if (width < P(8)) return;
        using (var pen = new Pen(Fade(paper.Ink, 95), Math.Max(1f, P(1.1f))))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            g.DrawBezier(pen, x, y, x + width * 0.3f, y - P(0.9f), x + width * 0.7f, y + P(0.9f), x + width, y - P(0.3f));
        }
    }

    // ---- animation ----
    // No app timer of its own: the render loop asks for the next frame only while something moves.
    static int Ticks() { return Environment.TickCount; }

    float CrushProgress
    {
        get { return crushAt == 0 ? 0f : Math.Min(1f, (Ticks() - crushAt) / 760f); }
    }

    void StepAnimations()
    {
        if (snapAt != 0)
        {
            float t = Math.Min(1f, (Ticks() - snapAt) / 220f);
            peel = snapFrom * (1f - t * (2f - t)); // eases out, the same curve the app uses
            if (t >= 1f) { peel = 0f; snapAt = 0; }
        }

        if (crushAt != 0 && !crushEnding && CrushProgress >= 1f)
        {
            crushEnding = true;
            // Off the back of a paint: let this frame finish before anything is removed.
            BeginInvoke((Action)delegate
            {
                if (IsDisposed) return;
                if (Count > 1)
                {
                    int idx = TopSheet;
                    crushAt = 0;
                    crushEnding = false;
                    DropSheet(idx);
                }
                else PluginApi.RemoveWidget(this);
            });
        }
    }

    protected override int NextFrameDelay()
    {
        if (!IsHandleCreated) return -1;
        if (snapAt != 0 || (crushAt != 0 && !crushEnding)) return 16;
        return -1;
    }

    // ---- the mouse ----
    // Hit tests ignore the lean: a degree or two moves these by a pixel or two, and a hand reaching
    // for a corner is not that exact.
    protected override bool IsButton(Point p)
    {
        if (editing || crushAt != 0) return false;
        if (CurlRect.Contains(p)) return true;
        if (Count > 1 && EdgeRect.Contains(p)) return true;
        for (int i = 0; i < boxes.Count; i++)
            if (Grow(boxes[i], P(5)).Contains(p)) return true;
        return false;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && !editing && crushAt == 0 && CurlRect.Contains(e.Location))
        {
            peeling = true;
            peelFrom = e.Location;
            peel = 0f;
            snapAt = 0;
            Capture = true; // the pointer leaves the paper long before the sheet comes away
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (peeling)
        {
            float travelled = (peelFrom.X - e.X) + (peelFrom.Y - e.Y);
            float t = Math.Max(0f, Math.Min(1f, travelled / P(80)));
            if (Math.Abs(t - peel) > 0.004f) { peel = t; Render(); }
            return; // the base would hand this to the window drag
        }
        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (peeling && e.Button == MouseButtons.Left)
        {
            peeling = false;
            Capture = false;
            if (peel > 0.5f)
            {
                Peel(Cursor.Position, true);
                peel = 0f;
                Render();
            }
            else
            {
                snapFrom = peel;
                snapAt = Ticks();
                Render();
            }
            return; // a peel is not a click: don't open the text box as well
        }
        base.OnMouseUp(e);
    }

    protected override void OnWidgetClick(Point p)
    {
        if (crushAt != 0) return;
        for (int i = 0; i < boxes.Count; i++)
            if (Grow(boxes[i], P(5)).Contains(p)) { Toggle(boxLines[i]); return; }
        if (Count > 1 && EdgeRect.Contains(p)) { Turn(1); return; }
        if (CurlRect.Contains(p)) { Peel(Cursor.Position, false); return; }
        BeginEdit();
    }

    // ---- peeling a sheet off ----
    void Peel(Point screen, bool follow)
    {
        string text = GetNote(TopSheet);
        long edited = GetEdited(TopSheet);
        string face = Face;
        bool hand = Hand, ruled = Ruled, tilt = Tilted;
        int scale = Settings.GetInt("scale", 100), opacity = Settings.GetInt("opacity", 100);
        int cw = Settings.GetInt("custom_w", 0), ch = Settings.GetInt("custom_h", 0);

        // The sheet leaves as a note of its own, in the same paper and hand, where it was let go.
        PluginApi.AddWidget(Settings.Type, screen, follow, delegate(Section s)
        {
            s.Set("count", 1);
            s.Set("top", 0);
            s.SetText("text.0", text);
            if (edited > 0) s.Set("edited.0", edited);
            s.Set("face", face);
            s.Set("hand", hand);
            s.Set("ruled", ruled);
            s.Set("tilt", tilt);
            if (scale != 100) s.Set("scale", scale);
            if (opacity != 100) s.Set("opacity", opacity);
            if (cw > 0 && ch > 0) { s.Set("custom_w", cw); s.Set("custom_h", ch); }
        });

        DropSheet(TopSheet);
    }

    void Crush()
    {
        if (crushAt != 0) return;
        if (editor != null) editor.Close();
        crushAt = Ticks();
        crushEnding = false;
        Render();
    }

    // ---- writing on it ----
    RectangleF TextArea
    {
        get
        {
            RectangleF r = PaperRect;
            float pad = Inner;
            float stamp = Count > 1 || GetEdited(TopSheet) > 0 ? P(13) : 0f;
            return new RectangleF(r.X + pad, r.Y + pad * 0.8f, r.Width - pad * 2, r.Height - pad * 1.8f - stamp);
        }
    }

    void BeginEdit()
    {
        if (editor != null) { editor.Activate(); return; }
        if (crushAt != 0) return;
        editing = true;
        Render(); // straighten first, so the box lands exactly over the text
        RectangleF a = TextArea;
        var screen = new Rectangle(Left + (int)a.X, Top + (int)a.Y, (int)a.Width, (int)a.Height);
        int idx = TopSheet;
        editor = new NoteEditor(screen, GetNote(idx).Replace("\n", "\r\n"), InkFont(13.5f, false, false), Sheet.Ink);
        editor.Done += delegate(string text)
        {
            editor = null;
            editing = false;
            text = text.Replace("\r\n", "\n").TrimEnd();
            if (text != GetNote(idx).TrimEnd()) SetNote(idx, text);
            Render();
        };
        editor.Show();
    }

    // ---- menu ----
    protected override void BuildWidgetMenu(PopupMenu menu)
    {
        menu.Add("Write on This Sheet", BeginEdit);
        menu.Add("New Sheet", NewSheet);
        if (Count > 1)
        {
            menu.Add("Next Sheet", delegate { Turn(1); });
            menu.Add("Previous Sheet", delegate { Turn(-1); });
        }

        var style = menu.AddSubmenu("Style");
        style.AddChoice("Handwriting", Hand, delegate { Settings.Set("hand", true); Changed(); });
        style.AddChoice("Plain", !Hand, delegate { Settings.Set("hand", false); Changed(); });
        style.AddSeparator();
        style.AddCheck("Ruled Lines", Ruled, delegate { Settings.Set("ruled", !Ruled); Render(); });
        style.AddCheck("Tilt", Tilted, delegate { Settings.Set("tilt", !Tilted); Render(); });

        menu.AddDestructive(Count > 1 ? "Screw This Sheet Up" : "Screw It Up", Crush);
    }

    protected override void Changed()
    {
        foreach (var f in inkFonts.Values) f.Dispose();
        inkFonts.Clear();
        inkZoom = 0f;
        base.Changed();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (editor != null) { editor.Close(); editor = null; }
            foreach (var f in inkFonts.Values) f.Dispose();
            inkFonts.Clear();
        }
        base.Dispose(disposing);
    }

    // A borderless text box laid exactly over the sheet's text, in the sheet's own ink, so typing
    // looks like writing on the paper. Layered widget windows cannot host a real control.
    sealed class NoteBox : TextBox
    {
        public Action<Point> ContextMenuRequested;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x007B && ContextMenuRequested != null) // WM_CONTEXTMENU
            {
                int lp = (int)(long)m.LParam;
                ContextMenuRequested(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                return;
            }
            base.WndProc(ref m);
        }
    }

    public sealed class NoteEditor : Form
    {
        readonly NoteBox box;
        bool finished, menuOpen;
        public event Action<string> Done;

        public NoteEditor(Rectangle screenRect, string text, Font font, Color fore)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = screenRect;
            Color key = fore.GetBrightness() > 0.5f ? Color.FromArgb(1, 1, 1) : Color.FromArgb(254, 254, 254);
            TransparencyKey = key;
            BackColor = key;
            box = new NoteBox
            {
                Multiline = true, AcceptsReturn = true, WordWrap = true, ScrollBars = ScrollBars.None,
                BorderStyle = BorderStyle.None, BackColor = key, ForeColor = fore, Font = font,
                Dock = DockStyle.Fill, Text = text
            };
            box.ContextMenuRequested = delegate(Point p)
            {
                menuOpen = true;
                var menu = new PopupMenu();
                menu.Add("Undo", delegate { box.Undo(); });
                menu.AddSeparator();
                menu.Add("Cut", delegate { box.Cut(); });
                menu.Add("Copy", delegate { box.Copy(); });
                menu.Add("Paste", delegate { box.Paste(); });
                menu.AddSeparator();
                menu.Add("Select All", delegate { box.SelectAll(); });
                menu.Show(p);
            };
            Activated += delegate { menuOpen = false; };
            box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Finish(); }
                else if (e.Control && e.KeyCode == Keys.A) { e.SuppressKeyPress = true; box.SelectAll(); }
            };
            Controls.Add(box);
            Deactivate += delegate { if (!menuOpen) Finish(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW: not in the taskbar or Alt+Tab
                return cp;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            box.Focus();
            box.SelectionStart = box.TextLength;
        }

        void Finish()
        {
            if (finished) return;
            finished = true;
            if (Done != null) Done(box.Text);
            BeginInvoke((Action)Close);
        }
    }
}
