// Fisch auto fisher: reads the screen, sends ordinary mouse/keyboard input.
// Written for the C# 5 compiler that ships with Windows PowerShell 5.1.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

public class FisherConfig
{
    public int CastLeadMs = 40;             // release this early, to cover screen and input delay
    public int CastTimeoutMs = 8000;        // longest time to hold one cast
    public int AfterCastMs = 1200;
    public int AfterCatchMs = 500;          // extra pause once the item bar is back after a catch
    public int ShakeTimeoutMs = 20000;
    public string ShakeMode = "Click";      // "Click" or "Navigation"
    public int ShakeIntervalMs = 80;        // Click mode: time between looks for the button
    public int EnterIntervalMs = 250;       // Navigation mode: time between Enter presses (4 per second)
    public int FishColor = 0x434B5B;
    public int FishTolerance = 6;
    public int WhiteMin = 235;
    public double Damping = 0.60;           // seconds of look-ahead on bar movement
    public double FishLead = 0.10;          // seconds of look-ahead on fish movement
    // Reel bar widths this rod can have, as fractions of the reel track.
    // Olympian Godbreaker: normal, Starcaller Cry with Apollo mastery, Starcaller Cry.
    public double[] BarWidths = { 0.48, 0.38, 0.33 };
    // Search areas as fractions of the Roblox window: left, top, right, bottom
    public double[] ReelArea = { 0.29, 0.78, 0.71, 0.92 };
    public double[] ShakeArea = { 0.02, 0.05, 0.98, 0.95 };
    public double[] CastArea = { 0.30, 0.15, 0.70, 0.85 };
}

public struct ReelState
{
    public bool FishFound, BarFound;
    public double Fish, BarLeft, BarRight;
    public int Row;
    public bool BarDim;                     // see-through bar, shown while the fish is outside it
    public double Center { get { return (BarLeft + BarRight) / 2; } }
}

public static class Vision
{
    static bool IsFish(int p, int color, int tol)
    {
        return Math.Abs(((p >> 16) & 255) - ((color >> 16) & 255)) <= tol
            && Math.Abs(((p >> 8) & 255) - ((color >> 8) & 255)) <= tol
            && Math.Abs((p & 255) - (color & 255)) <= tol;
    }

    static bool IsWhite(int p, int min)
    {
        return ((p >> 16) & 255) >= min && ((p >> 8) & 255) >= min && (p & 255) >= min;
    }

    // White bar, or one of the grey arrows (848587) drawn on it.
    static bool IsBar(int p, int whiteMin) { return IsWhite(p, whiteMin) || IsFish(p, 0x848587, 10); }

    // The fish marker is a narrow vertical line; the player's bar is a wide white run on the same row.
    public static ReelState FindReel(int[] px, int w, int h, double scale, FisherConfig c, int knownRow = -1)
    {
        var s = new ReelState();
        int minRun = Math.Max(6, (int)(14 * scale));
        int maxWidth = Math.Max(5, (int)(22 * scale));
        int bestRun = 0, row = 0, groupStart = -1, groupRun = 0, groupRow = 0;

        for (int x = 0; x <= w; x++)
        {
            int longest = 0, mid = 0;
            if (x < w)
            {
                int run = 0;
                for (int y = 0; y < h; y++)
                {
                    if (IsFish(px[y * w + x], c.FishColor, c.FishTolerance))
                    {
                        run++;
                        if (run > longest) { longest = run; mid = y - run / 2; }
                    }
                    else run = 0;
                }
            }
            if (longest >= minRun)
            {
                if (groupStart < 0) { groupStart = x; groupRun = 0; }
                if (longest > groupRun) { groupRun = longest; groupRow = mid; }
            }
            else if (groupStart >= 0)
            {
                if (x - groupStart <= maxWidth && groupRun > bestRun)
                {
                    bestRun = groupRun;
                    row = groupRow;
                    s.Fish = (groupStart + x - 1) / 2.0;
                    s.FishFound = true;
                }
                groupStart = -1;
            }
        }
        // Fish hidden by an effect: the bar can still be read on the row it was on before.
        if (!s.FishFound) row = knownRow;
        if (row < 0 || row >= h) return s;
        s.Row = row;

        // Longest white run, bridging the gap where the fish marker covers the bar.
        int start = -1, last = -1, bestStart = 0, bestEnd = -1;
        for (int x = 0; x < w; x++)
        {
            if (!IsBar(px[row * w + x], c.WhiteMin)) continue;
            if (start < 0 || x - last > maxWidth + 4) start = x;
            last = x;
            if (last - start > bestEnd - bestStart) { bestStart = start; bestEnd = last; }
        }
        if (bestEnd - bestStart >= w * 0.05)
        {
            s.BarFound = true;
            s.BarLeft = bestStart;
            s.BarRight = bestEnd;
            return s;
        }

        // While the fish is outside, the bar is see-through: only somewhat brighter than the dark track.
        var light = new int[w];
        for (int x = 0; x < w; x++) { int p = px[row * w + x]; light[x] = ((p >> 16) & 255) + ((p >> 8) & 255) + (p & 255); }
        var sorted = (int[])light.Clone();
        Array.Sort(sorted);
        int limit = sorted[w / 4] + 90;
        start = -1; last = -1; bestStart = 0; bestEnd = -1;
        for (int x = 0; x < w; x++)
        {
            if (light[x] < limit) continue;
            if (start < 0 || x - last > 6) start = x;
            last = x;
            if (last - start > bestEnd - bestStart) { bestStart = start; bestEnd = last; }
        }
        if (bestEnd - bestStart >= w * 0.2 && bestEnd - bestStart <= w * 0.7)
        {
            s.BarFound = s.BarDim = true;
            s.BarLeft = bestStart;
            s.BarRight = bestEnd;
        }
        return s;
    }

