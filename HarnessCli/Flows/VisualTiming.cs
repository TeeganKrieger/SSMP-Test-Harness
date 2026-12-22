using System.Text.RegularExpressions;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// Short things that show on both sides but at another time or place (rocks falling a second apart): single differences are too short for the pair
/// comparison. Per object the appearances on each side are listed (start, place), matched by place and time, and the kind is reported once when
/// enough of them are off or have no partner. Sprites only: particles land at random places.
/// </summary>
internal static class VisualTiming {
    internal sealed class Appearance {
        public required string Scene;
        public required VisualItem First;
        public readonly List<(long t, double x, double y)> Path = new();
        public int Sample;
        /// <summary>Estimated start: halfway between the last sample without it and the first with it.</summary>
        public long Start;
        public bool Falls => Path.Count > 1 && Path[0].y - Path[^1].y > 0.5;
    }

    private static readonly Regex Number = new(@" \(\d+\)", RegexOptions.Compiled);

    /// <summary>The last two names without the copy numbers: pooled objects and random variants are one kind.</summary>
    internal static string Kind(string key) {
        var parts = Number.Replace(key, "").Split('/');
        return parts.Length <= 2 ? string.Join("/", parts) : parts[^2] + "/" + parts[^1];
    }

    private static double Sq(double d) => d * d;

    private static Dictionary<(string scene, string kind), List<Appearance>> Appearances(IReadOnlyList<VisualSample> list, long start, long end, VisualConfig cfg) {
        var res = new Dictionary<(string, string), List<Appearance>>();
        for (var i = 0; i < list.Count; i++) {
            var s = list[i];
            if (s.t < start || s.t > end || s.gameState != "PLAYING" || s.transition || s.fade > cfg.FadeMax) continue;
            var taken = new HashSet<Appearance>();
            var before = i > 0 && s.t - list[i - 1].t <= cfg.GapSec * 1000 ? list[i - 1].t : s.t;
            foreach (var it in s.items) {
                if (it.kind != "s" || it.a < 0.05 || it.key.StartsWith("_GameCameras/", StringComparison.Ordinal)) continue;
                var id = (s.scene, Kind(it.key));
                if (res.TryGetValue(id, out var seen) && taken.Any(p => seen.Contains(p) && Math.Abs(p.Path[^1].x - it.x) <= cfg.PlaceTol && Math.Abs(p.Path[^1].y - it.y) <= cfg.PlaceTol)) continue;
                if (!res.TryGetValue(id, out var all)) res[id] = all = new List<Appearance>();
                // the same object goes on: seen just before, about the same x, not risen
                var cur = all.Where(p => !taken.Contains(p) && s.t - p.Path[^1].t <= cfg.GapSec * 1000 && Math.Abs(p.Path[^1].x - it.x) <= cfg.PlaceTol && Math.Abs(p.Path[^1].y - it.y) <= cfg.FallStep)
                    .MinBy(p => Sq(p.Path[^1].x - it.x) + Sq(p.Path[^1].y - it.y));
                if (cur == null) all.Add(cur = new Appearance { Scene = s.scene, First = it, Sample = i, Start = (before + s.t) / 2 });
                cur.Path.Add((s.t, it.x, it.y));
                taken.Add(cur);
            }
        }

        return res;
    }

    /// <summary>Did it come and go in view? What scrolls in or out of the picture, or is there when the recording starts or stops, has no start of its own.</summary>
    private static bool AppearsAndGoes(IReadOnlyList<VisualSample> list, Appearance p, VisualConfig cfg) {
        var last = p.Sample;
        while (last + 1 < list.Count && list[last].t < p.Path[^1].t) last++;
        if (p.Sample == 0 || last + 1 >= list.Count) return false;
        VisualSample before = list[p.Sample - 1], after = list[last + 1];
        var (_, x, y) = p.Path[^1];
        return before.scene == p.Scene && after.scene == p.Scene && VisualView.Contains(before, p.First.cx, p.First.cy, p.First.z, -cfg.Inset) &&
               VisualView.Contains(after, x, y, p.First.z, -cfg.Inset);
    }

