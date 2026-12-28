using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Daemon;
using HarnessCli.Scenario;

namespace HarnessCli;

public static class Program {
    public const string Version = "0.1.0";
    public const string DefaultListen = "127.0.0.1:27960";

    private const string Usage = """
        harness — SSMP test harness daemon and client

        Usage:
          harness serve [--listen 127.0.0.1:27960] [--token T]
              Run the daemon. Game plugins connect to /agent/ (normally via nginx); agents use /api/ locally.
          harness run <scenario.json>... [--report FILE] [--instance role=name]... [--var key=value]...
                      [--daemon URL] [--no-daemon] [--verbose] [--no-screenshots]
              Run scenarios. Uses the daemon if one is running, otherwise hosts the hub in-process.
              Exit code 0 = all passed, 1 = a scenario failed, 2 = usage/infrastructure error.
          harness call <instance> <command> [json-args] [--timeout MS] [--out FILE] [--daemon URL]
              Send one command to a game instance and print the JSON response (--out writes screenshot data).
          harness flow <name> [--instance NAME | --instance role=NAME]... [--var key=value]... [--report FILE]
                      [--verbose] [--no-screenshots] [--daemon URL]
              Run a reusable flow from flows/ (e.g. to-main-menu, open-multiplayer, host, join, walk-test, reset,
              quit) on one instance (default: the only connected one). Prints one result line; exit codes as for run.
          harness flows [NAME | validate FILE|NAME...]
              List the available flows and their parameters (the override dir ~/.local/share/ssmp-harness/flows wins over the
              shipped flows; no rebuild needed), show one, or statically validate flow files.
          harness recipes list|show NAME|validate [FILE...]|run NAME [--instance I] [--scene S]|export [--to REPO] [--all]
              Recipes = command sequences (reflect/fsm/wait...) that run automatically after a scene/load of a matching scene or boss;
              see README "Driver guide". Stored in ~/.local/share/ssmp-harness/recipes (HARNESS_OVERRIDE_DIR).
          harness status [instance] [--daemon URL]
              One line per instance: game state, scene, hero position/health, SSMP state, save folder.
          harness instances [--daemon URL]
          harness events [--source NAME] [--since SEQ] [--kind KIND] [--limit N] [--follow] [--all-processes] [--json]
              In daemon receive order, "#seq source/processId kind name {...}". For a connected instance only its
              current process (--all-processes: also earlier processes that used the name); --json: raw lines.
          harness ssmp-server start|stop|status|input [LINE] [--path DLL] [--port 26960] [--daemon URL]
          harness validate <scenario-or-flow.json>... [--expand]
              Check files statically; --expand prints them with includes/flows expanded.
          harness map [instance] [--json] [--rle] [--cell 1] [--width 40] [--height 20] [--radius 30] [--daemon URL]
              ASCII grid of the scene around the hero (default) or the compact JSON map (--json); --rle writes
              runs as X{n}. The estimated text-token cost goes to stderr.
          harness session <plan.json> [--tier quick|normal|full] [--no-ledger] [--resume] [--retry-failed] [--state FILE] [--out DIR] [--var k=v]... [--only ID,ID] [--dry-run]
              Run a validation session plan: ordered flow/command steps, resumable state file, per-step timeouts,
              auto-recovery (/unstick, to-main-menu, mark instance dead), save-integrity checkpoints, one-line-per-step
              console output and a final .md/.json report. Exit 0 all passed, 1 failures, 3 default saves changed.
          harness ledger show [unit|kind|glob] | stale [kind] | reset <unit|glob>|--all   [--ssmp-repo DIR]
          harness ledger fix-provenance --session-since UTC --session-until UTC --from COMMIT --to COMMIT [--dry-run]   (rewrites the stored SSMP commit of results in the window; backup + atomic write)
              Results ledger (~/.local/state/ssmp-harness/ledger.json): what passed/failed, at which commits, and what is stale.
          harness gen-plan <entity-matrix|boss-matrix|world-matrix|bringup> [--tier quick|normal|full] [options]
              Generate session plans (see README "Comprehensive validation"); common: --pairs A:B,C:D --out FILE.
          harness scenes-gen [instance] [--out DIR] [--census census.json]
              Regenerate all-scenes.txt from the game's real loadable (Addressables) scenes and write
              census-todo.txt (loadable scenes the census lacks) to the generated dir (HARNESS_SCENES_DIR or
              ~/.local/share/ssmp-harness/scenes), which scene-file lookups prefer over the shipped scenes/. Needs a running game.
              Census-reading tools (--census, default: the newest census*/census.json or census-latest.txt).
          harness coverage [--census census.json] [--ledger FILE] [--summary] [--all] [--json FILE] [--ssmp COMMIT] [--include-slow]
              Coverage table: every census entity type in one bucket (planned | boss-matrix | activation-needed | not-synced | unknown) with its last
              ledger result (pass/fail/skip/never-run) and SSMP version, plus bosses (by id), world flags (by class) and the "SSMP: not registered" enemies.
          harness summoner-table [--census census.json] [--format csv|md] [--out FILE]
              Print/export the census "summoners": entity type -> spawned prefabs/types and mechanism.
          harness label <inst|all|a,b> [--title T] [--desc D] [--phase P] [--progress 3/10] [--eta 12m] [--role R]
                        [--toast T [--toast-seconds N]] [--clear | --unset title,phase,...] [--hide|--show]
              Set the in-game status overlay (ui/label) of instances; sessions/flows/census fill it automatically.
          harness companion <instance> start|stop|status [--player NAME] [--aggressiveness 0..1|low|medium|high] [--no-teleport] [--invulnerable] [--no-wander] [--wander-radius N] [--leash N]
              AI companion on one instance (see README "AI companion"): follows another player, wanders when they idle, fights with real inputs.
          harness watch-sync --host INSTANCE --client INSTANCE [--poll-sec 5] [--flag-poll-sec 30] [--for 2h] [--max-duty 1] [--out DIR] [--no-world] [--no-events] [--with-dead] [--quiet] [--verbose]
              Live sync watch while people play (read-only): compares both games' enemies, deaths, hp, positions, world flags, effect/shake/title/reward
              events, errors, frame rate and hang signs; prints only differences that last; writes watch.jsonl, summary.md and summary.json under
              <reports>/watch-<time>/. Runs until Ctrl+C (or --for). See README "Watching a live session".
          harness visual-check --host INSTANCE --client INSTANCE [--for 60s] [--hz 2] [--out DIR] [--record-only] [--no-image] [--duration 1.5] [--baseline DIR] [--accepted FILE] [--importance] [--no-timing] [--no-log] [--client2 INSTANCE]
          harness visual-check --replay DIR [--out DIR] [--duration 1.5] [--baseline DIR] [--accepted FILE] [--importance] [--no-timing] [--no-log]
              Compare what two games draw (object list, and images when the cameras agree); only lasting differences; writes summary.md/json and picture
              pairs. Informational: the exit code does not depend on findings. See README "Visual sync check".
          harness sound-check --host INSTANCE --client INSTANCE --seconds N [--mark LABEL] [--rtt MS] [--out DIR]   |   --replay DIR
              Log what both games play and report what one played audibly and the other did not. Exit 0 ok, 1 differs, 2 cannot
              judge. fight-batch --sound does the same around fight, killhost and killclient. See README "Sound check".
          harness flag-map --instance X[,Y] [--scenes all|NAME,PREFIX*] [--out DIR] [--slot N] [--fields a,b] [--stay] | --analyse --out DIR
              Which rooms name which PlayerData field: loads every room (save writes blocked), runs scene/flag-refs, resumable; writes
              flag-map.md/.json, unused.md, answers.md. About 8.5 s a room (~90 min for all on one game). See README "Flag map".
          harness watch-mark "text"
              While a watch-sync runs: note "something looked wrong now"; the state of both games around that moment is saved under <run>/marks/.
          harness clip INSTANCE [INSTANCE2] [--for 10s] --out FILE.gif [--until-event NAME [--pre 3s] [--timeout 120s]]
                  [--hz 15] [--width 480] [--max-mb 8] [--frames DIR] [--flip]
                  |   --from-frames DIR [--cut A..B] [--flip] --out FILE.gif
          GIF of what is really on screen (fades and UI included). With --until-event: --pre before the event and --for
          (default 5s) after it. Two instances: side by side. --flip turns the pictures (not the captions) upside
              down. Only reads the games. See README "Screen clips".
          harness saves status | ack --reason "..." | backups [instance]
              A changed single-player save raises a save alert: flows, sessions and every save-touching command are refused
              (exit code 7) until `ack` takes the current files as the new baseline. `backups` lists the copies (read-only).
          harness room-diff --host INSTANCE --client INSTANCE [--baseline DIR] [--out DIR] | --replay DIR
              Compare the complete state of the room in two games: what a player who entered late is missing.
          harness late-entry --host INSTANCE --client INSTANCE --boss NAME [--after 15] [--admin INSTANCE] [--var k=v]...
              Boss fight with both from the start (baseline), then with the client entering late, room-diff in both.
          harness late-batch --host INSTANCE --client INSTANCE --bosses all|ID,... [--out DIR] [--retry-failed]
              late-entry per boss with boss-restore after each, one summary table; the same --out again goes on where it stopped.
          harness fight-batch --host INSTANCE --client INSTANCE --bosses all|ID,... [--out DIR] [--retry-failed] [--ledger --by X] [--steps start,death,...] [--wipe]
              Each boss's fight step by step (start, fight, damage, death, takeover, kills, re-entry): PASS/FAIL/NOT TESTED.
          harness memory-loop --host INSTANCE --client INSTANCE [--rooms A,B/gate,C] [--rounds 5] [--fixed Bay_01] [--dwell 5] [--settle 3] [--out DIR]
              Walk both games through rooms with enemies and read perf/memory (after a collection) in the same room after each round; lists what keeps rising.
              --offline INSTANCE --slot 5..8: one game without a connection, to see whether the game itself leaks.
          harness fight-batch|late-batch --stop --host INSTANCE
              Ask that host's running batch to end once its current boss is put back (never pkill: it hits other runs).
          harness selftest
              Check the Unity-free logic shared with the plugin (UI row labels, map geometry, ASCII grid).
          harness token [--regenerate]
              Print (creating if needed) the shared secret to put in the plugin config.
          harness launcher-token [--regenerate]
          harness record-token [--regenerate] [--off]      (token for live upload of play test recordings; without it the daemon takes none)
          harness playtest-merge FILE... [--out DIR] [--distance 3]   (one timeline from several players' recordings)
          harness playtest feedback FILE... [--json]   (all F8 feedback and marks of several recordings, with where the others were)
              Print (creating if needed) the SEPARATE secret of the PC launcher agent (pc/launcher.conf). Enables /agent/launcher/.
          harness pc status|start|stop|kill|restart <instance|all> [--pc ID] [--grace S] [--stagger S]
          harness pc deploy [KIT|latest] [--restart] [--pc ID] [--timeout S]   (stop all, install kit, start all, verify the plugins connect)
          harness pc wait-connected [--commit C] [--timeout S] [--instances a,b]   |   harness pc kits   |   harness pc self-update
              Drive the launcher agent running on the Windows PC (pc/ssmp-launcher.sh): start/stop game instances and install
              test kits without touching the PC. stop = game/quit through the plugin first, the launcher kills only as fallback.

        Environment: HARNESS_TOKEN (overrides the token file), HARNESS_DAEMON (default http://127.0.0.1:27960),
                     HARNESS_LISTEN, SSMP_SERVER_PATH, HARNESS_FLOWS, HARNESS_REPORT_DIR (default
                     ~/.local/state/ssmp-harness/reports; failure screenshots go to its screenshots/).
        """;

