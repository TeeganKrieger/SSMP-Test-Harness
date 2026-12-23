using System.Globalization;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>What a builtin flow reports to a driver (the session runner): one evidence line, issues, metrics.</summary>
public sealed class FlowResult {
    public string Evidence { get; set; } = "";
    public List<string> Issues { get; } = new();
    public JsonObject Metrics { get; } = new();
    public string? ReportPath { get; set; }
    /// <summary>Per-unit outcomes (entity types of a scene batch, world flags ...): session rows + results ledger.</summary>
    public List<UnitOutcome> Units { get; } = new();
    public JsonObject ToJson() => new() {
        ["evidence"] = Evidence, ["issues"] = new JsonArray(Issues.Select(i => (JsonNode) JsonValue.Create(i)!).ToArray()),
        ["metrics"] = Metrics.DeepClone(), ["report"] = ReportPath
    };
}

/// <summary>Ambient state of the currently running flow: cancellation (session step timeout) and its result.</summary>
public static class FlowContext {
    private static readonly AsyncLocal<CancellationToken> CtLocal = new();
    private static readonly AsyncLocal<FlowResult?> ResultLocal = new();
    public static CancellationToken Ct { get => CtLocal.Value; set => CtLocal.Value = value; }
    public static FlowResult? Current { get => ResultLocal.Value; set => ResultLocal.Value = value; }
    /// <summary>The result object to fill in (a throw-away one outside a session).</summary>
    public static FlowResult Result => Current ??= new FlowResult();
    /// <summary>Set by a running session: forces an instance back to a working state (to-main-menu + the plan's rebring steps); false = it is dead now. Null outside a session.</summary>
    public static Func<string, Task<bool>>? ForceRecover { get; set; }
}

/// <summary>
/// Which of several listed copies of one entity is the real one (the one simulated/shown on that player). SSMP keeps the deactivated original (stale hp, isDead) next to the live
/// "(Clone)" on a client, both with the same ssmpId; a lookup that takes the first match reads the stale one. The plugin marks the live copy with <c>live: true</c>; against an older
/// plugin the active copy (then the copy of the live role) wins. All name comparisons ignore the "(Clone)" suffix (<see cref="SSMPTestHarness.Shared.EntityLive"/>).
/// </summary>
public static class EntityPick {
    /// <summary>Sort key, lower is better: live=true first (field from the plugin), else active copies first, then the live role when the scene-host state is known.</summary>
    public static int Key(JsonObject e, bool? isSceneHost = null) {
        if (e["live"] is JsonValue lv && lv.TryGetValue<bool>(out var live)) return live ? 0 : 10;
        var active = (bool?) e["active"] != false;
        return SSMPTestHarness.Shared.EntityLive.Rank(active, isSceneHost == null ? null : (string?) e["ssmpRole"], SSMPTestHarness.Shared.EntityLive.LiveRole(isSceneHost)) + 1;
    }

    /// <summary>The live copy among <paramref name="candidates"/> (first one when equal); null for an empty list.</summary>
    public static JsonObject? Live(IEnumerable<JsonNode?> candidates, bool? isSceneHost = null) =>
        candidates.OfType<JsonObject>().Select((e, i) => (e, i)).OrderBy(x => Key(x.e, isSceneHost)).ThenBy(x => x.i).Select(x => x.e).FirstOrDefault();

    /// <summary>The live copy of an ssmpId in an entities list; null when the id is not listed.</summary>
    public static JsonObject? BySsmpId(JsonNode? entities, string ssmpId, bool? isSceneHost = null) =>
        Live((entities as JsonArray ?? []).Where(e => (string?) e?["ssmpId"]?.ToString() == ssmpId), isSceneHost);

    /// <summary>The live copy of an entity name ("Skull King" finds "Skull King(Clone)" too).</summary>
    public static JsonObject? ByName(JsonNode? entities, string name, bool? isSceneHost = null) =>
        Live((entities as JsonArray ?? []).Where(e => SSMPTestHarness.Shared.EntityLive.SameName((string?) e?["name"], name)), isSceneHost);
}