    /// <summary>When the falling object passed height y, by straight lines between the samples.</summary>
    private static double Passes(Appearance a, double y) {
        for (var k = 1; k < a.Path.Count; k++) {
            var (p, q) = (a.Path[k - 1], a.Path[k]);
            if (p.y >= y && q.y <= y && p.y > q.y) return p.t + (q.t - p.t) * (p.y - y) / (p.y - q.y);
        }

        return a.Path[0].t;
    }

    /// <summary>Seconds b is later than a; from the fall where both fall through a common height (finer than the sample interval).</summary>
    private static double Later(Appearance a, Appearance b) {
        if (a.Falls && b.Falls) {
            double top = Math.Min(a.Path[0].y, b.Path[0].y), bottom = Math.Max(a.Path[^1].y, b.Path[^1].y);
            if (top - bottom > 0.3) return (Passes(b, (top + bottom) / 2) - Passes(a, (top + bottom) / 2)) / 1000.0;
        }

        return (b.Start - a.Start) / 1000.0;
    }

    /// <summary>For things that fall only x is the place: a single sample catches them at any height.</summary>
    private static double Apart(Appearance a, Appearance b, bool falling) =>
        falling ? Math.Abs(a.First.x - b.First.x) : Math.Sqrt(Sq(a.First.x - b.First.x) + Sq(a.First.y - b.First.y));

    private static double Median(List<double> v) => v.Count == 0 ? 0 : v.OrderBy(x => x).ElementAt(v.Count / 2);

    private static double HeroesApart(VisualSample s) {
        var me = s.heroes.FirstOrDefault(h => h.name == "local");
        return me == null ? 0 : s.heroes.Where(h => h != me).Select(h => Math.Sqrt(Sq(h.x - me.x) + Sq(h.y - me.y))).DefaultIfEmpty(0).Max();
    }

