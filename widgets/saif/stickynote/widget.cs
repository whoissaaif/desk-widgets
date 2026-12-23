using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using DeskWidgets;
using DeskWidgets.Widgets;

// A pad of paper notes on the desktop.
//
// The first line of a sheet is its title; a line starting "- " is a bullet, and "[ ]" or "[x]" a
// box you tick. Click the paper to write on it, hold the right button to draw on it, and double
// click it to screw the sheet up and throw it in the bin. A pad -- the widget as it comes, and any
// note given a second sheet -- also has a curled corner: drag it to peel the top sheet off as a
// note of its own, dropped where you let go, and click the stacked edges to turn to the next sheet.
// Nothing is fetched and nothing runs on a timer: the sheets live in the widget's own settings,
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

    bool drawing;                 // the pen is out: the whole sheet is a surface to draw on
    bool inking;                  // and a stroke is being laid down right now
    readonly List<PointF> wet = new List<PointF>();
    Point wetAt;

    bool peeling;        // the corner is under the pointer with the button down
    bool peelMoved;      // and has travelled far enough to be a drag rather than a click
    float peelHold;      // keeps the fold where it was taken hold of, so it doesn't jump
    float peelT;         // how far the fold has come from the corner, in pixels
    Point lastMouse;     // where the pointer was last seen, so the corner can refuse a resize

    int animAt;          // tick a fling or a snap back began, 0 when idle
    float animFrom, animTo;
    Action animDone;

    int crushAt;         // tick the crumple began, 0 when idle
    bool crushEnding;

    readonly List<RectangleF> boxes = new List<RectangleF>(); // tick boxes from the last paint
    readonly List<int> boxLines = new List<int>();

    bool rightDown;      // the right button is down on the paper and may yet become a scribble
    Point rightAt;       // where it went down, so a wobble is still a menu click
    bool inkRight;       // the stroke being laid down is the right button's, not the pen's
    Timer penArm;        // a hold that never moves still means to draw: this starts the stroke

    Timer writeArm;      // a click waits out the double-click time, in case a second one follows
    bool tossing;        // the sheet is on its way to the bin, and takes no more input

    public StickyNote(Section settings) : base(settings, false) { }

    // ---- paper and settings ----
    protected override string DefaultFace { get { return "canary"; } }
    protected override string[][] AppearanceChoices { get { return PaperList; } }

    Paper Sheet
    {
        get { Paper p; return Papers.TryGetValue(Face, out p) ? p : Papers["canary"]; }
    }

    // How big the writing is. Everything on the sheet is laid out from the line height, so the
    // boxes, the bullets, the ruled lines and the text box all follow this one number.
    string TextSize { get { string v = Settings.Get("textsize", "medium"); return v == "small" || v == "large" ? v : "medium"; } }
    float TextPt { get { string v = TextSize; return v == "small" ? 11.5f : v == "large" ? 16.5f : 13.5f; } }

    // Nearly transparent rather than nothing: the paper is drawn inside the card, and the window's
    // own corners have to keep taking the mouse for moving, resizing and the menu.
    protected override Color CardBackground(Palette pal) { return Color.FromArgb(1, 0, 0, 0); }

    bool Hand { get { return Settings.GetBool("hand", true); } }
    bool Ruled { get { return Settings.GetBool("ruled", false); } }
    bool Tilted { get { return Settings.GetBool("tilt", true); } }

    int Count { get { return Math.Max(1, Settings.GetInt("count", 1)); } }

    // Only the pad is a pad. One comes from the gallery, and everything else is a sheet that
    // came off it, so a peeled note is one sheet of paper: no edges behind it, and the desk
    // under its lifted corner, because there is genuinely nothing below. Give a note another
    // sheet and it is a pad again.
    bool IsPad { get { return Settings.GetBool("pad", true) || Count > 1; } }

    // A library or gallery card is drawn before the widget is ever on screen and has nothing
    // written on it yet, so it shows what a note looks like instead of an invitation to click.
    const string SampleText = "Saturday\n[ ] call mum\n[x] book tickets\n- oat milk and bread";
    bool Sample { get { return !IsHandleCreated && GetNote(TopSheet).Trim().Length == 0; } }
    int TopSheet { get { return Math.Max(0, Math.Min(Settings.GetInt("top", 0), Count - 1)); } }

    static string Key(string stem, int i) { return stem + i.ToString(CultureInfo.InvariantCulture); }

    // ---- what has been drawn on a sheet ----
    // Strokes live with the sheet they are on, as points in a 0 to 1000 square of the paper, so
    // they stretch with the note when it is resized, travel with a sheet that is peeled off, and
    // go into a backup the way the writing does — widgets.ini is the only file one carries.
    sealed class Drawn
    {
        public string Raw;
        public List<PointF[]> Strokes;  // in that 0 to 1000 square
        public RectangleF Where;        // the paper these were last laid out for
        public PointF[][] OnPaper;
    }

    readonly Dictionary<int, Drawn> drawn = new Dictionary<int, Drawn>();

    Drawn Ink(int sheet)
    {
        string raw = Settings.Get(Key("draw.", sheet), "");
        Drawn d;
        if (!drawn.TryGetValue(sheet, out d)) { d = new Drawn(); drawn[sheet] = d; }
        if (d.Strokes == null || d.Raw != raw)
        {
            d.Raw = raw;
            d.Strokes = ParseInk(raw);
            d.OnPaper = null;
        }
        return d;
    }

    static List<PointF[]> ParseInk(string raw)
    {
        var strokes = new List<PointF[]>();
        if (raw.Length == 0) return strokes;
        string[] parts = raw.Split(';');
        for (int i = 0; i < parts.Length; i++)
        {
            string[] pts = parts[i].Split(' ');
            var one = new List<PointF>(pts.Length);
            for (int k = 0; k < pts.Length; k++)
            {
                int comma = pts[k].IndexOf(',');
                if (comma <= 0) continue;
                float x, y;
                if (float.TryParse(pts[k].Substring(0, comma), NumberStyles.Float, CultureInfo.InvariantCulture, out x) &&
                    float.TryParse(pts[k].Substring(comma + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                    one.Add(new PointF(x, y));
            }
            if (one.Count > 0) strokes.Add(one.ToArray());
        }
        return strokes;
    }

    const int InkLimit = 7000; // characters of stroke a sheet will hold, which is a lot of ink

    void AddStroke(int sheet, List<PointF> pts)
    {
        if (pts.Count == 0) return;
        string key = Key("draw.", sheet);
        string raw = Settings.Get(key, "");
        if (raw.Length > InkLimit) return;
        var sb = new StringBuilder(raw.Length + pts.Count * 8);
        sb.Append(raw);
        if (sb.Length > 0) sb.Append(';');
        for (int i = 0; i < pts.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append((int)pts[i].X).Append(',').Append((int)pts[i].Y);
        }
        Settings.Set(key, sb.ToString());
        Settings.Set(Key("edited.", sheet), DateTime.Now.Ticks);
    }

    void UndoStroke(int sheet)
    {
        string key = Key("draw.", sheet);
        string raw = Settings.Get(key, "");
        if (raw.Length == 0) return;
        int cut = raw.LastIndexOf(';');
        if (cut < 0) Settings.Remove(key);
        else Settings.Set(key, raw.Substring(0, cut));
        Render();
    }

    PointF ToPaper(Point p)
    {
        RectangleF r = PaperRect;
        float w = Math.Max(1f, r.Width), h = Math.Max(1f, r.Height);
        return new PointF(
            Math.Max(0f, Math.Min(1000f, (p.X - r.X) / w * 1000f)),
            Math.Max(0f, Math.Min(1000f, (p.Y - r.Y) / h * 1000f)));
    }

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
        Settings.Remove(Key("draw.", n));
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
            Settings.Remove("draw.0");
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
            string ink = Settings.Get(Key("draw.", k + 1), "");
            if (ink.Length > 0) Settings.Set(Key("draw.", k), ink);
            else Settings.Remove(Key("draw.", k));
        }
        Settings.Remove(Key("text.", n - 1));
        Settings.Remove(Key("edited.", n - 1));
        Settings.Remove(Key("draw.", n - 1));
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

    RectangleF PaperRect
    {
        get { float m = Inset; return new RectangleF(m, m, W - m * 2, H - m * 2 - P(3)); }
    }

    // ---- the fold ----
    // Paper lifts along a line square to the corner's diagonal, so that is the whole model:
    // x + y == PeelEdge - t, where t is how far the fold has travelled from the corner. 0 is
    // flat, PeelRest is a corner a hand can get under, PeelGone is the sheet entirely turned
    // over. Nothing Date Peel tears a page off this way; here it takes a sheet off a pad.
    float PeelEdge { get { RectangleF r = PaperRect; return r.Right + r.Bottom; } }
    float PeelGone { get { RectangleF r = PaperRect; return r.Width + r.Height; } }

    float PeelRest
    {
        get { RectangleF r = PaperRect; return Math.Max(P(17), Math.Min(r.Width, r.Height) * 0.13f); }
    }

    // What to draw now: the resting corner, unless a hand or an animation is moving it. A note on
    // its own has no corner at all -- see InPeelZone.
    float PeelNow
    {
        get
        {
            if (peeling || animAt != 0) return Math.Max(0f, Math.Min(peelT, PeelGone));
            return IsPad ? PeelRest : 0f;
        }
    }

    // How far a point is from the corner, measured along the diagonal. Halved, so the fold keeps
    // pace with the pointer instead of running away from it.
    float Along(Point p) { RectangleF r = PaperRect; return ((r.Right - p.X) + (r.Bottom - p.Y)) / 2f; }

    // Only a pad peels. A note on its own has nothing under it to take a sheet off, and peeling it
    // only ever moved it somewhere else, which dragging it does better -- so it is not offered: no
    // curled corner, no gesture, and the fourth corner goes back to being a resize handle like the
    // other three. Give the note another sheet and it is a pad again, corner and all.
    bool InPeelZone(Point p)
    {
        if (!IsPad || editing || drawing || crushAt != 0) return false;
        RectangleF r = PaperRect;
        float zone = Math.Max(PeelRest * 1.8f, P(34));
        return p.X >= r.Right - zone && p.Y >= r.Bottom - zone;
    }

    int Next(int i) { int c = Count; return c <= 1 ? i : (i + 1) % c; }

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
            if (!Tilted || editing || drawing || crushAt != 0) return 0f;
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
        float thrown = crushAt == 0 ? 0f : Math.Max(0f, (crush - ThrowAt) / (1f - ThrowAt));
        if (crushAt != 0)
        {
            // Paper screwed up stays where it is: it is the sheet that closes, not the hand that
            // moves, so the crumple itself has no travel or spin in it — that is all in the shape
            // (CrumpleShape). Only the throw moves, in the last quarter, and it stays inside the
            // card, because a widget may paint nowhere but its own window.
            float fly = thrown * thrown;
            g.TranslateTransform(
                centreX + fly * r.Width * 0.40f,
                centreY + fly * r.Height * 0.30f - thrown * (1f - thrown) * r.Height * 0.55f);
            g.RotateTransform(170f * fly);
            float s = 1f - 0.40f * fly;
            g.ScaleTransform(s, s);
            g.TranslateTransform(-centreX, -centreY);
        }

        // A pad never runs out — peel the last sheet and a blank one is under it — so its paper
        // edges show whether or not anything is written on them.
        if (crushAt == 0 && (IsPad || Sample))
        {
            for (int i = 2; i >= 1; i--)
            {
                RectangleF back = r;
                back.Offset(-P(2.6f) * i, -P(3f) * i);
                Shadow(g, back, 0.45f);
                using (var path = RoundRect(back, Radius))
                using (var b = new SolidBrush(i == 1 ? paper.Edge : paper.Fold))
                    g.FillPath(b, path);
            }
        }

        float t = crushAt != 0 ? 0f : PeelNow;
        float fold = PeelEdge - t;

        using (var path = crushAt != 0 && crush > 0.02f ? CrumplePath(r, crush) : RoundRect(r, Radius))
        {
            // The shadow belongs to whatever shape is there now, which while it is being screwed
            // up is a shrinking one.
            Shadow(g, crushAt != 0 ? path.GetBounds() : r, 1f + t / Math.Max(1f, PeelRest * 3f));
            int alpha = (int)(255 * (1f - thrown * thrown)); // it fades as it goes
            alpha = Math.Max(0, Math.Min(255, alpha));

            GraphicsState inside = g.Save();
            g.SetClip(path, CombineMode.Intersect);

            if (crushAt != 0)
            {
                using (var b = new SolidBrush(Fade(paper.Fill, alpha))) g.FillPath(b, path);
                // It is still a sheet with writing on it while it buckles; the facets come up
                // over the words rather than the words being switched off.
                if (crush < 0.62f) DrawSheet(g, paper, r, total, TopSheet, false);
                DrawCrumple(g, paper, r, crush, alpha, P(1f));
            }
            else
            {
                // What the fold has uncovered. On a pad that is the next sheet, and on a note
                // on its own it is the desk, which is nothing painted at all.
                PointF[] lifted = Half(r, fold, false);
                if (lifted.Length > 2 && (IsPad || Sample))
                {
                    GraphicsState below = g.Save();
                    Clip(g, lifted);
                    using (var b = new SolidBrush(paper.Fill)) g.FillPath(b, path);
                    // Its writing, once enough of it is showing to be read.
                    if (total > 1 && t > PeelRest * 1.8f) DrawSheet(g, paper, r, total, Next(TopSheet), false);
                    g.Restore(below);
                }

                // The sheet itself, as far as the fold.
                PointF[] kept = Half(r, fold, true);
                if (kept.Length > 2)
                {
                    GraphicsState above = g.Save();
                    Clip(g, kept);
                    using (var b = new SolidBrush(Fade(paper.Fill, alpha))) g.FillPath(b, path);
                    DrawSheet(g, paper, r, total, TopSheet, true);
                    g.Restore(above);
                }

                DrawFlap(g, paper, r, path, fold, t);

                // The pen being out is a mode, so the sheet says so: a line just inside its edge,
                // in its own ink, which is as loud as a sticky note should ever get.
                if (drawing)
                    using (var pen = new Pen(Fade(paper.Ink, 100), Math.Max(1f, P(1.3f))))
                    {
                        RectangleF edge = r;
                        edge.Inflate(-P(3f), -P(3f));
                        using (var ring = RoundRect(edge, Radius)) g.DrawPath(pen, ring);
                    }
            }

            g.Restore(inside);
        }

        g.Restore(state);
    }

    // The part of the paper on one side of the fold, cut the way Sutherland and Hodgman do it:
    // a few lines, and none of the special cases a rectangle crossed by a diagonal otherwise
    // needs — it holds for a sheet of any shape the person drags it into.
    static PointF[] Half(RectangleF r, float fold, bool keep)
    {
        PointF[] corners =
        {
            new PointF(r.X, r.Y), new PointF(r.Right, r.Y), new PointF(r.Right, r.Bottom), new PointF(r.X, r.Bottom)
        };
        var side = keep ? 1f : -1f;
        var inside = new List<PointF>(6);
        for (int i = 0; i < corners.Length; i++)
        {
            PointF a = corners[i], b = corners[(i + 1) % corners.Length];
            float da = (fold - a.X - a.Y) * side, db = (fold - b.X - b.Y) * side;
            if (da >= 0f) inside.Add(a);
            if ((da >= 0f) != (db >= 0f))
            {
                float k = da / (da - db);
                inside.Add(new PointF(a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k));
            }
        }
        return inside.ToArray();
    }

    static void Clip(Graphics g, PointF[] area)
    {
        using (var path = new GraphicsPath())
        {
            path.AddPolygon(area);
            g.SetClip(path, CombineMode.Intersect);
        }
    }

    // The folded-back part: the sheet mirrored across the fold, which brings the paper's own
    // corner rounding back as the flap's free tip, with the shade it throws just beyond it.
    void DrawFlap(Graphics g, Paper paper, RectangleF r, GraphicsPath sheet, float fold, float t)
    {
        if (t < 1f) return;
        GraphicsState state = g.Save();
        PointF[] kept = Half(r, fold, true);
        if (kept.Length > 2) Clip(g, kept);

        using (var flap = (GraphicsPath)sheet.Clone())
        using (var mirror = new Matrix(0f, -1f, -1f, 0f, fold, fold)) // (x, y) -> (fold - y, fold - x)
        {
            flap.Transform(mirror);

            float d = P(1.2f);
            using (var shade = new SolidBrush(Color.FromArgb(20, 0, 0, 0)))
                for (int i = 4; i >= 1; i--)
                    using (var cast = (GraphicsPath)flap.Clone())
                    using (var away = new Matrix())
                    {
                        away.Translate(-i * d, -i * d);
                        cast.Transform(away);
                        g.FillPath(shade, cast);
                    }

            var tip = new PointF(fold - r.Bottom, fold - r.Right); // the corner, mirrored
            using (var paint = new LinearGradientBrush(tip, new PointF(tip.X + t / 2f, tip.Y + t / 2f), Lift(paper.Fill), paper.Fold))
            {
                paint.WrapMode = WrapMode.TileFlipXY;
                g.FillPath(paint, flap);
            }
        }
        g.Restore(state);
    }

    // The back of the paper where it has lifted: the same colour with more light on it.
    static Color Lift(Color c)
    {
        return Color.FromArgb(c.A, c.R + (255 - c.R) * 22 / 100, c.G + (255 - c.G) * 22 / 100, c.B + (255 - c.B) * 22 / 100);
    }

    // ---- screwing it up ----
    // Taken frame by frame off a real sheet being crumpled. The surprise is the first half: the
    // outline hardly moves (216 px wide to 180) while the area inside it falls by two fifths.
    // Paper buckles before it closes — it bites inwards at nearly full size, and the corners
    // that have not been bitten yet are what stick out — and only then does it collapse, to an
    // eighth of its width, by which point it is round rather than oblong (1.64 wide-to-tall
    // becomes 1.08) and solid again. It does not travel and it does not spin: it shuts where it
    // lies. These are the measured widths, evenly spaced across the crumple.
    // The first five are the video's, frame for frame: paper buckles at nearly its full width
    // while the area inside the outline falls away, and only then collapses. The tail is lifted
    // to a third of the sheet, which is where a note this size ends up -- the video's eighth is
    // what a large sheet crushes to, and on 150 px of paper it leaves a ball smaller than the
    // pointer. How tight the ball ends up is the paper's business; the shape above is the motion's.
    static readonly float[] CrushWidth = { 1.00f, 0.99f, 0.92f, 0.83f, 0.56f, 0.38f, 0.32f, 0.305f, 0.30f };

    // How deep the paper is bitten at each of sixteen points round the outline. Runs of similar
    // numbers, not alternating ones: paper folds in a few big lobes, and anything evenly in and
    // out makes a star, which is the one shape crumpled paper never is.
    static readonly float[] CrushBite =
    {
        0.10f, 0.22f, 0.38f, 0.31f, 0.12f, 0.05f, 0.17f, 0.34f,
        0.43f, 0.27f, 0.09f, 0.14f, 0.29f, 0.40f, 0.21f, 0.07f
    };

    // Which way each facet turns: towards the light at 1, into shadow at -1.
    static readonly float[] CrushFacet =
    {
        0.9f, -0.5f, 0.3f, 1.0f, -0.8f, 0.2f, -0.3f, 0.7f,
        -1.0f, 0.4f, 0.8f, -0.6f, 0.1f, -0.9f, 0.5f, -0.2f
    };

    const float ThrowAt = 0.74f; // the sheet is a ball by here; the rest is the throw

    static float CrushedWidth(float c)
    {
        float f = Math.Max(0f, Math.Min(1f, c)) * (CrushWidth.Length - 1);
        int i = (int)f;
        if (i >= CrushWidth.Length - 1) return CrushWidth[CrushWidth.Length - 1];
        return CrushWidth[i] + (CrushWidth[i + 1] - CrushWidth[i]) * (f - i);
    }

    // A point on the sheet's own outline, u of the way round it.
    static PointF OnEdge(RectangleF r, float u)
    {
        float w = r.Width, h = r.Height;
        float d = (u - (float)Math.Floor(u)) * (w + h) * 2f;
        if (d < w) return new PointF(r.X + d, r.Y);
        d -= w;
        if (d < h) return new PointF(r.Right, r.Y + d);
        d -= h;
        if (d < w) return new PointF(r.Right - d, r.Bottom);
        return new PointF(r.X, r.Bottom - (d - w));
    }

    // The outline part way through the crumple: the sheet's own edge, bitten inwards, melting
    // towards a ball as it closes. Never outside the sheet — paper has nowhere else to go.
    static PointF[] CrumpleShape(RectangleF r, float c, float scale)
    {
        int n = CrushBite.Length;
        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
        float width = CrushedWidth(c);
        float ragged = Math.Min(1f, c * 3.5f) * (0.45f + 0.55f * (float)Math.Sin(Math.PI * Math.Min(1f, c / 0.95f)));
        float round = Math.Max(0f, Math.Min(1f, (c - 0.3f) / 0.5f));
        float ball = Math.Min(r.Width, r.Height) / 2f;
        var pts = new PointF[n];
        for (int i = 0; i < n; i++)
        {
            PointF e = OnEdge(r, (i + 0.5f) / n);
            float ex = e.X - cx, ey = e.Y - cy;
            float len = (float)Math.Sqrt(ex * ex + ey * ey);
            if (len < 0.001f) len = 1f;
            float px = ex + (ex / len * ball - ex) * round;
            float py = ey + (ey / len * ball - ey) * round;
            float pull = width * (1f - ragged * CrushBite[i]) * scale;
            pts[i] = new PointF(cx + px * pull, cy + py * pull);
        }
        return pts;
    }

    static GraphicsPath CrumplePath(RectangleF r, float c)
    {
        var p = new GraphicsPath();
        p.AddPolygon(CrumpleShape(r, c, 1f));
        return p;
    }

    static Color Mix(Color a, Color b, float k)
    {
        if (k < 0f) k = 0f;
        if (k > 1f) k = 1f;
        return Color.FromArgb(a.A,
            a.R + (int)((b.R - a.R) * k), a.G + (int)((b.G - a.G) * k), a.B + (int)((b.B - a.B) * k));
    }

    // What makes it read as paper rather than a shrinking blob: facets between the outline and a
    // ring of folds inside it, each catching the light its own way, coming up over the writing as
    // the sheet closes. Not a fan from the middle, which only ever looks like a pinwheel.
    static void DrawCrumple(Graphics g, Paper paper, RectangleF r, float c, int alpha, float z)
    {
        PointF[] edge = CrumpleShape(r, c, 1f);
        int n = edge.Length;
        float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
        var folds = new PointF[n];
        for (int i = 0; i < n; i++)
        {
            PointF a = edge[i], b = edge[(i + 1) % n];
            float mx = (a.X + b.X) / 2f - cx, my = (a.Y + b.Y) / 2f - cy;
            float k = 0.44f + 0.16f * CrushFacet[i];
            folds[i] = new PointF(cx + mx * k, cy + my * k);
        }

        int deep = (int)(alpha * Math.Max(0f, Math.Min(1f, (c - 0.05f) / 0.45f)));
        if (deep <= 0) return;

        // Paper in a fold is properly dark, not a shade off: the video's white sheet goes to a
        // deep grey in the creases, so the dark facets go past the paper's own fold colour.
        Color light = Mix(paper.Fill, Color.White, 0.42f);
        Color dark = Mix(paper.Fold, Color.Black, 0.26f);

        using (var b = new SolidBrush(Color.FromArgb(deep, Mix(paper.Fill, dark, 0.35f))))
            g.FillPolygon(b, folds);

        for (int i = 0; i < n; i++)
        {
            float v = CrushFacet[i];
            Color face = v >= 0f ? Mix(paper.Fill, light, v) : Mix(paper.Fill, dark, -v);
            using (var b = new SolidBrush(Color.FromArgb(deep, face)))
            {
                g.FillPolygon(b, new[] { edge[i], edge[(i + 1) % n], folds[i] });
                g.FillPolygon(b, new[] { folds[(i + n - 1) % n], edge[i], folds[i] });
            }
        }

        int ink = (int)(deep * 0.22f);
        if (ink <= 0) return;
        using (var pen = new Pen(Fade(paper.Fold, ink), Math.Max(1f, z)))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            for (int i = 0; i < n; i++) g.DrawLine(pen, folds[i], edge[i]);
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

    // live is the sheet you can reach: the one whose boxes can be ticked and whose words the
    // text box takes over while it is open. The sheet below the fold is drawn the same way.
    void DrawSheet(Graphics g, Paper paper, RectangleF r, int total, int idx, bool live)
    {
        if (live)
        {
            boxes.Clear();
            boxLines.Clear();
        }

        float pad = Inner;
        float x = r.X + pad, right = r.Right - pad;
        float width = right - x;
        float stampH = P(13);
        float bottom = r.Bottom - pad - (total > 1 || GetEdited(idx) > 0 ? stampH : 0);
        float y = r.Y + pad * 0.8f;

        float pt = TextPt;
        Font body = InkFont(pt, false, false);
        Font bodyDone = InkFont(pt, false, true);
        Font title = InkFont(pt, true, false);
        float lineH = body.GetHeight(g);

        if (Ruled)
            using (var pen = new Pen(Fade(paper.Ink, 28), 1f))
                for (float ly = y + lineH * 1.9f; ly < bottom; ly += lineH)
                    g.DrawLine(pen, x, ly, right, ly);

        string text = Sample ? SampleText : GetNote(idx);
        if (live && editing)
        {
            // Nothing: the text box lying over the sheet has the words while it is open, and
            // drawing them here as well shows two sets of letters, at two different spacings,
            // through its clear background.
        }
        else if (text.Trim().Length == 0)
        {
            using (var b = new SolidBrush(Fade(paper.Ink, 115)))
                g.DrawString("Click to write…", body, b, x, y);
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
                    if (live)
                    {
                        boxes.Add(box);
                        boxLines.Add(i);
                    }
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

        DrawInk(g, paper, r, idx, live);

        // Which sheet this is, and when it was last written on.
        string stamp = "";
        if (total > 1)
            stamp = (idx + 1).ToString(CultureInfo.InvariantCulture) + " of " + total.ToString(CultureInfo.InvariantCulture);
        long ticks = GetEdited(idx);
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

    // Whatever has been drawn on this sheet, over the writing, because that is the order a pen
    // and a note happen in. Curves rather than straight runs: a hand does not draw polylines.
    void DrawInk(Graphics g, Paper paper, RectangleF r, int sheet, bool live)
    {
        Drawn d = Ink(sheet);
        bool fresh = live && inking && wet.Count > 0;
        if (d.Strokes.Count == 0 && !fresh) return;

        if (d.OnPaper == null || d.Where != r)
        {
            d.OnPaper = new PointF[d.Strokes.Count][];
            for (int i = 0; i < d.Strokes.Count; i++) d.OnPaper[i] = OnPaper(d.Strokes[i], r);
            d.Where = r;
        }

        float w = Math.Max(1.4f, P(2.2f));
        Color line = Fade(paper.Ink, 235);
        using (var pen = new Pen(line, w))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            for (int i = 0; i < d.OnPaper.Length; i++) Stroke(g, pen, line, d.OnPaper[i], w);
            if (fresh) Stroke(g, pen, line, OnPaper(wet.ToArray(), r), w);
        }
    }

    static PointF[] OnPaper(PointF[] pts, RectangleF r)
    {
        var line = new PointF[pts.Length];
        for (int i = 0; i < pts.Length; i++)
            line[i] = new PointF(r.X + pts[i].X / 1000f * r.Width, r.Y + pts[i].Y / 1000f * r.Height);
        return line;
    }

    void Stroke(Graphics g, Pen pen, Color c, PointF[] line, float w)
    {
        if (line.Length == 1) { FillCircle(g, c, line[0].X, line[0].Y, w / 2f); return; }
        if (line.Length == 2) { g.DrawLine(pen, line[0], line[1]); return; }
        g.DrawCurve(pen, line, 0.35f);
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
        get { return crushAt == 0 ? 0f : Math.Min(1f, (Ticks() - crushAt) / 1150f); }
    }

    // A fling to a given fold, and what to do once it lands.
    void Fling(float from, float to, Action done)
    {
        animFrom = from;
        animTo = to;
        animAt = Ticks();
        animDone = done;
        Render();
    }

    void StepAnimations()
    {
        if (animAt != 0)
        {
            float p = Math.Min(1f, (Ticks() - animAt) / 280f);
            peelT = animFrom + (animTo - animFrom) * (1f - (1f - p) * (1f - p) * (1f - p));
            if (p >= 1f)
            {
                animAt = 0;
                Action done = animDone;
                animDone = null;
                // Off the back of a paint: let this frame finish before a widget comes or goes.
                if (done != null) BeginInvoke(done);
            }
        }

        // The measured crumple spends its last quarter throwing the ball; when there is a bin to
        // throw it to, the ball leaves the sheet's own window at exactly that point and the flight
        // carries on without it.
        if (crushAt != 0 && !crushEnding && CrushProgress >= (tossing ? ThrowAt : 1f))
        {
            crushEnding = true;
            // Off the back of a paint: let this frame finish before anything is removed.
            BeginInvoke((Action)delegate
            {
                if (IsDisposed) return;
                if (tossing) Throw();
                if (Count > 1)
                {
                    int idx = TopSheet;
                    crushAt = 0;
                    crushEnding = false;
                    tossing = false;
                    DropSheet(idx);
                }
                else PluginApi.RemoveWidget(this);
            });
        }
    }

    protected override int NextFrameDelay()
    {
        if (!IsHandleCreated) return -1;
        if (animAt != 0 || (crushAt != 0 && !crushEnding)) return 16;
        return -1;
    }

    // ---- the mouse ----
    // Hit tests ignore the lean: a degree or two moves these by a pixel or two, and a hand reaching
    // for a corner is not that exact.
    // The corner takes the hand before the window does. CornerAt asks CanResize on every move,
    // so refusing it over that corner takes away one resize handle and leaves the other three.
    protected override bool CanResize { get { return !editing && !drawing && crushAt == 0 && !InPeelZone(lastMouse); } }

    protected override bool IsButton(Point p)
    {
        if (editing || crushAt != 0) return false;
        if (drawing) return PaperRect.Contains(p); // the paper is a surface, not a handle
        if (InPeelZone(p)) return true;
        if (Count > 1 && EdgeRect.Contains(p)) return true;
        for (int i = 0; i < boxes.Count; i++)
            if (Grow(boxes[i], P(5)).Contains(p)) return true;
        return false;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        lastMouse = e.Location;

        // A second click screws the sheet up. The first one's text box has not opened yet, which
        // is the whole reason it waits; a corner that can reset a custom size keeps its own
        // double click, and the peel corner is the fold's.
        if (e.Button == MouseButtons.Left && e.Clicks > 1 && !editing && !drawing && !tossing
            && crushAt == 0 && animAt == 0 && PaperRect.Contains(e.Location)
            && !InPeelZone(e.Location) && !OnSizedCorner(e.Location))
        {
            if (writeArm != null) writeArm.Stop();
            FoldAndToss();
            return;
        }

        // The right button draws while it is held, and is a menu only if it comes up without
        // having drawn. Nothing is committed here: a hold arms the pen, a drag starts the stroke.
        if (e.Button == MouseButtons.Right && !editing && !tossing && crushAt == 0 && animAt == 0
            && PaperRect.Contains(e.Location))
        {
            rightDown = true;
            rightAt = e.Location;
            Capture = true;
            if (penArm == null) { penArm = new Timer(); penArm.Tick += ArmPen; }
            penArm.Interval = 180;
            penArm.Start();
            return;
        }

        if (drawing && e.Button == MouseButtons.Left && PaperRect.Contains(e.Location))
        {
            inking = true;
            wet.Clear();
            wet.Add(ToPaper(e.Location));
            wetAt = e.Location;
            Capture = true;
            Render();
            return;
        }
        if (e.Button == MouseButtons.Left && animAt == 0 && InPeelZone(e.Location))
        {
            peeling = true;
            peelMoved = false;
            peelT = PeelRest;
            peelHold = PeelRest - Along(e.Location);
            Capture = true; // the pointer leaves the paper long before the sheet does
            return;         // and this is neither a window drag nor a resize, so the base
        }                   // never hears about it
        base.OnMouseDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        lastMouse = e.Location;

        // Held down and now moving: a scribble, and no longer a menu.
        if (rightDown && !inking)
        {
            int slop = Math.Max(SystemInformation.DragSize.Width, SystemInformation.DragSize.Height);
            if (Math.Abs(e.X - rightAt.X) + Math.Abs(e.Y - rightAt.Y) <= slop) return;
            if (penArm != null) penArm.Stop();
            BeginStroke(rightAt, true);
        }
        if (inking && inkRight) { Extend(e.Location); return; }

        if (drawing)
        {
            if (Cursor != Cursors.Cross) Cursor = Cursors.Cross;
            if (!inking) return;    // and never the base's, which would carry the window off
            Extend(e.Location);
            return;
        }
        if (!peeling) { base.OnMouseMove(e); return; }

        float gone = PeelGone;
        float t = Math.Max(PeelRest * 0.6f, Math.Min(gone, Along(e.Location) + peelHold));
        if (Math.Abs(t - peelT) >= 0.4f) { peelT = t; Render(); }
        if (!peelMoved && t > PeelRest + Math.Max(SystemInformation.DragSize.Width, SystemInformation.DragSize.Height))
            peelMoved = true;

        // Pulled right across the sheet: it comes away now, with the hand still down, so the
        // note carries on to wherever that hand is going.
        if (peelMoved && t >= gone * 0.55f)
        {
            peeling = false;
            peelMoved = false;
            Capture = false;
            peelT = PeelRest;
            Peel(Cursor.Position, true);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right && (rightDown || (inking && inkRight)))
        {
            if (penArm != null) penArm.Stop();
            bool drew = inking && inkRight;
            rightDown = false;
            inkRight = false;
            Capture = false;
            if (drew)
            {
                inking = false;
                AddStroke(TopSheet, wet);
                wet.Clear();
                if (!drawing) Cursor = Cursors.Default;
                Render();
                return;     // the scribble was the gesture, so no menu behind it
            }
            base.OnMouseUp(e); // nothing drawn: an ordinary right click, and the menu it asks for
            return;
        }
        if (inking && e.Button == MouseButtons.Left)
        {
            inking = false;
            Capture = false;
            AddStroke(TopSheet, wet);
            wet.Clear();
            Render();
            return; // the stroke was the click
        }
        if (peeling && e.Button == MouseButtons.Left)
        {
            peeling = false;
            Capture = false;
            float from = peelT;
            // Let go past the turn of the sheet, or clicked without dragging at all: it finishes
            // the fold on its own. Short of that it falls back flat.
            if (!peelMoved || from > PeelGone * 0.3f)
            {
                Point drop = peelMoved ? Cursor.Position
                    : new Point(Left + Width / 2 + (int)(Width * 1.05f), Top + Height / 2 + (int)(Height * 0.25f));
                Fling(from, PeelGone, delegate { peelT = PeelRest; Peel(drop, false); });
            }
            else Fling(from, PeelRest, null);
            return; // a peel is not a click: don't open the text box as well
        }
        base.OnMouseUp(e);
    }

    protected override void OnWidgetClick(Point p)
    {
        if (crushAt != 0 || animAt != 0 || drawing || tossing) return;
        for (int i = 0; i < boxes.Count; i++)
            if (Grow(boxes[i], P(5)).Contains(p)) { Toggle(boxLines[i]); return; }
        if (Count > 1 && EdgeRect.Contains(p)) { Turn(1); return; }
        // Writing waits out the double-click time: a box that had already opened would take the
        // second click itself, and the sheet would never reach the bin.
        if (writeArm == null) { writeArm = new Timer(); writeArm.Tick += OpenWriting; }
        writeArm.Stop();
        writeArm.Interval = Math.Max(120, SystemInformation.DoubleClickTime);
        writeArm.Start();
    }

    void ArmPen(object sender, EventArgs e)
    {
        penArm.Stop();
        if (IsDisposed || !rightDown || inking) return;
        BeginStroke(rightAt, true); // held still: the stroke begins as a dot under the pointer
    }

    void BeginStroke(Point p, bool right)
    {
        inking = true;
        inkRight = right;
        wet.Clear();
        wet.Add(ToPaper(p));
        wetAt = p;
        Capture = true;
        if (Cursor != Cursors.Cross) Cursor = Cursors.Cross;
        Render();
    }

    // One more point on the stroke, if the hand has moved far enough to be worth keeping: a point
    // every couple of pixels draws the same line and keeps the settings file small.
    void Extend(Point p)
    {
        float step = P(2.6f);
        if (Math.Abs(p.X - wetAt.X) + Math.Abs(p.Y - wetAt.Y) < step) return;
        wetAt = p;
        if (wet.Count < 400) wet.Add(ToPaper(p));
        Render();
    }

    void OpenWriting(object sender, EventArgs e)
    {
        writeArm.Stop();
        if (IsDisposed || tossing || drawing || crushAt != 0 || animAt != 0) return;
        BeginEdit();
    }

    // The corners that resize keep their own double click, which resets a custom size. Mirrors
    // the base's 24 pt zone; the fourth corner is the peel corner and never resizes.
    bool OnSizedCorner(Point p)
    {
        if (Settings.GetInt("custom_w", 0) <= 0 || !CanResize) return false;
        int zone = Px(24);
        bool left = p.X < zone, right = p.X >= Width - zone;
        bool top = p.Y < zone, bottom = p.Y >= Height - zone;
        return (left || right) && (top || bottom);
    }

    // Double-clicked: the sheet turns over on itself, closes up, and goes in the bin.
    void FoldAndToss()
    {
        if (tossing || crushAt != 0) return;
        if (editor != null) editor.Close();
        StopDrawing();
        tossing = true;
        Fling(PeelNow, PeelGone * 0.45f, delegate { Crush(); });
    }

    // ---- peeling a sheet off ----
    void Peel(Point screen, bool follow)
    {
        string text = GetNote(TopSheet);
        string ink = Settings.Get(Key("draw.", TopSheet), "");
        long edited = GetEdited(TopSheet);
        string face = Face;
        bool hand = Hand, ruled = Ruled, tilt = Tilted;
        string size = TextSize;
        int scale = Settings.GetInt("scale", 100), opacity = Settings.GetInt("opacity", 100);
        int cw = Settings.GetInt("custom_w", 0), ch = Settings.GetInt("custom_h", 0);

        // The sheet leaves as a note of its own, in the same paper and hand, where it was let go.
        PluginApi.AddWidget(Settings.Type, screen, follow, delegate(Section s)
        {
            s.Set("pad", false);
            s.Set("count", 1);
            s.Set("top", 0);
            s.SetText("text.0", text);
            if (ink.Length > 0) s.Set("draw.0", ink);
            if (edited > 0) s.Set("edited.0", edited);
            s.Set("face", face);
            s.Set("hand", hand);
            s.Set("ruled", ruled);
            s.Set("tilt", tilt);
            if (size != "medium") s.Set("textsize", size);
            if (scale != 100) s.Set("scale", scale);
            if (opacity != 100) s.Set("opacity", opacity);
            if (cw > 0 && ch > 0) { s.Set("custom_w", cw); s.Set("custom_h", ch); }
        });

        // A pad has another sheet under the one that just left. A note on its own does not:
        // it has gone to where it was dropped, so what is left here is nothing.
        if (IsPad) DropSheet(TopSheet);
        else PluginApi.RemoveWidget(this);
    }

    // The ball as it stands, handed to a bin at the bottom left of this screen. From here the
    // flight is nothing to do with the sheet: the pad can drop it and a lone note can go.
    void Throw()
    {
        RectangleF r = PaperRect;
        var centre = new Point(Left + (int)(r.X + r.Width / 2f), Top + (int)(r.Y + r.Height / 2f));
        Rectangle work = Screen.FromRectangle(new Rectangle(Location, Size)).WorkingArea;
        // The sheet, and how far into the crumple it is, rather than the ball: the ball is what
        // those two draw, and it carries on tightening on the way.
        Toss.Begin(centre, r.Width, CrushProgress, Sheet, P(1f), work,
            Settings.GetBool("topmost", false));
    }

    void Crush()
    {
        if (crushAt != 0) return;
        StopDrawing();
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
        StopDrawing(); // one or the other: the pen and the text box both want the sheet
        editing = true;
        Render(); // straighten first, so the box lands exactly over the text
        RectangleF a = TextArea;
        var screen = new Rectangle(Left + (int)a.X, Top + (int)a.Y, (int)a.Width, (int)a.Height);
        int idx = TopSheet;
        Paper paper = Sheet;
        editor = new NoteEditor(screen, GetNote(idx).Replace("\n", "\r\n"), InkFont(TextPt, false, false), paper.Ink, paper.Fill);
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
        if (drawing)
        {
            menu.Add("Put the Pen Away", delegate { StopDrawing(); });
            menu.Add("Undo Last Stroke", delegate { UndoStroke(TopSheet); });
            menu.AddSeparator();
        }
        else
        {
            menu.Add("Write on This Sheet", BeginEdit);
            menu.Add("Draw on This Sheet", delegate { StartDrawing(); });
        }
        if (!drawing && Settings.Get(Key("draw.", TopSheet), "").Length > 0)
            menu.Add("Rub Out the Drawing", delegate
            {
                Settings.Remove(Key("draw.", TopSheet));
                Render();
            });
        menu.Add("New Sheet", NewSheet);
        if (IsPad) menu.Add("Peel This Sheet Off", delegate
        {
            if (animAt != 0 || crushAt != 0) return;
            StopDrawing();
            Point drop = new Point(Left + Width / 2 + (int)(Width * 1.05f), Top + Height / 2 + (int)(Height * 0.25f));
            Fling(PeelRest, PeelGone, delegate { peelT = PeelRest; Peel(drop, false); });
        });
        if (Count > 1)
        {
            menu.Add("Next Sheet", delegate { Turn(1); });
            menu.Add("Previous Sheet", delegate { Turn(-1); });
        }

        var style = menu.AddSubmenu("Style");
        style.AddChoice("Handwriting", Hand, delegate { Settings.Set("hand", true); Changed(); });
        style.AddChoice("Plain", !Hand, delegate { Settings.Set("hand", false); Changed(); });
        style.AddSeparator();
        string size = TextSize;
        style.AddChoice("Small Text", size == "small", delegate { SetSize("small"); });
        style.AddChoice("Medium Text", size == "medium", delegate { SetSize("medium"); });
        style.AddChoice("Large Text", size == "large", delegate { SetSize("large"); });
        style.AddSeparator();
        style.AddCheck("Ruled Lines", Ruled, delegate { Settings.Set("ruled", !Ruled); Render(); });
        style.AddCheck("Tilt", Tilted, delegate { Settings.Set("tilt", !Tilted); Render(); });

        menu.AddDestructive(Count > 1 ? "Screw This Sheet Up" : "Screw It Up", FoldAndToss);
    }

    void StartDrawing()
    {
        if (editor != null) editor.Close();
        if (crushAt != 0) return;
        drawing = true;
        Render();
    }

    void StopDrawing()
    {
        if (!drawing) return;
        if (inking) { AddStroke(TopSheet, wet); wet.Clear(); inking = false; Capture = false; }
        drawing = false;
        Cursor = Cursors.Default;
        Render();
    }

    void SetSize(string size)
    {
        if (editor != null) editor.Close(); // it is laid out in the old size
        Settings.Set("textsize", size);
        Changed();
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
            if (penArm != null) { penArm.Dispose(); penArm = null; }
            if (writeArm != null) { writeArm.Dispose(); writeArm = null; }
            foreach (var f in inkFonts.Values) f.Dispose();
            inkFonts.Clear();
        }
        base.Dispose(disposing);
    }

    // ---- the bin, and the sheet on its way to it ----
    //
    // Neither is a widget. They are two small windows of the same kind the app gives a widget --
    // per-pixel alpha, never activated, the mouse passing straight through -- and they are gone a
    // second later. That surface belongs to the app, so these paint themselves: one bitmap handed
    // to UpdateLayeredWindow a frame, which for a second of animation costs nothing worth saving.
    class Layer : Form
    {
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hWnd, IntPtr dest,
            ref Point pos, ref Size size, IntPtr src, ref Point srcPos, int key, ref Blend blend, int flags);

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct Blend { public byte Op, Flags, Alpha, Format; }

        protected Layer(bool onTop)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = onTop; // a note kept above other windows is thrown away above them too
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x00080000  // WS_EX_LAYERED
                           | 0x08000000  // WS_EX_NOACTIVATE: it never takes the focus
                           | 0x00000080  // WS_EX_TOOLWINDOW: and is not in Alt-Tab
                           | 0x00000020; // WS_EX_TRANSPARENT: the mouse goes straight through
                return p;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected void Blit(Bitmap bmp, Point at)
        {
            if (!IsHandleCreated || IsDisposed) return;
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(screen);
            IntPtr hbmp = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                hbmp = bmp.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(mem, hbmp);
                var size = new Size(bmp.Width, bmp.Height);
                var src = new Point(0, 0);
                var pos = at;
                var blend = new Blend { Op = 0, Flags = 0, Alpha = 255, Format = 1 }; // AC_SRC_ALPHA
                UpdateLayeredWindow(Handle, screen, ref pos, ref size, mem, ref src, 0, ref blend, 2);
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(mem, old);
                if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        protected static GraphicsPath Rounded(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // A wastepaper bin, drawn rather than pictured: a tapered body with a ring of slots, a rim it
    // can be thrown past, and a shadow on the floor. Greys, so it sits on any wallpaper.
    sealed class Bin : Layer
    {
        readonly float z;
        readonly Bitmap bmp;
        readonly Point home;
        readonly Point mouth;
        public Point Mouth { get { return mouth; } }

        public Bin(float z, Rectangle work, bool onTop) : base(onTop)
        {
            this.z = z;
            int w = (int)(104 * z), h = (int)(116 * z);
            Size = new Size(w, h);
            bmp = new Bitmap(w, h);
            home = new Point(work.Left + (int)(26 * z), work.Bottom - h - (int)(16 * z));
            mouth = new Point(home.X + w / 2, home.Y + (int)(22 * z));
            Show();
        }

        // out: 0 is below the edge of the screen, 1 fully risen. dip: the rim gives as paper lands.
        public void Frame(float outness, float dip)
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Draw(g, dip);
            }
            Blit(bmp, new Point(home.X, home.Y + (int)((1f - outness) * (Height + 8 * z))));
        }

        void Draw(Graphics g, float dip)
        {
            float pad = 5 * z;
            float cx = Width / 2f;
            float rim = 13 * z;
            float top = 18 * z + dip * 4f * z;
            float bottom = Height - pad;
            float topW = Width - pad * 2f, botW = topW * 0.72f;

            // On the floor, not behind it: a soft pool that tightens towards the base.
            for (int i = 4; i >= 1; i--)
            {
                float k = i / 4f;
                using (var br = new SolidBrush(Color.FromArgb((int)(22 * (1f - k) + 8), 0, 0, 0)))
                    g.FillEllipse(br, cx - botW / 2f - 7 * z * k, bottom - 5 * z - 4 * z * k,
                        botW + 14 * z * k, 11 * z + 8 * z * k);
            }

            var body = new[]
            {
                new PointF(cx - topW / 2f, top), new PointF(cx + topW / 2f, top),
                new PointF(cx + botW / 2f, bottom), new PointF(cx - botW / 2f, bottom)
            };
            using (var br = new LinearGradientBrush(new PointF(0, top - 1), new PointF(0, bottom + 1),
                       Color.FromArgb(255, 0x55, 0x55, 0x5C), Color.FromArgb(255, 0x26, 0x26, 0x2A)))
                g.FillPolygon(br, body);

            // Slots, narrowing with the body so they read as upright on a taper.
            using (var slot = new SolidBrush(Color.FromArgb(54, 0, 0, 0)))
                for (int i = -2; i <= 2; i++)
                {
                    float f = i / 2.6f;
                    var line = new[]
                    {
                        new PointF(cx + topW * f - 1.6f * z, top + rim * 0.9f),
                        new PointF(cx + topW * f + 1.6f * z, top + rim * 0.9f),
                        new PointF(cx + botW * f + 1.4f * z, bottom - 7 * z),
                        new PointF(cx + botW * f - 1.4f * z, bottom - 7 * z)
                    };
                    g.FillPolygon(slot, line);
                }

            // An open mouth: the inside of the bin, then a ring of rim around it. A bar across the
            // top would read as a lid, and nothing could be thrown in.
            float mw = topW + 5 * z, mh = rim * 1.55f;
            var opening = new RectangleF(cx - mw / 2f, top - mh / 2f, mw, mh);
            using (var ring = new LinearGradientBrush(new PointF(0, opening.Top), new PointF(0, opening.Bottom),
                       Color.FromArgb(255, 0x74, 0x74, 0x7C), Color.FromArgb(255, 0x3E, 0x3E, 0x45)))
                g.FillEllipse(ring, opening);
            var inside = new RectangleF(opening.X + 3.5f * z, opening.Y + 3f * z,
                opening.Width - 7f * z, opening.Height - 6f * z);
            using (var hole = new LinearGradientBrush(new PointF(0, inside.Top), new PointF(0, inside.Bottom),
                       Color.FromArgb(255, 0x10, 0x10, 0x13), Color.FromArgb(255, 0x24, 0x24, 0x29)))
                g.FillEllipse(hole, inside);
            using (var pen = new Pen(Color.FromArgb(64, 255, 255, 255), Math.Max(1f, z)))
                g.DrawArc(pen, opening.X + z, opening.Y + z, opening.Width - 2 * z, opening.Height - 2 * z, 190, 160);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && bmp != null) bmp.Dispose();
            base.Dispose(disposing);
        }
    }

    // The ball, between the sheet it came from and the bin it is going into.
    sealed class Scrap : Layer
    {
        readonly Paper paper;
        readonly float z;
        readonly Bitmap bmp;

        public Scrap(Paper paper, float z, int side, bool onTop) : base(onTop)
        {
            this.paper = paper;
            this.z = z;
            Size = new Size(side, side);
            bmp = new Bitmap(side, side);
            Show();
        }

        // centre: where it is now. sheet: the paper it was, which is what the crumple is drawn
        // from. crush: how far into that crumple. turn: how far round it has gone.
        public void Frame(Point centre, float sheet, float crush, float turn)
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float m = Width / 2f;
                g.TranslateTransform(m, m);
                g.RotateTransform(turn * 360f);
                g.TranslateTransform(-m, -m);
                DrawCrumple(g, paper, new RectangleF(m - sheet / 2f, m - sheet / 2f, sheet, sheet),
                    crush, 255, z);
            }
            Blit(bmp, new Point(centre.X - Width / 2, centre.Y - Height / 2));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && bmp != null) bmp.Dispose();
            base.Dispose(disposing);
        }
    }

    // The throw: the bin comes up, the paper goes in, the rim gives, the bin goes back down. One
    // clock for both windows, and nothing of the note's is left by the time it starts.
    sealed class Toss
    {
        const int Rise = 190, Fly = 500, Land = 150, Sink = 240;

        readonly Bin bin;
        readonly Scrap scrap;
        readonly Timer clock = new Timer();
        readonly int began = Environment.TickCount;
        readonly Point from, mouth;
        readonly float sheet, crush, arc;
        bool landed;

        public static void Begin(Point centre, float sheet, float crush, Paper paper, float z,
            Rectangle work, bool onTop)
        {
            new Toss(centre, sheet, crush, paper, z, work, onTop);
        }

        Toss(Point centre, float sheet, float crush, Paper paper, float z, Rectangle work, bool onTop)
        {
            this.sheet = Math.Max(24f, sheet);
            this.crush = Math.Max(0f, Math.Min(1f, crush));
            from = centre;
            bin = new Bin(z, work, onTop);
            mouth = bin.Mouth;
            // The ball is a third of the sheet and spins, so a little over half the sheet across
            // holds it in every position.
            scrap = new Scrap(paper, z, (int)Math.Max(this.sheet * 0.62f, 36f * z), onTop);
            float dx = mouth.X - from.X, dy = mouth.Y - from.Y;
            // Thrown, not dropped: the longer the throw, the higher it goes over.
            arc = Math.Max(90f * z, (float)Math.Sqrt(dx * dx + dy * dy) * 0.3f);
            clock.Interval = 16;
            clock.Tick += Step;
            clock.Start();
            Step(null, null);
        }

        void Step(object sender, EventArgs e)
        {
            int t = Environment.TickCount - began;

            if (t < Rise)
            {
                float p = t / (float)Rise;
                bin.Frame(1f - (1f - p) * (1f - p) * (1f - p), 0f);
                scrap.Frame(from, sheet, crush, 0f);
                return;
            }

            if (t < Rise + Fly)
            {
                float f = (t - Rise) / (float)Fly;
                bin.Frame(1f, 0f);
                int x = (int)(from.X + (mouth.X - from.X) * f);
                int y = (int)(from.Y + (mouth.Y - from.Y) * f - arc * 4f * f * (1f - f));
                // It closes the rest of the way in the first part of the throw, and falls away a
                // little as it goes.
                float c = crush + (1f - crush) * Math.Min(1f, f * 3.2f);
                scrap.Frame(new Point(x, y), sheet * (1f - 0.14f * f), c, f * 1.4f);
                return;
            }

            if (!landed)
            {
                landed = true;
                scrap.Close();  // it is inside the bin now, and nothing sees it again
            }

            if (t < Rise + Fly + Land)
            {
                float p = (t - Rise - Fly) / (float)Land;
                bin.Frame(1f, (float)Math.Sin(p * Math.PI));
                return;
            }

            if (t < Rise + Fly + Land + Sink)
            {
                float p = (t - Rise - Fly - Land) / (float)Sink;
                bin.Frame(1f - p * p, 0f);
                return;
            }

            clock.Stop();
            clock.Dispose();
            bin.Close();
        }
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

        // It is the paper's own colour, not a transparency key. A key keeps only the pixels that
        // differ from it, and ClearType draws a 1 px handwritten stroke almost entirely out of its
        // coloured fringes — so keying away the near-white body left blue, spidery letters where
        // black ones had been. Over the sheet's own text area, paper-coloured is invisible anyway.
        public NoteEditor(Rectangle screenRect, string text, Font font, Color fore, Color back)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = screenRect;
            BackColor = back;
            box = new NoteBox
            {
                Multiline = true, AcceptsReturn = true, WordWrap = true, ScrollBars = ScrollBars.None,
                BorderStyle = BorderStyle.None, BackColor = back, ForeColor = fore, Font = font,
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
