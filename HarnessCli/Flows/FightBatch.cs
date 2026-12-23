using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
                                 "[--admin INSTANCE] [--staging Bay_01] [--var k=v (for boss-start)]... [--ledger --by A|B|C|D|main [--kit N]]";
    private const int Damaging = 5, DamageWindowMs = 30000;

    internal static readonly string[] Columns = ["start", "fight", "damage", "death", "takeover", "killhost", "killclient", "room", "reward"];

    internal sealed class Row : IBatchRow {
        public string Boss { get; set; } = "";
        public string Result { get; set; } = "";
        public double Minutes { get; set; }
        public bool Restored { get; set; } = true;
        public Dictionary<string, Step> Steps { get; set; } = new();
    }

    /// <summary>The game did not answer or refused: says nothing about the mod.</summary>
    internal sealed class CouldNotRun(string message) : Exception(message);

    public static async Task<int> Command(Args a) {
        var host = a.Option("host") ?? throw new UsageException(Usage);
        var client = a.Option("client") ?? throw new UsageException(Usage);
        var list = a.Option("bosses") ?? throw new UsageException(Usage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        var extra = new Dictionary<string, string>();
        foreach (var kv in a.Options("var")) {
            var i = kv.IndexOf('=');
            if (i <= 0) throw new UsageException("--var expects key=value");
            extra[kv[..i]] = kv[(i + 1)..];
        }

        var bosses = LateBatch.Select(RoomDiff.AllBosses(), list, SlowScenes.Load().Keys.ToHashSet(StringComparer.Ordinal));
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"fight-batch-{DateTime.Now:yyyyMMdd-HHmmss}");
        var staging = a.Option("staging") ?? "Bay_01";
        var admin = a.Option("admin") ?? host;
        var ledger = BossLedger.From(a);
        Environment.SetEnvironmentVariable("HARNESS_NO_RECIPES", "1");
        await using var transport = new TransportWatch(await Program.BackendFor(a));

        Task<bool> Restore(JsonObject boss) => LateBatch.PutBack(transport, host, client, new BossPlan(boss, host, client, admin, extra).Start, staging, Console.Out);

        async Task RunOne(JsonObject boss, Row row) {
            var plan = new BossPlan(boss, host, client, admin, extra);
            row.Steps = await transport.Once(() => new Fight(transport, plan, Path.Combine(dir, plan.Id), staging, () => Restore(boss)).Run(),
                steps => steps.Values.All(s => s.Status != NotTested), () => Restore(boss));
            row.Result = ResultOf(row.Steps);
        }

        var rows = await Batch<Row>.Run(bosses, dir, "summary.json", a.Flag("retry-failed"), RunOne,
            boss => transport.Once(() => Restore(boss), ok => ok, () => Task.FromResult(true)), r => "# Fights, all bosses\n\n" + Table(r),
            ledger == null ? null : row => ledger.Write(row.Boss, LedgerEntries(row, Path.Combine(dir, row.Boss))));
        Console.WriteLine();
        Console.Write(Table(rows));
        Console.WriteLine($"fight-batch: {Path.Combine(dir, "summary.md")}");
        return rows.All(r => r.Restored) && rows.Count(r => r.Result != "") == bosses.Count ? 0 : 2;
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
    internal static List<BossLedger.Entry> LedgerEntries(Row row, string dir) => Columns
        .Where(c => row.Steps.TryGetValue(c, out var s) && s.Status != NotTested)
        .Select(c => {
            var s = row.Steps[c];
            return new BossLedger.Entry(c, s.Status == Fail ? "broken" : s.Partial ? "partly" : "ok", char.ToUpperInvariant(s.Note.FirstOrDefault(' ')) + s.Note[Math.Min(1, s.Note.Length)..],
                Path.Combine(dir, "steps.json"), s.Status == Pass && s.Partial);
        }).ToList();

    /// <summary>The vars of the flows for one boss: those of `gen-plan boss-matrix`.</summary>
    internal sealed class BossPlan {
        public string Id { get; }
        public string Host { get; }
        public string Client { get; }
        public string Scene { get; }
        public string Gate { get; }
        public string BossName { get; }
        public string Flag { get; }
        public List<string> Rewards { get; }
        public HashSet<string> EndStates { get; } = new(StringComparer.Ordinal);
        public bool Forced { get; }
        public Dictionary<string, string> Start { get; }
        private readonly Dictionary<string, (Dictionary<string, string> vars, int timeoutMs)> _kill = new();

        public BossPlan(JsonObject b, string host, string client, string admin, Dictionary<string, string> extra) {
            (Id, Host, Client) = (b["id"]!.ToString(), host, client);
            Scene = b["scene"]!.ToString();
            Gate = b["gate"]?.ToString() ?? "left1";
            BossName = b["bossEntityName"]!.ToString();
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

        private void Note(string line) {
            _seen.Add($"{DateTime.Now:HH:mm:ss} {line}");
            Console.WriteLine($"  {line}");
        }

        private async Task<JsonNode> Ask(string inst, string command, JsonObject? args = null, int timeoutMs = 20000) {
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
                ReadBoss(entities, p.BossName, p.EndStates));
            return side;
        }

        private async Task<(Side host, Side client)> LookBoth(string label) {
            var sides = await Task.WhenAll(Look(p.Host), Look(p.Client));
            _seen.Add($"{DateTime.Now:HH:mm:ss} {label}: {JsonSerializer.Serialize(sides)}");
            return (sides[0], sides[1]);
        }

        private static Task Sleep(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds), FlowContext.Ct);

        private Task God(string inst, bool on) => Ask(inst, "hero/godmode", new JsonObject { ["on"] = on });

        private async Task Load(string inst, string scene, string gate) {
            await Ask(inst, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = gate, ["noRecipes"] = true }, 90000);
            if (await Hx.EnsureHeroReady(backend, inst, scene, gate, 90000) is { } error) throw new CouldNotRun($"{inst} did not arrive in {scene}: {error}");
        }

        private async Task Join(string mover, Side to) =>
            await Ask(mover, "hero/set", new JsonObject { ["x"] = to.X, ["y"] = to.Y, ["snapToFloor"] = true, ["fallbackToY"] = true });

        private async Task<List<string>> ClosedGates(string inst) {
            var state = await Ask(inst, "arena/state", new JsonObject { ["name"] = p.BossName });
            return (state["battleScenes"] as JsonArray ?? []).SelectMany(b => b?["gates"] as JsonArray ?? []).Concat(state["gates"] as JsonArray ?? [])
                .Where(g => (bool?) g?["closed"] == true).Select(g => (string?) g!["path"] ?? "?").ToList();
        }

        private async Task<bool?> FlagOf(string inst, string flag) =>
            flag.Length == 0 ? null : (await Ask(inst, "playerdata/get", new JsonObject { ["names"] = new JsonArray(flag) }))["values"]?[flag] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

        private async Task<IReadOnlyList<string>> ArenaDiffs(bool afterEnd) {
            var r = await ArenaSync.Run(backend, p.Host, p.Client, p.BossName, afterEnd, 2000, 3000, FlowContext.Ct);
            return (r["warnings"] as JsonArray ?? []).Select(w => w!.ToString()).ToList();
        }

        private async Task Step(string name, Func<Task<Step>> run) {
            Console.WriteLine($"--- {p.Id}: {name}");
            var from = _seen.Count;
            Step step;
            try {
                step = await run();
            } catch (CouldNotRun e) {
                step = Skip("could not run: " + e.Message);
            } catch (Exception e) when (e is not (SaveAlertException or OperationCanceledException)) {
                step = Skip("could not run: " + e.Message);
            }

            step.Evidence = _seen.Skip(from).ToList();
            _steps[name] = step;
            Console.WriteLine($"{step.Status} {name}: {step.Note}");
            File.WriteAllText(Path.Combine(dir, "steps.json"), JsonSerializer.Serialize(_steps, new JsonSerializerOptions { WriteIndented = true }));
        }

        private async Task<(string result, string log)> Flow(string name, Dictionary<string, string> vars, int timeoutMs) {
            var text = new StringWriter();
            await using var file = new StreamWriter(Path.Combine(dir, "flows.log"), true);
            var result = await Program.RunFlowAny(backend, name, new Dictionary<string, string>(vars), new JsonObject { ["game"] = p.Host }, new Tee(new Tee(Console.Out, file), text), timeoutMs);
            return (result, text.ToString());
        }

        /// <summary>boss-start, while both games are watched for a boss title (it shows for a few seconds only).</summary>
        private async Task<(bool fighting, bool titleHost, bool titleClient)> StartFight() {
            await Load(p.Client, staging, "left1");
            await Load(p.Host, staging, "left1");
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
                (result, log) = await Flow("boss-start", new Dictionary<string, string>(p.Start) { ["otherInstance"] = p.Client }, 420000);
            } finally {
                stop.Cancel();
                await watching;
            }

            _engageForced = log.Contains("ENGAGED via fsm event", StringComparison.Ordinal);
            Note($"boss-start: {result}");
            return (result == "passed", seen.Contains(p.Host), seen.Contains(p.Client));
        }

        /// <summary>Both players in the arena with the boss alive; else the boss is put back and started again.</summary>
        private async Task EnsureFight() {
            var (h, c) = await LookBoth("before the step");
            if (h.Scene == p.Scene && c.Scene == p.Scene && h.Boss.Alive && c.Boss.Alive && !h.Dead && !c.Dead) return;
            Note("the fight is not running any more: putting the boss back and starting again");
            if (!await restore()) throw new CouldNotRun("the boss could not be put back");
            if (!(await StartFight()).fighting) throw new CouldNotRun("the fight did not start again");
            (h, c) = await LookBoth("after starting again");
            if (!h.Boss.Alive || !c.Boss.Alive) throw new CouldNotRun("no living boss on both after starting again");
        }

        public async Task<Dictionary<string, Step>> Run() {
            Directory.CreateDirectory(dir);
            await Step("start", async () => {
                var (fighting, titleHost, titleClient) = await StartFight();
                var (h, c) = await LookBoth("after the start");
                return Start(h, c, p.Scene, fighting, p.Forced || _engageForced, titleHost, titleClient);
            });
            // without a running fight nothing else can be seen
            if (_steps["start"].Status == NotTested) {
                foreach (var name in Columns.Skip(1)) _steps[name] = Skip(_steps["start"].Note);
                File.WriteAllText(Path.Combine(dir, "steps.json"), JsonSerializer.Serialize(_steps, new JsonSerializerOptions { WriteIndented = true }));
                return _steps;
            }

            await Step("fight", async () => {
                await EnsureFight();
                await God(p.Host, true);
                await God(p.Client, true);
                var samples = new List<(Side, Side)>();
                for (var i = 0; i < 10; i++) {
                    samples.Add(await LookBoth($"watch {i}"));
                    await Sleep(2);
                }

                return Fight(samples);
            });
            await Step("damage", async () => Both(await Hits(p.Host), await Hits(p.Client)));
            await Step("death", async () => Both(await Guarded(() => Death(p.Client, p.Host)), await Guarded(() => Death(p.Host, p.Client))));
            await Step("takeover", Takeover);
            await Step("killhost", () => Kill("host"));
            bool? flagHost = null, flagClient = null;
            var rewards = new Dictionary<string, (bool?, bool?)>();
            await Step("room", async () => {
                if (_steps["killhost"].Status == NotTested) return Skip("no kill to re-enter after");
                await Load(p.Client, staging, "left1");
                await Load(p.Host, staging, "left1");
                await Load(p.Host, p.Scene, p.Gate);
                await Load(p.Client, p.Scene, p.Gate);
                await Sleep(8);
                var (h, c) = await LookBoth("re-entered");
                flagHost = await FlagOf(p.Host, p.Flag);
                flagClient = await FlagOf(p.Client, p.Flag);
                foreach (var name in p.Rewards) rewards[name] = (await FlagOf(p.Host, name), await FlagOf(p.Client, name));
                return Room(flagHost, h, c, p.Scene, (await ClosedGates(p.Host)).Concat(await ClosedGates(p.Client)).ToList());
            });
            await Step("reward", () => Task.FromResult(_steps["killhost"].Status == NotTested ? Skip("no kill") : Reward(flagHost, flagClient, rewards)));
            await Step("killclient", async () => {
                if (!await restore()) throw new CouldNotRun("the boss could not be put back");
                if (!(await StartFight()).fighting) return Skip("the fight did not start a second time");
                return await Kill("client");
            });
            return _steps;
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

        private async Task<Step> Death(string victim, string other) {
            await EnsureFight();
            await God(other, true);
            var (h, c) = await LookBoth($"before {victim} dies");
            var hp = (victim == p.Host ? c : h).Boss.Hp;
            await God(victim, false);
            var died = false;
            var source = "enemy";
            for (var i = 0; i < 6 && !died; i++) {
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
                died = now.Dead || now.Scene != p.Scene || !now.Playing;
            }

            var respawned = false;
            if (died) {
                var r = await Hx.Call(backend, victim, "hero/respawn-wait", new JsonObject(), 60000);
                respawned = Hx.Ok(r);
                if (!respawned && (string?) r["error"]?["code"] is "transport" or "unknown_command") throw new CouldNotRun($"hero/respawn-wait on {victim}: {Hx.Err(r)}");
                Note($"{victim} died; respawned: {respawned}{(respawned ? "" : " " + Hx.Err(r))}");
            }

            var after = await Look(victim);
            var stayed = await Look(other);
            IReadOnlyList<string> doors = [];
            if (respawned) {
                if (after.Scene != p.Scene) await Load(victim, p.Scene, p.Gate);
                await God(victim, true);
                await Join(victim, stayed);
                await Sleep(4);
                (h, c) = await LookBoth($"{victim} back");
                (after, stayed) = victim == p.Host ? (h, c) : (c, h);
                doors = await ArenaDiffs(false);
            }

            return FightRules.Death(victim, hp, died, respawned, after, stayed, doors);
        }

        private async Task<double?> Traffic(string inst) => Hx.Num((await Ask(inst, "perf"))["net"]?["entityOut"]);

        private async Task<Step> Takeover() {
            await EnsureFight();
            await God(p.Host, true);
            await God(p.Client, true);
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
            await Join(leaver, await Look(stayer));
            await Sleep(6);
            (h, c) = await LookBoth($"{leaver} back");
            var (back, stayed) = leaver == p.Host ? (h, c) : (c, h);
            Note($"entity packets out: {trafficBefore} ({leaver} before), {trafficAfter} ({stayer} after)");
            return FightRules.Takeover(hp, became, alone, back, stayed, trafficBefore, trafficAfter);
        }

        private async Task<Step> Kill(string who) {
            await EnsureFight();
            var killer = who == "host" ? p.Host : p.Client;
            await God(p.Host, true);
            await God(p.Client, true);
            await LookBoth($"before the kill by {killer}");
            var shut = (await ClosedGates(p.Host)).Concat(await ClosedGates(p.Client)).ToHashSet();
            var (vars, timeout) = p.Kill(who);
            var (result, log) = await Flow("boss-defeat-shared", vars, timeout);
            var failure = log.Split('\n').FirstOrDefault(l => l.Contains("FAIL", StringComparison.Ordinal))?.Trim() ?? "";
            Note($"boss-defeat-shared ({who}): {result} {failure}");
            // death animations and the end of the fight take a while
            Side h, c;
            var until = DateTime.UtcNow.AddSeconds(40);
            do {
                await Sleep(4);
                (h, c) = await LookBoth("after the kill");
            } while (DateTime.UtcNow < until && !(h.Controllable && c.Controllable && !h.Boss.Alive && !c.Boss.Alive));

            var still = (await ClosedGates(p.Host)).Concat(await ClosedGates(p.Client)).Where(shut.Contains).Distinct().ToList();
            return FightRules.Kill(killer, h, c, still, await ArenaDiffs(true), await FlagOf(p.Host, p.Flag), await FlagOf(p.Client, p.Flag),
                failure.Length > 0 ? ": " + Hx.Trunc(failure, 80) : "");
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
