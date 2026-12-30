// Reads what was caught from the game's own text, using the text recognition built into Windows.
// The popup ("You just caught a Sea Raven at 3.6kg! (1/2)") gives fish and weight. The matching chat
// line ("... has caught an Uncommon 3.6kg Sea Raven!") adds the rarity. Nothing leaves this computer.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

public class Catch
{
    public string Name, Digits, Odds = "", Rarity = "";
    public double Weight, Row;
    public int Rank { get { return CatchReader.RankOf(Rarity); } }
    public string WeightText { get { return Weight.ToString("#,0.##", CultureInfo.InvariantCulture) + " kg"; } }
}

public class CatchReader
{
    // Lowest to highest. The kinds that are not fish (relics and so on) sit below Legendary, so a
    // routine Enchant Relic does not hide a better fish.
    static readonly string[] Rarities = { "Trash", "Common", "Uncommon", "Unusual", "Rare", "Fragment", "Relic", "Gemstone", "Seed",
        "Legendary", "Mythical", "Exotic", "Secret", "Limited", "Extinct", "Cataclysmic", "Apex", "Special", "Divine Secret" };
    public static int RankOf(string rarity) { return Array.IndexOf(Rarities, rarity); }

    public volatile Catch Last, Rarest, Heaviest;
    public event Action<string> Logged;
    public Func<bool> Hold;                 // while true, reading waits, so it cannot disturb a cast
    public bool Available { get { return engine != null; } }

    class Job { public Bitmap Popup, Chat; public double Scale; }
    readonly OcrEngine engine;
    readonly Queue<Job> jobs = new Queue<Job>();
    readonly Dictionary<string, string> known = new Dictionary<string, string>();   // fish -> rarity
    List<Catch> previous = new List<Catch>();
    string lastLogged = "";

