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
        /// <summary>Caught in two samples or more. What is shorter than about two sampling gaps either game can miss, or catch another one of.</summary>
        public bool Lasts => Path.Count > 1;
        /// <summary>The activation log's line; then start, place and length are exact.</summary>
        public VisualEvent? Event;
    }

    private static readonly Regex Number = new(@" \(\d+\)", RegexOptions.Compiled);

    /// <summary>The last two names without the copy numbers: pooled objects and random variants are one kind.</summary>
    internal static string Kind(string key) {
        var parts = Number.Replace(key, "").Split('/');
        return parts.Length <= 2 ? string.Join("/", parts) : parts[^2] + "/" + parts[^1];
    }

    private static double Sq(double d) => d * d;

    /// <summary>What the players' own nails leave where they hit; each game shows its own player's.</summary>
    private static readonly Regex OwnEffect = new(@"Slash Impact|Strike Nail|Nail Strike|Slash Effect|Hit Flash|Black Hit|Nail Imp", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Light and haze that belong to something else; the thing itself is judged under its own name.</summary>
    private static readonly Regex Glow = new(@"(^|/)[^/]*(Haze|Vignette|Light|Glow)[^/]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Players' own effects and light or haze parts: nothing to compare.</summary>
    internal static bool Personal(string key) => OwnEffect.IsMatch(key) || Glow.IsMatch(key);

    /// <summary>Shown at one place over and over in quick succession (looping or random flicker): which one is on at a moment is nobody's business.</summary>
    private static bool Churns(Appearance p, List<Appearance> all, VisualConfig cfg) {
        var here = all.Where(o => o.Scene == p.Scene && Math.Abs(o.First.x - p.First.x) <= 0.2 && Math.Abs(o.First.y - p.First.y) <= 0.2).Select(o => o.Start).OrderBy(t => t).ToList();
        if (here.Count < cfg.ChurnTimes) return false;
        var gaps = here.Skip(1).Zip(here, (b, a) => (b - a) / 1000.0).OrderBy(g => g).ToList();
        return gaps[gaps.Count / 2] <= cfg.ChurnSec;
    }

    /// <summary>So many of one kind at once that no telling which is whose partner.</summary>
    private static bool Swarms(List<Appearance> all, VisualConfig cfg) =>
        all.SelectMany(p => p.Path.Select(q => (p.Scene, q.t))).GroupBy(x => x).Any(g => g.Count() > cfg.Swarm);

    /// <summary>How far a mover gets between two samples: its first sighting is that uncertain.</summary>
    private static double Reach(Appearance p) {
        var most = 0.0;
        for (var k = 1; k < Math.Min(3, p.Path.Count) && !p.Falls; k++)
            most = Math.Max(most, Math.Sqrt(Sq(p.Path[k].x - p.Path[k - 1].x) + Sq(p.Path[k].y - p.Path[k - 1].y)) / Math.Max(0.1, (p.Path[k].t - p.Path[k - 1].t) / 1000.0));
        return Math.Min(10, most * 0.5);
    }

    /// <summary>A synced entity itself: it is there all along and the pair comparison follows it; its effects are judged here.</summary>
    private static bool Body(string key) => key.StartsWith("entity:", StringComparison.Ordinal) && key.IndexOf('/') < 0;

    /// <summary>Per sample: since when this game has been in this room and in play without a break.</summary>
    private static long[] RoomSince(IReadOnlyList<VisualSample> list, VisualConfig cfg) {
        var res = new long[list.Count];
        var since = long.MaxValue;
        for (var i = 0; i < list.Count; i++) {
            var s = list[i];
            if (s.gameState != "PLAYING" || s.transition || s.fade > cfg.FadeMax) since = long.MaxValue;
            else if (since == long.MaxValue || list[i - 1].scene != s.scene) since = s.t;
            res[i] = since;
        }

        return res;
    }

    /// <summary>The other game's room start at time t, long.MaxValue when it was not in that room then.</summary>
    private static long SinceAt(IReadOnlyList<VisualSample> list, long[] since, string scene, long t, VisualConfig cfg) {
        var best = -1;
        for (var k = 0; k < list.Count && list[k].t <= t + cfg.PairSec * 1000; k++)
            if (best < 0 || Math.Abs(list[k].t - t) < Math.Abs(list[best].t - t)) best = k;
        return best < 0 || list[best].scene != scene || Math.Abs(list[best].t - t) > cfg.GapSec * 1000 ? long.MaxValue : since[best];
    }

    private static Dictionary<(string scene, string kind), List<Appearance>> Appearances(IReadOnlyList<VisualSample> list, long start, long end, VisualConfig cfg) {
        var res = new Dictionary<(string, string), List<Appearance>>();
        for (var i = 0; i < list.Count; i++) {
            var s = list[i];
            if (s.t < start || s.t > end || s.gameState != "PLAYING" || s.transition || s.fade > cfg.FadeMax) continue;
            var taken = new HashSet<Appearance>();
            var before = i > 0 && s.t - list[i - 1].t <= cfg.GapSec * 1000 ? list[i - 1].t : s.t;
            foreach (var it in s.items) {
                if (it.kind != "s" || it.a < 0.05 || it.key.StartsWith("_GameCameras/", StringComparison.Ordinal) || OwnEffect.IsMatch(it.key) || Glow.IsMatch(it.key) || Body(it.key)) continue;
                var id = (s.scene, Kind(it.key));
                if (res.TryGetValue(id, out var seen) && taken.Any(p => seen.Contains(p) && Math.Abs(p.Path[^1].x - it.x) <= cfg.SameTol && Math.Abs(p.Path[^1].y - it.y) <= cfg.PlaceTol)) continue;
                if (!res.TryGetValue(id, out var all)) res[id] = all = new List<Appearance>();
                // the same object goes on: seen just before, at about that x (effects stand close by each other; entities walk), not much higher or lower
                var reach = it.key.StartsWith("entity:", StringComparison.Ordinal) ? 2 * cfg.TrackDist : cfg.SameTol;
                var cur = all.Where(p => !taken.Contains(p) && s.t - p.Path[^1].t <= cfg.GapSec * 1000 && Math.Abs(p.Path[^1].x - it.x) <= reach && Math.Abs(p.Path[^1].y - it.y) <= cfg.FallStep)
                    .MinBy(p => Sq(p.Path[^1].x - it.x) + Sq(p.Path[^1].y - it.y));
                if (cur == null) all.Add(cur = new Appearance { Scene = s.scene, First = it, Sample = i, Start = (before + s.t) / 2 });
                cur.Path.Add((s.t, it.x, it.y));
                taken.Add(cur);
            }
        }

        return res;
    }

    private static double Moved(Appearance p) => Math.Sqrt(Sq(p.Path[^1].x - p.Path[0].x) + Sq(p.Path[^1].y - p.Path[0].y));

    /// <summary>The other side has it standing at that place all along: nothing appeared there, it is only drawn differently.</summary>
    private static bool Stays(List<Appearance> others, Appearance p, VisualConfig cfg) =>
        others.Any(o => o.Path[^1].t - o.Path[0].t > cfg.ShortSec * 1000 && o.Path[0].t <= p.Path[0].t && o.Path[^1].t >= p.Path[^1].t &&
                        Math.Abs(o.First.x - p.First.x) <= cfg.PlaceTol && Math.Abs(o.First.y - p.First.y) <= cfg.PlaceTol);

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

    /// <summary>The same list from an activation log: everything switched on, whether short or not (a longer one can be a partner).</summary>
    private static Dictionary<(string scene, string kind), List<Appearance>> Appearances(VisualLog log, VisualConfig cfg) {
        var res = new Dictionary<(string, string), List<Appearance>>();
        foreach (var e in log.Events) {
            if (OwnEffect.IsMatch(e.key) || Glow.IsMatch(e.key) || Body(e.key)) continue;
            var id = (e.scene, Kind(e.key));
            if (!res.TryGetValue(id, out var all)) res[id] = all = new List<Appearance>();
            var p = new Appearance { Scene = e.scene, First = VisualLog.Item(e), Start = e.t0, Sample = log.Sample(e.t0), Event = e };
            p.Path.Add((e.t0, p.First.x, p.First.y));
            if (e.t1 != 0) p.Path.Add((e.t1, e.x1, e.y1));
            all.Add(p);
        }

        return res;
    }

    private static bool Short(Appearance p, VisualConfig cfg) => p.Event is { } e ? e.t1 != 0 && e.t1 - e.t0 <= cfg.ShortSec * 1000 : p.Path[^1].t - p.Path[0].t <= cfg.ShortSec * 1000;

    public static void Find(VisualResult res, IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b, VisualConfig cfg, VisualLog? logA = null, VisualLog? logB = null) {
        if (a.Count == 0 || b.Count == 0) return;
        long start = Math.Max(a[0].t, b[0].t), end = Math.Min(a[^1].t, b[^1].t);
        var logged = logA != null && logB != null;
        var mine = logged ? Appearances(logA!, cfg) : Appearances(a, start, end, cfg);
        var theirs = logged ? Appearances(logB!, cfg) : Appearances(b, start, end, cfg);

        // with logs, things are paired as whole objects first (any part finds the partner), then part by part within the pair
        var fallingKinds = new HashSet<(string, string)>();
        Dictionary<VisualEvent, VisualLog.Activation>? actA = null, actB = null;
        Dictionary<VisualLog.Activation, VisualLog.Activation>? mate = null;
        Dictionary<VisualLog.Activation, VisualLog.Activation>? back = null;
        if (logged) {
            static bool Down(Appearance p) => p.Falls && Math.Abs(p.Path[^1].x - p.Path[0].x) < 1;
            foreach (var g in mine.Concat(theirs).GroupBy(p => p.Key))
                if (g.SelectMany(p => p.Value).Count(Down) * 2 >= g.Sum(p => p.Value.Count)) fallingKinds.Add(g.Key);
            actA = logA!.Activations(logB!, cfg);
            actB = logB!.Activations(logA!, cfg);
            mate = VisualLog.Mates(actA.Values.Distinct(), actB.Values.Distinct(), fallingKinds, cfg);
            back = mate.ToDictionary(p => p.Value, p => p.Key);
        }

        var sinceA = RoomSince(a, cfg);
        var sinceB = RoomSince(b, cfg);
        // both games have been in the room for a while: what a room brings along when it loads is not an appearance
        bool Settled(IReadOnlyList<VisualSample> list, long[] since, Appearance p) {
            var other = list == a ? b : a;
            var later = Math.Max(since[p.Sample], SinceAt(other, list == a ? sinceB : sinceA, p.Scene, p.Start, cfg));
            return later != long.MaxValue && p.Start >= later + cfg.RoomSec * 1000;
        }

        // Without roles only what acts counts: entities, animated things, and kinds that move somewhere in the recording
        bool Acts((string scene, string kind) id, List<Appearance> hosts, List<Appearance> clients) =>
            id.kind.StartsWith("entity:", StringComparison.Ordinal) ||
            hosts.Concat(clients).Any(p => p.First.role == "gameplay" || p.First.clip != null || Moved(p) > cfg.MoveMin);

        // personal effects happen at the hero who makes them; what lasts is left to the pair comparison
        // with a log: everything is seen as it happens, on or off camera; both only need to be in the room, watching and settled
        bool Judged(IReadOnlyList<VisualSample> list, Appearance p) =>
            p.First.role != "scenery" && Settled(list, list == a ? sinceA : sinceB, p) &&
            (p.Event is { } e
                ? (list == a ? logA! : logB!).Ready(e, cfg) && !(list == a ? logA! : logB!).AtHero(e, cfg.OwnDist)
                : Short(p, cfg) && AppearsAndGoes(list, p, cfg) && !list[p.Sample].heroes.Any(h => Math.Sqrt(Sq(h.x - p.First.x) + Sq(h.y - p.First.y)) <= cfg.OwnDist));

        double PlaceTol(Appearance x, Appearance y) => cfg.PlaceTol + (logged ? 0 : Math.Max(Reach(x), Reach(y)));

        var found = new List<(string scene, string kind, List<(Appearance? host, Appearance? client, double later, double apart, bool far, int partner)> off, int total)>();
        var told = res.Findings.Where(f => f.Kind == "one-sided").SelectMany(f => f.Members.Select(m => Kind(m.key))).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, hosts) in mine) {
            if (told.Contains(id.kind)) continue;
            if (!theirs.TryGetValue(id, out var clients)) continue; // never on one side: the one-sided rule
            if (!Acts(id, hosts, clients) || Swarms(hosts, cfg) || Swarms(clients, cfg)) continue;
            // Falling: seen to fall, or (when each is caught only once) the two games caught it at one x and moment at different heights
            var falls = logged ? fallingKinds.Contains(id) : hosts.Concat(clients).Any(p => p.Falls) ||
                        hosts.Any(h => clients.Any(c => Math.Abs(h.First.x - c.First.x) <= 0.3 && Math.Abs(h.Start - c.Start) <= 1000 && Math.Abs(h.First.y - c.First.y) > 2));
            var cand = new List<(int elsewhere, double dt, int i, int j)>();
            for (var i = 0; i < hosts.Count; i++)
                for (var j = 0; j < clients.Count; j++) {
                    if (logged && !(mate!.TryGetValue(actA![hosts[i].Event!], out var same) && same == actB![clients[j].Event!])) continue;
                    var dt = Math.Abs(logged ? (clients[j].Start - hosts[i].Start) / 1000.0 : Later(hosts[i], clients[j]));
                    if (dt <= cfg.MatchSec) cand.Add((Apart(hosts[i], clients[j], falls) > PlaceTol(hosts[i], clients[j]) ? 1 : 0, dt, i, j));
                }

            var partnerOf = new Dictionary<int, int>();
            var used = new HashSet<int>();
            foreach (var (_, _, i, j) in cand.OrderBy(c => c.elsewhere).ThenBy(c => c.dt)) {
                if (partnerOf.ContainsKey(i) || !used.Add(j)) continue;
                partnerOf[i] = j;
            }

            // two games can cut the parts into objects differently (a part at the edge of the grouping distance): what has no partner through
            // its object takes one of its own kind at the same place and time
            if (logged)
                for (var i = 0; i < hosts.Count; i++) {
                    if (partnerOf.ContainsKey(i)) continue;
                    var h = hosts[i];
                    var j = Enumerable.Range(0, clients.Count)
                        .Where(n => !used.Contains(n) && Math.Abs(clients[n].Start - h.Start) <= cfg.TimeTol * 1000 && Apart(h, clients[n], falls) <= PlaceTol(h, clients[n]))
                        .DefaultIfEmpty(-1).MinBy(n => n < 0 ? 0 : Math.Abs(clients[n].Start - h.Start));
                    if (j >= 0 && used.Add(j)) partnerOf[i] = j;
                }

            var off = new List<(Appearance?, Appearance?, double, double, bool, int)>();
            var churnA = hosts.Where(p => Churns(p, hosts, cfg)).ToHashSet();
            var churnB = clients.Where(p => Churns(p, clients, cfg)).ToHashSet();
            var total = 0;
            var matched = 0;
            // parts that one of a pair of objects lacks altogether: in both directions that is an object that comes in varying looks, in one a part
            // gone. (More copies of a part both have are a varying look, too.)
            var onlyHost = new List<(Appearance?, Appearance?, double, double, bool, int)>();
            var onlyClient = new List<(Appearance?, Appearance?, double, double, bool, int)>();
            bool Has(VisualLog.Activation act) => act.Parts.Any(p => Kind(p.key) == id.kind);
            bool Extra(Dictionary<VisualEvent, VisualLog.Activation> acts, VisualEvent e, IReadOnlyDictionary<VisualLog.Activation, VisualLog.Activation> pairs) =>
                pairs.TryGetValue(acts[e], out var other) && Has(other);
            var (before, after) = ((long) (cfg.PairSec * 1000), (long) (cfg.MatchSec * 1000));
            // was there to see it all along, from the earliest to the latest moment its partner could have shown
            int There(IReadOnlyList<VisualSample> other, Appearance p) {
                if (!logged) return VisualCompare.Watched(other, p.Scene, p.First, p.Path[0].t - after, p.Path[^1].t + after, cfg);
                var log = other == a ? logA! : logB!;
                // too long for this rule, or the other game's pictures have it there though its log does not (it was on all along)
                if (!Short(p, cfg) || !log.Watching(p.Scene, p.Start - after, p.Start + after) || log.Shows(p.Scene, id.kind, p.First.x, p.First.y, p.Start, cfg.PlaceTol, cfg.MatchSec)) return -1;
                return log.Sample(p.Start);
            }

            bool Saw(IReadOnlyList<VisualSample> other, Appearance p) => VisualCompare.Watched(other, p.Scene, p.First, p.Path[0].t - before, p.Path[0].t + before, cfg) >= 0;
            for (var i = 0; i < hosts.Count; i++) {
                var h = hosts[i];
                if (!Judged(a, h) || churnA.Contains(h)) continue;
                var far = HeroesApart(a[h.Sample]) > cfg.HeroesFar;
                // a partner at another place counts only if both games had both places in view and both things last; else it is some other object
                if (!logged && partnerOf.TryGetValue(i, out var other) && Apart(h, clients[other], falls) > PlaceTol(h, clients[other]) &&
                    !(h.Lasts && clients[other].Lasts && Saw(b, h) && Saw(a, clients[other]))) {
                    partnerOf.Remove(i);
                    used.Remove(other);
                }

                if (partnerOf.TryGetValue(i, out var j)) {
                    // two that both stay are the pair comparison's matter; a partner of the other side has to be fit to judge too
                    if (logged && (!Short(h, cfg) && !Short(clients[j], cfg) || !Judged(b, clients[j]))) continue;
                    total++;
                    res.Judged++;
                    matched++;
                    var later = logged ? (clients[j].Start - h.Start) / 1000.0 : Later(h, clients[j]);
                    var apart = Apart(h, clients[j], falls);
                    if (apart <= PlaceTol(h, clients[j])) apart = 0;
                    // with a log a start is known to lie up to `late` before its time; off only if it is off wherever in there it was
                    var (lateHost, lateClient) = (h.Event?.late / 1000.0 ?? 0, clients[j].Event?.late / 1000.0 ?? 0);
                    var surely = later - lateClient > cfg.TimeTol || later + lateHost < -cfg.TimeTol;
                    if (!surely && apart == 0 && Math.Abs(later) > cfg.TimeTol) {
                        res.Unjudged++;
                        total--;
                        res.Judged--;
                    }

                    if (surely || apart > 0) off.Add((h, clients[j], later, apart, far, clients[j].Sample));
                } else if (logged && There(b, h) >= 0 && logB!.Missable(h.Event!)) {
                    res.Unjudged++;
                } else if (logged && Extra(actA!, h.Event!, mate!)) {
                } else if ((logged || h.Lasts) && There(b, h) is var k and >= 0) {
                    if (!logged && Stays(clients, h, cfg)) continue;
                    res.Judged++;
                    total++;
                    (logged && mate!.ContainsKey(actA![h.Event!]) ? onlyHost : off).Add((h, null, 0, 0, far, k));
                } else if (!logged && h.Lasts) res.OutOfView++;
            }

            for (var j = 0; j < clients.Count; j++) {
                var c = clients[j];
                if (used.Contains(j) || !(logged || c.Lasts) || !Judged(b, c) || churnB.Contains(c) || (!logged && Stays(hosts, c, cfg))) continue;
                if (logged && Extra(actB!, c.Event!, back!)) continue;
                var k = There(a, c);
                if (k >= 0 && logged && logA!.Missable(c.Event!)) {
                    res.Unjudged++;
                    continue;
                }

                if (k < 0) {
                    if (!logged) res.OutOfView++;
                    continue;
                }

                res.Judged++;
                total++;
                (logged && back!.ContainsKey(actB![c.Event!]) ? onlyClient : off).Add((null, c, 0, 0, HeroesApart(b[c.Sample]) > cfg.HeroesFar, k));
            }

            var (few, many) = (Math.Min(onlyHost.Count, onlyClient.Count), Math.Max(onlyHost.Count, onlyClient.Count));
            if (few * 3 >= many) {
                total -= few + many;
                res.Judged -= few + many;
            } else {
                off.AddRange(onlyHost);
                off.AddRange(onlyClient);
            }

            // a few odd ones among many are sampling chance; with no partner anywhere it is another object, not a timing
            if (off.Count >= cfg.Episodes && off.Count >= (logged ? cfg.LogOffShare : cfg.OffShare) * total && matched > 0) found.Add((id.scene, id.kind, off, total));
        }

        // one finding per owning object: the first name of the key
        foreach (var g in found.GroupBy(f => (f.scene, root: Root(f.off[0].host?.First.key ?? f.off[0].client!.First.key)))) {
            var parts = g.OrderByDescending(f => f.off.Count).ToList();
            var main = parts[0];
            var both = parts.SelectMany(f => f.off).Where(o => o.host != null && o.client != null).ToList();
            var times = both.Select(o => Math.Abs(o.later)).Where(d => d > cfg.TimeTol).ToList();
            var places = both.Select(o => o.apart).Where(d => d > 0).ToList();
            var alone = parts.Sum(f => f.off.Count(o => o.host == null || o.client == null));
            var say = new List<string>();
            if (times.Count > 0)
                say.Add($"{times.Count} at another time (typically {F(Median(times))} s, at most {F(times.Max())} s; client later in {both.Count(o => o.later > cfg.TimeTol)}, host in {both.Count(o => o.later < -cfg.TimeTol)})");
            if (places.Count > 0) say.Add($"{places.Count} at another place (typically {F(Median(places))} units, at most {F(places.Max())})");
            if (alone > 0) say.Add($"{alone} without a partner");
            var farOnes = parts.SelectMany(f => f.off).Where(o => o.far).ToList();
            if (farOnes.Count > 0)
                say.Add($"while the heroes were far apart: {farOnes.Count} of these, {farOnes.Count(o => o.apart > 0)} at another place");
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
