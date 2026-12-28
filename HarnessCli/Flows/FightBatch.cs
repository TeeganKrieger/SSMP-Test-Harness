using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HarnessCli.Client;
using SSMPTestHarness.Shared;
using static HarnessCli.Flows.FightRules;

namespace HarnessCli.Flows;

/// <summary>
/// `harness fight-batch`: the fight of each boss in the steps of the ledger (start, fight, damage, death, takeover, kill by host and by client, re-entry, reward),
/// judged by <see cref="FightRules"/>. Starting and killing are the boss-start and boss-defeat-shared flows with the vars of gen-plan; boss-restore between.
/// </summary>
internal static class FightBatch {
    private const string Usage = "usage: harness fight-batch --host INSTANCE --client INSTANCE --bosses all|ID,ID,... [--out DIR (again: resume)] [--retry-failed] " +
                                 "[--steps start,death,... (start always runs)] [--wipe (death step in mode Downed: also both down)] " +
                                 "[--admin INSTANCE] [--staging Bay_01] [--var k=v (for boss-start)]... [--ledger --by A|B|C|D|main [--kit N]] [--sound]\n" +
                                 "       harness fight-batch --stop --host INSTANCE   (that host's batch ends after its current boss is put back)\n" +
                                 "       harness fight-batch --recheck DIR [--out FILE] [--track track.py]   (what the still-boss rules change in an earlier run; writes nothing)";
    private const int Damaging = 5, DamageWindowMs = 30000;

    internal static readonly string[] Columns = ["start", "fight", "damage", "death", "takeover", "killhost", "exithost", "killclient", "exitclient", "room", "reward"];

    /// <summary>Left out of "all" while their softlocks are open (named explicitly they run).</summary>
    internal static readonly Dictionary<string, string> Softlocks = new() {
        ["crustking"] = "open softlock: the client is left in the memory arena after the fight",
        ["nyleth"] = "open softlock after the fight (memory arena), not fixed yet",
        ["karmelita-memory"] = "open softlock after the fight (memory arena), not fixed yet",
        ["widow"] = "open softlock: the watcher stays behind the closed gates",
        ["boneeastjailer"] = "can capture a player (crest and items gone until they break out): run it by name, at the end",
        ["greymoor05jailer"] = "can capture a player (crest and items gone until they break out): run it by name, at the end"
    };

    internal static List<(JsonObject boss, string? skip)> Select(List<JsonObject> known, string list, HashSet<string> slow) =>
        LateBatch.Select(known, list, slow).Select(x => (x.boss, x.skip ?? (list == "all" ? Softlocks.GetValueOrDefault(x.boss["id"]!.ToString()) : null))).ToList();

    internal sealed record FsmBoss(string Match, string Fsm, string HpVar, string KillEvent);

    internal sealed class Row : IBatchRow {
        public string Boss { get; set; } = "";
        public string Result { get; set; } = "";
        public double Minutes { get; set; }
        public bool Restored { get; set; } = true;
        [JsonPropertyName("restored extra")]
        public List<string> RestoredExtra { get; set; } = new();
        public Dictionary<string, Step> Steps { get; set; } = new();
    }

    /// <summary>The game did not answer or refused: says nothing about the mod.</summary>
    internal sealed class CouldNotRun(string message) : Exception(message);

    public static async Task<int> Command(Args a) {
        if (a.Option("recheck") is { } old) return await FightRecheck.Run(old, a);
        var host = a.Option("host") ?? throw new UsageException(Usage);
        if (a.Flag("stop")) return BatchControl.Stop("fight-batch", host, Console.Out);
        var client = a.Option("client") ?? throw new UsageException(Usage);
        var list = a.Option("bosses") ?? throw new UsageException(Usage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        var extra = new Dictionary<string, string>();
        foreach (var kv in a.Options("var")) {
            var i = kv.IndexOf('=');
            if (i <= 0) throw new UsageException("--var expects key=value");
            extra[kv[..i]] = kv[(i + 1)..];
        }

        var bosses = Select(RoomDiff.AllBosses(), list, SlowScenes.Load().Keys.ToHashSet(StringComparer.Ordinal));
        var only = Steps(a.Option("steps"));
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"fight-batch-{DateTime.Now:yyyyMMdd-HHmmss}");
        var staging = a.Option("staging") ?? "Bay_01";
        var admin = a.Option("admin") ?? host;
        var ledger = BossLedger.From(a);
        using var control = BatchControl.Start("fight-batch", host, dir);
        Environment.SetEnvironmentVariable("HARNESS_NO_RECIPES", "1");
        await using var transport = new TransportWatch(await Program.BackendFor(a));

        var baseline = await BatchBaseline.Open(transport, host, client, admin, staging, dir,
            bosses.Where(x => x.skip == null).Select(x => new BossPlan(x.boss, host, client, admin, extra).Start).ToList(), Console.Out);
        baseline.Protect(bosses.Where(x => x.skip == null).Select(x => x.boss));
        async Task<bool> Restore(JsonObject boss) =>
            await LateBatch.WaitAlive(transport, host, client, staging, Console.Out) &&
            await LateBatch.PutBack(transport, host, client, new BossPlan(boss, host, client, admin, extra).Start, staging, Console.Out) & await baseline.Restore(Console.Out);

        async Task RunOne(JsonObject boss, Row row) {
            var plan = new BossPlan(boss, host, client, admin, extra);
            row.Steps = await transport.Once(() => new Fight(transport, plan, Path.Combine(dir, plan.Id), staging, () => Restore(boss)) { Sound = a.Flag("sound"), Only = only, Wipe = a.Flag("wipe") }.Run(),
                steps => steps.Values.All(s => s.Status != NotTested), () => Restore(boss));
            row.Result = ResultOf(row.Steps);
        }

        var rows = await Batch<Row>.Run(bosses, dir, "summary.json", a.Flag("retry-failed"), RunOne,
            boss => transport.Once(() => Restore(boss), ok => ok, () => Task.FromResult(true)), r => "# Fights, all bosses\n\n" + Table(r),
            ledger == null ? null : row => ledger.Write(row.Boss, LedgerEntries(row, Path.Combine(dir, row.Boss), host, client)), baseline.Drain);
        var final = await baseline.Final(Console.Out);
        File.AppendAllText(Path.Combine(dir, "summary.md"), "\n## Final put-back\n\n" + string.Concat(final.Select(l => $"- {Hx.Md(l)}\n")));
        Console.WriteLine();
        Console.Write(Table(rows));
        Console.WriteLine($"fight-batch: {Path.Combine(dir, "summary.md")}");
        return rows.All(r => r.Restored) && rows.Count(r => r.Result != "") == bosses.Count ? 0 : 2;
    }

    /// <summary>The steps of --steps, with "start" (nothing can be seen without a fight). Null: all.</summary>
    internal static HashSet<string>? Steps(string? list) {
        if (list == null) return null;
        var names = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var unknown = names.Where(n => !Columns.Contains(n)).ToList();
        if (names.Length == 0 || unknown.Count > 0) throw new UsageException($"--steps takes {string.Join(",", Columns)}; not known: {string.Join(", ", unknown)}");
        return names.Append("start").ToHashSet(StringComparer.Ordinal);
    }

    internal static string ResultOf(Dictionary<string, Step> steps) {
        var failed = steps.Values.Count(s => s.Status == Fail);
        var skipped = steps.Values.Count(s => s.Status == NotTested);
        return failed + skipped == 0 ? "ok" : $"{failed} failed, {skipped} not tested";
    }

    internal static string Table(List<Row> rows) {
        var s = new StringBuilder($"| boss | {string.Join(" | ", Columns)} | result | minutes |\n|{string.Concat(Enumerable.Repeat("---|", Columns.Length + 3))}\n");
        foreach (var r in rows) {
            var cells = Columns.Select(c => r.Steps.TryGetValue(c, out var st) ? st.Status + (st.Status == Pass && st.Partial ? " (part)" : "") : "-");
            s.Append($"| {r.Boss} | {string.Join(" | ", cells)} | {Hx.Md(r.Result)}{(r.Restored ? "" : " (NOT put back)")} | {Hx.F(r.Minutes)} |\n");
        }

        foreach (var r in rows.Where(r => r.Steps.Count > 0)) {
            s.Append($"\n## {r.Boss}\n\n");
            foreach (var c in Columns)
                if (r.Steps.TryGetValue(c, out var st)) s.Append($"- {c}: {st.Status}: {Hx.Md(st.Note)}\n");
        }

        return s.ToString();
    }