    // The item bar shows only while the rod is idle, not while casting, waiting or reeling.
    // Recognised by the white outline of the selected slot: equal lines above and below, joined at the side.
    public static bool FindHotbar(int[] px, int w, int h, double scale)
    {
        int min = (int)(45 * scale), max = (int)(110 * scale);
        var tops = new List<Point>();       // start and length of each line
        var rows = new List<int>();
        for (int y = 0; y < h; y++)
        {
            int run = 0;
            for (int x = 0; x <= w; x++)
            {
                if (x < w && IsWhite(px[y * w + x], 225)) { run++; continue; }
                if (run >= min && run <= max)
                {
                    int x0 = x - run;
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (Math.Abs(tops[i].X - x0) > 2 || Math.Abs(tops[i].Y - run) > 3) continue;
                        int tall = y - rows[i], joined = 0;
                        if (tall < min || tall > max) continue;
                        for (int k = rows[i]; k <= y; k++)
                            for (int d = -1; d <= 1; d++)
                                if (x0 + d >= 0 && IsWhite(px[k * w + x0 + d], 225)) { joined++; break; }
                        if (joined >= tall * 0.9) return true;
                    }
                    tops.Add(new Point(x0, run)); rows.Add(y);
                }
                run = 0;
            }
        }
        return false;
    }

    // Finds the shake button: the word SHAKE in white, centred in a thin light ring on a dark disc.
    // Checking the ring keeps it from clicking chat, catch messages or menus, which can cancel the cast.
    public static bool FindShakeButton(int[] px, int w, int h, double scale, out Point hit)
    {
        // The thin letters of a small button are grey rather than white.
        foreach (int white in new[] { 215, 165, 120 }) if (FindShakeButton(px, w, h, scale, white, out hit)) return true;
        hit = Point.Empty;
        return false;
    }

    static bool FindShakeButton(int[] px, int w, int h, double scale, int white, out Point hit)
    {
        hit = Point.Empty;
        // Letters: small separate white shapes.
        int maxLetter = (int)(80 * scale), minLetter = Math.Max(4, (int)(6 * scale));
        var seen = new bool[px.Length];
        var stack = new Stack<int>();
        var parts = new List<Rectangle>();
        for (int i = 0; i < px.Length; i++)
        {
            if (seen[i] || !IsWhite(px[i], white)) continue;
            int x0 = w, x1 = 0, y0 = h, y1 = 0;
            seen[i] = true; stack.Push(i);
            while (stack.Count > 0)
            {
                int k = stack.Pop(), x = k % w, y = k / w;
                if (x < x0) x0 = x; if (x > x1) x1 = x;
                if (y < y0) y0 = y; if (y > y1) y1 = y;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                        int j = ny * w + nx;
                        if (seen[j] || !IsWhite(px[j], white)) continue;
                        seen[j] = true; stack.Push(j);
                    }
            }
            if (x1 - x0 < maxLetter && y1 - y0 < maxLetter && y1 - y0 + 1 >= minLetter)
                parts.Add(new Rectangle(x0, y0, x1 - x0 + 1, y1 - y0 + 1));
        }
        // Words: letters side by side at the same height.
        parts.Sort((a, b) => a.X.CompareTo(b.X));
        var used = new bool[parts.Count];
        double best = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            if (used[i]) continue;
            var word = parts[i];
            int letters = 1;
            used[i] = true;
            for (int j = i + 1; j < parts.Count && parts[j].X - word.Right <= 0.8 * word.Height; j++)
            {
                var p = parts[j];
                int overlap = Math.Min(p.Bottom, word.Bottom) - Math.Max(p.Top, word.Top);
                if (used[j] || overlap < 0.6 * Math.Max(p.Height, word.Height)) continue;
                word = Rectangle.Union(word, p);
                used[j] = true;
                letters++;
            }
            double shape = (double)word.Width / word.Height;
            if (shape < 2.2 || shape > 5.5 || word.Width < 24 * scale || word.Width > 260 * scale) continue;
            double ring = Ring(px, w, h, word);
            if (ring < (white > 200 ? 0.7 : 0.85) || letters < 3 || ring <= best) continue;
            best = ring;
            hit = new Point(word.X + word.Width / 2, word.Y + word.Height / 2);
        }
        return best > 0;
    }

    static int Light(int p) { return ((p >> 16) & 255) + ((p >> 8) & 255) + (p & 255); }

    // How complete a thin light circle around the word is, 0 to 1.
    static double Ring(int[] px, int w, int h, Rectangle word)
    {
        const int Steps = 48;
        double cx = word.X + (word.Width - 1) / 2.0, cy = word.Y + (word.Height - 1) / 2.0, best = 0;
        int off = Math.Max(3, word.Width / 22);
        for (int r = (int)(word.Width * 0.54); r <= word.Width * 0.80; r++)
        {
            int hits = 0;
            for (int i = 0; i < Steps; i++)
            {
                double a = 2 * Math.PI * i / Steps, dx = Math.Cos(a), dy = Math.Sin(a);
                int line = 0, inner = -1, outer = -1;
                for (int k = -2; k <= 2; k++) line = Math.Max(line, At(px, w, h, cx + dx * (r + k), cy + dy * (r + k)));
                inner = At(px, w, h, cx + dx * (r - off - 2), cy + dy * (r - off - 2));
                outer = At(px, w, h, cx + dx * (r + off + 1), cy + dy * (r + off + 1));
                if (inner >= 0 && outer >= 0 && line - inner >= 60 && line - outer >= 60) hits++;
            }
            best = Math.Max(best, hits / (double)Steps);
        }
        return best;
    }

    static int At(int[] px, int w, int h, double x, double y)
    {
        int ix = (int)Math.Round(x), iy = (int)Math.Round(y);
        return ix < 0 || iy < 0 || ix >= w || iy >= h ? -1 : Light(px[iy * w + ix]);
    }

    // Older, looser search, only used while the real button has never been recognised.
    // Finds a compact patch of white (the SHAKE label), ignoring large white areas such as sky or snow.
    public static bool FindShake(int[] px, int w, int h, double scale, FisherConfig c, out Point hit)
    {
        hit = Point.Empty;
        int cell = Math.Max(8, (int)(20 * scale));
        int cw = w / cell, ch = h / cell;
        if (cw == 0 || ch == 0) return false;
        var count = new int[cw * ch];
        for (int y = 0; y < ch * cell; y += 2)
            for (int x = 0; x < cw * cell; x += 2)
                if (IsWhite(px[y * w + x], 250)) count[(y / cell) * cw + x / cell]++;

        int minCount = Math.Max(3, (cell / 2) * (cell / 2) / 20);
        var seen = new bool[count.Length];
        var stack = new int[count.Length];
        int best = 0;
        for (int i = 0; i < count.Length; i++)
        {
            if (seen[i] || count[i] < minCount) continue;
            int n = 0, total = 0, x0 = cw, x1 = 0, y0 = ch, y1 = 0;
            stack[n++] = i; seen[i] = true;
            while (n > 0)
            {
                int k = stack[--n], cx = k % cw, cy = k / cw;
                total += count[k];
                x0 = Math.Min(x0, cx); x1 = Math.Max(x1, cx);
                y0 = Math.Min(y0, cy); y1 = Math.Max(y1, cy);
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = cx + dx, ny = cy + dy;
                        if (nx < 0 || ny < 0 || nx >= cw || ny >= ch) continue;
                        int j = ny * cw + nx;
                        if (seen[j] || count[j] < minCount) continue;
                        seen[j] = true; stack[n++] = j;
                    }
            }
            int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
            if (bw < 2 || bw > 12 || bh > 12 || total <= best) continue;
            best = total;
            hit = new Point((x0 + x1 + 1) * cell / 2, (y0 + y1 + 1) * cell / 2);
        }
        return best > 0;
    }
}

