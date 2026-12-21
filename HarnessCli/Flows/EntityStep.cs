using System.Text.Json.Nodes;
using HarnessCli.Client;
using Check = HarnessCli.Flows.EntityTypeCheck.Check;

namespace HarnessCli.Flows;

/// <summary>Anim comparison state of one entity: windowed clip matching plus the per-sample host/client clips kept as report evidence.</summary>
internal sealed class AnimTrack {
    public int Same, Total;
    private readonly List<string?> _h = new(), _c = new();
    public readonly JsonArray Samples = new();
    private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();

    /// <summary>The clip of the animator SSMP syncs (plugin field animSync); old plugins only have the single "anim" field.</summary>
    internal static string? Clip(JsonObject e) => e["animSync"] != null ? (string?) e["animSync"]!["clip"] : (string?) e["anim"];

    /// <summary>A sample matches when the clip equals one the other side showed within the last <paramref name="window"/> samples.</summary>
    public void Add(JsonObject h, JsonObject c, int window) {
        string? ah = Clip(h), ac = Clip(c);
        if (ah == null && ac == null) return;
        _h.Add(ah); _c.Add(ac);
        if (_h.Count > window) { _h.RemoveAt(0); _c.RemoveAt(0); }
        Total++;
        var same = ah == ac || (ac != null && _h.Contains(ac)) || (ah != null && _c.Contains(ah));
        if (same) Same++;
        if (Samples.Count < 300) Samples.Add(new JsonObject { ["tMs"] = _sw.ElapsedMilliseconds, ["host"] = ah, ["client"] = ac, ["match"] = same, ["hostAnimator"] = (string?) h["animSync"]?["path"], ["clientAnimator"] = (string?) c["animSync"]?["path"] });
    }

    public bool Pass => Total == 0 || Same * 5 >= Total;
}

/// <summary>Transform z comparison of one entity (host vs client), sampled with the other checks. Hard only when the host z moved or differs from its first-seen (scene) z.</summary>
internal sealed class ZTrack {
    private double? _min, _max, _first, _first0, _maxDiff, _lastH, _lastC;

    public void Add(JsonObject h, JsonObject c) {
        if (Hx.Num(h["z"]) is not { } zh || Hx.Num(c["z"]) is not { } zc) return;
        _min = Math.Min(_min ?? zh, zh); _max = Math.Max(_max ?? zh, zh);
        _first ??= zh; _first0 ??= Hx.Num(h["z0"]);
        _maxDiff = Math.Max(_maxDiff ?? 0, Math.Abs(zh - zc)); _lastH = zh; _lastC = zc;
    }

    public EntityTypeCheck.Check Result(JsonObject info) {
        if (_maxDiff == null) return new("z", true, "no z in the entity data (old plugin)", true);
        var moved = _max!.Value - _min!.Value > 0.01;
        var off = _first0 != null && Math.Abs(_first!.Value - _first0.Value) > 0.01;
        var ok = _maxDiff.Value <= 0.05;
        var hard = moved || off;
        info["z"] = new JsonObject { ["host"] = _lastH, ["client"] = _lastC, ["maxDiff"] = Math.Round(_maxDiff.Value, 4), ["hostMin"] = _min, ["hostMax"] = _max, ["hostInitial"] = _first0, ["hard"] = hard };
        return new("z", ok || !hard,
            $"{(ok ? "ok" : "FAIL" + (hard ? "" : " (informational: host z static and equal to its first-seen z)"))}: host z {Hx.F(_lastH ?? 0)} client z {Hx.F(_lastC ?? 0)} max diff {Hx.F(_maxDiff.Value)} (tol 0.05); host z range {Hx.F(_min.Value)}..{Hx.F(_max.Value)}, first-seen {Hx.F(_first0 ?? 0)}");
    }
}

