using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;
using DeskWidgets;
using DeskWidgets.Widgets;

// The weather written as one sentence that fills the card: the facts in white, the words that
// join them in grey. "24 now in New York feels 18, rain next 2 hrs."
//
// Forecast: MET Norway (api.met.no Locationforecast, CC BY 4.0), free and without an account.
// Only the place's coordinates are sent, rounded to four decimals as MET asks. The city name is
// looked up once with Open-Meteo's geocoder. Refreshes every 30 minutes; the last forecast is
// cached so the card is filled in at startup and when the PC is offline.
[DeskWidget(Name = "Weather Sentence", Description = "The weather as one plain sentence, in type that fills the card")]
public sealed class WeatherSentence : CardWidget
{
    // ---------- model ----------
    sealed class Hour
    {
        public DateTime Utc;      // the hour this entry describes, from its start
        public string Code;       // symbol_code for that hour, or null past the hourly part
    }

    sealed class Forecast
    {
        public double Temp = double.NaN;      // Celsius, as MET sends it
        public double Feels = double.NaN;     // apparent temperature, worked out below
        public string Code = "";              // conditions now
        public List<Hour> Hours = new List<Hour>();
    }

    // A piece of the sentence: a word, optionally with a weather glyph in front of it.
    sealed class Word
    {
        public string Text;
        public bool Strong;   // white (a fact) rather than grey (a joining word)
        public string Icon;   // null, or the glyph drawn before Text
        public bool Break;    // starts a clause, so it starts a line
        public Word(string text, bool strong) { Text = text; Strong = strong; }
        public Word(string text, bool strong, string icon) { Text = text; Strong = strong; Icon = icon; Break = true; }
        public Word Starts() { Break = true; return this; }
    }

    static readonly Color DarkBg = Rgb(0x1C1C1E), LightBg = Color.White;
    static readonly Color DarkInk = Color.White, LightInk = Rgb(0x1D1D1F);
    static readonly Color DarkSoft = Rgb(0x98989F), LightSoft = Rgb(0x6E6E73);

    Forecast data;
    string status;
    bool busy, shortLived;   // shortLived: the sentence counts in minutes, so redraw every minute
    readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer { Interval = 30 * 60 * 1000 };

    public WeatherSentence(Section settings) : base(settings, CardSize.Small)
    {
        refresh.Tick += delegate { Fetch(); };
        LoadCache();
    }

    // Two faces beyond the usual three: the sentence alone on the wallpaper, with no card behind
    // it, in white or in black.
    bool NoCard { get { return Face == "white" || Face == "black"; } }
    bool WhiteInk { get { return Face == "white"; } }

    protected override string[][] AppearanceChoices
    {
        get
        {
            return new[]
            {
                new[] { "dark", "Dark" },
                new[] { "light", "Light" },
                new[] { "vibrant", "Vibrant" },
                new[] { "white", "White Text" },
                new[] { "black", "Black Text" }
            };
        }
    }

    string Place { get { return Settings.GetText("place", ""); } }
    bool HasPlace { get { return Settings.Get("lat", "").Length > 0; } }
    bool Fahrenheit { get { return Settings.Get("units", "c") == "f"; } }

    protected override Color CardBackground(Palette pal)
    {
        // No card: almost nothing, rather than nothing at all. A layered window ignores clicks on
        // fully transparent pixels, and one alpha step keeps the whole card draggable while
        // staying invisible over any wallpaper.
        if (NoCard) return Color.FromArgb(1, 0, 0, 0);
        if (IsVibrant) return pal.Bg;
        return IsDark ? DarkBg : LightBg;
    }

    protected override void OnStart()
    {
        refresh.Start();
        Fetch();
    }

