using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// What late-batch and fight-batch hold the games to: PlayerData, SceneData items (the semi-persistent ones too), quests, the named lists of PlayerData (collectables,
/// relics, tools, journal) of both games and the server's stored values of the listed bosses, read before the first boss and written to DIR/baseline.json. After every
/// boss-restore the state is read again; whatever differs is put back and listed ("restored extra"). What does not stay is tried once more with both games in
/// another room. What still differs then ends the batch only when it matters for a boss of the batch (<see cref="Matters"/>); else it is a remark:
/// a room's SceneData mark is left and not compared any more, a bystander PlayerData field or a self-setting one (<see cref="SelfSetting"/>) is compared again
/// next time. <see cref="Final"/> says at the end what differs from the baseline, all of it.
/// </summary>
internal sealed class BatchBaseline {
    public const string FileName = "baseline.json";

    /// <summary>Where both games go before the second try at a room's marks.</summary>
    public const string Away = "Bone_04";

    /// <summary>What the batch changes by being run: position, bench, clocks, geo, health and silk in hand.</summary>
    private static readonly Regex Own = new("^(health|healthBlue|silk|silkParts|geo|ShellShards|playTime|completionPercentage|version|atBench|mapZone|previousDarkness|" +
                                            "LastSetFieldName|respawn.*|.*Pos[XY]?|.*Position.*|.*[Tt]ime(r|Left)?|date.*|lastSaved.*|FisherWalker.*)$");

    /// <summary>PlayerData the game sets by itself, so a put-back does not stay: no second try, a remark with this reason.</summary>
    internal static readonly Dictionary<string, string> SelfSetting = new(StringComparer.Ordinal) {
        ["skullKingWillInvade"] = "the game clears it and rolls it again (30% once the Skull Tyrant is beaten) on scene changes (GameManager)"
    };

    /// <summary>The mod's story bundle (PlayerData with StoryBundle in its save-data.json; its scene items are the black thread ones).</summary>
    private static readonly HashSet<string> StoryBundle = new(StringComparer.Ordinal) {
        "CompletedRedMemory", "EncounteredLostLace", "act2Started", "act3_enclaveWakeSceneCompleted", "act3_wokeUp", "blackThreadWorld", "completedAbyssAscent",
        "completedCog10_abyssBattle", "defeatedLaceTower", "defeatedLastJudge", "defeatedPhantom", "encounteredLaceTower", "encounteredLastJudge", "encounteredPhantom",
        "encounteredPharloomEdgeAct3", "encounteredSilk"
    };

    /// <summary>Any boss's flag or an ability: the next boss could start from it.</summary>
    private static readonly Regex Progress = new("(?i:defeated|encountered|killed)|^has[A-Z]|^blackThread|^act[23]");

    public sealed class Game {
        public Dictionary<string, JsonNode?> Pd { get; set; } = new();
        /// <summary>"scene|id|bool" or "scene|id|int".</summary>
        public Dictionary<string, JsonNode?> Sd { get; set; } = new();
        public Dictionary<string, JsonNode?> Quests { get; set; } = new();
        /// <summary>"Field|name" of PlayerData's named lists; null when the plugin cannot read them.</summary>
        public Dictionary<string, JsonNode?>? Named { get; set; }
    }

    public sealed class State {
        public Dictionary<string, Game> Games { get; set; } = new();
        /// <summary>"item|scene|id" or "pd|name|player" to what the server says.</summary>
        public Dictionary<string, string> Server { get; set; } = new();
        /// <summary>SceneData keys ("scene|id|type") that could not be put back: not compared any more.</summary>
        public List<string> Left { get; set; } = new();
    }

    public sealed record Change(string Instance, string Kind, string Key, JsonNode? Was, JsonNode? Now) {
        public override string ToString() => $"{Instance}: {Kind switch { "pd" => "PlayerData", "sd" => "SceneData", "quest" => "quest", _ => "list" }} {Key}: " +
                                             $"{Hx.Trunc(Now?.ToJsonString() ?? "none", 60)} -> {Hx.Trunc(Was?.ToJsonString() ?? "none", 60)}";
    }

