using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// One game's activation log next to its samples: exact times and places of everything short that was switched on, on or off camera. The rules
/// out-of-step and one-sided read it instead of the samples when both recordings have one.
/// </summary>
internal sealed class VisualLog {
    private readonly IReadOnlyList<VisualSample> _samples;
    private readonly List<VisualEvent> _watching, _slow;
    public readonly List<VisualEvent> Events;

    public VisualLog(IReadOnlyList<VisualEvent> log, IReadOnlyList<VisualSample> samples) {
        _samples = samples;
        _watching = log.Where(e => e.key.Length == 0 && e.kind != "slow").ToList();
        _slow = log.Where(e => e.kind == "slow").ToList();
        Events = log.Where(e => e.key.Length > 0 && !e.key.StartsWith("_GameCameras/", StringComparison.Ordinal)).OrderBy(e => e.t0).ToList();
    }

    /// <summary>Was the log looking at this room from <paramref name="from"/> to <paramref name="to"/> without a break?</summary>
    public bool Watching(string scene, long from, long to) => _watching.Any(w => w.scene == scene && w.t0 <= from && (w.t1 == 0 || w.t1 >= to));

    /// <summary>When the watching that was on at <paramref name="from"/> ended; <paramref name="otherwise"/> when it has no end.</summary>
    public long WatchedTo(string scene, long from, long otherwise) =>
        _watching.Where(w => w.scene == scene && w.t0 <= from && (w.t1 == 0 || w.t1 >= from)).Select(w => w.t1 == 0 ? otherwise : w.t1).DefaultIfEmpty(0).Max();

    /// <summary>The longest time between two looks around this moment: something shorter may have come and gone unseen.</summary>
    public long Gap(long t) => _slow.Where(w => w.t0 - w.late <= t && t <= w.t1).Select(w => w.late).DefaultIfEmpty(0).Max();

    /// <summary>Could this game's log have missed one as short as <paramref name="e"/>?</summary>
    public bool Missable(VisualEvent e) => e.t1 != 0 && e.t1 - e.t0 < Gap(e.t0);

    /// <summary>The sample nearest a moment (for pictures, heroes and the state of the game).</summary>
    public int Sample(long t) {
        int lo = 0, hi = _samples.Count - 1;
        while (lo < hi) {
            var mid = (lo + hi) / 2;
            if (_samples[mid].t < t) lo = mid + 1;
            else hi = mid;
        }

        return lo > 0 && t - _samples[lo - 1].t <= _samples[lo].t - t ? lo - 1 : lo;
    }

    /// <summary>Started at a hero (either sample around that moment): a player's own effect, which only that player's game shows.</summary>
    public bool AtHero(VisualEvent e, double within, bool ownOnly = false) {
        var i = Sample(e.t0);
        return Enumerable.Range(Math.Max(0, i - 1), Math.Min(_samples.Count, i + 2) - Math.Max(0, i - 1))
            .Any(k => _samples[k].heroes.Any(h => (!ownOnly || h.name == "local") && Math.Sqrt(Sq(h.x - e.x) + Sq(h.y - e.y)) <= within));
    }

    /// <summary>In play and settled in the room for RoomSec, and watching around that moment.</summary>
    public bool Ready(VisualEvent e, VisualConfig cfg) {
        var s = _samples[Sample(e.t0)];
        return s.scene == e.scene && s.gameState == "PLAYING" && !s.transition && s.fade <= cfg.FadeMax &&
               Watching(e.scene, e.t0 - (long) (cfg.RoomSec * 1000), e.t0);
    }

    /// <summary>The pictures show this kind at that place around the moment, whether the log has it or not.</summary>
    public bool Shows(string scene, string kind, double x, double y, long t, double within, double sec) =>
        _samples.Any(s => s.scene == scene && Math.Abs(s.t - t) <= sec * 1000 &&
                          s.items.Any(i => i.a >= 0.05 && VisualTiming.Kind(i.key) == kind && Math.Sqrt(Sq(i.x - x) + Sq(i.y - y)) <= within));

    /// <summary>One switching on of one object (a pooled copy, a falling rock with its dust, a bursting pustule): all its parts.</summary>
    internal sealed class Activation {
        public required string Scene, Root;
        public readonly List<VisualEvent> Parts = new();
    }