// Finds the cast power meter and predicts when its bar reaches the green zone.
// Scenery can be green or white too, so a zone only counts once a light bar rises towards it.
public class CastTracker
{
    class Candidate
    {
        public Rectangle Zone;
        public double LastSeen;
        public readonly List<double> Times = new List<double>();
        public readonly List<double> Gaps = new List<double>();   // pixels from bar to zone centre
    }

    readonly double scale;
    List<Candidate> candidates = new List<Candidate>();
    Candidate locked;

    public CastTracker(double scale) { this.scale = scale; }
    public bool Locked { get { return locked != null; } }

    // Once locked, only this narrow strip has to be captured, which keeps timing tight.
    public Rectangle CaptureArea(Size full)
    {
        var all = new Rectangle(Point.Empty, full);
        if (locked == null) return all;
        var z = locked.Zone;
        int m = (int)(12 * scale);
        return Rectangle.Intersect(all, Rectangle.FromLTRB(z.Left - m, z.Top - m, z.Right + m, full.Height));
    }

    static bool IsGreen(int p)
    {
        int r = (p >> 16) & 255, g = (p >> 8) & 255, b = p & 255;
        return g >= 100 && g - r >= 35 && g - b >= 35;
    }

    // The meter's fill is cream (from BAB9B1 to FEFDF2), unlike the pure or bluish white of name tags.
    static bool IsFill(int p)
    {
        int r = (p >> 16) & 255, g = (p >> 8) & 255, b = p & 255;
        return r >= 165 && r >= g && g >= b && r - b >= 4 && r - b <= 18;
    }

    static bool IsDark(int p) { return ((p >> 16) & 255) < 70 && ((p >> 8) & 255) < 70 && (p & 255) < 70; }
    // Small green patches. The meter's tip is solid at the top with green running on down both edges,
    // so with a close camera only about half of its box is green.
    List<Rectangle> Zones(int[] px, int w, int h)
    {
        var found = new List<Rectangle>();
        var seen = new bool[px.Length];
        var stack = new Stack<int>();
        for (int i = 0; i < px.Length; i++)
        {
            if (seen[i] || !IsGreen(px[i])) continue;
            int x0 = w, x1 = 0, y0 = h, y1 = 0, n = 0;
            seen[i] = true; stack.Push(i);
            while (stack.Count > 0)
            {
                int k = stack.Pop(), x = k % w, y = k / w;
                n++;
                if (x < x0) x0 = x; if (x > x1) x1 = x;
                if (y < y0) y0 = y; if (y > y1) y1 = y;
                if (x > 0 && !seen[k - 1] && IsGreen(px[k - 1])) { seen[k - 1] = true; stack.Push(k - 1); }
                if (x < w - 1 && !seen[k + 1] && IsGreen(px[k + 1])) { seen[k + 1] = true; stack.Push(k + 1); }
                if (y > 0 && !seen[k - w] && IsGreen(px[k - w])) { seen[k - w] = true; stack.Push(k - w); }
                if (y < h - 1 && !seen[k + w] && IsGreen(px[k + w])) { seen[k + w] = true; stack.Push(k + w); }
            }
            int bw = x1 - x0 + 1, bh = y1 - y0 + 1;
            if (bw >= 4 && bw <= 80 * scale && bh >= 2 && bh <= 60 * scale && n >= 0.25 * bw * bh)
                found.Add(new Rectangle(x0, y0, bw, bh));
        }
        return found;
    }

    // Top row of the fill below the zone, or -1. The fill must span the meter between two dark edges.
    int Level(int[] px, Rectangle area, Rectangle zone)
    {
        int left = zone.Left - area.X, right = zone.Right - 1 - area.X, w = area.Width;
        if (left < 0 || right >= w) return -1;
        int end = Math.Min(area.Height - 4, zone.Bottom + (int)(500 * scale) - area.Y);
        for (int y = Math.Max(0, zone.Top - area.Y); y < end; y++)
        {
            bool ok = true;
            for (int k = 0; k < 4 && ok; k++)
            {
                int n = 0, row = (y + k) * w;
                for (int x = left + 1; x < right; x++) if (IsFill(px[row + x])) n++;
                ok = n >= 2 && n >= 0.7 * (right - left - 1);
            }
            if (!ok) continue;
            // The edges are green near the tip but always dark at the foot of the meter.
            int foot = y + 3, x1 = right - 1;
            while (foot + 1 < area.Height && IsFill(px[(foot + 1) * w + x1])) foot++;
            int edge = (foot - 1) * w;
            return IsDark(px[edge + left]) && IsDark(px[edge + right]) ? y + area.Y : -1;
        }
        return -1;
    }
    void Update(Candidate c, int[] px, Rectangle area, double t)
    {
        int level = Level(px, area, c.Zone);
        if (level < 0) { c.Times.Clear(); c.Gaps.Clear(); return; }
        // After a stall (saving a snapshot, say) the bar may have turned around, so measure afresh.
        if (t - c.LastSeen > 0.15) { c.Times.Clear(); c.Gaps.Clear(); }
        c.LastSeen = t;
        double gap = level - (c.Zone.Top + (c.Zone.Height - 1) / 2.0);
        // Falling again: start a new measurement for the next rise.
        if (c.Gaps.Count > 0 && gap > c.Gaps[c.Gaps.Count - 1] + 1) { c.Times.Clear(); c.Gaps.Clear(); }
        c.Times.Add(t); c.Gaps.Add(gap);
        if (c.Gaps.Count > 8) { c.Times.RemoveAt(0); c.Gaps.RemoveAt(0); }
    }

