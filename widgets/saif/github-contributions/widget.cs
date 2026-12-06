using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using DeskWidgets;
using DeskWidgets.Widgets;

// The last few months of your contribution graph, with a bar along the bottom that expands
// into the three repositories you have committed to most. Clicking the bar grows it over the graph while
// the stacked repository marks fly apart into a row each; clicking it again puts them back.
[DeskWidget(Name = "GitHub Contributions", Description = "Your recent contribution graph, expanding into your top repositories")]
public sealed class GitHubContributions : CardWidget
{
    // ---------- layout, in points (P() turns these into pixels) ----------
    // The design this is drawn from is a card of its own shape, not one of the app's three:
    // 364 x 242 pt, where the margin is 4.4 per cent of the width, the bar a fifth of the
    // height, and a day 3.1 per cent of the width. Every number below is measured off it.
    const float CardW = 364, CardH = 242;
    const float M = 16;              // card margin
    const float TitleH = 22;         // the headline row, with the profile photo at its right
    const float Air = 27;            // between the headline and the graph
    const float BarH = 50;           // the collapsed bar
    const float HeaderH = 30;        // the same bar once the panel has grown
    const float PanelR = 14;         // panel corner radius
    const float Pad = 12;            // padding inside the panel
    const float Mark = 20;           // a repository mark, collapsed
    const float MarkOpen = 21;       // and expanded
    const float RowTop = 36;         // first row, from the panel's top
    const float RowPitch = 33;
    const float RowH = 24;
    const int Rows = 3;
    // Weeks across the graph. Twenty-two of them put a day at 3.1 per cent of the card's
    // width with a gap a third of that, which is the design's own grid, and seven rows of
    // them fill the height between the headline and the bar exactly.
    const int Show = 22;
    const int AnimMs = 420;

    sealed class Data
    {
        public string Login = "";
        public int Year, Total;
        public int Weeks;
        public int[] Levels = new int[0];      // week-major, 7 per week; -1 is a day outside the year
        public List<string> Repos = new List<string>();
        public List<string> Owners = new List<string>();
        public List<int> Counts = new List<int>();
    }

    Data data;
    Bitmap avatar;
    string status;
    bool needsToken, busy;
    readonly Timer refresh = new Timer { Interval = 30 * 60 * 1000 };

    // The expand/collapse transition. `open` is where we are heading, `anim` where we are:
    // 0 is the bar, 1 is the full panel. Draw advances it; NextFrameDelay keeps the frames coming.
    bool open;
    float anim, animFrom;
    int animStart;
    bool resized;      // a card size is waiting to be applied on the next frame

    public GitHubContributions(Section settings) : base(settings, true)
    {
        open = Settings.GetBool("open", false);
        anim = open ? 1f : 0f;
        KeepShape();
        LoadCache();
        refresh.Tick += delegate { Fetch(); };
    }

    // ---------- the transition ----------
    float Target { get { return open ? 1f : 0f; } }

    // Called once a frame, from Draw. Eased out so it arrives gently, like the panel is settling.
    float Advance()
    {
        if (anim == Target) return anim;
        // Nobody can see it: skip to the end rather than animate behind another window.
        if (IsCovered()) { anim = Target; return anim; }
        float p = Math.Min(1f, unchecked(Environment.TickCount - animStart) / (float)AnimMs);
        float e = 1f - (1f - p) * (1f - p) * (1f - p);
        anim = animFrom + (Target - animFrom) * e;
        if (p >= 1f) anim = Target;
        return anim;
    }

    protected override int NextFrameDelay()
    {
        KeepShape();                                   // between frames: Draw reads W and H
        if (resized) { resized = false; return 10; }   // one more frame, at the new size
        return anim != Target ? 15 : -1;
    }