    /// <summary>PASS is ok, or partly when only part was seen or the start was forced; FAIL is broken; NOT TESTED is not written (it would wipe what others saw).</summary>
    internal static List<BossLedger.Entry> LedgerEntries(Row row, string dir, string? host = null, string? client = null) => Columns
        // the ledger has no check of its own for leaving the room: a player stuck after a kill makes that kill broken
        .Where(c => !c.StartsWith("exit", StringComparison.Ordinal))
        .Select(c => (c, exit: row.Steps.GetValueOrDefault(c.Replace("kill", "exit"))))
        .Select(x => (x.c, s: x.c.StartsWith("kill", StringComparison.Ordinal) && x.exit is { Status: Fail } ? x.exit : row.Steps.GetValueOrDefault(x.c)))
        .Where(x => x.s != null && x.s.Status != NotTested)
        .Select(x => {
            var (c, s) = (x.c, x.s!);
            var note = LedgerNote(s.Note, host, client);
            return new BossLedger.Entry(c, s.Status == Fail ? "broken" : s.Partial ? "partly" : "ok", note,
                Path.Combine(dir, "steps.json"), s.Status == Pass && s.Partial);
        }).ToList();

    /// <summary>A step's note as a reader of the ledger can follow it: "host" and "client" for the instance names.</summary>
    internal static string LedgerNote(string note, string? host, string? client) {
        foreach (var (name, role) in new[] { (host, "host"), (client, "client") })
            if (!string.IsNullOrEmpty(name)) note = Regex.Replace(note, $@"(?<![\w-]){Regex.Escape(name)}(?![\w-])", role);
        note = Regex.Replace(note, @"^(host|client) dies and returns, boss health (\d+) to \2 on both; (host|client) dies and returns, boss health (\d+) to \4 on both$",
            "host and client each die and return; the boss keeps its health on both");
        return note.Length == 0 ? note : char.ToUpperInvariant(note[0]) + note[1..];
    }

    /// <summary>The vars of the flows for one boss: those of `gen-plan boss-matrix`.</summary>
    internal sealed class BossPlan {
        public string Id { get; }
        public string Host { get; }
        public string Client { get; }
        public string Scene { get; }
        public string Gate { get; }
        public Arena.Data ArenaData { get; }
        /// <summary>Set for a boss without a health object (bosses.json "fsmBoss").</summary>
        public FsmBoss? Fsm { get; }
        public bool ArenaRef { get; }
        public string BossName { get; }
        public string Flag { get; }
        public string Admin { get; }
        public List<string> Rewards { get; }
        public HashSet<string> EndStates { get; } = new(StringComparer.Ordinal);
        public bool Forced { get; }
        public Dictionary<string, string> Start { get; }
        private readonly Dictionary<string, (Dictionary<string, string> vars, int timeoutMs)> _kill = new();