    private static readonly string[] QuestFields = ["HasBeenSeen", "IsAccepted", "IsCompleted", "WasEverCompleted", "CompletedCount"];

    private static string Quest(JsonNode? q) => string.Join(",", QuestFields.Select(f => q?[f]?.ToJsonString() is { } v && v != "0" && v != "false" ? $"{f}={v}" : ""));

    private static string Entry(JsonNode? n) {
        if (n is not JsonObject o) return n?.ToJsonString() ?? "";
        var copy = (JsonObject) o.DeepClone();
        // what is left in a tool goes down with every use
        copy.Remove("AmountLeft");
        return copy.ToJsonString();
    }

    /// <summary>What differs from the baseline, without the batch's own changes. The staging scene's items are the game's noise.</summary>
    public static List<Change> Compare(State before, State now, string staging) {
        var changes = new List<Change>();
        foreach (var (inst, b) in before.Games) {
            if (!now.Games.TryGetValue(inst, out var n)) continue;
            foreach (var (k, was) in b.Pd)
                if (!Own.IsMatch(k) && n.Pd.TryGetValue(k, out var v) && !JsonNode.DeepEquals(was, v)) changes.Add(new(inst, "pd", k, was, v));
            foreach (var k in b.Sd.Keys.Union(n.Sd.Keys)) {
                var part = k.Split('|');
                if (part[0] == staging || before.Left.Contains(k)) continue;
                var was = b.Sd.GetValueOrDefault(k);
                var v = n.Sd.GetValueOrDefault(k);
                // an item that did not exist is as good as false; a new number has no known default
                if (was == null) {
                    if (part[^1] == "bool" && v?.GetValue<bool>() == true) changes.Add(new(inst, "sd", k, JsonValue.Create(false), v));
                } else if (!JsonNode.DeepEquals(was, v)) changes.Add(new(inst, "sd", k, was, v));
            }

            foreach (var k in b.Quests.Keys.Union(n.Quests.Keys))
                if (Quest(b.Quests.GetValueOrDefault(k)) != Quest(n.Quests.GetValueOrDefault(k))) changes.Add(new(inst, "quest", k, b.Quests.GetValueOrDefault(k), n.Quests.GetValueOrDefault(k)));
            if (b.Named == null || n.Named == null) continue;
            foreach (var k in b.Named.Keys.Union(n.Named.Keys))
                if (!k.StartsWith("QuestCompletionData|", StringComparison.Ordinal) && Entry(b.Named.GetValueOrDefault(k)) != Entry(n.Named.GetValueOrDefault(k)))
                    changes.Add(new(inst, "named", k, b.Named.GetValueOrDefault(k), n.Named.GetValueOrDefault(k)));
        }

        return changes;
    }

    /// <summary>The server's values differ (nothing stored counts as false).</summary>
    public static bool SameServer(string a, string b) => Regex.Replace(a, @"\bunset\b", "false", RegexOptions.IgnoreCase).Equals(Regex.Replace(b, @"\bunset\b", "false", RegexOptions.IgnoreCase), StringComparison.OrdinalIgnoreCase);

    // The games ---------------------------------------------------------------------------------------------------------

    private readonly IHarnessBackend _backend;
    private readonly string _host, _client, _admin, _staging;
    private readonly Dictionary<string, string> _players = new();
    private readonly State _state;
    private readonly List<string> _extra = new();
    private string _file = "";
    private readonly HashSet<string> _flags = new(StringComparer.Ordinal), _rooms = new(StringComparer.Ordinal);

    private BatchBaseline(IHarnessBackend backend, string host, string client, string admin, string staging, State state) =>
        (_backend, _host, _client, _admin, _staging, _state) = (backend, host, client, admin, staging, state);