    // A card comes in three shapes - 170 square, 364 x 170 and 364 x 382 - and this graph wants
    // a fourth, the one it was designed on. There is no way to ask for a size, so it asks the
    // way a person resizing the card would, and then keeps its hands off: once the size on file
    // is not the one this put there, the card is the person's, and the Size menu still works
    // because a change of scale lands here as a new size rather than a crop.
    void KeepShape()
    {
        int w = (int)Math.Round(P(CardW)), h = (int)Math.Round(P(CardH));
        int cw = Settings.GetInt("custom_w", 0), ch = Settings.GetInt("custom_h", 0);
        int mw = Settings.GetInt("shape_w", 0), mh = Settings.GetInt("shape_h", 0);
        if (w <= 0 || h <= 0 || (cw == w && ch == h)) return;
        if (cw > 0 && ch > 0 && (cw != mw || ch != mh)) return;   // resized by hand: leave it
        Settings.Set("custom_w", w);
        Settings.Set("custom_h", h);
        Settings.Set("shape_w", w);
        Settings.Set("shape_h", h);
        resized = true;
    }

    void Toggle()
    {
        open = !open;
        Settings.Set("open", open);
        animFrom = anim;
        animStart = Environment.TickCount;
        Render();
    }

    static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
    static Color Fade(Color c, float a)
    {
        int v = (int)Math.Round(c.A * Math.Max(0f, Math.Min(1f, a)));
        return Color.FromArgb(v, c.R, c.G, c.B);
    }

    // ---------- where things are, for a given transition progress ----------
    float PanelTop(float t) { return Lerp(H - M - P(BarH), M, t); }
    float HeadH(float t) { return Lerp(P(BarH), P(HeaderH) * Grow, t); }

    // How much taller the open panel is than a medium card's, so its header, type and marks
    // grow with the card instead of a big card looking like a small one seen close up.
    float Grow { get { return Math.Min(1.5f, Math.Max(1f, (H - P(M) * 2) / P(170 - M * 2))); } }

    RectangleF PanelRect(float t)
    {
        float top = PanelTop(t);
        return new RectangleF(P(M), top, W - P(M) * 2, H - P(M) - top);
    }

    // A repository mark's place inside the panel: stacked at the right of the bar when closed,
    // one to a row when open.
    // Where the three rows sit in the open panel. The constants describe a medium card; on a
    // taller one the pitch opens out, up to twice that, and the group is centred in what the
    // header leaves, rather than the rows huddling at the top of a half-empty panel.
    void RowLayout(out float pitch, out float rowH, out float rowTop)
    {
        float head = HeadH(1f);
        float body = Math.Max(P(RowH), H - P(M) - PanelTop(1f) - head);
        pitch = Math.Min(P(RowPitch) * 2f, body / Rows);
        rowH = Math.Min(P(RowH) * 1.6f, pitch * 0.75f);
        rowTop = head + (body - (pitch * (Rows - 1) + rowH)) / 2f;
    }

    PointF MarkAt(int i, float t)
    {
        float inner = W - P(M) * 2;
        float closedX = inner - P(Pad) - P(Mark) - P(8) - P(Mark) - (2 - i) * P(13);
        float closedY = (P(BarH) - P(Mark)) / 2f;
        float pitch, rowH, rowTop;
        RowLayout(out pitch, out rowH, out rowTop);
        float openX = P(Pad);
        float openY = rowTop + i * pitch + (rowH - rowH * (MarkOpen / RowH)) / 2f;
        return new PointF(Lerp(closedX, openX, t), Lerp(closedY, openY, t));
    }

    // ---------- data ----------
    static string CacheDir { get { return Path.Combine(PluginApi.DataDir, "cache"); } }
    static string CacheJson { get { return Path.Combine(CacheDir, "github-contributions.json"); } }
    static string CacheAvatar { get { return Path.Combine(CacheDir, "github-contributions-avatar.png"); } }

    protected override void OnStart()
    {
        refresh.Start();
        Fetch();
    }