        public BossPlan(JsonObject b, string host, string client, string admin, Dictionary<string, string> extra) {
            (Id, Host, Client, Admin) = (b["id"]!.ToString(), host, client, admin);
            Scene = b["scene"]!.ToString();
            Gate = b["gate"]?.ToString() ?? "left1";
            double? D(string key) => Hx.Num(b[key]);
            ArenaData = new Arena.Data(D("arenaMinX"), D("arenaMaxX"), D("arenaX"), D("arenaY"));
            ArenaRef = b["arenaRef"]?.ToString() == "arena";
            BossName = b["bossEntityName"]!.ToString();
            if (b["fsmBoss"] is JsonObject f) Fsm = new FsmBoss(f["match"]!.ToString(), f["fsm"]!.ToString(), f["hpVar"]!.ToString(), f["killEvent"]!.ToString());
            Flag = (b["defeatedFlags"] as JsonArray)?.FirstOrDefault()?.ToString() ?? "";
            Rewards = (b["rewardFlags"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
            if (b["defeatCriteria"]?["controlState"]?.ToString() is { Length: > 0 } one) EndStates.Add(one);
            foreach (var x in b["defeatCriteria"]?["controlStates"] as JsonArray ?? []) EndStates.Add(x!.ToString());

            Dictionary<string, string> Vars(JsonObject step) => (step["vars"] as JsonObject ?? new JsonObject()).ToDictionary(kv => kv.Key, kv => (kv.Value?.ToString() ?? "")
                .Replace("${clientInstance}", client).Replace("${hostInstance}", host));

            foreach (var (who, killer) in new[] { ("host", "host"), ("client", "client") }) {
                var (start, _, defeat, _) = PlanGen.BossSteps(b, BossName, killer, admin, "", new List<string>());
                Start = Vars(start);
                var kill = Vars(defeat);
                // the other checks of that flow are not this step's business, and the restore comes after it
                kill["restoreAfter"] = "false";
                kill["spawnParity"] = "false";
                _kill[who] = (kill, (int?) defeat["timeoutMs"] ?? 600000);
            }

            var required = (b["requiredFlags"] as JsonObject ?? []).ToList();
            var on = 0;
            var off = 0;
            foreach (var (name, value) in required) {
                if ((bool?) value == true && on < 4) Start![$"reqTrue{++on}"] = name;
                if ((bool?) value == false && off < 3) Start![$"reqFalse{++off}"] = name;
            }

            foreach (var (k, v) in extra) Start![k] = v;
            var recipe = Recipes.LoadAll().FirstOrDefault(r => (string.Equals(r.Boss ?? r.Name, Id, StringComparison.OrdinalIgnoreCase) || string.Equals(r.Name, BossName, StringComparison.OrdinalIgnoreCase)) && !r.Disabled);
            Forced = recipe != null && Forces(recipe.Doc);
        }

        public (Dictionary<string, string> vars, int timeoutMs) Kill(string who) => _kill[who];

        /// <summary>A recipe that does more than move the player and press keys.</summary>
        internal static bool Forces(JsonObject recipe) => (recipe["steps"] as JsonArray ?? [])
            .Any(s => s?["command"]?.ToString() is { } c && new[] { "fsm/", "reflect/", "go/", "component/", "playerdata/", "scenedata/" }.Any(p => c.StartsWith(p, StringComparison.Ordinal)));
    }

    /// <summary>Console and the boss's log file at once.</summary>
    private sealed class Tee(TextWriter a, TextWriter b) : TextWriter {
        public override Encoding Encoding => a.Encoding;
        public override void Write(char value) {
            a.Write(value);
            b.Write(value);
        }

        public override void Write(string? value) {
            a.Write(value);
            b.Write(value);
        }

        public override void WriteLine(string? value) {
            a.WriteLine(value);
            b.WriteLine(value);
        }
    }

    private sealed class Fight(IHarnessBackend backend, BossPlan p, string dir, string staging, Func<Task<bool>> restore) {
        private readonly Dictionary<string, Step> _steps = new();
        private readonly List<string> _seen = new();
        private bool _engageForced;
        // the server's death mode, read once per boss, never changed; and where this boss's server events begin
        private string? _mode;
        private long _since;
        private DeathWatch? _watch;
        private DeathWatch Watch => _watch ??= new DeathWatch(backend, p.Admin, Look, Die, Sleep, Note);
        // players the tool has set down at another height than before, until their camera has found them
        private readonly HashSet<string> _displaced = new();

        private void Note(string line) {
            _seen.Add($"{DateTime.Now:HH:mm:ss} {line}");
            Console.WriteLine($"  {line}");
        }

        private readonly Dictionary<string, List<SceneGates.Gate>> _gates = new();
        private readonly HashSet<(string scene, string gate)> _failedGates = new();

        private HashSet<string> Failed(string scene) => _failedGates.Where(f => f.scene == scene).Select(f => f.gate).ToHashSet();

        /// <summary>The gate to enter a scene by: the data's until the scene's real gates were read; never one that already failed.</summary>
        private string? GateOf(string scene, string wanted) => SceneGates.Choose(_gates.GetValueOrDefault(scene) ?? [], wanted, Failed(scene));

        /// <summary>Reads the real gates of the scene an instance stands in (once).</summary>
        private async Task ReadGates(string inst, string scene) {
            if (_gates.ContainsKey(scene)) return;
            var r = await Hx.Call(backend, inst, "scene/map", new JsonObject { ["include"] = new JsonArray("transitions") }, 15000);
            if (!Hx.Ok(r)) return;
            var gates = SceneGates.Parse(Hx.R(r));
            if (gates.Count == 0) return;
            _gates[scene] = gates;
            Note($"gates of {scene}: {string.Join(", ", gates.Select(g => g.Name + (g.Inactive ? " (off)" : "")))}");
        }

        private async Task<JsonNode> Ask(string inst, string command, JsonObject? args = null, int timeoutMs = 20000) {
            FlowContext.Ct.ThrowIfCancellationRequested();
            var r = await Hx.Call(backend, inst, command, args, timeoutMs);
            return Hx.Ok(r) && Hx.R(r) is { } result ? result : throw new CouldNotRun($"{command} on {inst}: {Hx.Err(r)}");
        }

        private async Task<Side> Look(string inst) {
            var st = await Ask(inst, "status");
            var hero = st["hero"];
            var x = Hx.Num(hero?["position"]?["x"]) ?? 0;
            var y = Hx.Num(hero?["position"]?["y"]) ?? 0;
            var probe = await Hx.Call(backend, inst, "arena/probe", new JsonObject { ["points"] = new JsonArray() }, 15000);
            var view = Hx.Ok(probe) ? Hx.R(probe)?["camera"]?["view"] : null;
            bool? inView = view == null ? null : x >= (Hx.Num(view["minX"]) ?? 0) && x <= (Hx.Num(view["maxX"]) ?? 0) && y >= (Hx.Num(view["minY"]) ?? 0) && y <= (Hx.Num(view["maxY"]) ?? 0);
            var entities = (await Ask(inst, "entities", new JsonObject { ["name"] = p.BossName, ["includeInactive"] = true }))["entities"];
            var playing = (string?) st["game"]?["gameState"] == "PLAYING";
            var controllable = (bool?) hero?["acceptingInput"] == true && (bool?) hero?["controlRelinquished"] != true && (bool?) hero?["transitioning"] != true;
            var side = new Side(inst, (string?) st["game"]?["scene"] ?? "?", playing, controllable, (bool?) hero?["dead"] == true || Hx.Num(hero?["health"]) is <= 0, x, y,
                (bool?) st["ssmp"]?["isSceneHost"] == true, (bool?) st["game"]?["fader"]?["hudVisible"] != false && (Hx.Num(st["game"]?["fader"]?["alpha"]) ?? 0) < 0.9, inView,
                p.Fsm is { } fsm ? await FsmLook(inst, fsm) : ReadBoss(entities, p.BossName, p.EndStates));
            if (inView == true) _displaced.Remove(inst);
            return side with { Displaced = _displaced.Contains(inst) };
        }

        private async Task<(Side host, Side client)> LookBoth(string label) {
            var sides = await Task.WhenAll(Look(p.Host), Look(p.Client));
            _seen.Add($"{DateTime.Now:HH:mm:ss} {label}: {JsonSerializer.Serialize(sides)}");
            return (sides[0], sides[1]);
        }

        private static Task Sleep(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds), FlowContext.Ct);

        private Task God(string inst, bool on) => Ask(inst, "hero/godmode", new JsonObject { ["on"] = on });

        /// <summary>Loads a scene by a gate it has; a load that fails is not repeated with the same gate.</summary>
        private async Task Load(string inst, string scene, string wanted) {
            var errors = new List<string>();
            for (var attempt = 0; attempt < 3; attempt++) {
                if (GateOf(scene, wanted) is not { } gate) break;
                FlowContext.Ct.ThrowIfCancellationRequested();
                var r = await LoadGuard.Load(backend, inst, scene, new JsonObject { ["scene"] = scene, ["gate"] = gate, ["noRecipes"] = true }, 90000);
                var error = Hx.Ok(r) ? await Hx.EnsureHeroReady(backend, inst, scene, gate, 90000) : Hx.Err(r);
                if (error == null) {
                    _displaced.Remove(inst);
                    await ReadGates(inst, scene);
                    return;
                }

                errors.Add($"gate {gate}: {error}");
                _failedGates.Add((scene, gate));
                // a game that stands in another room is not stuck
                if (error.Contains(" instead of ", StringComparison.Ordinal)) Note($"{inst}: {error}");
                else await Unstick(inst, scene);
                // the other player may stand in the scene: its gates say what else there is to try
                await ReadGates(inst == p.Host ? p.Client : p.Host, scene);
                if (!_gates.ContainsKey(scene) && SceneGates.Choose([], "right1", Failed(scene)) is { } other) wanted = other;
            }

            throw new CouldNotRun($"{inst} did not arrive in {scene}: {string.Join("; ", errors)}");
        }

        /// <summary>Frees a game that hangs in a transition (SSMP's /unstick).</summary>
        private async Task Unstick(string inst, string scene) {
            Note($"{inst}: the load of {scene} failed; /unstick");
            await Hx.Call(backend, inst, "ssmp/command", new JsonObject { ["text"] = "/unstick" }, 15000);
            await Task.Delay(3000, FlowContext.Ct);
        }

        /// <summary>
        /// Puts a returning hero where they stood before, else where the other player stands: that x and that height (the first floor below the point, checked
        /// afterwards: a floor further down is another room of the fight). False: neither worked.
        /// </summary>
        private async Task<bool> Return(string mover, params Side[] spots) {
            foreach (var spot in spots.Where(s => s.Scene == p.Scene)) {
                var set = await Hx.Call(backend, mover, "hero/set",
                    new JsonObject { ["x"] = spot.X, ["y"] = spot.Y, ["snapToFloor"] = true, ["floor"] = "below", ["floorWaitMs"] = 3000 }, 15000);
                if (!Hx.Ok(set)) {
                    Note($"{mover}: not set down at {Hx.F(spot.X)},{Hx.F(spot.Y)}: {Hx.Trunc(Hx.Err(set), 120)}");
                    continue;
                }

                await Sleep(1);
                var now = await Look(mover);
                if (!now.Controllable) {
                    await Sleep(2);
                    now = await Look(mover);
                }

                // no control where it was set down: water and the like
                var fits = now.Scene == p.Scene && now.Controllable && Math.Abs(now.Y - spot.Y) <= FightRules.HeightFit;
                Note($"{mover}: set down for {Hx.F(spot.X)},{Hx.F(spot.Y)}, stands at {Hx.F(now.X)},{Hx.F(now.Y)}{(fits ? "" : now.Controllable ? " (wrong height)" : " (no control there)")}");
                if (!fits) continue;
                // the other player's place may be at another height than where this hero stood
                if (Math.Abs(now.Y - spots[0].Y) > FightRules.HeightFit) _displaced.Add(mover);
                return true;
            }

            return false;
        }

        private async Task<List<string>> ClosedGates(string inst) {
            var state = await Ask(inst, "arena/state", new JsonObject { ["name"] = p.BossName });
            return (state["battleScenes"] as JsonArray ?? []).SelectMany(b => b?["gates"] as JsonArray ?? []).Concat(state["gates"] as JsonArray ?? [])
                .Where(g => (bool?) g?["closed"] == true).Select(g => (string?) g!["path"] ?? "?").ToList();
        }

        private async Task<bool?> FlagOf(string inst, string flag) =>
            flag.Length == 0 ? null : (await Ask(inst, "playerdata/get", new JsonObject { ["names"] = new JsonArray(flag) }))["values"]?[flag] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

        // what the last look at the arena found worth knowing
        private List<string> _info = new();

        /// <summary>The players whose camera does not show this point.</summary>
        private async Task<List<string>> OffScreen(double x, double y) {
            var names = new List<string>();
            foreach (var inst in new[] { p.Host, p.Client }) {
                var r = await Hx.Call(backend, inst, "arena/probe", new JsonObject { ["points"] = new JsonArray() }, 15000);
                if (Hx.Ok(r) && Hx.R(r)?["camera"]?["view"] is { } v && (x < Hx.Num(v["minX"]) || x > Hx.Num(v["maxX"]) || y < Hx.Num(v["minY"]) || y > Hx.Num(v["maxY"]))) names.Add(inst);
            }

            return names;
        }

        private async Task<IReadOnlyList<string>> ArenaDiffs(bool afterEnd) {
            var r = await ArenaSync.Run(backend, p.Host, p.Client, p.BossName, afterEnd, 2000, 3000, FlowContext.Ct);
            _info = (r["info"] as JsonArray ?? []).Select(w => w!.ToString()).ToList();
            return (r["warnings"] as JsonArray ?? []).Select(w => w!.ToString()).ToList();
        }

        public bool Sound { get; init; }

        private async Task<SoundRecorder?> Listen(string into) {
            var recorder = await SoundRecorder.Start(backend, p.Host, p.Client, into);
            if (recorder.Error == null) return recorder;
            Console.WriteLine($"sound is not recorded: {recorder.Error}");
            return null;
        }

        public HashSet<string>? Only { get; init; }
        public bool Wipe { get; init; }

        /// <summary>The steps that were chosen; the others are not written at all.</summary>
        private Dictionary<string, Step> Chosen() => _steps.Where(s => Only?.Contains(s.Key) != false).ToDictionary(s => s.Key, s => s.Value);

        private async Task Step(string name, Func<Task<Step>> run) {
            if (Only?.Contains(name) == false) {
                _steps[name] = Skip("not chosen (--steps)");
                return;
            }

            Console.WriteLine($"--- {p.Id}: {name}");
            var from = _seen.Count;
            Step step;
            await using var sound = Sound && name is "fight" or "killhost" or "killclient" ? await Listen(Path.Combine(dir, "sound-" + name)) : null;
            try {
                step = await run();
            } catch (CouldNotRun e) {
                step = Skip("could not run: " + e.Message);
            } catch (Exception e) when (e is not (SaveAlertException or OperationCanceledException)) {
                step = Skip("could not run: " + e.Message);
            }

            // what was heard goes into the note; it does not decide the step
            if (sound != null) step.Note += " | sound: " + (await sound.Finish($"{p.Id} {name}")).Verdict;
            step.Evidence = _seen.Skip(from).ToList();
            _steps[name] = step;
            Console.WriteLine($"{step.Status} {name}: {step.Note}");
            File.WriteAllText(Path.Combine(dir, "steps.json"), JsonSerializer.Serialize(Chosen(), new JsonSerializerOptions { WriteIndented = true }));
        }

        private async Task<(string result, string log)> Flow(string name, Dictionary<string, string> vars, int timeoutMs) {
            var text = new StringWriter();
            await using var file = new StreamWriter(Path.Combine(dir, "flows.log"), true);
            var result = await Program.RunFlowAny(backend, name, new Dictionary<string, string>(vars), new JsonObject { ["game"] = p.Host }, new Tee(new Tee(Console.Out, file), text), timeoutMs);
            return (result, text.ToString());
        }

        /// <summary>boss-start, while both games are watched for a boss title (it shows for a few seconds only).</summary>
        private async Task<(bool fighting, bool titleHost, bool titleClient)> StartFight(bool retryGate = true) {
            // a top or door gate in the data: see first whether the room has a side gate (which is safer to enter by)
            if (!p.Gate.StartsWith("left", StringComparison.Ordinal) && !p.Gate.StartsWith("right", StringComparison.Ordinal) && !_gates.ContainsKey(p.Scene))
                // boss-start has not reset the boss yet: a beaten arena may throw the hero out again
                await LoadGuard.Unbeaten(backend, p.Host, p.Start, async () => {
                    await Load(p.Host, p.Scene, p.Gate);
                    await Load(p.Host, staging, "left1");
                });
            await Load(p.Client, staging, "left1");
            await Load(p.Host, staging, "left1");
            var gate = GateOf(p.Scene, p.Gate) ?? throw new CouldNotRun($"no gate of {p.Scene} left to try");
            var seen = new HashSet<string>();
            using var stop = new CancellationTokenSource();
            async Task Watch(string inst) {
                while (!stop.IsCancellationRequested) {
                    var r = await Hx.Call(backend, inst, "fsm/list", new JsonObject { ["match"] = "(?i)boss.*title|title.*boss" }, 10000);
                    if (Hx.Ok(r) && (Hx.R(r)?["fsms"] as JsonArray ?? []).Any(f => (bool?) f?["active"] == true && f["activeState"]?.ToString() is { Length: > 0 } st &&
                                                                                  !st.Contains("Idle", StringComparison.OrdinalIgnoreCase) && !st.Contains("Init", StringComparison.OrdinalIgnoreCase)))
                        seen.Add(inst);
                    try {
                        await Task.Delay(700, stop.Token);
                    } catch (OperationCanceledException) {
                        return;
                    }
                }
            }

            var watching = Task.WhenAll(Watch(p.Host), Watch(p.Client));
            string result, log;
            try {
                (result, log) = await Flow("boss-start", new Dictionary<string, string>(p.Start) { ["otherInstance"] = p.Client, ["gate"] = gate }, 420000);
            } finally {
                stop.Cancel();
                await watching;
            }

            _engageForced = log.Contains("ENGAGED via fsm event", StringComparison.Ordinal);
            Note($"boss-start: {result}");
            _displaced.UnionWith(FightRules.MovedInHeight(log));
            var stuck = new List<string>();
            foreach (var inst in new[] { p.Host, p.Client }) {
                var st = await Ask(inst, "status");
                if ((string?) st["game"]?["scene"] != p.Scene || (string?) st["game"]?["gameState"] is "ENTERING_LEVEL" or "LOADING") stuck.Add(inst);
            }

            if (result != "passed" && stuck.Count > 0) {
                // a load that did not work: not again with this gate
                _failedGates.Add((p.Scene, gate));
                foreach (var inst in stuck) await Unstick(inst, p.Scene);
                if (retryGate && GateOf(p.Scene, p.Gate) != null) return await StartFight(false);
            } else await ReadGates(p.Host, p.Scene);

            return (result == "passed", seen.Contains(p.Host), seen.Contains(p.Client));
        }

        /// <summary>Both players must really stand in the arena (put there if not) for what follows to count.</summary>
        private async Task InArena() {
            var r = await Arena.Run(backend, [p.Host, p.Client], p.BossName, "fight-batch", p.ArenaData, p.ArenaRef, true, 5000, 1500, FlowContext.Ct);
            foreach (var line in r["lines"] as JsonArray ?? []) Note("arena " + line);
            foreach (var hero in (r["heroes"] as JsonArray ?? []).OfType<JsonObject>())
                if ((bool?) hero["moved"] == true && Hx.Num(hero["before"]?["y"]) is { } was && Hx.Num(hero["after"]?["y"]) is { } now && Math.Abs(now - was) > FightRules.HeightFit)
                    _displaced.Add((string) hero["instance"]!);
            if ((bool?) r["inside"] != true)
                throw new CouldNotRun(r["arena"] == null ? "where the arena is cannot be told (no sensible box from data, camera lock zones, gates or the boss)"
                    : "not both players stand in the arena: " + Hx.Trunc((string?) r["summary"] ?? "", 200));
        }

        /// <summary>Both players in the arena with the boss alive; else the boss is put back and started again.</summary>
        private async Task EnsureFight() {
            var (h, c) = await LookBoth("before the step");
            if (h.Scene == p.Scene && c.Scene == p.Scene && h.Boss.Alive && c.Boss.Alive && !h.Dead && !c.Dead) {
                await InArena();
                return;
            }

            Note("the fight is not running any more: putting the boss back and starting again");
            if (!await restore()) throw new CouldNotRun("the boss could not be put back");
            if (!(await StartFight()).fighting) throw new CouldNotRun("the fight did not start again");
            (h, c) = await LookBoth("after starting again");
            if (!h.Boss.Alive || !c.Boss.Alive) throw new CouldNotRun("no living boss on both after starting again");
            await InArena();
        }

        /// <summary>Presses jump while this game shows a dialogue box. True: there was one.</summary>
        private async Task<bool> PressTalk(string inst) {
            var pressed = 0;
            while (pressed < 30) {
                var r = await Hx.Call(backend, inst, "reflect/get", new JsonObject { ["type"] = "DialogueBox", ["member"] = "_instance.isDialogueRunning" }, 5000);
                if (!Hx.Ok(r) || !string.Equals(Hx.R(r)?["value"]?.ToString(), "true", StringComparison.OrdinalIgnoreCase)) break;
                await Hx.Call(backend, inst, "input", new JsonObject { ["timeline"] = new JsonArray(new JsonObject { ["action"] = "jump", ["pressMs"] = 100 }) }, 5000);
                pressed++;
                await Sleep(0.7);
            }

            if (pressed > 0) Note($"{inst}: pressed through a dialogue box ({pressed} press(es))");
            return pressed > 0;
        }

        /// <summary>A boss without a health object, read from its FSM: there while the object is on, alive until the game's defeat flag is set.</summary>
        private async Task<Boss> FsmLook(string inst, FsmBoss fsm) {
            var r = await Hx.Call(backend, inst, "fsm/vars", new JsonObject { ["match"] = fsm.Match, ["fsm"] = fsm.Fsm, ["includeInactive"] = false }, 15000);
            var found = Hx.Ok(r) ? (Hx.R(r)?["fsms"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault() : null;
            if (found == null) return Boss.None;
            var hp = (int) (Hx.Num(found["ints"]?[fsm.HpVar]) ?? Hx.Num(found["floats"]?[fsm.HpVar]) ?? 0);
            var path = (string?) found["path"] ?? "";
            var go = await Hx.Call(backend, inst, "go/find", new JsonObject { ["contains"] = path.Split('/')[^1], ["includeInactive"] = false }, 15000);
            var at = (Hx.Ok(go) ? Hx.R(go)?["matches"] as JsonArray : null)?.OfType<JsonObject>().FirstOrDefault(m => (string?) m["path"] == path)?["position"];
            return new Boss(true, await FlagOf(inst, p.Flag) != true, hp, 0, Hx.Num(at?["x"]) ?? 0, Hx.Num(at?["y"]) ?? 0, (string?) found["activeState"] ?? "", null, 1, false);
        }

        public async Task<Dictionary<string, Step>> Run() {
            Directory.CreateDirectory(dir);
            _since = await backend.LatestEventSeq();
            _mode = await Watch.ReadMode();
            Note($"boss death mode of the server: {_mode ?? "could not be read (judged as Normal)"}");
            await Step("start", async () => {
                var (fighting, titleHost, titleClient) = await StartFight();
                if (fighting) await InArena();
                var (h, c) = await LookBoth("after the start");
                return Start(h, c, p.Scene, fighting, p.Forced || _engageForced, titleHost, titleClient);
            });
            // without a running fight nothing else can be seen
            if (_steps["start"].Status == NotTested) {
                foreach (var name in Columns.Skip(1)) _steps[name] = Skip(_steps["start"].Note);
                File.WriteAllText(Path.Combine(dir, "steps.json"), JsonSerializer.Serialize(Chosen(), new JsonSerializerOptions { WriteIndented = true }));
                return Chosen();
            }

            string? asleep = null;
            await Step("fight", async () => {
                await EnsureFight();
                await God(p.Host, true);
                await God(p.Client, true);
                async Task<List<(Side, Side)>> Samples() {
                    var samples = new List<(Side, Side)>();
                    for (var i = 0; i < 10; i++) {
                        samples.Add(await LookBoth($"watch {i}"));
                        await Sleep(2);
                    }

                    return samples;
                }

                var samples = await Samples();
                if (StillState(samples.Select(s => Real(s.Item1, s.Item2)).ToList()) is not { } state) return Fight(samples);
                Note($"the boss stands still (state '{state}'): trying to wake it");
                var (woke, forced) = await Wake();
                if (woke != null) {
                    asleep = woke;
                    return NeverWoke(woke);
                }

                if (forced && _steps["start"] is { Status: Pass } start) (start.Note, start.Partial) = ("forced start (the boss slept until sent events), boss on both", true);
                return Fight(await Samples());
            });
            // a boss that never fought: nothing that was or would be seen of it counts
            if (asleep != null) {
                foreach (var name in Columns) _steps[name] = NeverWoke(asleep);
                File.WriteAllText(Path.Combine(dir, "steps.json"), JsonSerializer.Serialize(Chosen(), new JsonSerializerOptions { WriteIndented = true }));
                return Chosen();
            }

            await Step("damage", async () => p.Fsm != null
                ? Skip("the boss has no health object (its health is in FSM variables, the parts to hit are its own): entities/damage cannot hit it")
                : Both(await Hits(p.Host), await Hits(p.Client)));
            await Step("death", async () => {
                var step = Both(await Guarded(() => Death(p.Client, p.Host)), await Guarded(() => Death(p.Host, p.Client)));
                if (!Wipe || _mode != DeathWatch.Downed) return step;
                var wipe = await Guarded(async () => {
                    await ReadyToDie(p.Client, p.Host);
                    return await Watch.Wipe(p.Client, p.Host);
                });
                return Both(step, wipe);
            });
            await Step("takeover", Takeover);
            await Step("killhost", () => Kill("host"));
            await Step("exithost", () => Leave("killhost"));
            bool? flagHost = null, flagClient = null;
            var rewards = new Dictionary<string, (bool?, bool?)>();
            var byTool = false;
            await Step("room", async () => {
                if (_steps["killhost"].Status == NotTested) return Skip("no kill to re-enter after");
                if (p.Flag.Length == 0) return Skip(NoFlag);
                await Load(p.Client, staging, "left1");
                await Load(p.Host, staging, "left1");
                // some bosses are saved only by a later step of the game (a heart's memory, a talk), which the batch does not do
                if (_steps["killhost"].Status == Pass && !await SavedWithin(20)) byTool = await SaveDefeat();
                await Load(p.Host, p.Scene, p.Gate);
                await Load(p.Client, p.Scene, p.Gate);
                await Sleep(8);
                var (h, c) = await LookBoth("re-entered");
                flagHost = await FlagOf(p.Host, p.Flag);
                flagClient = await FlagOf(p.Client, p.Flag);
                foreach (var name in p.Rewards) rewards[name] = (await FlagOf(p.Host, name), await FlagOf(p.Client, name));
                return Room(flagHost, h, c, p.Scene, (await ClosedGates(p.Host)).Concat(await ClosedGates(p.Client)).ToList(), byTool);
            });
            await Step("reward", () => Task.FromResult(_steps["killhost"].Status == NotTested ? Skip("no kill") : p.Flag.Length == 0 ? Skip(NoFlag) : Reward(flagHost, flagClient, rewards, byTool)));
            await Step("killclient", async () => {
                if (!await restore()) throw new CouldNotRun("the boss could not be put back");
                if (!(await StartFight()).fighting) return Skip("the fight did not start a second time");
                await InArena();
                // this second fight must be awake by itself or be woken, like the first
                if (await Still("second fight") != null && (await Wake()).state is { } state) return NeverWoke(state);
                return await Kill("client");
            });
            await Step("exitclient", () => Leave("killclient"));
            return Chosen();
        }

        private async Task<bool> SavedWithin(int seconds) {
            for (var waited = 0;; waited += 4) {
                if (await FlagOf(p.Host, p.Flag) == true || await FlagOf(p.Client, p.Flag) == true) return true;
                if (waited >= seconds) return false;
                await Sleep(4);
            }
        }

        /// <summary>
        /// Saves the defeat in the game's place, on the server and in both multiplayer saves (never the default folder), so that the beaten room can be looked at.
        /// The put-back after the boss (boss-restore, the batch's baseline) undoes it like a defeat of the game's own.
        /// </summary>
        private async Task<bool> SaveDefeat() {
            var users = new List<string>();
            foreach (var inst in new[] { p.Host, p.Client }) {
                var ssmp = (await Ask(inst, "status"))["ssmp"];
                if ((string?) ssmp?["saveFolder"] != "multiplayer" || (string?) ssmp["username"] is not { Length: > 0 } user) {
                    Note($"the defeat is not set by the tool: {inst} is not known to be in a multiplayer save");
                    return false;
                }

                users.Add(user);
            }

            foreach (var user in users) await Ask(p.Admin, "ssmp/command", new JsonObject { ["text"] = $"/worlddata set pd {p.Flag} true {user}" });
            await Sleep(3);
            foreach (var inst in new[] { p.Host, p.Client })
                if (await FlagOf(inst, p.Flag) != true) await Ask(inst, "playerdata/set", new JsonObject { ["values"] = new JsonObject { [p.Flag] = true } });
            var set = await FlagOf(p.Host, p.Flag) == true && await FlagOf(p.Client, p.Flag) == true;
            Note($"the game had not saved the defeat: {p.Flag} set by the tool on both ({(set ? "done" : "did not take")})");
            return set;
        }

        /// <summary>Looks at the boss as its scene host runs it until it moves, at most <see cref="StillSeconds"/>. The state it stands still in, else null.</summary>
        private async Task<string?> Still(string label, int seconds = StillSeconds) {
            var samples = new List<Boss>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true) {
                var (h, c) = await LookBoth($"{label}: still?");
                samples.Add(Real(h, c));
                if (samples.Count > 1 && !Frozen(samples)) return null;
                if (clock.Elapsed.TotalSeconds >= seconds && samples.Count >= 3) return StillState(samples);
                await Sleep(1.5);
            }
        }

        /// <summary>
        /// A sleeping boss: both heroes walk past it from both sides, then the start events its state machines wait for are sent. state: what it still stands still
        /// in (null: awake); forced: events were sent.
        /// </summary>
        private async Task<(string? state, bool forced)> Wake() {
            var (h, c) = await LookBoth("waking");
            var at = Real(h, c).X;
            foreach (var offset in new[] { -8.0, 8.0, 0.0 })
                await Task.WhenAll(new[] { p.Host, p.Client }.Select(inst =>
                    Hx.Call(backend, inst, "hero/goto", new JsonObject { ["x"] = Math.Round(at + offset, 1), ["failIfNotReached"] = false, ["stuckAction"] = "drop" }, 10000)));
            var state = await Still("after walking");
            if (state == null) return (null, false);

            (h, c) = await LookBoth("waking");
            var runner = c.SceneHost && !h.SceneHost ? p.Client : p.Host;
            var match = $"Battle Scene|Boss Scene|{Regex.Escape(p.BossName)}";
            var tried = new HashSet<string>();
            var forced = false;
            for (var round = 0; round < 3 && state != null; round++) {
                var list = await Hx.Call(backend, runner, "fsm/list", new JsonObject { ["match"] = match, ["includeInactive"] = false }, 15000);
                var candidates = Engage.Candidates(Hx.R(list)?["fsms"] as JsonArray ?? [], p.BossName, tried).Take(4).ToList();
                if (candidates.Count == 0) break;
                foreach (var x in candidates) {
                    tried.Add($"{x.Path}|{x.Fsm}|{x.State}|{x.Event}");
                    var sent = await Hx.Call(backend, runner, "fsm/send", new JsonObject { ["path"] = x.Path, ["fsm"] = x.Fsm, ["event"] = x.Event }, 15000);
                    if (!Hx.Ok(sent)) continue;
                    forced = true;
                    Note($"sent '{x.Event}' to {x.Path} [{x.Fsm}]");
                    state = await Still("after the event", 5);
                    if (state == null) break;
                }
            }

            // a short look after an event is not proof that it sleeps
            return (state == null ? null : await Still("after waking"), forced);
        }

        private async Task<Step> Guarded(Func<Task<Step>> run) {
            try {
                return await run();
            } catch (CouldNotRun e) {
                return Skip("could not run: " + e.Message);
            }
        }

        private Task<Step> Hits(string hitter) => Guarded(async () => {
            await EnsureFight();
            var (h0, c0) = await LookBoth($"before {hitter} hits");
            var until = DateTime.UtcNow.AddMilliseconds(DamageWindowMs);
            var openHits = 0;
            (Side h, Side c) after;
            do {
                var entities = (await Ask(hitter, "entities", new JsonObject { ["name"] = p.BossName, ["includeInactive"] = true }))["entities"];
                var target = EntityPick.ByName(entities, p.BossName) ?? EntityPick.Live(entities as JsonArray ?? []) ?? throw new CouldNotRun($"{hitter} lists no boss to hit");
                var (h1, c1) = await LookBoth($"{hitter} aims");
                // the hit counts as a fair one only when the boss could be hurt on the game that runs it
                if ((bool?) target["invincible"] != true && (bool?) target["active"] != false && !(h1.SceneHost ? h1 : c1).Boss.Invincible) openHits++;
                await Ask(hitter, "entities/damage", new JsonObject { ["instanceId"] = target["instanceId"]?.DeepClone(), ["amount"] = Damaging, ["method"] = "hit" });
                await Sleep(3);
                after = await LookBoth($"after {hitter} hits");
            } while (DateTime.UtcNow < until && (after.h.Boss.Hp >= h0.Boss.Hp || after.c.Boss.Hp >= c0.Boss.Hp));

            return Damage(hitter, h0, c0, after.h, after.c, openHits >= 3);
        });

        /// <summary>A running fight the server knows of (it starts with a hit), so that a death in it counts as one in a boss fight.</summary>
        private async Task ReadyToDie(string victim, string other) {
            await EnsureFight();
            await God(other, true);
            var hit = p.Fsm == null && await RealHit(other);
            if (!await Watch.FightRunning(p.Scene, _since))
                throw new CouldNotRun($"the server saw no running boss fight (no boss_fight_started{(hit ? " after a hit" : ", and no hit got through")}), so a death goes to the bench");
        }

        /// <summary>Has one player beat the boss, hit by hit; only that player and the boss are touched. True: it is dead for them.</summary>
        private async Task<bool> Finish(string killer) {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < 120) {
                if (!(await Look(killer)).Boss.Alive) return true;
                if (p.Fsm is { } fsm) {
                    var (h, _) = await LookBoth("finishing");
                    await Ask(h.SceneHost ? p.Host : p.Client, "fsm/send", new JsonObject { ["match"] = fsm.Match, ["fsm"] = fsm.Fsm, ["event"] = fsm.KillEvent });
                } else {
                    var entities = (await Ask(killer, "entities", new JsonObject { ["name"] = p.BossName, ["includeInactive"] = true }))["entities"];
                    if ((EntityPick.ByName(entities, p.BossName) ?? EntityPick.Live(entities as JsonArray ?? [])) is { } target && (bool?) target["invincible"] != true)
                        await Ask(killer, "entities/damage", new JsonObject { ["instanceId"] = target["instanceId"]?.DeepClone(), ["amount"] = 9999, ["method"] = "hit" });
                }

                await Sleep(3);
                await PressTalk(killer);
            }

            return false;
        }

        private async Task<Step> Death(string victim, string other) {
            await EnsureFight();
            await God(other, true);
            if (await Still($"before {victim} dies") is { } before) return Skip($"the boss already stood still before {victim} died (state '{before}')");
            var (h, c) = await LookBoth($"before {victim} dies");
            var hp = (victim == p.Host ? c : h).Boss.Hp;
            if (_mode == DeathWatch.Outside) return Skip("the server's boss death mode is RespawnOutside, which this step does not cover");
            if (_mode == DeathWatch.Downed) {
                await ReadyToDie(victim, other);
                var from = await backend.LatestEventSeq();
                var down = await Watch.Down(victim, other, p.Scene, from, await Die(victim), () => Finish(other), ClosedGates, PressTalk);
                // a player who is still down gets no god mode: the next step's put-back waits for their death
                if (down.Status == Pass) await God(victim, true);
                return down;
            }

            var watching = _mode == DeathWatch.Watching;
            if (watching) {
                // watching needs a fight the server knows of: it runs from a hit on, and ends after some minutes without one
                var hit = p.Fsm == null && await RealHit(other);
                if (!await Watch.FightRunning(p.Scene, _since))
                    return Skip($"the server saw no running boss fight (no boss_fight_started{(hit ? " after a hit" : ", and no hit got through")}), so a death goes to the bench");
                (h, c) = await LookBoth($"fight running, before {victim} dies");
                hp = (victim == p.Host ? c : h).Boss.Hp;
            }

            var since = await backend.LatestEventSeq();
            var died = await Die(victim);
            var bench = "";
            if (died && watching) {
                var (state, why) = await Watch.Starts(victim, since);
                if (state == "watching") {
                    var step = await Watch.Judge(victim, other, p.Scene, since);
                    await God(p.Host, true);
                    await God(p.Client, true);
                    return step;
                }

                // memories and Steel Soul go to the bench as before
                if (why is "non_lethal" or "steel_soul" || p.Scene.StartsWith("Memory_", StringComparison.Ordinal)) bench = $" (bench, not watching: {(why.Length > 0 ? why : "memory")})";
                else {
                    var back = await Hx.Call(backend, victim, "hero/respawn-wait", new JsonObject(), 60000);
                    await God(victim, true);
                    return state == "skipped" ? Skip($"{victim} does not watch: the game says '{why}'")
                        : Bad(Hx.Ok(back) ? $"{victim} goes to the bench instead of watching" : $"{victim} neither watches nor comes back");
                }
            }

            var respawned = false;
            string? stillAway = null, stillAfter = null;
            if (died) {
                var waiting = Hx.Call(backend, victim, "hero/respawn-wait", new JsonObject(), 60000);
                // the boss meanwhile, on the game that stayed
                var away = new List<Boss>();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!waiting.IsCompleted) {
                    away.Add((await Look(other)).Boss);
                    await Task.WhenAny(waiting, Sleep(1.5));
                }

                if (clock.Elapsed.TotalSeconds >= StillSeconds) stillAway = StillState(away);
                var r = await waiting;
                respawned = Hx.Ok(r);
                if (!respawned && (string?) r["error"]?["code"] is "transport" or "unknown_command") throw new CouldNotRun($"hero/respawn-wait on {victim}: {Hx.Err(r)}");
                Note($"{victim} died; respawned: {respawned}{(respawned ? "" : " " + Hx.Err(r))}");
            }

            var after = await Look(victim);
            var stayed = await Look(other);
            IReadOnlyList<string> doors = [];
            var placed = true;
            if (respawned) {
                if (after.Scene != p.Scene) await Load(victim, p.Scene, p.Gate);
                await God(victim, true);
                placed = await Return(victim, victim == p.Host ? h : c, stayed);
                await Sleep(4);
                (h, c) = await LookBoth($"{victim} back");
                (after, stayed) = victim == p.Host ? (h, c) : (c, h);
                doors = await ArenaDiffs(false);
                if (after.Boss.Alive && stayed.Boss.Alive) stillAfter = await Still($"{victim} back");
            }

            var result = FightRules.Death(victim, hp, died, respawned, after, stayed, doors, stillAway, stillAfter, placed);
            result.Note += bench;
            return result;
        }

