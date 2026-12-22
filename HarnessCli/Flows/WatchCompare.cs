using System.Globalization;
using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

// Pure comparison logic of `harness watch-sync` (no I/O, no clock: every call gets the time in seconds since the watch started).
// The runner (WatchSync.cs) only fetches data and prints; everything that decides "is this a sync problem" lives here and is selftested (WatchSelfTest.cs).

/// <summary>Thresholds of the live watch. Seconds unless stated otherwise. A difference is only reported once it has been seen in at least <see cref="MinSamples"/> consecutive samples AND for the "look" duration of its kind.</summary>
internal sealed class WatchConfig : ICloneable {
    public object Clone() => MemberwiseClone();
    public double PollSec = 5, FlagPollSec = 30;
    /// <summary>Both players must have been in the same scene, out of transitions and not paused for this long before entities are compared (scene load, late join, registration).</summary>
    public double SettleSec = 8;
    /// <summary>A pause between two samples longer than this breaks the continuity of every open difference (pause menu, transition, slow poll).</summary>
    public double GapSec = 60;
    public int MinSamples = 2;
    public double DeathLook = 5, DeathCertain = 12;
    public double ArenaLook = 5, ArenaCertain = 20;
    public double PresenceLook = 10, PresenceCertain = 30;
    public double HpLook = 8, HpCertain = 25;
    public double PosLook = 10, PosCertain = 25;
    public double DyingLook = 20;
    /// <summary>Position allowance: this plus DelaySec * host speed (units per second, estimated from the last two samples, capped).</summary>
    public double PosTol = 3.0, DelaySec = 1.0, SpeedCap = 30, PosFar = 12;
    /// <summary>After a revive event of an entity its differences are not counted for this long (the revive packet is in flight).</summary>
    public double ReviveGraceSec = 15;
    public double WorldLook = 45, WorldCertain = 120, WorldSettleSec = 20;
    public double EffectWindowSec = 6, RewardWindowSec = 20;
    public double FpsLow = 20, FpsCritical = 8, FpsLookSec = 15, FpsCertainSec = 45;
    public double HangRttSec = 3, HangLookSec = 6, HangCertainSec = 20;
}

internal enum Level { None = 0, Info = 1, Look = 2, Certain = 3 }

internal enum Life { Alive, Dying, Dead, Absent }

/// <summary>One synced entity as one player sees it (the live copy).</summary>
internal sealed record EntObs(string Id, string Type, string Name, double? X, double? Y, double? Hp, Life Life);

/// <summary>All synced entities of one player in its scene; <see cref="Unregistered"/> = HealthManagers without an SSMP id (not comparable, counted only).</summary>
internal sealed class SideSnap {
    public string? Scene;
    public bool? SceneHost;
    public Dictionary<string, EntObs> Ents = new(StringComparer.Ordinal);
    public int Unregistered;
}

/// <summary>What `status` says about one instance (the cheap per-poll call).</summary>
internal sealed record StatusObs(bool Ok, string? Scene, bool Transition, string? GameState, bool Paused, bool Entered, bool Connected, bool? SceneHost, string? Process,
    double? FpsAvg, double? FpsMin, double? Frame, bool Focused, string? Error = null) {
    public static StatusObs Down(string why) => new(false, null, false, null, false, false, false, null, null, null, null, null, true, why);

    public static StatusObs From(JsonObject resp) {
        if (!Hx.Ok(resp)) return Down(Hx.Err(resp));
        var r = Hx.R(resp) as JsonObject;
        var g = r?["game"];
        var s = r?["ssmp"];
        var perf = r?["harness"]?["perf"];
        return new StatusObs(true, (string?) g?["scene"], (bool?) g?["isInSceneTransition"] == true, (string?) g?["gameState"], (bool?) g?["paused"] == true, (bool?) g?["hasFinishedEnteringScene"] != false,
            (bool?) s?["connected"] == true, (bool?) s?["isSceneHost"], (string?) r?["harness"]?["processId"], Hx.Num(perf?["fpsAvg"]), Hx.Num(perf?["fpsMin"]), Hx.Num(g?["frame"]), (bool?) g?["focused"] != false);
    }
}

internal enum Gate { Down, Apart, Busy, Settling, Ready }

