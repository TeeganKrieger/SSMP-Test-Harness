using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Do both games show the same arena (plugin command arena/state)? Doors, battle progress, camera locks and what is left of the dead. Faults seen in play on Moss Mother
/// (2026-12-21): doors not closed or not opened on the client, a corpse that keeps playing its death animation there. The SSMP mod does not sync BattleScene, so for now every
/// difference is a WARNING (scenario step "arenaCompare", watch-sync kind "arena"), never a failure. Compare/Inside are pure (ArenaSyncSelfTest).
/// </summary>
public static class ArenaSync {
    /// <summary>Bodies further apart than this are listed, for information.</summary>
    public const double CorpseApart = 3;

    /// <summary>This far apart it is a fault: one player finds the body, the other does not.</summary>
    public const double CorpseFarApart = 8;
    private const double GateSpanY = 15;

    public sealed record Diff(string Key, string Text);

    public sealed record Result(List<Diff> Diffs, bool? HostInside, bool? ClientInside, List<string> Skipped) {
        /// <summary>Worth knowing, no fault: where the same body lies on the two games.</summary>
        public List<string> Info { get; init; } = new();
    }

    private static double N(JsonNode? n) => Hx.Num(n) ?? 0;

    private static IEnumerable<JsonObject> Objs(JsonNode? n) => (n as JsonArray ?? []).OfType<JsonObject>();

    private static string Short(string path) => path.Length <= 60 ? path : "..." + path[^57..];

    /// <summary>Is the hero inside this arena: in the battle's trigger or a camera lock area, else between its outermost gates. null = the arena has no shape to tell by.</summary>
    public static bool? Inside(JsonNode? hero, IEnumerable<JsonNode> rects, IReadOnlyList<JsonObject> gates) {
        if (hero == null) return null;
        var x = N(hero["x"]);
        var y = N(hero["y"]);
        var any = false;
        foreach (var r in rects) {
            any = true;
            if (x >= N(r["minX"]) && x <= N(r["maxX"]) && y >= N(r["minY"]) && y <= N(r["maxY"])) return true;
        }

        if (gates.Count >= 2) {
            any = true;
            if (x >= gates.Min(g => N(g["x"])) && x <= gates.Max(g => N(g["x"])) && gates.Any(g => Math.Abs(y - N(g["y"])) <= GateSpanY)) return true;
        }

        return any ? false : null;
    }

    private static IEnumerable<JsonNode> Rects(JsonObject? battle) {
        if (battle?["trigger"]?["bounds"] is { } t) yield return t;
        foreach (var r in battle?["camLocks"]?["bounds"] as JsonArray ?? []) if (r != null) yield return r;
    }

    private static Dictionary<string, JsonObject> ByPath(IEnumerable<JsonObject> list) {
        var res = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var g in list.GroupBy(o => (string?) o["path"] ?? "?")) {
            var i = 0;
            foreach (var o in g.OrderBy(o => N(o["x"])).ThenBy(o => N(o["y"]))) res[i++ == 0 ? g.Key : $"{g.Key}#{i}"] = o;
        }

