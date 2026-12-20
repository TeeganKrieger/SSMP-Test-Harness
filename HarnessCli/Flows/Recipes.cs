using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Recipes: pre-steps for a scene or boss, stored as data so a test driver can fix a blocked scenario (cutscene, scripted gate, boss
/// trigger) during a live session and make the fix permanent without any rebuild. File: &lt;override dir&gt;/recipes/NAME.json
/// (then the shipped recipes/). NAME is the scene (e.g. Tut_03.json) or boss id (data/bosses.json "id"); explicit fields win:
/// <code>
/// { "description": "...", "scene": "Tut_03" | "scenes": ["A","B"], "boss": "mossmother", "disabled": false,
///   "settleMs": 1000,
///   "steps": [ { "command": "fsm/send", "args": {"path": "...", "event": "SKIP"}, "name": "skip intro", "optional": true,
///                "timeoutMs": 15000, "sleepMs": 500 },
///              { "sleepMs": 1000 } ] }
/// </code>
/// Strings in args may use ${scene} ${boss} ${instance}. A recipe runs after every successful scene/load of a matching scene (also
/// scene/load made by other flows: <see cref="RecipeBackend"/>), once per bosses.json boss whose "scene" equals the loaded scene, and
/// on demand with `harness recipes run NAME` / the scenario step {"do":"recipe"}. A failing step (not "optional") stops that recipe.
/// </summary>
public static class Recipes {
    public sealed record Recipe(string Name, string Path, JsonObject Doc) {
        public bool Disabled => (bool?) Doc["disabled"] == true;
        public string Origin => Overrides.IsOverride(Path, "recipes") ? "override" : "shipped";
        public string Description => (string?) Doc["description"] ?? "";

        public IEnumerable<string> Scenes() {
            if ((string?) Doc["scene"] is { } s) yield return s;
            foreach (var x in Doc["scenes"] as JsonArray ?? []) if ((string?) x is { } v) yield return v;
            if (Doc["scene"] == null && Doc["scenes"] == null && Doc["boss"] == null) yield return Name;
        }

        public string? Boss => (string?) Doc["boss"];
    }

    private static readonly JsonDocumentOptions Opts = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static IEnumerable<string?> ShippedDirs() => [System.IO.Path.Combine(AppContext.BaseDirectory, "recipes"), "recipes"];

    /// <summary>Re-read from disk on every call (hot edit). Override recipes shadow shipped ones of the same file name.</summary>
    public static List<Recipe> LoadAll(List<string>? problems = null) {
        var list = new List<Recipe>();
        foreach (var (file, path) in Overrides.Merge("recipes", ShippedDirs()).OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)) {
            try {
                if (JsonNode.Parse(File.ReadAllText(path), documentOptions: Opts) is JsonObject doc) list.Add(new Recipe(System.IO.Path.GetFileNameWithoutExtension(file), path, doc));
                else problems?.Add($"{path}: must be a JSON object");
            } catch (Exception e) when (e is JsonException or IOException) {
                problems?.Add($"{path}: {e.Message}");
            }
        }

        return list;
    }

    /// <summary>Boss ids whose bosses.json scene is this scene (data override dir first).</summary>
    private static IEnumerable<string> BossesOfScene(string scene) {
        var file = Overrides.Find("data", "bosses.json", [System.IO.Path.Combine(AppContext.BaseDirectory, "data"), "data"]);
        if (file == null) yield break;
        JsonNode? doc;
        try { doc = JsonNode.Parse(File.ReadAllText(file), documentOptions: Opts); } catch (Exception e) when (e is JsonException or IOException) { yield break; }
        foreach (var b in (doc?["bosses"] as JsonArray ?? []).OfType<JsonObject>()) {
            if (string.Equals((string?) b["scene"], scene, StringComparison.OrdinalIgnoreCase) && (string?) b["id"] is { } id) yield return id;
        }
    }

    /// <summary>Boss ids whose bosses.json bossEntityName equals the given entity name (case-insensitive).</summary>
    public static IEnumerable<string> BossIdsByEntityName(string entityName) {
        var file = Overrides.Find("data", "bosses.json", [System.IO.Path.Combine(AppContext.BaseDirectory, "data"), "data"]);
        if (file == null) yield break;
        JsonNode? doc;
        try { doc = JsonNode.Parse(File.ReadAllText(file), documentOptions: Opts); } catch (Exception e) when (e is JsonException or IOException) { yield break; }
        foreach (var b in (doc?["bosses"] as JsonArray ?? []).OfType<JsonObject>()) {
            if (string.Equals((string?) b["bossEntityName"], entityName, StringComparison.OrdinalIgnoreCase) && (string?) b["id"] is { } id) yield return id;
        }
    }

    public static List<Recipe> Matching(string? scene, string? boss) {
        var bosses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (boss != null) bosses.Add(boss);
        if (scene != null) foreach (var id in BossesOfScene(scene)) bosses.Add(id);
        var result = new List<Recipe>();
        foreach (var r in LoadAll()) {
            if (r.Disabled) continue;
            var byScene = scene != null && r.Scenes().Any(s => string.Equals(s, scene, StringComparison.OrdinalIgnoreCase));
            var byBoss = r.Boss != null && bosses.Contains(r.Boss);
            // A file named like a boss id (and without explicit scene fields) also matches that boss.
            if (!byBoss && r.Doc["scene"] == null && r.Doc["scenes"] == null && r.Doc["boss"] == null && bosses.Contains(r.Name)) byBoss = true;
            if (byScene || byBoss) result.Add(r);
        }

        return result;
    }

    private static JsonNode? Subst(JsonNode? n, Dictionary<string, string> vars) {
        switch (n) {
            case JsonValue v when v.TryGetValue<string>(out var s):
                foreach (var (k, val) in vars) s = s.Replace("${" + k + "}", val);
                return JsonValue.Create(s);
            case JsonObject o: {
                var c = new JsonObject();
                foreach (var (k, v) in o) c[k] = Subst(v, vars);
                return c;
            }
            case JsonArray a: return new JsonArray(a.Select(x => Subst(x, vars)).ToArray());
            default: return n?.DeepClone();
        }
    }

    private static volatile bool _running;
    public static bool Running => _running;

    /// <summary>Runs one recipe on an instance; one line per step to <paramref name="log"/>. Returns the failed step's description or null.</summary>
    public static async Task<string?> Run(IHarnessBackend backend, string instance, Recipe r, string? scene, string? boss, Action<string> log, CancellationToken ct = default) {
        var vars = new Dictionary<string, string> { ["scene"] = scene ?? "", ["boss"] = boss ?? "", ["instance"] = instance };
        var steps = r.Doc["steps"] as JsonArray ?? [];
        log($"recipe {r.Name} ({r.Origin}) on {instance}: {steps.Count} step(s)");
        if (scene != null) {
            // The load returned, but the scene may still be entering: wait for it (not for hero control: cutscenes are what recipes fix).
            await backend.Call(instance, "wait/until", new JsonObject { ["scene"] = true, ["value"] = scene, ["timeoutMs"] = 20000 }, 25000);
            await Task.Delay((int?) r.Doc["settleMs"] ?? 1000, ct);
        }

        var n = 0;
        foreach (var raw in steps.OfType<JsonObject>()) {
            n++;
            var step = (JsonObject) Subst(raw, vars)!;
            if ((string?) step["command"] is not { } command) {
                if (step["sleepMs"] is { } sl) await Task.Delay((int) sl, ct);
                continue;
            }

            var label = (string?) step["name"] ?? command;
            var timeout = (int?) step["timeoutMs"] ?? 30000;
            JsonObject resp;
            try {
                resp = await backend.Call(instance, command, step["args"] as JsonObject, timeout);
            } catch (Exception e) when (e is not OperationCanceledException) {
                resp = new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = "exception", ["message"] = e.Message } };
            }

            var ok = (bool?) resp["ok"] == true;
            var optional = (bool?) step["optional"] == true;
            var err = resp["error"] is JsonObject eo ? $"{(string?) eo["code"]}: {(string?) eo["message"]}" : "failed";
            log($"  [{n}/{steps.Count}] {label}: {(ok ? "ok" : optional ? "failed (optional) " + err : "FAILED " + err)}");
            if (!ok && !optional) return $"step {n} '{label}': {err}";
            if (step["sleepMs"] is { } s2) await Task.Delay((int) s2, ct);
        }

        return null;
    }

    /// <summary>Runs every recipe matching the scene/boss; returns the names that ran and failures.</summary>
    public static async Task<(List<string> ran, List<string> failed)> RunMatching(IHarnessBackend backend, string instance, string? scene, string? boss, Action<string> log) {
        var ran = new List<string>();
        var failed = new List<string>();
        if (_running) return (ran, failed);
        var matches = Matching(scene, boss);
        if (matches.Count == 0) return (ran, failed);
        _running = true;
        try {
            foreach (var r in matches) {
                var f = await Run(backend, instance, r, scene, boss, log);
                ran.Add(r.Name);
                if (f != null) failed.Add($"{r.Name}: {f}");
            }
        } finally {
            _running = false;
        }

        return (ran, failed);
    }

    // CLI ---------------------------------------------------------------------------------------------------------------------

    public static List<string> Validate(string path) {
        var problems = new List<string>();
        JsonObject doc;
        try {
            doc = JsonNode.Parse(File.ReadAllText(path), documentOptions: Opts) as JsonObject ?? throw new JsonException("must be a JSON object");
        } catch (Exception e) when (e is JsonException or IOException) {
            return [e.Message];
        }

        if (doc["steps"] is not JsonArray steps) return ["'steps' (array) is required"];
        var i = 0;
        foreach (var s in steps) {
            i++;
            if (s is not JsonObject o) { problems.Add($"step {i}: must be an object"); continue; }
            if (o["command"] == null && o["sleepMs"] == null) problems.Add($"step {i}: needs 'command' (or 'sleepMs')");
            if (o["command"] != null && (string?) o["command"] is not { Length: > 0 }) problems.Add($"step {i}: 'command' must be a string");
            if (o["args"] != null && o["args"] is not JsonObject) problems.Add($"step {i}: 'args' must be an object");
            if (o["do"] != null) problems.Add($"step {i}: recipe steps are plain commands ('command'/'args'), not scenario steps ('do')");
        }

        if (doc["scene"] != null && doc["scenes"] != null) problems.Add("use either 'scene' or 'scenes'");
        return problems;
    }

    public static async Task<int> Command(Args a) {
        var sub = a.Positional.Count > 0 ? a.Positional[0] : "list";
        switch (sub) {
            case "list": {
                var problems = new List<string>();
                var all = LoadAll(problems);
                Console.WriteLine($"recipes dir: {Overrides.Dir("recipes")} (override) + shipped");
                foreach (var r in all) {
                    var what = r.Boss != null ? $"boss {r.Boss}" : "scene " + string.Join(",", r.Scenes());
                    Console.WriteLine($"{r.Name,-24} {r.Origin,-8} {what}{(r.Disabled ? " [disabled]" : "")}  {r.Description}");
                }

                foreach (var p in problems) Console.WriteLine("invalid: " + p);
                if (all.Count == 0) Console.WriteLine("(none)");
                return problems.Count == 0 ? 0 : 1;
            }
            case "show": {
                var r = Find(a);
                Console.WriteLine($"# {r.Path} ({r.Origin})");
                Console.WriteLine(r.Doc.ToJsonString(Json.Pretty));
                return 0;
            }
            case "validate": {
                var files = a.Positional.Skip(1).Select(f => File.Exists(f) ? f : LoadAll().FirstOrDefault(r => r.Name == f)?.Path ?? f).ToList();
                if (files.Count == 0) files = LoadAll().Select(r => r.Path).ToList();
                var bad = 0;
                foreach (var f in files) {
                    var pr = File.Exists(f) ? Validate(f) : [$"not found: {f}"];
                    Console.WriteLine(pr.Count == 0 ? $"OK    {f}" : $"FAIL  {f}\n  - {string.Join("\n  - ", pr)}");
                    if (pr.Count > 0) bad++;
                }

                return bad == 0 ? 0 : 1;
            }
            case "run": {
                var r = Find(a);
                await using var backend = await Program.BackendFor(a);
                var instance = a.Option("instance") ?? await OnlyInstance(backend);
                var scene = a.Option("scene") ?? (r.Boss == null || r.Doc["scene"] != null ? r.Scenes().FirstOrDefault() : null);
                var fail = await Run(backend, instance, r, scene, r.Boss, Console.WriteLine);
                if (fail != null) Console.WriteLine("FAILED: " + fail);
                return fail == null ? 0 : 1;
            }
            case "export": {
                var to = a.Option("to") ?? (Directory.Exists("flows") ? "." : throw new UsageException("recipes export: run it in the repo root or pass --to REPO_DIR"));
                var kinds = a.Flag("all") ? new[] { "recipes", "flows", "data", "plans" } : new[] { "recipes" };
                var n = 0;
                foreach (var kind in kinds) {
                    var src = Overrides.Dir(kind);
                    if (!Directory.Exists(src)) continue;
                    var dst = Path.Combine(to, kind);
                    Directory.CreateDirectory(dst);
                    foreach (var f in Directory.GetFiles(src, "*.json")) {
                        File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
                        Console.WriteLine($"exported {kind}/{Path.GetFileName(f)} -> {dst}");
                        n++;
                    }
                }

                Console.WriteLine(n == 0 ? $"nothing to export (no files in {Overrides.Root()})" : $"{n} file(s) exported; review with git diff, then commit. (Do not export game files.)");
                return 0;
            }
            default:
                throw new UsageException("recipes: list | show NAME | validate [FILE...] | run NAME [--instance I] [--scene S] | export [--to REPO] [--all]");
        }
    }

    private static Recipe Find(Args a) {
        if (a.Positional.Count < 2) throw new UsageException("recipe NAME required");
        var name = a.Positional[1];
        return LoadAll().FirstOrDefault(r => string.Equals(r.Name, Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase))
               ?? throw new CliError($"No recipe '{name}' (see `harness recipes list`)");
    }

    private static async Task<string> OnlyInstance(IHarnessBackend b) {
        var inst = await b.Instances();
        if (inst.Count != 1) throw new UsageException("give --instance NAME (" + inst.Count + " instances connected)");
        return (string) inst[0]!["instance"]!;
    }
}