    public CatchReader()
    {
        try { engine = OcrEngine.TryCreateFromUserProfileLanguages(); }
        catch (Exception) { }       // not part of this Windows version
        if (engine == null) return;
        var t = new Thread(Work) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    // Called on the fishing thread: only queues the pictures.
    public void Submit(Bitmap popup, Bitmap chat, double scale)
    {
        lock (jobs)
        {
            if (engine != null && jobs.Count < 3) { jobs.Enqueue(new Job { Popup = popup, Chat = chat, Scale = scale }); Monitor.Pulse(jobs); return; }
        }
        popup.Dispose(); chat.Dispose();
    }

    void Work()
    {
        while (true)
        {
            Job j;
            lock (jobs) { while (jobs.Count == 0) Monitor.Wait(jobs); j = jobs.Dequeue(); }
            try { Process(j.Popup, j.Chat, j.Scale); }
            catch (Exception e) { Log("Could not read the catch: " + e.Message); }
            finally { j.Popup.Dispose(); j.Chat.Dispose(); }
        }
    }

    void Log(string s) { var l = Logged; if (l != null) l(s); }

    public void Process(Bitmap popup, Bitmap chat, double scale)
    {
        // Coloured words read better one way or another, so read the popup three times.
        var passes = new[] { Popups(Rows(popup, scale, false)), Popups(Rows(popup, scale / 1.5, false, scale)), Popups(Rows(popup, scale, true)) };
        var all = new List<Catch>();
        foreach (var p in passes) all.AddRange(p);
        if (all.Count == 0) { previous = all; return; }

        Learn(Rows(chat, scale, true), all);
        Learn(Rows(chat, scale, false), all);

        // One wrong digit would spoil the records for good, so two readings must agree.
        var sure = new List<Catch>();
        double bottom = 0;
        foreach (var c in all)
        {
            bottom = Math.Max(bottom, c.Row);
            if (sure.Exists(o => Same(o, c))) continue;
            int seen = previous.Exists(o => Same(o, c)) ? 1 : 0;
            foreach (var p in passes) if (p.Exists(o => Same(o, c))) seen++;
            if (seen < 2) continue;
            // Readings can differ in a dark word: use the name seen most, or the shorter one.
            var same = all.FindAll(o => Same(o, c));
            same.AddRange(previous.FindAll(o => Same(o, c)));
            var best = c;
            int most = 0;
            foreach (var o in same)
            {
                int n = same.FindAll(x => x.Name == o.Name).Count;
                if (n > most || (n == most && o.Name.Length < best.Name.Length)) { most = n; best = o; }
            }
            c.Name = best.Name;
            sure.Add(c);
        }
        previous = all;

        Catch newest = null;
        foreach (var c in sure)
        {
            if (c.Rarity == "") { string r; if (known.TryGetValue(Plain(c.Name), out r)) c.Rarity = r; else if (c.Name.EndsWith(" Relic")) c.Rarity = "Relic"; }
            if (newest == null || c.Row > newest.Row) newest = c;
            if (Heaviest == null || c.Weight > Heaviest.Weight || (Same(c, Heaviest) && c.Rank > Heaviest.Rank)) Heaviest = c;
            if (c.Rank >= 0 && (Rarest == null || c.Rank > Rarest.Rank || (c.Rank == Rarest.Rank && c.Weight > Rarest.Weight))) Rarest = c;
        }
        // The newest catch is at the bottom. If that line is not certain yet, wait for the next picture.
        if (newest == null || newest.Row < bottom - 10 * scale) return;
        // Same catch read again: keep a rarity found earlier.
        if (Last == null || !Same(Last, newest) || newest.Rank >= Last.Rank) Last = newest;
        string id = newest.Digits + LastWord(newest.Name);
        if (id == lastLogged) return;
        lastLogged = id;
        Log("Caught " + newest.Name + ", " + newest.WeightText + (newest.Rarity == "" ? "" : ", " + newest.Rarity));
    }

    static bool Same(Catch a, Catch b) { return a.Weight == b.Weight && Near(LastWord(a.Name), LastWord(b.Name)); }
    static string LastWord(string s) { return s.Substring(s.LastIndexOf(' ') + 1); }
    static string Digits(string s) { return Regex.Replace(s, @"\D", ""); }

    // Without size and the mutations this rod adds, which do not change a fish's rarity.
    static string Plain(string name) { return Regex.Replace(name, @"^((Big|Shiny|Sparkling|Cragged|Empyrean|Gravitas) )+(?=\S)", ""); }

    static bool Near(string a, string b) { return Math.Max(a.Length, b.Length) < 3 ? a.Equals(b, StringComparison.OrdinalIgnoreCase) : Distance(a, b) <= 1; }

    static int Distance(string a, string b)
    {
        a = a.ToLowerInvariant(); b = b.ToLowerInvariant();
        var d = new int[a.Length + 1, b.Length + 1];
        for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Length; j++) d[0, j] = j;
        for (int i = 1; i <= a.Length; i++)
            for (int j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j], d[i, j - 1]) + 1, d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    // ---- Popup lines

    static List<Catch> Popups(List<KeyValuePair<double, string>> rows)
    {
        var list = new List<Catch>();
        foreach (var row in rows) { var c = ParsePopup(row.Value); if (c != null) { c.Row = row.Key; list.Add(c); } }
        return list;
    }