    // area: where px was captured, relative to the whole cast area. t: capture time in seconds.
    public void Feed(int[] px, Rectangle area, double t)
    {
        var zones = Zones(px, area.Width, area.Height);
        for (int i = 0; i < zones.Count; i++) { var z = zones[i]; z.Offset(area.Location); zones[i] = z; }

        if (locked != null)
        {
            // Follow small movements. Ignore a zone the bar partly covers, and other green things
            // nearby (name tags) that do not have the meter's fill below them.
            Rectangle old = locked.Zone, best = old;
            double nearest = 10 * scale + 1;
            foreach (var z in zones)
            {
                double d = Math.Abs(z.X - old.X) + Math.Abs(z.Y - old.Y);
                if (d >= nearest || z.Height < old.Height * 0.9 || Math.Abs(z.Width - old.Width) > 2) continue;
                if (z != old && Level(px, area, z) < 0) continue;
                nearest = d; best = z;
            }
            locked.Zone = best;
            Update(locked, px, area, t);
            if (t - locked.LastSeen > 0.3) { locked = null; candidates.Clear(); }
            return;
        }

        var next = new List<Candidate>();
        foreach (var z in zones)
        {
            var c = candidates.Find(o => Math.Abs(o.Zone.X - z.X) + Math.Abs(o.Zone.Y - z.Y) <= 8 * scale) ?? new Candidate();
            c.Zone = z;
            Update(c, px, area, t);
            // How far it must rise to count: less for a small, far-away meter.
            double rise = Math.Max(5, Math.Min(12 * scale, 1.5 * z.Width));
            if (c.Gaps.Count >= 4 && c.Gaps[0] - c.Gaps[c.Gaps.Count - 1] >= rise) { locked = c; return; }
            next.Add(c);
        }
        candidates = next;
    }

    // Pixels from the bar up to the centre of the green zone, or NaN when not visible.
    public double Gap { get { return locked == null || locked.Gaps.Count == 0 ? double.NaN : locked.Gaps[locked.Gaps.Count - 1]; } }

    // Seconds from the last capture until the bar is at the centre of the green zone. NaN if unknown.
    public double Eta()
    {
        if (locked == null || locked.Gaps.Count < 4) return double.NaN;
        int n = locked.Gaps.Count;
        double last = locked.Times[n - 1], mt = 0, mg = 0, a = 0, b = 0;
        for (int i = 0; i < n; i++) { mt += (locked.Times[i] - last) / n; mg += locked.Gaps[i] / n; }
        for (int i = 0; i < n; i++)
        {
            double dt = locked.Times[i] - last - mt;
            a += dt * (locked.Gaps[i] - mg); b += dt * dt;
        }
        double speed = b > 0 ? -a / b : 0;               // pixels per second, upwards
        if (speed < 20 * scale) return double.NaN;
        double eta = (mg + speed * mt) / speed;

        // The bar may ease off near the top, so also fit its slowdown (gap = p + q*t + r*t^2).
        if (n >= 7)
        {
            double s2 = 0, s3 = 0, s4 = 0, y1 = 0, y2 = 0;
            for (int i = 0; i < n; i++)
            {
                double u = locked.Times[i] - last - mt, y = locked.Gaps[i] - mg;
                s2 += u * u; s3 += u * u * u; s4 += u * u * u * u;
                y1 += u * y; y2 += u * u * y;
            }
            double det = s2 * (s4 - s2 * s2 / n) - s3 * s3;
            if (det > 1e-18)
            {
                double r = (s2 * y2 - s3 * y1) / det, q = (y1 - r * s3) / s2, p = mg - r * s2 / n;
                double disc = q * q - 4 * r * p;
                if (r > 0 && q < 0)
                {
                    // No crossing predicted: use the moment the bar gets closest.
                    double curved = (disc > 0 ? 2 * p / (-q + Math.Sqrt(disc)) : -q / (2 * r)) + mt;
                    eta = Math.Min(Math.Max(curved, eta), eta * 1.6 + 0.01);
                }
            }
        }
        return eta;
    }
}

// Steers the bar. Rod effects can briefly hide the fish or part of the bar, so it remembers the bar's
// width and keeps predicting both positions instead of trusting every frame.
public class ReelController
{
    readonly double damping, fishLead;
    readonly double[] expected;             // likely bar widths in pixels
    double width, tryWidth, tryStart;
    double center, velocity, centerTime = -1;
    double fish, fishVelocity, fishTime = -1;

    public ReelController(double damping, double fishLead, double[] expectedWidths)
    {
        this.damping = damping; this.fishLead = fishLead; expected = expectedWidths;
    }

    static void Track(ref double pos, ref double vel, ref double time, double now, double t)
    {
        if (time < 0) { pos = now; time = t; return; }
        double dt = t - time;
        // The screen may not have redrawn since the last capture; wait for a change before measuring speed.
        if (dt <= 0 || (now == pos && dt < 0.025)) return;
        vel = dt > 0.3 ? 0 : 0.4 * vel + 0.6 * (now - pos) / dt;
        pos = now; time = t;
    }

    double Predict(double pos, double vel, double time, double t) { return pos + vel * Math.Min(t - time, 0.15); }

