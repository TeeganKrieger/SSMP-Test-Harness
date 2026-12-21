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
}
