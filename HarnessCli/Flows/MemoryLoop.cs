using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// `harness memory-loop`: both games read perf/memory in one fixed room, walk through rooms with enemies and read again in the same room, round after round.
/// What still rises after the first round (which fills caches) is listed. Save writes are blocked and god mode is on while it runs; both are put back.
/// </summary>
internal static class MemoryLoop {
    private const string Usage = "usage: harness memory-loop --host INSTANCE --client INSTANCE [--rooms A,B/gate,C] [--rounds 5] [--fixed Bay_01] [--dwell 5] [--settle 3] [--out DIR]\n" +
                                 "       harness memory-loop --offline INSTANCE --slot 5..8 [same options]   (one game at the main menu, without a connection: does the game itself leak?)";
    internal const string DefaultRooms = "Bone_East_05,Dock_03,Greymoor_04,Shellwood_01,Ant_04,Dust_05";

    /// <summary>Client null = offline: <see cref="Host"/> alone, not connected, in hidden slot <see cref="Slot"/>.</summary>
    internal sealed record Options(string Host, string? Client, IReadOnlyList<string> Rooms, int Rounds, string Fixed, double Dwell, double Settle, string Dir, int Slot = 0) {
        public string[] Games => Client == null ? [Host] : [Host, Client];
    }

    public static async Task<int> Command(Args a) {
        var offline = a.Option("offline");
        var host = offline ?? a.Option("host") ?? throw new UsageException(Usage);
        var client = offline != null ? null : a.Option("client") ?? throw new UsageException(Usage);
        if (host == client) throw new UsageException("--host and --client must be two different instances");
        var slot = 0;
        if (offline != null && (!int.TryParse(a.Option("slot"), out slot) || slot is < 5 or > 8))
            throw new UsageException("--offline needs --slot 5..8 (a hidden test slot of the multiplayer save folder)");
        var rooms = (a.Option("rooms") ?? DefaultRooms).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        double Number(string name, double fallback) => a.Option(name) is { } v
            ? double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : throw new UsageException($"--{name} expects a number")
            : fallback;
        var rounds = (int) Number("rounds", 5);
        if (rooms.Count == 0 || rounds < 1) throw new UsageException(Usage);
        var dir = a.Option("out") ?? Path.Combine(Program.ReportDir(), $"memory-loop-{DateTime.Now:yyyyMMdd-HHmmss}");
        var o = new Options(host, client, rooms, rounds, a.Option("fixed") ?? "Bay_01", Number("dwell", 5), Number("settle", 3), dir, slot);
        await using var backend = await Program.BackendFor(a);

        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler interrupt = (_, e) => {
            e.Cancel = !stop.IsCancellationRequested;
            stop.Cancel();
        };
        Console.CancelKeyPress += interrupt;
        try {
            return await Run(backend, o, stop.Token, Console.Out);
        } finally {
            Console.CancelKeyPress -= interrupt;
        }
    }

    private static async Task<JsonNode> Ask(IHarnessBackend b, string instance, string command, JsonObject? args = null, int timeoutMs = 20000) {
        var r = await Hx.Call(b, instance, command, args, timeoutMs);
        return Hx.Ok(r) && Hx.R(r) is { } result ? result : throw new CliError($"memory-loop: {command} on {instance}: {Hx.Err(r)}");
    }

    /// <summary>The host first, so that it is the room's scene host every time. What went wrong, else null.</summary>
    private static async Task<string?> Enter(IHarnessBackend b, Options o, string room) {
        var part = room.Split('/');
        var (scene, gate) = (part[0], part.Length > 1 ? part[1] : "left1");
        foreach (var inst in o.Games) {
            var r = await Hx.Call(b, inst, "scene/load", new JsonObject { ["scene"] = scene, ["gate"] = gate, ["noRecipes"] = true }, 90000);
            var error = !Hx.Ok(r) ? Hx.Err(r) : await Hx.EnsureHeroReady(b, inst, scene, gate, 90000);
            if (error != null) return $"{inst}: {scene}: {error}";
        }

        return null;
    }