    public static Catch ParsePopup(string text)
    {
        var m = Regex.Match(text, @"augh\w?\s*an?\s+(.+?)\s+at\s+(\d[\d.,;]*)\s*kg(?:.*?1/([\d,]+)\))?", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var words = new List<string>();
        foreach (var raw in m.Groups[1].Value.Split(' '))
        {
            string w = raw.Trim('\'', '.', ',', '"', '-', '•', '*', '!', ':');
            w = Regex.Replace(w, "^[A-Z](?=[A-Z][a-z])", "");       // stray letter from a dark word before it
            if (Regex.IsMatch(w, "^Cra(g|gg)?$")) w = "Cragged";    // this rod's darkest mutation, often half read
            if (Regex.IsMatch(w, @"^([A-Z][A-Za-z'’\-]+|of|the|and|o')$")) words.Add(w);
        }
        double kg;
        if (words.Count == 0 || !double.TryParse(m.Groups[2].Value.Replace(';', '.').TrimEnd('.', ','), NumberStyles.Number, CultureInfo.InvariantCulture, out kg)) return null;
        return new Catch { Name = string.Join(" ", words), Weight = kg, Digits = Digits(m.Groups[2].Value), Odds = Digits(m.Groups[3].Value) };
    }

    // ---- Chat lines

    // Uses only chat lines with the same weight (or the same odds, for Divine Secrets) and fish.
    void Learn(List<KeyValuePair<double, string>> rows, List<Catch> catches)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            string text = rows[i].Value;
            if (i + 1 < rows.Count && !rows[i + 1].Value.Contains("[")) text += " " + rows[i + 1].Value;     // wrapped line
            string rarity, digits, name;
            if (!ParseChat(text, out rarity, out digits, out name)) continue;
            foreach (var c in catches)
            {
                if (digits != c.Digits && (c.Odds == "" || digits != "1" + c.Odds)) continue;
                string word = LastWord(c.Name);
                if (!Array.Exists(name.Split(' '), w => Near(w, word))) continue;
                c.Rarity = rarity;
                known[Plain(c.Name)] = rarity;
            }
        }
    }

    public static bool ParseChat(string text, out string rarity, out string digits, out string name)
    {
        rarity = digits = name = "";
        var m = Regex.Match(text, @"aught\s*an?\s+(\S+)\s+(Secret\s+)?(1/\d+|\d[\d.,]*)\s*k?g?\s+(.+)$", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        string word = m.Groups[1].Value + (m.Groups[2].Success ? " Secret" : "");
        int best = 2, ties = 0;
        foreach (var r in Rarities)
        {
            int d = Distance(word, r);
            if (d < best) { best = d; rarity = r; ties = 0; }
            else if (d == best) ties++;
        }
        if (rarity == "" || ties > 0) return false;        // "ncommon" could be Common or Uncommon
        digits = Digits(m.Groups[3].Value);
        name = Regex.Replace(m.Groups[4].Value, @"[^A-Za-z'’\- ]", "");
        return true;
    }

    // ---- Text recognition

    // Text rows from top to bottom with their height on the picture. Words are regrouped by position,
    // because the recogniser splits a line where a word is too dark to read.
    List<KeyValuePair<double, string>> Rows(Bitmap src, double size, bool invert, double scale = 0)
    {
        while (Hold != null && Hold()) Thread.Sleep(20);
        if (scale == 0) scale = size;
        double k = Math.Max(1, Math.Min(4, 2 / size));      // enlarged, small text reads badly
        int w = (int)(src.Width * k), h = (int)(src.Height * k);
        var bytes = new byte[w * h * 4];
        using (var b = new Bitmap(w, h, PixelFormat.Format32bppRgb))
        {
            using (var g = Graphics.FromImage(b)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(src, 0, 0, w, h); }
            var d = b.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            Marshal.Copy(d.Scan0, bytes, 0, bytes.Length);
            b.UnlockBits(d);
        }
        for (int i = 0; i < bytes.Length; i += 4)
        {
            if (invert) bytes[i] = bytes[i + 1] = bytes[i + 2] = (byte)(255 - Math.Max(bytes[i], Math.Max(bytes[i + 1], bytes[i + 2])));
            bytes[i + 3] = 255;
        }
        var words = new List<OcrWord>();
        using (var writer = new DataWriter())
        {
            writer.WriteBytes(bytes);
            using (var sb = SoftwareBitmap.CreateCopyFromBuffer(writer.DetachBuffer(), BitmapPixelFormat.Bgra8, w, h))
            {
                var op = engine.RecognizeAsync(sb);
                while (op.Status == AsyncStatus.Started) Thread.Sleep(2);
                foreach (var line in op.GetResults().Lines) words.AddRange(line.Words);
            }
        }
        words.Sort((a, b) => Middle(a).CompareTo(Middle(b)));
        var rows = new List<KeyValuePair<double, string>>();
        double gap = 7 * scale * k;
        for (int i = 0; i < words.Count; )
        {
            int j = i + 1;
            while (j < words.Count && Middle(words[j]) - Middle(words[j - 1]) < gap && Middle(words[j]) - Middle(words[i]) < gap * 1.6) j++;
            var row = words.GetRange(i, j - i);
            row.Sort((a, b) => a.BoundingRect.X.CompareTo(b.BoundingRect.X));
            var text = new StringBuilder();
            foreach (var x in row) text.Append(x.Text).Append(' ');
            rows.Add(new KeyValuePair<double, string>(Middle(words[i]) / k, text.ToString().Trim()));
            i = j;
        }
        return rows;
    }

    static double Middle(OcrWord w) { return w.BoundingRect.Y + w.BoundingRect.Height / 2; }
}
