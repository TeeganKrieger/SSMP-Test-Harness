using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// How long the same thing lasts in two games, from their activation logs: things of one kind that start together at one place are compared by the
/// time they stay on. Unknown, and left out: what either camera did not have in view all along, what could be one of several, and what is cut off
/// by the end of the watching while it was still the shorter one.
/// </summary>
internal static class VisualLasts {
    private sealed record Side(VisualLog Log, IReadOnlyList<VisualSample> Samples);

    /// <summary>A length known to lie between <see cref="Min"/> and <see cref="Max"/> seconds; open: it had not ended when the watching did.</summary>
    private readonly record struct Length(double Min, double Max, double Seen, bool Open);

    public static void Find(VisualResult res, VisualLog a, VisualLog b, IReadOnlyList<VisualSample> samplesA, IReadOnlyList<VisualSample> samplesB, VisualConfig cfg) {
        if (samplesA.Count == 0 || samplesB.Count == 0) return;
        var (one, two) = (new Side(a, samplesA), new Side(b, samplesB));
        var theirs = b.Events.ToLookup(e => (e.scene, e.kind, name: VisualTiming.Kind(e.key)));
        foreach (var g in a.Events.GroupBy(e => (e.scene, e.kind, name: VisualTiming.Kind(e.key)))) {
            if (VisualTiming.Personal(g.First().key)) continue;
            var mine = g.ToList();
            var others = theirs[g.Key].ToList();
            var off = new List<(bool secondLonger, VisualEvent a, VisualEvent b, Length la, Length lb, bool never)>();
            var compared = 0;
            foreach (var e in mine) {
                var found = others.Where(o => Together(e, o, cfg)).ToList();
                // one of several that start together: which is whose is chance
                if (found is not [var o] || mine.Count(m => Together(m, o, cfg)) != 1) continue;
                if (a.AtHero(e, cfg.OwnDist, ownOnly: true) || b.AtHero(o, cfg.OwnDist, ownOnly: true) || !a.Ready(e, cfg) || !b.Ready(o, cfg)) continue;
                if (Lasted(one, e, cfg) is not { } la || Lasted(two, o, cfg) is not { } lb) continue;
                var secondLonger = lb.Min > la.Min;
                var (longer, shorter) = secondLonger ? (lb, la) : (la, lb);
                if (shorter.Open) continue;
                compared++;
                if (longer.Min - shorter.Max <= cfg.LastsSec || longer.Min <= cfg.LastsFactor * shorter.Max) continue;
                off.Add((secondLonger, e, o, la, lb, longer.Open && longer.Seen >= cfg.NeverSec));
            }

            foreach (var way in off.GroupBy(x => x.secondLonger)) {
                var list = way.OrderBy(x => x.a.t0).ToList();
                var never = list.Count(x => x.never);
                if (list.Count < cfg.LastsTimes && never == 0) continue;
                static double Median(IEnumerable<double> v) => v.OrderBy(x => x).ElementAt(v.Count() / 2);
                var longName = way.Key ? "client" : "host";
                var shortName = way.Key ? "host" : "client";
                var longs = list.Select(x => way.Key ? x.lb : x.la).ToList();
                var shorts = list.Select(x => way.Key ? x.la : x.lb).ToList();
                var first = list[0].a;
                var item = VisualLog.Item(first);
                res.Findings.Add(new VisualFinding {
                    Kind = "lasts", Scene = g.Key.scene, Key = first.key, X = item.x, Y = item.y, Scenery = VisualCompare.IsScenery(item), SecondLonger = way.Key,
                    Detail = $"{list.Count} of {compared} times {g.Key.name} stays on longer on the {longName} than on the {shortName}: typically " +
                             $"{Hx.F(Median(longs.Select(l => l.Seen)))} s against {Hx.F(Median(shorts.Select(l => l.Seen)))} s" +
                             (never > 0 ? $"; {never} time(s) it had not ended when the watching did, after up to {Hx.F(longs.Where(l => l.Open).Max(l => l.Seen))} s" : ""),
                    Members = [(first.key, item.x, item.y)], FirstMs = list[0].a.t0, LastMs = list[^1].a.t0 + (long) ((way.Key ? list[^1].lb : list[^1].la).Seen * 1000),
                    Spans = list.Select(x => (from: x.a.t0, to: x.a.t0 + (long) ((way.Key ? x.lb : x.la).Seen * 1000))).ToList(), Samples = list.Count,
                    PairA = a.Sample(list[0].a.t0), PairB = b.Sample(list[0].b.t0)
                });
            }
        }
    }

    private static bool Together(VisualEvent a, VisualEvent b, VisualConfig cfg) {
        var ((ax, ay), (bx, by)) = (VisualLog.Place(a), VisualLog.Place(b));
        return a.scene == b.scene && Math.Abs(a.t0 - b.t0) <= cfg.TimeTol * 1000 && (ax - bx) * (ax - bx) + (ay - by) * (ay - by) <= cfg.PlaceTol * cfg.PlaceTol;
    }

    /// <summary>How long it was on; null when the camera did not have it in view all that time (particles off camera may stand still).</summary>
    private static Length? Lasted(Side side, VisualEvent e, VisualConfig cfg) {
        var end = e.t1 != 0 ? e.t1 : side.Log.WatchedTo(e.scene, e.t0, side.Samples[^1].t);
        if (end < e.t0) return null;
        var (x, y) = VisualLog.Place(e);
        var from = side.Log.Sample(e.t0);
        for (var i = from; i < side.Samples.Count && (i == from || side.Samples[i].t <= end); i++) {
            var s = side.Samples[i];
            if (s.scene != e.scene || s.gameState != "PLAYING" || s.transition || s.fade > cfg.FadeMax ||
                !VisualView.Contains(s, x, y, e.z, 0) && !(e.t1 != 0 && VisualView.Contains(s, e.x1, e.y1, e.z, 0))) return null;
        }

        var seen = (end - e.t0) / 1000.0;
        // each end is known only as far as the log's looks were apart
        var slack = Math.Max(e.late, side.Log.Gap(end)) / 1000.0;
        return new Length(Math.Max(0, seen - slack), e.t1 != 0 ? seen + slack : double.MaxValue, seen, e.t1 == 0);
    }
}
