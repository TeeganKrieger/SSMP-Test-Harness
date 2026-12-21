using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

internal sealed record Note(Level Level, string Text);

/// <summary>
/// Event-side checks of the live watch: effects sent by the scene host vs replayed by the other player, camera shakes, boss titles and rewards on one side only, exceptions,
/// disconnects, and the diagnostic events the mod logs for things it repaired or could not do. Pure: every event comes in with its time (seconds since the watch started).
/// </summary>
internal sealed class WatchEvents(WatchConfig cfg, FindingBook book, string hostName) {
    private static readonly Dictionary<string, (Level level, string what)> Diag = new(StringComparer.Ordinal) {
        ["entity_repeated_death"] = (Level.Certain, "Die was called over and over on the same entity"),
        ["entity_spawn_failed"] = (Level.Certain, "a spawned enemy could not be created on a client"),
        ["world_merge_error"] = (Level.Certain, "a world value could not be merged"),
        ["promoted_boss_inactive"] = (Level.Certain, "a boss stayed inactive after the scene host changed"),
        ["login_version_mismatch"] = (Level.Certain, "SSMP versions differ between players"),
        ["entity_client_position_deviation"] = (Level.Look, "a client copy stays far from the position the host sent"),
        ["entity_late_rescan"] = (Level.Look, "entities were registered late on a client"),
        ["connect_rejected"] = (Level.Look, "a connection was rejected"),
        ["hero_anim_clip_missing"] = (Level.Look, "a remote player animation clip is missing"),
        ["save_slot0_blocked"] = (Level.Look, "a save to slot 0 was blocked"),
        ["world_finalize_skipped"] = (Level.Look, "world merge was skipped"),
        ["world_field_unencodable"] = (Level.Look, "a world field cannot be encoded"),
        ["entity_die_deferred"] = (Level.Info, "an entity's Die ran but it is not dead yet (special death)"),
        ["entity_client_body_kinematic"] = (Level.Info, "a client copy's body was made kinematic again (repair)"),
        ["client_nail_immunity"] = (Level.Info, "client-side nail immunity of a boss copy changed (by design)"),
        ["entity_id_collision"] = (Level.Info, "two entities had the same id, the second got the next free one"),
        ["special_death_entity"] = (Level.Info, "entity with a special death sequence"),
        ["boss_interaction_blocked"] = (Level.Info, "interaction with a boss corpse blocked on a client"),
    };