    // Redraw on the minute while a countdown is showing, otherwise on the hour so the sentence
    // moves on by itself even with no network.
    protected override int NextFrameDelay()
    {
        if (!IsHandleCreated) return -1;
        DateTime now = DateTime.Now;
        DateTime next = shortLived
            ? now.Date.AddHours(now.Hour).AddMinutes(now.Minute + 1)
            : now.Date.AddHours(now.Hour + 1);
        return (int)(next - now).TotalMilliseconds + 500;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) refresh.Dispose();
        base.Dispose(disposing);
    }

    // ---------- data ----------
    void LoadCache()
    {
        string file = CacheFile("weather-sentence");
        if (file == null || !File.Exists(file)) return;
        try { data = Parse(File.ReadAllText(file)); }
        catch (Exception) { data = null; }
    }

    void Fetch()
    {
        if (busy || !HasPlace) { Render(); return; }
        busy = true;
        double lat, lon;
        double.TryParse(Settings.Get("lat", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out lat);
        double.TryParse(Settings.Get("lon", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out lon);
        string url = string.Format(CultureInfo.InvariantCulture,
            "https://api.met.no/weatherapi/locationforecast/2.0/complete?lat={0:0.####}&lon={1:0.####}", lat, lon);
        string file = CacheFile("weather-sentence");
        Background(() => Http.Get(url), (json, error) =>
        {
            busy = false;
            if (error != null) status = data == null ? "offline" : null;
            else
            {
                try
                {
                    data = Parse(json);
                    status = null;
                    if (file != null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(file));
                        File.WriteAllText(file, json);
                    }
                }
                catch (Exception) { if (data == null) status = "no forecast"; }
            }
            Render();
        });
    }

    static Forecast Parse(string json)
    {
        var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
        var series = (object[])((Dictionary<string, object>)root["properties"])["timeseries"];
        var f = new Forecast();
        DateTime nowUtc = DateTime.UtcNow;
        bool haveCurrent = false;
        foreach (object item in series)
        {
            var entry = (Dictionary<string, object>)item;
            DateTime utc = DateTime.ParseExact((string)entry["time"], "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            var d = (Dictionary<string, object>)entry["data"];
            var details = (Dictionary<string, object>)((Dictionary<string, object>)d["instant"])["details"];
            double temp = Number(details, "air_temperature");
            string code = Block(d, "next_1_hours");
            string wider = code ?? Block(d, "next_6_hours") ?? Block(d, "next_12_hours");

            // Now: the latest entry that has already started, so a cached forecast keeps up with the clock.
            if (!haveCurrent || utc <= nowUtc)
            {
                f.Temp = temp;
                f.Feels = Apparent(temp, Number(details, "wind_speed"), Number(details, "relative_humidity"));
                if (wider != null) f.Code = wider;
                haveCurrent = true;
            }

            // The look-ahead only needs the next day; past the hourly part MET steps in six hours,
            // which still answers "is anything coming" well enough.
            if (utc >= nowUtc.AddHours(-1) && utc <= nowUtc.AddHours(26))
                f.Hours.Add(new Hour { Utc = utc, Code = wider });
        }
        if (!haveCurrent) throw new FormatException("empty forecast");
        return f;
    }

    static double Number(Dictionary<string, object> d, string key)
    {
        object v;
        return d.TryGetValue(key, out v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : double.NaN;
    }

    // The symbol_code of one of an entry's look-ahead blocks, or null.
    static string Block(Dictionary<string, object> data, string block)
    {
        object o;
        if (!data.TryGetValue(block, out o) || !(o is Dictionary<string, object>)) return null;
        object summary;
        if (!((Dictionary<string, object>)o).TryGetValue("summary", out summary)) return null;
        object code;
        return ((Dictionary<string, object>)summary).TryGetValue("symbol_code", out code) ? code as string : null;
    }

    // What the air feels like. Below 10 C with a breeze that's wind chill; otherwise it's the
    // Australian apparent temperature, which accounts for humidity and wind. Both in Celsius.
    static double Apparent(double t, double wind, double humidity)
    {
        if (double.IsNaN(t)) return double.NaN;
        if (double.IsNaN(wind)) wind = 0;
        if (t <= 10 && wind >= 1.34)
        {
            double kmh = Math.Pow(wind * 3.6, 0.16);
            return 13.12 + 0.6215 * t - 11.37 * kmh + 0.3965 * t * kmh;
        }
        if (double.IsNaN(humidity)) return t;
        double vapour = humidity / 100.0 * 6.105 * Math.Exp(17.27 * t / (237.7 + t));
        return t + 0.33 * vapour - 0.70 * wind - 4.00;
    }

    // ---------- reading a symbol code ----------
    // MET's codes are like "lightrainshowersandthunder_day". Strip the variant, then look for the
    // parts. Every code MET publishes falls into one of these.
    static string Bare(string code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        int u = code.IndexOf('_');
        return u >= 0 ? code.Substring(0, u) : code;
    }

    static bool IsWet(string code)
    {
        string c = Bare(code);
        return c.Contains("rain") || c.Contains("snow") || c.Contains("sleet") || c.Contains("thunder");
    }

    static bool IsNight(string code)
    {
        return !string.IsNullOrEmpty(code) && code.EndsWith("_night", StringComparison.Ordinal);
    }

    // The one word for what is falling.
    static string WetWord(string code)
    {
        string c = Bare(code);
        bool light = c.StartsWith("light", StringComparison.Ordinal);
        bool heavy = c.StartsWith("heavy", StringComparison.Ordinal);
        if (c.Contains("thunder")) return "storms";
        if (c.Contains("snow")) return light ? "light snow" : heavy ? "heavy snow" : "snow";
        if (c.Contains("sleet")) return "sleet";
        if (c.Contains("rain")) return light ? "drizzle" : heavy ? "downpour" : "rain";
        return "rain";
    }

    // The one word for a dry sky.
    static string DryWord(string code)
    {
        string c = Bare(code);
        if (c == "fog") return "fog";
        if (c == "cloudy") return "overcast";
        if (c == "partlycloudy") return "part sun";
        if (c == "fair") return IsNight(code) ? "clear" : "sun";
        return "clear";
    }

    // The glyph drawn in front of the condition word.
    static string Glyph(string code)
    {
        string c = Bare(code);
        if (c.Contains("thunder")) return "storm";
        if (c.Contains("snow")) return "snow";
        if (c.Contains("sleet")) return "sleet";
        if (c.Contains("rain")) return "rain";
        if (c == "fog") return "fog";
        if (c == "cloudy") return "cloud";
        if (c == "partlycloudy") return IsNight(code) ? "partlynight" : "partly";
        return IsNight(code) ? "moon" : "sun";
    }

    // ---------- the sentence ----------
    string Deg(double celsius)
    {
        if (double.IsNaN(celsius)) return "--";
        double v = Fahrenheit ? celsius * 9 / 5 + 32 : celsius;
        return Math.Round(v).ToString("0", CultureInfo.InvariantCulture) + "°";
    }

    // "40 min", "1 hr", "6 hrs" — and true in minutes, so the card knows to tick.
    static string Span(TimeSpan t, out bool minutes)
    {
        minutes = t.TotalMinutes < 50;
        if (minutes)
        {
            int m = Math.Max(5, (int)Math.Round(t.TotalMinutes / 5.0) * 5);
            return m + " min";
        }
        int h = (int)Math.Round(t.TotalHours);
        return h + (h == 1 ? " hr" : " hrs");
    }

    List<Word> Sentence(Forecast f, bool live)
    {
        var w = new List<Word>();
        shortLived = false;

        if (live && !HasPlace)
        {
            w.Add(new Word("click", true));
            w.Add(new Word("to pick", false));
            w.Add(new Word("a place", true));
            return w;
        }
        if (f == null)
        {
            string note = status ?? "loading";
            w.Add(new Word(note, true));
            w.Add(new Word("the weather", false));
            if (live && Place.Length > 0) { w.Add(new Word("for", false)); w.Add(new Word(Place, true)); }
            return w;
        }

        string place = live ? Place : "New York";
        w.Add(new Word(Deg(f.Temp), true));
        w.Add(new Word("now", false));
        if (place.Length > 0)
        {
            w.Add(new Word("in", false).Starts());
            foreach (string part in place.Split(' ')) if (part.Length > 0) w.Add(new Word(part, true));
        }

        // Two degrees apart is the point where "feels like" is worth the line.
        if (!double.IsNaN(f.Feels) && Math.Abs(f.Feels - f.Temp) >= 2 && !IsWet(f.Code))
        {
            w.Add(new Word("feels", false).Starts());
            w.Add(new Word(Deg(f.Feels), true));
        }

        DateTime now = DateTime.UtcNow;
        bool wetNow = IsWet(f.Code);
        bool minutes;
        if (wetNow)
        {
            // Falling now: say when it lets up, or that it is in for the day.
            DateTime? dry = FirstHour(f, now, false);
            Phrase(w, WetWord(f.Code), Glyph(f.Code));
            if (dry.HasValue)
            {
                w.Add(new Word("ends in", false));
                w.Add(new Word(Span(dry.Value - now, out minutes), false));
                shortLived = minutes;
            }
            else w.Add(new Word("all day", false));
        }
        else
        {
            DateTime? wet = FirstHour(f, now, true);
            if (wet.HasValue)
            {
                string code = CodeAt(f, wet.Value);
                Phrase(w, WetWord(code), Glyph(code));
                TimeSpan until = wet.Value - now;
                if (until.TotalMinutes <= 10) w.Add(new Word("any minute", false));
                else
                {
                    w.Add(new Word("next", false));
                    w.Add(new Word(Span(until, out minutes), false));
                    shortLived = minutes;
                }
            }
            else
            {
                Phrase(w, DryWord(f.Code), Glyph(f.Code));
                w.Add(new Word("all day", false));
            }
        }
        return w;
    }

    // The condition, as its own clause: the glyph goes on the first word, so "heavy snow" can
    // still break across two lines on a narrow card.
    static void Phrase(List<Word> w, string words, string glyph)
    {
        string[] parts = words.Split(' ');
        for (int i = 0; i < parts.Length; i++)
            w.Add(i == 0 ? new Word(parts[0], true, glyph) : new Word(parts[i], true));
    }

    // The start of the first hour from now whose conditions are wet (or dry), within the
    // look-ahead; null if it never changes.
    static DateTime? FirstHour(Forecast f, DateTime now, bool wanted)
    {
        foreach (Hour h in f.Hours)
        {
            if (h.Code == null || h.Utc.AddHours(1) <= now) continue;
            if (IsWet(h.Code) == wanted) return h.Utc > now ? h.Utc : now;
        }
        return null;
    }

    static string CodeAt(Forecast f, DateTime utc)
    {
        foreach (Hour h in f.Hours) if (h.Code != null && h.Utc >= utc.AddMinutes(-1)) return h.Code;
        return f.Code;
    }

    // ---------- interaction ----------
    protected override void OnWidgetClick(Point p)
    {
        if (!HasPlace) SetPlace();
    }

    protected override void BuildWidgetMenu(PopupMenu menu)
    {
        menu.Add(HasPlace ? "Change Location…" : "Set Location…", SetPlace);
        menu.Add("Refresh Now", Fetch);
        var units = menu.AddSubmenu("Units");
        units.AddChoice("Celsius (°C)", !Fahrenheit, delegate { Settings.Set("units", "c"); Changed(); });
        units.AddChoice("Fahrenheit (°F)", Fahrenheit, delegate { Settings.Set("units", "f"); Changed(); });
    }

    void SetPlace()
    {
        var values = InputDialog.Ask("Weather location",
            "Type a city. Its name is looked up once with Open-Meteo; after that only its coordinates are sent to get the forecast.",
            new[] { new InputDialog.Field { Label = "City", Value = Place } }, "Find");
        if (values == null || values[0].Trim().Length == 0) return;
        string query = values[0].Trim();
        status = "looking up";
        Render();
        Background(() => Http.Get("https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&format=json&name=" + Uri.EscapeDataString(query)),
            (json, error) =>
            {
                if (error != null) { status = "offline"; Render(); return; }
                try
                {
                    var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
                    object[] results = root.ContainsKey("results") ? root["results"] as object[] : null;
                    if (results == null || results.Length == 0) { status = "can't find " + query; Render(); return; }
                    var r = (Dictionary<string, object>)results[0];
                    Settings.SetText("place", (string)r["name"]);
                    Settings.Set("lat", Convert.ToDouble(r["latitude"], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    Settings.Set("lon", Convert.ToDouble(r["longitude"], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                }
                catch (Exception) { status = "can't find " + query; Render(); return; }
                data = null;
                status = null;
                Fetch();
            });
    }

    // ---------- drawing ----------
    protected override void DrawContent(Graphics g, Palette pal)
    {
        bool plain = NoCard, white = WhiteInk;
        Color ink = plain ? (white ? Color.White : Color.Black)
            : IsVibrant ? pal.Fg : IsDark ? DarkInk : LightInk;
        Color soft = plain ? Color.FromArgb(180, ink)
            : IsVibrant ? pal.Fg2 : IsDark ? DarkSoft : LightSoft;
        bool live = IsHandleCreated;
        List<Word> words = Sentence(data ?? (live ? null : Sample()), live);

        // Margin and type both follow the card rather than the screen, so a card dragged bigger
        // holds a bigger sentence instead of more empty space. At the stock 170 pt size this is
        // Apple's 16 pt margin and type that tops out around 30 pt.
        float margin = Math.Max(P(10), Math.Min(W, H) * 0.094f);
        float maxW = W - margin * 2, maxH = H - margin * 2;

        // The sentence is set as large as it can be and still fit: a short one fills the card in
        // three big lines, a long one settles into five smaller ones. The ceiling is whatever two
        // lines of that size would need, which is as large as any sentence can usefully be.
        float cap = (float)Math.Floor(Math.Max(14, Math.Min(96, maxH / Zoom / 2.34)));
        Font font = null;
        List<List<Word>> lines = null;
        float lineH = 0;
        for (float pt = cap; pt >= 11; pt -= 1)
        {
            Font f = F(pt, "semibold");
            float h = P(pt * 1.17f);
            List<List<Word>> wrapped = Lines(g, words, f, P(pt), maxW, false);
            if (wrapped == null) continue;                 // a single word is too wide at this size
            if (wrapped.Count * h <= maxH) { font = f; lines = wrapped; lineH = h; break; }
        }
        if (lines == null)
        {
            font = F(11, "semibold");
            lineH = P(11 * 1.17f);
            lines = Lines(g, words, font, P(11), maxW, true);
        }

        float em = font.Size;
        float top = (H - lines.Count * lineH) / 2;

        // White ink sits straight on the wallpaper, so it carries a soft dark shadow: that is what
        // keeps it readable on a pale photo. Black ink gets none — a light halo behind black type
        // reads as a printing fault, and black is the face you pick for a light wallpaper anyway.
        if (plain && white)
        {
            float off = Math.Max(1f, em * 0.055f);
            Color shade = Color.FromArgb(90, 0, 0, 0);
            Paint(g, lines, font, em, shade, shade, margin + off, top + off, lineH, maxW);
        }
        Paint(g, lines, font, em, ink, soft, margin, top, lineH, maxW);
    }

    void Paint(Graphics g, List<List<Word>> lines, Font font, float em, Color ink, Color soft,
        float left, float top, float lineH, float maxW)
    {
        float y = top;
        foreach (List<Word> line in lines)
        {
            float x = left;
            foreach (Word word in line)
            {
                if (word.Icon != null)
                {
                    DrawGlyph(g, word.Icon, word.Strong ? ink : soft, x, y + lineH / 2, em);
                    x += em * 1.3f;
                }
                if (!string.IsNullOrEmpty(word.Text))
                {
                    Label(g, word.Text, font, word.Strong ? ink : soft, x, y, maxW, StringAlignment.Near);
                    x += TextWidth(g, word.Text, font);
                }
                x += SpaceWidth(g, font);
            }
            y += lineH;
        }
    }

    // Greedy wrap, breaking at the start of each clause. Null when one word alone is wider than
    // the card at this size, unless force, which puts it on a line of its own and lets the text
    // be cut with an ellipsis.
    List<List<Word>> Lines(Graphics g, List<Word> words, Font f, float em, float maxWidth, bool force)
    {
        var lines = new List<List<Word>>();
        var line = new List<Word>();
        float width = 0, space = SpaceWidth(g, f);
        foreach (Word w in words)
        {
            float ww = WordWidth(g, w, f, em);
            if (ww > maxWidth && !force) return null;
            if (line.Count > 0 && (w.Break || width + space + ww > maxWidth))
            {
                lines.Add(line);
                line = new List<Word>();
                width = 0;
            }
            if (line.Count > 0) width += space;
            line.Add(w);
            width += ww;
        }
        if (line.Count > 0) lines.Add(line);
        return lines;
    }

    float WordWidth(Graphics g, Word w, Font f, float em)
    {
        float x = w.Icon != null ? em * 1.3f : 0;
        if (!string.IsNullOrEmpty(w.Text)) x += TextWidth(g, w.Text, f);
        return x;
    }

    // GenericTypographic measures a trailing space as nothing, so take it from between two letters.
    float SpaceWidth(Graphics g, Font f)
    {
        return TextWidth(g, "n n", f) - TextWidth(g, "nn", f);
    }

    // ---------- glyphs ----------
    // Line-art in the SF Symbols manner, drawn to fit a box one em wide centred on (x + em/2, cy).
    void DrawGlyph(Graphics g, string icon, Color c, float x, float cy, float em)
    {
        SmoothingMode old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float stroke = Math.Max(1f, em * 0.075f);
        using (var pen = new Pen(c, stroke))
        using (var brush = new SolidBrush(c))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            pen.LineJoin = LineJoin.Round;
            float cx = x + em / 2;
            switch (icon)
            {
                case "sun":
                    Sun(g, pen, cx, cy, em);
                    break;
                case "moon":
                    Moon(g, brush, cx, cy, em);
                    break;
                case "partly":
                case "partlynight":
                    if (icon == "partly") Sun(g, pen, cx + em * 0.17f, cy - em * 0.17f, em * 0.62f);
                    else Moon(g, brush, cx + em * 0.19f, cy - em * 0.19f, em * 0.6f);
                    Cloud(g, pen, cx - em * 0.06f, cy + em * 0.12f, em * 0.92f);
                    break;
                case "cloud":
                    Cloud(g, pen, cx, cy, em * 1.12f);
                    break;
                case "fog":
                    Cloud(g, pen, cx, cy - em * 0.14f, em * 1.0f);
                    for (int i = 0; i < 2; i++)
                    {
                        float fy = cy + em * (0.3f + i * 0.17f);
                        g.DrawLine(pen, cx - em * 0.3f, fy, cx + em * 0.3f, fy);
                    }
                    break;
                case "rain":
                case "snow":
                case "sleet":
                case "storm":
                    Cloud(g, pen, cx, cy - em * 0.17f, em * 1.1f);
                    if (icon == "storm")
                    {
                        using (var bolt = new GraphicsPath())
                        {
                            float by = cy + em * 0.17f;
                            bolt.AddLines(new[]
                            {
                                new PointF(cx + em * 0.07f, by),
                                new PointF(cx - em * 0.11f, by + em * 0.19f),
                                new PointF(cx + em * 0.02f, by + em * 0.19f),
                                new PointF(cx - em * 0.07f, by + em * 0.4f)
                            });
                            g.DrawPath(pen, bolt);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            float dx = cx + em * (i - 1) * 0.26f;
                            float dy = cy + em * 0.21f;
                            bool flake = icon == "snow" || (icon == "sleet" && i == 1);
                            if (flake)
                            {
                                float r = em * 0.075f;
                                g.FillEllipse(brush, dx - r, dy + em * 0.07f - r, r * 2, r * 2);
                            }
                            else g.DrawLine(pen, dx + em * 0.06f, dy, dx - em * 0.04f, dy + em * 0.24f);
                        }
                    }
                    break;
            }
        }
        g.SmoothingMode = old;
    }

    static void Sun(Graphics g, Pen pen, float cx, float cy, float em)
    {
        float r = em * 0.21f;
        g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
        for (int i = 0; i < 8; i++)
        {
            double a = Math.PI / 4 * i;
            float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
            g.DrawLine(pen, cx + c * r * 1.55f, cy + s * r * 1.55f, cx + c * r * 2.1f, cy + s * r * 2.1f);
        }
    }

    static void Moon(Graphics g, Brush brush, float cx, float cy, float em)
    {
        float r = em * 0.34f;
        using (var moon = new GraphicsPath())
        {
            moon.AddEllipse(cx - r, cy - r, r * 2, r * 2);
            using (var bite = new GraphicsPath())
            {
                bite.AddEllipse(cx - r * 0.35f, cy - r * 1.5f, r * 2, r * 2);
                using (var region = new Region(moon))
                {
                    region.Exclude(bite);
                    g.FillRegion(brush, region);
                }
            }
        }
    }

    // A cloud one em wide, centred on (cx, cy): two bumps on a flat base, in one stroke.
    static void Cloud(Graphics g, Pen pen, float cx, float cy, float em)
    {
        float w = em * 0.86f, h = em * 0.52f;
        float left = cx - w / 2, top = cy - h / 2;
        using (var path = new GraphicsPath())
        {
            path.AddArc(left, top + h * 0.34f, h * 0.66f, h * 0.66f, 90, 180);
            path.AddArc(left + w * 0.14f, top, h * 0.95f, h * 0.95f, 170, 160);
            path.AddArc(left + w * 0.46f, top + h * 0.1f, h * 0.82f, h * 0.82f, 220, 150);
            path.AddArc(left + w - h * 0.66f, top + h * 0.34f, h * 0.66f, h * 0.66f, 270, 180);
            path.CloseFigure();
            g.DrawPath(pen, path);
        }
    }

    // What the gallery preview shows: a real sentence, with no network.
    static Forecast Sample()
    {
        var f = new Forecast { Temp = 24, Feels = 18, Code = "cloudy_day" };
        DateTime now = DateTime.UtcNow;
        for (int i = 0; i < 12; i++)
            f.Hours.Add(new Hour { Utc = now.AddHours(i), Code = i >= 2 ? "rain" : "cloudy_day" });
        return f;
    }
}