/// <summary>Steps shared by entity-type-check and entity-scene-check: precondition, damage hit, not-active-on-host evidence.</summary>
internal static class EntityStep {
    /// <summary>null = fine. Host original/scene-host copy and the client clone must both be active and alive before any hit.</summary>
    internal static string? Stale(JsonObject? host, JsonObject? client) {
        string? W(string side, JsonObject? e) => e == null ? $"{side} gone" : (bool?) e["destroyed"] == true ? $"{side} destroyed" : (bool?) e["isDead"] == true ? $"{side} isDead" : (bool?) e["active"] == false ? $"{side} inactive" : null;
        var s = new[] { W("host", host), W("client", client) }.Where(x => x != null).ToList();
        return s.Count == 0 ? null : string.Join(", ", s) + $" (host: {KillJudge.Describe(host)}; client: {KillJudge.Describe(client)})";
    }

    internal static Check StaleCheck(string why) => new("precondition", false, "stale state: " + why, Status: "precondition-stale-state");

    /// <summary>Evidence when the type exists on the scene host but is inactive (and alive): activeSelf / activeInHierarchy and the first inactive ancestor. Null when there is no such object.</summary>
    internal static JsonObject? InactiveOnHost(List<JsonObject> hostEnts, string type, string? path) {
        var e = hostEnts.Where(x => ((string?) x["ssmpRole"] == null || (string?) x["ssmpRole"] == "host") && EntityTypeCheck.Matches(x, type) && (bool?) x["destroyed"] != true && (bool?) x["isDead"] != true && (bool?) x["active"] == false)
            .OrderBy(x => TargetPicker.Score(x, type, path)).FirstOrDefault();
        if (e == null) return null;
        var parents = e["parents"] as JsonArray ?? [];
        var firstOff = parents.OfType<JsonObject>().FirstOrDefault(p => (bool?) p["activeSelf"] == false);
        return new JsonObject {
            ["name"] = (string?) e["name"], ["path"] = (string?) e["path"], ["activeSelf"] = e["activeSelf"]?.DeepClone(), ["activeInHierarchy"] = e["active"]?.DeepClone(),
            ["inactiveAncestor"] = (string?) firstOff?["name"], ["parents"] = parents.DeepClone()
        };
    }

    /// <summary>Status of a check whose object is inactive on the scene host at arrival (encounter already beaten, story state): the type cannot be tested in this world state. Never a pass, not a sync bug.</summary>
    public const string NotTestable = "not-testable";

    internal static bool IsNotTestable(Check c) => c.Status == NotTestable;

    /// <summary>True when something failed and every failure is "not testable in this world state" (no real failure among them).</summary>
    internal static bool OnlyNotTestable(IEnumerable<Check> failed) { var l = failed.ToList(); return l.Count > 0 && l.All(IsNotTestable); }

    /// <summary>The flag(s) that gate a boss-type entity where bosses.json knows them (defeatedFlags of the boss entry with that entity type or boss entity name); null when unknown.</summary>
    internal static string? GateOf(string? type, string? entityName) {
        var file = Overrides.Find("data", "bosses.json", [Path.Combine(AppContext.BaseDirectory, "data"), "data"]);
        if (file == null) return null;
        System.Text.Json.Nodes.JsonNode? doc;
        try { doc = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException) { return null; }
        return GateIn(doc as JsonObject, type, entityName);
    }

    internal static string? GateIn(JsonObject? doc, string? type, string? entityName) {
        string N(string? x) => System.Text.RegularExpressions.Regex.Replace(x ?? "", "[^A-Za-z0-9]", "").ToLowerInvariant();
        var flags = new List<string>();
        foreach (var b in (doc?["bosses"] as JsonArray ?? []).OfType<JsonObject>()) {
            var hit = (N(type).Length > 0 && N((string?) b["entityType"]) == N(type)) || (!string.IsNullOrEmpty(entityName) && SSMPTestHarness.Shared.EntityLive.SameName((string?) b["bossEntityName"], entityName));
            if (!hit) continue;
            foreach (var f in (b["defeatedFlags"] as JsonArray ?? []).Select(x => x?.ToString()).Where(x => !string.IsNullOrEmpty(x))) if (!flags.Contains(f!)) flags.Add(f!);
        }

        return flags.Count == 0 ? null : string.Join(", ", flags);
    }