    // Bar centre from what is visible, or NaN if this frame cannot be trusted.
    double ReadCenter(ReelState s, double t)
    {
        double w = s.BarRight - s.BarLeft;
        if (s.BarDim)
        {
            if (width > 0) return Math.Abs(w - width) <= 0.07 * width ? s.Center : double.NaN;
            foreach (var e in expected) if (Math.Abs(w - e) <= 0.08 * e) return s.Center;
            return double.NaN;
        }
        if (tryWidth == 0 || Math.Abs(w - tryWidth) > 0.04 * tryWidth) { tryWidth = w; tryStart = t; }
        double steady = t - tryStart;
        if (width == 0)
        {
            foreach (var e in expected) if (Math.Abs(w - e) <= 0.08 * e) width = w;
            if (width == 0 && steady >= 0.1) width = w;
        }
        else if (steady >= 0.4) width = w;  // the bar really changed size

        if (width == 0 || centerTime < 0 || Math.Abs(w - width) <= 0.07 * width) return s.Center;
        if (w > width) return double.NaN;   // bright flash next to the bar

        // Partly covered: rebuild it from whichever visible end fits the predicted position.
        double p = Predict(center, velocity, centerTime, t);
        double a = s.BarLeft + width / 2, b = s.BarRight - width / 2;
        double c = Math.Abs(a - p) < Math.Abs(b - p) ? a : b;
        return Math.Abs(c - p) < width / 3 ? c : double.NaN;
    }