    public static async Task<int> Main(string[] argv) {
        if (argv.Length == 0 || argv[0] is "-h" or "--help" or "help") {
            Console.WriteLine(Usage);
            return argv.Length == 0 ? 2 : 0;
        }

        try {
            var args = new Args(argv.Skip(1));
            return argv[0] switch {
                "serve" => await Serve(args),
                "run" => await Run(args),
                "call" => await Call(args),
                "label" => await Flows.OverlayLabel.Command(args),
                "companion" => await Flows.CompanionCmd.Command(args),
                "instances" => await Instances(args),
                "events" => await Events(args),
                "ssmp-server" => await SsmpServer(args),
                "validate" => Validate(args),
                "flow" => await Flow(args),
                "flows" => ListFlows(args),
                "recipes" => await Flows.Recipes.Command(args),
                "crashes" => Crashes(args),
                "status" => await Status(args),
                "watch-sync" => await Flows.WatchSync.Command(args),
                "visual-check" => await Flows.VisualCheck.Command(args),
                "sound-check" => await Flows.SoundCheck.Command(args),
                "clip" => await Flows.ClipCommand.Command(args),
                "room-diff" => await Flows.RoomDiff.Command(args),
                "flag-map" => await Flows.FlagMap.Command(args),
                "late-entry" => await Flows.RoomDiff.LateEntry(args),
                "late-batch" => await Flows.LateBatch.Command(args),
                "fight-batch" => await Flows.FightBatch.Command(args),
                "memory-loop" => await Flows.MemoryLoop.Command(args),
                "watch-mark" => Flows.WatchSync.MarkCommand(args),
                "selftest" => SelfTest.Run(),
                "saves" => await Saves(args),
                "map" => await MapCommand(args),
                "token" => TokenCommand(args),
                "launcher-token" => LauncherTokenCommand(args),
                "record-token" => RecordTokenCommand(args),
                "playtest-merge" => PlayTestMerge.Command(args),
                "playtest" => args.Positional is ["feedback", ..]
                    ? PlayTestFeedback.Command(args, args.Positional.Skip(1).ToList())
                    : throw new UsageException("playtest needs 'feedback FILE...'"),
                "pc" => await Flows.Pc.Command(args),
                "session" => await Flows.Session.Command(args),
                "gen-plan" => Flows.PlanGen.Command(args),
                "ledger" => Flows.LedgerCommand.Command(args),
                "coverage" => Flows.CoverageReport.Command(args),
                "scenes-gen" => await Flows.ScenesGen.Command(args),
                "summoner-table" => Flows.SummonerTable.Command(args),
                "--version" or "version" => PrintVersion(),
                _ => throw new UsageException($"Unknown command '{argv[0]}'")
            };
        } catch (UsageException e) {
            Console.Error.WriteLine($"error: {e.Message}\n");
            Console.Error.WriteLine(Usage);
            return 2;
        } catch (Flows.SaveAlertException e) {
            Console.Error.WriteLine($"error: {e.Message}");
            return Flows.SaveAlert.ExitCode;
        } catch (CliError e) {
            Console.Error.WriteLine($"error: {e.Message}");
            return 2;
        } catch (HubException e) {
            Console.Error.WriteLine($"error: {e.Code}: {e.Message}");
            return 2;
        } catch (HttpRequestException e) {
            Console.Error.WriteLine($"error: daemon unreachable: {e.Message}");
            return 2;
        } catch (Exception e) {
            Console.Error.WriteLine($"internal error: {e}");
            return 2;
        }
    }

    private static int PrintVersion() {
        Console.WriteLine($"{Version}+{SSMPTestHarness.Shared.BuildInfo.Commit}");
        return 0;
    }

    internal static string DaemonUrl(Args a) =>
        a.Option("daemon") ?? Environment.GetEnvironmentVariable("HARNESS_DAEMON") ?? $"http://{DefaultListen}";

    private static string Listen(Args a) =>
        a.Option("listen") ?? Environment.GetEnvironmentVariable("HARNESS_LISTEN") ?? DefaultListen;

    /// <summary>Daemon if reachable, else an in-process hub (plugins reconnect to it within their backoff).</summary>
    internal static Task<IHarnessBackend> BackendFor(Args a) => Backend(a, allowInProcess: false);

    private static async Task<IHarnessBackend> Backend(Args a, bool allowInProcess) {
        var url = DaemonUrl(a);
        if (!a.Flag("no-daemon") && await HttpBackend.IsAlive(url)) return new Flows.SaveAlertBackend(Flows.RecipeBackend.Wrap(new Flows.SlotLockBackend(new HttpBackend(url))));
        if (!allowInProcess) throw new HubException(0, "no_daemon", $"No daemon reachable at {url} (start one with 'harness serve')");
        var listen = Listen(a);
        Console.Error.WriteLine($"(no daemon at {url}; hosting hub in-process on {listen})");
        return new Flows.SaveAlertBackend(Flows.RecipeBackend.Wrap(new Flows.SlotLockBackend(new InProcessBackend(TokenStore.Get(a.Option("token")), listen, msg => Console.Error.WriteLine($"[hub] {msg}")))));
    }

