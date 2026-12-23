using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarnessCli.Client;
using HarnessCli.Daemon;
using HarnessCli.Scenario;

namespace HarnessCli.Flows;

/// <summary>
/// `harness session plan.json`: an ordered list of flow / command / checkpoint steps with vars, a resumable state file,
/// per-step timeouts, an auto-recovery hook (/unstick, to-main-menu + the plan's rebring steps, else the instance is marked
/// dead and the others carry on), save-integrity checkpoints and a compact final report (.md + .json).
/// Steps with "pool": NAME are taken from a shared queue by the pool's units (e.g. instance pairs) and run concurrently;
/// a dead unit's remaining work goes to the other units.
/// </summary>
internal sealed class Session {
    // --- plan -------------------------------------------------------------------------------------------------------
    private JsonObject _plan = null!;
    private readonly Dictionary<string, string> _vars = new(StringComparer.Ordinal);
    private IHarnessBackend _backend = null!;
    private TextWriter _out = null!;
    private string _statePath = "", _reportBase = "", _uniqueReportBase = "";
    private JsonObject _state = null!;
    private readonly object _lock = new();
    private readonly HashSet<string> _dead = new(StringComparer.OrdinalIgnoreCase);
    private int _defaultTimeoutMs = 10 * 60 * 1000;
    private bool _recoverDefault = true;
    private int _checkpointEvery;
    private int _executed;
    private bool _abort;
    private int _exitCode;
    private int _index, _total;
    private readonly Stopwatch _runSw = Stopwatch.StartNew();
    private int _finishedRun;
    private string _planName = "";
    private readonly SemaphoreSlim _checkpointGate = new(1, 1);
    private bool _retryFailed;
    private HashSet<string>? _only;
    private readonly HashSet<string> _forceAlways = new(StringComparer.Ordinal);
    // results ledger (null with --no-ledger / dry run) and what this session recorded
    private LedgerStore? _ledger;
    private Provenance _prov = new(null, null, null, null);
    private bool _noSkipUp;
    private bool _allowPcRestart;
    private string _daemonUrl = "";
    private readonly Dictionary<string, List<string>> _unitSteps = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unitDone = new(StringComparer.Ordinal);
    /// <summary>Steps whose flow keeps its own per-item state (census): --retry-failed re-runs them even when finished, so they retry their failed items.</summary>
    private readonly HashSet<string> _itemRetrySteps = new();

    private static readonly HashSet<string> Terminal = ["pass", "fail", "timeout", "error", "skipped-dead", "skipped-abort", "skipped-group"];

    public static async Task<int> Command(Args a) {
        if (a.Positional.Count != 1) throw new UsageException("session needs exactly one plan file");
        var s = new Session();
        await using var backend = await ProgramBackend(a);
        return await s.Run(backend, a, Console.Out);
    }

    private static async Task<IHarnessBackend> ProgramBackend(Args a) {
        var url = a.Option("daemon") ?? Environment.GetEnvironmentVariable("HARNESS_DAEMON") ?? $"http://{Program.DefaultListen}";
        if (!a.Flag("no-daemon") && await HttpBackend.IsAlive(url)) return new SaveAlertBackend(RecipeBackend.Wrap(new SlotLockBackend(new HttpBackend(url))));
        if (a.Flag("dry-run")) return new HttpBackend(url);
        throw new HubException(0, "no_daemon", $"No daemon reachable at {url} (start one with 'harness serve')");
    }