    internal static string NotActiveDetail(JsonObject ev, string? type = null) {
        var gate = (string?) ev["gate"] ?? GateOf(type, (string?) ev["name"]);
        ev["gate"] = gate;
        var chain = string.Join(" < ", (ev["parents"] as JsonArray ?? []).OfType<JsonObject>().Take(6).Select(p => $"{p["name"]}[{((bool?) p["activeSelf"] == true ? "on" : "OFF")}]"));
        return $"not testable in this world state (not-active-on-host): '{ev["name"]}' is present but inactive on the scene host at arrival (activeSelf={ev["activeSelf"]?.ToString() ?? "?"}, activeInHierarchy={ev["activeInHierarchy"]?.ToString() ?? "?"}"
               + $"{(ev["inactiveAncestor"] != null ? $", inactive ancestor '{ev["inactiveAncestor"]}'" : "")}; parents: {chain}); {(gate != null ? $"gated by {gate} (the encounter is probably already beaten in this world); " : "gating flag not known; ")}save-state issue, not forced active, never counted as a pass";
    }

    internal static Check NotActiveCheck(string name, JsonObject ev, string? type = null) => new(name, false, NotActiveDetail(ev, type), Status: NotTestable);

    internal sealed record DamageResult(Check Check, bool Lethal, double? HpAfter, double? HpBefore);

    /// <summary>
    /// The 'damage' step: the client hits for 1 and the host must show the hp the plugin says the hit left (hpBefore - appliedDamage). A hit that leaves hp &lt;= 0
    /// (tiny-hp enemies: the difficulty multiplier turns 1 raw into 2 applied) is the kill: skipped here, the kill step judges it without a second hit.
    /// </summary>
    internal static async Task<DamageResult> Damage(IHarnessBackend backend, string client, long? id, double hp0, Func<Task<(double? host, double? client)>> readHp, int pollMs, CancellationToken ct) {
        if (hp0 <= 1) return new(new Check("damage", true, $"hp {hp0}: the kill step covers it", true), false, null, null);
        var hit = await Hx.Call(backend, client, "entities/damage", new JsonObject { ["ssmpId"] = id, ["amount"] = 1 }, 15000);
        if (!Hx.Ok(hit)) return new(new Check("damage", false, "client hit failed: " + Hx.Err(hit)), false, null, null);
        var r = Hx.R(hit);
        var before = Hx.Num(r?["hpBefore"]) ?? hp0;
        var after = Hx.Num(r?["hpAfter"]) ?? before - 1;
        var applied = Hx.Num(r?["appliedDamage"]) ?? before - after;
        var expected = Hx.Num(r?["appliedDamage"]) != null ? before - applied : after;
        if (after <= 0 || (bool?) r?["lethal"] == true)
            return new(new Check("damage", true, $"lethal: the 1-damage hit applied {applied} ({before}->{after}); the kill step covers it", true), true, after, before);
        if (after >= before) return new(new Check("damage", true, $"hit did not lower hp ({before}->{after}): invulnerable/armoured", true), false, after, before);
        double? hostHp = null, clientHp = null;
        for (var n = 0; n < 12; n++) {
            (hostHp, clientHp) = await readHp();
            if (hostHp != null && Math.Abs(hostHp.Value - expected) < 0.01 && clientHp != null && Math.Abs(clientHp.Value - expected) < 0.01) break;
            await Task.Delay(pollMs, ct);
        }

        return new(new Check("damage", hostHp != null && Math.Abs(hostHp.Value - expected) < 0.01, $"client hit {before}->{after} (applied {applied}); host hp {hostHp}, client hp {clientHp}"), false, after, before);
    }
}
