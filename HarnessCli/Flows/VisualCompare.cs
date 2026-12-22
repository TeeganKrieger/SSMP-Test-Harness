using System.Globalization;
using System.IO.Compression;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

// Pure comparing logic of `harness visual-check` (no I/O, no clock): two lists of samples in, findings out. Selftested in VisualSelfTest.cs.

/// <summary>Thresholds. Seconds and world units unless stated otherwise.</summary>
internal sealed class VisualConfig {
    public double DurationSec = 1.5, ParticleSec = 3;
    /// <summary>Samples of the two games at most this far apart can be a pair.</summary>
    public double PairSec = 0.3;
    /// <summary>A difference not seen for longer than this starts again.</summary>
    public double GapSec = 1.2;
    public double SettleSec = 2;
    public double PosTol = 1.0, SpeedFactor = 0.35, SpeedCap = 30, ZTol = 1.0, AlphaTol = 0.25, ScaleRatio = 1.3, Inset = 0.5;
    /// <summary>Same object (history of one side, or one lasting difference) if it moved at most this far between two samples.</summary>
    public double TrackDist = 6;
    public double AnimSec = 1.0, FadeMax = 0.05;
    /// <summary>Cameras closer than this count as the same view (images are compared).</summary>
    public double ViewDist = 0.2;
    /// <summary>A tile differs when the mean difference of its cells (luminance 0..255) is above this.</summary>
    public double TileTol = 18;
    public double HeroRadius = 2.5;
}

/// <summary>One lasting difference.</summary>
internal sealed class VisualFinding {
    public string Kind = "", Key = "", Scene = "", Detail = "";
    public double X, Y;
    public long FirstMs, LastMs;
    public int Samples;
    /// <summary>Indexes (host, client) of the pair in the middle of the difference, for the picture.</summary>
    public int PairA = -1, PairB = -1;
    public List<int> Tiles = new();
    public string? Ignored;
    public string? Picture;
    public double Seconds => (LastMs - FirstMs) / 1000.0;
}

internal sealed class VisualResult {
    public List<VisualFinding> Findings = new(), Ignored = new();
    public int SamplesA, SamplesB, Pairs, Compared, ImageCompared, CappedPairs, ShortDifferences;
    /// <summary>Why pairs were not compared.</summary>
    public SortedDictionary<string, int> Skipped = new(StringComparer.Ordinal);
}

internal static class VisualCompare {
    internal const int ImgW = 320, ImgH = 180, TilesX = 16, TilesY = 9, Cell = 4;

    private sealed record State(double Speed, long FirstSeen, long? LastChange);

    private sealed record Diff(string Kind, string Key, double X, double Y, string Detail);

    private sealed class Track {
        public required Diff Last;
        public long FirstMs, LastMs;
        public readonly List<(int a, int b)> Pairs = new();
    }

    private static string F(double d) => d.ToString("0.##", CultureInfo.InvariantCulture);