    private static readonly System.Text.RegularExpressions.Regex Copy = new(@" \(\d+\)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The path with the copy numbers of the first name gone (those of pooled copies differ between the games). The numbers below stay: scene
    /// objects (a pod next to a pod) carry the same ones in both games.</summary>
    private static string Path(string key) {
        var i = key.IndexOf('/');
        return i < 0 ? Copy.Replace(key, "") : Copy.Replace(key[..i], "") + key[i..];
    }

    /// <summary>The path without the copy number of its last name.</summary>
    private static string Sibling(string path) => System.Text.RegularExpressions.Regex.Replace(path, @" \(\d+\)$", "");

    /// <summary>
    /// Which parts belong together. New logs say which spawn of the object pool a part came with. Else the owner is the outermost object above the
    /// part that was switched on itself (a shot, a burst of projectiles): each switching on of it takes the parts that start or end at its place.
    /// Such siblings that differ only in a copy number ("burst" / "burst (1)") and start together at one place are one: how many of them fire is
    /// chance. <paramref name="other"/>: the other game's log, so that both name the owners alike.
    /// Parts with no such owner go together when they have the same parent and start within 1.5 s at about one x.
    /// </summary>
    public Dictionary<VisualEvent, Activation> Activations(VisualLog other, VisualConfig cfg) {
        var res = new Dictionary<VisualEvent, Activation>(ReferenceEqualityComparer.Instance);
        var drawn = Events.Concat(other.Events).Select(e => Path(e.key)).ToHashSet(StringComparer.Ordinal);
        var above = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in drawn)
            for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1)) above.Add(path[..i]);
        string Owner(string key) {
            var path = Path(key);
            for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
                if (drawn.Contains(path[..i])) return Sibling(path[..i]);
            // itself the outermost: it has parts of its own
            if (above.Contains(path)) return Sibling(path);
            var last = path.LastIndexOf('/');
            return last < 0 ? path : path[..last];
        }

        foreach (var g in Events.GroupBy(e => (e.scene, root: Owner(e.key)))) {
            void Add(Activation act, VisualEvent e) {
                act.Parts.Add(e);
                res[e] = act;
            }

            Activation New() => new() { Scene = g.Key.scene, Root = g.Key.root };
            foreach (var spawn in g.Where(e => e.spawn != 0).GroupBy(e => e.spawn)) {
                Activation? act = null;
                foreach (var e in spawn) {
                    if (act == null || e.t0 - act.Parts[^1].t0 > cfg.MatchSec * 1000) act = New();
                    Add(act, e);
                }
            }

            var rest = g.Where(e => e.spawn == 0).ToList();
            var own = new List<Activation>();
            bool Itself(VisualEvent e) => Sibling(Path(e.key)) == g.Key.root;
            foreach (var e in rest.Where(Itself)) {
                var act = own.LastOrDefault(o => e.t0 - o.Parts[0].t0 <= 1500 && Math.Sqrt(Sq(e.x - o.Parts[0].x) + Sq(e.y - o.Parts[0].y)) <= 1 &&
                                                 o.Parts.All(p => p.key != e.key));
                if (act == null) own.Add(act = New());
                Add(act, e);
            }

            var loose = new List<Activation>();
            foreach (var e in rest.Where(e => !Itself(e))) {
                Activation? best = null;
                var near = 3.0;
                foreach (var act in own) {
                    var a = act.Parts[0];
                    var d = double.MaxValue;
                    if (Math.Abs(e.t0 - a.t0) <= 1500) d = Math.Sqrt(Sq(e.x - a.x) + Sq(e.y - a.y));
                    if (a.t1 != 0 && e.t0 >= a.t1 - 300 && e.t0 <= a.t1 + 500) d = Math.Min(d, Math.Sqrt(Sq(e.x - a.x1) + Sq(e.y - a.y1)));
                    if (d <= near) (best, near) = (act, d);
                }

                best ??= loose.LastOrDefault(act => e.t0 - act.Parts[0].t0 <= 1500 && Math.Abs(e.x - act.Parts[0].x) <= 1);
                if (best == null) loose.Add(best = New());
                Add(best, e);
            }
        }

        return res;
    }

    /// <summary>The place to compare: where the pool put the object, for what started with that; else where it was first seen.</summary>
    public static (double x, double y) Place(VisualEvent e) => e.spawn != 0 && e.t0 - e.st <= 100 ? (e.ox, e.oy) : (e.x, e.y);

    /// <summary>
    /// The same activation in the other game, one to one, found by any part both have: at most MatchSec apart, at the same place first.
    /// Kinds in <paramref name="falls"/> have no place but x (they fall from anywhere).
    /// </summary>
    public static Dictionary<Activation, Activation> Mates(IEnumerable<Activation> mine, IEnumerable<Activation> theirs, HashSet<(string, string)> falls, VisualConfig cfg) {
        var others = theirs.ToLookup(a => (a.Scene, a.Root));
        var cand = new List<(bool elsewhere, double score, int order, Activation a, Activation b)>();
        foreach (var a in mine) {
            foreach (var b in others[(a.Scene, a.Root)]) {
                (double d, double dt)? best = null;
                foreach (var p in a.Parts) {
                    var kind = VisualTiming.Kind(p.key);
                    foreach (var q in b.Parts) {
                        var dt = Math.Abs(q.t0 - p.t0) / 1000.0;
                        if (dt > cfg.MatchSec || VisualTiming.Kind(q.key) != kind) continue;
                        var ((px, py), (qx, qy)) = (Place(p), Place(q));
                        var d = falls.Contains((a.Scene, kind)) ? Math.Abs(px - qx) : Math.Sqrt(Sq(px - qx) + Sq(py - qy));
                        if (best == null || (d > cfg.PlaceTol, dt + 0.3 * d).CompareTo((best.Value.d > cfg.PlaceTol, best.Value.dt + 0.3 * best.Value.d)) < 0) best = (d, dt);
                    }
                }

                if (best is var (distance, time)) cand.Add((distance > cfg.PlaceTol, time + 0.3 * distance, cand.Count, a, b));
            }
        }

        var res = new Dictionary<Activation, Activation>();
        var taken = new HashSet<Activation>();
        foreach (var c in cand.OrderBy(c => c.elsewhere).ThenBy(c => c.score).ThenBy(c => c.order)) {
            if (res.ContainsKey(c.a) || !taken.Add(c.b)) continue;
            res[c.a] = c.b;
        }

        return res;
    }

    public static VisualItem Item(VisualEvent e) {
        var (x, y) = Place(e);
        return new VisualItem { key = e.key, kind = e.kind, role = e.role, x = x, y = y, z = e.z, cx = x, cy = y };
    }

    private static double Sq(double d) => d * d;

    /// <summary>
    /// "aims at own player": things that start at one place in both games but each end at that game's own hero (homing shots): every game chases its
    /// own player instead of the one the host's enemy aims at. Returns the kinds reported.
    /// </summary>
    public static HashSet<string> AimsAtOwn(VisualResult res, VisualLog a, VisualLog b, VisualConfig cfg) {
        static bool AtOwn(VisualEvent e, VisualConfig cfg) => e.t1 != 0 && Math.Sqrt(Sq(e.x1 - e.hx) + Sq(e.y1 - e.hy)) <= cfg.AimDist;
        var told = new HashSet<string>(StringComparer.Ordinal);
        var theirs = b.Events.ToLookup(e => (e.scene, VisualTiming.Kind(e.key)));
        foreach (var g in a.Events.GroupBy(e => (e.scene, kind: VisualTiming.Kind(e.key)))) {
            var used = new HashSet<VisualEvent>();
            var pairs = 0;
            var own = new List<(VisualEvent a, VisualEvent b)>();
            foreach (var h in g) {
                var c = theirs[(g.Key.scene, g.Key.kind)]
                    .Where(o => !used.Contains(o) && Math.Abs(o.t0 - h.t0) <= cfg.MatchSec * 1000 && Math.Sqrt(Sq(o.x - h.x) + Sq(o.y - h.y)) <= cfg.PlaceTol)
                    .MinBy(o => Math.Abs(o.t0 - h.t0));
                // what starts at a hero is that player's own
                if (c == null || a.AtHero(h, cfg.OwnDist) || b.AtHero(c, cfg.OwnDist) || !a.Ready(h, cfg) || !b.Ready(c, cfg)) continue;
                used.Add(c);
                pairs++;
                if (AtOwn(h, cfg) && AtOwn(c, cfg) && Math.Sqrt(Sq(h.x1 - c.x1) + Sq(h.y1 - c.y1)) > cfg.AimApart) own.Add((h, c));
            }

            if (own.Count < cfg.Episodes) continue;
            told.Add(g.Key.kind);
            var (first, other) = own[0];
            var apart = own.Select(p => Math.Sqrt(Sq(p.a.x1 - p.b.x1) + Sq(p.a.y1 - p.b.y1))).OrderBy(d => d).ToList();
            res.Findings.Add(new VisualFinding {
                Kind = "aims-own", Scene = g.Key.scene, Key = first.key, X = first.x, Y = first.y, Scenery = VisualCompare.IsScenery(Item(first)),
                Detail = $"aims at own player: {own.Count} of {pairs} {g.Key.kind} start at the same place in both games and end at each game's own hero " +
                         $"(ends typically {apart[apart.Count / 2].ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} units apart)",
                Members = [(first.key, first.x, first.y)], FirstMs = own[0].a.t0, LastMs = own[^1].a.t1, Spans = own.Select(p => (from: p.a.t0, to: p.a.t1)).ToList(),
                Samples = own.Count, PairA = a.Sample(first.t0), PairB = b.Sample(other.t0)
            });
        }

        return told;
    }
}