internal static class WatchNormalize {
    /// <summary>Name shown for an entity type: SSMP type, else the base name, else the object name without clone suffix.</summary>
    internal static string TypeOf(JsonObject e) =>
        (string?) e["ssmpType"] is { Length: > 0 } t ? t : (string?) e["baseName"] is { Length: > 0 } b ? b : SSMPTestHarness.Shared.EntityLive.StripClone((string?) e["name"]);

    /// <summary>
    /// The `entities` result of one instance as a comparable snapshot: ONE live copy per ssmpId (the plugin's live flag, entity root first; see EntityPick), dead = KillJudge classification,
    /// destroyed objects count only when they were dead when last seen (an alive destroyed object is "absent", it may be a stale entry of an earlier visit of the scene).
    /// </summary>
    internal static SideSnap Side(JsonObject? result) {
        var snap = new SideSnap { Scene = (string?) result?["scene"], SceneHost = (bool?) result?["isSceneHost"] };
        if (result == null) return snap;
        var list = (result["entities"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        foreach (var e in list) if (e["ssmpId"] == null) snap.Unregistered++;
        foreach (var g in list.Where(e => e["ssmpId"] != null).GroupBy(e => e["ssmpId"]!.ToString())) {
            var roots = g.Where(e => (bool?) e["ssmpRoot"] != false).ToList();
            var pick = EntityPick.Live(roots.Count > 0 ? roots : g.ToList(), snap.SceneHost);
            if (pick == null) continue;
            // an inactive copy that is not dead is not "there": the same as not listed
            var fate = KillJudge.FateOf(pick);
            var active = (bool?) pick["active"] != false;
            var life = fate == KillJudge.Fate.Dead && ((bool?) pick["isDead"] == true || (bool?) pick["destroyed"] == true) ? Life.Dead
                : !active ? Life.Absent : fate == KillJudge.Fate.Dying ? Life.Dying : fate == KillJudge.Fate.Dead ? Life.Dead : Life.Alive;
            snap.Ents[g.Key] = Obs(g.Key, pick, life);
        }

        foreach (var d in (result["destroyed"] as JsonArray ?? []).OfType<JsonObject>()) {
            if (d["ssmpId"] == null) continue;
            var id = d["ssmpId"]!.ToString();
            if (snap.Ents.ContainsKey(id)) continue;
            if ((string?) d["scene"] is { Length: > 0 } sc && snap.Scene != null && sc != snap.Scene) continue;
            var wasDead = (bool?) d["isDead"] == true || (Hx.Num(d["hp"]) ?? 1) <= 0;
            if (wasDead) snap.Ents[id] = Obs(id, d, Life.Dead);
        }

        return snap;
    }

    private static EntObs Obs(string id, JsonObject e, Life life) =>
        new(id, TypeOf(e), SSMPTestHarness.Shared.EntityLive.StripClone((string?) e["name"]), Hx.Num(e["position"]?["x"]), Hx.Num(e["position"]?["y"]), Hx.Num(e["hp"]), life);
}

/// <summary>A difference between host and client for one thing (entity id, world key, instance) at one moment.</summary>
internal sealed record Diff(string Kind, string Id, string Type, string Scene, string Detail, double Magnitude = 0, bool Stable = false, bool Moving = false, string Hint = "");

/// <summary>Compare two snapshots of the same scene. Pure.</summary>
internal static class WatchCompare {
    /// <summary>
    /// Differences between the host's and the client's view. Equal views give none. Dead/absent on both sides, dying on both sides, and "dead on one side, not listed on the other" are agreement
    /// (corpses are removed). <paramref name="prevHost"/>/<paramref name="prevClient"/> (the previous sample) tell whether the entity is standing still.
    /// </summary>
    internal static List<Diff> Entities(SideSnap h, SideSnap c, SideSnap? prevHost, SideSnap? prevClient, double dtSec, WatchConfig cfg, ISet<string>? seenAliveHost = null, ISet<string>? seenAliveClient = null) {
        var res = new List<Diff>();
        var scene = h.Scene ?? c.Scene ?? "?";
        foreach (var id in h.Ents.Keys.Union(c.Ents.Keys, StringComparer.Ordinal)) {
            h.Ents.TryGetValue(id, out var eh);
            c.Ents.TryGetValue(id, out var ec);
            var lh = eh?.Life ?? Life.Absent;
            var lc = ec?.Life ?? Life.Absent;
            var type = (eh ?? ec)!.Type;
            var name = (eh ?? ec)!.Name;
            if (NotSynced.Reason(type) != null) continue;
            string Who() => $"{type} '{name}' #{id}";
            // Without the dead list (the light default) a dead or despawned enemy is simply not listed: one that was seen alive on that side earlier in this scene visit "went away" there
            if (lh == Life.Alive && lc == Life.Absent) {
                if (seenAliveClient?.Contains(id) == true) res.Add(new("death", id, type, scene, $"{Who()} is gone on the client (died or despawned there) but still active on the host (hp {Hv(eh)})"));
                else res.Add(new("presence", id, type, scene, $"{Who()} is active on the host (hp {Hv(eh)}) but not on the client"));
                continue;
            }

            if (lh == Life.Absent && lc == Life.Alive) {
                if (seenAliveHost?.Contains(id) == true) res.Add(new("death", id, type, scene, $"{Who()} is gone on the host (died or despawned there) but still active on the client (hp {Hv(ec)})"));
                else res.Add(new("presence", id, type, scene, $"{Who()} is active on the client (hp {Hv(ec)}) but not on the host"));
                continue;
            }

            if (lh == Life.Alive && lc == Life.Dead) { res.Add(new("death", id, type, scene, $"{Who()} is alive on the host (hp {Hv(eh)}) but dead on the client")); continue; }
            if (lh == Life.Dead && lc == Life.Alive) { res.Add(new("death", id, type, scene, $"{Who()} died on the host but is still alive on the client (hp {Hv(ec)})")); continue; }
            if ((lh == Life.Alive && lc == Life.Dying) || (lh == Life.Dying && lc == Life.Alive)) { res.Add(new("dying", id, type, scene, $"{Who()}: host {lh} (hp {Hv(eh)}), client {lc} (hp {Hv(ec)}): special death sequence on one side only")); continue; }
            if ((lh == Life.Dying && lc == Life.Dead) || (lh == Life.Dead && lc == Life.Dying)) { res.Add(new("dying", id, type, scene, $"{Who()}: host {lh}, client {lc}")); continue; }
            if (lh != Life.Alive || lc != Life.Alive) continue; // dead/absent/dying on both sides, or dead-vs-not-listed: agreement
            // both alive: hp, then position
            if (eh!.Hp is { } hh && ec!.Hp is { } hc && Math.Abs(hh - hc) > 0.5) {
                var ratio = hh > 0 && hc > 0 ? Math.Max(hh, hc) / Math.Min(hh, hc) : 0;
                var hint = Math.Abs(ratio - 2) < 0.02 || Math.Abs(ratio - 4) < 0.02 ? "ratio 2x/4x: black thread multiplier or health scaling, not a sync fault by itself" : "";
                var stable = prevHost?.Ents.GetValueOrDefault(id)?.Hp == hh && prevClient?.Ents.GetValueOrDefault(id)?.Hp == hc;
                res.Add(new("hp", id, type, scene, $"{Who()} hp: host {Hx.F(hh)}, client {Hx.F(hc)}", Math.Abs(hh - hc), stable, Hint: hint));
            }

            if (eh.X is { } xh && eh.Y is { } yh && ec!.X is { } xc && ec.Y is { } yc) {
                var dist = Math.Sqrt((xh - xc) * (xh - xc) + (yh - yc) * (yh - yc));
                var speed = Speed(id, eh, prevHost, dtSec, cfg);
                var allow = cfg.PosTol + cfg.DelaySec * speed;
                if (dist > allow) {
                    var pc = prevClient?.Ents.GetValueOrDefault(id);
                    var ph = prevHost?.Ents.GetValueOrDefault(id);
                    var still = ph?.X != null && pc?.X != null && Dist(ph.X, ph.Y, eh.X, eh.Y) < 0.5 && Dist(pc.X, pc.Y, ec.X, ec.Y) < 0.5;
                    res.Add(new("position", id, type, scene, $"{Who()} position: host ({Hx.F(xh)}, {Hx.F(yh)}), client ({Hx.F(xc)}, {Hx.F(yc)}), {Hx.F(dist)} units apart (allowed {Hx.F(allow)})", dist, still, speed > 0.5));
                }
            }
        }

        return res;
    }

    private static string Hv(EntObs? e) => e?.Hp is { } h ? Hx.F(h) : "?";
    private static double Dist(double? x1, double? y1, double? x2, double? y2) => x1 == null || y1 == null || x2 == null || y2 == null ? double.MaxValue : Math.Sqrt((x1.Value - x2.Value) * (x1.Value - x2.Value) + (y1.Value - y2.Value) * (y1.Value - y2.Value));

    private static double Speed(string id, EntObs now, SideSnap? prev, double dt, WatchConfig cfg) {
        var p = prev?.Ents.GetValueOrDefault(id);
        if (p == null || dt <= 0.1) return 0;
        var d = Dist(p.X, p.Y, now.X, now.Y);
        return d == double.MaxValue ? 0 : Math.Min(cfg.SpeedCap, d / dt);
    }

    /// <summary>
    /// World flags (PlayerData of the world class): differing values between host and client. Never reports personal data. Names that the game changes on its own (timers, play time...)
    /// are left out, as in WorldDiff.
    /// </summary>
    internal static List<Diff> WorldFlags(IReadOnlyDictionary<string, string> host, IReadOnlyDictionary<string, string> client) {
        var res = new List<Diff>();
        foreach (var (k, hv) in host) {
            if (!client.TryGetValue(k, out var cv) || WorldModel.DriftKeys.Contains(k) || WorldDiff.NoisePd.IsMatch(k)) continue;
            if (!SameValue(hv, cv)) res.Add(new("worldflag", k, "PlayerData", "(world)", $"PlayerData {k}: host {hv}, client {cv}"));
        }

        return res;
    }

    /// <summary>Persistent scene items of the world class in one scene (stored values; semi-persistent items are not part of the compared set).</summary>
    internal static List<Diff> WorldItems(string scene, IReadOnlyDictionary<string, string> host, IReadOnlyDictionary<string, string> client) {
        var res = new List<Diff>();
        foreach (var (k, hv) in host) {
            if (!client.TryGetValue(k, out var cv)) continue; // an item the other side has not created yet is not a difference of value
            if (!SameValue(hv, cv)) res.Add(new("worlditem", $"{scene}|{k}", "SceneData", scene, $"SceneData {scene}|{k}: host {hv}, client {cv}"));
        }

        return res;
    }

    private static bool SameValue(string a, string b) =>
        a == b || (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && Math.Abs(x - y) < 0.0001);

    /// <summary>Compact "name -> value" text of a plugin value (bool, number, string).</summary>
    internal static string ValueText(JsonNode? n) => n switch {
        null => "null",
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString("R", CultureInfo.InvariantCulture),
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => n.ToJsonString()
    };
}

/// <summary>Decides whether the two players can be compared right now, and tells when the scene changed.</summary>
internal sealed class TogetherGate {
    private string? _scene;
    private double _since = -1;
    private readonly string?[] _proc = new string?[2];
    public string? Scene => _scene;
    public double Since => _since;
    /// <summary>Set by the last Update: the scene (or a player process) is a new one.</summary>
    public bool Changed { get; private set; }
    /// <summary>Why the last Update did not return Ready.</summary>
    public string Reason { get; private set; } = "";

    public Gate Update(double t, StatusObs host, StatusObs client, WatchConfig cfg) {
        Changed = false;
        for (var i = 0; i < 2; i++) {
            var p = (i == 0 ? host : client).Process;
            if (p != null && _proc[i] != null && p != _proc[i]) { Changed = true; _since = -1; _scene = null; }
            if (p != null) _proc[i] = p;
        }

        Gate Out(Gate g, string why) {
            Reason = why;
            if (_since >= 0 || _scene != null) { _since = -1; _scene = null; Changed = true; }
            return g;
        }

        if (!host.Ok || !client.Ok) return Out(Gate.Down, $"{(!host.Ok ? "host" : "client")} not answering");
        if (!host.Connected || !client.Connected) return Out(Gate.Apart, "not both connected to the SSMP server");
        if (string.IsNullOrEmpty(host.Scene) || host.Scene != client.Scene) return Out(Gate.Apart, $"in different scenes ({host.Scene} / {client.Scene})");
        if (host.Transition || client.Transition || !host.Entered || !client.Entered) return Out(Gate.Busy, "scene transition");
        if (host.Paused || client.Paused || host.GameState != "PLAYING" || client.GameState != "PLAYING") return Out(Gate.Busy, $"not playing (host {host.GameState}{(host.Paused ? " paused" : "")}, client {client.GameState}{(client.Paused ? " paused" : "")})");
        if (_scene != host.Scene) { _scene = host.Scene; _since = -1; Changed = true; }
        if (_since < 0) _since = t;
        Reason = "";
        return t - _since >= cfg.SettleSec ? Gate.Ready : Gate.Settling;
    }
}