    /// <summary>Exit code: 0 ran to the end and put back, 2 the tool could not. What rises does not change it.</summary>
    internal static async Task<int> Run(IHarnessBackend b, Options o, CancellationToken ct, TextWriter output) {
        var games = o.Games;
        var loaded = false;
        var readings = games.ToDictionary(g => g, _ => new List<JsonNode>());
        var notes = new List<string>();
        var before = new Dictionary<string, (string scene, bool god)>();
        var blocked = new List<string>();
        var moved = false;
        var failed = false;
        Directory.CreateDirectory(o.Dir);
        var evidence = Path.Combine(o.Dir, "memory.jsonl");
        var outer = FlowContext.Ct;
        FlowContext.Ct = ct;

        void Note(string line) {
            notes.Add(line);
            output.WriteLine(line);
        }

        // offline: back to the main menu without saving, and the mod's rule holds again
        async Task Leave(string inst) {
            var menu = await Hx.Call(b, inst, "menu/main", new JsonObject { ["save"] = false }, 90000);
            var off = await Hx.Call(b, inst, "offline/allow", new JsonObject { ["on"] = false }, 20000);
            if (Hx.Ok(menu) && Hx.Ok(off)) return;
            Note($"NOT put back: {inst}: {(Hx.Ok(menu) ? "offline/allow on=false: " + Hx.Err(off) : "menu/main: " + Hx.Err(menu))}");
            failed = true;
        }

        async Task Measure(int round) {
            await Task.Delay(TimeSpan.FromSeconds(o.Settle), ct);
            foreach (var inst in games) {
                var m = await Ask(b, inst, "perf/memory", new JsonObject { ["collect"] = true }, 90000);
                readings[inst].Add(m.DeepClone());
                File.AppendAllText(evidence, new JsonObject { ["time"] = DateTime.UtcNow.ToString("o"), ["round"] = round, ["instance"] = inst, ["memory"] = m.DeepClone() }.ToJsonString() + "\n");
                output.WriteLine($"round {round}: {inst}: managed {Mb(m["bytes"]?["managed"])} MB, unity {Mb(m["bytes"]?["unityAllocated"])} MB, {m["counts"]?["GameObject"]} GameObjects");
            }

            File.WriteAllText(Path.Combine(o.Dir, "summary.md"), Summary(o, readings, notes));
        }

        try {
            if (o.Client == null) {
                var status = await Ask(b, o.Host, "status");
                if ((string?) status["game"]?["gameState"] != "MAIN_MENU" || (bool?) status["ssmp"]?["connected"] == true)
                    throw new CliError($"memory-loop: {o.Host} must be at the main menu and not connected for --offline");
                // the plugin lets the game stay only in a hidden slot of the multiplayer save folder; save/load opens that folder first
                await Ask(b, o.Host, "offline/allow", new JsonObject { ["on"] = true });
                loaded = true;
                await Ask(b, o.Host, "save/load", new JsonObject { ["slot"] = o.Slot }, 90000);
            }

            foreach (var inst in games) {
                var scene = (string?) (await Ask(b, inst, "status"))["game"]?["scene"] ?? "";
                var god = (bool?) (await Ask(b, inst, "hero/godmode"))["god"] == true;
                before[inst] = (scene, god);
            }

            // refused outside the multiplayer save folder: nothing has been moved then
            foreach (var inst in games) {
                await Ask(b, inst, "save/block", new JsonObject { ["on"] = true });
                blocked.Add(inst);
            }

            foreach (var inst in games) await Ask(b, inst, "hero/godmode", new JsonObject { ["on"] = true });
            moved = true;
            if (await Enter(b, o, o.Fixed) is { } no) throw new CliError("memory-loop: " + no);
            await Measure(0);
            for (var round = 1; round <= o.Rounds; round++) {
                foreach (var room in o.Rooms) {
                    ct.ThrowIfCancellationRequested();
                    if (await Enter(b, o, room) is { } why) Note($"round {round}: room left out: {why}");
                    else await Task.Delay(TimeSpan.FromSeconds(o.Dwell), ct);
                }

                if (await Enter(b, o, o.Fixed) is { } no2) throw new CliError("memory-loop: " + no2);
                await Measure(round);
            }
        } catch (Exception e) when (e is CliError or OperationCanceledException or HttpRequestException) {
            Note(e is OperationCanceledException ? "memory-loop: stopped" : e.Message);
            failed = true;
        } finally {
            // the put-back is not cancelled
            FlowContext.Ct = CancellationToken.None;
            foreach (var inst in games) {
                if (!before.TryGetValue(inst, out var was)) continue;
                if (moved && was.scene.Length > 0 && !loaded) {
                    var r = await Hx.Call(b, inst, "scene/load", new JsonObject { ["scene"] = was.scene, ["gate"] = "left1", ["noRecipes"] = true }, 90000);
                    if ((!Hx.Ok(r) ? Hx.Err(r) : await Hx.EnsureHeroReady(b, inst, was.scene, "left1", 90000)) is { } why) {
                        Note($"NOT put back: {inst}: {was.scene}: {why}");
                        failed = true;
                    }
                }

                async Task Back(string command, bool on) {
                    var r = await Hx.Call(b, inst, command, new JsonObject { ["on"] = on }, 20000);
                    if (Hx.Ok(r)) return;
                    Note($"NOT put back: {inst}: {command} on={(on ? "true" : "false")}: {Hx.Err(r)}");
                    failed = true;
                }

                if (moved) await Back("hero/godmode", was.god);
                if (loaded) await Leave(inst);
                if (blocked.Contains(inst)) await Back("save/block", false);
            }

            // a game that failed before it was looked at may be in the slot already
            if (loaded && !before.ContainsKey(o.Host)) await Leave(o.Host);

            FlowContext.Ct = outer;
            File.WriteAllText(Path.Combine(o.Dir, "summary.md"), Summary(o, readings, notes));
        }

        output.WriteLine();
        output.Write(Summary(o, readings, notes));
        output.WriteLine($"memory-loop: {Path.Combine(o.Dir, "summary.md")}, readings in {evidence}");
        return failed ? 2 : 0;
    }

