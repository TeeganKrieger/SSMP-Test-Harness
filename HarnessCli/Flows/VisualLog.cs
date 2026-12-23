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

    public static VisualItem Item(VisualEvent e) => new() { key = e.key, kind = e.kind, role = e.role, x = e.x, y = e.y, z = e.z, cx = e.x, cy = e.y };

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
