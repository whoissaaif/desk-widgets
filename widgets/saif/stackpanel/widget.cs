using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;
using DeskWidgets;
using DeskWidgets.Widgets;

// Four tiles in one card: the weather where you care about, that place's time on a dial, its
// sunset, and one number you choose. One place drives all four, so the card reads as one thought.
//
// Forecast: MET Norway (api.met.no Locationforecast, CC BY 4.0), free and without an account.
// Only the coordinates are sent, rounded to four decimals as MET asks; the city name is looked up
// once with Open-Meteo's geocoder. Sunset is worked out on the PC from the date and those
// coordinates, so it costs nothing and works offline.
[DeskWidget(Name = "Stack Panel", Description = "Weather, the time there, sunset and one more number, in one card")]
public sealed class StackPanelCard : CardWidget
{
    const double Rad = Math.PI / 180;

    sealed class Weather
    {
        public double Temp = double.NaN;
        public string Code = "";
    }

    // One set of colours per appearance. The panel is the card itself; the tiles sit on it.
    sealed class Look
    {
        public Color Panel, Tile, Ink, Soft, Sky, SkyInk, Accent, Hands, Bottom, BottomInk;
    }

    static readonly Look DarkLook = new Look
    {
        Panel = Rgb(0x1C1C1E), Tile = Rgb(0x2C2C2E), Ink = Color.White, Soft = Rgb(0x98989F),
        Sky = Rgb(0xB8DCE2), SkyInk = Rgb(0x14262B), Accent = Rgb(0xFF9F0A), Hands = Rgb(0x30D158),
        Bottom = Rgb(0x2C2C2E), BottomInk = Rgb(0xE5E5EA)
    };

    static readonly Look LightLook = new Look
    {
        Panel = Color.White, Tile = Rgb(0xF2F2F7), Ink = Rgb(0x1D1D1F), Soft = Rgb(0x6E6E73),
        Sky = Rgb(0xB8DCE2), SkyInk = Rgb(0x14262B), Accent = Rgb(0xC93400), Hands = Rgb(0x248A3D),
        Bottom = Rgb(0xF2F2F7), BottomInk = Rgb(0x3A3A3C)
    };

    // Colour: one tile, one hue. Every hue carries near-black text, which is the only way the
    // small type passes contrast on red and on a bright blue.
    static readonly Look ColourLook = new Look
    {
        Panel = Rgb(0x1C1C1E), Tile = Rgb(0x2C2C2E), Ink = Color.White, Soft = Rgb(0x98989F),
        Sky = Rgb(0x5CB0F5), SkyInk = Rgb(0x0B1B2B), Accent = Rgb(0xFF9F0A), Hands = Rgb(0x30D158),
        Bottom = Rgb(0xFF3B30), BottomInk = Rgb(0x1D1D1F)
    };

    Weather data;
    string status;
    bool busy;
    readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer { Interval = 30 * 60 * 1000 };

    public StackPanelCard(Section settings) : base(settings, true)
    {
        refresh.Tick += delegate { Fetch(); };
        LoadCache();
    }

    string Place { get { return Settings.GetText("place", ""); } }
    bool HasPlace { get { return Settings.Get("lat", "").Length > 0; } }
    bool Fahrenheit { get { return Settings.Get("units", "c") == "f"; } }
    string Bottom { get { return Settings.Get("bottom", "date"); } }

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

    protected override void OnStart()
    {
        refresh.Start();
        Fetch();
    }