        /// <summary>Kills a player by damage (god mode off). False: they would not die.</summary>
        private async Task<bool> Die(string victim) {
            await God(victim, false);
            var source = "enemy";
            for (var i = 0; i < 6; i++) {
                await Sleep(1.5);
                var r = await Hx.Call(backend, victim, "hero/damage", new JsonObject { ["amount"] = 999, ["source"] = source }, 15000);
                if (!Hx.Ok(r)) {
                    // no enemy hitbox around right now: the same TakeDamage with the harness as the source
                    if ((string?) r["error"]?["code"] != "not_found") throw new CouldNotRun($"hero/damage on {victim}: {Hx.Err(r)}");
                    source = "harness";
                    continue;
                }

                await Sleep(1);
                var now = await Look(victim);
                if (now.Dead || now.Scene != p.Scene || !now.Playing) return true;
            }

            return false;
        }

        /// <summary>One hit that takes health off the boss on the game that runs it.</summary>
        private async Task<bool> RealHit(string hitter) {
            var (h0, c0) = await LookBoth($"before {hitter}'s hit");
            for (var i = 0; i < 5; i++) {
                var entities = (await Ask(hitter, "entities", new JsonObject { ["name"] = p.BossName, ["includeInactive"] = true }))["entities"];
                var target = EntityPick.ByName(entities, p.BossName) ?? EntityPick.Live(entities as JsonArray ?? []);
                if (target == null) return false;
                await Ask(hitter, "entities/damage", new JsonObject { ["instanceId"] = target["instanceId"]?.DeepClone(), ["amount"] = Damaging, ["method"] = "hit" });
                await Sleep(2);
                var (h, c) = await LookBoth($"after {hitter}'s hit");
                if (Real(h, c).Hp < Real(h0, c0).Hp) return true;
            }

            return false;
        }