    private static async Task<int> Serve(Args a) {
        var token = TokenStore.Get(a.Option("token"));
        await using var hub = new Hub(token, log: msg => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {msg}"));
        await using var server = new DaemonServer(hub, Listen(a), msg => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {msg}"));
        server.Start();
        using var watchCts = new CancellationTokenSource();
        Flows.SaveWatch.Attach(hub);
        _ = Flows.SaveWatch.RunDaemon(hub, msg => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {msg}"), watchCts.Token);
        if (Daemon.Hub.AllowDefaultSaves) Console.WriteLine("\u001b[1;31mWARNING: HARNESS_ALLOW_DEFAULT_SAVES is set: agents may pass allowDefaultSaves=true\u001b[0m");
        Console.WriteLine($"harness daemon {Version} listening on {server.Prefix} (agents: /agent/, local API: /api/)");
        Console.WriteLine($"token file: {TokenStore.FilePath}");
        var done = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => {
            e.Cancel = true;
            done.TrySetResult();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
        await done.Task;
        Console.WriteLine("shutting down");
        return 0;
    }

    private static readonly JsonDocumentOptions ScenarioJson = new() {
        CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true
    };

    internal static JsonObject LoadScenario(string path) {
        var node = JsonNode.Parse(File.ReadAllText(path), documentOptions: ScenarioJson);
        var scenario = node as JsonObject ?? throw new UsageException($"{path}: scenario must be a JSON object");
        return ExpandScenario(scenario, path);
    }

    internal static JsonObject ExpandScenario(JsonObject scenario, string path) {
        var includedVars = new JsonObject();
        var counter = 0;
        foreach (var phase in new[] { "setup", "steps", "teardown" }) {
            if (scenario[phase] is JsonArray steps) scenario[phase] = ExpandIncludes(steps, path, 0, includedVars, ref counter);
        }

        // Var defaults declared by included flows apply unless the scenario sets them itself.
        if (includedVars.Count > 0) {
            var vars = scenario["vars"] as JsonObject ?? new JsonObject();
            foreach (var (k, v) in includedVars) {
                if (!vars.ContainsKey(k)) vars[k] = v?.DeepClone();
            }

            scenario["vars"] = vars;
        }

        return scenario;
    }

    /// <summary>
    /// Rejects --var names that nothing in the (expanded) scenarios references as ${name}, ${name.x}, ${name[..]} or
    /// ${vars.name}: a misspelt var would otherwise be ignored silently and the default used.
    /// </summary>
    /// <summary>Vars the harness no longer reads (dropped from a flow) but old plans may still pass: ignored with a warning, never an error.</summary>
    internal static readonly HashSet<string> LegacyVars = new(StringComparer.Ordinal) { "unstickAfterMs" };

    /// <summary>The names no part of the (expanded) scenarios references (misspelt or obsolete vars).</summary>
    internal static List<string> UnusedVars(IEnumerable<string> names, List<JsonObject> scenarios, out List<string> known) {
        var texts = scenarios.Select(s => s.ToJsonString()).ToList();
        bool Used(string n) => texts.Any(t => System.Text.RegularExpressions.Regex.IsMatch(
            t, @"\$\{\s*(vars\.)?" + System.Text.RegularExpressions.Regex.Escape(n) + @"\s*[}.\[]"));
        known = scenarios.SelectMany(s => (s["vars"] as JsonObject)?.Select(kv => kv.Key) ?? []).Distinct().Where(Used).OrderBy(n => n).ToList();
        return names.Where(n => !Used(n)).ToList();
    }

    /// <summary>The vars of <paramref name="names"/> that flow <paramref name="flowName"/> does not use (legacy vars excluded).</summary>
    internal static List<string> UnusedFlowVars(string flowName, IEnumerable<string> names) {
        var path = FlowPath(flowName);
        if (JsonNode.Parse(File.ReadAllText(path), documentOptions: ScenarioJson) is JsonObject { } f && f.ContainsKey("builtin")) return []; // built-in flows read their vars in C#
        var scenario = ExpandScenario(new JsonObject {
            ["name"] = $"flow {flowName}", ["instances"] = new JsonArray(),
            ["steps"] = new JsonArray(new JsonObject { ["include"] = Path.GetFullPath(path) })
        }, Path.GetFullPath(path));
        return UnusedVars(names.Where(n => !LegacyVars.Contains(n)), [scenario], out _);
    }

    /// <summary>
    /// Rejects --var names that nothing in the (expanded) scenarios references as ${name}, ${name.x}, ${name[..]} or
    /// ${vars.name}: a misspelt var would otherwise be ignored silently and the default used. Legacy vars (see
    /// <see cref="LegacyVars"/>) are only warned about.
    /// </summary>
    private static void CheckVarOverrides(IEnumerable<string> names, List<JsonObject> scenarios, string? what = null) {
        var all = names.ToList();
        foreach (var l in all.Where(LegacyVars.Contains)) Console.Error.WriteLine($"warning: --var {l} is obsolete and ignored ({what ?? "the scenario"} no longer uses it)");
        var unused = UnusedVars(all.Where(n => !LegacyVars.Contains(n)), scenarios, out var known);
        if (unused.Count == 0) return;
        throw new CliError($"--var {string.Join(", ", unused)}: not used by {what ?? "the scenario"}. " +
                           $"Vars it uses: {string.Join(", ", known)}");
    }

    /// <summary>Default report directory (also holds screenshots/): HARNESS_REPORT_DIR, else
    /// ~/.local/state/ssmp-harness/reports (XDG_STATE_HOME respected). Never relative to the CWD.</summary>
    internal static string ReportDir() {
        var env = Environment.GetEnvironmentVariable("HARNESS_REPORT_DIR");
        if (!string.IsNullOrEmpty(env)) return Path.GetFullPath(env);
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(state)) {
            state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        }

        return Path.Combine(state, "ssmp-harness", "reports");
    }

    /// <summary>Directory with the reusable flows: HARNESS_FLOWS, else ./flows, else flows/ next to the binary.</summary>
    internal static string FlowsDir() {
        var env = Environment.GetEnvironmentVariable("HARNESS_FLOWS");
        if (!string.IsNullOrEmpty(env)) return env;
        if (Directory.Exists("flows")) return Path.GetFullPath("flows");
        return Path.Combine(AppContext.BaseDirectory, "flows");
    }

    /// <summary>Flow lookup order: the override dir (~/.local/share/ssmp-harness/flows, see <see cref="Overrides"/>), then the shipped flows dir.</summary>
    internal static string? FindFlowFile(string name) =>
        Overrides.Find("flows", name.EndsWith(".json", StringComparison.Ordinal) ? name : name + ".json", [FlowsDir()]);

    private static string ResolveInclude(string include, string file) {
        // "flow:name" (or "flows/name" when no such relative file) refers to the flows directories (override first).
        if (include.StartsWith("flow:", StringComparison.Ordinal)) {
            var name = include[5..];
            return FindFlowFile(name) ?? Path.Combine(FlowsDir(), name.EndsWith(".json", StringComparison.Ordinal) ? name : name + ".json");
        }

        var relative = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, include);
        // A flow in the override dir may include shipped siblings (and the reverse): fall back to the flows search path.
        if (!File.Exists(relative) && !Path.IsPathRooted(include) && FindFlowFile(include) is { } alt) return alt;
        return relative;
    }

    /// <summary>
    /// Replaces {"include": "file.json"} entries with the steps of that file (a JSON array of steps, or an object
    /// with "steps"). Paths are relative to the including file; "flow:NAME" points into the flows directory.
    /// An included object may declare "params" (load-time parameters, referenced as ${param.NAME} and overridden by
    /// the include's "with") and "vars" (runtime var defaults merged into the scenario). ${param._} is a unique
    /// prefix per include, for ids/saveAs names inside the included steps.
    /// </summary>
    private static JsonArray ExpandIncludes(JsonArray steps, string file, int depth, JsonObject includedVars, ref int counter) {
        if (depth > 8) throw new UsageException($"{file}: includes nested too deeply");
        var result = new JsonArray();
        foreach (var step in steps) {
            if (step is JsonObject o && (string?) o["include"] is { } include) {
                var target = ResolveInclude(include, file);
                if (!File.Exists(target)) throw new UsageException($"{file}: include '{include}' not found ({target})");
                var included = JsonNode.Parse(File.ReadAllText(target), documentOptions: ScenarioJson);
                var inner = included as JsonArray ?? included?["steps"] as JsonArray ??
                            throw new UsageException($"{target}: include must be an array of steps or have 'steps'");
                var includedObj = included as JsonObject;
                var parameters = new Dictionary<string, JsonNode?>();
                if (includedObj?["params"] is JsonObject declared) {
                    foreach (var (k, v) in declared) parameters[k] = v?.DeepClone();
                }

                if (o["with"] is JsonObject with) {
                    foreach (var (k, v) in with) {
                        if (!parameters.ContainsKey(k) && includedObj?["params"] is JsonObject) {
                            throw new UsageException($"{file}: include '{include}' has no parameter '{k}' " +
                                                     $"(declared: {string.Join(", ", parameters.Keys)})");
                        }

                        parameters[k] = v?.DeepClone();
                    }
                }

                parameters["_"] = JsonValue.Create($"{Path.GetFileNameWithoutExtension(target).Replace('-', '_')}{++counter}_");
                if (includedObj?["vars"] is JsonObject flowVars) {
                    foreach (var (k, v) in flowVars) {
                        if (!includedVars.ContainsKey(k)) includedVars[k] = v?.DeepClone();
                    }
                }

                var substituted = (JsonArray) SubstituteParams(inner.DeepClone(), parameters, target)!;
                var expanded = ExpandIncludes(substituted, target, depth + 1, includedVars, ref counter);
                // Steps of an include inherit "if"/"skip" (combined with their own) and continueOnFailure.
                foreach (var s in expanded) {
                    var copy = s?.DeepClone();
                    if (copy is JsonObject co) {
                        if (o["if"] is { } cond) {
                            co["if"] = co["if"] is { } own ? new JsonObject { ["all"] = new JsonArray(cond.DeepClone(), own.DeepClone()) } : cond.DeepClone();
                        }

                        if (o["skip"] is { } skip) {
                            co["skip"] = co["skip"] is { } own ? new JsonObject { ["any"] = new JsonArray(skip.DeepClone(), own.DeepClone()) } : skip.DeepClone();
                        }

                        if (o["continueOnFailure"] is { } cof && co["continueOnFailure"] is null) co["continueOnFailure"] = cof.DeepClone();
                        if (o["keepGoing"] is { } kg && co["keepGoing"] is null) co["keepGoing"] = kg.DeepClone();
                    }

                    result.Add(copy);
                }
            } else {
                result.Add(step?.DeepClone());
            }
        }

        return result;
    }

    private static readonly System.Text.RegularExpressions.Regex ParamRef = new(@"\$\{param\.([A-Za-z0-9_]+)\}");

    private static JsonNode? SubstituteParams(JsonNode? node, Dictionary<string, JsonNode?> parameters, string file) {
        switch (node) {
            case JsonObject obj: {
                var copy = new JsonObject();
                foreach (var (k, v) in obj) {
                    // Property names may reference params too ("values": {"${param.key}": false}).
                    var key = k.Contains("${param.", StringComparison.Ordinal)
                        ? JsonPath.Stringify(SubstituteParams(JsonValue.Create(k), parameters, file)) ?? k
                        : k;
                    copy[key] = SubstituteParams(v, parameters, file);
                }

                return copy;
            }
            case JsonArray arr:
                return new JsonArray(arr.Select(e => SubstituteParams(e, parameters, file)).ToArray());
            case JsonValue v when v.TryGetValue<string>(out var s) && s.Contains("${param.", StringComparison.Ordinal): {
                JsonNode? Lookup(string name) => parameters.TryGetValue(name, out var val)
                    ? val
                    : throw new UsageException($"{file}: unknown parameter '${{param.{name}}}'");
                var whole = ParamRef.Match(s);
                if (whole.Success && whole.Index == 0 && whole.Length == s.Length) {
                    return Lookup(whole.Groups[1].Value)?.DeepClone(); // keep the typed value
                }

                return JsonValue.Create(ParamRef.Replace(s, m => {
                    var val = Lookup(m.Groups[1].Value);
                    return val is JsonValue jv && jv.TryGetValue<string>(out var str) ? str : val?.ToJsonString() ?? "";
                }));
            }
            default:
                return node?.DeepClone();
        }
    }

    private static int Validate(Args a) {
        if (a.Positional.Count == 0) throw new UsageException("validate needs at least one scenario file");
        var bad = 0;
        foreach (var file in a.Positional) {
            try {
                var scenario = LoadScenario(file);
                // A flow (has "params") is validated as `harness flow` would run it.
                if (scenario.ContainsKey("params")) {
                    scenario = ExpandScenario(new JsonObject {
                        ["name"] = $"flow {Path.GetFileNameWithoutExtension(file)}",
                        ["instances"] = new JsonObject { ["game"] = "game" },
                        ["steps"] = new JsonArray(new JsonObject { ["include"] = Path.GetFullPath(file) })
                    }, Path.GetFullPath(file));
                }

                if (a.Flag("expand")) Console.WriteLine(scenario.ToJsonString(Json.Pretty));
                var problems = ScenarioRunner.Validate(scenario);
                Console.WriteLine(problems.Count == 0 ? $"OK    {file}" : $"FAIL  {file}\n  - {string.Join("\n  - ", problems)}");
                if (problems.Count > 0) bad++;
            } catch (Exception e) when (e is JsonException or IOException or UsageException or CliError) {
                Console.WriteLine($"FAIL  {file}\n  - {e.Message}");
                bad++;
            }
        }

        return bad == 0 ? 0 : 1;
    }

    /// <summary>harness saves status | ack --reason "..." | backups [instance].</summary>
    private static async Task<int> Saves(Args a) {
        var what = a.Positional.Count > 0 ? a.Positional[0] : "status";
        if (what == "status") {
            Console.WriteLine(Flows.SaveAlert.Active ? Flows.SaveAlert.Message() : "no save alert");
            return Flows.SaveAlert.Active ? Flows.SaveAlert.ExitCode : 0;
        }

        if (what == "ack") {
            var reason = a.Option("reason");
            if (string.IsNullOrWhiteSpace(reason)) throw new UsageException("saves ack needs --reason \"...\"");
            await using var backend = await Backend(a, allowInProcess: false);
            return await Flows.SaveAlert.Ack(backend, reason, Console.Out);
        }

        if (what == "expect-export") {
            var why = a.Option("reason");
            if (string.IsNullOrWhiteSpace(why) || !int.TryParse(a.Option("slot"), out var slot)) throw new UsageException("saves expect-export --slot N --reason \"...\" [--minutes 15] [--allow-occupied]");
            await using var one = await Backend(a, allowInProcess: false);
            return await Flows.SaveExpect.Expect(one, slot, double.TryParse(a.Option("minutes"), out var m) ? m : 15, a.Flag("allow-occupied"), why, a.Option("instance"), Console.Out);
        }

        if (what != "backups") throw new UsageException("saves status | ack --reason \"...\" | expect-export --slot N --reason \"...\" | backups [instance]");
        await using var games = await Backend(a, allowInProcess: false);
        var all = (await games.Instances()).OfType<System.Text.Json.Nodes.JsonObject>().ToList();
        var targets = a.Positional.Count > 1
            ? [a.Positional[1]]
            : all.GroupBy(Flows.SaveWatch.MachineOf).Select(g => (string) g.First()["instance"]!).ToList();
        if (targets.Count == 0) throw new CliError("No game instance connected");
        foreach (var target in targets) {
            var r = await games.Call(target, "saves/backups", null, 60000);
            if ((bool?) r["ok"] != true) {
                Console.WriteLine($"{target}: {r["error"]?.ToJsonString(Json.Compact)}");
                return 1;
            }

            var list = r["result"]!["backups"]!.AsArray();
            Console.WriteLine($"{target}: {list.Count} backup(s) in {r["result"]!["root"]}");
            foreach (var b in list) {
                var files = b!["files"]!.AsArray();
                var slots = files.Select(f => (string?) f!["name"]).Where(n => !n!.Contains('/'));
                Console.WriteLine($"  {b["path"]}  {files.Count} file(s){((bool?) b["verified"] == true ? "" : "  NOT VERIFIED")}: {string.Join(", ", slots)}");
            }
        }

        return 0;
    }

    private static async Task<int> Run(Args a) {
        if (a.Positional.Count == 0) throw new UsageException("run needs at least one scenario file");
        var scenarios = new List<(string file, JsonObject scenario)>();
        foreach (var file in a.Positional) {
            JsonObject s;
            try {
                s = LoadScenario(file);
            } catch (Exception e) when (e is JsonException or IOException) {
                Console.Error.WriteLine($"error: {file}: {e.Message}");
                return 2;
            }

            var problems = ScenarioRunner.Validate(s);
            if (problems.Count > 0) {
                Console.Error.WriteLine($"error: {file} is invalid:\n  - {string.Join("\n  - ", problems)}");
                return 2;
            }

            scenarios.Add((file, s));
        }

        var options = new RunOptions { Verbose = a.Flag("verbose"), NoScreenshots = a.Flag("no-screenshots") };
        foreach (var kv in a.Options("instance")) {
            var (k, v) = SplitKv(kv, "--instance");
            options.InstanceOverrides[k] = v;
        }

        foreach (var kv in a.Options("var")) {
            var (k, v) = SplitKv(kv, "--var");
            options.VarOverrides[k] = v;
        }

        CheckVarOverrides(options.VarOverrides.Keys, scenarios.Select(x => x.Item2).ToList());
        if (Flows.SaveAlert.Active) throw new Flows.SaveAlertException(Flows.SaveAlert.Message());
        await using var backend = await Backend(a, allowInProcess: true);
        var exit = 0;
        var reports = new JsonArray();
        foreach (var (file, scenario) in scenarios) {
            var reportPath = a.Option("report");
            if (reportPath == null || scenarios.Count > 1) {
                var stem = Path.GetFileNameWithoutExtension(file);
                var dir = reportPath != null ? Path.GetDirectoryName(Path.GetFullPath(reportPath))! : ReportDir();
                reportPath = Path.Combine(dir, $"{stem}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
            }

            options.ReportPath = reportPath;
            var counter = new CountingWriter(Console.Out);
            var runner = new ScenarioRunner(backend, scenario, file, options, counter);
            var report = await runner.Run();
            var reportLine = $"Report:   {reportPath}";
            var shotLine = ScenarioRunner.ScreenshotLine(report["screenshots"] as JsonObject);
            var printed = counter.Chars + reportLine.Length + shotLine.Length + 4;
            report["textOutput"] = TextOutputInfo(printed);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
            await File.WriteAllTextAsync(reportPath, report.ToJsonString(Json.Pretty));
            Console.WriteLine(shotLine);
            Console.WriteLine(TextTokenLine(printed));
            Console.WriteLine(reportLine + "\n");
            reports.Add(new JsonObject { ["scenario"] = report["scenario"]?.DeepClone(), ["result"] = report["result"]?.DeepClone(), ["report"] = reportPath });
            var result = (string?) report["result"];
            if (result == "error") exit = Math.Max(exit, 2);
            else if (result != "passed") exit = Math.Max(exit, 1);
        }

        if (scenarios.Count > 1) {
            Console.WriteLine("Summary:");
            foreach (var r in reports) Console.WriteLine($"  {((string?) r!["result"])?.ToUpperInvariant(),-7} {r["scenario"]}  ({r["report"]})");
        }

        return exit == 2 ? 2 : exit;
    }

    private static (string, string) SplitKv(string kv, string flag) {
        var idx = kv.IndexOf('=');
        if (idx <= 0) throw new UsageException($"{flag} expects key=value, got '{kv}'");
        return (kv[..idx], kv[(idx + 1)..]);
    }

    private static async Task<int> Call(Args a) {
        if (a.Positional.Count < 2) throw new UsageException("call needs <instance> <command> [json-args]");
        JsonObject? callArgs = null;
        if (a.Positional.Count > 2) {
            callArgs = JsonNode.Parse(a.Positional[2]) as JsonObject ?? throw new UsageException("json-args must be a JSON object");
        }

        var timeout = int.TryParse(a.Option("timeout"), out var t) ? t : 30000;
        await using var backend = await Backend(a, allowInProcess: true);
        if (backend is InProcessBackend) {
            // Give plugins time to find the freshly started hub.
            var wait = int.TryParse(a.Option("wait-instance"), out var w) ? w : 45000;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < wait &&
                   !(await backend.Instances()).Any(i => string.Equals((string?) i?["instance"], a.Positional[0], StringComparison.OrdinalIgnoreCase))) {
                await Task.Delay(500);
            }
        }

        var resp = await backend.Call(a.Positional[0], a.Positional[1], callArgs, timeout);
        var outFile = a.Option("out");
        if (outFile != null && resp["result"]?["data"] is JsonValue data && data.TryGetValue<string>(out var b64)) {
            await File.WriteAllBytesAsync(outFile, Convert.FromBase64String(b64));
            resp["result"]!["data"] = $"<written to {outFile}>";
        }

        if (resp["result"] is JsonObject res && (long?) res["width"] is { } w2 && (long?) res["height"] is { } h2 &&
            a.Positional[1].Replace('.', '/') == "screenshot") {
            res["estImageTokens"] = ScenarioRunner.ImageTokens(w2, h2);
            Console.Error.WriteLine($"Screenshot: {w2}x{h2}, est. image tokens: {res["estImageTokens"]} (w*h/750)");
        }

        Console.WriteLine(resp.ToJsonString(Json.Pretty));
        return (bool?) resp["ok"] == true ? 0 : 1;
    }

    internal static string FlowPath(string name) {
        if (File.Exists(name)) return name;
        return FindFlowFile(name) ??
               throw new CliError($"Unknown flow '{name}' (looked in {Overrides.Dir("flows")} and {FlowsDir()}; HARNESS_OVERRIDE_DIR / HARNESS_FLOWS change them)");
    }

    /// <summary>`harness crashes [latest|FILE] [--limit N]`: crash/log reports the plugins sent at startup.</summary>
    private static int Crashes(Args a) {
        var dir = Path.Combine(ReportDir(), "crashes");
        var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").OrderByDescending(f => f).ToList() : [];
        if (a.Positional.Count == 0) {
            if (files.Count == 0) {
                Console.WriteLine($"no crash reports in {dir}");
                return 0;
            }

            var limit = int.TryParse(a.Option("limit"), out var l) ? l : 20;
            foreach (var f in files.Take(limit)) {
                try {
                    var doc = JsonNode.Parse(File.ReadAllText(f))!;
                    var crashes = (doc["data"]?["crashes"] as JsonArray)?.Count ?? 0;
                    var logs = (doc["data"]?["logs"] as JsonArray ?? []).OfType<JsonObject>()
                        .Select(o => $"{Path.GetFileName((string?) o["file"])}({(o["errors"] as JsonArray)?.Count ?? 0} err)");
                    Console.WriteLine($"{Path.GetFileName(f)}  {doc["instance"]}  crashes {crashes}  logs {string.Join(" ", logs)}");
                } catch (Exception e) when (e is JsonException or IOException) {
                    Console.WriteLine($"{Path.GetFileName(f)}  (unreadable: {e.Message})");
                }
            }

            Console.WriteLine($"({files.Count} report(s) in {dir}; `harness crashes latest` or `harness crashes FILE` for details)");
            return 0;
        }

        var which = a.Positional[0];
        var path = which == "latest" ? files.FirstOrDefault() : files.FirstOrDefault(f => Path.GetFileName(f).Contains(which)) ??
                                                                (File.Exists(which) ? which : null);
        if (path == null) throw new CliError($"No crash report '{which}' in {dir}");
        var d = JsonNode.Parse(File.ReadAllText(path))!;
        Console.WriteLine($"{Path.GetFileName(path)}: instance {d["instance"]} machine {d["machine"]} received {d["receivedAt"]}");
        foreach (var c in (d["data"]?["crashes"] as JsonArray ?? []).OfType<JsonObject>()) {
            Console.WriteLine($"CRASH {c["folder"]} at {c["time"]}: {string.Join(", ", (c["files"] as JsonArray ?? []).Select(x => (string?) x?["name"]))}");
            if ((string?) c["errorLog"] is { } el) Console.WriteLine("  error.log:\n    " + el.Replace("\n", "\n    "));
            PrintLog(c["playerLog"] as JsonObject);
        }

        foreach (var lg in (d["data"]?["logs"] as JsonArray ?? []).OfType<JsonObject>()) PrintLog(lg);
        return 0;

        static void PrintLog(JsonObject? lg) {
            if (lg == null) return;
            Console.WriteLine($"LOG {lg["file"]} modified {lg["modified"]} size {lg["size"]}{((string?) lg["note"] is { } n ? " - " + n : "")}");
            var errors = (lg["errors"] as JsonArray ?? []).Select(x => (string?) x).ToList();
            if (errors.Count > 0) Console.WriteLine("  errors:\n    " + string.Join("\n    ", errors));
            Console.WriteLine("  last lines:\n    " + string.Join("\n    ", (lg["tail"] as JsonArray ?? []).Select(x => (string?) x)));
        }
    }

    private static int ListFlows(Args a) {
        // `harness flows validate FILE|NAME...`: static check of flows/scenarios (override dir first), same as `harness validate`.
        if (a.Positional.Count >= 1 && a.Positional[0] == "validate") {
            if (a.Positional.Count == 1) throw new UsageException("flows validate needs a flow file or name");
            var files = a.Positional.Skip(1).Select(f => File.Exists(f) ? f : FindFlowFile(f) ?? f).ToList();
            var va = new Args(files.Concat(a.Flag("expand") ? ["--expand"] : []));
            return Validate(va);
        }

        var dir = FlowsDir();
        if (!Directory.Exists(dir) && !Directory.Exists(Overrides.Dir("flows"))) throw new CliError($"No flows directory ({dir}); set HARNESS_FLOWS");
        if (a.Positional.Count == 1) return ShowFlow(FlowPath(a.Positional[0]));
        foreach (var file in Overrides.Merge("flows", [dir]).Values.OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)) {
            try {
                var flow = JsonNode.Parse(File.ReadAllText(file), documentOptions: ScenarioJson) as JsonObject;
                var vars = flow?["vars"] as JsonObject;
                var varText = vars is { Count: > 0 }
                    ? "  vars: " + string.Join(" ", vars.Select(kv => $"{kv.Key}={kv.Value?.ToJsonString(Json.Compact)}"))
                    : "";
                var multi = (bool?) flow?["multiInstance"] == true ? " [multi-instance]" : "";
                var origin = Overrides.IsOverride(file, "flows") ? " [override]" : "";
                Console.WriteLine($"{Path.GetFileNameWithoutExtension(file),-20} {(string?) flow?["description"]}{multi}{origin}{varText}");
            } catch (JsonException e) {
                Console.WriteLine($"{Path.GetFileNameWithoutExtension(file),-20} (invalid: {e.Message})");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Set vars with --var name=value (unknown names are rejected). `harness flows NAME` shows a flow's notes and vars.");
        return 0;
    }

    /// <summary>`harness flows NAME`: the flow's leading comment block, description and vars (with all vars of the
    /// flows it includes that it still lets through, i.e. that the expanded flow references).</summary>
    private static int ShowFlow(string path) {
        var text = File.ReadAllText(path);
        var flow = JsonNode.Parse(text, documentOptions: ScenarioJson) as JsonObject;
        Console.WriteLine($"{Path.GetFileNameWithoutExtension(path)}: {(string?) flow?["description"]}");
        if ((bool?) flow?["multiInstance"] == true) Console.WriteLine("  multi-instance: instances come from vars (no --instance)");
        foreach (var line in text.Split('\n').TakeWhile(l => l.TrimStart().StartsWith("//"))) {
            Console.WriteLine("  " + line.TrimStart()[2..].TrimEnd());
        }

        if (flow?["builtin"] != null) {
            Console.WriteLine("  vars (--var name=value):");
            foreach (var (k, v) in flow["vars"] as JsonObject ?? new JsonObject()) Console.WriteLine($"    {k,-18} default {v?.ToJsonString(Json.Compact) ?? "null"}");
            return 0;
        }

        var expanded = ExpandScenario(new JsonObject {
            ["steps"] = new JsonArray(new JsonObject { ["include"] = Path.GetFullPath(path) })
        }, Path.GetFullPath(path));
        var json = expanded.ToJsonString();
        var vars = expanded["vars"] as JsonObject ?? new JsonObject();
        var used = vars.Where(kv => System.Text.RegularExpressions.Regex.IsMatch(json,
            @"\$\{\s*(vars\.)?" + System.Text.RegularExpressions.Regex.Escape(kv.Key) + @"\s*[}.\[]")).ToList();
        Console.WriteLine("  vars (--var name=value):");
        foreach (var (k, v) in used) Console.WriteLine($"    {k,-18} default {v?.ToJsonString(Json.Compact) ?? "null"}");
        return 0;
    }

    /// <summary>Runs one flow as a scenario whose only step includes it; role "game" is the target instance.</summary>
    private static async Task<int> Flow(Args a) {
        Flows.FlowGuard.CheckOptions(a);
        if (a.Positional.Count != 1) throw new UsageException("flow needs exactly one flow name");
        var name = a.Positional[0];
        var path = FlowPath(name);
        var flowName = Path.GetFileNameWithoutExtension(path);
        if (Flows.SaveAlert.Active && flowName != "to-main-menu") throw new Flows.SaveAlertException(Flows.SaveAlert.Message());

        await using var backend = await Backend(a, allowInProcess: false);
        var options = new RunOptions {
            Verbose = a.Flag("verbose"), Quiet = !a.Flag("verbose"), NoScreenshots = a.Flag("no-screenshots")
        };
        var instances = new JsonObject();
        foreach (var inst in a.Options("instance")) {
            if (inst.Contains('=')) {
                var (k, v) = SplitKv(inst, "--instance");
                instances[k] = v;
            } else {
                instances["game"] = inst;
            }
        }

        var flowObj = JsonNode.Parse(File.ReadAllText(path), documentOptions: ScenarioJson) as JsonObject;
        var multi = (bool?) flowObj?["multiInstance"] == true;
        await Flows.FlowGuard.Require(backend, flowObj!, a);
        if ((string?) flowObj?["builtin"] is { } builtin) return await RunBuiltinFlow(builtin, flowObj!, flowName, backend, instances, a, multi);
        if (instances["game"] == null && !multi) {
            var connected = (await backend.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().ToList();
            if (connected.Count == 0) throw new CliError("No game instance connected");
            if (connected.Count > 1) {
                // Several instances (one SSMP server, everyone joined): the instance that hosts the server is the default target (boss-start etc.).
                var hosts = new List<string>();
                foreach (var c in connected) {
                    try {
                        if ((bool?) Flows.Hx.R(await Flows.Hx.Call(backend, c, "ssmp/status", null, 8000))?["hostingServer"] == true) hosts.Add(c);
                    } catch (Exception e) when (e is HttpRequestException or TimeoutException or CliError) {
                        // an unreachable instance is just not the host
                    }
                }

                if (hosts.Count != 1) throw new CliError($"Several instances connected ({string.Join(", ", connected)}); pass --instance NAME" + (hosts.Count > 1 ? $" (more than one hosts a server: {string.Join(", ", hosts)})" : " (none is hosting a server)"));
                Console.Error.WriteLine($"note: several instances connected; using the hosting instance {hosts[0]} (override with --instance NAME)");
                connected = hosts;
            }

            instances["game"] = connected[0];
        }

        foreach (var kv in a.Options("var")) {
            var (k, v) = SplitKv(kv, "--var");
            options.VarOverrides[k] = v;
        }

        var scenario = ExpandScenario(new JsonObject {
            ["name"] = $"flow {flowName}",
            ["instances"] = instances,
            ["steps"] = new JsonArray(new JsonObject { ["include"] = Path.GetFullPath(path) })
        }, Path.GetFullPath(path));
        var problems = ScenarioRunner.Validate(scenario);
        if (problems.Count > 0) {
            Console.Error.WriteLine($"error: flow {flowName} is invalid:\n  - {string.Join("\n  - ", problems)}");
            return 2;
        }

        CheckVarOverrides(options.VarOverrides.Keys, [scenario], $"flow {flowName}");

        var reportPath = a.Option("report") ?? Path.Combine(ReportDir(), $"flow-{flowName}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
        options.ReportPath = reportPath;
        var counter = new CountingWriter(Console.Out);
        var report = await new ScenarioRunner(backend, scenario, path, options, counter).Run();
        var result = (string?) report["result"] ?? "error";
        var summary = $"{result.ToUpperInvariant()} flow {flowName} on {(multi ? "(instances from vars)" : instances["game"])} " +
                      $"({(long?) report["durationMs"] / 1000.0:0.0}s)  report: {reportPath}";
        var shotLine = ScenarioRunner.ScreenshotLine(report["screenshots"] as JsonObject);
        var printed = counter.Chars + summary.Length + shotLine.Length + 3;
        report["textOutput"] = TextOutputInfo(printed);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        await File.WriteAllTextAsync(reportPath, report.ToJsonString(Json.Pretty));
        Console.WriteLine(summary);
        Console.WriteLine(shotLine);
        Console.WriteLine(TextTokenLine(printed));
        await CheckSaves(backend, $"after flow {flowName}");
        if (Flows.SaveAlert.Active && flowName != "to-main-menu") {
            Console.Error.WriteLine(Flows.SaveAlert.Message());
            return Flows.SaveAlert.ExitCode;
        }

        return result == "passed" ? 0 : result == "error" ? 2 : 1;
    }

    /// <summary>Runs a JSON flow (multi-instance or on "game" = vars["instance"]) from code, e.g. a builtin's recovery; returns the result.</summary>
    internal static async Task<string> RunFlowInline(Client.IHarnessBackend backend, string name, Dictionary<string, string> vars, TextWriter output) {
        var path = FlowPath(name);
        var instances = new JsonObject();
        if (vars.Remove("instance", out var inst)) instances["game"] = inst;
        var scenario = ExpandScenario(new JsonObject {
            ["name"] = $"flow {name}", ["instances"] = instances,
            ["steps"] = new JsonArray(new JsonObject { ["include"] = Path.GetFullPath(path) })
        }, Path.GetFullPath(path));
        var problems = ScenarioRunner.Validate(scenario);
        if (problems.Count > 0) return "error: " + string.Join("; ", problems);
        var options = new RunOptions {
            Quiet = true, ReportPath = Path.Combine(ReportDir(), $"flow-{name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json")
        };
        foreach (var (k, v) in vars) options.VarOverrides[k] = v;
        var report = await new ScenarioRunner(backend, scenario, path, options, output).Run();
        Directory.CreateDirectory(Path.GetDirectoryName(options.ReportPath)!);
        await File.WriteAllTextAsync(options.ReportPath, report.ToJsonString(Json.Pretty));
        return (string?) report["result"] ?? "error";
    }

    /// <summary>
    /// Flows implemented in code (loops, aggregation, server-side files): the JSON stub declares
    /// <c>"builtin": NAME</c>, description and vars (defaults); --var names are checked against them.
    /// </summary>
    private static async Task<int> RunBuiltinFlow(string builtin, JsonObject flow, string flowName, Client.IHarnessBackend backend,
        JsonObject instances, Args a, bool multi) {
        var declared = flow["vars"] as JsonObject ?? new JsonObject();
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in declared) vars[k] = v is JsonValue jv && jv.TryGetValue<string>(out var str) ? str : v?.ToJsonString() ?? "";
        foreach (var kv in a.Options("var")) {
            var (k, v) = SplitKv(kv, "--var");
            if (!declared.ContainsKey(k)) {
                throw new UsageException($"flow {flowName} has no var '{k}' (vars: {string.Join(", ", declared.Select(x => x.Key))})");
            }

            vars[k] = v;
        }

        var instance = (string?) instances["game"];
        if (instance == null && !multi) {
            var connected = (await backend.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().ToList();
            if (connected.Count == 0) throw new CliError("No game instance connected");
            instance = connected.Contains("pc-a") ? "pc-a" : connected[0];
        }

        var counter = new CountingWriter(Console.Out);
        // A baseline must not swallow a change that nobody has seen yet
        await CheckSaves(backend, $"before flow {flowName}");
        if (Flows.SaveAlert.Active) throw new Flows.SaveAlertException(Flows.SaveAlert.Message());
        var exit = builtin switch {
            "entity-coverage-sweep" => await new Flows.CoverageSweep(backend, vars, counter).Run(),
            "save-integrity" => await new Flows.SaveIntegrity(backend, vars, instance!, counter).Run(),
            _ => await RunNewBuiltin(builtin, vars, instance, backend, counter) ?? throw new CliError($"flow {flowName}: unknown builtin '{builtin}'")
        };
        Console.WriteLine(TextTokenLine(counter.Chars));
        await CheckSaves(backend, $"after flow {flowName}");
        if (Flows.SaveAlert.Active) {
            Console.Error.WriteLine(Flows.SaveAlert.Message());
            return Flows.SaveAlert.ExitCode;
        }

        return exit;
    }

    /// <summary>Builtins added for comprehensive validation (census, entity-type-check, world-flag-batch); null = not one of them.</summary>
    internal static async Task<int?> RunNewBuiltin(string builtin, IReadOnlyDictionary<string, string> vars, string? instance, Client.IHarnessBackend backend, TextWriter output) =>
        builtin switch {
            "census" => await new Flows.Census(backend, vars, output).Run(),
            "entity-type-check" => await new Flows.EntityTypeCheck(backend, vars, output).Run(),
            "entity-scene-check" => await new Flows.EntitySceneCheck(backend, vars, output).Run(),
            "world-flag-batch" => await new Flows.WorldFlagBatch(backend, vars, output).Run(),
            "world-snapshot" => await new Flows.WorldSnapshot(backend, vars, output).Run(),
            "ensure-usernames" => await Flows.Usernames.RunFlow(backend, vars, output),
            "save-snapshot" => await Flows.SaveSnapshots.RunSnapshot(backend, vars, instance ?? "", output),
            "save-restore" => await Flows.SaveSnapshots.RunRestore(backend, vars, instance ?? "", output),
            "save-empty-slot" => await Flows.SaveEmptySlot.Run(backend, vars, instance ?? "", output),
            "manual-session" => await new Flows.ManualSession(backend, vars, output).Start(),
            "manual-session-end" => await new Flows.ManualSession(backend, vars, output).End(),
            "save-diff" => await new Flows.SaveDiff(backend, vars, instance ?? "", output).Run(),
            _ => null
        };

    /// <summary>
    /// Runs any flow (JSON or builtin) from code, e.g. a session step: vars (checked against the flow's declared vars),
    /// role "game" = instances["game"], per-run timeout and cancellation through <see cref="Flows.FlowContext.Ct"/>.
    /// Returns "passed"/"failed"/"error"; evidence and issues go to <see cref="Flows.FlowContext.Result"/>.
    /// </summary>
    internal static async Task<string> RunFlowAny(Client.IHarnessBackend backend, string name, Dictionary<string, string> vars, JsonObject instances, TextWriter output, int timeoutMs) {
        if (Flows.SaveAlert.Active && Path.GetFileNameWithoutExtension(name) != "to-main-menu") throw new Flows.SaveAlertException(Flows.SaveAlert.Message());
        try {
            return await RunFlowAnyUnchecked(backend, name, vars, instances, output, timeoutMs);
        } finally {
            await CheckSaves(backend, $"after flow {name}");
        }
    }

    private static async Task CheckSaves(Client.IHarnessBackend backend, string where) {
        try {
            await Flows.SaveWatch.CheckAll(backend, Console.Out, where);
        } catch (Exception e) {
            Console.Error.WriteLine($"save check failed ({where}): {e.Message}");
        }
    }

    private static async Task<string> RunFlowAnyUnchecked(Client.IHarnessBackend backend, string name, Dictionary<string, string> vars, JsonObject instances, TextWriter output, int timeoutMs) {
        var fr = Flows.FlowContext.Result;
        var path = FlowPath(name);
        var flowName = Path.GetFileNameWithoutExtension(path);
        var flowObj = JsonNode.Parse(File.ReadAllText(path), documentOptions: ScenarioJson) as JsonObject;
        if ((string?) flowObj?["builtin"] is { } builtin) {
            var declared = flowObj["vars"] as JsonObject ?? new JsonObject();
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in declared) merged[k] = v is JsonValue jv && jv.TryGetValue<string>(out var str) ? str : v?.ToJsonString() ?? "";
            foreach (var (k, v) in vars) {
                if (!declared.ContainsKey(k)) throw new CliError($"flow {flowName} has no var '{k}' (vars: {string.Join(", ", declared.Select(x => x.Key))})");
                merged[k] = v;
            }

            var inst = (string?) instances["game"] ?? (merged.TryGetValue("hostInstance", out var h) ? h : "");
            if (builtin == "save-integrity") {
                // A baseline must not swallow a change that nobody has seen yet
                await CheckSaves(backend, $"before flow {flowName}");
                if (Flows.SaveAlert.Active) throw new Flows.SaveAlertException(Flows.SaveAlert.Message());
            }

            var exit = builtin switch {
                "entity-coverage-sweep" => await new Flows.CoverageSweep(backend, merged, output).Run(),
                "save-integrity" => await new Flows.SaveIntegrity(backend, merged, inst, output).Run(),
                _ => await RunNewBuiltin(builtin, merged, inst, backend, output) ?? throw new CliError($"flow {flowName}: unknown builtin '{builtin}'")
            };
            if (fr.Evidence.Length == 0) fr.Evidence = exit == 0 ? "ok" : "failed (see report)";
            return exit == 0 ? "passed" : "failed";
        }

        var scenario = ExpandScenario(new JsonObject {
            ["name"] = $"flow {flowName}", ["instances"] = instances.DeepClone(),
            ["timeoutMs"] = timeoutMs,
            ["steps"] = new JsonArray(new JsonObject { ["include"] = Path.GetFullPath(path) })
        }, Path.GetFullPath(path));
        var problems = ScenarioRunner.Validate(scenario);
        if (problems.Count > 0) throw new CliError($"flow {flowName} is invalid: {string.Join("; ", problems)}");
        var options = new RunOptions { Quiet = true, NoScreenshots = true, ReportPath = Path.Combine(ReportDir(), $"flow-{flowName}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json") };
        foreach (var (k, v) in vars) options.VarOverrides[k] = v;
        CheckVarOverrides(options.VarOverrides.Keys, [scenario], $"flow {flowName}");
        var report = await new ScenarioRunner(backend, scenario, path, options, output).Run(Flows.FlowContext.Ct);
        Directory.CreateDirectory(Path.GetDirectoryName(options.ReportPath)!);
        await File.WriteAllTextAsync(options.ReportPath, report.ToJsonString(Json.Pretty));
        fr.ReportPath = options.ReportPath;
        var result = (string?) report["result"] ?? "error";
        var steps = report["steps"] as JsonArray ?? [];
        var bad = steps.OfType<JsonObject>().FirstOrDefault(x => (string?) x["status"] is "failed" or "error");
        fr.Evidence = bad != null ? $"step '{Flows.Hx.Trunc((string?) bad["name"], 60)}': {Flows.Hx.Trunc((string?) bad["message"], 120)}" : $"{steps.Count(x => (string?) x?["status"] == "passed")} steps passed";
        if (bad != null) fr.Issues.Add(fr.Evidence);
        return result;
    }

    private static async Task<int> MapCommand(Args a) {
        await using var backend = await Backend(a, allowInProcess: false);
        var name = a.Positional.FirstOrDefault();
        if (name == null) {
            var connected = (await backend.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().ToList();
            if (connected.Count != 1) {
                throw new CliError(connected.Count == 0 ? "No game instance connected" : $"Several instances connected ({string.Join(", ", connected)}); name one");
            }

            name = connected[0];
        }

        var json = a.Flag("json");
        var args = new JsonObject { ["format"] = json ? "json" : "grid" };
        if (a.Flag("rle")) args["rle"] = true;
        if (a.Flag("no-rle")) args["rle"] = false;
        if (a.Flag("full")) args["full"] = true;
        foreach (var key in new[] { "cell", "width", "height", "radius", "scale" }) {
            if (a.Option(key) is { } v && double.TryParse(v, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var d)) args[key] = d;
        }

        var resp = await backend.Call(name, "scene/map", args, 60000);
        if ((bool?) resp["ok"] != true) {
            Console.Error.WriteLine($"error: {resp["error"]?.ToJsonString(Json.Compact)}");
            return 1;
        }

        var r = (JsonObject) resp["result"]!;
        var text = json ? r.ToJsonString(Json.Compact) + "\n" : MapText(r);
        Console.Write(text);
        Console.Error.WriteLine(TextTokenLine(text.Length));
        return 0;
    }

    internal static JsonObject TextOutputInfo(long chars) => new() {
        ["chars"] = chars, ["estTextTokens"] = (long) Math.Ceiling(chars / 3.5), ["formula"] = "chars/3.5 (estimate)"
    };

    /// <summary>Rough text-token estimate of printed output: characters / 3.5 (heuristic, not a tokenizer).</summary>
    internal static string TextTokenLine(long chars) =>
        $"Output: {chars} chars, est. text tokens ≈ {(long) Math.Ceiling(chars / 3.5)} (chars/3.5 estimate)";

    /// <summary>Human/LLM-friendly rendering of a grid map result.</summary>
    internal static string MapText(JsonObject r) {
        var sb = new System.Text.StringBuilder();
        var hero = r["hero"];
        sb.AppendLine($"scene {r["scene"]}  bounds {r["bounds"]?.ToJsonString(Json.Compact)}  hero {hero?["pos"]?.ToJsonString(Json.Compact)} " +
                      $"{hero?["state"]?.ToJsonString(Json.Compact)}  cell {r["cell"]}  origin(left,top) {r["origin"]?["left"]},{r["origin"]?["top"]}");
        if ((bool?) r["full"] == true) {
            // Whole room: grid with ruler, numbered gates / lettered enemies listed, then standable floors.
            sb.Append((string?) r["gridText"]);
            sb.AppendLine($"legend: {r["legend"]}; full map, scale {r["scale"]} units/cell, x = column*scale, y labels on the left" +
                          ((bool?) r["rle"] == true ? " (rows are run-length encoded: decode runs before counting columns; --no-rle for raw)" : ""));
            foreach (var m in (r["marks"] as JsonArray ?? [])) sb.AppendLine((string?) m);
            if (r["standable"] is JsonArray st && st.Count > 0) {
                sb.AppendLine("standable (x1..x2 @ y; hero/set {x, y, snapToFloor:true}):");
                sb.AppendLine("  " + string.Join("  ", st.OfType<JsonObject>().Select(o => $"{o["x1"]}..{o["x2"]}@{o["y"]}")));
            }

            return sb.ToString();
        }

        foreach (var row in (r["rows"] as JsonArray ?? [])) sb.AppendLine((string?) row);
        sb.AppendLine($"legend: {r["legend"]}");
        foreach (var t in (r["transitions"] as JsonArray ?? []).OfType<JsonObject>()) {
            sb.AppendLine($"gate {t["name"]} ({t["side"]}) at x {t["x"]}..{Add(t["x"], t["w"])} y {t["y"]}..{Add(t["y"], t["h"])} -> {t["targetScene"]}/{t["targetGate"]}{((bool?) t["door"] == true ? " door" : "")}");
        }

        return sb.ToString();
    }

    private static string Add(JsonNode? a, JsonNode? b) =>
        JsonPath.TryNumber(a, out var x) && JsonPath.TryNumber(b, out var y)
            ? Math.Round(x + y, 2).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "?";

    private static async Task<int> Status(Args a) {
        await using var backend = await Backend(a, allowInProcess: false);
        var names = a.Positional.Count > 0
            ? a.Positional.ToList()
            : (await backend.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().ToList();
        if (names.Count == 0) {
            Console.WriteLine("no instances connected");
            return 1;
        }

        var exit = 0;
        long chars = 0;
        // Build commits: this CLI, the daemon, and each plugin (hello); a mismatch means a stale install (package-test-kit.sh deploys both).
        var cli = SSMPTestHarness.Shared.BuildInfo.Commit;
        string? daemonCommit = null;
        if (backend is HttpBackend hb) {
            try { daemonCommit = (string?) (await hb.Health())["commit"] ?? "unknown (old daemon)"; } catch (Exception e) when (e is HubException or HttpRequestException) { }
        }

        var insts = await backend.Instances();
        Console.WriteLine($"build: cli {cli}, daemon {daemonCommit ?? "in-process"}");
        var bases = new HashSet<string>();
        foreach (var n in names) {
            var plug = (string?) insts.OfType<JsonObject>().FirstOrDefault(i => (string?) i["instance"] == n)?["hello"]?["harnessCommit"] ?? "unknown (old plugin)";
            bases.Add(SSMPTestHarness.Shared.BuildInfo.Base(plug));
            Console.WriteLine($"  {n}: plugin {plug}");
        }

        bases.Add(SSMPTestHarness.Shared.BuildInfo.Base(daemonCommit ?? cli));
        if (bases.Count > 1 || bases.Any(b => b.StartsWith("unknown"))) {
            Console.WriteLine("WARNING: harness build mismatch between daemon and plugin(s): redeploy (package-test-kit.sh deploys the CLI/daemon too) and restart the games");
        }

        foreach (var name in names) {
            var resp = await backend.Call(name, "status", null, 15000);
            if ((bool?) resp["ok"] != true) {
                Console.WriteLine($"{name}: error {resp["error"]?.ToJsonString(Json.Compact)}");
                exit = 1;
                continue;
            }

            var line = $"{name}: {StatusLine((JsonObject) resp["result"]!)}";
            chars += line.Length + 1;
            Console.WriteLine(line);
        }

        Console.Error.WriteLine(TextTokenLine(chars));
        return exit;
    }

    internal static string StatusLine(JsonObject r) {
        var parts = new List<string>();
        var game = r["game"];
        parts.Add((string?) game?["gameState"] ?? "?");
        var scene = (string?) game?["scene"] ?? (string?) game?["activeScene"];
        if (scene != null) parts.Add(scene);
        if ((string?) game?["gameState"] == "MAIN_MENU" && (string?) game?["menuState"] is { } menu) parts.Add($"menu={menu}");
        if ((bool?) game?["paused"] == true) parts.Add("paused");
        if (r["hero"] is JsonObject hero) {
            var pos = hero["position"];
            var hp = hero["health"] != null ? $" hp {hero["health"]}/{hero["maxHealth"]}" : "";
            parts.Add($"hero ({Num(pos?["x"])},{Num(pos?["y"])}){hp}{((bool?) hero["dead"] == true ? " DEAD" : "")}" +
                      $"{((bool?) hero["atBench"] == true ? " atBench" : "")}" +
                      $"{((bool?) hero["acceptingInput"] == false && (bool?) hero["atBench"] != true ? " noInput" : "")}" +
                      $"{((bool?) r["harness"]?["god"] == true ? " god" : "")}");
        }

        if (r["harness"] is JsonObject hs && (hs["eventsSuppressed"] is { } sup && (long?) sup > 0 || (long?) hs["eventsDropped"] > 0)) {
            parts.Add($"events suppressed {hs["eventsSuppressed"]} dropped {hs["eventsDropped"]}");
        }

        if (r["ssmp"] is JsonObject ssmp) {
            if ((bool?) ssmp["present"] != true) {
                parts.Add("ssmp absent");
            } else {
                var s = (bool?) ssmp["connected"] == true ? $"ssmp connected as {ssmp["username"]} ({ssmp["playerCount"]} others)" : "ssmp offline";
                if ((bool?) ssmp["hostingServer"] == true) s += " hosting";
                if ((bool?) ssmp["isSceneHost"] == true) s += " sceneHost";
                if ((bool?) ssmp["multiplayerMenuOpen"] == true) s += " mpMenu";
                parts.Add(s);
                if ((string?) ssmp["saveFolder"] is { } folder) parts.Add($"saves={folder}");
            }
        }

        return string.Join(" | ", parts);
    }

    private static string Num(JsonNode? n) =>
        n != null && JsonPath.TryNumber(n, out var d) ? d.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "?";

    private static async Task<int> Instances(Args a) {
        await using var backend = await Backend(a, allowInProcess: false);
        Console.WriteLine((await backend.Instances()).ToJsonString(Json.Pretty));
        return 0;
    }

    private static async Task<int> Events(Args a) {
        await using var backend = await Backend(a, allowInProcess: false);
        // Without --since: the newest {limit} events (tail); --follow then continues from there.
        var since = long.TryParse(a.Option("since"), out var s) ? s : -1;
        // Default: the newest 40 events, each line cut at 240 chars, plus a one-line summary (counts by kind/name) on stderr.
        // --limit N, --all (limit 5000), --full (no cut), --summary (only the summary), --kind K (filter), --json (raw).
        var limit = int.TryParse(a.Option("limit"), out var l) ? l : a.Flag("all") ? 5000 : 40;
        var follow = a.Flag("follow");
        var full = a.Flag("full") || a.Flag("json");
        do {
            var resp = await backend.Events(a.Option("source"), since, limit, a.Option("kind"), a.Flag("all-processes"));
            var evs = ((JsonArray) resp["events"]!).OfType<JsonObject>().ToList();
            // Nothing in the daemon's store for a kind/name filter: ask the instance's own ring buffer (plugin `events`), which also holds events the daemon store never received or already dropped.
            if (evs.Count == 0 && a.Option("kind") is { } fallbackKind && a.Option("source") is { } fallbackSource && fallbackSource != "*") {
                try {
                    var pr = await backend.Call(fallbackSource, "events", new JsonObject { ["kind"] = fallbackKind, ["limit"] = limit }, 20000);
                    if (pr["result"]?["events"] is JsonArray pe && pe.Count > 0) {
                        evs = pe.OfType<JsonObject>().Select(x => { var c = (JsonObject) x.DeepClone(); c["source"] ??= fallbackSource; return c; }).ToList();
                        Console.Error.WriteLine($"(daemon store had none: {evs.Count} event(s) from {fallbackSource}'s plugin ring buffer)");
                    }
                } catch (Exception e) when (e is HttpRequestException or HubException or CliError) {
                    // instance gone: the daemon answer (empty) stands
                }
            }

            if (!follow || a.Flag("summary")) {
                var top = evs.GroupBy(e => $"{e["kind"]}{((string?) e["name"] is { } nn ? " " + nn : "")}").OrderByDescending(g => g.Count()).Take(8).Select(g => $"{g.Key} x{g.Count()}");
                Console.Error.WriteLine($"({evs.Count} event(s), seq {evs.FirstOrDefault()?["seq"]}..{evs.LastOrDefault()?["seq"]}; {string.Join(", ", top)}{(evs.Count >= limit ? $"; limit {limit} reached: older ones omitted, use --limit N / --all / --since SEQ / --kind K" : "")})");
            }

            if (a.Flag("summary")) { since = (long?) resp["lastSeq"] ?? since; if (follow) await Task.Delay(500); continue; }
            foreach (var e in evs) {
                if (a.Flag("json")) {
                    Console.WriteLine(e.ToJsonString(Json.Compact));
                    continue;
                }

                // "#seq source/pid8 kind name  {rest}" in daemon receive order.
                var pid = (string?) e["processId"];
                var head = $"#{e["seq"]} {e["source"]}{(pid != null ? "/" + pid[..Math.Min(8, pid.Length)] : "")} {e["kind"]}" +
                           ((string?) e["name"] is { } n ? " " + n : "");
                var rest = (JsonObject) e.DeepClone();
                foreach (var k in new[] { "seq", "source", "processId", "kind", "name", "receivedAt", "sourceTime" }) rest.Remove(k);
                var line = $"{head}  {rest.ToJsonString(Json.Compact)}";
                Console.WriteLine(!full && line.Length > 240 ? line[..237] + "..." : line);
            }

            if (!follow && (string?) resp["processId"] is { } current && a.Option("source") != null) {
                Console.Error.WriteLine($"(events of the current process {current} only; --all-processes for history)");
            }
            since = (long?) resp["lastSeq"] ?? since;
            if (follow) await Task.Delay(500);
        } while (follow);

        return 0;
    }

    private static async Task<int> SsmpServer(Args a) {
        var action = a.Positional.FirstOrDefault() ?? "status";
        await using var backend = await Backend(a, allowInProcess: false);
        var args = new JsonObject();
        if (a.Option("path") is { } p) args["path"] = p;
        if (int.TryParse(a.Option("port"), out var port)) args["port"] = port;
        if (action == "input") args["line"] = a.Positional.ElementAtOrDefault(1) ?? throw new UsageException("input needs a LINE");
        var resp = await backend.SsmpServer(action, args);
        Console.WriteLine(resp.ToJsonString(Json.Pretty));
        return 0;
    }

    private static int LauncherTokenCommand(Args a) {
        var existed = File.Exists(LauncherTokenStore.FilePath);
        Console.WriteLine(LauncherTokenStore.GetOrCreate(a.Flag("regenerate")));
        Console.Error.WriteLine(existed && !a.Flag("regenerate")
            ? $"(launcher token from {LauncherTokenStore.FilePath}; the daemon picks changes up within seconds)"
            : $"(new launcher token written to {LauncherTokenStore.FilePath}; the daemon picks it up within seconds; put it into launcher.conf on the PC)");
        return 0;
    }

    private static int RecordTokenCommand(Args a) {
        if (a.Flag("off")) {
            File.Delete(RecordIngest.TokenFile);
            Console.WriteLine("live upload of play test recordings is off");
            return 0;
        }

        Console.WriteLine(RecordIngest.CreateToken(a.Flag("regenerate")));
        Console.Error.WriteLine($"(record-only token in {RecordIngest.TokenFile}; it allows uploading recordings and nothing else)");
        return 0;
    }

    private static int TokenCommand(Args a) {
        if (a.Flag("regenerate")) TokenStore.Regenerate();
        Console.WriteLine(TokenStore.Get(null));
        return 0;
    }
}

public sealed class UsageException(string message) : Exception(message);

/// <summary>Passes output through and counts the characters written (for the text-token estimate).</summary>
public sealed class CountingWriter(TextWriter inner) : TextWriter {
    public long Chars { get; private set; }
    public override System.Text.Encoding Encoding => inner.Encoding;

    public override void Write(char value) {
        Chars++;
        inner.Write(value);
    }

    public override void Write(string? value) {
        Chars += value?.Length ?? 0;
        inner.Write(value);
    }

    public override void WriteLine(string? value) {
        Chars += (value?.Length ?? 0) + 1;
        inner.WriteLine(value);
    }

    public override void Flush() => inner.Flush();
}

/// <summary>A user-facing error that is not about command-line syntax (printed without the usage text).</summary>
public sealed class CliError(string message) : Exception(message);

/// <summary>Shared secret storage: HARNESS_TOKEN env, --token, or ~/.config/ssmp-test-harness/token (created 0600).</summary>
public static class TokenStore {
    public static string FilePath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "ssmp-test-harness", "token");

    public static string Get(string? explicitToken) {
        if (!string.IsNullOrWhiteSpace(explicitToken)) return explicitToken.Trim();
        var env = Environment.GetEnvironmentVariable("HARNESS_TOKEN");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        if (File.Exists(FilePath)) {
            var t = File.ReadAllText(FilePath).Trim();
            if (t.Length > 0) return t;
        }

        return Regenerate();
    }

    public static string Regenerate() {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, token + "\n");
        if (!OperatingSystem.IsWindows()) {
            File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return token;
    }
}

/// <summary>Tiny argument parser: positionals, --key value, --key=value, repeated options, flags.</summary>
public sealed class Args {
    private static readonly HashSet<string> FlagNames = ["include-no-arena", "no-daemon", "verbose", "follow", "regenerate", "expand", "no-screenshots", "json", "all-processes", "rle", "no-rle", "full", "resume", "retry-failed", "stop", "dry-run", "force", "only-registered", "skip-boss", "no-bringup", "include-session", "include-slow", "clear", "hide", "show", "include-guesses", "dlc-only", "no-dlc", "no-minibosses", "reset-encountered", "reset-baseline", "all", "analyse", "stay", "no-ledger", "no-skip-up", "allow-pc-restart", "no-batch", "summary", "no-activation", "restart", "refresh", "wait", "ignore-prefer-scene-host", "start-only", "no-restore", "no-shard-check", "no-world", "no-events", "quiet", "with-dead", "invulnerable", "no-teleport", "no-wander", "sound", "record-only", "no-image", "importance", "no-timing", "no-log", "off", "flip"];
    private readonly List<(string key, string? value)> _options = [];
    public List<string> Positional { get; } = [];
    /// <summary>The arguments as given (gen-plan stores them so `session --tier` can regenerate the plan).</summary>
    public List<string> Raw { get; }

    public Args(IEnumerable<string> argv) {
        var list = argv.ToList();
        Raw = list.ToList();
        for (var i = 0; i < list.Count; i++) {
            var arg = list[i];
            if (!arg.StartsWith("--")) {
                Positional.Add(arg);
                continue;
            }

            var key = arg[2..];
            string? value = null;
            var eq = key.IndexOf('=');
            if (eq >= 0) {
                value = key[(eq + 1)..];
                key = key[..eq];
            } else if (!FlagNames.Contains(key) && !(key == "ledger" && (i + 1 >= list.Count || list[i + 1].StartsWith("--")))) {
                // --ledger is a path for gen-plan and session, a switch for the batches
                if (i + 1 >= list.Count) throw new UsageException($"--{key} needs a value");
                value = list[++i];
            }

            _options.Add((key, value));
        }
    }

    public string? Option(string key) => _options.LastOrDefault(o => o.key == key).value;
    public IEnumerable<string> Options(string key) => _options.Where(o => o.key == key && o.value != null).Select(o => o.value!);
    public bool Flag(string key) => _options.Any(o => o.key == key);
    public IEnumerable<string> OptionNames => _options.Select(o => o.key);
}