    private static string Mb(JsonNode? bytes) => Hx.Num(bytes) is { } n ? Hx.F(Math.Round(n / 1048576.0, 1)) : "?";

    /// <summary>One line per figure of a reading: (name, value, is bytes).</summary>
    internal static IEnumerable<(string name, double value, bool bytes)> Figures(JsonNode m) {
        foreach (var (k, v) in m["bytes"] as JsonObject ?? new JsonObject()) yield return (k + " MB", Hx.Num(v) ?? 0, true);
        foreach (var (k, v) in m["counts"] as JsonObject ?? new JsonObject()) yield return (k, Hx.Num(v) ?? 0, false);
        yield return ("texture MB", Hx.Num(m["textureBytes"]) ?? 0, true);
        foreach (var (k, v) in m["persistent"] as JsonObject ?? new JsonObject()) yield return ($"{k} in DontDestroyOnLoad", Hx.Num(v) ?? 0, false);
        foreach (var (k, v) in m["buffers"] as JsonObject ?? new JsonObject()) yield return ("harness " + k, Hx.Num(v) ?? 0, false);
    }

    /// <summary>Higher in every reading than in the one before, from the first round on (the first round itself fills caches). Needs two rounds.</summary>
    internal static bool RisesEveryRound(IReadOnlyList<double> values) =>
        values.Count >= 3 && Enumerable.Range(2, values.Count - 2).All(i => values[i] > values[i - 1]);