    /// <summary>The flags and rooms of these bosses (data/bosses.json entries or boss-start vars) matter.</summary>
    public void Protect(IEnumerable<JsonObject> bosses) {
        foreach (var b in bosses) {
            foreach (var key in new[] { "defeatedFlags", "encounteredFlags", "rewardFlags" })
                foreach (var x in b[key] as JsonArray ?? []) _flags.Add(x?.ToString() ?? "");
            foreach (var (name, _) in b["requiredFlags"] as JsonObject ?? new JsonObject()) _flags.Add(name);
            foreach (var key in new[] { "scene", "dataScene", "additiveScene" })
                if (b[key]?.ToString() is { Length: > 0 } room) _rooms.Add(room);
        }
    }

    private void Protect(IReadOnlyList<Dictionary<string, string>> bosses) {
        foreach (var v in bosses)
            foreach (var (k, value) in v) {
                if (value.Length == 0) continue;
                if (k is "defeatedFlag" or "encounteredFlag" || k.StartsWith("req", StringComparison.Ordinal)) _flags.Add(value);
                else if (k is "scene" or "dataScene") _rooms.Add(value);
            }
    }

    /// <summary>
    /// A difference that means a boss is not really back: its flags, the story bundle, anything that reads as progress, its room's items; quests and named lists
    /// too. Everything else is a bystander.
    /// </summary>
    internal bool Matters(Change c) {
        var part = c.Key.Split('|');
        return c.Kind switch {
            "pd" => _flags.Contains(c.Key) || StoryBundle.Contains(c.Key) || Progress.IsMatch(c.Key),
            "sd" => _rooms.Contains(part[0]) || part[1].Contains("black_thread", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    /// <summary>What was put back since the last call.</summary>
    public List<string> Drain() {
        var r = _extra.ToList();
        _extra.Clear();
        return r;
    }

    /// <summary>The baseline of this out folder, else read now (before anything is changed). bosses: the start vars of those that will run.</summary>
    public static async Task<BatchBaseline> Open(IHarnessBackend backend, string host, string client, string admin, string staging, string dir,
        IReadOnlyList<Dictionary<string, string>> bosses, TextWriter output) {
        var file = Path.Combine(dir, FileName);
        var stored = File.Exists(file) ? JsonSerializer.Deserialize<State>(File.ReadAllText(file)) : null;
        if (stored != null && (!stored.Games.ContainsKey(host) || !stored.Games.ContainsKey(client)))
            throw new CliError($"{file} is of other games ({string.Join(", ", stored.Games.Keys)}): use another --out");
        var baseline = new BatchBaseline(backend, host, client, admin, staging, stored ?? new State()) { _file = file };
        baseline.Protect(bosses);
        await baseline.Players();
        if (stored != null) {
            output.WriteLine($"baseline: taken by an earlier run of this folder, kept ({file})");
            return baseline;
        }

        foreach (var inst in new[] { host, client }) {
            var game = await baseline.Read(inst);
            if (game.Named == null) output.WriteLine($"baseline: WARNING: the plugin of {inst} cannot read the named lists (no playerdata/named): collectables, relics and tools are NOT compared");
            baseline._state.Games[inst] = game;
        }

        foreach (var key in baseline.ServerKeys(bosses))
            if (await baseline.ServerGet(key) is { } value) baseline._state.Server[key] = value;
            else output.WriteLine($"baseline: the server gave no value of {key}: not watched");
        Directory.CreateDirectory(dir);
        File.WriteAllText(file, JsonSerializer.Serialize(baseline._state));
        output.WriteLine($"baseline: {string.Join(", ", baseline._state.Games.Select(g => $"{g.Key} {g.Value.Pd.Count} fields, {g.Value.Sd.Count} items, {g.Value.Quests.Count} quests"))}; " +
                         $"{baseline._state.Server.Count} server values -> {file}");
        return baseline;
    }

    private IEnumerable<string> ServerKeys(IReadOnlyList<Dictionary<string, string>> bosses) {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in bosses) {
            var scene = v.GetValueOrDefault("dataScene") is { Length: > 0 } d ? d : v.GetValueOrDefault("scene", "");
            if (v.GetValueOrDefault("resetId", "") is { Length: > 0 } id && scene.Length > 0) keys.Add($"item|{scene}|{id}");
            var names = v.Where(x => x.Key is "defeatedFlag" or "encounteredFlag" || x.Key.StartsWith("req", StringComparison.Ordinal)).Select(x => x.Value).Append("blackThreadWorld");
            foreach (var name in names.Where(x => x.Length > 0))
                foreach (var player in _players.Values) keys.Add($"pd|{name}|{player}");
        }

        return keys;
    }

    private async Task Players() {
        foreach (var inst in new[] { _host, _client })
            _players[inst] = (string?) Hx.R(await Hx.Call(_backend, inst, "ssmp/status", null, 10000))?["username"] ?? inst;
    }

    private async Task<JsonNode> Ask(string inst, string command, JsonObject? args = null) {
        var r = await Hx.Call(_backend, inst, command, args, 60000);
        return Hx.Ok(r) && Hx.R(r) is { } result ? result : throw new CliError($"baseline: {command} on {inst}: {Hx.Err(r)}");
    }

    private async Task<Game> Read(string inst) {
        // a snapshot and its values are the whole state; playerdata/get and scenedata/get alone stop at 1000 entries
        async Task<Dictionary<string, JsonNode?>> All(string command) {
            await Ask(inst, command, new JsonObject { ["diff"] = "snapshot", ["snapshot"] = "batch-now" });
            var values = (await Ask(inst, command, new JsonObject { ["diff"] = "values", ["snapshot"] = "batch-now" }))["values"] as JsonObject ?? new JsonObject();
            return values.ToDictionary(x => x.Key, x => x.Value?.DeepClone());
        }

        var game = new Game { Pd = await All("playerdata/get"), Sd = await All("scenedata/get") };
        foreach (var (name, q) in (await Ask(inst, "quest/get"))["quests"] as JsonObject ?? new JsonObject()) game.Quests[name] = q?.DeepClone();
        var named = await Hx.Call(_backend, inst, "playerdata/named", null, 60000);
        if (Hx.Ok(named)) {
            game.Named = new();
            foreach (var (field, list) in Hx.R(named)?["lists"] as JsonObject ?? new JsonObject())
                foreach (var (name, data) in list as JsonObject ?? new JsonObject()) game.Named[$"{field}|{name}"] = data?.DeepClone();
        } else if ((string?) named["error"]?["code"] != "unknown_command") throw new CliError($"baseline: playerdata/named on {inst}: {Hx.Err(named)}");

        return game;
    }

    private async Task<string?> ServerGet(string key) {
        var part = key.Split('|');
        var id = part[0] == "item" ? part[2] : part[1];
        var text = part[0] == "item" ? $"/worlddata get {part[1]} \"{part[2]}\"" : $"/worlddata get pd {part[1]} {part[2]}";
        var since = await _backend.LatestEventSeq();
        if (!Hx.Ok(await Hx.Call(_backend, _admin, "ssmp/command", new JsonObject { ["text"] = text }, 10000))) return null;
        for (var i = 0; i < 20; i++) {
            var events = (await _backend.Events(_admin, since, 500, "ssmp-test"))["events"] as JsonArray ?? [];
            var data = events.Where(e => (string?) e?["name"] == "world_data").Select(e => e!["data"])
                .FirstOrDefault(d => (string?) d?["action"] == "get" && (string?) d["id"] == id);
            if (data != null) return ServerValue(data);
            await Task.Delay(150, FlowContext.Ct);
        }

        return null;
    }

    /// <summary>The value in a world_data 'get' event: after the last '=' or ':' of its message ("... (Server) = true", "... (Player): a=true, b=unset"). Null: refused.</summary>
    public static string? ServerValue(JsonNode data) {
        if ((bool?) data["ok"] == false || (bool?) data["success"] == false) return null;
        var message = (string?) data["message"] ?? "";
        var player = message.IndexOf("(Player): ", StringComparison.Ordinal);
        if (player >= 0) return message[(player + 10)..];
        var equals = message.LastIndexOf(" = ", StringComparison.Ordinal);
        return equals >= 0 ? message[(equals + 3)..] : data["value"]?.ToString();
    }

    private Task Server(string text) => Hx.Call(_backend, _admin, "ssmp/command", new JsonObject { ["text"] = text }, 10000);

    private static string Plain(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString() ?? "false";

    private async Task<bool> PutBack(Change c) {
        var part = c.Key.Split('|');
        JsonObject args;
        string command;
        switch (c.Kind) {
            case "pd":
                // the server's copy first: it would otherwise win at the next join (a refusal for a value it does not sync is harmless)
                if (c.Was != null && !Plain(c.Was).Contains(' ') && Plain(c.Was).Length > 0) await Server($"/worlddata set pd {c.Key} {Plain(c.Was)} {_players[c.Instance]}");
                (command, args) = ("playerdata/set", new JsonObject { ["values"] = new JsonObject { [c.Key] = c.Was?.DeepClone() } });
                break;
            case "sd":
                if (c.Was == null) return true;
                await Server($"/worlddata set {part[0]} \"{part[1]}\" {Plain(c.Was)}");
                (command, args) = ("scenedata/set", new JsonObject { ["scene"] = part[0], ["values"] = new JsonObject { [part[1]] = c.Was.DeepClone() } });
                break;
            case "quest":
                args = new JsonObject { ["name"] = c.Key };
                foreach (var f in QuestFields) args[f] = c.Was?[f]?.DeepClone() ?? (f == "CompletedCount" ? JsonValue.Create(0) : JsonValue.Create(false));
                command = "quest/set";
                break;
            default:
                (command, args) = ("playerdata/named-set", new JsonObject { ["field"] = part[0], ["name"] = part[1], ["data"] = c.Was?.DeepClone() });
                break;
        }

        var r = await Hx.Call(_backend, c.Instance, command, args, 30000);
        if (!Hx.Ok(r)) Console.Error.WriteLine($"baseline: {command} on {c.Instance} ({c.Key}): {Hx.Err(r)}");
        return Hx.Ok(r);
    }

    /// <summary>Both games out to a room that is not one of these: the marks' own rooms are unloaded.</summary>
    private async Task GoAway(IReadOnlyList<Change> marks, TextWriter output) {
        var scene = marks.Any(c => c.Key.StartsWith(Away + "|", StringComparison.Ordinal)) ? _staging : Away;
        output.WriteLine($"baseline: {marks.Count} room value(s) did not stay; once more with both games in {scene}");
        foreach (var inst in new[] { _client, _host }) {
            var r = await Hx.Call(_backend, inst, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = "left1", ["noRecipes"] = true }, 90000);
            if ((!Hx.Ok(r) ? Hx.Err(r) : await Hx.EnsureHeroReady(_backend, inst, scene, "left1", 90000)) is { } error) output.WriteLine($"baseline: {inst}: {scene}: {error}");
        }
    }

    private async Task<State> Now() {
        var now = new State();
        foreach (var inst in new[] { _host, _client }) now.Games[inst] = await Read(inst);
        return now;
    }

    private async Task<List<(string key, string now)>> ServerDiffs() {
        var diffs = new List<(string, string)>();
        foreach (var (key, was) in _state.Server) {
            var value = await ServerGet(key);
            if (value == null) diffs.Add((key, "no answer"));
            else if (!SameServer(was, value)) diffs.Add((key, value));
        }

        return diffs;
    }

    /// <summary>Everything that differs from the baseline now, also what was left along the way; written to the folder's final-putback.txt. Changes nothing.</summary>
    public async Task<List<string>> Final(TextWriter output) {
        List<string> lines;
        try {
            var all = new State { Games = _state.Games, Server = _state.Server };
            lines = Compare(all, await Now(), _staging).Select(c => c + (SelfSetting.TryGetValue(c.Key, out var why) ? $" ({why})" : "")).ToList();
            lines.AddRange((await ServerDiffs()).Select(s => $"server: {s.key}: is {s.now}, was {_state.Server[s.key]}"));
            if (lines.Count == 0) lines.Add("everything compared is as in the baseline");
        } catch (CliError e) {
            lines = ["not compared: " + e.Message];
        }

        output.WriteLine("final put-back:");
        foreach (var line in lines) output.WriteLine("  " + line);
        File.WriteAllLines(Path.Combine(Path.GetDirectoryName(_file)!, "final-putback.txt"), lines);
        return lines;
    }

    /// <summary>Read, put back, read again. True: every boss of the batch is as it was (bystanders may be remarked on); else what is not is printed.</summary>
    public async Task<bool> Restore(TextWriter output, int settleMs = 1000) {
        try {
            var server = await ServerDiffs();
            foreach (var (key, now) in server) {
                var was = _state.Server[key];
                var part = key.Split('|');
                if (part[0] == "pd") {
                    if (!was.Contains(' ') && was.Length > 0) await Server($"/worlddata set pd {part[1]} {(was == "unset" ? "false" : was)} {part[2]}");
                } else {
                    // a per-player item has one value per player; the command sets all of them, so only a common one can be written
                    var values = was.Split(", ").Select(x => x[(x.IndexOf('=') + 1)..]).Select(x => x == "unset" ? "false" : x).Distinct().ToList();
                    if (values.Count == 1) await Server($"/worlddata set {part[1]} \"{part[2]}\" {values[0]}");
                }
            }

            var changes = Compare(_state, await Now(), _staging);
            var refused = false;
            foreach (var c in changes) refused |= !await PutBack(c) && c.Kind == "sd" && Matters(c);
            var put = server.Count + changes.Count;
            if (put == 0) return true;
            await Task.Delay(settleMs, FlowContext.Ct);
            var left = Compare(_state, await Now(), _staging);
            var serverLeft = await ServerDiffs();
            // room marks and bystanders are worth a second try; a field the game sets by itself is not
            bool Harmless(Change c) => c.Kind == "sd" || !Matters(c);
            var again = left.Where(c => !SelfSetting.ContainsKey(c.Key)).ToList();
            if (serverLeft.Count == 0 && again.Count > 0 && left.All(Harmless)) {
                await GoAway(again, output);
                foreach (var c in again) refused |= !await PutBack(c) && c.Kind == "sd" && Matters(c);
                await Task.Delay(settleMs, FlowContext.Ct);
                left = Compare(_state, await Now(), _staging);
                serverLeft = await ServerDiffs();
            }

            var extra = changes.Where(c => !left.Any(l => l.Instance == c.Instance && l.Kind == c.Kind && l.Key == c.Key)).Select(c => c.ToString())
                .Concat(server.Where(s => serverLeft.All(l => l.key != s.key)).Select(s => $"server: {s.key}: {s.now} -> {_state.Server[s.key]}")).ToList();
            _extra.AddRange(extra);
            foreach (var line in extra) output.WriteLine("restored extra: " + line);
            if (left.Count + serverLeft.Count == 0) return true;
            // a write the game refused is not a mark that came back
            if (serverLeft.Count == 0 && left.All(Harmless) && !refused) {
                var marks = left.Where(c => c.Kind == "sd").ToList();
                var remarks = marks.Select(c => "WARNING, not put back (the live room sets it again), left and no longer compared: " + c)
                    .Concat(left.Where(c => c.Kind != "sd").Select(c => SelfSetting.TryGetValue(c.Key, out var why)
                        ? $"remark, does not stay: {why}: {c}"
                        : "remark, not put back (of no boss of this batch; set twice): " + c)).ToList();
                _extra.AddRange(remarks);
                foreach (var line in remarks) output.WriteLine("baseline: " + line);
                if (marks.Count > 0) {
                    _state.Left = _state.Left.Union(marks.Select(c => c.Key)).ToList();
                    File.WriteAllText(_file, JsonSerializer.Serialize(_state));
                }

                return true;
            }

            output.WriteLine($"baseline: CANNOT PUT BACK {left.Count + serverLeft.Count} value(s); restore the pair's save slots from the snapshot before going on:");
            foreach (var line in left.Select(c => c.ToString()).Concat(serverLeft.Select(s => $"server: {s.key}: is {s.now}, was {_state.Server[s.key]}")))
                output.WriteLine("  " + line);
            return false;
        } catch (CliError e) {
            output.WriteLine(e.Message);
            return false;
        }
    }
}
