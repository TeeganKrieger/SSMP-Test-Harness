using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>Selftests of the batch baseline against two made-up games and a server, with what pair D found on 2026-12-22.</summary>
internal static class BaselineSelfTest {
    private static int _failures;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    public static int Run() {
        _failures = 0;
        var dir = Path.Combine(Path.GetTempPath(), "harness-baseline-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            var world = new Fake();
            var bosses = new List<Dictionary<string, string>> { new() { ["scene"] = "Tut_03", ["resetId"] = "Battle Scene", ["defeatedFlag"] = "defeatedMossMother" } };
            var text = new StringWriter();
            BatchBaseline Open() => BatchBaseline.Open(world, "a", "b", "a", "Bay_01", dir, bosses, text).GetAwaiter().GetResult();
            var baseline = Open();
            Check(File.Exists(Path.Combine(dir, BatchBaseline.FileName)) && baseline.Restore(text, 0).GetAwaiter().GetResult() && baseline.Drain().Count == 0 && world.Sets.Count == 0,
                "baseline: nothing changed, nothing written");

            // the batch's own changes and the staging scene's noise
            foreach (var g in world.Games.Values) {
                g.Pd["geo"] = 999;
                g.Pd["respawnScene"] = "Bone_04";
                g.Pd["FisherWalkerTimer"] = 3.5;
                g.Sd["Bay_01|Splash Surface|bool"] = true;
                g.Sd["Tut_03|Some Lever|bool"] = false;
            }

            Check(baseline.Restore(text, 0).GetAwaiter().GetResult() && world.Sets.Count == 0, "baseline: position, geo, clocks and the staging scene are left out");

            // pair D: boss-restore had left these
            foreach (var g in world.Games.Values) g.Sd["Tut_03|Battle Scene|bool"] = false;
            world.Server["item|Tut_03|Battle Scene"] = "false";
            world.Games["a"].Quests["Beastfly Hunt"] = new JsonObject { ["IsAccepted"] = true, ["HasBeenSeen"] = true };
            world.Games["a"].Sd["Ant_19|Remasker New|bool"] = true;
            world.Games["b"].Named["Collectables|Silk Piece"] = new JsonObject { ["Amount"] = 1 };
            world.Games["b"].Named["Tools|Curve Claws"] = new JsonObject { ["IsUnlocked"] = true, ["AmountLeft"] = 1 };
            // the next run of the same folder (the baseline is the file, not what the games hold now)
            baseline = Open();
            var fine = baseline.Restore(text, 0).GetAwaiter().GetResult();
            var extra = baseline.Drain();
            Check(fine && world.Games["a"].Sd["Tut_03|Battle Scene|bool"]!.GetValue<bool>() && world.Games["b"].Sd["Tut_03|Battle Scene|bool"]!.GetValue<bool>() &&
                  world.Server["item|Tut_03|Battle Scene"] == "true" && world.Games["a"].Quests["Beastfly Hunt"]!["IsAccepted"]!.GetValue<bool>() == false &&
                  !world.Games["a"].Sd["Ant_19|Remasker New|bool"]!.GetValue<bool>() && !world.Games["b"].Named.ContainsKey("Collectables|Silk Piece") &&
                  world.Games["b"].Named.ContainsKey("Tools|Curve Claws"), "baseline: scene items, the server's copy, a quest and a collectable are put back");
            Check(extra.Count == 6 && extra.Any(x => x.StartsWith("server: item|Tut_03|Battle Scene")) && extra.Any(x => x.Contains("quest Beastfly Hunt")) && extra.Any(x => x.Contains("Ant_19")),
                "baseline: what was put back is listed: " + extra.Count);

            // a mark the live room sets again: once when the games leave, or every time
            world.Sticky.Add(("a", "Coral_28|Remasker|bool", 1));
            world.Games["a"].Sd["Coral_28|Remasker|bool"] = true;
            text.GetStringBuilder().Clear();
            Check(baseline.Restore(text, 0).GetAwaiter().GetResult() && world.Loads.SequenceEqual(["b Bone_04", "a Bone_04"]) && !world.Games["a"].Sd["Coral_28|Remasker|bool"]!.GetValue<bool>() &&
                  !text.ToString().Contains("WARNING"), "baseline: a room mark that came back once is put back from another room");
            baseline.Drain();
            world.Sticky.Clear();
            world.Sticky.Add(("a", "Coral_28|Remasker|bool", 99));
            world.Games["a"].Sd["Coral_28|Remasker|bool"] = true;
            var warned = baseline.Restore(text, 0).GetAwaiter().GetResult();
            var notes = baseline.Drain();
            world.Sets.Clear();
            Check(warned && notes.Count(x => x.StartsWith("WARNING") && x.Contains("Coral_28")) == 1 && Open().Restore(text, 0).GetAwaiter().GetResult() && world.Sets.Count == 0,
                "baseline: a mark that stays is a warning, and later compares of the folder leave it out");
            world.Games["a"].Sd["Coral_29|Other|bool"] = true;
            world.Sticky.Add(("a", "Coral_29|Other|bool", 99));
            world.Games["b"].Pd["hasDash"] = false;
            world.Refuse = "playerdata/set";
            text.GetStringBuilder().Clear();
            Check(!baseline.Restore(text, 0).GetAwaiter().GetResult() && text.ToString().Contains("CANNOT PUT BACK 2"), "baseline: with anything else left it still stops");
            world.Sticky.Clear();
            world.Games["a"].Sd["Coral_29|Other|bool"] = false;

            world.Refuse = "playerdata/set";
            world.Games["b"].Pd["hasDash"] = false;
            text.GetStringBuilder().Clear();
            Check(!baseline.Restore(text, 0).GetAwaiter().GetResult() && text.ToString().Contains("CANNOT PUT BACK 1") && text.ToString().Contains("b: PlayerData hasDash"),
                "baseline: what cannot be put back fails, by name");

            // the batch: extras in the row and in summary.md, a failed put-back ends it
            var list = new List<(JsonObject, string?)> { (new JsonObject { ["id"] = "one" }, null), (new JsonObject { ["id"] = "two" }, null) };
            var pending = new List<string> { "a: quest X: true -> false" };
            var rows = Batch<FightBatch.Row>.Run(list, dir, "summary.json", false, (_, _) => Task.CompletedTask, b => Task.FromResult(b["id"]!.ToString() == "one"),
                _ => "# t\n", null, () => {
                    var r = pending.ToList();
                    pending.Clear();
                    return r;
                }).GetAwaiter().GetResult();
            Check(rows.Count == 2 && rows[0].RestoredExtra.Count == 1 && File.ReadAllText(Path.Combine(dir, "summary.json")).Contains("\"restored extra\"") &&
                  File.ReadAllText(Path.Combine(dir, "summary.md")).Contains("## Restored extra") && !rows[1].Restored,
                "batch: restored extra in summary.json and summary.md; a boss that is not put back ends the batch");

            Check(BatchBaseline.ServerValue(new JsonObject { ["ok"] = true, ["message"] = "bool Tut_03/Battle Scene (Server) = true" }) == "true" &&
                  BatchBaseline.ServerValue(new JsonObject { ["ok"] = true, ["message"] = "bool S/x (Player): a=true, b=unset" }) == "a=true, b=unset" &&
                  BatchBaseline.ServerValue(new JsonObject { ["ok"] = false, ["message"] = "no such item" }) == null && BatchBaseline.SameServer("a=false, b=unset", "a=false, b=false"),
                "baseline: the server's answers are read");
        } finally {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        Bystanders();
        Stopping();
        Doors();
        return _failures;
    }

    /// <summary>What three fight batches stopped on (2026-12-23): fields of no boss that do not stay.</summary>
    private static void Bystanders() {
        var dir = Path.Combine(Path.GetTempPath(), "harness-bystanders-" + Guid.NewGuid().ToString("N")[..8]);
        try {
            var world = new Fake();
            foreach (var g in world.Games.Values) {
                g.Pd["skullKingWillInvade"] = true;
                g.Pd["LastSetFieldName"] = "visitedStage";
                g.Pd["visitedStage"] = true;
                g.Pd["wokeGreyWarrior"] = false;
            }

            var bosses = new List<Dictionary<string, string>> { new() { ["scene"] = "Tut_03", ["resetId"] = "Battle Scene", ["defeatedFlag"] = "defeatedMossMother" } };
            var text = new StringWriter();
            var baseline = BatchBaseline.Open(world, "a", "b", "a", "Bay_01", dir, bosses, text).GetAwaiter().GetResult();
            baseline.Protect([new JsonObject { ["scene"] = "Tut_03", ["encounteredFlags"] = new JsonArray("wokeGreyWarrior") }]);
            bool Restore() => baseline.Restore(text, 0).GetAwaiter().GetResult();

            world.Games["b"].Pd["LastSetFieldName"] = "collectedGiantGullRemains";
            Check(Restore() && world.Sets.Count == 0, "bystanders: LastSetFieldName is not compared");

            world.StickyPd.Add(("b", "skullKingWillInvade", false));
            world.Games["b"].Pd["skullKingWillInvade"] = false;
            Check(Restore() && world.Loads.Count == 0 && baseline.Drain().Any(x => x.StartsWith("remark, does not stay") && x.Contains("skullKingWillInvade")),
                "bystanders: a field the game sets by itself is a remark with its reason, no second room");

            world.StickyPd.Add(("b", "visitedStage", false));
            world.Games["b"].Pd["visitedStage"] = false;
            Check(Restore() && world.Loads.Count == 2 && baseline.Drain().Any(x => x.StartsWith("remark, not put back") && x.Contains("visitedStage")),
                "bystanders: a field of no boss is set once more and then only remarked on");

            var final = baseline.Final(text).GetAwaiter().GetResult();
            Check(final.Count == 2 && final.Any(x => x.Contains("visitedStage")) && final.Any(x => x.Contains("skullKingWillInvade")) &&
                  File.ReadAllLines(Path.Combine(dir, "final-putback.txt")).Length == 2, "bystanders: the final put-back names all that differs: " + final.Count);

            world.StickyPd.Add(("b", "wokeGreyWarrior", true));
            world.Games["b"].Pd["wokeGreyWarrior"] = true;
            text.GetStringBuilder().Clear();
            Check(!Restore() && text.ToString().Contains("CANNOT PUT BACK") && text.ToString().Contains("b: PlayerData wokeGreyWarrior"), "bystanders: a boss's own flag that stays still stops");
        } finally {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static void Stopping() {
        var dir = Path.Combine(Path.GetTempPath(), "harness-stop-" + Guid.NewGuid().ToString("N")[..8]);
        var before = Environment.GetEnvironmentVariable("HARNESS_BATCH_DIR");
        Environment.SetEnvironmentVariable("HARNESS_BATCH_DIR", Path.Combine(dir, "registry"));
        try {
            var said = new StringWriter();
            var list = new List<(JsonObject, string?)> { (new JsonObject { ["id"] = "one" }, null), (new JsonObject { ["id"] = "two" }, null) };
            List<FightBatch.Row> rows;
            var restored = new List<string>();
            using (BatchControl.Start("fight-batch", "a", Path.Combine(dir, "out"))) {
                rows = Batch<FightBatch.Row>.Run(list, Path.Combine(dir, "out"), "summary.json", false, (_, _) => {
                    BatchControl.Stop("fight-batch", "a", said);
                    return Task.CompletedTask;
                }, b => {
                    restored.Add(b["id"]!.ToString());
                    return Task.FromResult(true);
                }, _ => "# t\n").GetAwaiter().GetResult();
            }

            Check(rows.Count == 1 && rows[0] is { Boss: "one", Restored: true } && restored.SequenceEqual(["one"]), "stop: the current boss is finished and put back, the next is not started");
            Check(BatchControl.Stop("fight-batch", "a", said) == 1 && BatchControl.Stop("late-batch", "b", said) == 1 && !File.Exists(Path.Combine(dir, "out", BatchControl.StopFile)),
                "stop: a run that has ended, or none, is said so");
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_BATCH_DIR", before);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static void Doors() {
        var shut = new HashSet<string> { "Battle Scene/Gates/Gate One", "Battle Scene/Gates/Gate Two" };
        var looks = new Queue<List<string>>([["Battle Scene/Gates/Gate One"], []]);
        var waited = 0;
        var still = FightRules.StillShut(() => Task.FromResult(looks.Dequeue()), shut, s => {
            waited = s;
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();
        Check(still.Count == 0 && waited == FightRules.DoorSeconds, "doors: a door that opens within 15 s is no fault");
        var side = new FightRules.Side("a", "S", true, true, false, 0, 0, true, true, true, FightBatch.ReadBoss(null, "x", new HashSet<string>()));
        var step = FightRules.Kill("host", side, side with { Name = "b", SceneHost = false }, ["Battle Scene/Gates/Gate One"], [], true, true, "");
        Check(step.Note == "doors stay shut after the kill (1): Gates/Gate One", "doors: the note names them: " + step.Note);
    }

    private sealed class Game {
        public Dictionary<string, JsonNode?> Pd = new() { ["geo"] = 5, ["respawnScene"] = "Bone_01", ["FisherWalkerTimer"] = 1.0, ["hasDash"] = true, ["defeatedMossMother"] = false };
        public Dictionary<string, JsonNode?> Sd = new() { ["Tut_03|Battle Scene|bool"] = true, ["Tut_03|Some Lever|bool"] = false };
        public Dictionary<string, JsonNode?> Quests = new() { ["Beastfly Hunt"] = new JsonObject { ["IsAccepted"] = false, ["HasBeenSeen"] = false } };
        public Dictionary<string, JsonNode?> Named = new() { ["Tools|Curve Claws"] = new JsonObject { ["IsUnlocked"] = true, ["AmountLeft"] = 3 } };
    }

    private sealed class Fake : IHarnessBackend {
        public readonly Dictionary<string, Game> Games = new() { ["a"] = new(), ["b"] = new() };
        public readonly Dictionary<string, string> Server = new() { ["item|Tut_03|Battle Scene"] = "true", ["pd|defeatedMossMother|a"] = "false", ["pd|defeatedMossMother|b"] = "false" };
        public readonly List<string> Sets = new();
        public string Refuse = "";
        /// <summary>Values the game sets again after that many writes of them.</summary>
        public readonly List<(string instance, string key, int times)> Sticky = new();
        public readonly List<string> Loads = new();
        /// <summary>PlayerData that stays at this value whatever is written.</summary>
        public readonly List<(string instance, string name, bool value)> StickyPd = new();
        private readonly List<JsonObject> _events = new();

        private static JsonObject Ok(JsonNode result) => new() { ["ok"] = true, ["result"] = result };
        private static JsonObject Values(Dictionary<string, JsonNode?> d) => new(d.Select(x => KeyValuePair.Create(x.Key, x.Value?.DeepClone())));

        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var g = Games[instance];
            if (command == Refuse) return Task.FromResult(Hx.Fail("save_guard", "refused"));
            if (command.EndsWith("set", StringComparison.Ordinal)) Sets.Add(command);
            JsonNode result = new JsonObject();
            switch (command) {
                case "scene/load":
                    Loads.Add($"{instance} {(string?) args!["scene"]}");
                    break;
                case "status": result = new JsonObject { ["game"] = new JsonObject { ["scene"] = Loads.LastOrDefault(l => l.StartsWith(instance + " "))?.Split(' ')[1] }, ["hero"] = new JsonObject() }; break;
                case "ssmp/status": result = new JsonObject { ["username"] = instance }; break;
                case "playerdata/get" when (string?) args!["diff"] == "values": result = new JsonObject { ["values"] = Values(g.Pd) }; break;
                case "scenedata/get" when (string?) args!["diff"] == "values": result = new JsonObject { ["values"] = Values(g.Sd) }; break;
                case "quest/get": result = new JsonObject { ["quests"] = Values(g.Quests) }; break;
                case "playerdata/named":
                    var lists = new JsonObject();
                    foreach (var (k, v) in g.Named) {
                        var p = k.Split('|');
                        if (lists[p[0]] == null) lists[p[0]] = new JsonObject();
                        lists[p[0]]![p[1]] = v?.DeepClone();
                    }

                    result = new JsonObject { ["lists"] = lists };
                    break;
                case "playerdata/set":
                    foreach (var (k, v) in args!["values"]!.AsObject()) {
                        var held = StickyPd.FindIndex(s => s.instance == instance && s.name == k);
                        g.Pd[k] = held < 0 ? v?.DeepClone() : JsonValue.Create(StickyPd[held].value);
                    }
                    break;
                case "scenedata/set":
                    foreach (var (k, v) in args!["values"]!.AsObject()) {
                        var at = $"{(string?) args["scene"]}|{k}|bool";
                        var i = Sticky.FindIndex(s => s.instance == instance && s.key == at && s.times > 0);
                        g.Sd[at] = i < 0 ? v?.DeepClone() : JsonValue.Create(true);
                        if (i >= 0) Sticky[i] = (instance, at, Sticky[i].times - 1);
                    }
                    break;
                case "quest/set":
                    g.Quests[(string) args!["name"]!] = args.DeepClone();
                    break;
                case "playerdata/named-set":
                    var key = $"{(string?) args!["field"]}|{(string?) args["name"]}";
                    if (args["data"] == null) g.Named.Remove(key);
                    else g.Named[key] = args["data"]!.DeepClone();
                    break;
                case "ssmp/command":
                    Command((string) args!["text"]!);
                    break;
            }

            return Task.FromResult(Ok(result));
        }

        private void Command(string text) {
            var words = System.Text.RegularExpressions.Regex.Matches(text, "\"[^\"]*\"|\\S+").Select(m => m.Value.Trim('"')).ToArray();
            var pd = words[2] == "pd";
            if (words[1] == "set") {
                Sets.Add(text);
                var at = pd ? $"pd|{words[3]}|{words[5]}" : $"item|{words[2]}|{words[3]}";
                if (Server.ContainsKey(at)) Server[at] = words[4];
                return;
            }

            var k = pd ? $"pd|{words[3]}|{words[4]}" : $"item|{words[2]}|{words[3]}";
            var ok = Server.TryGetValue(k, out var value);
            _events.Add(new JsonObject {
                ["seq"] = _events.Count + 1, ["name"] = "world_data",
                ["data"] = new JsonObject { ["action"] = "get", ["id"] = pd ? words[3] : words[3], ["ok"] = ok, ["message"] = $"x (Server) = {value}" }
            });
        }

        public string Description => "made up";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) =>
            Task.FromResult(new JsonObject { ["events"] = new JsonArray(_events.Skip((int) since).Select(e => (JsonNode) e.DeepClone()).ToArray()) });
        public Task<long> LatestEventSeq() => Task.FromResult((long) _events.Count);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
    }
}