    /// <summary>The mesh groups that grew since the first round, those that rise every round first. A group missing in a reading was not among the most frequent.</summary>
    private static void MeshTable(StringBuilder s, List<JsonNode> list) {
        var readings = list.Select(m => (m["top"]?["Mesh"] as JsonArray ?? []).ToDictionary(x => ((string?) x!["name"] ?? "", (string?) x!["hideFlags"] ?? ""), x => x!)).ToList();
        if (readings.Count < 3) return;
        var rows = readings[^1].Select(last => {
                var values = readings.Select(r => r.TryGetValue(last.Key, out var x) ? Hx.Num(x["count"]) : null).ToList();
                var known = values.Skip(1).All(v => v != null);
                return (last.Key, Now: last.Value, values, rises: known && RisesEveryRound(values.Select(v => v ?? 0).ToList()));
            }).Where(r => r.values[1] is not { } first || r.values[^1] > first)
            .OrderByDescending(r => r.rises).ThenByDescending(r => r.values[^1] - (r.values[1] ?? 0)).Take(20).ToList();
        if (rows.Count == 0) return;
        s.Append($"\nMeshes that grew ('-': not among the most frequent then; vertices, orphans: at the end)\n\n| mesh | hideFlags | vertices | {string.Join(" | ", list.Select((_, i) => i == 0 ? "start" : "r" + i))} | orphans | rises every round |\n|{string.Concat(Enumerable.Repeat("---|", list.Count + 5))}\n");
        foreach (var r in rows)
            s.Append($"| {Hx.Md(r.Key.Item1)} | {r.Key.Item2} | {r.Now["vertices"]} | {string.Join(" | ", r.values.Select(v => v is { } n ? Hx.F(n) : "-"))} | {r.Now["orphans"]} | {(r.rises ? "YES" : "")} |\n");
    }

    internal static string Summary(Options o, Dictionary<string, List<JsonNode>> readings, List<string> notes) {
        var s = new StringBuilder($"# Memory over {o.Rounds} round(s)\n\nRooms: {string.Join(", ", o.Rooms)}. Read in {o.Fixed} after a collection; 'start' is before the first round.\n");
        foreach (var (inst, list) in readings) {
            s.Append($"\n## {inst}{(o.Client == null ? $" (offline, slot {o.Slot})" : inst == o.Host ? " (host)" : " (client)")}\n\n");
            if (list.Count == 0) {
                s.Append("no reading\n");
                continue;
            }

            var tables = list.Select(m => Figures(m).ToDictionary(f => f.name, f => (f.value, f.bytes))).ToList();
            var rows = tables.SelectMany(t => t.Keys).Distinct().Select(name => {
                var bytes = tables.Any(t => t.TryGetValue(name, out var f) && f.bytes);
                var values = tables.Select(t => t.GetValueOrDefault(name).value).ToList();
                return (name, bytes, values, rises: RisesEveryRound(values));
            }).ToList();

            s.Append($"| figure | {string.Join(" | ", list.Select((_, i) => i == 0 ? "start" : "r" + i))} | per round | rises every round |\n|{string.Concat(Enumerable.Repeat("---|", list.Count + 3))}\n");
            string Show(double v, bool bytes) => Hx.F(bytes ? Math.Round(v / 1048576.0, 1) : Math.Round(v, 1));
            foreach (var r in rows.OrderByDescending(r => r.rises)) {
                var per = list.Count >= 3 ? Show((r.values[^1] - r.values[1]) / (list.Count - 2), r.bytes) : "-";
                s.Append($"| {r.name} | {string.Join(" | ", r.values.Select(v => Show(v, r.bytes)))} | {per} | {(r.rises ? "YES" : "")} |\n");
            }

            MeshTable(s, list);
            if (list.Count < 3) continue;
            foreach (var kind in new[] { "GameObject", "Material" }) {
                Dictionary<string, double> Names(JsonNode m) => (m["top"]?[kind] as JsonArray ?? []).ToDictionary(x => (string?) x!["name"] ?? "", x => Hx.Num(x!["count"]) ?? 0);
                var (first, last) = (Names(list[1]), Names(list[^1]));
                // a name that was not among the most frequent before has no earlier count
                var grown = last.Where(x => !first.TryGetValue(x.Key, out var was) || x.Value > was)
                    .Select(x => first.TryGetValue(x.Key, out var was) ? $"'{x.Key}' {Hx.F(was)} -> {Hx.F(x.Value)}" : $"'{x.Key}' new, {Hx.F(x.Value)}").ToList();
                if (grown.Count > 0) s.Append($"\nMost frequent {kind} names that grew from r1 to r{list.Count - 1}: {Hx.Md(string.Join("; ", grown))}\n");
            }
        }

        if (notes.Count > 0) s.Append("\n## Notes\n\n" + string.Concat(notes.Select(n => $"- {Hx.Md(n)}\n")));
        return s.ToString();
    }
}