    public PairBook Pairs { get; } = new();
    /// <summary>How the replays were handled: outcome -> count (replayed, skipped_not_visible ...).</summary>
    public Dictionary<string, int> ReplayOutcomes { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> SeenByName { get; } = new(StringComparer.Ordinal);
    public int IgnoredApart;
    public readonly List<double> Rtt = new();
    private readonly Dictionary<string, Level> _printed = new(StringComparer.Ordinal);
    public Action<string>? OnRevive;
    private readonly List<(double t, string text)> _recent = new();
    /// <summary>The last events (short text) for the marker snapshot.</summary>
    public IReadOnlyList<(double t, string text)> Recent => _recent;

    private static string? S(JsonObject d, string k) => d[k]?.ToString();

    private static JsonObject Data(JsonObject e) => e["data"] as JsonObject ?? new JsonObject();

    private static string Short(JsonObject d, params string[] keys) =>
        string.Join(" ", keys.Select(k => d[k] is { } v ? $"{k}={Hx.Trunc(v.ToString(), 40)}" : null).Where(x => x != null));

    public List<Note> Ingest(double t, string inst, JsonObject evt, bool together, string scene) {
        var notes = new List<Note>();
        var kind = (string?) evt["kind"];
        var name = (string?) evt["name"] ?? kind ?? "?";
        SeenByName[name] = SeenByName.GetValueOrDefault(name) + 1;
        var d = Data(evt);
        if (kind is "ssmp-test" or "harness") {
            _recent.Add((t, $"{inst} {name} {Short(d, "type", "object", "key", "flag", "profile", "kind", "action", "reason")}".Trim()));
            if (_recent.Count > 60) _recent.RemoveAt(0);
        }

        if (kind == "log") {
            var err = HarnessCli.Daemon.EventTally.ErrorTextOf(evt);
            if (err != null) {
                var lvl = evt["logSource"]?.ToString() == "SSMP" ? Level.Certain : Level.Look;
                var g = book.Occurrence("exception", inst, err, lvl, t, Hx.Trunc((string?) evt["message"], 200));
                if (g.Occurrences == 1 || g.Occurrences is 10 or 100 or 1000) notes.Add(new Note(lvl, $"error in {inst}'s log{(g.Occurrences > 1 ? $" (x{g.Occurrences})" : "")}: {Hx.Trunc(err, 110)}"));
            }

            return notes;
        }

        if (kind == "harness") {
            if (name is "instance.disconnected" or "instance.connected") {
                var i = S(d, "instance");
                book.Occurrence("connection", i ?? "?", "(daemon)", Level.Info, t, $"{name}{(d["reason"] != null ? " (" + d["reason"] + ")" : "")}");
                notes.Add(new Note(Level.Info, $"{i} {(name.EndsWith("disconnected") ? "disconnected from the daemon" : "connected to the daemon")}"));
            }

            return notes;
        }

        if (kind != "ssmp-test") return notes;
        switch (name) {
            case "effect_sent": if (together) Pair("effect", $"{d["kind"]}|{d["action"]}|{d["state"]}", 'A', t, inst, $"{d["kind"]} {d["action"]} in {d["fsm"]}/{d["state"]} ({d["object"]})", scene); else IgnoredApart++; break;
            case "effect_replayed":
                var outcome = S(d, "outcome") ?? "?";
                ReplayOutcomes[outcome] = ReplayOutcomes.GetValueOrDefault(outcome) + 1;
                if (together) Pair("effect", $"{d["kind"]}|{d["action"]}|{d["state"]}", 'B', t, inst, $"{d["kind"]} {d["action"]} in {d["fsm"]}/{d["state"]} ({d["object"]}) outcome {outcome}", scene); else IgnoredApart++;
                break;
            case "camera_shake_started":
                if (IsOwnShake(S(d, "profile"))) { OwnShakesSkipped++; break; }
                if (together) Pair("shake", $"{d["profile"]}", inst == hostName ? 'A' : 'B', t, inst, $"profile {d["profile"]} source {d["source"]} ({d["sourceType"]}){((bool?) d["replayed"] == true ? " replayed" : "")}", scene); else IgnoredApart++;
                break;
            case "boss_title_shown":
            case "boss_title_skipped":
                if (together) Pair("title", $"{d["scene"] ?? scene}|{d["key"] ?? d["reason"]}", inst == hostName ? 'A' : 'B', t, inst, $"{name} {d["key"]} via {d["via"] ?? d["reason"]}", scene); else IgnoredApart++;
                break;
            case "boss_reward_sent": if (together) Pair("reward", $"{d["flag"]}|{d["reward"]}", 'A', t, inst, $"{d["flag"]} reward {d["reward"]} ({d["boss"]})", scene); break;
            case "boss_reward_granted": if (together) Pair("reward", $"{d["flag"]}|{d["reward"]}", 'B', t, inst, $"{d["flag"]} reward {d["reward"]} ({d["reason"]}, applied {d["applied"]})", scene); break;
            case "boss_defeat_shared":
                notes.Add(new Note(Level.Info, $"boss defeat flag {d["flag"]} shared in {d["scene"]}"));
                book.Occurrence("boss-defeat", $"{d["flag"]}", $"{d["scene"]}", Level.Info, t, $"{d["flag"]} to {d["to"]}");
                break;
            case "entity_revived":
            case "entity_revive_applied":
                if (d["ssmpId"] != null) OnRevive?.Invoke(d["ssmpId"]!.ToString());
                book.Occurrence("revive", TypeOf(d), scene, Level.Info, t, Short(d, "object", "hp"));
                break;
            case "entity_health_remote":
                if (S(d, "result") == "dropped_stale_epoch") {
                    var g = book.Occurrence("hit-dropped", TypeOf(d), scene, Level.Look, t, Short(d, "object", "previousHp", "newHp", "epoch", "localEpoch"));
                    if (g.Occurrences == 1) notes.Add(new Note(Level.Look, $"a hit from the other player was dropped as stale on {TypeOf(d)} in {scene}"));
                }
                break;
            case "player_disconnect": {
                var reason = S(d, "reason") ?? "?";
                var lvl = reason == "disconnect" ? Level.Info : Level.Look;
                book.Occurrence("disconnect", $"{d["name"]}", scene, lvl, t, $"reason {reason}, scene {d["scene"]}, wasSceneHost {d["wasSceneHost"]}");
                notes.Add(new Note(lvl, $"player {d["name"]} disconnected ({reason})"));
                break;
            }
            case "net_stats":
                if (S(d, "role") != "server" && Hx.Num(d["rtt"]) is { } rtt) { Rtt.Add(rtt); if (Rtt.Count > 2000) Rtt.RemoveAt(0); }
                break;
            default:
                if (Diag.TryGetValue(name, out var dg)) {
                    var type = TypeOf(d);
                    var g = book.Occurrence("event:" + name, type, S(d, "scene") ?? scene, dg.level, t, Short(d, "object", "ssmpId", "distance", "reason", "reasonCode", "message"), S(d, "ssmpId"), dg.what);
                    if (dg.level >= Level.Look && (g.Occurrences == 1 || g.Occurrences is 10 or 100)) notes.Add(new Note(dg.level, $"{name}{(g.Occurrences > 1 ? $" x{g.Occurrences}" : "")}: {dg.what} ({type})"));
                }
                break;
        }

        return notes;
    }

    private static string TypeOf(JsonObject d) => S(d, "type") ?? (d["object"] != null ? SSMPTestHarness.Shared.EntityLive.StripClone(S(d, "object")) : "?");

    /// <summary>Camera shakes a player causes for itself only (taking damage): never sent to the other player, so they are not pair candidates.</summary>
    internal static bool IsOwnShake(string? profile) => profile != null && profile.Trim().Equals("Hero Damage Shake", StringComparison.OrdinalIgnoreCase);

    public int OwnShakesSkipped;

    private void Pair(string category, string key, char role, double t, string src, string example, string scene) =>
        Pairs.Add($"{category}:{key}", role, t, src, example, scene, WindowOf($"{category}:"));

    /// <summary>The level a pair statistic deserves (after counting, never for a single stray event, except boss rewards).</summary>
    internal static Level PairLevel(string key, PairBook.Stat s) {
        var cat = key[..key.IndexOf(':')];
        switch (cat) {
            case "effect": {
                var u = s.UnmatchedA;
                return s.A > 0 && u >= 8 && u >= 0.8 * s.A ? Level.Certain : u >= 3 && u >= 0.3 * s.A ? Level.Look : Level.None;
            }
            case "shake": {
                var u = s.UnmatchedA + s.UnmatchedB;
                var n = s.A + s.B;
                return u >= 5 && n > 0 && u >= 0.5 * n ? Level.Look : Level.None;
            }
            case "title": {
                var u = s.UnmatchedA + s.UnmatchedB;
                return u >= 2 && u > s.Matched ? Level.Certain : u >= 1 ? Level.Look : Level.None;
            }
            case "reward": return s.UnmatchedA >= 1 ? Level.Certain : Level.None;
            default: return Level.None;
        }
    }

    private double WindowOf(string key) => key.StartsWith("reward:") ? cfg.RewardWindowSec : key.StartsWith("title:") ? 12 : cfg.EffectWindowSec;

    /// <summary>Expire pairs whose window passed; returns notes for pair findings that reached a new level.</summary>
    public List<Note> Tick(double now) {
        var notes = new List<Note>();
        foreach (var g in Pairs.Expire(now, WindowOf)) Account(g, now, notes);
        return notes;
    }

    private void Account(PairBook.Item it, double now, List<Note> notes) {
        var s = Pairs.Stats[it.Key];
        var cat = it.Key[..it.Key.IndexOf(':')];
        // orphan replays (B without sent: the sender's event was rate limited) and rewards granted on the host itself are not problems
        if (it.Role == 'B' && cat is "effect" or "reward") { book.Occurrence("pair-info:" + cat, it.Key[(cat.Length + 1)..], it.Scene, Level.Info, it.T, "no matching event on the other side: " + it.Example); return; }
        var lvl = PairLevel(it.Key, s);
        var g = book.Occurrence(cat, it.Key[(cat.Length + 1)..], it.Scene, Level.Info, it.T, "only on " + it.Src + ": " + it.Example);
        if (lvl > Level.None) {
            book.SetLevel(cat, it.Key[(cat.Length + 1)..], it.Scene, lvl);
            if (!_printed.TryGetValue(it.Key, out var was) || lvl > was) {
                _printed[it.Key] = lvl;
                notes.Add(new Note(lvl, $"{cat} on one side only: {it.Key[(cat.Length + 1)..]} ({s.UnmatchedA + s.UnmatchedB} unmatched, {s.Matched} matched)"));
            }
        }
    }
}