    // True to hold the mouse (bar moves right), false to release (bar drifts left).
    public bool Decide(ReelState s, double t)
    {
        if (s.BarFound)
        {
            double c = ReadCenter(s, t);
            if (!double.IsNaN(c)) Track(ref center, ref velocity, ref centerTime, c, t);
        }
        if (s.FishFound) Track(ref fish, ref fishVelocity, ref fishTime, s.Fish, t);
        double bar = Predict(center, velocity, centerTime, t), target = Predict(fish, fishVelocity, fishTime, t);
        return target + fishVelocity * fishLead > bar + velocity * damping;
    }
}
public class Fisher
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Point p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint f, UIntPtr e);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

    const int F6 = 0x75, F7 = 0x76, F8 = 0x77;
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

    // For the app window: what is going on, and requests from its buttons. Events come from the fishing thread.
    public event Action<string> Logged;
    public volatile string Status = "Paused";
    public volatile bool Running;
    public volatile bool Casting;           // a cast is being timed, so nothing else should use the processor
    public int Reels { get { return reels; } }
    public int Throws { get { return throws; } }
    // Time since the first start, pauses included.
    public TimeSpan Elapsed { get { return elapsed.Elapsed; } }
    // Pictures of the catch messages and the chat, with the window scale. The receiver disposes them.
    public Action<Bitmap, Bitmap, double> CatchShown;
    public int MissedTotal { get { return missedTotal; } }
    public int FlawlessReels { get { return flawless; } }
    public int MeasuredReels { get { return measured; } }
    public double AverageInBar { get { return measured == 0 ? 0 : inBarSum / measured; } }
    public TimeSpan ActiveTime { get { return active.Elapsed; } }
    volatile bool startRequest, pauseRequest, quitRequest, snapshotRequest;
    readonly Stopwatch active = new Stopwatch(), elapsed = new Stopwatch();
    int throws, missedTotal, flawless, measured;
    double inBarSum;

    // Call from the button's click, so Windows allows switching to Roblox.
    public void RequestStart()
    {
        if (!FocusRoblox()) { Log("Roblox is not open."); return; }
        pauseRequest = false;
        startRequest = true;
    }
    public void RequestPause() { startRequest = false; pauseRequest = true; }
    public void RequestQuit() { quitRequest = true; }
    public void RequestSnapshot() { if (FocusRoblox()) snapshotRequest = true; else Log("Roblox is not open."); }

    static bool FocusRoblox()
    {
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                if (!p.ProcessName.StartsWith("RobloxPlayer", StringComparison.OrdinalIgnoreCase)) continue;
                IntPtr h = p.MainWindowHandle;
                if (h == IntPtr.Zero) continue;
                if (IsIconic(h)) ShowWindow(h, 9);
                SetForegroundWindow(h);
                return true;
            }
        return false;
    }

    class QuitException : Exception { }
    class PauseException : Exception { }

    readonly FisherConfig cfg;
    readonly string folder;
    readonly Stopwatch clock = Stopwatch.StartNew();
    bool mouseHeld, f6Was, f7Was;
    int reels, missedCasts, dryCasts;
    bool hotbarCheck = true, lineDoubt, buttonKnown, buttonReported;
    // Waiting: the line is already in the water.
    enum Cast { Thrown, Missed, NotReady, Reeling, Waiting }
    enum Line { Bite, NotInWater, TimedOut }

    public Fisher(FisherConfig cfg, string folder) { this.cfg = cfg; this.folder = folder; }

    void Log(string s)
    {
        string line = DateTime.Now.ToString("HH:mm:ss.f") + "  " + s;
        Console.WriteLine(line);
        var logged = Logged;
        if (logged != null) logged(line);
        try { System.IO.File.AppendAllText(System.IO.Path.Combine(folder, "fisher-log.txt"), line + "\r\n"); }
        catch (System.IO.IOException) { }
    }

    static bool Pressed(int vk, ref bool was)
    {
        bool now = (GetAsyncKeyState(vk) & 0x8000) != 0;
        bool edge = now && !was;
        was = now;
        return edge;
    }

    // Client area of Roblox if it is the active window, otherwise empty.
    static Rectangle RobloxArea()
    {
        IntPtr h = GetForegroundWindow();
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        try
        {
            using (var p = Process.GetProcessById((int)pid))
                if (!p.ProcessName.StartsWith("RobloxPlayer", StringComparison.OrdinalIgnoreCase)) return Rectangle.Empty;
        }
        catch (ArgumentException) { return Rectangle.Empty; }
        RECT r;
        var o = Point.Empty;
        if (!GetClientRect(h, out r) || !ClientToScreen(h, ref o)) return Rectangle.Empty;
        return new Rectangle(o.X, o.Y, r.R, r.B);
    }

    // Checked constantly, so input never goes to another window and hotkeys respond at once.
    Rectangle Check()
    {
        if (quitRequest || (GetAsyncKeyState(F8) & 0x8000) != 0) throw new QuitException();
        if (Pressed(F6, ref f6Was) || pauseRequest) throw new PauseException();
        var a = RobloxArea();
        if (a.Width < 200 || a.Height < 200)
        {
            Log("Roblox is not the active window.");
            throw new PauseException();
        }
        if (Pressed(F7, ref f7Was) || snapshotRequest) { snapshotRequest = false; Snapshot(a); }
        return a;
    }

    void Wait(int ms)
    {
        long end = clock.ElapsedMilliseconds + ms;
        while (clock.ElapsedMilliseconds < end) { Check(); Thread.Sleep(10); }
    }

    void Hold(bool down)
    {
        if (down == mouseHeld) return;
        mouse_event(down ? 0x0002u : 0x0004u, 0, 0, 0, UIntPtr.Zero);
        mouseHeld = down;
    }

    static void Tap(byte vk)
    {
        byte scan = (byte)MapVirtualKey(vk, 0);
        keybd_event(vk, scan, 0, UIntPtr.Zero);
        Thread.Sleep(25);
        keybd_event(vk, scan, 2, UIntPtr.Zero);
    }

    static Rectangle Part(Rectangle a, double[] f)
    {
        return Rectangle.FromLTRB(a.X + (int)(a.Width * f[0]), a.Y + (int)(a.Height * f[1]),
                                  a.X + (int)(a.Width * f[2]), a.Y + (int)(a.Height * f[3]));
    }

    public static int[] Pixels(Bitmap b)
    {
        var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        var px = new int[b.Width * b.Height];
        Marshal.Copy(d.Scan0, px, 0, px.Length);
        b.UnlockBits(d);
        return px;
    }

    public static Bitmap Grab(Rectangle r)
    {
        var b = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(b)) g.CopyFromScreen(r.Location, Point.Empty, r.Size);
        return b;
    }

    ReelState ReadReel(Rectangle area, int knownRow = -1)
    {
        var r = Part(area, cfg.ReelArea);
        using (var b = Grab(r)) return Vision.FindReel(Pixels(b), r.Width, r.Height, area.Height / 1080.0, cfg, knownRow);
    }

    void Snapshot(Rectangle a, string kind = "")
    {
        string path = System.IO.Path.Combine(folder, "snapshot-" + kind + DateTime.Now.ToString("HHmmss") + ".png");
        var s = ReadReel(a);
        using (var b = Grab(a))
        {
            using (var g = Graphics.FromImage(b))
            {
                foreach (var f in new[] { cfg.ReelArea, cfg.ShakeArea, cfg.CastArea })
                {
                    var r = Part(a, f);
                    r.Offset(-a.X, -a.Y);
                    g.DrawRectangle(Pens.Red, r);
                }
            }
            b.Save(path, ImageFormat.Png);
        }
        Log("Saved " + path + "  fish=" + s.FishFound + " bar=" + s.BarFound);
    }

    bool Hotbar(Rectangle a)
    {
        var r = Part(a, new[] { 0.15, 0.88, 0.85, 1.0 });
        using (var b = Grab(r)) return Vision.FindHotbar(Pixels(b), r.Width, r.Height, a.Height / 1080.0);
    }

    // Never called while a cast is being timed.
    void ShowCatch()
    {
        var show = CatchShown;
        if (show == null) return;
        var a = Check();
        show(Grab(Part(a, new[] { 0.25, 0.55, 0.75, 0.83 })), Grab(Part(a, new[] { 0.0, 0.10, 0.24, 0.36 })), a.Height / 1080.0);
    }

    bool ReelShowing(Rectangle a) { var s = ReadReel(a); return s.FishFound && s.BarFound; }

    // After a catch the game ignores clicks until its item bar is back.
    void WaitUntilIdle()
    {
        long end = clock.ElapsedMilliseconds + 6000;
        int seen = 0;
        while (clock.ElapsedMilliseconds < end && seen < 3)
        {
            var a = Check();
            if (ReelShowing(a)) return;
            seen = Hotbar(a) ? seen + 1 : 0;
            Wait(80);
        }
        if (seen < 3) Log("Item bar did not come back, trying to cast anyway");
        else Log("Item bar is back");
        ShowCatch();
        Wait(cfg.AfterCatchMs);
    }

    void FishOnce()
    {
        var a = Check();
        if (!ReelShowing(a))
        {
            Status = "Getting ready";
            Log("Waiting for the item bar");
            WaitUntilIdle();
            a = Check();
            Status = "Casting";
            Log("Casting");
            SetCursorPos(a.X + a.Width / 2, a.Y + a.Height / 2);
            mouse_event(1, 1, 0, 0, UIntPtr.Zero);

            var cast = PerfectCast();
            for (int i = 0; i < 4 && cast == Cast.NotReady; i++)
            {
                // Judged "not in the water" just before, yet the rod will not cast: the line was out after all.
                if (lineDoubt) { cast = Cast.Waiting; break; }
                Log("The game was not ready to cast, trying again");
                for (int k = 0; k < 7 && cast == Cast.NotReady; k++) { Wait(100); if (ButtonShowing(Check())) cast = Cast.Waiting; }
                if (cast == Cast.NotReady) cast = PerfectCast();
            }
            if (lineDoubt && (cast == Cast.Waiting || cast == Cast.Reeling))
            {
                hotbarCheck = false;
                Log("The line was in the water after all, so no longer judging that by the item bar");
            }
            lineDoubt = false;
            if (cast == Cast.Waiting) Log("The line is already out");
            if (cast == Cast.Missed || cast == Cast.NotReady) missedTotal++;
            if (cast == Cast.Missed || cast == Cast.Thrown) throws++;      // a missed meter still throws the line
            if (cast == Cast.Thrown) { missedCasts = 0; Log("Released in the green zone"); }
            else if (cast != Cast.Reeling && cast != Cast.Waiting && ++missedCasts >= 3)
            {
                Log("Could not read the power meter 3 times in a row, so stopping instead of making bad casts.");
                missedCasts = 0;
                throw new PauseException();
            }
            if (cast == Cast.NotReady) return;
            if (cast != Cast.Reeling)
            {
                ShowCatch();
                var line = Shake();
                if (line != Line.Bite)
                {
                    lineDoubt = line == Line.NotInWater;
                    Log(line == Line.NotInWater ? "The line is not in the water, recasting" : "No bite before the timeout, recasting");
                    if (++dryCasts >= 3)
                    {
                        dryCasts = 0;
                        Log("3 casts in a row did not work. Face open water, then press F6 in Roblox.");
                        throw new PauseException();
                    }
                    return;
                }
            }
        }
        dryCasts = 0;
        Reel();
        reels++;
        Log("Reel finished (" + reels + " so far)");
    }

    // Movement of the latest cast or reel only, for tuning.
    void Save(string name, System.Text.StringBuilder trace)
    {
        try { System.IO.File.WriteAllText(System.IO.Path.Combine(folder, name), trace.ToString()); }
        catch (System.IO.IOException) { Log(name + " is open elsewhere, not saved"); }
    }

    Cast PerfectCast()
    {
        Casting = true;
        try { return TimeCast(); }
        finally { Casting = false; }
    }

    Cast TimeCast()
    {
        double lead = cfg.CastLeadMs / 1000.0;
        long end = clock.ElapsedMilliseconds + cfg.CastTimeoutMs;
        CastTracker tracker = null;
        double loop = 0.03, before = -1, released = -1, nextReelCheck = 0, began = clock.Elapsed.TotalSeconds;
        bool meterSeen = false;
        var trace = new System.Text.StringBuilder("seconds,pixelsBelowGreenCentre,hold\r\n");
        Hold(true);
        // Keep watching briefly after letting go, to record where the bar really stopped.
        while (released < 0 ? clock.ElapsedMilliseconds < end : clock.Elapsed.TotalSeconds < released + 0.4)
        {
            var a = Check();
            // Still looking for the meter: make sure the game is really waiting for a cast.
            if (!meterSeen && clock.Elapsed.TotalSeconds > nextReelCheck)
            {
                nextReelCheck = clock.Elapsed.TotalSeconds + 0.4;
                if (ReelShowing(a)) { Log("A reel is already running"); return Cast.Reeling; }
                if (clock.Elapsed.TotalSeconds - began > 2)
                {
                    bool idle = Hotbar(a);
                    if (idle) { Hold(false); return ButtonShowing(a) ? Cast.Waiting : Cast.NotReady; }
                    // The bar takes about a second to rise, so by now the meter is not going to be found.
                    if (clock.Elapsed.TotalSeconds - began > 4) break;
                }
            }
            var full = Part(a, cfg.CastArea);
            if (tracker == null) tracker = new CastTracker(a.Height / 1080.0);
            var part = tracker.CaptureArea(full.Size);
            double t = clock.Elapsed.TotalSeconds;
            if (before >= 0 && t - before < 0.1) loop = 0.8 * loop + 0.2 * (t - before);
            before = t;
            using (var b = Grab(new Rectangle(full.X + part.X, full.Y + part.Y, part.Width, part.Height)))
                tracker.Feed(Pixels(b), part, t);
            meterSeen |= tracker.Locked;
            trace.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, "{0:0.000},{1:0.0},{2}\r\n", t, tracker.Gap, mouseHeld ? 1 : 0);

            double release = t + tracker.Eta() - lead, wait = release - clock.Elapsed.TotalSeconds;
            // Commit once the release falls before the next look at the screen. If it is already too late
            // for this pass, keep holding and catch the next one. (NaN fails both tests.)
            if (released < 0 && wait >= -0.01 && wait <= Math.Max(0.018, loop * 1.2))
            {
                while (clock.Elapsed.TotalSeconds < release) Thread.SpinWait(50);
                Hold(false);
                released = clock.Elapsed.TotalSeconds;
            }
            Thread.Sleep(1);
        }
        Save("last-cast.csv", trace);
        if (released >= 0) return Cast.Thrown;
        Log(meterSeen ? "Saw the power meter but never got a clean release" : "Power meter not found");
        if (missedCasts == 0) Snapshot(Check(), "missed-cast-");
        Hold(false);
        return Cast.Missed;
    }

    bool FindButton(Rectangle a, out Point p)
    {
        var r = Part(a, cfg.ShakeArea);
        using (var b = Grab(r))
            if (!Vision.FindShakeButton(Pixels(b), r.Width, r.Height, a.Height / 1080.0, out p)) return false;
        p.Offset(r.Location);
        return buttonKnown = true;
    }

    bool ButtonShowing(Rectangle a) { Point p; return FindButton(a, out p); }

    // Waits for a bite, clicking shake buttons. Also checks that the line stayed out: if the item bar
    // comes back, the cast did not land in water.
    Line Shake()
    {
        Status = "Waiting for a bite";
        Log("Shaking");
        bool nav = cfg.ShakeMode.Equals("Navigation", StringComparison.OrdinalIgnoreCase);
        // UI navigation is assumed to be on already. Its key is a toggle, so pressing it here could turn it off.
        if (nav) Wait(cfg.AfterCastMs);
        long end = clock.ElapsedMilliseconds + cfg.ShakeTimeoutMs, nextAction = 0, lastClick = 0;
        Point last = Point.Empty;
        int seen = 0, clicks = 0;
        // The line needs a moment to land. Shake buttons are clicked from the start.
        long began = clock.ElapsedMilliseconds, landed = began + (nav ? 0 : cfg.AfterCastMs);
        // If this check stops two casts in a row, wait the next one out, in case the item bar is
        // simply always visible in this setup.
        bool testing = hotbarCheck && dryCasts >= 2, watch = hotbarCheck && !testing;
        long nextLook = 0, idleSince = -1;
        bool idleSeen = false;
        while (clock.ElapsedMilliseconds < end)
        {
            var a = Check();
            var s = ReadReel(a);
            seen = s.FishFound && s.BarFound ? seen + 1 : 0;
            if (seen >= 2)
            {
                if (testing && idleSeen) { hotbarCheck = false; Log("Item bar stays visible here, so not using it to check the line"); }
                if (clicks > 0) Log("Clicked " + clicks + (clicks == 1 ? " shake prompt" : " shake prompts"));
                return Line.Bite;
            }

            long now = clock.ElapsedMilliseconds;
            if (seen == 0 && now >= landed && clicks == 0 && now >= nextLook)
            {
                nextLook = now + 200;
                if (!Hotbar(a)) idleSince = -1;
                else if (idleSince < 0) idleSince = now;
                else if (now - idleSince >= 1000) { idleSeen = true; if (watch) return Line.NotInWater; }
            }
            if (seen == 0 && now >= nextAction)
            {
                // Counted from when this one was due, so slow screen reads do not lower the rate.
                int every = nav ? cfg.EnterIntervalMs : cfg.ShakeIntervalMs;
                nextAction = (nav && now - nextAction < every ? nextAction : now) + every;
                if (nav) Tap(0x0D);
                else
                {
                    Point p;
                    bool found = FindButton(a, out p);
                    if (!found && !buttonKnown && now > landed + 3000)
                    {
                        // Perhaps it looks different here: keep a picture, and try the older search.
                        if (!buttonReported) { buttonReported = true; Log("No shake prompt recognised yet"); Snapshot(a, "no-shake-"); }
                        var r = Part(a, new[] { 0.21, 0.08, 0.79, 0.62 });
                        using (var b = Grab(r)) found = Vision.FindShake(Pixels(b), r.Width, r.Height, a.Height / 1080.0, cfg, out p);
                        p.Offset(r.Location);
                    }
                    // Same spot again: only retry after a pause, in case the first click missed.
                    bool same = Math.Abs(p.X - last.X) + Math.Abs(p.Y - last.Y) < 15;
                    if (found && (!same || now - lastClick > 700))
                    {
                        last = p; lastClick = now; clicks++;
                        SetCursorPos(p.X, p.Y);
                        mouse_event(1, 1, 0, 0, UIntPtr.Zero);
                        Thread.Sleep(20);
                        Hold(true);
                        Thread.Sleep(20);
                        Hold(false);
                    }
                }
            }
            Thread.Sleep(5);
        }
        return Line.TimedOut;
    }

    void Reel()
    {
        Status = "Reeling";
        Log("Reeling");
        const double TrackShare = 0.963;    // the reel track fills about this much of ReelArea
        var expected = Array.ConvertAll(cfg.BarWidths, f => f * TrackShare * Part(Check(), cfg.ReelArea).Width);
        var ctl = new ReelController(cfg.Damping, cfg.FishLead, expected);
        double fishSeen = clock.Elapsed.TotalSeconds, anySeen = fishSeen;
        int row = -1, frames = 0, inside = 0;
        var trace = new System.Text.StringBuilder("seconds,fish,barLeft,barRight,hold\r\n");
        while (true)
        {
            var a = Check();
            double t = clock.Elapsed.TotalSeconds;
            var s = ReadReel(a, row);
            if (s.FishFound) { fishSeen = t; row = s.Row; }
            if (s.FishFound || s.BarFound) anySeen = t;
            // An effect may hide the fish for a moment, so only stop early once the bar is gone too.
            // The item bar coming back confirms the end; otherwise allow more time for it to reappear.
            double gone = t - anySeen;
            if ((gone > 0.7 && (gone > 2.5 || Hotbar(a))) || t - fishSeen > 4) break;
            // Let go soon after everything disappears, so a finished reel does not start a new cast.
            Hold(t - anySeen < 0.15 && ctl.Decide(s, t));
            if (s.FishFound && s.BarFound)
            {
                frames++;
                if (s.Fish >= s.BarLeft && s.Fish <= s.BarRight) inside++;
            }
            trace.AppendFormat(System.Globalization.CultureInfo.InvariantCulture, "{0:0.000},{1},{2},{3},{4}\r\n", t,
                s.FishFound ? s.Fish : -1, s.BarFound ? s.BarLeft : -1, s.BarFound ? s.BarRight : -1, mouseHeld ? 1 : 0);
            Thread.Sleep(3);
        }
        Hold(false);
        Save("last-reel.csv", trace);
        if (frames > 0)
        {
            measured++;
            inBarSum += 100.0 * inside / frames;
            if (inside == frames) flawless++;
        }
        if (frames > 0) Log("Fish was inside the bar " + 100 * inside / frames + "% of the time");
    }

    public void Run()
    {
        SetProcessDPIAware();
        try { System.IO.File.Delete(System.IO.Path.Combine(folder, "fisher-log.txt")); }     // this run only
        catch (System.IO.IOException) { }
        Log("Ready. In Roblox: F6 start/pause, F7 snapshot, F8 quit.");
        long startBy = 0;       // waiting for Roblox to come to the front after the Start button
        try
        {
            while (true)
            {
                try
                {
                    if (Running) { FishOnce(); continue; }
                    if (quitRequest || (GetAsyncKeyState(F8) & 0x8000) != 0) return;
                    pauseRequest = false;
                    if (startRequest) { startRequest = false; startBy = clock.ElapsedMilliseconds + 3000; Status = "Switching to Roblox"; }
                    bool key = Pressed(F6, ref f6Was), front = !RobloxArea().IsEmpty;
                    if (front && (key || startBy > 0)) { startBy = 0; Running = true; active.Start(); elapsed.Start(); Status = "Starting"; Log("Started"); }
                    else if (key || (startBy > 0 && clock.ElapsedMilliseconds > startBy))
                    {
                        startBy = 0;
                        Status = "Paused";
                        Log("Click into Roblox first, then press F6.");
                    }
                    if (Pressed(F7, ref f7Was) || snapshotRequest)
                    {
                        var a = RobloxArea();
                        if (!a.IsEmpty) { snapshotRequest = false; Snapshot(a); }
                    }
                    Thread.Sleep(20);
                }
                catch (PauseException) { Pause("Paused. Press F6 in Roblox to continue."); }
                // For example the screen cannot be captured while Windows is locked.
                catch (System.ComponentModel.Win32Exception e) { Pause("Paused, Windows reported: " + e.Message); }
                catch (ExternalException e) { Pause("Paused, Windows reported: " + e.Message); }
            }
        }
        catch (QuitException) { }
        finally { Hold(false); Running = false; active.Stop(); elapsed.Stop(); Status = "Stopped"; Log("Stopped"); }
    }

    void Pause(string why)
    {
        Hold(false);
        Running = false;
        pauseRequest = snapshotRequest = false;
        active.Stop();
        Status = "Paused";
        Log(why);
    }
}