        private async Task<double?> Traffic(string inst) => Hx.Num((await Ask(inst, "perf"))["net"]?["entityOut"]);

        private async Task<Step> Takeover() {
            await EnsureFight();
            await God(p.Host, true);
            await God(p.Client, true);
            if (await Still("before the host leaves") is { } standing) return Skip($"the boss stood still before the host left (state '{standing}')");
            var (h, c) = await LookBoth("before the host change");
            if (h.SceneHost == c.SceneHost) return h.SceneHost ? Bad("both games run the boss") : Bad("neither game runs the boss");
            var (leaver, stayer) = h.SceneHost ? (p.Host, p.Client) : (p.Client, p.Host);
            var hp = (h.SceneHost ? h : c).Boss.Hp;
            var trafficBefore = await Traffic(leaver);
            await Load(leaver, staging, "left1");
            var became = false;
            for (var i = 0; i < 15 && !became; i++) {
                await Sleep(1);
                became = (await Look(stayer)).SceneHost;
            }

            var alone = new List<Side>();
            for (var i = 0; became && i < 12; i++) {
                alone.Add(await Look(stayer));
                Note($"{stayer} alone: hp {alone[^1].Boss.Hp}, {alone[^1].Boss.State} at {Hx.F(alone[^1].Boss.X)},{Hx.F(alone[^1].Boss.Y)}");
                await Sleep(2);
            }

            var trafficAfter = became ? await Traffic(stayer) : null;
            await Load(leaver, p.Scene, p.Gate);
            await God(leaver, true);
            var placed = await Return(leaver, leaver == p.Host ? h : c, await Look(stayer));
            await Sleep(6);
            (h, c) = await LookBoth($"{leaver} back");
            var (back, stayed) = leaver == p.Host ? (h, c) : (c, h);
            Note($"entity packets out: {trafficBefore} ({leaver} before), {trafficAfter} ({stayer} after)");
            return FightRules.Takeover(hp, became, alone, back, stayed, trafficBefore, trafficAfter, placed);
        }