    public static VisualResult Run(IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b, VisualConfig cfg) {
        var res = new VisualResult { SamplesA = a.Count, SamplesB = b.Count };
        var sa = History(a, cfg);
        var sb = History(b, cfg);
        var settledA = Settled(a, cfg);
        var settledB = Settled(b, cfg);
        var open = new List<Track>();
        var done = new List<Track>();
        var tiles = new Track?[TilesX * TilesY];
        var tileDone = new List<(int tile, Track t)>();
        var bi = 0;
        for (var i = 0; i < a.Count; i++) {
            var s = a[i];
            var window = (long) (cfg.PairSec * 1000);
            while (bi < b.Count && b[bi].t < s.t - window) bi++;
            var best = -1;
            List<Diff>? bestDiffs = null;
            string? why = null;
            for (var j = bi; j < b.Count && b[j].t <= s.t + window; j++) {
                var reason = Gate(s, b[j], settledA[i], settledB[j], cfg);
                if (reason != null) { why ??= reason; continue; }
                var d = Items(s, b[j], sa[i], sb[j], cfg);
                if (bestDiffs == null || d.Count < bestDiffs.Count || (d.Count == bestDiffs.Count && Math.Abs(b[j].t - s.t) < Math.Abs(b[best].t - s.t))) { best = j; bestDiffs = d; }
            }

            if (bestDiffs == null) {
                Count(res.Skipped, why ?? "no sample of the other game within " + F(cfg.PairSec) + " s");
                continue;
            }

            res.Pairs++;
            res.Compared++;
            if (s.capped || b[best].capped) res.CappedPairs++;
            var taken = new HashSet<Track>();
            foreach (var d in bestDiffs) {
                Track? tr = null;
                var near = double.MaxValue;
                foreach (var t in open) {
                    if (taken.Contains(t) || t.Last.Kind != d.Kind || t.Last.Key != d.Key || s.t - t.LastMs > cfg.GapSec * 1000) continue;
                    var dist = Math.Sqrt(Sq(t.Last.X - d.X) + Sq(t.Last.Y - d.Y));
                    if (dist <= cfg.TrackDist && dist < near) { near = dist; tr = t; }
                }

                if (tr == null) open.Add(tr = new Track { Last = d, FirstMs = s.t });
                tr.Last = d;
                tr.LastMs = s.t;
                tr.Pairs.Add((i, best));
                taken.Add(tr);
            }

            for (var k = open.Count - 1; k >= 0; k--) {
                if (s.t - open[k].LastMs <= cfg.GapSec * 1000) continue;
                done.Add(open[k]);
                open.RemoveAt(k);
            }

            var bad = BadTiles(s, b[best], cfg);
            if (bad == null) continue;
            res.ImageCompared++;
            for (var n = 0; n < tiles.Length; n++) {
                var t = tiles[n];
                if (t != null && s.t - t.LastMs > cfg.GapSec * 1000) { tileDone.Add((n, t)); tiles[n] = t = null; }
                if (bad[n] is not { } v) continue;
                if (v <= cfg.TileTol) {
                    if (t != null) { tileDone.Add((n, t)); tiles[n] = null; }
                    continue;
                }

                if (t == null) tiles[n] = t = new Track { Last = new Diff("tiles", "tile", 0, 0, ""), FirstMs = s.t };
                t.LastMs = s.t;
                t.Pairs.Add((i, best));
            }
        }

        done.AddRange(open);
        for (var n = 0; n < tiles.Length; n++) if (tiles[n] is { } t) tileDone.Add((n, t));
        foreach (var t in done) {
            var need = t.Last.Kind.StartsWith("particles", StringComparison.Ordinal) ? cfg.ParticleSec : cfg.DurationSec;
            if ((t.LastMs - t.FirstMs) / 1000.0 < need - 0.05) { res.ShortDifferences++; continue; }
            var mid = t.Pairs[t.Pairs.Count / 2];
            res.Findings.Add(new VisualFinding {
                Kind = t.Last.Kind, Key = t.Last.Key, Scene = a[mid.a].scene, Detail = t.Last.Detail, X = t.Last.X, Y = t.Last.Y,
                FirstMs = t.FirstMs, LastMs = t.LastMs, Samples = t.Pairs.Count, PairA = mid.a, PairB = mid.b
            });
        }

        TileFindings(res, tileDone, a, cfg);
        res.Findings = res.Findings.OrderBy(f => f.FirstMs).ThenBy(f => f.Key, StringComparer.Ordinal).ThenBy(f => f.Kind, StringComparer.Ordinal).ToList();
        return res;
    }

    /// <summary>Moves findings that a recording of the same rooms at rest also has into the (always listed) ignored section.</summary>
    public static void ApplyBaseline(VisualResult res, VisualResult baseline, string name, VisualConfig cfg) {
        foreach (var f in res.Findings.ToList()) {
            var hit = baseline.Findings.Any(g => g.Scene == f.Scene && g.Kind == f.Kind && g.Key == f.Key &&
                (f.Kind == "tiles" ? g.Tiles.Intersect(f.Tiles).Count() * 2 >= f.Tiles.Count : Math.Sqrt(Sq(g.X - f.X) + Sq(g.Y - f.Y)) <= cfg.TrackDist));
            if (!hit) continue;
            f.Ignored = "also in the baseline " + name;
            res.Findings.Remove(f);
            res.Ignored.Add(f);
        }
    }