    // The dial's minute hand and the clock in the bottom tile both move; a minute is enough.
    protected override int NextFrameDelay()
    {
        if (!IsHandleCreated) return -1;
        DateTime now = DateTime.Now;
        return (int)(now.Date.AddHours(now.Hour).AddMinutes(now.Minute + 1) - now).TotalMilliseconds + 500;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) refresh.Dispose();
        base.Dispose(disposing);
    }

    // ---------- the place ----------
    double Coord(string key)
    {
        double v;
        double.TryParse(Settings.Get(key, ""), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        return v;
    }

    // MET sends UTC. The PC's own offset is used when the place is roughly where the PC is;
    // otherwise it is estimated from the longitude, which is right to the hour nearly everywhere.
    double OffsetHours()
    {
        double pc = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalHours;
        if (!HasPlace) return pc;
        double lon = Coord("lon");
        return Math.Abs(pc - lon / 15) <= 1.5 ? pc : Math.Round(lon / 15);
    }

    DateTime PlaceNow() { return DateTime.UtcNow.AddHours(OffsetHours()); }

    // "New York City" to NYC, "Bogotá" to BOG: initials where there are words to take them from.
    static string Code(string place)
    {
        if (string.IsNullOrEmpty(place)) return "";
        string[] words = place.Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2)
        {
            string s = "";
            foreach (string w in words) { if (s.Length < 3) s += char.ToUpperInvariant(w[0]); }
            return s;
        }
        string one = words.Length > 0 ? words[0] : place;
        return one.Substring(0, Math.Min(3, one.Length)).ToUpperInvariant();
    }

    // ---------- the sun ----------
    // NOAA's low-precision sunrise equation, in UTC. False where the sun does not set that day.
    static bool SunTimes(DateTime dayUtc, double lat, double lonEast, out DateTime rise, out DateTime set)
    {
        rise = set = DateTime.MinValue;
        double jd = dayUtc.ToOADate() + 2415018.5;
        double n = Math.Round(jd - 2451545.0 + 0.0008);
        double js = n + -lonEast / 360;
        double mean = (357.5291 + 0.98560028 * js) % 360;
        double centre = 1.9148 * Math.Sin(mean * Rad) + 0.02 * Math.Sin(2 * mean * Rad) + 0.0003 * Math.Sin(3 * mean * Rad);
        double lambda = (mean + centre + 180 + 102.9372) % 360;
        double transit = 2451545.0 + js + 0.0053 * Math.Sin(mean * Rad) - 0.0069 * Math.Sin(2 * lambda * Rad);
        double sinDec = Math.Sin(lambda * Rad) * Math.Sin(23.44 * Rad);
        double cosDec = Math.Cos(Math.Asin(sinDec));
        double cosHour = (Math.Sin(-0.833 * Rad) - Math.Sin(lat * Rad) * sinDec) / (Math.Cos(lat * Rad) * cosDec);
        if (cosHour > 1 || cosHour < -1) return false;
        double hour = Math.Acos(cosHour) / Rad;
        rise = FromJulian(transit - hour / 360);
        set = FromJulian(transit + hour / 360);
        return true;
    }

    static DateTime FromJulian(double jd)
    {
        return DateTime.SpecifyKind(DateTime.FromOADate(jd - 2415018.5), DateTimeKind.Utc);
    }

    // Today's sunset in the place's own clock, or null where the sun does not set.
    string SunsetText()
    {
        if (!HasPlace) return "--:--";
        double lat = Coord("lat"), lon = Coord("lon"), off = OffsetHours();
        DateTime rise, set;
        DateTime day = DateTime.UtcNow.AddHours(off).Date.AddHours(-off);
        if (!SunTimes(day, lat, lon, out rise, out set))
            return lat > 0 == (DateTime.UtcNow.Month >= 4 && DateTime.UtcNow.Month <= 9) ? "None" : "All day";
        return set.AddHours(off).ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    // ---------- weather ----------
    void LoadCache()
    {
        string file = CacheFile("stack-panel");
        if (file == null || !File.Exists(file)) return;
        try { data = Parse(File.ReadAllText(file)); }
        catch (Exception) { data = null; }
    }

    void Fetch()
    {
        if (busy || !HasPlace) { Render(); return; }
        busy = true;
        string url = string.Format(CultureInfo.InvariantCulture,
            "https://api.met.no/weatherapi/locationforecast/2.0/compact?lat={0:0.####}&lon={1:0.####}",
            Coord("lat"), Coord("lon"));
        string file = CacheFile("stack-panel");
        Background(() => Http.Get(url), (json, error) =>
        {
            busy = false;
            if (error != null) { if (data == null) status = "Offline"; }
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
                catch (Exception) { if (data == null) status = "No forecast"; }
            }
            Render();
        });
    }

    static Weather Parse(string json)
    {
        var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
        var series = (object[])((Dictionary<string, object>)root["properties"])["timeseries"];
        var w = new Weather();
        DateTime nowUtc = DateTime.UtcNow;
        bool have = false;
        foreach (object item in series)
        {
            var entry = (Dictionary<string, object>)item;
            DateTime utc = DateTime.ParseExact((string)entry["time"], "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            if (have && utc > nowUtc) break;
            var d = (Dictionary<string, object>)entry["data"];
            var details = (Dictionary<string, object>)((Dictionary<string, object>)d["instant"])["details"];
            object t;
            if (!details.TryGetValue("air_temperature", out t)) continue;
            w.Temp = Convert.ToDouble(t, CultureInfo.InvariantCulture);
            string code = Block(d, "next_1_hours") ?? Block(d, "next_6_hours") ?? Block(d, "next_12_hours");
            if (code != null) w.Code = code;
            have = true;
        }
        if (!have) throw new FormatException("empty forecast");
        return w;
    }

    static string Block(Dictionary<string, object> data, string block)
    {
        object o;
        if (!data.TryGetValue(block, out o) || !(o is Dictionary<string, object>)) return null;
        object summary;
        if (!((Dictionary<string, object>)o).TryGetValue("summary", out summary)) return null;
        object code;
        return ((Dictionary<string, object>)summary).TryGetValue("symbol_code", out code) ? code as string : null;
    }

    static string Bare(string code)
    {
        if (string.IsNullOrEmpty(code)) return "";
        int u = code.IndexOf('_');
        return u >= 0 ? code.Substring(0, u) : code;
    }

    static bool IsNight(string code)
    {
        return !string.IsNullOrEmpty(code) && code.EndsWith("_night", StringComparison.Ordinal);
    }

    // MET's own words for its codes, shortened to what fits a tile.
    static string Words(string code)
    {
        string c = Bare(code);
        bool light = c.StartsWith("light", StringComparison.Ordinal);
        bool heavy = c.StartsWith("heavy", StringComparison.Ordinal);
        if (c.Length == 0) return "";
        if (c.Contains("thunder")) return "Thunder";
        if (c.Contains("snow")) return light ? "Light snow" : heavy ? "Heavy snow" : "Snow";
        if (c.Contains("sleet")) return light ? "Light sleet" : heavy ? "Heavy sleet" : "Sleet";
        if (c.Contains("shower")) return light ? "Light showers" : heavy ? "Heavy showers" : "Showers";
        if (c.Contains("rain")) return light ? "Light rain" : heavy ? "Heavy rain" : "Rain";
        if (c == "fog") return "Fog";
        if (c == "cloudy") return "Overcast";
        if (c == "partlycloudy") return "Partly cloudy";
        if (c == "fair") return "Few clouds";
        return "Clear";
    }

    static string Glyph(string code)
    {
        string c = Bare(code);
        if (c.Contains("thunder")) return "storm";
        if (c.Contains("snow")) return "snow";
        if (c.Contains("sleet")) return "sleet";
        if (c.Contains("rain") || c.Contains("shower")) return "rain";
        if (c == "fog") return "fog";
        if (c == "cloudy") return "cloud";
        if (c == "partlycloudy") return IsNight(code) ? "partlynight" : "partly";
        if (c == "fair") return IsNight(code) ? "partlynight" : "partly";
        return IsNight(code) ? "moon" : "sun";
    }

    string Deg(double celsius)
    {
        if (double.IsNaN(celsius)) return "--";
        double v = Fahrenheit ? celsius * 9 / 5 + 32 : celsius;
        return Math.Round(v).ToString("0", CultureInfo.InvariantCulture) + "°";
    }

    // ---------- the number in the wide tile ----------
    void BottomContent(out string label, out string value)
    {
        switch (Bottom)
        {
            case "uptime":
                label = "UPTIME";
                TimeSpan up = TimeSpan.FromMilliseconds(IsHandleCreated ? (uint)Environment.TickCount : 15120000);
                value = ((int)up.TotalHours).ToString(CultureInfo.InvariantCulture) + ":" + up.Minutes.ToString("00", CultureInfo.InvariantCulture);
                break;
            case "battery":
                label = "BATTERY";
                float charge = IsHandleCreated ? System.Windows.Forms.SystemInformation.PowerStatus.BatteryLifePercent : 0.87f;
                value = charge > 1 ? "--" : Math.Round(charge * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
                break;
            default:
                label = "TODAY";
                DateTime d = IsHandleCreated ? PlaceNow() : new DateTime(2026, 12, 15, 10, 8, 0);
                value = d.ToString("ddd d", CultureInfo.CurrentCulture);
                break;
        }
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
        var bottom = menu.AddSubmenu("Wide Tile");
        string now = Bottom;
        bottom.AddChoice("Date", now == "date", delegate { Settings.Set("bottom", "date"); Changed(); });
        bottom.AddChoice("Uptime", now == "uptime", delegate { Settings.Set("bottom", "uptime"); Changed(); });
        bottom.AddChoice("Battery", now == "battery", delegate { Settings.Set("bottom", "battery"); Changed(); });
        var units = menu.AddSubmenu("Units");
        units.AddChoice("Celsius (°C)", !Fahrenheit, delegate { Settings.Set("units", "c"); Changed(); });
        units.AddChoice("Fahrenheit (°F)", Fahrenheit, delegate { Settings.Set("units", "f"); Changed(); });
    }

    void SetPlace()
    {
        var values = InputDialog.Ask("Stack Panel location",
            "Type a city. Its name is looked up once with Open-Meteo; after that only its coordinates are sent to get the forecast.",
            new[] { new InputDialog.Field { Label = "City", Value = Place } }, "Find");
        if (values == null || values[0].Trim().Length == 0) return;
        string query = values[0].Trim();
        status = "Looking up…";
        Render();
        Background(() => Http.Get("https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&format=json&name=" + Uri.EscapeDataString(query)),
            (json, error) =>
            {
                if (error != null) { status = "Offline"; Render(); return; }
                try
                {
                    var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
                    object[] results = root.ContainsKey("results") ? root["results"] as object[] : null;
                    if (results == null || results.Length == 0) { status = "Couldn't find " + query; Render(); return; }
                    var r = (Dictionary<string, object>)results[0];
                    Settings.SetText("place", (string)r["name"]);
                    Settings.Set("lat", Convert.ToDouble(r["latitude"], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                    Settings.Set("lon", Convert.ToDouble(r["longitude"], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
                }
                catch (Exception) { status = "Couldn't find " + query; Render(); return; }
                data = null;
                status = null;
                Fetch();
            });
    }

    // ---------- drawing ----------
    // Laid out on the 364 x 170 pt card: 12 pt margins, a 184 x 146 weather tile, a 70 pt dial and
    // a 70 pt sunset tile above a 148 x 66 wide tile.
    RectangleF R(float x, float y, float w, float h) { return new RectangleF(P(x), P(y), P(w), P(h)); }

    // The panel is laid out on that card whatever size the window is. When it has been dragged to
    // another size the drawing is scaled to fit and centred, so a bigger card holds bigger tiles
    // rather than more empty space. At the stock size the scale is exactly 1.
    const float DesignW = 364, DesignH = 170;
    float Fit { get { return Math.Min(W / P(DesignW), H / P(DesignH)); } }
    PointF Origin
    {
        get { float f = Fit; return new PointF((W - P(DesignW) * f) / 2, (H - P(DesignH) * f) / 2); }
    }

    protected override void DrawContent(Graphics g, Palette pal)
    {
        PointF origin = Origin;
        float fit = Fit;
        GraphicsState fitted = g.Save();
        g.TranslateTransform(origin.X, origin.Y);
        g.ScaleTransform(fit, fit);

        Look s = Style;
        Color tile = IsVibrant ? Color.FromArgb(38, 255, 255, 255) : s.Tile;
        Color ink = IsVibrant ? pal.Fg : s.Ink;
        Color soft = IsVibrant ? pal.Fg2 : s.Soft;
        bool live = IsHandleCreated;
        Weather w = data ?? (live ? null : new Weather { Temp = 16, Code = "cloudy_day" });
        string place = live ? Place : "Bogotá";

        DrawWeather(g, R(12, 12, 184, 146), s, w, place, live);
        DrawDial(g, R(204, 12, 70, 70), tile, ink, soft, s, place, live);
        DrawSunset(g, R(282, 12, 70, 70), tile, ink, s, live);
        DrawWide(g, R(204, 92, 148, 66), s, tile, soft, ink);
        g.Restore(fitted);
    }

    void DrawWeather(Graphics g, RectangleF box, Look s, Weather w, string place, bool live)
    {
        Color bg = IsVibrant ? Color.FromArgb(52, 255, 255, 255) : s.Sky;
        Color ink = IsVibrant ? Color.White : s.SkyInk;
        Color soft = IsVibrant ? Color.FromArgb(190, 255, 255, 255) : s.SkyInk;
        FillRound(g, bg, box, P(18));

        float pad = P(14);
        if (w == null)
        {
            Label(g, status ?? (HasPlace ? "Loading…" : "Set a city"), F(15, "semibold"), ink,
                box.X + pad, box.Y + box.Height / 2 - P(18), box.Width - pad * 2, StringAlignment.Near);
            Label(g, HasPlace ? place : "Click the card to choose where", F(12, "regular"), soft,
                box.X + pad, box.Y + box.Height / 2 + P(4), box.Width - pad * 2, StringAlignment.Near);
            return;
        }

        float gl = P(19);
        DrawGlyph(g, Glyph(w.Code), ink, box.X + pad, box.Y + pad + gl / 2, gl);
        Label(g, Words(w.Code), F(12, "semibold"), ink, box.X + pad + gl * 1.3f, box.Y + pad + P(1),
            box.Width - pad * 2 - gl * 1.3f, StringAlignment.Near);

        Label(g, Deg(w.Temp), F(46, "light"), ink, box.X + pad - P(3), box.Y + P(46), box.Width - pad, StringAlignment.Near);
        Label(g, place, F(13, "regular"), ink, box.X + pad, box.Bottom - pad - P(16), box.Width - pad * 2, StringAlignment.Near);
    }

    // An analog face with a minute ring, the place's time, and its three-letter code.
    void DrawDial(Graphics g, RectangleF box, Color tile, Color ink, Color soft, Look s, string place, bool live)
    {
        float cx = box.X + box.Width / 2, cy = box.Y + box.Height / 2, r = box.Width / 2;
        using (var b = new SolidBrush(tile)) g.FillEllipse(b, box);

        using (var ticks = new Pen(soft, P(1)))
        {
            for (int i = 0; i < 60; i++)
            {
                double a = i * 6 * Rad;
                float sin = (float)Math.Sin(a), cos = (float)Math.Cos(a);
                float outer = r - P(5), inner = outer - (i % 5 == 0 ? P(4.5f) : P(2f));
                ticks.Color = i % 5 == 0 ? ink : Color.FromArgb(150, soft);
                g.DrawLine(ticks, cx + sin * inner, cy - cos * inner, cx + sin * outer, cy - cos * outer);
            }
        }

        DateTime t = live ? PlaceNow() : new DateTime(2026, 12, 15, 10, 8, 0);
        Color hands = IsVibrant ? Color.White : s.Hands;
        double hourA = (t.Hour % 12 + t.Minute / 60.0) * 30 * Rad, minuteA = t.Minute * 6 * Rad;
        using (var hand = new Pen(hands, P(3.4f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            Hand(g, hand, cx, cy, hourA, r * 0.44f, r * 0.09f);
            hand.Width = P(2.4f);
            Hand(g, hand, cx, cy, minuteA, r * 0.66f, r * 0.09f);
        }
        FillCircle(g, hands, cx, cy, P(2));

        string code = Code(live ? place : "Bogotá");
        if (code.Length > 0)
            Label(g, code, F(11, "semibold"), hands, cx, cy + r * 0.44f, box.Width, StringAlignment.Center);
    }

    static void Hand(Graphics g, Pen pen, float cx, float cy, double angle, float length, float tail)
    {
        float sin = (float)Math.Sin(angle), cos = (float)Math.Cos(angle);
        g.DrawLine(pen, cx - sin * tail, cy + cos * tail, cx + sin * length, cy - cos * length);
    }

    void DrawSunset(Graphics g, RectangleF box, Color tile, Color ink, Look s, bool live)
    {
        FillRound(g, tile, box, P(14));
        Color accent = IsVibrant ? Color.White : s.Accent;
        DrawGlyph(g, "sunset", accent, box.X + box.Width / 2 - P(13), box.Y + P(26), P(26));
        Label(g, live ? SunsetText() : "17:54", F(15, "semibold"), ink, box.X + box.Width / 2, box.Bottom - P(24),
            box.Width, StringAlignment.Center);
    }

    void DrawWide(Graphics g, RectangleF box, Look s, Color tile, Color soft, Color ink)
    {
        Color bg = IsVibrant ? tile : s.Bottom;
        Color fg = IsVibrant ? ink : s.BottomInk;
        Color cap = IsVibrant ? soft : Face == "colour" ? Color.FromArgb(205, s.BottomInk) : soft;
        FillRound(g, bg, box, P(16));
        string label, value;
        BottomContent(out label, out value);
        Label(g, label, F(11, "semibold"), cap, box.X + P(16), box.Y + P(10), box.Width - P(32), StringAlignment.Near);
        Label(g, value, F(26, "regular"), fg, box.X + P(16), box.Y + P(26), box.Width - P(32), StringAlignment.Near);
    }

    // ---------- glyphs ----------
    // Line art in the SF Symbols manner, in a box one em wide centred on (x + em/2, cy).
    void DrawGlyph(Graphics g, string icon, Color c, float x, float cy, float em)
    {
        SmoothingMode old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(c, Math.Max(1f, em * 0.085f)))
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
                    Sun(g, pen, cx + em * 0.2f, cy - em * 0.2f, em * 0.6f);
                    Cloud(g, brush, cx - em * 0.06f, cy + em * 0.14f, em * 0.84f);
                    break;
                case "partlynight":
                    Moon(g, brush, cx + em * 0.22f, cy - em * 0.22f, em * 0.58f);
                    Cloud(g, brush, cx - em * 0.06f, cy + em * 0.14f, em * 0.84f);
                    break;
                case "cloud":
                    Cloud(g, brush, cx, cy, em);
                    break;
                case "fog":
                    Cloud(g, brush, cx, cy - em * 0.14f, em * 0.9f);
                    for (int i = 0; i < 2; i++)
                    {
                        float fy = cy + em * (0.3f + i * 0.18f);
                        g.DrawLine(pen, cx - em * 0.3f, fy, cx + em * 0.3f, fy);
                    }
                    break;
                case "sunset":
                    g.DrawArc(pen, cx - em * 0.26f, cy - em * 0.26f, em * 0.52f, em * 0.52f, 180, 180);
                    for (int i = 0; i < 5; i++)
                    {
                        double a = (200 + i * 35) * Rad;
                        float sin = (float)Math.Sin(a), cos = (float)Math.Cos(a);
                        g.DrawLine(pen, cx + sin * em * 0.36f, cy - cos * em * 0.36f, cx + sin * em * 0.46f, cy - cos * em * 0.46f);
                    }
                    g.DrawLine(pen, cx - em * 0.46f, cy + em * 0.26f, cx + em * 0.46f, cy + em * 0.26f);
                    g.DrawLine(pen, cx, cy + em * 0.34f, cx, cy + em * 0.44f);
                    break;
                default:   // rain, snow, sleet, storm
                    Cloud(g, brush, cx, cy - em * 0.14f, em * 0.88f);
                    if (icon == "storm")
                    {
                        using (var bolt = new GraphicsPath())
                        {
                            float by = cy + em * 0.16f;
                            bolt.AddLines(new[]
                            {
                                new PointF(cx + em * 0.07f, by),
                                new PointF(cx - em * 0.11f, by + em * 0.18f),
                                new PointF(cx + em * 0.02f, by + em * 0.18f),
                                new PointF(cx - em * 0.07f, by + em * 0.38f)
                            });
                            g.DrawPath(pen, bolt);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            float dx = cx + em * (i - 1) * 0.24f, dy = cy + em * 0.22f;
                            bool flake = icon == "snow" || (icon == "sleet" && i == 1);
                            if (flake) FillCircle(g, c, dx, dy + em * 0.06f, em * 0.07f);
                            else g.DrawLine(pen, dx + em * 0.05f, dy, dx - em * 0.04f, dy + em * 0.2f);
                        }
                    }
                    break;
            }
        }
        g.SmoothingMode = old;
    }

    static void Sun(Graphics g, Pen pen, float cx, float cy, float em)
    {
        float r = em * 0.22f;
        g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
        for (int i = 0; i < 8; i++)
        {
            double a = Math.PI / 4 * i;
            float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
            g.DrawLine(pen, cx + c * r * 1.6f, cy + s * r * 1.6f, cx + c * r * 2.1f, cy + s * r * 2.1f);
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

    // A filled cloud one em wide, centred on (cx, cy): two bumps on a flat base.
    static void Cloud(Graphics g, Brush brush, float cx, float cy, float em)
    {
        float w = em * 0.9f, h = em * 0.56f;
        float left = cx - w / 2, top = cy - h / 2;
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(left, top + h * 0.3f, h * 0.7f, h * 0.7f);
            path.AddEllipse(left + w * 0.13f, top, h * 0.98f, h * 0.98f);
            path.AddEllipse(left + w * 0.44f, top + h * 0.12f, h * 0.86f, h * 0.86f);
            path.AddEllipse(left + w - h * 0.7f, top + h * 0.3f, h * 0.7f, h * 0.7f);
            path.AddRectangle(new RectangleF(left + h * 0.35f, top + h * 0.5f, w - h * 0.7f, h * 0.5f));
            path.FillMode = FillMode.Winding;
            g.FillPath(brush, path);
        }
    }
}