        /// <summary>After a kill both players must get out of the room by a normal exit; whoever cannot is screenshotted and then freed by a scene load.</summary>
        private async Task<Step> Leave(string kill) {
            if (_steps[kill].Status == NotTested) return Skip("no kill to leave after");
            var both = await Task.WhenAll(LeaveOne(p.Client), LeaveOne(p.Host));
            var step = Exit(both[1], both[0], FightRules.EndsInPrompt.Contains(p.Id));
            foreach (var l in both.Where(l => !l.Out)) {
                var shot = await Hx.Call(backend, l.Name, "screenshot", new JsonObject { ["maxWidth"] = 960 }, 20000);
                if (Hx.Ok(shot) && (string?) Hx.R(shot)?["data"] is { Length: > 0 } data) {
                    var path = Path.Combine(dir, $"stuck-{kill}-{l.Name}.jpg");
                    File.WriteAllBytes(path, Convert.FromBase64String(data));
                    Note($"screenshot: {path}");
                }

                await Load(l.Name, staging, "left1");
            }

            return step;
        }

        private async Task<Leaver> LeaveOne(string inst) {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int Left() => (int) Math.Max(0, LeaveSeconds * 1000 - clock.ElapsedMilliseconds);
            async Task<Side> Now() => await Look(inst);
            var me = await Now();
            if (me.Scene != p.Scene) return new Leaver(inst, true, "was taken out by the ending", false, me.X, me.Y, me.Controllable, [], false);
            while (!me.Controllable && me.Scene == p.Scene && Left() > 30000) {
                await Sleep(3);
                me = await Now();
            }

            await ReadGates(inst, p.Scene);
            var gates = (_gates.GetValueOrDefault(p.Scene) ?? []).Where(g => !g.Inactive).ToList();
            var exits = gates.Where(g => g.Side || g.Door || g.Name.StartsWith("bot", StringComparison.Ordinal))
                .OrderBy(g => g.Side ? 0 : g.Door ? 1 : 2).ThenBy(g => Math.Abs(g.X - me.X)).ToList();
            var placed = false;
            string? misplaced = null;
            var closed = await ClosedAt(inst);
            foreach (var exit in exits) {
                if (me.Scene != p.Scene || Left() < 3000) break;
                me = await Walk(inst, exit, Math.Min(20000, Left()));
                if (me.Scene != p.Scene) return new Leaver(inst, true, $"walked out through {exit.Name}", placed, me.X, me.Y, me.Controllable, [], false);
                // the walker is no climber: put the hero next to the exit, unless a closed gate lies between
                if (!exit.Side || Left() < 5000 || !me.Controllable || closed.Any(g => g.x > Math.Min(me.X, exit.X) && g.x < Math.Max(me.X, exit.X))) continue;
                var x = exit.X + (exit.Name.StartsWith("left", StringComparison.Ordinal) ? 5 : -5);
                await Hx.Call(backend, inst, "hero/set", new JsonObject { ["x"] = x, ["y"] = exit.Y, ["snapToFloor"] = true, ["fallbackToY"] = true }, 15000);
                await Sleep(1);
                me = await Look(inst);
                if (me.Scene == p.Scene && !FightRules.NextTo(me.X, me.Y, x, exit.Y)) {
                    Note($"{inst}: not next to {exit.Name} after placing: at {Hx.F(me.X)},{Hx.F(me.Y)}, wanted {Hx.F(x)},{Hx.F(exit.Y)}");
                    misplaced = exit.Name;
                    continue;
                }

                Note($"{inst}: placed next to {exit.Name} at x {Hx.F(x)}");
                placed = true;
                me = await Walk(inst, exit, Math.Min(15000, Left()));
                if (me.Scene != p.Scene) return new Leaver(inst, true, $"walked out through {exit.Name} (placed next to it first)", true, me.X, me.Y, me.Controllable, [], false);
            }

            // no exit to walk to: the ending itself has to take the player out
            while (exits.Count == 0 && me.Scene == p.Scene && Left() > 0) {
                await Sleep(4);
                me = await Now();
            }

            if (me.Scene != p.Scene) return new Leaver(inst, true, "was taken out by the ending", placed, me.X, me.Y, me.Controllable, [], false);
            closed = await ClosedAt(inst);
            var onlyUp = exits.Count == 0 && gates.Any(g => g.Vertical);
            return new Leaver(inst, false, "", placed, me.X, me.Y, me.Controllable, closed.Select(g => g.path).ToList(), onlyUp, misplaced);
        }