    public static void Find(VisualResult res, IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b, VisualConfig cfg) {
        if (a.Count == 0 || b.Count == 0) return;
        long start = Math.Max(a[0].t, b[0].t), end = Math.Min(a[^1].t, b[^1].t);
        var mine = Appearances(a, start, end, cfg);
        var theirs = Appearances(b, start, end, cfg);

        // was the other game there to see it?
        static int Seen(IReadOnlyList<VisualSample> other, Appearance p, VisualConfig cfg) {
            for (var k = 0; k < other.Count; k++) {
                var o = other[k];
                if (o.t < p.Path[0].t - cfg.PairSec * 1000 || o.scene != p.Scene || o.gameState != "PLAYING" || o.transition || o.capped) continue;
                if (o.t > p.Path[^1].t + cfg.PairSec * 1000) break;
                if (VisualView.Contains(o, p.First.cx, p.First.cy, p.First.z, -cfg.Inset)) return k;
            }

            return -1;
        }

        // personal effects happen at the hero who makes them; what lasts is left to the pair comparison
        bool Judged(IReadOnlyList<VisualSample> list, Appearance p) =>
            p.Path[^1].t - p.Path[0].t <= cfg.ShortSec * 1000 && AppearsAndGoes(list, p, cfg) && !list[p.Sample].heroes.Any(h => Math.Sqrt(Sq(h.x - p.First.x) + Sq(h.y - p.First.y)) <= cfg.OwnDist);

        var found = new List<(string scene, string kind, List<(Appearance? host, Appearance? client, double later, double apart, bool far, int partner)> off, int total)>();
        foreach (var (id, hosts) in mine) {
            if (!theirs.TryGetValue(id, out var clients)) continue; // never on one side: the one-sided rule
            var falls = hosts.Concat(clients).Any(p => p.Falls);
            var cand = new List<(int elsewhere, double dt, int i, int j)>();
            for (var i = 0; i < hosts.Count; i++)
                for (var j = 0; j < clients.Count; j++) {
                    var dt = Math.Abs(Later(hosts[i], clients[j]));
                    if (dt <= cfg.MatchSec) cand.Add((Apart(hosts[i], clients[j], falls) > cfg.PlaceTol ? 1 : 0, dt, i, j));
                }

            var partnerOf = new Dictionary<int, int>();
            var used = new HashSet<int>();
            foreach (var (_, _, i, j) in cand.OrderBy(c => c.elsewhere).ThenBy(c => c.dt)) {
                if (partnerOf.ContainsKey(i) || !used.Add(j)) continue;
                partnerOf[i] = j;
            }

            var off = new List<(Appearance?, Appearance?, double, double, bool, int)>();
            var total = 0;
            var matched = 0;
            for (var i = 0; i < hosts.Count; i++) {
                var h = hosts[i];
                if (!Judged(a, h)) continue;
                var far = HeroesApart(a[h.Sample]) > cfg.HeroesFar;
                if (partnerOf.TryGetValue(i, out var j)) {
                    total++;
                    matched++;
                    var later = Later(h, clients[j]);
                    var apart = Apart(h, clients[j], falls);
                    if (Math.Abs(later) > cfg.TimeTol || apart > cfg.PlaceTol) off.Add((h, clients[j], later, apart, far, clients[j].Sample));
                } else if (Seen(b, h, cfg) is var k and >= 0) {
                    total++;
                    off.Add((h, null, 0, 0, far, k));
                }
            }

            for (var j = 0; j < clients.Count; j++) {
                var c = clients[j];
                if (used.Contains(j) || !Judged(b, c) || Seen(a, c, cfg) is not (var k and >= 0)) continue;
                total++;
                off.Add((null, c, 0, 0, HeroesApart(b[c.Sample]) > cfg.HeroesFar, k));
            }

            // a few odd ones among many are sampling chance; with no partner anywhere it is another object, not a timing
            if (off.Count >= cfg.Episodes && off.Count >= cfg.OffShare * total && matched > 0) found.Add((id.scene, id.kind, off, total));
        }

        // one finding per owning object: the first name of the key
        foreach (var g in found.GroupBy(f => (f.scene, root: Root(f.off[0].host?.First.key ?? f.off[0].client!.First.key)))) {
            var parts = g.OrderByDescending(f => f.off.Count).ToList();
            var main = parts[0];
            var both = parts.SelectMany(f => f.off).Where(o => o.host != null && o.client != null).ToList();
            var times = both.Select(o => Math.Abs(o.later)).Where(d => d > cfg.TimeTol).ToList();
            var places = both.Select(o => o.apart).Where(d => d > cfg.PlaceTol).ToList();
            var alone = parts.Sum(f => f.off.Count(o => o.host == null || o.client == null));
            var say = new List<string>();
            if (times.Count > 0)
                say.Add($"{times.Count} at another time (typically {F(Median(times))} s, at most {F(times.Max())} s; client later in {both.Count(o => o.later > cfg.TimeTol)}, host in {both.Count(o => o.later < -cfg.TimeTol)})");
            if (places.Count > 0) say.Add($"{places.Count} at another place (typically {F(Median(places))} units, at most {F(places.Max())})");
            if (alone > 0) say.Add($"{alone} without a partner");
            var farOnes = parts.SelectMany(f => f.off).Where(o => o.far).ToList();
            if (farOnes.Count > 0)
                say.Add($"while the heroes were far apart: {farOnes.Count} of these, {farOnes.Count(o => o.apart > cfg.PlaceTol)} at another place");
            var first = main.off.OrderBy(o => (o.host ?? o.client)!.Start).First();
            var item = (first.host ?? first.client)!.First;
            var spans = main.off.Select(o => (o.host ?? o.client)!).Select(p => (from: p.Path[0].t, to: p.Path[^1].t)).OrderBy(s => s.from).ToList();
            res.Findings.Add(new VisualFinding {
                Kind = "out-of-step", Scene = g.Key.scene, Key = g.Key.root, X = item.x, Y = item.y, Scenery = VisualCompare.IsScenery(item),
                Detail = $"{main.off.Count} of {main.total} appearances of {main.kind} are off: {string.Join("; ", say)}. Also: {string.Join(", ", parts.Skip(1).Select(p => $"{p.kind} {p.off.Count} of {p.total}"))}".Replace(". Also: .", ".").TrimEnd().TrimEnd(':'),
                Members = [(item.key, item.x, item.y)], FirstMs = spans[0].from, LastMs = spans[^1].to, Spans = spans, Samples = main.off.Count,
                PairA = first.host?.Sample ?? first.partner, PairB = first.client?.Sample ?? first.partner
            });
        }
    }

    private static string Root(string key) {
        var i = key.IndexOf('/');
        return i < 0 ? key : key[..i];
    }

    private static string F(double d) => d.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
}