    private static void TileFindings(VisualResult res, List<(int tile, Track t)> done, IReadOnlyList<VisualSample> a, VisualConfig cfg) {
        var lasting = done.Where(d => (d.t.LastMs - d.t.FirstMs) / 1000.0 >= cfg.DurationSec - 0.05).OrderBy(d => d.t.FirstMs).ThenBy(d => d.tile).ToList();
        var used = new bool[lasting.Count];
        for (var i = 0; i < lasting.Count; i++) {
            if (used[i]) continue;
            // neighbouring tiles that differ at the same time are one finding
            var group = new List<int> { i };
            used[i] = true;
            for (var g = 0; g < group.Count; g++) {
                var (tile, t) = lasting[group[g]];
                for (var j = 0; j < lasting.Count; j++) {
                    if (used[j]) continue;
                    var (other, u) = lasting[j];
                    var next = Math.Abs(tile % TilesX - other % TilesX) <= 1 && Math.Abs(tile / TilesX - other / TilesX) <= 1;
                    if (!next || u.FirstMs > t.LastMs || u.LastMs < t.FirstMs) continue;
                    used[j] = true;
                    group.Add(j);
                }
            }

            var members = group.Select(g => lasting[g]).ToList();
            var longest = members.OrderByDescending(m => m.t.LastMs - m.t.FirstMs).First().t;
            var mid = longest.Pairs[longest.Pairs.Count / 2];
            var nums = members.Select(m => m.tile).Distinct().OrderBy(n => n).ToList();
            res.Findings.Add(new VisualFinding {
                Kind = "tiles", Key = "image", Scene = a[mid.a].scene, Tiles = nums,
                // column,row from the top left of the picture
                Detail = $"{nums.Count} image tile(s) differ, column,row: " + string.Join(" ", nums.Select(n => $"{n % TilesX},{TilesY - 1 - n / TilesX}")),
                FirstMs = members.Min(m => m.t.FirstMs), LastMs = members.Max(m => m.t.LastMs), Samples = longest.Pairs.Count, PairA = mid.a, PairB = mid.b
            });
        }
    }

    private static double Sq(double d) => d * d;

    private static void Count(IDictionary<string, int> d, string k) => d[k] = d.TryGetValue(k, out var n) ? n + 1 : 1;

    private static bool[] Settled(IReadOnlyList<VisualSample> list, VisualConfig cfg) {
        var res = new bool[list.Count];
        // the first scene of a recording was there before it started: nothing to wait for
        var since = long.MinValue / 2;
        for (var i = 0; i < list.Count; i++) {
            if (i > 0 && list[i].scene != list[i - 1].scene) since = list[i].t;
            res[i] = list[i].t - since >= cfg.SettleSec * 1000;
        }

        return res;
    }

    internal static string? Gate(VisualSample a, VisualSample b, bool settledA, bool settledB, VisualConfig cfg) {
        if (a.scene != b.scene) return "different scenes";
        if (a.gameState != "PLAYING" || b.gameState != "PLAYING") return "not in play (menu, pause, cutscene, load)";
        if (a.transition || b.transition) return "scene transition";
        if (a.fade > cfg.FadeMax || b.fade > cfg.FadeMax) return "screen fade";
        if (!a.heroControl || !b.heroControl) return "a hero is not controllable (cutscene, dialogue, hit)";
        if (!settledA || !settledB) return "scene just entered";
        return null;
    }

    /// <summary>Per sample and item: how fast it moves and when its picture last changed, followed by key and nearest position.</summary>
    private static List<Dictionary<VisualItem, State>> History(IReadOnlyList<VisualSample> list, VisualConfig cfg) {
        var res = new List<Dictionary<VisualItem, State>>(list.Count);
        for (var i = 0; i < list.Count; i++) {
            var cur = new Dictionary<VisualItem, State>(ReferenceEqualityComparer.Instance);
            var prev = i > 0 && list[i - 1].scene == list[i].scene && list[i].t - list[i - 1].t <= cfg.GapSec * 1000 ? list[i - 1] : null;
            var matched = prev == null ? [] : Match(list[i].items, prev.items, cfg.TrackDist);
            foreach (var it in list[i].items) cur[it] = new State(0, list[i].t, null);
            foreach (var (now, before) in matched) {
                if (now == null || before == null) continue;
                var p = res[i - 1][before];
                var dt = (list[i].t - prev!.t) / 1000.0;
                var speed = dt > 0.05 ? Math.Min(cfg.SpeedCap, Math.Sqrt(Sq(now.x - before.x) + Sq(now.y - before.y)) / dt) : p.Speed;
                cur[now] = new State(speed, p.FirstSeen, Picture(now) != Picture(before) ? list[i].t : p.LastChange);
            }

            res.Add(cur);
        }

        return res;
    }

    private static string Picture(VisualItem i) => $"{i.sprite}|{i.clip}|{i.frame}";