        private async Task<Side> Walk(string inst, SceneGates.Gate exit, int timeoutMs) {
            var r = await Hx.Call(backend, inst, "hero/goto", new JsonObject { ["gate"] = exit.Name, ["fallback"] = false }, Math.Max(3000, timeoutMs));
            Note($"{inst}: walk to {exit.Name}: {(Hx.Ok(r) ? "done" : Hx.Trunc(Hx.Err(r), 120))}");
            // the next scene may still be loading
            await Sleep(2);
            return await Look(inst);
        }

        private async Task<List<(string path, double x)>> ClosedAt(string inst) {
            var state = await Ask(inst, "arena/state", new JsonObject { ["name"] = p.BossName });
            return (state["battleScenes"] as JsonArray ?? []).SelectMany(b => b?["gates"] as JsonArray ?? []).Concat(state["gates"] as JsonArray ?? [])
                .Where(g => (bool?) g?["closed"] == true).Select(g => ((string?) g!["path"] ?? "?", Hx.Num(g["x"]) ?? 0)).DistinctBy(g => g.Item1).ToList();
        }

        private async Task<Step> Kill(string who) {
            await EnsureFight();
            var killer = who == "host" ? p.Host : p.Client;
            await God(p.Host, true);
            await God(p.Client, true);
            await LookBoth($"before the kill by {killer}");
            var shut = (await ClosedGates(p.Host)).Concat(await ClosedGates(p.Client)).ToHashSet();
            var failure = "";
            if (p.Fsm is { } fsm) {
                // no health object to hit: the boss's own FSM is told that it has lost, which only the scene host's game acts on
                var (host, _) = await LookBoth("before the kill event");
                if ((who == "host") != host.SceneHost) return Skip($"the boss has no health object: only the scene host's game can finish it (by the FSM event {fsm.KillEvent}), {killer} is not it");
                var sent = await Ask(killer, "fsm/send", new JsonObject { ["match"] = fsm.Match, ["fsm"] = fsm.Fsm, ["event"] = fsm.KillEvent });
                Note($"kill by the FSM event {fsm.KillEvent} on {killer}: {Hx.Trunc(sent.ToJsonString(), 200)}");
            } else {
                var (vars, timeout) = p.Kill(who);
                var (result, log) = await Flow("boss-defeat-shared", vars, timeout);
                // the flow's own arena step moves heroes too
                _displaced.UnionWith(FightRules.MovedInHeight(log));
                failure = log.Split('\n').FirstOrDefault(l => l.Contains("FAIL", StringComparison.Ordinal))?.Trim() ?? "";
                Note($"boss-defeat-shared ({who}): {result} {failure}");
            }
            // death animations and the end of the fight take a while
            Side h, c;
            var until = DateTime.UtcNow.AddSeconds(40);
            var talks = 0;
            do {
                await Sleep(4);
                (h, c) = await LookBoth("after the kill");
                // a story box after the win holds its player until the lines are pressed through
                var pressed = false;
                foreach (var side in new[] { h, c })
                    if (!side.Controllable && !side.Dead) pressed |= await PressTalk(side.Name);
                if (pressed && talks++ < 4) until = DateTime.UtcNow.AddSeconds(20);
            } while (DateTime.UtcNow < until && !(h.Controllable && c.Controllable && !h.Boss.Alive && !c.Boss.Alive));

            var still = await FightRules.StillShut(async () => (await ClosedGates(p.Host)).Concat(await ClosedGates(p.Client)).ToList(), shut, seconds => Sleep(seconds));
            if (still.Count > 0) Note($"doors still shut: {string.Join(", ", still)}");
            var spot = FightRules.Real(h, c);
            var unseen = spot.Present ? await OffScreen(spot.X, spot.Y) : new();
            var diffs = FightRules.MarkOffScreen(await ArenaDiffs(true), unseen);
            var step = FightRules.Kill(killer, h, c, still, diffs, await FlagOf(p.Host, p.Flag), await FlagOf(p.Client, p.Flag),
                failure.Length > 0 ? ": " + Hx.Trunc(failure, 80) : "", FightRules.EndsInPrompt.Contains(p.Id));
            foreach (var line in _info) Note("for information: " + line);
            if (_info.Count > 0) step.Note += "; for information: " + string.Join("; ", FightRules.MarkOffScreen(_info, unseen));
            return step;
        }
    }

    /// <summary>The boss as one game shows it: its live copy, and how many living live ones carry its name.</summary>
    internal static Boss ReadBoss(JsonNode? entities, string name, IReadOnlySet<string> endStates) {
        var all = (entities as JsonArray ?? []).OfType<JsonObject>().ToList();
        var e = EntityPick.ByName(entities, name) ?? EntityPick.Live(all);
        if (e == null) return Boss.None;
        bool Living(JsonObject x) => (bool?) x["active"] != false && (bool?) x["isDead"] != true && (Hx.Num(x["hp"]) ?? 0) > 0 && !endStates.Contains((string?) x["controlState"] ?? "");
        var copies = all.Count(x => (bool?) x["live"] != false && EntityLive.SameName((string?) x["name"], name) && Living(x));
        return new Boss(true, Living(e), (int) (Hx.Num(e["hp"]) ?? 0), (int) (Hx.Num(e["initHp"]) ?? 0), Hx.Num(e["position"]?["x"]) ?? 0, Hx.Num(e["position"]?["y"]) ?? 0,
            (string?) e["controlState"] ?? "", e["ssmpId"]?.ToString(), copies, (bool?) e["invincible"] == true);
    }
}
