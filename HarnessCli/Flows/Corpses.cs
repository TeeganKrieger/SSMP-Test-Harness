using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Corpse count per kill on BOTH players (entity matrix). A corpse is an ACTIVE GameObject named "Corpse *" (the game's "Corpse Mossgrub(Clone)"); the kill's corpses are the ones
/// that were not there before the kill and lie within <see cref="Radius"/> of the killed entity. "Exactly one corpse each" is only a RESULT where the host itself leaves a corpse:
/// a host without a corpse (enemy types that leave none) is reported as information, never as a pass or a failure.
/// </summary>
public static class Corpses {
    public const double Radius = 25;

    public sealed record Obj(long Id, string Path, double X, double Y);

    public static async Task<List<Obj>> Snapshot(IHarnessBackend b, string instance) {
        var r = await Hx.Call(b, instance, "go/find", new JsonObject { ["name"] = "Corpse*", ["includeInactive"] = false, ["limit"] = 300 }, 20000);
        var list = new List<Obj>();
        if (!Hx.Ok(r)) return list;
        foreach (var m in (Hx.R(r)?["matches"] as JsonArray ?? []).OfType<JsonObject>()) {
            if ((bool?) m["active"] == false) continue;
            list.Add(new Obj(Hx.Long(m["instanceId"]) ?? 0, (string?) m["path"] ?? "", Hx.Num(m["position"]?["x"]) ?? 0, Hx.Num(m["position"]?["y"]) ?? 0));
        }

        return list;
    }

    /// <summary>Objects in <paramref name="after"/> that are not in <paramref name="before"/> (by instance id) and lie within the radius of (x, y).</summary>
    public static List<Obj> NewNear(IEnumerable<Obj> before, IEnumerable<Obj> after, double x, double y, double radius = Radius) {
        var old = before.Select(o => o.Id).ToHashSet();
        return after.Where(o => !old.Contains(o.Id) && Math.Sqrt((o.X - x) * (o.X - x) + (o.Y - y) * (o.Y - y)) <= radius).ToList();
    }

    /// <summary>The matrix check: (name "corpses", pass, detail, informational). host leaves 0 -> informational pass (no result); otherwise the client must have as many as the host.</summary>
    public static (bool Pass, string Detail, bool Informational) Judge(int host, int client, string hostName, string clientName) {
        if (host == 0) return (true, $"{hostName} (host) leaves no corpse for this kill (client {clientName}: {client}); not a result", true);
        if (host == client) return (true, $"same corpses on each player ({hostName}: {host}, {clientName}: {client})", false);
        return (false, $"corpses per kill: {hostName} (host) {host}, {clientName} (client) {client}; expected the same number on each", false);
    }

    // ---- corpse observation: several looks, positions, displacement ----------------------------------------------------------------------------------------------------------
    // s26 (b2/*/samples.json, b3): a corpse is simulated locally on each side. The client's fell through the floor (mod fix in dev): host-vs-client distance of the SAME corpse
    // 0.3 s after the kill 1.1..6.1 units (still falling), 0.8 s 15..26, 1.5 s 55..84, 4 s 250..490; Lavalug/Skarrlid even 74..134 at the first look. The check used to look ONCE
    // (after 1.5 s+) within 25 units of the killed entity, so these corpses were "missing on the client" while they existed far below. A corpse that lands on the floor on both
    // sides (SkullBrute 'Corpse Bone Goomba Large', the control, host and client kill): 0.0..1.7 units at every look (max 1.66 at 0.8 s). The tolerance <see cref="DisplaceUnits"/>
    // = 4 is 2.4x the largest landed difference and below the smallest failing difference from 0.8 s on (15.1); the 0.3 s look is only reported (a flung corpse is still moving:
    // 6.1 units for a corpse that later falls through, 0..3.7 for the ones that land normally).
    public const double DisplaceUnits = 4;
    public static readonly double[] LookTimesS = [0.3, 0.8, 1.5];

    public sealed record Look(double AtS, Dictionary<long, Obj> Host, Dictionary<long, Obj> Client);

    public sealed record Observation(List<Obj> Host, List<Obj> Client, List<Look> Looks);

    /// <summary>Looks at the corpses on both players at the given times (seconds from now), plus one late look when the host has none yet. A corpse counts as new if it was new within
    /// <see cref="Radius"/> of the kill at ANY look (so one that falls away later is still counted); its position is read by instance id at every look, however far it has moved.</summary>
    public static async Task<Observation> Observe(IHarnessBackend b, string host, string client, List<Obj> beforeH, List<Obj> beforeC, double x, double y, double[]? lookTimesS = null, double lateLookS = 2.5, CancellationToken ct = default) {
        var times = lookTimesS ?? LookTimesS;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var seenH = new Dictionary<long, Obj>();
        var seenC = new Dictionary<long, Obj>();
        var snaps = new List<(double T, List<Obj> H, List<Obj> C)>();
        async Task LookAt(double t) {
            var wait = t - sw.Elapsed.TotalSeconds;
            if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            var h = await Snapshot(b, host);
            var c = await Snapshot(b, client);
            snaps.Add((Math.Round(sw.Elapsed.TotalSeconds, 2), h, c));
            foreach (var o in NewNear(beforeH, h, x, y)) seenH.TryAdd(o.Id, o);
            foreach (var o in NewNear(beforeC, c, x, y)) seenC.TryAdd(o.Id, o);
        }

        foreach (var t in times) await LookAt(t);
        if (seenH.Count == 0 && lateLookS > 0) await LookAt(times.LastOrDefault() + lateLookS);
        var looks = snaps.Select(s => new Look(s.T,
            seenH.Keys.Where(id => s.H.Any(o => o.Id == id)).ToDictionary(id => id, id => s.H.First(o => o.Id == id)),
            seenC.Keys.Where(id => s.C.Any(o => o.Id == id)).ToDictionary(id => id, id => s.C.First(o => o.Id == id)))).ToList();
        return new Observation(seenH.Values.ToList(), seenC.Values.ToList(), looks);
    }

    private static string Key(Obj o) {
        var seg = o.Path.Split('/').Last();
        var k = seg.EndsWith("(Clone)", StringComparison.Ordinal) ? seg[..^7] : seg;
        return k.Trim();
    }

    private static double Dist(Obj a, Obj b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>The checks of one kill: "corpses" (count: missing on the client stays its own failure) and "corpse displaced" (only where both sides have a corpse; fails when the same corpse,
    /// matched by name, is more than <see cref="DisplaceUnits"/> apart at a look from 0.8 s on; every look's positions and distance are in the detail).</summary>
    public static List<(string Name, bool Pass, string Detail, bool Informational)> Judge(Observation obs, string hostName, string clientName) {
        var res = new List<(string, bool, string, bool)>();
        var (pass, detail, info) = Judge(obs.Host.Count, obs.Client.Count, hostName, clientName);
        res.Add(("corpses", pass, detail + (obs.Host.Count + obs.Client.Count > 0 ? $" [host: {string.Join(", ", obs.Host.Select(o => o.Path))}; client: {string.Join(", ", obs.Client.Select(o => o.Path))}]" : ""), info));
        if (obs.Host.Count == 0 || obs.Client.Count == 0) return res;
        var lines = new List<string>();
        string? worst = null;
        double worstD = 0;
        foreach (var h in obs.Host) {
            foreach (var look in obs.Looks) {
                if (!look.Host.TryGetValue(h.Id, out var hp)) continue;
                var cands = look.Client.Values.Where(c => Key(c) == Key(h)).ToList();
                if (cands.Count == 0) continue;
                var near = cands.OrderBy(c => Dist(hp, c)).First();
                var d = Dist(hp, near);
                lines.Add($"{Key(h)} at {look.AtS:0.0} s: host ({hp.X:0.0}, {hp.Y:0.0}), client ({near.X:0.0}, {near.Y:0.0}), {d:0.0} units apart");
                if (look.AtS >= 0.75 && d > DisplaceUnits && d > worstD) { worstD = d; worst = $"{Key(h)} at {look.AtS:0.0} s"; }
            }
        }

        if (lines.Count == 0) { res.Add(("corpse displaced", true, "no corpse of the same name on both sides at a common look: position not compared", true)); return res; }
        res.Add(worst == null
            ? ("corpse displaced", true, $"client corpse stays within {DisplaceUnits} units of the host's from 0.8 s on: {string.Join("; ", lines)}", false)
            : ("corpse displaced", false, $"corpse displaced: the client's corpse is {worstD:0.0} units from the host's ({worst}; tolerance {DisplaceUnits}); the client's corpse fell or slid away (s26: through the floor): {string.Join("; ", lines)}", false));
        return res;
    }
}