/// <summary>Backend decorator: after every successful scene/load, runs the recipes of that scene (and of the bosses placed in it).</summary>
public sealed class RecipeBackend(IHarnessBackend inner) : IHarnessBackend {
    public static IHarnessBackend Wrap(IHarnessBackend b) =>
        Environment.GetEnvironmentVariable("HARNESS_NO_RECIPES") == "1" ? b : new RecipeBackend(b);

    public string Description => inner.Description;
    public Task<JsonArray> Instances() => inner.Instances();
    public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => inner.Events(source, since, limit, kind, allProcesses);
    public Task<long> LatestEventSeq() => inner.LatestEventSeq();
    public Task<JsonObject> SsmpServer(string action, JsonObject? args) => inner.SsmpServer(action, args);
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public async Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
        var resp = await inner.Call(instance, command, args, timeoutMs);
        if (Recipes.Running || (bool?) resp["ok"] != true || args?["noRecipes"] is not null) return resp;
        if (!string.Equals(command.Trim('/').Replace('.', '/'), "scene/load", StringComparison.OrdinalIgnoreCase)) return resp;
        if ((string?) args?["scene"] is not { Length: > 0 } scene) return resp;
        try {
            var (ran, failed) = await Recipes.RunMatching(inner, instance, scene, null, l => Console.Error.WriteLine("[recipe] " + l));
            if (ran.Count > 0) resp["recipes"] = new JsonObject { ["ran"] = new JsonArray(ran.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()), ["failed"] = new JsonArray(failed.Select(x => (JsonNode) JsonValue.Create(x)!).ToArray()) };
        } catch (Exception e) when (e is not OperationCanceledException) {
            Console.Error.WriteLine("[recipe] error: " + e.Message);
        }

        return resp;
    }
}