        return res;
    }

    /// <summary>
    /// <paramref name="afterEnd"/>: the boss is defeated, so doors count wherever the heroes stand; before that only when neither hero is known to be outside the arena.
    /// A battle that either game calls completed is treated as ended. <paramref name="corpses"/>: also compare what is left of the dead.
    /// </summary>
    public static Result Compare(JsonNode host, JsonNode client, string hostName, string clientName, bool afterEnd, bool corpses) {
        var diffs = new List<Diff>();
        var skipped = new List<string>();
        bool? hostIn = null, clientIn = null;
        if ((string?) host["scene"] != (string?) client["scene"]) {
            skipped.Add($"not in the same scene ({hostName} {host["scene"]}, {clientName} {client["scene"]})");
            return new Result(diffs, null, null, skipped);
        }

        static bool? Worst(bool? a, bool? b) => a == false || b == false ? false : a == true || b == true ? true : null;

        void Doors(Dictionary<string, JsonObject> hg, Dictionary<string, JsonObject> cg, IEnumerable<JsonNode> rects, bool ended, string where) {
            if (hg.Count == 0 && cg.Count == 0) return;
            var shapes = rects.ToList();
            var all = hg.Values.Concat(cg.Values).ToList();
            var hi = Inside(host["hero"], shapes, all);
            var ci = Inside(client["hero"], shapes, all);
            hostIn = Worst(hostIn, hi);
            clientIn = Worst(clientIn, ci);
            if (!ended && (hi == false || ci == false)) {
                skipped.Add($"doors of {where}: {(hi == false ? hostName : clientName)} is outside the arena");
                return;
            }

            foreach (var path in hg.Keys.Union(cg.Keys, StringComparer.Ordinal)) {
                var h = hg.GetValueOrDefault(path);
                var c = cg.GetValueOrDefault(path);
                var hc = (bool?) h?["closed"];
                var cc = (bool?) c?["closed"];
                if (h == null || c == null) {
                    if ((hc ?? cc) == true) diffs.Add(new Diff("gate|" + path, $"door {Short(path)}: closed on {(h != null ? hostName : clientName)}, missing on {(h != null ? clientName : hostName)}"));
                } else if (hc != null && cc != null && hc != cc) {
                    diffs.Add(new Diff("gate|" + path, $"door {Short(path)}: {(hc == true ? "closed" : "open")} on {hostName} ({h["state"]}), {(cc == true ? "closed" : "open")} on {clientName} ({c["state"]})"));
                }
            }
        }

        var hb = ByPath(Objs(host["battleScenes"]));
        var cb = ByPath(Objs(client["battleScenes"]));
        foreach (var path in hb.Keys.Union(cb.Keys, StringComparer.Ordinal)) {
            var h = hb.GetValueOrDefault(path);
            var c = cb.GetValueOrDefault(path);
            var ended = afterEnd || (bool?) h?["completed"] == true || (bool?) c?["completed"] == true;
            if (h == null || c == null) {
                diffs.Add(new Diff("battle|" + path, $"battle {Short(path)}: only on {(h != null ? hostName : clientName)}"));
            } else {
                foreach (var key in new[] { "started", "completed" })
                    if ((bool?) h[key] is { } a && (bool?) c[key] is { } b && a != b)
                        diffs.Add(new Diff($"{key}|{path}", $"battle {Short(path)}: {key} {a} on {hostName}, {b} on {clientName}"));
                if ((bool?) h["started"] == true && (bool?) c["started"] == true && (long?) Hx.Long(h["currentWave"]) != Hx.Long(c["currentWave"]))
                    diffs.Add(new Diff("wave|" + path, $"battle {Short(path)}: wave {h["currentWave"]} on {hostName}, {c["currentWave"]} on {clientName}"));
                if ((bool?) h["camLocks"]?["active"] is { } hl && (bool?) c["camLocks"]?["active"] is { } cl && hl != cl)
                    diffs.Add(new Diff("camlocks|" + path, $"battle {Short(path)}: camera locks {(hl ? "on" : "off")} on {hostName}, {(cl ? "on" : "off")} on {clientName}"));
            }

            Doors(ByPath(Objs(h?["gates"])), ByPath(Objs(c?["gates"])), Rects(h).Concat(Rects(c)), ended, Short(path));
        }

        Doors(ByPath(Objs(host["gates"])), ByPath(Objs(client["gates"])), [], afterEnd, "the scene");
        var info = new List<string>();
        if (corpses) CorpseDiffs(host, client, hostName, clientName, diffs, info);
        return new Result(diffs, hostIn, clientIn, skipped) { Info = info };
    }

    private static string CorpseName(JsonObject o) {
        var n = ((string?) o["name"] ?? "?").Replace("(Clone)", "").Trim();
        var i = n.LastIndexOf(" (", StringComparison.Ordinal);
        return i > 0 && n.EndsWith(')') && n[(i + 2)..^1].All(char.IsDigit) ? n[..i] : n;
    }

    /// <summary>Holders of other objects, for a plugin that does not say what is drawn: what is in them is listed by itself.</summary>
    private static readonly string[] Folders = ["Corpses", "Corpse Projectiles"];

    private static string At(JsonObject o) => FormattableString.Invariant($"({N(o["x"]):0.#},{N(o["y"]):0.#})");

    private static double Apart(JsonNode a, JsonNode b) => Math.Sqrt(Math.Pow(N(a["x"]) - N(b["x"]), 2) + Math.Pow(N(a["y"]) - N(b["y"]), 2));

    private static void CorpseDiffs(JsonNode host, JsonNode client, string hostName, string clientName, List<Diff> diffs, List<string> info) {
        // only what a player can see; boss-named helpers without an animator (particles, hit boxes) say nothing about the body
        static Dictionary<string, List<JsonObject>> Group(JsonNode s) => Objs(s["corpses"])
            .Where(o => (bool?) o["drawn"] != false && !(o["drawn"] == null && Folders.Contains(CorpseName(o))))
            .Where(o => ((string?) o["name"])?.StartsWith("Corpse", StringComparison.Ordinal) == true || o["clip"] != null)
            .GroupBy(CorpseName).ToDictionary(g => g.Key, g => g.OrderBy(o => N(o["x"])).ToList(), StringComparer.Ordinal);
        var h = Group(host);
        var c = Group(client);
        foreach (var name in h.Keys.Union(c.Keys, StringComparer.Ordinal)) {
            var a = h.GetValueOrDefault(name) ?? [];
            var b = c.GetValueOrDefault(name) ?? [];
            if (a.Count != b.Count) {
                // where the ones are that are seen, and how far that is from who sees them
                string Seen(List<JsonObject> list, JsonNode game, string who) => list.Count == 0 ? $"0 on {who}"
                    : $"{list.Count} on {who} (" + string.Join(", ", list.Take(3).Select(o => At(o) + (game["hero"] is { } hero
                        ? FormattableString.Invariant($", {Apart(o, hero):0} units from the player") : ""))) + ")";
                diffs.Add(new Diff("corpse-count|" + name, $"corpse/body '{name}': {Seen(a, host, hostName)}, {Seen(b, client, clientName)}"));
                continue;
            }

            for (var i = 0; i < a.Count; i++) {
                string Anim(JsonObject o) => (bool?) o["playing"] == true ? $"playing '{o["clip"]}'" : $"still on '{o["clip"]}'";
                if ((bool?) a[i]["playing"] != (bool?) b[i]["playing"] || (string?) a[i]["clip"] != (string?) b[i]["clip"])
                    diffs.Add(new Diff($"corpse-anim|{name}|{i}", $"corpse/body '{name}' at {At(a[i])}: {hostName} {Anim(a[i])}, {clientName} {Anim(b[i])}"));
                var d = Apart(a[i], b[i]);
                if (d > CorpseFarApart)
                    diffs.Add(new Diff($"corpse-pos|{name}|{i}", FormattableString.Invariant($"corpse/body '{name}': {d:0.0} units apart, {At(a[i])} on {hostName}, {At(b[i])} on {clientName}")));
                else if (d > CorpseApart)
                    info.Add(FormattableString.Invariant($"corpse/body '{name}': {d:0.0} units apart, {At(a[i])} on {hostName}, {At(b[i])} on {clientName}"));
            }
        }
    }

    /// <summary>Differences present in both looks (a closing door or a delayed message is not a finding).</summary>
    public static List<Diff> Lasting(Result first, Result second) {
        var keys = first.Diffs.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        return second.Diffs.Where(d => keys.Contains(d.Key)).ToList();
    }

    /// <summary>The scenario step: looks twice (<paramref name="againMs"/> apart) after <paramref name="delayMs"/>. Never fails; what it cannot do it says in "skipped".</summary>
    public static async Task<JsonObject> Run(IHarnessBackend b, string host, string client, string? bossName, bool afterEnd, int delayMs, int againMs, CancellationToken ct) {
        var res = new JsonObject { ["phase"] = afterEnd ? "end" : "start" };
        var warnings = new JsonArray();
        var skipped = new JsonArray();
        res["warnings"] = warnings;
        res["skipped"] = skipped;
        await Task.Delay(Math.Max(0, delayMs), ct);

        async Task<Result?> Look() {
            var states = new List<JsonNode>();
            foreach (var i in new[] { host, client }) {
                var args = new JsonObject();
                if (!string.IsNullOrEmpty(bossName)) args["name"] = bossName;
                var r = await Hx.Call(b, i, "arena/state", args, 20000);
                if (!Hx.Ok(r) || Hx.R(r) is not { } s) {
                    skipped.Add($"arena/state on {i}: {Hx.Err(r)}");
                    return null;
                }

                states.Add(s);
                res[i] = s.DeepClone();
            }

            return Compare(states[0], states[1], host, client, afterEnd, afterEnd);
        }

        var first = await Look();
        if (first == null) return res;
        var second = first;
        if (first.Diffs.Count > 0) {
            await Task.Delay(Math.Max(0, againMs), ct);
            second = await Look() ?? first;
        }

        foreach (var d in Lasting(first, second)) warnings.Add(d.Text);
        foreach (var s in second.Skipped) skipped.Add(s);
        res["info"] = new JsonArray(second.Info.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
        res["inside"] = new JsonObject { [host] = second.HostInside, [client] = second.ClientInside };
        return res;
    }
}