    /// <summary>Pairs items of equal key and kind, nearest first; leftovers come with a null partner.</summary>
    private static List<(VisualItem? a, VisualItem? b)> Match(IEnumerable<VisualItem> a, IEnumerable<VisualItem> b, double maxDist = double.MaxValue) {
        var res = new List<(VisualItem?, VisualItem?)>();
        var others = b.GroupBy(i => i.kind + "\n" + i.key).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var g in a.GroupBy(i => i.kind + "\n" + i.key)) {
            var mine = g.ToList();
            var theirs = others.TryGetValue(g.Key, out var l) ? l : new List<VisualItem>();
            others.Remove(g.Key);
            var cand = new List<(double d, int i, int j)>();
            for (var i = 0; i < mine.Count; i++)
                for (var j = 0; j < theirs.Count; j++) {
                    var d = Math.Sqrt(Sq(mine[i].x - theirs[j].x) + Sq(mine[i].y - theirs[j].y) + Sq(mine[i].z - theirs[j].z));
                    if (d <= maxDist) cand.Add((d, i, j));
                }

            var usedA = new bool[mine.Count];
            var usedB = new bool[theirs.Count];
            foreach (var (_, i, j) in cand.OrderBy(c => c.d)) {
                if (usedA[i] || usedB[j]) continue;
                usedA[i] = usedB[j] = true;
                res.Add((mine[i], theirs[j]));
            }

            for (var i = 0; i < mine.Count; i++) if (!usedA[i]) res.Add((mine[i], null));
            for (var j = 0; j < theirs.Count; j++) if (!usedB[j]) res.Add((null, theirs[j]));
        }