/// <summary>Small helpers shared by the builtin flows.</summary>
public static class Hx {
    public static async Task<JsonObject> Call(IHarnessBackend b, string instance, string command, JsonObject? args, int timeoutMs) {
        FlowContext.Ct.ThrowIfCancellationRequested();
        try {
            var t = b.Call(instance, command, args, timeoutMs);
            var done = await Task.WhenAny(t, Task.Delay(timeoutMs + 15000, FlowContext.Ct));
            FlowContext.Ct.ThrowIfCancellationRequested();
            if (done != t) return Fail("timeout", $"{command} on {instance} gave no answer within {timeoutMs + 15000} ms");
            return await t;
        } catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or Daemon.HubException) {
            if (FlowContext.Ct.IsCancellationRequested) throw new OperationCanceledException(FlowContext.Ct);
            // "An error occurred while sending the request" alone says nothing: the inner exception does
            return Fail("transport", e.GetBaseException() is { } inner && inner != e ? $"{e.Message} ({inner.GetType().Name}: {inner.Message})" : e.Message);
        }
    }

    public static JsonObject Fail(string code, string message) =>
        new() { ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    public static bool Ok(JsonObject r) => (bool?) r["ok"] == true;
    public static string Err(JsonObject r) => r["error"] is JsonObject e ? $"{(string?) e["code"]}: {(string?) e["message"]}" : "failed";
    public static JsonNode? R(JsonObject r) => r["result"];
    public static double? Num(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<double>(out var d) ? d : v.TryGetValue<int>(out var i) ? i : v.TryGetValue<long>(out var l) ? l : null) : null;
    public static long? Long(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) ? (long) d : null) : null;
    public static string F(double d, string fmt = "0.#") => d.ToString(fmt, CultureInfo.InvariantCulture);
    public static string Trunc(string? s, int n) => s == null ? "" : s.Length <= n ? s : s[..(n - 1)] + "…";
    public static string Md(string? s) => (s ?? "").Replace("|", "\\|").Replace("\n", " ").Replace("`", "'");

    public static string Var(IReadOnlyDictionary<string, string> v, string name, string def = "") => v.TryGetValue(name, out var x) && x.Length > 0 ? x : def;
    public static int IntVar(IReadOnlyDictionary<string, string> v, string name, int def) => int.TryParse(Var(v, name), out var x) ? x : def;
    public static bool BoolVar(IReadOnlyDictionary<string, string> v, string name, bool def) => Var(v, name, def ? "true" : "false") is "true" or "1" or "yes";
    public static List<string> ListVar(IReadOnlyDictionary<string, string> v, string name) =>
        Var(v, name).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public static async Task<List<string>> Connected(IHarnessBackend b) =>
        (await b.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().ToList();

    /// <summary>Which instance should be the SSMP scene host of an entity check: var sceneHostInstance = "host" (default) | "client" | an instance name.</summary>
    public static string PreferredSceneHost(IReadOnlyDictionary<string, string> vars, string host, string client) {
        var v = Var(vars, "sceneHostInstance", "host");
        return v == "client" || v == client ? client : host;
    }

    /// <summary>
    /// Loads a scene on both instances. Serial (default): <paramref name="first"/> loads and is in the scene before <paramref name="second"/> loads, which
    /// makes <paramref name="first"/> the SSMP scene host deterministically (first one in the room). Parallel (serial=false) is faster but a coin toss.
    /// Returns the load results (first, second).
    /// </summary>
    public static async Task<List<(string instance, JsonObject result)>> LoadOrdered(IHarnessBackend b, string first, string second, string scene, string gate, int loadMs, bool serial) {
        // Never gate-less: without an entry gate the game does not run the hero's EnterScene and the hero stays uncontrollable.
        if (string.IsNullOrEmpty(gate)) gate = "left1";
        var entryGate = gate;
        JsonObject Args() => new() { ["scene"] = scene, ["gate"] = entryGate };
        if (!serial) {
            var both = await Task.WhenAll(new[] { first, second }.Select(async i => (i, r: await Call(b, i, "scene/load", Args(), loadMs))));
            return both.Select(x => (x.i, x.r)).ToList();
        }

        var res = new List<(string, JsonObject)>();
        var r1 = await Call(b, first, "scene/load", Args(), loadMs);
        res.Add((first, r1));
        if (!Ok(r1)) return res;
        var why = await WaitInScene(b, first, scene, 30000) ?? await EnsureHeroReady(b, first, scene, entryGate, loadMs);
        if (why != null) { res[0] = (first, new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["message"] = why } }); return res; }
        // SSMP needs a moment to register the first player as the scene's host before the second enters.
        await Task.Delay(1000, FlowContext.Ct);
        var r2 = await Call(b, second, "scene/load", Args(), loadMs);
        if (Ok(r2) && await WaitInScene(b, second, scene, 30000) == null && await EnsureHeroReady(b, second, scene, entryGate, loadMs) is { } why2)
            r2 = new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["message"] = why2 } };
        res.Add((second, r2));
        return res;
    }

    /// <summary>
    /// After a scene load (e.g. out of a cutscene, the Bay_Treasure_Island arrival): waits for a hero that accepts input (or sits on a bench), taking control back
    /// (cutscene/skip, hero/regain-control force) and, when that does not help, loading the scene AGAIN with an explicit gate. Null = ready, else the reason.
    /// </summary>
    public static async Task<string?> EnsureHeroReady(IHarnessBackend b, string instance, string scene, string gate, int loadMs) {
        for (var round = 0; round < 2; round++) {
            var deadline = DateTime.UtcNow.AddSeconds(round == 0 ? 20 : 40);
            var skipped = 0;
            var regained = 0;
            var elsewhere = new WrongRoom(scene, null);
            while (DateTime.UtcNow < deadline) {
                var st = await Call(b, instance, "status", null, 10000);
                if (Ok(st)) {
                    var g = R(st)?["game"];
                    var h = R(st)?["hero"];
                    var gs = (string?) g?["gameState"];
                    if (gs == "MAIN_MENU") return "instance is at the main menu";
                    if (elsewhere.See(g, DateTime.UtcNow) is { } moved) {
                        // the reload below may still bring the hero there; after it, this is the answer
                        if (round > 0) return moved;
                        break;
                    }

                    if ((string?) g?["scene"] == scene && (bool?) g?["isInSceneTransition"] != true && h != null && (h["acceptingInput"] == null || (bool?) h["acceptingInput"] == true || (bool?) h["atBench"] == true)) return null;
                    if (gs == "CUTSCENE" && skipped++ < 3) await Call(b, instance, "cutscene/skip", new JsonObject { ["untilDone"] = true }, 60000);
                    else if (gs == "PLAYING" && h != null && OpeningLock.Holds((string?) g?["scene"], (bool?) h["controlRelinquished"] == true, (bool?) h["acceptingInput"] == true, (bool?) h["atBench"] == true)) {
                        // the opening lock: only Bind releases it, control is never taken back
                        await Call(b, instance, "input", new JsonObject { ["wait"] = true, ["timeline"] = new JsonArray(new JsonObject { ["action"] = "bind", ["pressMs"] = 1500 }) }, 10000);
                        await Task.Delay(3000, FlowContext.Ct);
                    } else if (gs == "PLAYING" && h != null && (bool?) g?["isInSceneTransition"] != true && regained++ < 3) await Call(b, instance, "hero/regain-control", new JsonObject { ["force"] = true }, 5000);
                }

                await Task.Delay(1000, FlowContext.Ct);
            }

            if (round == 0) {
                var r = await Call(b, instance, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = gate }, loadMs);
                if (!Ok(r)) return $"hero not controllable in {scene}; reload with gate {gate} failed: {Err(r)}";
                if (await WaitInScene(b, instance, scene, 30000) is { } why) return why;
            }
        }

        return $"hero in {scene} is still not controllable after skipping cutscenes, regaining control and a reload with gate {gate}";
    }

    /// <summary>Waits until the instance is in gameplay in <paramref name="scene"/> (not transitioning). Returns null or the reason.</summary>
    public static async Task<string?> WaitInScene(IHarnessBackend b, string instance, string scene, int timeoutMs) {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        string last = "no status";
        var elsewhere = new WrongRoom(scene, null);
        while (DateTime.UtcNow < deadline) {
            var st = await Call(b, instance, "status", null, 10000);
            if (Ok(st)) {
                var g = R(st)?["game"];
                var sc = (string?) g?["scene"];
                last = $"scene {sc}, {(string?) g?["gameState"]}{((bool?) g?["isInSceneTransition"] == true ? ", transition" : "")}";
                if (sc == scene && (bool?) g?["isInSceneTransition"] != true && (string?) g?["gameState"] == "PLAYING" && R(st)?["hero"] != null) return null;
                if ((string?) g?["gameState"] == "MAIN_MENU") return "instance is at the main menu";
                if (elsewhere.See(g, DateTime.UtcNow) is { } moved) return moved;
            } else last = Err(st);

            await Task.Delay(400, FlowContext.Ct);
        }

        return $"not in {scene} after {timeoutMs} ms ({last})";
    }

    /// <summary>Warning/error log lines of an instance since an event seq, deduplicated (digits ignored).</summary>
    public static async Task<List<string>> NewErrors(IHarnessBackend b, string instance, long since, int max = 8) {
        var seen = new Dictionary<string, (string msg, int n)>();
        try {
            var ev = await b.Events(instance, since, 1000, "log");
            foreach (var e in (ev["events"] as JsonArray ?? []).OfType<JsonObject>()) {
                var level = (string?) e["level"] ?? "";
                if (!(level.Contains("Warning") || level.Contains("Error") || level.Contains("Fatal"))) continue;
                var msg = (string?) e["message"] ?? "";
                var key = System.Text.RegularExpressions.Regex.Replace(msg, @"\d+", "#");
                if (key.Length > 200) key = key[..200];
                seen[key] = seen.TryGetValue(key, out var x) ? (x.msg, x.n + 1) : (Trunc(msg, 300), 1);
            }
        } catch (Exception e) when (e is HttpRequestException or Daemon.HubException) {
            // best effort
        }

        return seen.Values.Take(max).Select(x => $"{x.msg}{(x.n > 1 ? $" x{x.n}" : "")}").ToList();
    }

    public static string? BaseName(string? name) {
        if (name == null) return null;
        var n = SSMPTestHarness.Shared.EntityLive.RemoveCloneMarkers(name);
        while (true) {
            var m = System.Text.RegularExpressions.Regex.Match(n, @"^(.*?)\s*\(\d+\)$");
            if (!m.Success) break;
            n = m.Groups[1].Value.Trim();
        }

        return n;
    }

    /// <summary>Atomic write (temp + move) so a crash never leaves a half-written state file.</summary>
    public static void WriteAtomic(string path, string text) {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // unique temp name per write: two sessions (processes/threads) writing the same file must not collide on one ".tmp"
        var tmp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try {
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, true);
        } finally {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
    }
}

/// <summary>Reads "A:B,C:D" pair lists (host:client) or the plain list "a,b,c,d" (consecutive pairs).</summary>
internal static class Pairs {
    public static List<(string name, string host, string client)> Parse(string text) {
        var res = new List<(string, string, string)>();
        var items = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Any(i => i.Contains(':'))) {
            foreach (var it in items) {
                var p = it.Split(':');
                if (p.Length != 2) throw new CliError($"pair '{it}' must be host:client");
                res.Add((((char) ('A' + res.Count)).ToString(), p[0], p[1]));
            }
        } else {
            for (var i = 0; i + 1 < items.Length; i += 2) res.Add((((char) ('A' + res.Count)).ToString(), items[i], items[i + 1]));
            if (items.Length % 2 == 1) throw new CliError("--pairs: odd number of instances");
        }

        if (res.Count == 0) throw new CliError("--pairs: no pairs given (e.g. pc-a:pc-a-2,pc-a-3:pc-a-4)");
        return res;
    }
}
