using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// `harness watch-sync --host A --client B`: while people play, compare what both games show and report what stays different. Strictly read-only (only the plugin commands
/// status, entities, arena/state, playerdata/get, scenedata/get and the daemon's event store are used). All decisions are in <see cref="WatchEngine"/>; this class fetches, prints and writes files.
/// </summary>
internal static class WatchSync {
    private const string Usage = "usage: harness watch-sync --host INSTANCE --client INSTANCE [--poll-sec 5] [--flag-poll-sec 30] [--for 2h] [--max-duty 1] [--out DIR] [--no-world] [--no-events] [--with-dead] [--quiet] [--verbose] [--fps-low 20] [--settle-sec 8] [--ssmp-repo DIR]";

    internal static string MarkDir() => Path.Combine(Program.ReportDir(), "watch-markers");

    internal static double ParseDuration(string? s) {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        s = s.Trim().ToLowerInvariant();
        var unit = s[^1];
        var num = char.IsDigit(unit) ? s : s[..^1];
        if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0) throw new UsageException($"--for: cannot read '{s}' (use 90m, 2h or 300s)");
        return unit switch { 'h' => v * 3600, 'm' => v * 60, _ => v };
    }

    public static async Task<int> Command(Args a) {
        var host = a.Option("host") ?? throw new UsageException(Usage);
        var client = a.Option("client") ?? throw new UsageException(Usage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        var cfg = new WatchConfig();
        if (double.TryParse(a.Option("poll-sec"), NumberStyles.Float, CultureInfo.InvariantCulture, out var ps) && ps >= 1) cfg.PollSec = ps;
        if (double.TryParse(a.Option("flag-poll-sec"), NumberStyles.Float, CultureInfo.InvariantCulture, out var fs) && fs >= 5) cfg.FlagPollSec = fs;
        if (double.TryParse(a.Option("fps-low"), NumberStyles.Float, CultureInfo.InvariantCulture, out var fl)) cfg.FpsLow = fl;
        if (double.TryParse(a.Option("settle-sec"), NumberStyles.Float, CultureInfo.InvariantCulture, out var se) && se >= 0) cfg.SettleSec = se;
        var duty = double.TryParse(a.Option("max-duty"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 1.0;
        cfg.GapSec = Math.Max(cfg.GapSec, 4 * Math.Max(cfg.PollSec, 15));
        var forSec = ParseDuration(a.Option("for"));
        var startUtc = DateTime.UtcNow;
        var runDir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"watch-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(MarkDir());

        await using var backend = await Program.BackendFor(a);
        var run = new Runner(backend, new WatchEngine(cfg, host, client), host, client, runDir, startUtc, duty, !a.Flag("no-world"), !a.Flag("no-events"), a.Flag("quiet"), a.Flag("verbose"), a.Option("ssmp-repo"), a.Flag("with-dead"));
        using var cts = new CancellationTokenSource();
        if (forSec > 0) cts.CancelAfter(TimeSpan.FromSeconds(forSec));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; run.StopReason ??= "stopped with Ctrl+C"; cts.Cancel(); };
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; run.StopReason ??= "stopped (SIGTERM)"; cts.Cancel(); });
        return await run.Run(cts.Token, forSec);
    }

    /// <summary>Runs the watch against any backend for a fixed time (selftest with a scripted fake game).</summary>
    internal static Task<int> RunForTest(IHarnessBackend backend, WatchConfig cfg, string host, string client, string runDir, double seconds, bool world = false) {
        Directory.CreateDirectory(runDir);
        var run = new Runner(backend, new WatchEngine(cfg, host, client), host, client, runDir, DateTime.UtcNow, 1.0, world, true, true, false, null);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        return run.Run(cts.Token, seconds);
    }

    /// <summary>`harness watch-mark "text"`: tells the running watch "something looked wrong now". Writes one small file; the watch saves the state of both games around that moment.</summary>
    public static int MarkCommand(Args a) {
        var text = string.Join(" ", a.Positional).Trim();
        if (text.Length == 0) text = "(no text)";
        var dir = MarkDir();
        Directory.CreateDirectory(dir);
        var now = DateTime.UtcNow;
        var file = Path.Combine(dir, $"mark-{now:yyyyMMdd-HHmmss-fff}.json");
        File.WriteAllText(file + ".tmp", new JsonObject { ["at"] = now.ToString("o"), ["text"] = text }.ToJsonString(Json.Compact));
        File.Move(file + ".tmp", file);
        var active = Path.Combine(dir, "active.json");
        string state = "no watch-sync seems to be running (the marker is kept and picked up if one starts within 5 minutes)";
        try {
            if (File.Exists(active) && JsonNode.Parse(File.ReadAllText(active)) is JsonObject o && DateTime.TryParse((string?) o["heartbeat"], null, DateTimeStyles.RoundtripKind, out var hb) && (DateTime.UtcNow - hb.ToUniversalTime()).TotalSeconds < 120)
                state = $"watch {o["host"]}/{o["client"]} is running (saves under {o["runDir"]}/marks)";
        } catch (Exception e) when (e is IOException or System.Text.Json.JsonException) {
            // unreadable active file: keep the default text
        }

        Console.WriteLine($"marked {now.ToLocalTime():HH:mm:ss}: {text}\n{state}");
        return 0;
    }

    private sealed class Runner(IHarnessBackend backend, WatchEngine engine, string host, string client, string runDir, DateTime startUtc, double dutyPct, bool world, bool events, bool quiet, bool verbose, string? repo, bool withDead = false) {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly CallStats _calls = new();
        private readonly List<MarkRecord> _marks = new();
        private readonly HashSet<string> _handledMarks = new(StringComparer.Ordinal);
        private readonly HashSet<string> _noCommand = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _eventSince = new(StringComparer.Ordinal);
        private readonly object _logLock = new();
        private StreamWriter? _log;
        private List<string> _worldNames = new();
        private Dictionary<string, HashSet<string>> _worldItems = new(StringComparer.Ordinal);
        private readonly List<(MarkRecord rec, string path, JsonObject doc)> _awaitingAfter = new();
        private int _markNo;
        public string? StopReason;
        private double Now => _sw.Elapsed.TotalSeconds;

        private void Say(Level level, string text, bool toLog = true) {
            var line = $"{DateTime.Now:HH:mm:ss}  {(level switch { Level.Certain => "CERTAIN", Level.Look => "look   ", _ => "       " })}  {text}";
            var isClear = text.StartsWith("cleared after", StringComparison.Ordinal);
            if (!quiet && (level >= Level.Look || verbose || !isClear)) Console.WriteLine(line);
            if (toLog) Log(new JsonObject { ["type"] = level >= Level.Look ? "finding" : "note", ["level"] = level.ToString(), ["text"] = text });
        }

        private void Log(JsonObject rec) {
            rec["t"] = Math.Round(Now, 1);
            rec["at"] = DateTime.UtcNow.ToString("o");
            lock (_logLock) {
                _log ??= new StreamWriter(new FileStream(Path.Combine(runDir, "watch.jsonl"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
                _log.WriteLine(rec.ToJsonString(Json.Compact));
            }
        }

        private void Notes(IEnumerable<Note> notes) { foreach (var n in notes) Say(n.Level, n.Text); }

        private async Task<(JsonObject resp, double ms)> Call(string inst, string cmd, JsonObject? args, int timeoutMs) {
            if (_noCommand.Contains(inst + " " + cmd)) return (Hx.Fail("unsupported", $"{cmd} is not available on {inst}"), 0);
            var sw = Stopwatch.StartNew();
            var r = await Hx.Call(backend, inst, cmd, args, timeoutMs);
            var ms = sw.Elapsed.TotalMilliseconds;
            if (Hx.Ok(r)) _calls.Add(cmd, ms);
            else {
                var code = (string?) r["error"]?["code"];
                if (code == "unknown_command") {
                    _noCommand.Add(inst + " " + cmd);
                    _calls.Unsupported[$"{cmd} on {inst}"] = "the plugin does not know this command";
                    Say(Level.Info, $"{inst}: command {cmd} is not available (old plugin?): that check is skipped");
                } else _calls.Failures++;
            }

            return (r, ms);
        }

        public async Task<int> Run(CancellationToken ct, double forSec) {
            FlowContext.Ct = ct;
            Directory.CreateDirectory(MarkDir());
            Console.WriteLine($"watch-sync: host {host}, client {client}, poll {engine.Cfg.PollSec:0.#} s, world flags every {engine.Cfg.FlagPollSec:0.#} s, duty cap {dutyPct:0.#} %{(forSec > 0 ? $", for {WatchSummary.Dur(forSec)}" : ", until Ctrl+C")}");
            Console.WriteLine($"watch-sync: read-only. Run folder {runDir}. Mark a moment with: harness watch-mark \"what looked wrong\"");
            LoadWorldModel();
            try {
                _eventSince[host] = _eventSince[client] = await backend.LatestEventSeq();
            } catch (Exception e) when (e is HttpRequestException or Daemon.HubException) {
                Console.WriteLine("watch-sync: daemon not reachable yet; will keep trying: " + e.Message);
            }

            Log(new JsonObject { ["type"] = "start", ["host"] = host, ["client"] = client, ["poll"] = engine.Cfg.PollSec, ["dutyPct"] = dutyPct });
            double nextEntities = 0, nextArena = 0, nextWorld = 0, nextSummary = 300, nextHeartbeat = 300, nextActive = 0;
            Gate lastGate = Gate.Down;
            var daemonDown = false;
            try {
                while (!ct.IsCancellationRequested) {
                    var cycleStart = Now;
                    try {
                        // 1. status of both games (cheap), in parallel
                        JsonArray inst;
                        try { inst = await backend.Instances(); if (daemonDown) { daemonDown = false; Say(Level.Info, "daemon reachable again"); } } catch (Exception e) when (e is HttpRequestException or Daemon.HubException) {
                            if (!daemonDown) Say(Level.Info, "daemon not reachable: " + e.Message + " (retrying)");
                            daemonDown = true;
                            await Delay(ct, 5);
                            continue;
                        }

                        var names = inst.Select(i => (string?) i?["instance"]).ToHashSet();
                        var sh = Status(host, names);
                        var sc = Status(client, names);
                        await Task.WhenAll(sh, sc);
                        var (so, hMs) = sh.Result;
                        var (co, cMs) = sc.Result;
                        Notes(engine.OnStatus(Now, so, co, hMs, cMs));
                        if (engine.Gate != lastGate) {
                            Say(Level.Info, StateLine(engine.Gate, so, co));
                            Log(new JsonObject { ["type"] = "state", ["gate"] = engine.Gate.ToString(), ["scene"] = engine.SceneNow, ["reason"] = engine.Together.Reason });
                            lastGate = engine.Gate;
                        }

                        // 2. events from both games (daemon store: no cost for the games)
                        if (events) await ReadEvents(names);

                        // 3. entities of both games, only when comparing makes sense, slower when the call is expensive
                        if (engine.WantEntities && Now >= nextEntities) {
                            var args = new JsonObject { ["includeInactive"] = false, ["includeDead"] = withDead };
                            var eh = Call(host, "entities", args, 20000);
                            var ec = Call(client, "entities", args.DeepClone().AsObject(), 20000);
                            await Task.WhenAll(eh, ec);
                            var ok = Hx.Ok(eh.Result.resp) && Hx.Ok(ec.Result.resp);
                            if (ok) Notes(engine.OnEntities(Now, (JsonObject?) Hx.R(eh.Result.resp), (JsonObject?) Hx.R(ec.Result.resp)));
                            var cost = Math.Max(eh.Result.ms, ec.Result.ms) / 1000.0;
                            nextEntities = Now + Math.Max(engine.Cfg.PollSec, cost / (dutyPct / 100.0));
                        }

                        // 3b. arenas (doors, battle progress, corpses): same pacing
                        if (engine.WantEntities && Now >= nextArena) {
                            var ah = Call(host, "arena/state", null, 20000);
                            var ac = Call(client, "arena/state", null, 20000);
                            await Task.WhenAll(ah, ac);
                            if (Hx.Ok(ah.Result.resp) && Hx.Ok(ac.Result.resp)) Notes(engine.OnArena(Now, (JsonObject?) Hx.R(ah.Result.resp), (JsonObject?) Hx.R(ac.Result.resp)));
                            nextArena = Now + Math.Max(engine.Cfg.PollSec, Math.Max(ah.Result.ms, ac.Result.ms) / 1000.0 / (dutyPct / 100.0));
                        }

                        // 4. world flags (slow) and right after a boss defeat
                        if (world && _worldNames.Count > 0 && engine.WantWorld(Now) && Now >= nextWorld) {
                            var cost = await WorldCheck();
                            nextWorld = Now + Math.Max(engine.Cfg.FlagPollSec, cost / (dutyPct / 100.0));
                        }

                        Notes(engine.Tick(Now));
                        await HandleMarkers(so, co);
                        FinishAfter();
                        if (Now >= nextActive) { WriteActive(); nextActive = Now + 10; }
                        if (Now >= nextSummary) { WriteSummary("running"); nextSummary = Now + 300; }
                        if (Now >= nextHeartbeat && !quiet) {
                            nextHeartbeat = Now + 300;
                            Console.WriteLine($"{DateTime.Now:HH:mm:ss}  ok       {Heartbeat()}");
                        }
                    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                        break;
                    } catch (Exception e) when (e is not OperationCanceledException) {
                        // the watch itself must never die of one bad sample
                        Say(Level.Info, "watch: sample skipped after an error: " + e.Message);
                    }

                    await Delay(ct, Math.Max(Math.Min(0.5, engine.Cfg.PollSec), engine.Cfg.PollSec - (Now - cycleStart)));
                }
            } finally {
                var reason = StopReason ?? (forSec > 0 ? "time limit reached" : "stopped");
                engine.Finish(Now);
                Log(new JsonObject { ["type"] = "stop", ["reason"] = reason });
                var (md, _) = WriteSummary(reason);
                try { File.Delete(Path.Combine(MarkDir(), "active.json")); } catch (IOException) { /* best effort */ }
                Console.WriteLine();
                Console.WriteLine(md.Split("## What was compared")[0].TrimEnd());
                Console.WriteLine();
                Console.WriteLine($"full report: {Path.Combine(runDir, "summary.md")}");
            }

            return 0;
        }

        private static async Task Delay(CancellationToken ct, double sec) {
            try { await Task.Delay(TimeSpan.FromSeconds(sec), ct); } catch (OperationCanceledException) { /* leaving */ }
        }

        private string StateLine(Gate g, StatusObs h, StatusObs c) => g switch {
            Gate.Ready => $"both in {engine.SceneNow}: comparing",
            Gate.Settling => $"both in {engine.SceneNow}: waiting {engine.Cfg.SettleSec:0} s for the scene to settle before comparing",
            Gate.Apart => $"not comparing: {engine.Together.Reason}",
            Gate.Busy => $"not comparing: {engine.Together.Reason}",
            _ => $"not comparing: {engine.Together.Reason}"
        };

        private string Heartbeat() =>
            $"{engine.Gate} {engine.SceneNow}; {WatchSummary.Dur(engine.TimeByGate.GetValueOrDefault(Gate.Ready))} compared, {engine.DistinctEntities.Count} enemies seen, {engine.OpenEpisodes.Count(e => e.Level >= Level.Look)} open problem(s), {engine.Transient().Values.Sum()} short difference(s) ignored; watching costs {(Now > 0 ? 100 * _calls.TotalSec / Now : 0):0.00} % of the time";

        private async Task<(StatusObs obs, double ms)> Status(string name, HashSet<string?> connected) {
            if (!connected.Contains(name)) return (StatusObs.Down("gone: not connected to the daemon"), 0);
            var (r, ms) = await Call(name, "status", null, 8000);
            return (StatusObs.From(r), ms);
        }

        private void LoadWorldModel() {
            if (!world) return;
            try {
                var path = WorldModel.DefaultPath(repo);
                if (!File.Exists(path)) { Say(Level.Info, $"world flag check skipped: {path} not found (--ssmp-repo DIR)"); return; }
                var model = WorldModel.Load(path, SaveClasses.Load(null, null), false);
                _worldNames = model.Keys.Where(k => k.Mode == "world" && !WorldModel.DriftKeys.Contains(k.Key) && !WorldDiff.NoisePd.IsMatch(k.Key)).Select(k => k.Key).ToList();
                foreach (var k in model.Keys.Where(k => k.Mode == "items" && k.Scene != null)) {
                    var parts = k.Key.Split('|');
                    if (parts.Length < 2) continue;
                    if (!_worldItems.TryGetValue(k.Scene!, out var set)) _worldItems[k.Scene!] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(parts[1]);
                }

                Say(Level.Info, $"world flags: comparing {_worldNames.Count} shared PlayerData keys and the shared scene items of the current scene (personal data is not compared)", toLog: false);
            } catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) {
                Say(Level.Info, "world flag check skipped: " + e.Message);
            }
        }

        private async Task<double> WorldCheck() {
            var args = new JsonObject { ["names"] = new JsonArray(_worldNames.Select(n => (JsonNode) JsonValue.Create(n)!).ToArray()) };
            var ph = Call(host, "playerdata/get", args, 20000);
            var pc = Call(client, "playerdata/get", args.DeepClone().AsObject(), 20000);
            await Task.WhenAll(ph, pc);
            var cost = Math.Max(ph.Result.ms, pc.Result.ms) / 1000.0;
            if (!Hx.Ok(ph.Result.resp) || !Hx.Ok(pc.Result.resp)) return cost;
            var scene = engine.Gate == Gate.Ready ? engine.SceneNow : null;
            Dictionary<string, string>? hi = null, ci = null;
            if (scene != null && _worldItems.TryGetValue(scene, out var ids)) {
                var sa = new JsonObject { ["scene"] = scene };
                var sh = Call(host, "scenedata/get", sa, 20000);
                var sc = Call(client, "scenedata/get", sa.DeepClone().AsObject(), 20000);
                await Task.WhenAll(sh, sc);
                cost += Math.Max(sh.Result.ms, sc.Result.ms) / 1000.0;
                if (Hx.Ok(sh.Result.resp) && Hx.Ok(sc.Result.resp)) { hi = Items(Hx.R(sh.Result.resp), ids); ci = Items(Hx.R(sc.Result.resp), ids); }
            }

            Notes(engine.OnWorld(Now, Values(Hx.R(ph.Result.resp)), Values(Hx.R(pc.Result.resp)), scene, hi, ci));
            return cost;
        }

        private static Dictionary<string, string> Values(JsonNode? r) {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in r?["values"] as JsonObject ?? new JsonObject()) d[k] = WatchCompare.ValueText(v);
            return d;
        }

        private static Dictionary<string, string> Items(JsonNode? r, HashSet<string> ids) {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var it in (r?["items"] as JsonArray ?? []).OfType<JsonObject>()) {
                var id = (string?) it["id"];
                if (id == null || !ids.Contains(id) || (bool?) it["semiPersistent"] == true) continue;
                d[$"{id}|{it["type"]}"] = WatchCompare.ValueText(it["value"]);
            }

            return d;
        }

        private async Task ReadEvents(HashSet<string?> connected) {
            var batch = new List<(double t, string inst, JsonObject evt)>();
            foreach (var inst in new[] { host, client }) {
                if (!connected.Contains(inst)) continue;
                try {
                    for (var round = 0; round < 5; round++) {
                        var resp = await backend.Events(inst, _eventSince.GetValueOrDefault(inst), 2000);
                        var list = (resp["events"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                        _eventSince[inst] = (long?) resp["lastSeq"] ?? _eventSince.GetValueOrDefault(inst);
                        foreach (var e in list) batch.Add((EventTime(e), inst, e));
                        if (list.Count < 2000) break;
                    }
                } catch (Exception e) when (e is HttpRequestException or Daemon.HubException or IOException) {
                    // the daemon store is momentarily unreachable: next poll
                }
            }

            foreach (var (t, inst, e) in batch.OrderBy(x => x.t)) Notes(engine.OnEvent(t, inst, e));
            // events that arrived before the first status (gate Down) are counted but not paired
        }

        private double EventTime(JsonObject e) =>
            DateTime.TryParse((string?) e["receivedAt"], null, DateTimeStyles.RoundtripKind, out var at) ? Math.Min(Now, (at.ToUniversalTime() - startUtc).TotalSeconds) : Now;

        private (string md, JsonObject json) WriteSummary(string reason) {
            engine.Book.Refresh(engine.OpenEpisodes);
            var (md, json) = WatchSummary.Build(engine, startUtc, Now, _calls, _marks, runDir, reason);
            try {
                File.WriteAllText(Path.Combine(runDir, "summary.md"), md);
                File.WriteAllText(Path.Combine(runDir, "summary.json"), json.ToJsonString(Json.Pretty));
            } catch (IOException e) {
                Console.Error.WriteLine("watch: cannot write the summary: " + e.Message);
            }

            return (md, json);
        }

        private void WriteActive() {
            try {
                var tmp = Path.Combine(MarkDir(), "active.json.tmp");
                File.WriteAllText(tmp, new JsonObject { ["pid"] = Environment.ProcessId, ["host"] = host, ["client"] = client, ["runDir"] = runDir, ["started"] = startUtc.ToString("o"), ["heartbeat"] = DateTime.UtcNow.ToString("o") }.ToJsonString(Json.Compact));
                File.Move(tmp, Path.Combine(MarkDir(), "active.json"), true);
            } catch (IOException) {
                // best effort
            }
        }

        // ---- markers ----

        private async Task HandleMarkers(StatusObs hs, StatusObs cs) {
            string[] files;
            try { files = Directory.GetFiles(MarkDir(), "mark-*.json"); } catch (IOException) { return; }
            foreach (var f in files.OrderBy(x => x, StringComparer.Ordinal)) {
                var name = Path.GetFileName(f);
                if (_handledMarks.Contains(name)) continue;
                JsonObject? o;
                try { o = JsonNode.Parse(File.ReadAllText(f)) as JsonObject; } catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { continue; }
                if (o == null || !DateTime.TryParse((string?) o["at"], null, DateTimeStyles.RoundtripKind, out var at)) { _handledMarks.Add(name); continue; }
                at = at.ToUniversalTime();
                _handledMarks.Add(name);
                // taken over: moved aside so that a later watch does not handle it again
                try {
                    Directory.CreateDirectory(Path.Combine(MarkDir(), "handled"));
                    File.Move(f, Path.Combine(MarkDir(), "handled", name), true);
                } catch (IOException) { /* stays; the handled set still protects this run */ }
                if (at < startUtc.AddMinutes(-5)) continue;
                var text = (string?) o["text"] ?? "";
                var snap = await Snapshot(at, text, hs, cs);
                var dir = Path.Combine(runDir, "marks");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, $"mark-{++_markNo:000}-{at.ToLocalTime():HHmmss}.json");
                File.WriteAllText(path, snap.ToJsonString(Json.Pretty));
                var rec = new MarkRecord(Now, at, text, path);
                _marks.Add(rec);
                _awaitingAfter.Add((rec, path, snap));
                Say(Level.Info, $"MARK \"{text}\" saved with the state of both games: {path}", toLog: false);
                Log(new JsonObject { ["type"] = "mark", ["text"] = text, ["markedAt"] = at.ToString("o"), ["file"] = path });
            }
        }

        /// <summary>The state around the marked moment: the last polls (before), a fresh look at both games now, the open differences and the latest events.</summary>
        private async Task<JsonObject> Snapshot(DateTime at, string text, StatusObs hs, StatusObs cs) {
            var doc = new JsonObject {
                ["text"] = text, ["markedAt"] = at.ToString("o"), ["savedAt"] = DateTime.UtcNow.ToString("o"), ["host"] = host, ["client"] = client,
                ["watchState"] = engine.Digest(Now),
                ["before"] = new JsonArray(engine.Ring.Select(x => x.DeepClone()).ToArray()),
                ["openDifferences"] = new JsonArray(engine.OpenEpisodes.Select(e => (JsonNode) new JsonObject { ["kind"] = e.Kind, ["level"] = e.Level.ToString(), ["detail"] = e.Detail, ["seconds"] = Math.Round(e.Duration, 1), ["samples"] = e.Samples }).ToArray()),
                ["recentEvents"] = new JsonArray(engine.Events.Recent.TakeLast(40).Select(x => (JsonNode) JsonValue.Create($"{WatchSummary.Clock(startUtc, x.t)} {x.text}")!).ToArray()),
                ["status"] = new JsonObject { ["host"] = Brief(hs), ["client"] = Brief(cs) }
            };
            foreach (var (name, inst, st) in new[] { ("host", host, hs), ("client", client, cs) }) {
                if (!st.Ok) { doc[name + "Entities"] = new JsonObject { ["error"] = "not answering: " + st.Error }; continue; }
                var (r, _) = await Call(inst, "entities", new JsonObject { ["includeInactive"] = false, ["includeDead"] = true }, 20000);
                if (!Hx.Ok(r)) { doc[name + "Entities"] = new JsonObject { ["error"] = Hx.Err(r) }; continue; }
                var side = WatchNormalize.Side(Hx.R(r) as JsonObject);
                doc[name + "Entities"] = new JsonObject {
                    ["scene"] = side.Scene, ["isSceneHost"] = side.SceneHost, ["unregistered"] = side.Unregistered,
                    ["entities"] = new JsonArray(side.Ents.Values.Take(500).Select(e => (JsonNode) new JsonObject { ["id"] = e.Id, ["type"] = e.Type, ["x"] = e.X, ["y"] = e.Y, ["hp"] = e.Hp, ["life"] = e.Life.ToString() }).ToArray())
                };
            }

            return doc;
        }

        private static JsonObject Brief(StatusObs s) => new() { ["ok"] = s.Ok, ["scene"] = s.Scene, ["gameState"] = s.GameState, ["paused"] = s.Paused, ["transition"] = s.Transition, ["connected"] = s.Connected, ["sceneHost"] = s.SceneHost, ["fps"] = s.FpsAvg, ["error"] = s.Error };

        /// <summary>The first complete poll after a marker: stored as "after" in the same file.</summary>
        private void FinishAfter() {
            foreach (var (rec, path, doc) in _awaitingAfter.Where(x => Now - x.rec.T >= engine.Cfg.PollSec * 0.9).ToList()) {
                doc["after"] = engine.Digest(Now);
                doc["afterRing"] = new JsonArray(engine.Ring.TakeLast(2).Select(x => x.DeepClone()).ToArray());
                try { File.WriteAllText(path, doc.ToJsonString(Json.Pretty)); } catch (IOException) { /* best effort */ }
                _awaitingAfter.RemoveAll(x => x.rec == rec);
            }
        }
    }
}
