using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// The same thing under different parents (the host's blades hang under its hands, the clients' stand alone): when a name only one game has is the
/// end of a path only the other has, and the two are at the same places at the same times, the longer one gets the shorter name.
/// </summary>
internal static class VisualNames {
    public static void Unify(IReadOnlyList<VisualSample> a, IReadOnlyList<VisualSample> b, IReadOnlyList<VisualEvent>? eventsA, IReadOnlyList<VisualEvent>? eventsB,
        VisualConfig cfg) {
        var seenA = Seen(a, eventsA);
        var seenB = Seen(b, eventsB);
        var rename = new Dictionary<string, string>(StringComparer.Ordinal);
        Find(seenA, seenB, b, cfg, rename);
        Find(seenB, seenA, a, cfg, rename);
        if (rename.Count == 0) return;
        foreach (var i in a.Concat(b).SelectMany(s => s.items)) if (rename.TryGetValue(i.key, out var to)) i.key = to;
        foreach (var e in (eventsA ?? []).Concat(eventsB ?? [])) if (rename.TryGetValue(e.key, out var to)) e.key = to;
    }

    /// <summary>Where each name was, by time; from a sample only, the sample's index too (else -1).</summary>
    private static Dictionary<string, List<(long t, double x, double y, VisualItem? item)>> Seen(IReadOnlyList<VisualSample> list, IReadOnlyList<VisualEvent>? events) {
        var res = new Dictionary<string, List<(long, double, double, VisualItem?)>>(StringComparer.Ordinal);
        void Add(string key, long t, double x, double y, VisualItem? item) {
            if (!res.TryGetValue(key, out var all)) res[key] = all = new();
            all.Add((t, x, y, item));
        }

        foreach (var s in list)
            foreach (var i in s.items) Add(i.key, s.t, i.x, i.y, i);
        foreach (var e in events ?? [])
            if (e.key.Length > 0) Add(e.key, e.t0, e.x, e.y, null);
        foreach (var all in res.Values) all.Sort((p, q) => p.Item1.CompareTo(q.Item1));
        return res;
    }

    private static void Find(Dictionary<string, List<(long t, double x, double y, VisualItem? item)>> longer,
        Dictionary<string, List<(long t, double x, double y, VisualItem? item)>> shorter, IReadOnlyList<VisualSample> views, VisualConfig cfg,
        Dictionary<string, string> rename) {
        // the longer side's paths that the shorter side does not have, by each way they end
        var ends = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var key in longer.Keys) {
            if (shorter.ContainsKey(key)) continue;
            for (var i = key.IndexOf('/'); i >= 0; i = key.IndexOf('/', i + 1)) {
                if (!ends.TryGetValue(key[(i + 1)..], out var all)) ends[key[(i + 1)..]] = all = new();
                all.Add(key);
            }
        }

        foreach (var (name, sightings) in shorter) {
            if (longer.ContainsKey(name) || name.StartsWith("entity:", StringComparison.Ordinal) || !ends.TryGetValue(name, out var keys)) continue;
            var there = keys.SelectMany(k => longer[k]).OrderBy(s => s.t).ToList();
            int judged = 0, met = 0;
            var view = 0;
            foreach (var (t, x, y, item) in sightings) {
                // a picture's sighting says something only where the other camera looked
                if (item != null && views.Count > 0) {
                    while (view + 1 < views.Count && views[view + 1].t <= t) view++;
                    if (!VisualView.Contains(views[view], item.cx, item.cy, item.z, -cfg.Inset)) continue;
                }

                judged++;
                int lo = 0, hi = there.Count;
                while (lo < hi) {
                    var mid = (lo + hi) / 2;
                    if (there[mid].t < t - cfg.SameThingSec * 1000) lo = mid + 1;
                    else hi = mid;
                }

                for (var k = lo; k < there.Count && there[k].t <= t + cfg.SameThingSec * 1000; k++)
                    if ((there[k].x - x) * (there[k].x - x) + (there[k].y - y) * (there[k].y - y) <= cfg.SameThingDist * cfg.SameThingDist) {
                        met++;
                        break;
                    }
            }

            if (judged > 0 && met >= cfg.SameThingShare * judged)
                foreach (var key in keys) rename[key] = name;
        }
    }
}