    void LoadCache()
    {
        try
        {
            if (File.Exists(CacheJson)) data = Parse(File.ReadAllText(CacheJson));
            if (File.Exists(CacheAvatar)) avatar = LoadBitmap(File.ReadAllBytes(CacheAvatar));
        }
        catch (Exception) { data = null; }
    }

    // The calendar year, so the graph ends in empty days the way GitHub's own does.
    static string BuildQuery()
    {
        // Two collections in the one request: the calendar year behind the headline and the top
        // repositories, and the last `Show` weeks behind the graph. The window starts on a Sunday
        // so its first column is a whole week, the way GitHub lays a calendar out, and it has to
        // name its end: given only a start, GitHub answers with a whole year from there.
        DateTime today = DateTime.Today;
        DateTime sunday = today.AddDays(-(int)today.DayOfWeek);
        string year = Stamp(new DateTime(today.Year, 1, 1));
        string window = Stamp(sunday.AddDays(-7 * (Show - 1)));
        string until = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T23:59:59Z";
        return "query { viewer { login avatarUrl(size: 96) " +
            "year: contributionsCollection(from: \"" + year + "\") { " +
                "contributionCalendar { totalContributions } " +
                "commitContributionsByRepository(maxRepositories: 6) { repository { name owner { login } } contributions { totalCount } } " +
            "} " +
            "recent: contributionsCollection(from: \"" + window + "\", to: \"" + until + "\") { " +
                "contributionCalendar { weeks { contributionDays { contributionLevel weekday } } } " +
            "} } }";
    }

    static string Stamp(DateTime d)
    {
        return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z";
    }

    void Fetch()
    {
        if (busy) return;
        busy = true;
        string json = null, error = null;
        byte[] avatarBytes = null;
        bool tokenProblem = false;

        Background<bool>(delegate
        {
            try
            {
                string token = Token();
                if (token == null) tokenProblem = true;
                else
                {
                    json = Post(token, new JavaScriptSerializer().Serialize(
                        new Dictionary<string, object> { { "query", BuildQuery() } }));
                    string url = AvatarUrl(json);
                    if (url != null) avatarBytes = Download(url);
                }
            }
            catch (WebException ex)
            {
                var resp = ex.Response as HttpWebResponse;
                if (resp != null && resp.StatusCode == HttpStatusCode.Unauthorized) tokenProblem = true;
                else error = "Offline";
            }
            catch (Exception) { error = "Couldn't refresh"; }
            return true;
        },
        delegate
        {
            busy = false;
            needsToken = tokenProblem;
            status = tokenProblem ? "Click to connect" : error;
            if (json != null)
            {
                try
                {
                    data = Parse(json);
                    Directory.CreateDirectory(CacheDir);
                    File.WriteAllText(CacheJson, json);
                    if (avatarBytes != null)
                    {
                        File.WriteAllBytes(CacheAvatar, avatarBytes);
                        if (avatar != null) avatar.Dispose();
                        avatar = LoadBitmap(avatarBytes);
                    }
                }
                catch (Exception) { status = "Couldn't read GitHub's reply"; }
            }
            Render();
        });
    }