        foreach (var l in others.Values) res.AddRange(l.Select(i => ((VisualItem?) null, (VisualItem?) i)));
        return res;
    }

    private static List<Diff> Items(VisualSample a, VisualSample b, Dictionary<VisualItem, State> sa, Dictionary<VisualItem, State> sb, VisualConfig cfg) {
        var res = new List<Diff>();
        bool Both(VisualItem i) => VisualView.Contains(a, i.cx, i.cy, i.z, -cfg.Inset) && VisualView.Contains(b, i.cx, i.cy, i.z, -cfg.Inset);
        var capped = a.capped || b.capped;
        foreach (var (h, c) in Match(a.items, b.items)) {
            if (h == null || c == null) {
                var one = (h ?? c)!;
                // with a capped list an absent item proves nothing; a fully transparent one is as good as absent
                if (capped || one.a < 0.05 || !Both(one)) continue;
                var where = $"at ({F(one.x)}, {F(one.y)}, z {F(one.z)}){(one.sprite != null ? " sprite " + one.sprite : "")}";
                var kind = (one.kind == "p" ? "particles-" : "") + (h != null ? "missing" : "extra");
                res.Add(new(kind, one.key, one.x, one.y, h != null ? $"on the host {where}, not on the client" : $"on the client {where}, not on the host"));
                continue;
            }

            if (h.kind == "p" || (!Both(h) && !Both(c))) continue;
            var x = sa[h];
            var y = sb[c];
            var allow = cfg.PosTol + cfg.SpeedFactor * Math.Max(x.Speed, y.Speed);
            var dist = Math.Sqrt(Sq(h.x - c.x) + Sq(h.y - c.y));
            if (dist > allow) res.Add(new("elsewhere", h.key, h.x, h.y, $"host ({F(h.x)}, {F(h.y)}), client ({F(c.x)}, {F(c.y)}), {F(dist)} apart"));
            if (Math.Abs(h.z - c.z) > cfg.ZTol) res.Add(new("z", h.key, h.x, h.y, $"z host {F(h.z)}, client {F(c.z)}"));
            if (Math.Abs(h.a - c.a) > cfg.AlphaTol) res.Add(new("alpha", h.key, h.x, h.y, $"alpha host {F(h.a)}, client {F(c.a)}"));
            if (Math.Sign(h.sx) != Math.Sign(c.sx) || Math.Sign(h.sy) != Math.Sign(c.sy)) res.Add(new("flip", h.key, h.x, h.y, $"facing: host scale ({F(h.sx)}, {F(h.sy)}), client ({F(c.sx)}, {F(c.sy)})"));
            else if (Ratio(h.sx, c.sx) > cfg.ScaleRatio || Ratio(h.sy, c.sy) > cfg.ScaleRatio) res.Add(new("scale", h.key, h.x, h.y, $"scale host ({F(h.sx)}, {F(h.sy)}), client ({F(c.sx)}, {F(c.sy)})"));
            // Animation phases differ between games, so frames are never compared directly
            var still = (long) (cfg.AnimSec * 1000);
            bool Still(State s, long t) => t - (s.LastChange ?? s.FirstSeen) >= still;
            bool Moving(State s, long t) => s.LastChange is { } l && t - l < still;
            if (Still(x, a.t) && Moving(y, b.t)) res.Add(new("frozen", h.key, h.x, h.y, $"animation stands on the host ({Picture(h)}), runs on the client"));
            else if (Still(y, b.t) && Moving(x, a.t)) res.Add(new("frozen", h.key, h.x, h.y, $"animation stands on the client ({Picture(c)}), runs on the host"));
            // an animator clip whose loop matches the sample rate looks still: only its name counts, never the frame
            else if (Still(x, a.t) && Still(y, b.t) && (h.clip != c.clip || (h.clip == null && h.sprite != c.sprite))) res.Add(new("sprite", h.key, h.x, h.y, $"host shows {Picture(h)}, client {Picture(c)}"));
        }

        return res;
    }

    private static double Ratio(double a, double b) {
        double x = Math.Abs(a), y = Math.Abs(b);
        return Math.Min(x, y) < 0.01 ? (Math.Max(x, y) < 0.01 ? 1 : double.MaxValue) : Math.Max(x, y) / Math.Min(x, y);
    }

    internal static bool SameView(VisualSample a, VisualSample b, VisualConfig cfg) =>
        Math.Abs(a.camX - b.camX) <= cfg.ViewDist && Math.Abs(a.camY - b.camY) <= cfg.ViewDist && Math.Abs(a.camZ - b.camZ) <= cfg.ViewDist &&
        Math.Abs(a.fov - b.fov) <= 0.2 && Math.Abs(a.aspect - b.aspect) <= 0.02;

    internal static byte[] Pack(byte[] rgb) {
        using var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Fastest, true)) z.Write(rgb);
        return ms.ToArray();
    }

    internal static byte[]? Rgb(VisualSample s) {
        if (s.img == null || s.imgW != ImgW || s.imgH != ImgH) return null;
        using var z = new DeflateStream(new MemoryStream(Convert.FromBase64String(s.img)), CompressionMode.Decompress);
        var buf = new byte[ImgW * ImgH * 3];
        z.ReadExactly(buf);
        return buf;
    }

    /// <summary>Per tile the mean difference; null entry = masked (a hero is there); null result = the images cannot be compared.</summary>
    private static double?[]? BadTiles(VisualSample a, VisualSample b, VisualConfig cfg) {
        if (a.img == null || b.img == null || !SameView(a, b, cfg)) return null;
        var x = Rgb(a);
        var y = Rgb(b);
        if (x == null || y == null) return null;
        const int cw = ImgW / Cell, ch = ImgH / Cell, per = cw / TilesX;
        var res = new double?[TilesX * TilesY];
        var sum = new double[res.Length];
        for (var cy = 0; cy < ch; cy++)
            for (var cx = 0; cx < cw; cx++) {
                double d = 0;
                for (var py = cy * Cell; py < (cy + 1) * Cell; py++)
                    for (var px = cx * Cell; px < (cx + 1) * Cell; px++) {
                        var o = (py * ImgW + px) * 3;
                        d += 0.299 * (x[o] - y[o]) + 0.587 * (x[o + 1] - y[o + 1]) + 0.114 * (x[o + 2] - y[o + 2]);
                    }

                sum[cy / per * TilesX + cx / per] += Math.Abs(d / (Cell * Cell));
            }

        for (var n = 0; n < res.Length; n++) res[n] = sum[n] / (per * per);
        foreach (var s in new[] { a, b }) {
            if (!VisualView.Half(s, 0, out var hw, out var hh)) continue;
            foreach (var h in s.heroes) {
                int Tile(double world, double cam, double half, int n) => (int) Math.Floor(((world - cam) / half + 1) / 2 * n);
                for (var ty = Math.Max(0, Tile(h.y - cfg.HeroRadius, s.camY, hh, TilesY)); ty <= Math.Min(TilesY - 1, Tile(h.y + cfg.HeroRadius, s.camY, hh, TilesY)); ty++)
                    for (var tx = Math.Max(0, Tile(h.x - cfg.HeroRadius, s.camX, hw, TilesX)); tx <= Math.Min(TilesX - 1, Tile(h.x + cfg.HeroRadius, s.camX, hw, TilesX)); tx++)
                        res[ty * TilesX + tx] = null;
            }
        }

        return res;
    }
}