    internal async Task<int> Run(IHarnessBackend backend, Args a, TextWriter output) {
        _backend = backend;
        _out = output;
        var planPath = a.Positional[0];
        // A bare plan name also resolves through the override dir (~/.local/share/ssmp-harness/plans) and the shipped plans/.
        if (!File.Exists(planPath) && Overrides.Find("plans", planPath.EndsWith(".json") ? planPath : planPath + ".json", [Path.Combine(AppContext.BaseDirectory, "plans"), "plans"]) is { } found) planPath = found;
        var text = File.ReadAllText(planPath);
        _plan = JsonNode.Parse(text, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                ?? throw new UsageException("plan must be a JSON object");
        if (a.Option("tier") is { } tierOpt) {
            // Regenerate the plan for another tier from the arguments gen-plan stored in it (the batches depend on what is selected).
            if (_plan["generator"] is not JsonObject gen) throw new UsageException("--tier needs a plan made by `harness gen-plan` (this plan has no generator); regenerate it with gen-plan --tier " + tierOpt);
            var argv = (gen["argv"] as JsonArray ?? []).Select(x => x!.ToString()).ToList();
            argv.Add("--tier"); argv.Add(tierOpt);
            if (a.Option("pairs") is { } po) { argv.Add("--pairs"); argv.Add(po); }
            _plan = PlanGen.Build(new Args(argv));
        }

        var name = (string?) _plan["name"] ?? Path.GetFileNameWithoutExtension(planPath);
        foreach (var (k, v) in _plan["vars"] as JsonObject ?? new JsonObject()) _vars[k] = Str(v);
        foreach (var kv in a.Options("var")) {
            var i = kv.IndexOf('=');
            if (i <= 0) throw new UsageException($"--var expects key=value, got '{kv}'");
            _vars[kv[..i]] = kv[(i + 1)..];
        }

        if (a.Option("pairs") is { } pairsOpt) {
            // Override the plan's pool of pairs (--pairs pc-a:pc-a-2,pc-a-3:pc-a-4).
            _plan["pools"] ??= new JsonObject();
            _plan["pools"]!["pairs"] = new JsonArray(Pairs.Parse(pairsOpt).Select(p => (JsonNode) new JsonObject {
                ["name"] = p.name, ["vars"] = new JsonObject { ["hostInstance"] = p.host, ["clientInstance"] = p.client }, ["instances"] = new JsonArray(JsonValue.Create(p.host), JsonValue.Create(p.client))
            }).ToArray());
        }

        var defaults = _plan["defaults"] as JsonObject;
        _defaultTimeoutMs = (int?) defaults?["timeoutMs"] ?? _defaultTimeoutMs;
        _recoverDefault = (bool?) defaults?["recover"] ?? true;
        _checkpointEvery = (int?) defaults?["checkpointEvery"] ?? 0;
        _retryFailed = a.Flag("retry-failed");
        if (a.Option("only") is { } only) _only = only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        var steps = (_plan["steps"] as JsonArray ?? throw new UsageException("plan has no steps")).OfType<JsonObject>().ToList();
        var seenIds = new HashSet<string>();
        for (var i = 0; i < steps.Count; i++) {
            steps[i]["id"] ??= $"s{i + 1}";
            if (!seenIds.Add((string) steps[i]["id"]!)) throw new UsageException($"duplicate step id '{steps[i]["id"]}'");
            Validate(steps[i]);
        }

        foreach (var st0 in steps) if ((string?) st0["flow"] == "census") _itemRetrySteps.Add((string) st0["id"]!);
        FlowContext.ForceRecover = ForceRecover;
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), "sessions");
        Directory.CreateDirectory(dir);
        _statePath = a.Option("state") ?? Path.Combine(dir, $"{name}.state.json");
        _reportBase = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_statePath))!, $"{name}.report");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_plan["steps"]!.ToJsonString()))).ToLowerInvariant()[..12];
        if (a.Flag("dry-run")) {
            foreach (var st in steps) _out.WriteLine($"{st["id"],-22} {Describe(st)}");
            _out.WriteLine($"{steps.Count} step(s), plan {hash}");
            return 0;
        }

        if (SaveAlert.Active) throw new SaveAlertException(SaveAlert.Message());

        // One live session per state file: two sessions sharing an --out dir (same plan name) would overwrite each other's state and report.
        using var stateLock = StateLock.Acquire(_statePath);

        _noSkipUp = a.Flag("no-skip-up");
        _allowPcRestart = a.Flag("allow-pc-restart");
        _daemonUrl = Program.DaemonUrl(a);
        if (!a.Flag("no-ledger")) {
            _ledger = LedgerStore.Open(a.Option("ledger"));
            string? plugin = null;
            try {
                var first = (_plan["instances"] as JsonArray)?.FirstOrDefault()?.ToString();
                plugin = (string?) (await backend.Instances()).OfType<JsonObject>().FirstOrDefault(i => (string?) i["instance"] == first)?["hello"]?["harnessCommit"];
            } catch (Exception e) when (e is HttpRequestException or HubException) {
                // no daemon info: provenance without the plugin commit
            }

            var (ssmpBuild, ssmpWarn) = await ResolveSsmpBuild(backend);
            if (ssmpWarn != null) output.WriteLine("WARNING: " + ssmpWarn);
            output.WriteLine($"SSMP build under test (from the running instances, not the repo checkout): {ssmpBuild}");
            _prov = new Provenance(ssmpBuild, SSMPTestHarness.Shared.BuildInfo.Commit, plugin, name + " " + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm"));
        }

        foreach (var st1 in steps) if ((string?) st1["ledgerUnit"] is { } lu) { if (!_unitSteps.TryGetValue(lu, out var l)) _unitSteps[lu] = l = []; l.Add((string) st1["id"]!); }
        if (_plan["tier"] is JsonObject tm) {
            output.WriteLine($"tier {tm["name"]}: {tm["selected"]} unit(s) to run, {tm["skipped"]} skipped; estimated {tm["estimateMinutes"]} min (a full run is about {tm["fullEstimateMinutes"]} min; skipping saves about {tm["skippedMinutes"]} min)" +
                             $"{(tm["byReason"] is JsonObject br && br.Count > 0 ? " [" + string.Join(", ", br.Select(kv => $"{kv.Value} {kv.Key}")) + "]" : "")}");
        }

        if (a.Flag("resume") && File.Exists(_statePath)) {
            _state = (JsonNode.Parse(File.ReadAllText(_statePath)) as JsonObject)!;
            if ((string?) _state["planHash"] != hash && !a.Flag("force")) throw new CliError($"state file {_statePath} belongs to a different plan version ({_state["planHash"]} vs {hash}); --force to resume anyway");
            foreach (var d in _state["dead"] as JsonArray ?? []) _dead.Add((string) d!);
            _out.WriteLine($"resuming {name}: {((JsonObject) _state["steps"]!).Count(kv => Terminal.Contains((string?) kv.Value?["status"] ?? ""))} step(s) already finished; dead instances: {(_dead.Count == 0 ? "none" : string.Join(",", _dead))}");
        } else {
            if (File.Exists(_statePath)) File.Move(_statePath, _statePath + ".bak", true);
            _state = new JsonObject { ["plan"] = name, ["planHash"] = hash, ["startedAt"] = DateTime.UtcNow.ToString("o"), ["vars"] = JsonSerializeVars(), ["dead"] = new JsonArray(), ["restores"] = new JsonArray(), ["steps"] = new JsonObject(), ["units"] = new JsonObject() };
        }

        _state["restores"] ??= new JsonArray();

        _state["units"] ??= new JsonObject();
        // Cumulative event counts at the start (kept across --resume); the report shows the difference to the counts at the end.
        if (_state["eventTallyStart"] == null && await SafeTally() is { } tallyStart) _state["eventTallyStart"] = tallyStart;
        _total = steps.Count;
        _planName = name;
        var sw = Stopwatch.StartNew();
        _runSw.Restart();
        using var all = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _abort = true; all.Cancel(); };
        var pools = _plan["pools"] as JsonObject ?? new JsonObject();
        var i2 = 0;
        while (i2 < steps.Count && !_abort) {
            var st = steps[i2];
            if ((string?) st["pool"] is { } pool) {
                var seg = new List<JsonObject>();
                while (i2 < steps.Count && (string?) steps[i2]["pool"] == pool) seg.Add(steps[i2++]);
                await RunPool(pool, pools[pool] as JsonArray ?? throw new UsageException($"pool '{pool}' not declared in plan.pools"), seg, all.Token);
            } else {
                await RunOne(st, null, all.Token);
                i2++;
            }

            if (_checkpointEvery > 0 && _executed >= _checkpointEvery && !_abort) await Checkpoint("periodic");
        }

        if ((bool?) _plan["defaults"]?["finalCheckpoint"] != false && !_abort && (steps.Any(s => (string?) s["checkpoint"] != null) || _checkpointEvery > 0) && !(steps[^1]["checkpoint"] != null && ((string?) steps[^1]["mode"] ?? "verify") == "verify")) await Checkpoint("final");
        _state["finishedAt"] = DateTime.UtcNow.ToString("o");
        if (await SafeTally() is { } tallyEnd) _state["eventTallyEnd"] = tallyEnd;
        Save();
        WriteReports(sw.Elapsed);
        var counts = Counts();
        _out.WriteLine($"session {name}: {counts}{(UnitsSummary() is { Length: > 0 } us2 ? "; " + us2 : "")}; report {_uniqueReportBase}.md (latest copy: {_reportBase}.md)");
        var gapsEnd = ComputeRestoreGaps();
        if (gapsEnd.Count > 0) _out.WriteLine($"RESTORES NOT DONE: {gapsEnd.Count} always-step(s) did not fully run: " + string.Join("; ", gapsEnd.OfType<JsonObject>().Select(g => $"{g["step"]} [{g["status"]}] not restored on {string.Join(",", (g["notRestoredOn"] as JsonArray ?? []).Select(x => (string?) x))}")) + $" (see {_uniqueReportBase}.md)");
        else _out.WriteLine("restores: all cleanup steps of started groups ran");
        OverlayLabel.Set(_backend, null, new JsonObject {
            ["title"] = name, ["phase"] = $"Session finished: {counts}", ["description"] = null, ["eta"] = null,
            ["progress"] = $"{_total}/{_total}", ["toast"] = $"Session {name} finished: {counts}", ["toastSeconds"] = 20
        });
        await OverlayLabel.Flush();
        if (SaveAlert.Active) {
            _out.WriteLine(SaveAlert.Message());
            return SaveAlert.ExitCode;
        }

        if (_exitCode == 3) return 3;
        return ((JsonObject) _state["steps"]!).Any(kv => (string?) kv.Value?["status"] is "fail" or "timeout" or "error") ? 1 : 0;
    }

    /// <summary>
    /// The SSMP commit the plan's instances run: the plugin's hello (AssemblyInformationalVersion), else the kit the daemon's launcher says is deployed for the
    /// instance's profile, else unknown. Never the repo HEAD (the checkout can be ahead of or unrelated to what was deployed).
    /// </summary>
    private async Task<(string Value, string? Warning)> ResolveSsmpBuild(IHarnessBackend backend) {
        var names = (_plan["instances"] as JsonArray)?.Select(n => n?.ToString()).OfType<string>().Distinct().ToList() ?? [];
        var per = new Dictionary<string, string?>();
        JsonArray hellos = [];
        try { hellos = await backend.Instances(); } catch (Exception e) when (e is HttpRequestException or HubException) { /* unknown below */ }
        if (names.Count == 0) names = hellos.OfType<JsonObject>().Select(i => (string?) i["instance"]).OfType<string>().ToList();
        foreach (var n in names) per[n] = SsmpBuild.CommitOf((string?) hellos.OfType<JsonObject>().FirstOrDefault(i => (string?) i["instance"] == n)?["hello"]?["ssmpInformationalVersion"]);
        if (per.Values.Any(v => v == null) && backend is HarnessCli.Client.HttpBackend) { // (in-process/fake backends: no launcher to ask)
            try {
                using var client = new PcClient(_daemonUrl);
                foreach (var l in ((JsonArray) (await client.Get("api/launcher"))["launchers"]!).OfType<JsonObject>()) {
                    var plugins = (l["status"]?["plugins"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                    var insts = (l["status"]?["instances"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                    foreach (var n in names.Where(n => per[n] == null)) {
                        var inst = insts.FirstOrDefault(i => string.Equals((string?) i["name"], n, StringComparison.OrdinalIgnoreCase));
                        if (inst == null) continue;
                        var prof = (string?) inst["profile"];
                        var plug = plugins.FirstOrDefault(p => string.Equals((string?) p["profile"], prof, StringComparison.OrdinalIgnoreCase)) ?? (plugins.Count == 1 ? plugins[0] : null);
                        per[n] = SsmpBuild.CommitOfKit((string?) plug?["kit"]);
                    }
                }
            } catch (Exception e) when (e is HttpRequestException or HubException or CliError or InvalidCastException or NullReferenceException) {
                // no launcher info: the instances stay unknown
            }
        }

        return SsmpBuild.Combine(per);
    }

    private JsonObject JsonSerializeVars() {
        var o = new JsonObject();
        foreach (var (k, v) in _vars) o[k] = v;
        return o;
    }

    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString() ?? "";

    private static void Validate(JsonObject st) {
        var kinds = new[] { "flow", "call", "checkpoint", "sleep" }.Count(k => st.ContainsKey(k));
        if (kinds != 1) throw new UsageException($"step '{st["id"]}': exactly one of flow/call/checkpoint/sleep is required");
    }

    private static string Describe(JsonObject st) =>
        st["flow"] != null ? $"flow {st["flow"]}{(st["pool"] != null ? $" [pool {st["pool"]}]" : "")} {Brief(st["vars"])}" :
        st["call"] != null ? $"call {st["call"]?["instance"]} {st["call"]?["command"]}" :
        st["checkpoint"] != null ? $"checkpoint {st["checkpoint"]}" : $"sleep {st["sleep"]}";

    private static string Brief(JsonNode? vars) => vars is JsonObject o ? string.Join(" ", o.Take(4).Select(kv => $"{kv.Key}={Hx.Trunc(Str(kv.Value), 24)}")) : "";

    // --- state ------------------------------------------------------------------------------------------------------
    private JsonObject StepState(string id) {
        lock (_lock) {
            var steps = (JsonObject) _state["steps"]!;
            if (steps[id] is not JsonObject o) steps[id] = o = new JsonObject();
            return o;
        }
    }

    private void Save() {
        lock (_lock) {
            _state["updatedAt"] = DateTime.UtcNow.ToString("o");
            _state["dead"] = new JsonArray(_dead.Select(d => (JsonNode) JsonValue.Create(d)!).ToArray());
            Hx.WriteAtomic(_statePath, _state.ToJsonString(Json.Pretty));
        }
    }

    private bool Done(string id) {
        string? s;
        lock (_lock) s = (string?) (((JsonObject) _state["steps"]!)[id] as JsonObject)?["status"];
        if (s == null) return false;
        if (_retryFailed && (s is "fail" or "timeout" or "error" or "skipped-dead" or "skipped-abort" || (_itemRetrySteps.Contains(id) && s == "pass"))) return false;
        return Terminal.Contains(s);
    }

    private string Counts() {
        lock (_lock) {
            var g = ((JsonObject) _state["steps"]!).GroupBy(kv => (string?) kv.Value?["status"] ?? "?").OrderBy(x => x.Key).Select(x => $"{x.Count()} {x.Key}");
            return string.Join(", ", g);
        }
    }

    // --- interpolation ------------------------------------------------------------------------------------------------
    private static readonly Regex Ref = new(@"\$\{([A-Za-z0-9_.\-]+)\}");

    private JsonNode? Interp(JsonNode? n, Dictionary<string, string> local) {
        switch (n) {
            case JsonObject o: { var c = new JsonObject(); foreach (var (k, v) in o) c[k] = Interp(v, local); return c; }
            case JsonArray arr: return new JsonArray(arr.Select(x => Interp(x, local)).ToArray());
            case JsonValue v when v.TryGetValue<string>(out var s):
                return JsonValue.Create(Ref.Replace(s, m => local.TryGetValue(m.Groups[1].Value, out var x) ? x : _vars.TryGetValue(m.Groups[1].Value, out var y) ? y : m.Value));
            default: return n?.DeepClone();
        }
    }

    // --- running -----------------------------------------------------------------------------------------------------
    private sealed record Unit(string Name, Dictionary<string, string> Vars, List<string> Instances);

    private async Task RunPool(string pool, JsonArray unitsJson, List<JsonObject> seg, CancellationToken ct) {
        var units = unitsJson.OfType<JsonObject>().Select(u => {
            var v = new Dictionary<string, string>(StringComparer.Ordinal) { ["unit"] = (string?) u["name"] ?? "?" };
            foreach (var (k, x) in u["vars"] as JsonObject ?? new JsonObject()) v[k] = Str(x);
            var ins = (u["instances"] as JsonArray ?? []).Select(x => (string) x!).ToList();
            if (ins.Count == 0) ins = v.Where(kv => kv.Key.EndsWith("Instance")).Select(kv => kv.Value).ToList();
            return new Unit(v["unit"], v, ins);
        }).ToList();
        // Consecutive steps with the same "group" run together, in order, on one unit (e.g. boss-start, defeat, restore).
        var groups = new List<List<JsonObject>>();
        foreach (var s in seg) {
            if (groups.Count > 0 && s["group"] != null && Str(groups[^1][0]["group"]) == Str(s["group"])) groups[^1].Add(s);
            else groups.Add([s]);
        }

        var queue = new List<(List<JsonObject> steps, int attempt)>(groups.Where(g => g.Any(s => !Done((string) s["id"]!) && (_only == null || _only.Contains((string) s["id"]!)))).Select(g => (g, 0)));
        // A group that runs again (--only / --retry-failed on one of its steps) always runs its cleanup ("always") steps too, e.g. the boss restore
        // (god mode, flags): they are not skipped by --only and not by an earlier pass.
        foreach (var (g, _) in queue) foreach (var st in g.Where(x => (bool?) x["always"] == true)) _forceAlways.Add((string) st["id"]!);
        var workers = units.Select(u => Task.Run(async () => {
            while (!ct.IsCancellationRequested && !_abort) {
                if (u.Instances.Any(_dead.Contains)) return;
                (List<JsonObject> steps, int attempt) item;
                HashSet<string> myKeys;
                // "exclusive": [...] on a step = resources (scenes) its group needs alone: two units never run groups with overlapping keys at once
                // (two pairs in the same boss scene fight over the scene host). An item whose keys are busy is skipped; if all are busy the unit waits.
                while (true) {
                    var picked = false;
                    var anyEligible = false;
                    item = default;
                    myKeys = [];
                    lock (_lock) {
                        if (queue.Count == 0) return;
                        for (var qi = 0; qi < queue.Count; qi++) {
                            if (!UnitAllowed(queue[qi].steps, u.Name, u.Vars.GetValueOrDefault("hostInstance"))) continue;
                            anyEligible = true;
                            var keys = ExclusiveKeys(queue[qi].steps);
                            if (keys.Overlaps(_activeKeys)) continue;
                            item = queue[qi];
                            queue.RemoveAt(qi);
                            myKeys = keys;
                            _activeKeys.UnionWith(keys);
                            picked = true;
                            break;
                        }
                    }

                    if (picked) break;
                    // nothing in the queue is meant for this unit ("units": [...] on a step): it is done (the leftovers are reported when no unit can take them)
                    if (!anyEligible) return;
                    if (ct.IsCancellationRequested || _abort) return;
                    await Task.Delay(2000, CancellationToken.None);
                }

                try {
                var failedEarlier = false;
                var infra = false;
                foreach (var step in item.steps) {
                    // The unit lost an instance: the rest of the group is not run, but its "always" (restore) steps still run on the live instances.
                    if (infra && (bool?) step["always"] != true) continue;
                    if (failedEarlier && (bool?) step["always"] != true) {
                        Finish(step, u, "skipped-group", 0, "an earlier step of its group failed", [], null, null);
                        continue;
                    }

                    var lost = await RunOne(step, u, ct);
                    infra |= lost;
                    string? stt;
                    lock (_lock) stt = (string?) StepState((string) step["id"]!)["status"];
                    if (stt is "fail" or "timeout" or "error") failedEarlier = true;
                }

                if (infra && item.attempt < 2) {
                    // The unit lost an instance while running this group: another unit may still be able to do it.
                    foreach (var step in item.steps) {
                        var ss = StepState((string) step["id"]!);
                        lock (_lock) {
                            // a restore step that already ran (on the live instances) keeps its result; it runs again on the unit that retries the group
                            if ((bool?) step["always"] == true && (string?) ss["status"] == "pass") _forceAlways.Add((string) step["id"]!);
                            else ss["status"] = "requeued";
                        }
                    }
                    lock (_lock) queue.Add((item.steps, item.attempt + 1));
                }
                } finally {
                    lock (_lock) _activeKeys.ExceptWith(myKeys);
                }
            }
        }, ct)).ToList();
        await Task.WhenAll(workers);
        while (queue.Count > 0) {
            var (steps, _) = queue[0];
            queue.RemoveAt(0);
            foreach (var s in steps) if (!Done((string) s["id"]!)) Finish(s, null, "skipped-dead", 0, "no live unit left", [], null, null);
        }
    }

    private readonly HashSet<string> _activeKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A step's "units": ["A"] restricts its group to those pool units (e.g. the pair whose scene-host save satisfies the arena); none = any unit.</summary>
    internal static bool UnitAllowed(IEnumerable<JsonObject> steps, string unit, string? hostInstance = null) {
        foreach (var st in steps) if (st["units"] is JsonArray { Count: > 0 } arr && !arr.Any(x => string.Equals(x?.ToString(), unit, StringComparison.OrdinalIgnoreCase) || (hostInstance != null && string.Equals(x?.ToString(), hostInstance, StringComparison.OrdinalIgnoreCase)))) return false;
        return true;
    }

    internal static HashSet<string> ExclusiveKeys(IEnumerable<JsonObject> steps) {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in steps) if (st["exclusive"] is JsonArray arr) foreach (var k in arr) if (k?.ToString() is { Length: > 0 } ks) set.Add(ks);
        return set;
    }

    /// <summary>Runs one step; true when the step failed because the unit died (the caller may requeue it).</summary>
    private async Task<bool> RunOne(JsonObject raw, Unit? unit, CancellationToken ct) {
        var id = (string) raw["id"]!;
        bool forced;
        lock (_lock) forced = _forceAlways.Contains(id);
        if (!forced && (Done(id) || (_only != null && !_only.Contains(id)))) return false;
        if (SaveAlert.Active) {
            // Stop here; the steps stay unrun, so --resume after `saves ack` picks them up
            if (!_abort) _out.WriteLine($"{id}: session stopped. {SaveAlert.Message()}");
            _abort = true;
            return false;
        }

        var local = unit?.Vars ?? new Dictionary<string, string>();
        var step = (JsonObject) Interp(raw, local)!;
        var instances = InstancesOf(step, unit);
        var always = (bool?) raw["always"] == true;
        var partialLost = new List<string>();
        if (always) {
            // A restore step is judged by its OWN instances, not by the unit's: it runs on whichever of them are still alive.
            var own = OwnInstances(step);
            if (own.Any(_dead.Contains)) {
                var (re, ranOn, lost) = ReshapeAlways(step, _dead.Contains);
                if (re == null) {
                    Finish(raw, unit, "skipped-dead", 0, $"instance(s) dead: {string.Join(",", lost)}", [], null, null);
                    NoteRestore(raw, unit, "skipped-dead", [], lost, $"{string.Join(",", lost)} dead");
                    return false;
                }

                step = re;
                partialLost = lost;
                _out.WriteLine($"       {id}: restore reshaped to the live instance(s) {string.Join(",", ranOn)} ({string.Join(",", lost)} dead)");
            }

            instances = InstancesOf(step, unit).Where(x => !_dead.Contains(x)).ToList();
        } else if (instances.Where(_dead.Contains).ToList() is { Count: > 0 } deadIns) {
            Finish(raw, unit, "skipped-dead", 0, $"instance(s) dead: {string.Join(",", deadIns)}", [], null, null);
            return false;
        }

        var timeoutMs = (int?) step["timeoutMs"] ?? _defaultTimeoutMs;
        var recover = partialLost.Count > 0 ? false : (bool?) step["recover"] ?? _recoverDefault;
        var sw = Stopwatch.StartNew();
        if ((bool?) step["skipIfUp"] == true && !_noSkipUp && await AlreadyUp(step) is { } upNote) {
            // Reuse the joined session: no main-menu round trip, no re-join (--no-skip-up forces the bring-up).
            Finish(raw, unit, "pass", sw.ElapsedMilliseconds, upNote, [], null, null);
            AfterAlways(raw, unit, step, partialLost);
            lock (_lock) _executed++;
            return false;
        }

        var st = StepState(id);
        lock (_lock) {
            st["status"] = "running";
            st["startedAt"] = DateTime.UtcNow.ToString("o");
            st["unit"] = unit?.Name;
        }

        Save();
        LabelStep(raw, step, unit, instances);
        for (var attempt = 0; ; attempt++) {
            var (status, fr) = await Execute(step, local, timeoutMs, ct);
            if (status == "pass" || !recover || instances.Count == 0) {
                Finish(raw, unit, status, sw.ElapsedMilliseconds, fr.Evidence, fr.Issues, fr.ReportPath, fr.Metrics, attempt, fr.Units);
                AfterAlways(raw, unit, step, partialLost);
                lock (_lock) _executed++;
                return false;
            }

            var rec = await Recover(instances, unit?.Vars, id);
            var nowDead = instances.Where(_dead.Contains).ToList();
            if (nowDead.Count > 0) {
                fr.Issues.Add($"recovery: instance(s) {string.Join(",", nowDead)} marked dead");
                Finish(raw, unit, status, sw.ElapsedMilliseconds, fr.Evidence, fr.Issues, fr.ReportPath, fr.Metrics, attempt, fr.Units);
                AfterAlways(raw, unit, step, partialLost);
                lock (_lock) _executed++;
                return true;
            }

            if (attempt >= ((int?) step["retries"] ?? 1) || !rec) {
                Finish(raw, unit, status, sw.ElapsedMilliseconds, fr.Evidence, fr.Issues, fr.ReportPath, fr.Metrics, attempt, fr.Units);
                AfterAlways(raw, unit, step, partialLost);
                lock (_lock) _executed++;
                return false;
            }

            _out.WriteLine($"       {id}: recovered, retrying once");
        }
    }

    /// <summary>A host/join bring-up step whose instance is already in gameplay with SSMP connected (hosting, for the host): the note to report, else null.</summary>
    private async Task<string?> AlreadyUp(JsonObject step) {
        try {
            var inst = (string?) step["instance"];
            if (string.IsNullOrEmpty(inst)) return null;
            if (await Health(inst) != null) return null;
            var st = await Hx.Call(_backend, inst, "ssmp/status", null, 10000);
            if (!Hx.Ok(st) || (bool?) Hx.R(st)?["connected"] != true) return null;
            if ((string?) step["flow"] == "host" && (bool?) Hx.R(st)?["hostingServer"] != true) return null;
            return $"already up ({inst} {((string?) step["flow"] == "host" ? "hosting" : "connected")}): bring-up skipped";
        } catch (Exception e) when (e is HttpRequestException or HubException or OperationCanceledException) {
            return null;
        }
    }

    /// <summary>Updates the in-game overlay of the step's instances (all instances for global steps): plan name, step, i/n, ETA from the average step time.</summary>
    private void LabelStep(JsonObject raw, JsonObject step, Unit? unit, List<string> instances) {
        try {
            int done;
            lock (_lock) done = ((JsonObject) _state["steps"]!).Count(kv => Terminal.Contains((string?) kv.Value?["status"] ?? ""));
            var remaining = Math.Max(0, _total - done);
            var id = (string) raw["id"]!;
            var nm = (string?) step["name"];
            var args = new JsonObject {
                ["title"] = _planName,
                ["phase"] = (unit != null ? $"[{unit.Name}] " : "") + (nm != null && nm != id ? $"{id}: {nm}" : id),
                ["description"] = Hx.Trunc((string?) step["description"] ?? Describe(step), 160),
                ["progress"] = $"{Math.Min(done + 1, _total)}/{_total}"
            };
            if (_finishedRun > 0) args["eta"] = OverlayLabel.Eta(_runSw.Elapsed.TotalSeconds / _finishedRun * remaining);
            OverlayLabel.Set(_backend, instances, args);
        } catch {
            // overlay is best effort
        }
    }

    // --- restore ("always") steps on a unit that lost an instance ----------------------------------------------------

    /// <summary>The instances a step names itself (instance, instances, call.instance, flow vars hostInstance/clientInstance/thirdInstance/otherInstance); not the unit's.</summary>
    internal static List<string> OwnInstances(JsonObject step) {
        var r = new List<string>();
        if (step["instance"] is { } i) r.Add(Str(i));
        if (step["instances"] is JsonObject m) r.AddRange(m.Select(kv => Str(kv.Value)));
        if (step["call"] is JsonObject c && c["instance"] != null) r.Add(Str(c["instance"]));
        if (step["flow"] != null && step["vars"] is JsonObject v) {
            foreach (var (k, x) in v) if (k is "hostInstance" or "clientInstance" or "thirdInstance" or "otherInstance") r.Add(Str(x));
        }

        return r.Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly string[] OtherInstanceVars = ["otherInstance", "clientInstance", "thirdInstance", "hostInstance"];

    /// <summary>
    /// Reshapes an (interpolated) restore step so it runs on the instances that are still alive. Returns step null when nothing can be run
    /// (all own instances dead, or a call/other step on a dead instance); lost = the dead own instances; ranOn = the live ones the reshaped step uses.
    /// Flow step: a dead `instance` is replaced by the first live other instance (that var is blanked when it is otherInstance), dead
    /// host/client/third/other vars are blanked, a dead `vars.admin` becomes the (new) `instance`.
    /// </summary>
    internal static (JsonObject? step, List<string> ranOn, List<string> lost) ReshapeAlways(JsonObject step, Func<string, bool> dead) {
        var own = OwnInstances(step);
        var lost = own.Where(dead).ToList();
        var alive = own.Where(x => !dead(x)).ToList();
        if (lost.Count == 0) return ((JsonObject) step.DeepClone(), own, lost);
        if (alive.Count == 0 || step["flow"] == null || step["vars"] is not JsonObject) return (null, [], lost);
        var copy = (JsonObject) step.DeepClone();
        var vars = (JsonObject) copy["vars"]!;
        var inst = copy["instance"] is { } ci ? Str(ci) : "";
        if (inst.Length > 0 && dead(inst)) {
            string? moved = null;
            foreach (var k in OtherInstanceVars) {
                var cand = vars[k] is { } cv ? Str(cv) : "";
                if (cand.Length == 0 || dead(cand) || string.Equals(cand, inst, StringComparison.OrdinalIgnoreCase)) continue;
                moved = cand;
                if (k == "otherInstance") vars[k] = "";
                break;
            }

            if (moved == null) return (null, [], lost);
            copy["instance"] = moved;
            inst = moved;
        }

        foreach (var k in OtherInstanceVars) if (vars[k] is { } v && Str(v) is { Length: > 0 } sv && dead(sv)) vars[k] = "";
        if (vars["admin"] is { } av && Str(av) is { Length: > 0 } sa && dead(sa)) vars["admin"] = inst;
        return (copy, OwnInstances(copy), lost);
    }

    private void AfterAlways(JsonObject raw, Unit? unit, JsonObject step, List<string> lost) {
        if ((bool?) raw["always"] != true) return;
        if (lost.Count > 0) NoteRestore(raw, unit, "pass-partial", OwnInstances(step), lost, $"{string.Join(",", lost)} dead; ran on the live instance(s) only");
        else lock (_lock) { if (_state["restores"] is JsonArray a) for (var i = a.Count - 1; i >= 0; i--) if ((string?) a[i]?["step"] == (string?) raw["id"]) a.RemoveAt(i); Save(); }
    }

    private void NoteRestore(JsonObject raw, Unit? unit, string status, List<string> ranOn, List<string> notRestored, string reason) {
        lock (_lock) {
            var a = _state["restores"] as JsonArray ?? new JsonArray();
            _state["restores"] = a;
            for (var i = a.Count - 1; i >= 0; i--) if ((string?) a[i]?["step"] == (string?) raw["id"]) a.RemoveAt(i);
            a.Add(RestoreEntry((string) raw["id"]!, (string?) raw["group"], unit?.Name, status, ranOn, notRestored, reason));
        }

        Save();
    }

    internal static JsonObject RestoreEntry(string step, string? group, string? unit, string status, IEnumerable<string> ranOn, IEnumerable<string> notRestored, string reason) => new() {
        ["step"] = step, ["group"] = group, ["unit"] = unit, ["status"] = status,
        ["ranOn"] = new JsonArray(ranOn.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()),
        ["notRestoredOn"] = new JsonArray(notRestored.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()),
        ["reason"] = reason, ["time"] = DateTime.UtcNow.ToString("o")
    };

    /// <summary>Restores that did not (fully) happen: the persisted entries plus every "always" step of a started group whose final status is not pass.</summary>
    internal static JsonArray RestoreGaps(JsonArray planSteps, JsonObject stateSteps, JsonArray? restores) {
        var gaps = new JsonArray();
        var seen = new HashSet<string>();
        foreach (var r in restores?.OfType<JsonObject>() ?? []) {
            gaps.Add(r.DeepClone());
            seen.Add((string?) r["step"] ?? "");
        }

        bool Started(JsonObject o) {
            var status = (string?) o["status"] ?? "";
            if (status is "" or "pending") return false;
            // skipped without ever having run (no live unit left, earlier abort) = the group never started
            return !(status is "skipped-dead" or "skipped-abort" or "skipped-group") || o["startedAt"] != null;
        }

        var started = new HashSet<string>();
        foreach (var ps in planSteps.OfType<JsonObject>()) {
            if ((bool?) ps["always"] == true || ps["group"] is not { } g) continue;
            if (stateSteps[(string) ps["id"]!] is JsonObject so && Started(so)) started.Add(Str(g));
        }

        foreach (var ps in planSteps.OfType<JsonObject>()) {
            if ((bool?) ps["always"] != true || ps["group"] is not { } g || !started.Contains(Str(g))) continue;
            var id = (string) ps["id"]!;
            if (seen.Contains(id)) continue;
            var so = stateSteps[id] as JsonObject;
            var status = (string?) so?["status"] ?? "";
            if (status == "pass") continue;
            if (status is "" or "pending") status = "not-run";
            var ev = (string?) so?["evidence"];
            gaps.Add(RestoreEntry(id, Str(g), (string?) so?["unit"], status, [], [], status == "not-run" ? "never ran" : ev is { Length: > 0 } ? Hx.Trunc(ev, 160) : status));
        }

        return gaps;
    }

    private JsonArray ComputeRestoreGaps() {
        lock (_lock) return RestoreGaps(_plan["steps"] as JsonArray ?? [], (JsonObject) _state["steps"]!, _state["restores"] as JsonArray);
    }

    private List<string> InstancesOf(JsonObject step, Unit? unit) {
        var r = new List<string>();
        if (step["instance"] is { } i) r.Add(Str(i));
        if (step["instances"] is JsonObject m) r.AddRange(m.Select(kv => Str(kv.Value)));
        if (step["call"] is JsonObject c && c["instance"] != null) r.Add(Str(c["instance"]));
        if (step["flow"] != null && step["vars"] is JsonObject v) {
            foreach (var (k, x) in v) if (k is "hostInstance" or "clientInstance" or "thirdInstance" or "otherInstance") { var s = Str(x); if (s.Length > 0) r.Add(s); }
        }

        if (unit != null) r.AddRange(unit.Instances);
        if (step["needs"] is JsonArray n) r.AddRange(n.Select(Str));
        return r.Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<(string status, FlowResult fr)> Execute(JsonObject step, Dictionary<string, string> local, int timeoutMs, CancellationToken ct) {
        var fr = new FlowResult();
        FlowContext.Current = fr;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        FlowContext.Ct = cts.Token;
        var log = new StringWriter();
        try {
            var run = ExecuteCore(step, log, timeoutMs);
            var winner = await Task.WhenAny(run, Task.Delay(timeoutMs + 30000, ct));
            if (winner != run) { cts.Cancel(); fr.Issues.Add($"step did not stop {timeoutMs / 1000 + 30} s after its start (abandoned)"); return ("timeout", fr); }
            var ok = await run;
            if (fr.Evidence.Length == 0) fr.Evidence = ok ? "ok" : Hx.Trunc(LastLine(log.ToString()), 120);
            return (ok ? "pass" : "fail", fr);
        } catch (OperationCanceledException) {
            fr.Issues.Add($"timeout after {timeoutMs / 1000} s");
            if (fr.Evidence.Length == 0) fr.Evidence = "timeout";
            return ("timeout", fr);
        } catch (Exception e) when (e is CliError or UsageException or HubException or HttpRequestException or System.Text.Json.JsonException or IOException or ScenarioException) {
            fr.Issues.Add(e.Message);
            fr.Evidence = Hx.Trunc(e.Message, 160);
            return ("error", fr);
        }
    }

    private static string LastLine(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";

    private async Task<bool> ExecuteCore(JsonObject step, TextWriter log, int timeoutMs) {
        if (step["sleep"] != null) { await Task.Delay((int) step["sleep"]!, FlowContext.Ct); return true; }
        if (step["checkpoint"] != null) return await RunCheckpointStep(step, log);
        if (step["call"] is JsonObject call) {
            var inst = Str(call["instance"]);
            var r = await Hx.Call(_backend, inst, Str(call["command"]), call["args"] as JsonObject, (int?) call["timeoutMs"] ?? Math.Min(timeoutMs, 120000));
            var fr = FlowContext.Result;
            if (!Hx.Ok(r) && (bool?) step["allowError"] != true) { fr.Evidence = Hx.Err(r); fr.Issues.Add($"{inst} {call["command"]}: {Hx.Err(r)}"); return false; }
            var bad = 0;
            foreach (var e in (step["expect"] as JsonArray ?? []).OfType<JsonObject>()) {
                var o = Assertions.Evaluate(r, e);
                if (!o.Pass) { bad++; fr.Issues.Add($"{o.Description} (actual {Hx.Trunc(o.Actual?.ToJsonString(Json.Compact), 80)})"); }
            }

            fr.Evidence = bad == 0 ? $"{call["command"]} ok" : $"{bad} assertion(s) failed";
            if (Str(call["save"]).Length > 0) _vars[Str(call["save"])] = Str(Hx.R(r));
            return bad == 0;
        }

        var name = Str(step["flow"]);
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in step["vars"] as JsonObject ?? new JsonObject()) vars[k] = Str(v);
        if (_retryFailed && name == "census") vars["retryFailed"] = "true"; // re-run the failed scenes of the finished census
        var instances = new JsonObject();
        if (step["instance"] != null) instances["game"] = Str(step["instance"]);
        foreach (var (k, v) in step["instances"] as JsonObject ?? new JsonObject()) instances[k] = Str(v);
        var result = await Program.RunFlowAny(_backend, name, vars, instances, log, timeoutMs);
        if (result != "passed" && FlowContext.Result.Issues.Count == 0) FlowContext.Result.Issues.Add(Hx.Trunc(LastLine(log.ToString()), 160));
        return result == "passed";
    }

    // --- checkpoints -------------------------------------------------------------------------------------------------
    private async Task<bool> RunCheckpointStep(JsonObject step, TextWriter log) {
        var mode = (string?) step["mode"] ?? "verify";
        var instance = (string?) step["instance"] ?? _vars.GetValueOrDefault("checkpointInstance") ?? (_plan["instances"] as JsonArray)?.FirstOrDefault()?.ToString() ?? (await Hx.Connected(_backend)).FirstOrDefault() ?? "";
        var r = await Program.RunFlowAny(_backend, "save-integrity", new Dictionary<string, string> { ["mode"] = mode }, new JsonObject { ["game"] = instance }, log, 180000);
        var fr = FlowContext.Result;
        fr.Evidence = r == "passed" ? $"save-integrity {mode} ok" : $"save-integrity {mode} FAILED: {Hx.Trunc(LastLine(log.ToString()), 120)}";
        if (r != "passed") { fr.Issues.Add(fr.Evidence); if (mode == "verify" && ((bool?) _plan["defaults"]?["abortOnSaveChange"] ?? true)) { _exitCode = 3; _abort = true; } }
        return r == "passed";
    }

    private async Task Checkpoint(string why) {
        await _checkpointGate.WaitAsync();
        try {
            if (_executed < _checkpointEvery && why == "periodic") return;
            _executed = 0;
            var id = $"checkpoint-{why}-{DateTime.UtcNow:HHmmss}";
            var step = new JsonObject { ["id"] = id, ["checkpoint"] = "save-integrity" };
            await RunOne(step, null, CancellationToken.None);
        } finally { _checkpointGate.Release(); }
    }

    // --- recovery ----------------------------------------------------------------------------------------------------
    private readonly Dictionary<string, int> _recoveries = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxRecoveriesPerInstance = 4;

    /// <summary>
    /// Per involved instance: healthy? else /unstick, then the GENTLE way out of a hang (ssmp/disconnect + game/force-menu reload=false, then the plan's rebring
    /// steps), only then the to-main-menu flow, else dead. An instance without a GameManager / not answering status is marked dead at once (session 16: a
    /// to-main-menu there ran Quit_To_Menu without a GameManager and produced 33k errors), and so is one that needed more than
    /// <see cref="MaxRecoveriesPerInstance"/> recoveries (no recovery storms). The hang scene is recorded in the report. True if something was fixed.
    /// </summary>
    private async Task<bool> Recover(List<string> instances, Dictionary<string, string>? unitVars, string? stepId = null) {
        var anyFixed = false;
        foreach (var i in instances.Where(i => !_dead.Contains(i))) {
            FlowContext.Ct = CancellationToken.None;
            var (h, scene, gameState) = await HealthDetail(i);
            if (h == null) continue;
            _out.WriteLine($"       recover {i}: {h}{(scene != null ? " in " + scene : "")}");
            if (gameState == null) {
                // One more look (a status call can time out while a scene loads); then give up on it instead of poking a game without a GameManager.
                await Task.Delay(5000);
                (h, scene, gameState) = await HealthDetail(i);
                if (h == null) continue;
                if (gameState == null) { NoteHang(i, scene, gameState, h, stepId, "dead (no GameManager / not answering status)"); MarkDead(i, $"{h}; no game state, not attempting menu recovery"); continue; }
            }

            var n = _recoveries[i] = _recoveries.GetValueOrDefault(i) + 1;
            if (n > MaxRecoveriesPerInstance) { NoteHang(i, scene, gameState, h, stepId, $"dead (recovery #{n})"); MarkDead(i, $"needed {n} recoveries in this session: unstable, not recovering again"); continue; }
            // A stalled clock (leaked TimeManager time control, timeScale ~3e-7) keeps the transition's fade timer from ever elapsing; /unstick does not touch it. No-op when the clock is fine.
            if (gameState is "EXITING_LEVEL" or "LOADING" or "ENTERING_LEVEL" && await ReleaseStalledTime(i)) {
                await Task.Delay(4000);
                if (await Health(i) == null) { _out.WriteLine($"       recover {i}: released the stalled game clock, transition finished"); NoteHang(i, scene, gameState, h, stepId, "fixed by time/release (stalled game clock)"); anyFixed = true; continue; }
            }

            await Hx.Call(_backend, i, "ssmp/command", new JsonObject { ["text"] = "/unstick" }, 10000);
            await Task.Delay(6000);
            if (await Health(i) == null) { _out.WriteLine($"       recover {i}: /unstick fixed it"); NoteHang(i, scene, gameState, h, stepId, "fixed by /unstick"); anyFixed = true; continue; }
            var ok = await ToMenuAndRebring(i, unitVars);
            NoteHang(i, scene, gameState, h, stepId, ok ? "recovered via force-menu/rebring" : "could not recover (instance marked dead)");
            if (ok) anyFixed = true;
        }

        return anyFixed;
    }

    /// <summary>time/release on the instance: true when it released a stalled game clock (Time.timeScale below 0.01 while a transition hangs).</summary>
    private async Task<bool> ReleaseStalledTime(string i) {
        var r = await Hx.Call(_backend, i, "time/release", null, 10000);
        if (!Hx.Ok(r)) return false;
        var released = (bool?) Hx.R(r)?["released"] == true;
        if (released) _out.WriteLine($"       recover {i}: game clock was stalled (timeScale {Hx.R(r)?["timeScaleBefore"]}), released the leaked time controls: {string.Join("; ", (Hx.R(r)?["steps"] as JsonArray ?? []).Select(x => x?.ToString()))}");
        return released;
    }

    /// <summary>Hang/recovery record for the report (scene it hung in, state, reason, step, outcome).</summary>
    private void NoteHang(string i, string? scene, string? gameState, string reason, string? stepId, string outcome) {
        lock (_lock) {
            var arr = _state["hangs"] as JsonArray ?? new JsonArray();
            arr.Add(new JsonObject { ["instance"] = i, ["scene"] = scene, ["gameState"] = gameState, ["reason"] = reason, ["step"] = stepId, ["outcome"] = outcome, ["at"] = DateTime.UtcNow.ToString("o") });
            _state["hangs"] = arr;
        }
    }

    /// <summary>The gentle way out of a stuck scene transition: leave the SSMP session, then game/force-menu with reload=false (no Menu_Title reload). True when at the main menu.</summary>
    private async Task<bool> GentleMenu(string i) {
        await Hx.Call(_backend, i, "ssmp/disconnect", new JsonObject { ["stopServer"] = true }, 15000);
        var fm = await Hx.Call(_backend, i, "game/force-menu", new JsonObject { ["save"] = false, ["reload"] = false, ["escalateMs"] = 20000 }, 70000);
        if ((bool?) Hx.R(fm)?["restartNeeded"] == true) { _out.WriteLine($"       recover {i}: game/force-menu says restartNeeded"); return false; }
        for (var t = 0; t < 20; t++) {
            var (_, _, st) = await HealthDetail(i);
            if (st == "MAIN_MENU") return true;
            await Task.Delay(1000);
        }

        return false;
    }

    /// <summary>Gentle menu recovery for a stuck transition (else the to-main-menu flow), then the plan's rebring steps; marks the instance dead when that fails. True if the instance is back.</summary>
    private async Task<bool> ToMenuAndRebring(string i, Dictionary<string, string>? unitVars) {
        FlowContext.Ct = CancellationToken.None;
        var fr = new FlowResult();
        FlowContext.Current = fr;
        var (reason, scene, state) = await HealthDetail(i);
        if (state == null) { MarkDead(i, $"{reason}; no game state: not attempting to-main-menu"); return false; }
        var atMenu = false;
        if (reason != null && reason.StartsWith("stuck", StringComparison.Ordinal)) {
            atMenu = await GentleMenu(i);
            _out.WriteLine($"       recover {i}: gentle path (ssmp/disconnect + force-menu reload=false) from {state}{(scene != null ? " in " + scene : "")}: {(atMenu ? "at the main menu" : "not at the menu")}");
            if (!atMenu) {
                var (_, _, st2) = await HealthDetail(i);
                if (st2 == null) { MarkDead(i, "no game state after force-menu"); return false; }
            }
        }

        if (!atMenu) {
            var r = "error";
            try { r = await Program.RunFlowAny(_backend, "to-main-menu", new Dictionary<string, string>(), new JsonObject { ["game"] = i }, TextWriter.Null, 180000); } catch (Exception e) when (e is CliError or HubException or HttpRequestException) { }
            if (r != "passed") {
                // s19: to-main-menu hung on an instance in Quit_To_Menu. Last resort (only with --allow-pc-restart): the PC launcher restarts the instance
                // (`harness pc restart <inst>`), then the rebring steps run. Always reported (hangs list + console).
                var (_, scene3, state3) = await HealthDetail(i);
                if (!_allowPcRestart || !await PcRestart(i)) {
                    NoteHang(i, scene3, state3, "to-main-menu failed", null, _allowPcRestart ? "pc restart failed (instance marked dead)" : "needs `harness pc restart " + i + "` (session flag --allow-pc-restart does it automatically)");
                    MarkDead(i, $"to-main-menu failed (state {state3 ?? "unknown"}); restartNeeded: harness pc restart {i}" + (_allowPcRestart ? " was tried and failed" : " (or run the session with --allow-pc-restart)"));
                    return false;
                }

                NoteHang(i, scene3, state3, "to-main-menu failed", null, "recovered via harness pc restart");
                atMenu = true;
            }
        }

        var rebring = (_plan["rebring"] as JsonObject)?[i] as JsonArray;
        foreach (var rs in (rebring ?? []).OfType<JsonObject>()) {
            var s = (JsonObject) Interp(rs, unitVars ?? new Dictionary<string, string>())!;
            var (stt, f2) = await Execute(s, unitVars ?? new Dictionary<string, string>(), (int?) s["timeoutMs"] ?? 600000, CancellationToken.None);
            if (stt != "pass") {
                _out.WriteLine($"       rebring {i}: {Describe(s)} -> {stt}: {f2.Evidence}");
                MarkDead(i, "rebring failed");
                return false;
            }
        }

        _out.WriteLine($"       recover {i}: back via {(atMenu ? "force-menu" : "to-main-menu")}{(rebring?.Count > 0 ? " + rebring" : "")}");
        return true;
    }

    /// <summary>`harness pc restart NAME` through the daemon's PC launcher; true when the instance is connected again.</summary>
    private async Task<bool> PcRestart(string instance) {
        try {
            _out.WriteLine($"       recover {instance}: to-main-menu failed; last resort: harness pc restart {instance}");
            using var client = new PcClient(_daemonUrl);
            var sw = new StringWriter();
            var rc = await Pc.Run(client, new Args(["restart", instance]), sw, sw);
            _out.WriteLine("       " + sw.ToString().Trim().Replace("\n", "\n       "));
            return rc == 0;
        } catch (Exception e) when (e is CliError or UsageException or HubException or HttpRequestException) {
            _out.WriteLine($"       pc restart {instance} failed: {e.Message}");
            return false;
        }
    }

    /// <summary>For flows running inside a session step (census load watchdog): force an instance back (to-main-menu + rebring), no health check first.</summary>
    private async Task<bool> ForceRecover(string instance) {
        if (_dead.Contains(instance)) return false;
        var ok = await ToMenuAndRebring(instance, null);
        Save();
        return ok;
    }

    private void MarkDead(string i, string why) {
        lock (_lock) _dead.Add(i);
        _out.WriteLine($"       instance {i} marked DEAD ({why}); continuing with the others");
        Save();
    }

    /// <summary>null = healthy (in gameplay, not in a transition, SSMP connected if it was); else a short reason.</summary>
    private async Task<string?> Health(string i) => (await HealthDetail(i)).reason;

    /// <summary>Health with the scene and game state (null state = the plugin did not answer or there is no GameManager).</summary>
    private async Task<(string? reason, string? scene, string? gameState)> HealthDetail(string i) {
        var st = await Hx.Call(_backend, i, "status", null, 15000);
        if (!Hx.Ok(st)) return ($"status failed ({Hx.Err(st)})", null, null);
        var g = Hx.R(st)?["game"];
        var gs = (string?) g?["gameState"];
        var scene = (string?) g?["scene"];
        if (string.IsNullOrEmpty(gs)) return ("no GameManager (status has no gameState)", scene, null);
        if ((bool?) g?["isInSceneTransition"] == true || gs is "EXITING_LEVEL" or "LOADING" or "ENTERING_LEVEL") return ($"stuck in {gs}/transition", scene, gs);
        if (gs == "MAIN_MENU") return ("at the main menu", scene, gs);
        var ssmp = Hx.R(st)?["ssmp"];
        if (ssmp?["present"] is JsonValue p && (bool?) p == true && (bool?) ssmp["connected"] != true) return ("SSMP not connected", scene, gs);
        return (null, scene, gs);
    }

    // --- results -----------------------------------------------------------------------------------------------------
    private void Finish(JsonObject raw, Unit? unit, string status, long ms, string? evidence, List<string> issues, string? report, JsonObject? metrics, int attempts = 0, List<UnitOutcome>? units = null) {
        var id = (string) raw["id"]!;
        var st = StepState(id);
        lock (_lock) {
            st["status"] = status;
            st["durationMs"] = ms;
            st["unit"] = unit?.Name;
            st["evidence"] = evidence;
            st["issues"] = new JsonArray(issues.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray());
            st["report"] = report;
            st["metrics"] = metrics?.DeepClone();
            st["attempts"] = attempts + 1;
            st["name"] = (string?) raw["name"] ?? id;
            st["what"] = Describe(raw);
            st["finishedAt"] = DateTime.UtcNow.ToString("o");
            _index++;
            _finishedRun++;
            var tag = status switch { "pass" => "PASS", "fail" => "FAIL", "timeout" => "TIME", "error" => "ERR ", _ => "SKIP" };
            var done = ((JsonObject) _state["steps"]!).Count(kv => Terminal.Contains((string?) kv.Value?["status"] ?? ""));
            _out.WriteLine($"[{done,3}/{_total}] {tag} {(unit != null ? unit.Name + " " : "")}{Hx.Trunc((string?) raw["name"] ?? id, 30),-30} {ms / 1000.0,5:0.0}s  {Hx.Trunc(evidence, 110)}");
            if (status is "fail" or "timeout" or "error") foreach (var iss in issues.Take(2)) _out.WriteLine($"           ! {Hx.Trunc(iss, 150)}");
            // Per-unit rows (entity types of a scene batch, ...): same row shape as one step per unit, printed and kept in the state/report.
            var rows = new JsonArray();
            foreach (var u in units ?? []) {
                if (u.RowId == null) continue;
                rows.Add(new JsonObject { ["id"] = u.RowId, ["unit"] = u.Id, ["name"] = u.Name, ["status"] = u.Pass ? "pass" : u.Verdict == "not-testable" ? "not-testable" : "fail", ["durationMs"] = u.DurationMs, ["evidence"] = u.Evidence,
                    ["issues"] = new JsonArray(u.Issues.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()), ["report"] = u.ReportPath, ["scene"] = u.Scene, ["details"] = u.Details?.DeepClone() });
                _out.WriteLine($"           {(u.Pass ? "PASS" : u.Verdict == "not-testable" ? "N/T " : "FAIL")} {Hx.Trunc(u.Evidence, 130)}");
                if (!u.Pass) foreach (var iss in u.Issues.Take(2)) _out.WriteLine($"             ! {Hx.Trunc(iss, 150)}");
            }

            st["rows"] = rows;
            if (status is "pass" or "fail") foreach (var u in units ?? []) NoteUnit(u.Id, u.Pass, u.DurationMs, u, raw);
            NoteStepUnit(raw);
        }

        Save();
    }

    /// <summary>A unit finished (call under _lock): remember it in the state and append it to the ledger.</summary>
    private void NoteUnit(string unitId, bool pass, long ms, UnitOutcome? outcome, JsonObject raw) {
        ((JsonObject) _state["units"]!)[unitId] = new JsonObject { ["pass"] = pass, ["durationMs"] = ms, ["verdict"] = outcome?.Verdict };
        if (_ledger == null) return;
        try {
            var reg = _ledger.Record(outcome ?? new UnitOutcome { Id = unitId, Name = unitId, Pass = pass, DurationMs = ms }, _prov);
            if (reg != null) {
                var arr = _state["regressions"] as JsonArray ?? new JsonArray();
                foreach (var old in arr.OfType<JsonObject>().Where(x => (string?) x["unit"] == unitId).ToList()) arr.Remove(old);
                arr.Add(reg);
                _state["regressions"] = arr;
                _out.WriteLine($"       REGRESSION {unitId}: passed at {reg["lastPassAt"]}, fails now (SSMP {reg["ssmp"]}, harness {reg["harness"]})");
            }
        } catch (Exception e) when (e is IOException or CliError or UnauthorizedAccessException) {
            _out.WriteLine($"       ledger: could not record {unitId}: {e.Message}");
        }
    }

    /// <summary>Steps tagged with "ledgerUnit" make one unit (e.g. a boss/killer group, the join check): recorded once all its steps are final.</summary>
    private void NoteStepUnit(JsonObject raw) {
        if ((string?) raw["ledgerUnit"] is not { } unit || _unitDone.Contains(unit) || !_unitSteps.TryGetValue(unit, out var ids)) return;
        var steps = (JsonObject) _state["steps"]!;
        string Status(string id) => (string?) (steps[id] as JsonObject)?["status"] ?? "";
        var counted = ids.Where(id => _plan["steps"] is JsonArray all && all.OfType<JsonObject>().FirstOrDefault(x => (string?) x["id"] == id) is { } d && (string?) d["ledgerRole"] != "cleanup").ToList();
        if (counted.Any(id => !Terminal.Contains(Status(id)))) return;
        _unitDone.Add(unit);
        if (counted.Any(id => Status(id) is "skipped-dead" or "skipped-abort")) return; // infrastructure, not a verdict on the product
        var bad = counted.Where(id => Status(id) != "pass").ToList();
        long ms = ids.Sum(id => (long?) Hx.Num((steps[id] as JsonObject)?["durationMs"]) ?? 0);
        var o = new UnitOutcome {
            Id = unit, Name = unit, Pass = bad.Count == 0, DurationMs = ms,
            Evidence = bad.Count == 0 ? $"{counted.Count} step(s) passed" : $"{bad[0]}: {(string?) (steps[bad[0]] as JsonObject)?["evidence"]}",
            Checks = new JsonArray(counted.Select(id => (JsonNode) new JsonObject { ["name"] = id, ["pass"] = Status(id) == "pass", ["skipped"] = false, ["detail"] = Hx.Trunc((string?) (steps[id] as JsonObject)?["evidence"], 160) }).ToArray())
        };
        foreach (var id in bad) foreach (var i in (steps[id] as JsonObject)?["issues"] as JsonArray ?? []) o.Issues.Add($"{id}: {i}");
        NoteUnit(unit, o.Pass, ms, o, raw);
    }

    private string UnitsSummary() {
        var units = (_state["units"] as JsonObject)?.Select(kv => (kv.Key, pass: (bool?) kv.Value?["pass"] == true, nt: (string?) kv.Value?["verdict"] == "not-testable")).ToList() ?? [];
        if (units.Count == 0 && _plan["tier"] == null) return "";
        var line = $"units: {units.Count} run, {units.Count(u => u.pass)} passed, {units.Count(u => !u.pass && !u.nt)} failed" + (units.Any(u => u.nt) ? $", {units.Count(u => u.nt)} not testable in this world state (not passes)" : "");
        if (_plan["tier"] is JsonObject tm) line += $"; tier {tm["name"]}: {tm["skipped"]} skipped (up to date), saves about {tm["skippedMinutes"]} min of about {tm["fullEstimateMinutes"]} min for a full run";
        return line;
    }

    /// <summary>Report path base unique per run: plan name + the run's start timestamp (kept across --resume), so reports never overwrite each other.</summary>
    private string UniqueReportBase() {
        var started = DateTime.TryParse((string?) _state["startedAt"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t.ToUniversalTime() : DateTime.UtcNow;
        return Path.Combine(Path.GetDirectoryName(_reportBase)!, $"{_planName}.{started:yyyyMMdd-HHmmss}.report");
    }

    /// <summary>Lock file next to the state file holding the owning pid; a second live session on the same state file is refused (stale locks of dead pids are taken over).</summary>
    private sealed class StateLock : IDisposable {
        private readonly string _path;
        private StateLock(string path) { _path = path; }

        public static StateLock Acquire(string statePath) {
            var path = statePath + ".lock";
            if (File.Exists(path)) {
                try {
                    var parts = File.ReadAllText(path).Split(' ', 2);
                    if (int.TryParse(parts[0], out var pid) && IsAlive(pid))
                        throw new CliError($"another session (pid {pid}) holds {path}: use a different --out/--state, or wait for it to finish");
                } catch (IOException) { /* unreadable lock: take over */ }
            }

            File.WriteAllText(path, $"{Environment.ProcessId} {DateTime.UtcNow:o}");
            return new StateLock(path);
        }

        private static bool IsAlive(int pid) {
            if (pid == Environment.ProcessId) return true;
            try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; } catch (ArgumentException) { return false; }
        }

        public void Dispose() { try { File.Delete(_path); } catch (IOException) { /* ignore */ } }
    }

    /// <summary>The daemon's cumulative event tally (null when the backend has none or fails: the report just leaves the section out).</summary>
    private async Task<JsonObject?> SafeTally() {
        try {
            var t = await _backend.EventTally();
            return t["sources"] is JsonObject { Count: > 0 } ? t : null;
        } catch (Exception e) when (e is HttpRequestException or HubException or CliError or TaskCanceledException) {
            return null;
        }
    }

    private void WriteReports(TimeSpan elapsed) {
        List<(string id, JsonObject st)> steps;
        lock (_lock) steps = ((JsonObject) _state["steps"]!).Select(kv => (id: kv.Key, st: (JsonObject) kv.Value!.DeepClone())).ToList();
        var fps = new Dictionary<string, List<double>>();
        foreach (var (_, st) in steps) {
            if (st["metrics"]?["fps"] is JsonObject f && (string?) st["unit"] is { } u) {
                foreach (var role in new[] { "host", "client" }) if (Hx.Num(f[role]) is { } v) { if (!fps.TryGetValue(u + ":" + role, out var l)) fps[u + ":" + role] = l = new(); l.Add(v); }
            }
        }

        var fpsJson = new JsonObject();
        foreach (var (k, l) in fps.OrderBy(x => x.Key)) fpsJson[k] = new JsonObject { ["avg"] = Math.Round(l.Average(), 1), ["min"] = l.Min(), ["samples"] = l.Count };
        var issues = new JsonArray();
        foreach (var (id, st) in steps) foreach (var i in st["issues"] as JsonArray ?? []) if ((string?) st["status"] != "pass") issues.Add(new JsonObject { ["step"] = id, ["issue"] = (string?) i });
        var json = new JsonObject {
            ["plan"] = _state["plan"]?.DeepClone(), ["startedAt"] = _state["startedAt"]?.DeepClone(), ["finishedAt"] = _state["finishedAt"]?.DeepClone(), ["elapsedSeconds"] = Math.Round(elapsed.TotalSeconds),
            ["summary"] = Counts(), ["dead"] = _state["dead"]?.DeepClone(), ["fpsPerUnit"] = fpsJson, ["issues"] = issues,
            ["steps"] = new JsonArray(steps.Select(s => (JsonNode) new JsonObject {
                ["id"] = s.id, ["name"] = s.st["name"]?.DeepClone(), ["status"] = s.st["status"]?.DeepClone(), ["unit"] = s.st["unit"]?.DeepClone(), ["durationMs"] = s.st["durationMs"]?.DeepClone(),
                ["evidence"] = s.st["evidence"]?.DeepClone(), ["issues"] = s.st["issues"]?.DeepClone(), ["report"] = s.st["report"]?.DeepClone(), ["rows"] = s.st["rows"]?.DeepClone()
            }).ToArray())
        };
        json["unitsSummary"] = UnitsSummary();
        json["regressions"] = _state["regressions"]?.DeepClone() ?? new JsonArray();
        json["hangs"] = _state["hangs"]?.DeepClone() ?? new JsonArray();
        var tallyDiff = _state["eventTallyEnd"] is JsonObject te ? HarnessCli.Daemon.EventTally.Diff(_state["eventTallyStart"] as JsonObject, te) : new JsonObject();
        json["eventCounts"] = tallyDiff;
        var gaps = ComputeRestoreGaps();
        json["restoreGaps"] = gaps.DeepClone();
        json["units"] = _state["units"]?.DeepClone();
        if (_plan["tier"] is JsonObject tm0) {
            var t2 = (JsonObject) tm0.DeepClone();
            t2.Remove("run"); t2.Remove("skippedUnits");
            json["tier"] = t2;
        }
        _uniqueReportBase = UniqueReportBase();
        Hx.WriteAtomic(_reportBase + ".json", json.ToJsonString(Json.Pretty));
        Hx.WriteAtomic(_uniqueReportBase + ".json", json.ToJsonString(Json.Pretty));
        var sb = new StringBuilder();
        sb.AppendLine($"# Session {_state["plan"]}");
        sb.AppendLine();
        sb.AppendLine("## Regressions");
        sb.AppendLine();
        var regs = (_state["regressions"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (regs.Count == 0) sb.AppendLine("None: no unit that passed before in the ledger fails now.");
        else {
            sb.AppendLine("Units that passed before (results ledger) and fail now, with the commit range since their last pass:");
            sb.AppendLine();
            sb.AppendLine("| Unit | Last pass | SSMP commits | Harness | Plugin | Now |");
            sb.AppendLine("| --- | --- | --- | --- | --- | --- |");
            foreach (var r in regs) sb.AppendLine($"| {Hx.Md((string?) r["unit"])} | {r["lastPassAt"]} | {Hx.Md((string?) r["ssmp"])} | {Hx.Md((string?) r["harness"])} | {Hx.Md((string?) r["plugin"])} | {Hx.Md((string?) r["evidence"])} |");
        }

        sb.AppendLine();
        if (_state["hangs"] is JsonArray { Count: > 0 } hangs) {
            sb.AppendLine("## Hangs and recoveries");
            sb.AppendLine();
            foreach (var h in hangs.OfType<JsonObject>()) sb.AppendLine($"- `{h["instance"]}` {h["reason"]} in scene **{h["scene"]}** (state {h["gameState"]}) during `{h["step"]}`: {h["outcome"]}");
            sb.AppendLine();
        }

        if (tallyDiff.Count > 0) {
            sb.AppendLine("## Events and errors seen in this session");
            sb.AppendLine();
            sb.AppendLine("Counts from the daemon (every event, also those the ring buffer has already dropped), by event name and by Error/Exception text (numbers normalised).");
            sb.AppendLine();
            foreach (var l in HarnessCli.Daemon.EventTally.Markdown(tallyDiff)) sb.AppendLine(l);
            sb.AppendLine();
        }

        sb.AppendLine("## Restores that did not happen");
        sb.AppendLine();
        if (gaps.Count == 0) sb.AppendLine("None.");
        else {
            sb.AppendLine("Cleanup (always) steps of started groups that did not fully run: the listed instances may still be in the state the test left them in (god mode, flags, boss state).");
            sb.AppendLine();
            foreach (var g in gaps.OfType<JsonObject>())
                sb.AppendLine($"- `{g["step"]}` (group {g["group"]}, unit {g["unit"]}): **{g["status"]}**, ran on [{string.Join(", ", (g["ranOn"] as JsonArray ?? []).Select(x => (string?) x))}], NOT restored on [{string.Join(", ", (g["notRestoredOn"] as JsonArray ?? []).Select(x => (string?) x))}]: {Hx.Md((string?) g["reason"])}");
        }

        sb.AppendLine();
        sb.AppendLine($"{_state["startedAt"]} - {_state["finishedAt"]} ({elapsed:hh\\:mm\\:ss}). Result: **{Counts()}**. Dead instances: {(_dead.Count == 0 ? "none" : string.Join(", ", _dead))}.");
        if (fpsJson.Count > 0) {
            sb.AppendLine();
            sb.AppendLine("Per-unit fps (perf.fpsAvg sampled during entity checks; compare units to see whether concurrent pairs overload the PC): " +
                          string.Join("; ", fpsJson.Select(kv => $"{kv.Key} avg {kv.Value!["avg"]} min {kv.Value["min"]} (n={kv.Value["samples"]})")));
        }

        if (UnitsSummary() is { Length: > 0 } us) { sb.AppendLine(); sb.AppendLine(us + "."); }
        sb.AppendLine();
        sb.AppendLine("| Step | Status | Unit | s | Evidence |");
        sb.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var (id, st) in steps) {
            sb.AppendLine($"| {Hx.Md(id)} | {st["status"]} | {st["unit"]} | {Hx.F((Hx.Num(st["durationMs"]) ?? 0) / 1000.0)} | {Hx.Md(Hx.Trunc((string?) st["evidence"], 160))} |");
            foreach (var r in st["rows"] as JsonArray ?? []) sb.AppendLine($"| {Hx.Md((string?) r?["id"])} | {r?["status"]} | {st["unit"]} | {Hx.F((Hx.Num(r?["durationMs"]) ?? 0) / 1000.0)} | {Hx.Md(Hx.Trunc((string?) r?["evidence"], 160))} |");
        }
        if (issues.Count > 0) {
            sb.AppendLine();
            sb.AppendLine("## Issues");
            sb.AppendLine();
            foreach (var i in issues.OfType<JsonObject>()) sb.AppendLine($"- `{i["step"]}`: {Hx.Md((string?) i["issue"])}");
        }

        Hx.WriteAtomic(_reportBase + ".md", sb.ToString());
        Hx.WriteAtomic(_uniqueReportBase + ".md", sb.ToString());
    }
}