    string Token()
    {
        string saved = Settings.Get("token", "");
        if (saved.Length > 0)
        {
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                    Convert.FromBase64String(saved), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception) { return null; }
        }
        return Settings.Get("auth", "") == "gh" ? GhCliToken() : null;
    }

    static bool GhCliInstalled
    {
        get
        {
            foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try { if (dir.Length > 0 && File.Exists(Path.Combine(dir.Trim(), "gh.exe"))) return true; }
                catch (ArgumentException) { }
            }
            return false;
        }
    }

    static string GhCliToken()
    {
        try
        {
            var psi = new ProcessStartInfo("gh", "auth token")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(5000);
                return p.ExitCode == 0 && output.Length > 0 ? output : null;
            }
        }
        catch (Exception) { return null; }
    }

    static string Post(string token, string body)
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
        var req = (HttpWebRequest)WebRequest.Create("https://api.github.com/graphql");
        req.Method = "POST";
        req.UserAgent = "DeskWidgets";
        req.ContentType = "application/json";
        req.Timeout = 20000;
        req.Headers["Authorization"] = "bearer " + token;
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
        using (var resp = req.GetResponse())
        using (var r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            return r.ReadToEnd();
    }

    static byte[] Download(string url)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "DeskWidgets";
        req.Timeout = 20000;
        using (var resp = req.GetResponse())
        using (var s = resp.GetResponseStream())
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            return ms.ToArray();
        }
    }

    static Dictionary<string, object> Viewer(string json)
    {
        var root = (Dictionary<string, object>)new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 }.DeserializeObject(json);
        return (Dictionary<string, object>)((Dictionary<string, object>)root["data"])["viewer"];
    }

    static string AvatarUrl(string json) { return Viewer(json)["avatarUrl"] as string; }

    static Data Parse(string json)
    {
        var v = Viewer(json);
        var cc = (Dictionary<string, object>)v["year"];
        var cal = (Dictionary<string, object>)cc["contributionCalendar"];
        var d = new Data
        {
            Login = (string)v["login"],
            Year = DateTime.Today.Year,
            Total = Convert.ToInt32(cal["totalContributions"])
        };

        var recent = (Dictionary<string, object>)((Dictionary<string, object>)v["recent"])["contributionCalendar"];
        var weeks = (object[])recent["weeks"];
        d.Weeks = weeks.Length;
        d.Levels = new int[d.Weeks * 7];
        for (int i = 0; i < d.Levels.Length; i++) d.Levels[i] = -1;   // days the window does not cover
        for (int w = 0; w < weeks.Length; w++)
            foreach (Dictionary<string, object> day in (object[])((Dictionary<string, object>)weeks[w])["contributionDays"])
            {
                int wd = Convert.ToInt32(day["weekday"]);
                if (wd >= 0 && wd < 7) d.Levels[w * 7 + wd] = LevelOf((string)day["contributionLevel"]);
            }

        var byRepo = (object[])cc["commitContributionsByRepository"];
        var names = new List<string>();
        var owners = new List<string>();
        var counts = new List<int>();
        foreach (Dictionary<string, object> e in byRepo)
        {
            var repo = (Dictionary<string, object>)e["repository"];
            names.Add((string)repo["name"]);
            owners.Add((string)((Dictionary<string, object>)repo["owner"])["login"]);
            counts.Add(Convert.ToInt32(((Dictionary<string, object>)e["contributions"])["totalCount"]));
        }
        // Biggest first, then the top three.
        for (int i = 0; i < counts.Count; i++)
            for (int j = i + 1; j < counts.Count; j++)
                if (counts[j] > counts[i])
                {
                    int c = counts[i]; counts[i] = counts[j]; counts[j] = c;
                    string n = names[i]; names[i] = names[j]; names[j] = n;
                    string o = owners[i]; owners[i] = owners[j]; owners[j] = o;
                }
        for (int i = 0; i < counts.Count && i < Rows; i++)
        {
            d.Repos.Add(names[i]);
            d.Owners.Add(owners[i]);
            d.Counts.Add(counts[i]);
        }
        return d;
    }

    static int LevelOf(string level)
    {
        switch (level)
        {
            case "FIRST_QUARTILE": return 1;
            case "SECOND_QUARTILE": return 2;
            case "THIRD_QUARTILE": return 3;
            case "FOURTH_QUARTILE": return 4;
            default: return 0;
        }
    }

    static Bitmap LoadBitmap(byte[] bytes)
    {
        using (var ms = new MemoryStream(bytes))
        using (var img = Image.FromStream(ms))
            return new Bitmap(img);
    }

    // ---------- interaction ----------
    bool Connected { get { return Settings.Get("token", "").Length > 0 || Settings.Get("auth", "") == "gh"; } }

    void Connect()
    {
        bool useCli = false;
        bool cli = GhCliInstalled;
        var values = InputDialog.Ask("Connect GitHub",
            "Paste a GitHub personal access token (github.com/settings/tokens). No scopes are needed for public " +
            "contributions; add read:user to include private ones. It's stored encrypted for your Windows account only." +
            (cli ? " Or use the account you're signed in to with the GitHub CLI." : ""),
            new[] { new InputDialog.Field { Label = "Personal access token", Secret = true } }, "Connect",
            cli ? "Use my GitHub CLI login" : null,
            d => { useCli = true; d.DialogResult = DialogResult.OK; });
        if (useCli)
        {
            Settings.Remove("token");
            Settings.Set("auth", "gh");
            Fetch();
            return;
        }
        if (values == null || values[0].Trim().Length == 0) return;
        byte[] enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(values[0].Trim()), null, DataProtectionScope.CurrentUser);
        Settings.Set("token", Convert.ToBase64String(enc));
        Settings.Remove("auth");
        Fetch();
    }

    // The bar, and the rows once it has opened.
    bool InHeader(Point p)
    {
        RectangleF r = PanelRect(anim);
        return p.Y >= r.Top && p.Y <= r.Top + HeadH(anim) && p.X >= r.Left && p.X <= r.Right;
    }

    int RowAt(Point p)
    {
        if (anim < 1f || data == null) return -1;
        RectangleF r = PanelRect(anim);
        for (int i = 0; i < data.Repos.Count; i++)
        {
            float top = r.Top + P(RowTop) + i * P(RowPitch);
            if (p.Y >= top && p.Y <= top + P(RowH) && p.X >= r.Left && p.X <= r.Right) return i;
        }
        return -1;
    }

    protected override bool IsButton(Point p)
    {
        if (needsToken || data == null) return true;
        return InHeader(p) || RowAt(p) >= 0;
    }

    protected override void OnWidgetClick(Point p)
    {
        if (needsToken || data == null) { Connect(); return; }
        if (InHeader(p)) { Toggle(); return; }
        int row = RowAt(p);
        if (row >= 0) { OpenUrl("https://github.com/" + data.Owners[row] + "/" + data.Repos[row]); return; }
        OpenUrl("https://github.com/" + data.Login);
    }

    static void OpenUrl(string url)
    {
        try { Process.Start(url); }
        catch (Exception) { }
    }

    protected override void BuildWidgetMenu(PopupMenu menu)
    {
        menu.Add(open ? "Show the Graph" : "Show Top Repositories", Toggle);
        menu.Add("Refresh Now", Fetch);
        if (data != null) menu.Add("Open Profile on GitHub", delegate { OpenUrl("https://github.com/" + data.Login); });
        menu.Add(Connected ? "Change Account…" : "Connect GitHub…", Connect);
        if (Connected)
            menu.AddDestructive("Disconnect", delegate { Settings.Remove("token"); Settings.Remove("auth"); Fetch(); });
    }

    // ---------- drawing ----------
    static readonly Color[] DarkLevels = { Rgb(0x2C2C2E), Rgb(0x0E4429), Rgb(0x006D32), Rgb(0x26A641), Rgb(0x39D353) };
    static readonly Color[] LightLevels = { Rgb(0xEBEDF0), Rgb(0x9BE9A8), Rgb(0x40C463), Rgb(0x30A14E), Rgb(0x216E39) };
    static readonly Color[] VibrantLevels =
    {
        Color.FromArgb(36, 255, 255, 255), Color.FromArgb(90, 255, 255, 255), Color.FromArgb(140, 255, 255, 255),
        Color.FromArgb(195, 255, 255, 255), Color.FromArgb(245, 255, 255, 255)
    };

    protected override void DrawContent(Graphics g, Palette pal)
    {
        Data d = data ?? (IsHandleCreated ? null : Sample());
        if (d == null)
        {
            anim = Target;   // nothing to animate while there is nothing to show

            Label(g, needsToken ? "Connect GitHub" : "Loading GitHub…", F(15, "semibold"), pal.Fg,
                W / 2, H / 2 - P(22), W - P(M) * 2, StringAlignment.Center);
            Label(g, needsToken ? "Click to add a token, or sign in with the GitHub CLI." : (status ?? "Fetching your contributions"),
                F(11, "regular"), pal.Fg2, W / 2, H / 2 + P(2), W - P(M) * 2, StringAlignment.Center);
            return;
        }

        float t = Advance();
        // The graph dims as the panel climbs over it, and is gone by the time the panel covers
        // it. It has to reach zero, not merely fade: the Vibrant panel is frosted glass, so
        // anything left behind it shows through and collides with the panel's own words.
        float behind = Lerp(1f, 0f, t);

        DrawHeadline(g, pal, d, behind);
        DrawGraph(g, pal, d, behind);
        DrawPanel(g, pal, d, t);
    }

    void DrawHeadline(Graphics g, Palette pal, Data d, float a)
    {
        float m = P(M), av = P(TitleH);
        float photoX = W - m - av;
        Label(g, d.Total.ToString("N0") + " contributions in " + d.Year, F(12.5f, "semibold"), Fade(pal.Fg, a),
            m, m + P(1), photoX - m - P(8), StringAlignment.Near);

        // The account's photo, on the headline's right.
        var box = new RectangleF(photoX, m, av, av);
        if (avatar != null)
            using (var clip = new GraphicsPath())
            {
                clip.AddEllipse(box);
                var saved = g.Save();
                g.SetClip(clip, CombineMode.Intersect);
                if (a >= 0.99f)
                {
                    if (IsVibrant) DrawGray(g, avatar, box); else g.DrawImage(avatar, box);
                }
                else
                {
                    var ia = new System.Drawing.Imaging.ImageAttributes();
                    var cm = new System.Drawing.Imaging.ColorMatrix();
                    cm.Matrix33 = a;
                    ia.SetColorMatrix(cm);
                    g.DrawImage(avatar, new Rectangle((int)box.X, (int)box.Y, (int)box.Width, (int)box.Height),
                        0, 0, avatar.Width, avatar.Height, GraphicsUnit.Pixel, ia);
                    ia.Dispose();
                }
                g.Restore(saved);
            }
        else FillCircle(g, Fade(pal.Fill, a), box.X + av / 2, box.Y + av / 2, av / 2);
        using (var pen = new Pen(Fade(pal.Sep, a), Math.Max(1f, P(1))))
            g.DrawEllipse(pen, box);
    }

    void DrawGraph(Graphics g, Palette pal, Data d, float a)
    {
        if (d.Weeks <= 0) return;
        Color[] levels = IsVibrant ? VibrantLevels : IsDark ? DarkLevels : LightLevels;

        // The design's grid: `Show` days across the card's width with a gap a third of a day
        // between them, and seven rows of the same square down. On the card's own shape those
        // two come out the same size; on one the person has resized, the smaller wins, so the
        // graph keeps its proportions instead of running over the bar or off the edge.
        float m = P(M), top = m + P(TitleH) + P(Air);
        float inner = W - m * 2, avail = H - P(M) - P(BarH) - P(8) - top;
        if (avail <= 0 || inner <= 0) return;          // a card resized too small
        float cell = Math.Min(inner / (Show + (Show - 1) / 3f), avail / 9f);   // 7 rows + 6 thirds
        if (cell < P(2)) return;                       // too short to read a graph on
        float gap = cell / 3f;

        int fits = (int)((inner + gap) / (cell + gap));
        int cols = Math.Max(1, Math.Min(Math.Min(d.Weeks, Show), fits));
        int from = d.Weeks - cols;
        float left = m + (inner - (cols * cell + (cols - 1) * gap)) / 2f;
        float r = Math.Max(0.8f, cell * 0.22f);

        for (int w = 0; w < cols; w++)
            for (int day = 0; day < 7; day++)
            {
                int lvl = d.Levels[(from + w) * 7 + day];
                if (lvl < 0) continue;      // a day the window does not reach
                float x = left + w * (cell + gap), y = top + day * (cell + gap);
                FillRound(g, Fade(levels[lvl], a), new RectangleF(x, y, cell, cell), r);
            }
    }

    void DrawPanel(Graphics g, Palette pal, Data d, float t)
    {
        RectangleF panel = PanelRect(t);
        float headH = HeadH(t);

        Color fill = pal.Fill;
        FillRound(g, fill, panel, P(PanelR));
        using (var pen = new Pen(Fade(pal.Sep, 0.9f), Math.Max(1f, P(1))))
        using (var path = RoundRect(panel, P(PanelR)))
            g.DrawPath(pen, path);

        var saved = g.Save();
        using (var clip = RoundRect(panel, P(PanelR)))
            g.SetClip(clip, CombineMode.Intersect);

        // Header: the label and the chevron ride up as the header shrinks.
        float labelY = panel.Top + (headH - P(13) * Grow) / 2f;
        Label(g, "Top contributions in:", F(11.5f * Grow, "regular"), pal.Fg, panel.Left + P(Pad), labelY,
            panel.Width - P(Pad) * 2 - P(Mark) * 3 * Grow, StringAlignment.Near);

        float chev = P(Mark) * Grow;
        float chevX = panel.Right - P(Pad) - chev, chevY = panel.Top + (headH - chev) / 2f;
        using (var pen = new Pen(Fade(pal.Sep, 1f), Math.Max(1f, P(1))))
            g.DrawEllipse(pen, chevX, chevY, chev, chev);
        Chevron(g, pal.Fg2, chevX + chev / 2, chevY + chev / 2, P(4) * Grow, 180f * t);

        // The rows' words, fading in behind their marks, one after another. Type grows with the
        // row, so a bigger card reads as a bigger card and not as the same one further away.
        float pitch, rowH, rowTop0;
        RowLayout(out pitch, out rowH, out rowTop0);
        float markOpen = rowH * (MarkOpen / RowH);
        float fs = 11.5f * Math.Min(1.5f, rowH / P(RowH));
        for (int i = 0; i < d.Repos.Count; i++)
        {
            float a = Math.Max(0f, Math.Min(1f, (t - 0.45f - i * 0.12f) / 0.35f));
            if (a <= 0f) continue;
            float rowTop = panel.Top + rowTop0 + i * pitch + (1f - a) * P(6);
            float textX = panel.Left + P(Pad) + markOpen + P(8);
            float textY = rowTop + (rowH - P(fs * 1.05f)) / 2f;
            string count = d.Counts[i].ToString("N0");
            float countW = TextWidth(g, count, F(fs, "semibold")) + P(6);
            Label(g, d.Repos[i] + ":", F(fs, "regular"), Fade(pal.Fg, a), textX, textY,
                panel.Right - P(Pad) - countW - textX, StringAlignment.Near);
            Label(g, count, F(fs, "semibold"), Fade(pal.Fg2, a), panel.Right - P(Pad), textY,
                countW, StringAlignment.Far);
        }

        // The marks last, so they sit over the header while they are still stacked on it.
        Color[] marks = MarkColours(pal, d);
        for (int i = 0; i < d.Repos.Count; i++)
        {
            PointF at = MarkAt(i, t);
            float size = Lerp(P(Mark), markOpen, t);
            Monogram(g, pal, d.Repos[i], marks[i], panel.Left + at.X, panel.Top + at.Y, size, fill, t);
        }

        g.Restore(saved);
    }

    // One colour per repository, taken from its name so it keeps the same one as the ranking
    // moves, but nudged along when two land on the same colour: with only three marks on the
    // card, telling them apart matters more than the name deciding it outright.
    static Color[] MarkColours(Palette pal, Data d)
    {
        // Ordered so the first few repositories land on hues that are easy to tell apart.
        Color[] accents = { pal.Blue, pal.Orange, pal.Green, pal.Purple, pal.Red, pal.Yellow };
        var taken = new bool[accents.Length];
        var picked = new Color[Math.Max(Rows, d.Repos.Count)];
        for (int i = 0; i < d.Repos.Count; i++)
        {
            int h = 0;
            foreach (char c in d.Repos[i]) h = unchecked(h * 31 + c);
            int k = Math.Abs(h % accents.Length);
            for (int step = 0; step < accents.Length && taken[k]; step++) k = (k + 1) % accents.Length;
            taken[k] = true;
            picked[i] = accents[k];
        }
        return picked;
    }

    // The palette's accents are Apple's system colours, and white reads on all of them but
    // Yellow, which is far too light. Pal.OnAccent is one colour for the whole palette, so it
    // cannot tell them apart: take the ink from the fill itself. In Vibrant, where every accent
    // is white, this lands on the dark ink that palette wants anyway.
    static Color InkOn(Color fill)
    {
        float l = (0.299f * fill.R + 0.587f * fill.G + 0.114f * fill.B) / 255f;
        return l > 0.62f ? Rgb(0x1C1C1E) : Color.White;
    }

    // A repository's mark: its initial on its colour, with a ring in the panel's own colour so
    // the stack reads as overlapping discs.
    void Monogram(Graphics g, Palette pal, string name, Color c0, float x, float y, float size, Color ring, float t)
    {
        float cx = x + size / 2, cy = y + size / 2;
        if (t < 0.6f)   // the ring only matters while the discs overlap
            FillCircle(g, ring, cx, cy, size / 2 + Math.Max(1f, P(1.2f)));
        FillCircle(g, c0, cx, cy, size / 2);

        string letter = name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "?";
        Font f = F(10f, "semibold");
        Label(g, letter, f, InkOn(c0), cx, cy - P(6.5f), size, StringAlignment.Center);
    }

    static void ChevronPoints(PointF[] pts, float r)
    {
        pts[0] = new PointF(-r, -r * 0.45f);
        pts[1] = new PointF(0, r * 0.5f);
        pts[2] = new PointF(r, -r * 0.45f);
    }

    void Chevron(Graphics g, Color c, float cx, float cy, float r, float angle)
    {
        var saved = g.Save();
        g.TranslateTransform(cx, cy);
        g.RotateTransform(angle);
        var pts = new PointF[3];
        ChevronPoints(pts, r);
        using (var pen = new Pen(c, Math.Max(1f, P(1.3f))))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            g.DrawLines(pen, pts);
        }
        g.Restore(saved);
    }

    // What the gallery preview shows: a believable year with the bar closed, which is how the
    // card sits on the desktop most of the time.
    static Data Sample()
    {
        var d = new Data { Login = "you", Year = DateTime.Today.Year, Weeks = Show };
        d.Levels = new int[Show * 7];
        var rnd = new Random(11);
        int sofar = (int)DateTime.Today.DayOfWeek;      // the last column stops at today
        for (int w = 0; w < Show; w++)
            for (int day = 0; day < 7; day++)
            {
                if (w == Show - 1 && day > sofar) { d.Levels[w * 7 + day] = -1; continue; }
                int lvl = rnd.Next(10) < 4 ? 0 : rnd.Next(1, 5);
                if (day >= 5 && rnd.Next(3) > 0) lvl = 0;
                d.Levels[w * 7 + day] = lvl;
                d.Total += lvl * 3;
            }
        d.Total = d.Total * 53 / Show;                  // the headline still counts the whole year
        d.Repos.Add("deskwidgets"); d.Owners.Add("you"); d.Counts.Add(412);
        d.Repos.Add("widget-gallery"); d.Owners.Add("you"); d.Counts.Add(124);
        d.Repos.Add("dotfiles"); d.Owners.Add("you"); d.Counts.Add(69);
        return d;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            refresh.Dispose();
            if (avatar != null) { avatar.Dispose(); avatar = null; }
        }
        base.Dispose(disposing);
    }
}
