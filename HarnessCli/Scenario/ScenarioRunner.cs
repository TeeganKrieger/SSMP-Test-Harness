using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Daemon;

namespace HarnessCli.Scenario;

public sealed class RunOptions {
    public Dictionary<string, string> InstanceOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> VarOverrides { get; } = new();
    public string? ReportPath { get; set; }
    public bool Verbose { get; set; }
    public bool NoScreenshots { get; set; }
    public bool Quiet { get; set; }
}

/// <summary>Executes one scenario file against a backend and produces a JSON report.</summary>
public sealed class ScenarioRunner(IHarnessBackend backend, JsonObject scenario, string file, RunOptions options, TextWriter output) {
    public static readonly string[] StepTypes = [
        "waitInstances", "call", "waitFor", "waitEvent", "expectNoEvent", "assert", "sleep", "ssmpServer", "log", "screenshot", "set", "uniqueUsernames", "spawnParity", "recipe", "engage", "arena", "arenaCompare", "unstick", "dyingPhase", "parry", "originals"
    ];

    private const int DefaultCallTimeoutMs = 30000;
    private const int DefaultWaitTimeoutMs = 60000;

    private readonly JsonObject _context = new();
    private readonly Dictionary<string, long> _stepStartSeq = new();
    private readonly JsonArray _stepReports = [];
    private readonly JsonArray _screenshots = [];

    /// <summary>Anthropic's approximation of image input tokens: width * height / 750.</summary>
    public static long ImageTokens(long width, long height) => (width * height + 749) / 750;

    private void CountScreenshot(string role, JsonObject resp, string path, string why) {
        var w = (long?) resp["result"]?["width"] ?? 0;
        var h = (long?) resp["result"]?["height"] ?? 0;
        _screenshots.Add(new JsonObject {
            ["role"] = role, ["width"] = w, ["height"] = h, ["bytes"] = (long?) resp["result"]?["bytes"],
            ["estTokens"] = ImageTokens(w, h), ["reason"] = why, ["path"] = path
        });
    }

    /// <summary>Screenshot totals for reports and stdout: count, sizes and estimated image tokens.</summary>
    public static JsonObject ScreenshotSummary(JsonArray shots) {
        var tokens = shots.Sum(s => (long?) s?["estTokens"] ?? 0);
        return new JsonObject {
            ["count"] = shots.Count,
            ["sizes"] = new JsonArray(shots.Select(s => (JsonNode?) JsonValue.Create($"{s?["width"]}x{s?["height"]}")).ToArray()),
            ["estImageTokens"] = tokens,
            ["formula"] = "width*height/750 per image",
            ["images"] = shots.DeepClone()
        };
    }

    public static string ScreenshotLine(JsonObject? summary) {
        var count = (int?) summary?["count"] ?? 0;
        if (count == 0) return "Screenshots: 0 (est. image tokens: 0)";
        var sizes = string.Join(", ", ((JsonArray) summary!["sizes"]!).Select(n => (string?) n));
        return $"Screenshots: {count} ({sizes}), est. image tokens: {summary["estImageTokens"]} (w*h/750)";
    }
    private long _scenarioStartSeq;
    private long _previousStepStartSeq;
    private long _currentStepStartSeq;
    private CancellationToken _ct;

    private int Defaults(string key, int fallback) => (int?) scenario["defaults"]?[key] ?? fallback;

    /// <summary>Static checks without running anything. Returns a list of problems.</summary>
    public static List<string> Validate(JsonObject scenario) {
        var problems = new List<string>();
        if (scenario["name"] is null) problems.Add("missing 'name'");
        if (scenario["instances"] is not null and not JsonObject) problems.Add("'instances' must be an object {role: instanceName}");
        var ids = new HashSet<string>();
        foreach (var phase in new[] { "setup", "steps", "teardown" }) {
            if (scenario[phase] is null) continue;
            if (scenario[phase] is not JsonArray steps) {
                problems.Add($"'{phase}' must be an array");
                continue;
            }

            for (var i = 0; i < steps.Count; i++) {
                var where = $"{phase}[{i}]";
                if (steps[i] is not JsonObject step) {
                    problems.Add($"{where}: step must be an object");
                    continue;
                }

                var type = (string?) step["do"];
                if (type == null || !StepTypes.Contains(type)) {
                    problems.Add($"{where}: 'do' must be one of {string.Join(", ", StepTypes)}");
                    continue;
                }

                if ((string?) step["id"] is { } id && !ids.Add(id)) problems.Add($"{where}: duplicate id '{id}'");
                switch (type) {
                    case "recipe" when step["on"] is null || (step["name"] is null && step["scene"] is null && step["boss"] is null):
                        problems.Add($"{where}: 'recipe' needs 'on' and one of name/scene/boss");
                        break;
                    case "call" or "waitFor" or "screenshot" when step["on"] is null:
                        problems.Add($"{where}: '{type}' needs 'on'");
                        break;
                    case "call" or "waitFor" when step["command"] is null:
                        problems.Add($"{where}: '{type}' needs 'command'");
                        break;
                    case "waitFor" when step["until"] is not JsonArray:
                        problems.Add($"{where}: 'waitFor' needs an 'until' array of assertions");
                        break;
                    case "waitEvent" or "expectNoEvent" when step["match"] is null && step["where"] is null:
                        problems.Add($"{where}: '{type}' needs 'match' and/or 'where'");
                        break;
                    case "assert" when step["that"] is not JsonArray:
                        problems.Add($"{where}: 'assert' needs a 'that' array");
                        break;
                    case "ssmpServer" when (string?) step["action"] is not ("start" or "stop" or "input" or "status"):
                        problems.Add($"{where}: 'ssmpServer' action must be start, stop, input or status");
                        break;
                }

                foreach (var key in new[] { "expect", "until", "where", "that" }) {
                    if (step[key] is JsonArray arr) {
                        foreach (var a in arr) {
                            var op = (string?) a?["op"] ?? "eq";
                            if (!Assertions.Ops.Contains(op)) problems.Add($"{where}.{key}: unknown op '{op}'");
                        }
                    }
                }
            }
        }

        // A result is only there under a step's saveAs ("id" alone is for "since")
        var everyStep = new[] { "setup", "steps", "teardown" }.SelectMany(p => scenario[p] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var saved = everyStep.Select(s => (string?) s["saveAs"]).OfType<string>().ToHashSet();
        foreach (var step in everyStep) {
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(step.ToJsonString(), @"\$\{(\w+)\.result\b")) {
                if (!saved.Contains(m.Groups[1].Value)) problems.Add($"step '{(string?) step["name"]}': ${{{m.Groups[1].Value}.result...}} but no step has saveAs '{m.Groups[1].Value}'");
            }
        }

        return problems;
    }

    public async Task<JsonObject> Run(CancellationToken ct = default) {
        var sw = Stopwatch.StartNew();
        var startedAt = DateTime.UtcNow;
        var name = (string?) scenario["name"] ?? Path.GetFileNameWithoutExtension(file);
        var totalTimeout = (int?) scenario["timeoutMs"] ?? 15 * 60 * 1000;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(totalTimeout);
        _ct = cts.Token;

        BuildContext();
        if (!options.Quiet) {
            output.WriteLine($"Scenario: {name}  ({file})");
            output.WriteLine($"Backend:  {backend.Description}");
            output.WriteLine($"Roles:    {string.Join(", ", ((JsonObject) _context["instances"]!).Select(kv => $"{kv.Key}={kv.Value}"))}");
        }

        string result = "passed";
        string? error = null;
        try {
            _scenarioStartSeq = await backend.LatestEventSeq();
            _previousStepStartSeq = _currentStepStartSeq = _scenarioStartSeq;
            foreach (var phase in new[] { "setup", "steps" }) {
                if (!await RunPhase(phase, abortOnFailure: true)) {
                    result = "failed";
                    break;
                }
            }
        } catch (Exception e) when (e is HttpRequestException or HubException or Flows.SaveAlertException) {
            result = "error";
            error = e.Message;
            output.WriteLine($"  ERROR: {e.Message}");
        }

        if (_ct.IsCancellationRequested && result == "passed") {
            result = "failed";
            error = $"Scenario timeout ({totalTimeout} ms) exceeded";
        }

        // Teardown always runs, with its own budget, and never changes the verdict (failures are reported).
        using (var teardownCts = new CancellationTokenSource(TimeSpan.FromMinutes(3))) {
            _ct = teardownCts.Token;
            try {
                await RunPhase("teardown", abortOnFailure: false);
            } catch (Exception e) {
                output.WriteLine($"  teardown error: {e.Message}");
            }
        }

        var events = new JsonArray();
        try {
            var resp = await backend.Events(null, _scenarioStartSeq, 20000);
            foreach (var e in (JsonArray) resp["events"]!) events.Add(Truncate(e?.DeepClone()));
        } catch (Exception e) {
            output.WriteLine($"  (could not collect events: {e.Message})");
        }

        var counts = _stepReports.OfType<JsonObject>().GroupBy(s => (string?) s["phase"] == "teardown" ? "teardown-" + s["status"] : (string) s["status"]!)
            .ToDictionary(g => g.Key, g => g.Count());
        var report = new JsonObject {
            ["scenario"] = name,
            ["description"] = scenario["description"]?.DeepClone(),
            ["file"] = file,
            ["result"] = result,
            ["error"] = error,
            ["startedAt"] = startedAt.ToString("o"),
            ["finishedAt"] = DateTime.UtcNow.ToString("o"),
            ["durationMs"] = sw.ElapsedMilliseconds,
            ["backend"] = backend.Description,
            ["instances"] = _context["instances"]!.DeepClone(),
            ["counts"] = JsonSerializer.SerializeToNode(counts),
            ["steps"] = _stepReports.DeepClone(),
            ["screenshots"] = ScreenshotSummary(_screenshots),
            ["eventsFromSeq"] = _scenarioStartSeq,
            ["events"] = events
        };

        if (!options.Quiet) output.WriteLine(
            $"Result:   {result.ToUpperInvariant()}  ({counts.GetValueOrDefault("passed")} passed, {counts.GetValueOrDefault("failed")} failed, " +
            $"{counts.GetValueOrDefault("error")} errors, {counts.GetValueOrDefault("skipped")} skipped; " +
            $"teardown failures: {counts.GetValueOrDefault("teardown-failed") + counts.GetValueOrDefault("teardown-error")}) in {sw.Elapsed.TotalSeconds:0.0}s");
        return report;
    }

    private void BuildContext() {
        var vars = scenario["vars"] as JsonObject ?? new JsonObject();
        foreach (var (k, v) in options.VarOverrides) {
            vars[k] = double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                ? Interpolator.NumberNode(d)
                : v is "true" or "false" ? JsonValue.Create(v == "true") : JsonValue.Create(v);
        }

        foreach (var (k, v) in vars) _context[k] = v?.DeepClone();
        // Var defaults may reference other vars ("key2": "${key}"), also chains: resolve a few rounds.
        for (var round = 0; round < 5; round++) {
            var changed = false;
            foreach (var k in vars.Select(kv => kv.Key).ToList()) {
                if (vars[k] is not JsonValue jv || jv.GetValueKind() != System.Text.Json.JsonValueKind.String) continue;
                var str = (string) jv!;
                if (!str.Contains("${")) continue;
                JsonNode? applied;
                try {
                    applied = Interpolator.Apply(JsonValue.Create(str), _context);
                } catch (ScenarioException) {
                    continue;
                }

                if (JsonPath.Stringify(applied) == str) continue;
                vars[k] = applied?.DeepClone();
                _context[k] = applied?.DeepClone();
                changed = true;
            }

            if (!changed) break;
        }

        _context["vars"] = vars.DeepClone();

        var instances = scenario["instances"] as JsonObject ?? new JsonObject();
        var resolved = new JsonObject();
        foreach (var (role, v) in instances) {
            // Values may reference vars: "${vars.hostInstance}"
            resolved[role] = JsonPath.Stringify(Interpolator.Apply(v, _context)) ?? role;
        }

        foreach (var (role, name) in options.InstanceOverrides) resolved[role] = name;
        _context["instances"] = resolved;
        _context["run"] = new JsonObject {
            ["id"] = Guid.NewGuid().ToString("N")[..8], ["startedAt"] = DateTime.UtcNow.ToString("o")
        };
    }

    /// <summary>In-game overlay: phase = current step name. A flow keeps the session's title/progress; standalone runs also set title and i/n.</summary>
    private void LabelStep(string phase, int index, int count, JsonObject raw) {
        try {
            var type = (string?) raw["do"];
            if (type is "set" or "log" or "assert" or "include") return;
            var inSession = Flows.FlowContext.ForceRecover != null;
            var scName = (string?) scenario["name"] ?? "";
            var isFlow = scName.StartsWith("flow ");
            var label = (string?) raw["name"] ?? (string?) raw["id"] ?? (type == "call" ? $"call {raw["command"]}" : type ?? "step");
            var args = new JsonObject { ["phase"] = (phase == "setup" ? "setup: " : phase == "teardown" ? "teardown: " : "") + label };
            if (!inSession) {
                args["title"] = isFlow ? scName["flow ".Length..] : scName;
                args["progress"] = $"{index + 1}/{count}";
            }

            if (scenario["description"] is JsonValue d && d.TryGetValue<string>(out var desc)) args["description"] = Flows.Hx.Trunc(desc, 160);
            var names = ((JsonObject) _context["instances"]!).Select(kv => (string?) kv.Value).OfType<string>().ToList();
            Flows.OverlayLabel.Set(backend, names, args);
        } catch {
            // overlay is best effort
        }
    }

    private string ResolveInstance(string roleOrName) =>
        (string?) _context["instances"]?[roleOrName] ?? roleOrName;

    private async Task<bool> RunPhase(string phase, bool abortOnFailure) {
        if (scenario[phase] is not JsonArray steps || steps.Count == 0) return true;
        var ok = true;
        for (var i = 0; i < steps.Count; i++) {
            var raw = (JsonObject) steps[i]!;
            if (_ct.IsCancellationRequested) {
                Record(phase, i, raw, "skipped", 0, "scenario timeout", null, null);
                continue;
            }

            var sw = Stopwatch.StartNew();
            _previousStepStartSeq = _currentStepStartSeq;
            _currentStepStartSeq = await backend.LatestEventSeq();
            if ((string?) raw["id"] is { } id) _stepStartSeq[id] = _currentStepStartSeq;
            LabelStep(phase, i, steps.Count, raw);

            StepOutcome outcome;
            try {
                if (raw["skip"] is { } skip && Condition(skip)) {
                    Record(phase, i, raw, "skipped", 0, "skip condition true", null, null);
                    continue;
                }

                // A present-but-null "if" (e.g. a flow parameter set to null) counts as false.
                if (raw.ContainsKey("if") && (raw["if"] is not { } cond || !Condition(cond))) {
                    Record(phase, i, raw, "skipped", 0, "'if' condition false", null, null);
                    continue;
                }

                // A changed single-player save stops a running flow here; teardown goes on (the daemon refuses
                // whatever is not harmless)
                if (phase != "teardown" && (string?) scenario["name"] != "flow to-main-menu" && Flows.SaveAlert.Active) {
                    throw new Flows.SaveAlertException(Flows.SaveAlert.Message());
                }

                outcome = await ExecuteStep(raw);
            } catch (Flows.SaveAlertException e) when (phase == "teardown") {
                Record(phase, i, raw, "error", sw.ElapsedMilliseconds, e.Message, null, null);
                ok = false;
                continue;
            } catch (ScenarioException e) {
                outcome = StepOutcome.Error(e.Message);
            } catch (HubException e) {
                outcome = StepOutcome.Error($"{e.Code}: {e.Message}");
            } catch (HttpRequestException e) {
                outcome = StepOutcome.Error($"daemon unreachable: {e.Message}");
            } catch (OperationCanceledException) {
                outcome = StepOutcome.Error("cancelled (scenario timeout)");
            } catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException) {
                outcome = StepOutcome.Error($"{e.GetType().Name}: {e.Message}");
            }

            // "optional": a failed check is not a failure; the step is reported as skipped and saveAs is cleared.
            var optional = (bool?) raw["optional"] == true;
            if (optional && outcome.Status == "failed") {
                if ((string?) raw["saveAs"] is { } clear) _context.Remove(clear);
                Record(phase, i, raw, "skipped", sw.ElapsedMilliseconds, "(optional) " + outcome.Message, null, outcome.Detail);
                continue;
            }

            // "print": a path into the step's result (e.g. "result" or "result.gridText"); printed to stdout.
            if ((string?) raw["print"] is { } printPath && outcome.Saved != null) {
                if (JsonPath.TrySelect(outcome.Saved, printPath, out var printed) && printed != null) {
                    // Maps render as text; a flat object of scalars as "name = value" lines (compact).
                    var text = printed is JsonObject po && po["rows"] is JsonArray
                        ? Program.MapText(po)
                        : printed is JsonObject flat && flat.Count > 0 && flat.All(kv => kv.Value is null or JsonValue)
                            ? string.Join("\n", flat.Select(kv => $"{kv.Key} = {JsonPath.Stringify(kv.Value) ?? "null"}"))
                            : printed is JsonArray sa && sa.Count > 0 && sa.All(e => e is JsonValue ev && ev.GetValueKind() == System.Text.Json.JsonValueKind.String)
                                ? string.Join("\n", sa.Select(e => (string?) e))
                                : printed is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : printed.ToJsonString(Json.Pretty);
                    foreach (var line in text.TrimEnd().Split('\n')) output.WriteLine("         | " + line);
                }
            }

            if (outcome.Saved != null && (string?) raw["saveAs"] is { } saveAs) {
                _context[saveAs] = outcome.Saved.DeepClone();
            }

            JsonObject? shots = null;
            if (outcome.Status is "failed" or "error" && phase != "teardown" && ScreenshotOnFailure) {
                shots = await FailureScreenshots(raw, phase, i);
            }

            Record(phase, i, raw, outcome.Status, sw.ElapsedMilliseconds, outcome.Message, outcome.Failures, outcome.Detail);
            if (shots is { Count: > 0 }) {
                ((JsonObject) _stepReports[^1]!)["screenshots"] = shots;
                output.WriteLine($"         screenshots: {string.Join(", ", shots.Select(kv => (string?) kv.Value))}");
            }
            if (outcome.Status is "failed" or "error" && (bool?) raw["continueOnFailure"] != true) {
                ok = false;
                // keepGoing: the failure counts (the run fails) but the following steps still run (e.g. cleanup).
                if (abortOnFailure && (bool?) raw["keepGoing"] != true) return false;
            }
        }

        return ok;
    }

    private bool ScreenshotOnFailure =>
        !options.NoScreenshots && (bool?) scenario["screenshotOnFailure"] != false;

    /// <summary>
    /// A step condition ("if"/"skip"): a value (interpolated, then truthy), an assertion object
    /// {"path", "op", "value"} evaluated against the scenario context, or an array of such assertions (all must hold).
    /// </summary>
    private bool Condition(JsonNode cond) {
        // {"all": [c1, c2]} / {"any": [...]}: combinations of conditions (used when includes carry if/skip).
        if (cond is JsonObject combo && combo.Count == 1 && combo["all"] is JsonArray all) {
            return all.All(c => c != null && Condition(c));
        }

        if (cond is JsonObject combo2 && combo2.Count == 1 && combo2["any"] is JsonArray any) {
            return any.Any(c => c != null && Condition(c));
        }

        var applied = Interpolator.Apply(cond, _context);
        return applied switch {
            JsonObject o when o.ContainsKey("op") || o.ContainsKey("path") || o.ContainsKey("left") =>
                Assertions.Evaluate(_context, o).Pass,
            JsonArray arr when arr.Count > 0 && arr.All(a => a is JsonObject) =>
                arr.OfType<JsonObject>().All(a => Assertions.Evaluate(_context, a).Pass),
            _ => Assertions.Truthy(applied)
        };
    }

    /// <summary>Screenshots of the instances a failed step involved (or all roles), saved next to the report.</summary>
    private async Task<JsonObject> FailureScreenshots(JsonObject raw, string phase, int index) {
        var saved = new JsonObject();
        List<string> roles;
        try {
            var on = Interpolator.Apply(raw["on"], _context);
            roles = on switch {
                JsonArray arr => arr.Select(n => (string) n!).ToList(),
                JsonValue v when v.TryGetValue<string>(out var r) && r != "*" => [r],
                _ => ((JsonObject) _context["instances"]!).Select(kv => kv.Key).ToList()
            };
        } catch (Exception) {
            return saved;
        }

        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.ReportPath ?? Path.Combine(Program.ReportDir(), "x.json")))!, "screenshots");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        foreach (var role in roles.Distinct()) {
            try {
                var resp = await backend.Call(ResolveInstance(role), "screenshot", new JsonObject(), 15000);
                if ((bool?) resp["ok"] != true || (string?) resp["result"]?["data"] is not { } data) continue;
                Directory.CreateDirectory(dir);
                var format = (string?) resp["result"]?["format"] ?? "jpg";
                var path = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-fail-{phase}{index}-{Safe(role)}.{format}");
                await File.WriteAllBytesAsync(path, Convert.FromBase64String(data), cts.Token);
                saved[role] = path;
                CountScreenshot(role, resp, path, "failure");
            } catch (Exception) {
                // best effort (instance gone, daemon unreachable, ...)
            }
        }

        return saved;
    }

    private static string Safe(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private void Record(string phase, int index, JsonObject raw, string status, long ms, string? message, JsonArray? failures, JsonNode? detail) {
        var label = (string?) raw["name"] ?? (string?) raw["id"] ?? Describe(raw);
        if (label.Contains("${", StringComparison.Ordinal)) {
            try {
                label = JsonPath.Stringify(Interpolator.ApplyString(label, _context)) ?? label;
            } catch (Exception) {
                // keep the raw label
            }
        }
        var rep = new JsonObject {
            ["phase"] = phase,
            ["index"] = index,
            ["id"] = (string?) raw["id"],
            ["name"] = label,
            ["do"] = (string?) raw["do"],
            ["status"] = status,
            ["durationMs"] = ms,
            ["message"] = message,
            ["failures"] = failures?.DeepClone(),
            ["detail"] = Truncate(detail?.DeepClone())
        };
        _stepReports.Add(rep);
        if (options.Quiet && status is "passed" or "skipped") return;
        if (status == "skipped" && !options.Verbose) return; // counted in the summary, listed in the report
        var tag = status switch { "passed" => "PASS", "failed" => "FAIL", "error" => "ERR ", _ => "SKIP" };
        output.WriteLine($"  [{phase}] {tag} {label} ({ms / 1000.0:0.0}s){(status != "passed" && message != null ? ": " + message : "")}");
        if (failures != null && status != "passed") {
            foreach (var f in failures.OfType<JsonObject>()) {
                output.WriteLine($"         - {f["assertion"]} (actual: {Short(f["actual"])})");
            }
        }
    }

    private static string Describe(JsonObject raw) {
        var type = (string?) raw["do"] ?? "?";
        return type switch {
            "call" or "waitFor" => $"{type} {raw["on"]?.ToJsonString(Json.Compact).Trim('"')} {raw["command"]}",
            "waitEvent" or "expectNoEvent" => $"{type} {raw["on"]?.ToString() ?? "*"} {raw["match"]?.ToJsonString(Json.Compact)}",
            "ssmpServer" => $"ssmpServer {raw["action"]}",
            "sleep" => $"sleep {raw["ms"]}ms",
            _ => type
        };
    }

    private static string Short(JsonNode? n) {
        var s = n?.ToJsonString(Json.Compact) ?? "<missing>";
        return s.Length > 200 ? s[..197] + "..." : s;
    }

    /// <summary>Replaces very long strings (screenshots) so reports stay readable.</summary>
    private static JsonNode? Truncate(JsonNode? node) {
        switch (node) {
            case JsonObject o:
                foreach (var key in o.Select(kv => kv.Key).ToList()) o[key] = Truncate(o[key]?.DeepClone());
                return o;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++) a[i] = Truncate(a[i]?.DeepClone());
                return a;
            case JsonValue v when v.TryGetValue<string>(out var s) && s.Length > 4096:
                return JsonValue.Create($"<{s.Length} chars omitted>");
            default:
                return node;
        }
    }

    // Steps -----------------------------------------------------------------------------------------------------------

    private sealed record StepOutcome(string Status, string? Message, JsonArray? Failures, JsonNode? Detail, JsonNode? Saved) {
        public static StepOutcome Pass(JsonNode? detail = null, JsonNode? saved = null, string? message = null) =>
            new("passed", message, null, detail, saved ?? detail);

        public static StepOutcome Fail(string message, JsonArray? failures = null, JsonNode? detail = null) =>
            new("failed", message, failures, detail, detail);

        public static StepOutcome Error(string message) => new("error", message, null, null, null);
    }

    private async Task<StepOutcome> ExecuteStep(JsonObject raw) {
        // Assertion arrays are interpolated lazily per evaluation; everything else once, now.
        var step = (JsonObject) Interpolator.Apply(raw, _context)!;
        var type = (string?) step["do"];
        return type switch {
            "waitInstances" => await WaitInstances(step),
            "call" => await CallStep(step),
            "waitFor" => await WaitForStep(step),
            "waitEvent" => await WaitEventStep(step, expectAbsent: false),
            "expectNoEvent" => await WaitEventStep(step, expectAbsent: true),
            "assert" => AssertStep(step),
            "sleep" => await SleepStep(step),
            "ssmpServer" => await SsmpServerStep(step),
            "log" => LogStep(step),
            // "set": store an (interpolated) value under saveAs, e.g. to pick roles at runtime with "if".
            "set" => StepOutcome.Pass(step["value"]?.DeepClone()),
            "screenshot" => await ScreenshotStep(step),
            // uniqueUsernames: on=[instances] (roles ok), names=[explicit name per instance, '' = settings/default]: makes the SSMP settings usernames unique.
            "uniqueUsernames" => await UniqueUsernamesStep(step),
            // spawnParity: action=start (on=[host, client]) records HealthManager objects appearing on each instance; action=stop compares them
            // (host-only / client-only spawns, with the spawning type/mechanism from the census summoners). allowDiff=true only reports.
            "spawnParity" => await SpawnParityStep(step),
            // recipe: on=[instances], name=RECIPE | scene=SCENE and/or boss=ID (all recipes matching, see README "Driver guide"). Fails if a recipe step failed.
            "recipe" => await RecipeStep(step),
            // engage: on, bossName, [boss=id for the recipe name], [battleScene], [waitMs=60000], [writeRecipe=true], [walk=true], [events=true]. Starts a boss fight that did not
            // start by itself (walk into the triggers, then send start-like FSM events that exist in the FSMs' current states) and verifies it; see Flows/Engage.cs.
            "engage" => await EngageStep(step),
            // arena: on (+ otherInstance), bossName, [phase=start], [arenaMinX arenaMaxX arenaX arenaY], [arenaRef=boss|arena], [place=true], [waitMs=15000], [settleMs=800]. Both heroes into the arena, boss in view; never fails (warnings), see Flows/Arena.cs.
            "arena" => await ArenaStep(step),
            // arenaCompare: on (host), otherInstance, [bossName], [phase=start|end], [delayMs], [againMs=5000]. Doors, battle progress and corpses on both games
            // (plugin arena/state, Flows/ArenaSync.cs). Differences are WARNING lines and report fields; never fails.
            "arenaCompare" => await ArenaCompareStep(step),
            // unstick: on, bossName, [graceMs=10000], [maxEvents=12], [endStates=[...]]. A boss that stays alive after graceMs (lost ZERO HP event): sends the non-denied transition events
            // of its own Control FSM once each (evidence logged); never fails (the following death wait is the verdict); see Flows/Unstick.cs.
            "unstick" => await UnstickStep(step),
            // dyingPhase: on (observed: the scene host's real boss), hitOn (killer), bossName, amount, [waitMs=20000], [gapMs=10000], [maxHits=3], [endStates]. Waits WITHOUT hitting, then single hits; see Flows/DyingPhase.cs. Never fails.
            "dyingPhase" => await DyingPhaseStep(step),
            // parry: on (scene host, observed + QuickCast injected), hitOn (killer), bossName, readyState ('Parry Ready'), [fsm=Control] [action=QuickCast] [pressMs=250] [nudgeFsm='Death Control'] [nudgeState=Ready] [nudgeHits=6] [timeoutMs=120000] [endStates]. See Flows/Parry.cs. Never fails.
            "parry" => await ParryStep(step),
            // originals: on, action=record|restore, [flags=[PlayerData names]], [items=["Scene|id"]], [tag]. Durable original values of what a boss test changes (Flows/Originals.cs); restore FAILS when a value is not back.
            "originals" => await OriginalsStep(step),
            _ => StepOutcome.Error($"Unknown step type '{type}'")
        };
    }

    private static JsonArray Check(JsonNode? subject, JsonArray? assertions) {
        var failures = new JsonArray();
        if (assertions == null) return failures;
        foreach (var a in assertions.OfType<JsonObject>()) {
            var r = Assertions.Evaluate(subject, a);
            if (!r.Pass) failures.Add(new JsonObject { ["assertion"] = r.Description, ["actual"] = r.Actual });
        }

        return failures;
    }

    private List<string> Targets(JsonObject step) => step["on"] switch {
        JsonArray arr => arr.Select(n => (string) n!).ToList(),
        { } n => [(string) n!],
        _ => throw new ScenarioException("step needs 'on'")
    };

    private readonly Dictionary<string, Flows.SpawnParity> _parities = new();

    private async Task<StepOutcome> SpawnParityStep(JsonObject step) {
        var inst = Targets(step).Select(ResolveInstance).ToList();
        if (inst.Count != 2) return StepOutcome.Error("spawnParity needs on=[host, client]");
        var key = (string?) step["key"] ?? "default";
        if (((string?) step["action"] ?? "start") == "start") {
            var p = new Flows.SpawnParity(backend, inst, (int?) step["pollMs"] ?? 500, (string?) step["census"], (step["ignore"] as JsonArray)?.Select(x => (string) x!));
            await p.Start();
            _parities[key] = p;
            return StepOutcome.Pass(new JsonObject { ["started"] = true });
        }

        if (!_parities.Remove(key, out var running)) return StepOutcome.Error($"spawnParity stop: no running window '{key}'");
        var r = await running.Stop(inst[0], inst[1]);
        var msg = Flows.SpawnParity.Summary(r);
        return (bool?) r["ok"] == true || (step["allowDiff"]?.ToString() ?? "").ToLowerInvariant() == "true" ? StepOutcome.Pass(r, null, msg) : StepOutcome.Fail(msg, null, r);
    }

    private async Task<StepOutcome> UniqueUsernamesStep(JsonObject step) {
        var inst = Targets(step).Select(ResolveInstance).ToList();
        var explicitNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (step["names"] is JsonArray na) {
            for (var i = 0; i < na.Count && i < inst.Count; i++) if ((string?) na[i] is { Length: > 0 } nv) explicitNames[inst[i]] = nv;
        }

        var r = await Flows.Usernames.Ensure(backend, inst, explicitNames);
        return (bool?) r["ok"] == true ? StepOutcome.Pass(r) : StepOutcome.Fail((string?) r["error"] ?? "usernames not unique", null, r);
    }

    private async Task<StepOutcome> WaitInstances(JsonObject step) {
        var roles = step["on"] != null ? Targets(step) : ((JsonObject) _context["instances"]!).Select(kv => kv.Key).ToList();
        var names = roles.Select(ResolveInstance).ToList();
        var timeout = (int?) step["timeoutMs"] ?? 120000;
        var sw = Stopwatch.StartNew();
        List<string> missing;
        JsonArray instances;
        // "absent": true waits until the instances are gone instead (e.g. after game/quit).
        var absent = (bool?) step["absent"] == true;
        do {
            instances = await backend.Instances();
            var connected = instances.Select(i => ((string?) i?["instance"])?.ToLowerInvariant()).ToHashSet();
            missing = names.Where(n => connected.Contains(n.ToLowerInvariant()) == absent).ToList();
            if (missing.Count == 0) return StepOutcome.Pass(instances);
            await Task.Delay(500, _ct);
        } while (sw.ElapsedMilliseconds < timeout);

        return StepOutcome.Fail(
            $"instances {(absent ? "still connected" : "not connected")} after {timeout} ms: {string.Join(", ", missing)}",
            null, instances);
    }

    private async Task<JsonObject> Call(string target, JsonObject step) {
        var timeout = (int?) step["timeoutMs"] ?? Defaults("callTimeoutMs", DefaultCallTimeoutMs);
        return await backend.Call(ResolveInstance(target), (string) step["command"]!, step["args"] as JsonObject, timeout);
    }

    /// <summary>Runs a command on one or more targets; for multiple targets the result is {role: response}.</summary>
    private async Task<StepOutcome> CallStep(JsonObject step) {
        var targets = Targets(step);
        var allowError = (bool?) step["allowError"] ?? false;
        var expect = step["expect"] as JsonArray;
        var responses = await Task.WhenAll(targets.Select(t => Call(t, step)));
        var failures = new JsonArray();
        var combined = new JsonObject();
        for (var i = 0; i < targets.Count; i++) {
            var resp = responses[i];
            combined[targets[i]] = resp;
            if (!allowError && (bool?) resp["ok"] != true) {
                failures.Add(new JsonObject {
                    ["assertion"] = $"{targets[i]}: command succeeded",
                    ["actual"] = resp["error"]?.DeepClone()
                });
                continue;
            }

            foreach (var f in Check(resp, expect)) {
                var fo = (JsonObject) f!.DeepClone();
                fo["assertion"] = $"{targets[i]}: {fo["assertion"]}";
                failures.Add(fo);
            }
        }

        JsonNode saved = targets.Count == 1 && step["on"] is not JsonArray ? responses[0] : combined;
        if (failures.Count == 0) return StepOutcome.Pass(saved);
        // A command that failed says why: that belongs on the FAIL line itself
        var errors = allowError ? [] : targets.Select((t, i) => (t, r: responses[i])).Where(x => (bool?) x.r["ok"] != true)
            .Select(x => $"{x.t}: {(string?) x.r["error"]?["code"]}: {(string?) x.r["error"]?["message"]}").ToList();
        return StepOutcome.Fail(errors.Count > 0 ? string.Join("; ", errors) : $"{failures.Count} expectation(s) failed", failures, saved);
    }

    private async Task<StepOutcome> WaitForStep(JsonObject step) {
        var timeout = (int?) step["timeoutMs"] ?? Defaults("waitTimeoutMs", DefaultWaitTimeoutMs);
        var interval = (int?) step["intervalMs"] ?? Defaults("pollIntervalMs", 500);
        var callTimeout = Math.Min(timeout, Defaults("callTimeoutMs", DefaultCallTimeoutMs));
        var targets = Targets(step);
        var until = step["until"] as JsonArray;
        var sw = Stopwatch.StartNew();
        JsonObject last = new();
        JsonArray failures = [];
        var actions = new JsonArray();
        var attempts = 0;
        JsonArray? previousStable = null;
        var trace = PollTrace.FromStep(step["trace"]);
        while (true) {
            attempts++;
            var callStep = (JsonObject) step.DeepClone();
            callStep.Remove("trace");
            callStep["timeoutMs"] = callTimeout;
            var responses = await Task.WhenAll(targets.Select(t => Call(t, callStep)));
            failures = [];
            last = new JsonObject();
            JsonNode subject;
            if (targets.Count == 1 && step["on"] is not JsonArray) {
                subject = responses[0];
                if ((bool?) responses[0]["ok"] != true) {
                    failures.Add(new JsonObject { ["assertion"] = "command succeeded", ["actual"] = responses[0]["error"]?.DeepClone() });
                }
            } else {
                for (var i = 0; i < targets.Count; i++) last[targets[i]] = responses[i];
                subject = last;
            }

            if (failures.Count == 0) {
                // For multi-target steps assertion paths start with the role: "host.result.hp".
                failures = Check(subject, until);
            }

            last = subject as JsonObject ?? last;
            if (trace.Active) trace.Add(sw.Elapsed.TotalSeconds, subject);
            // Fail fast when a polled status shows the hero dead (instead of running into the timeout), unless the
            // step allows it ("allowDead": true, e.g. waiting for a respawn).
            if (failures.Count > 0 && (string?) step["command"] == "status" && (bool?) step["allowDead"] != true) {
                var dead = targets.Count == 1 && step["on"] is not JsonArray
                    ? ((bool?) responses[0]["result"]?["hero"]?["dead"] == true ? targets[0] : null)
                    : targets.Where((t, i) => (bool?) responses[i]["result"]?["hero"]?["dead"] == true).FirstOrDefault();
                if (dead != null) {
                    return StepOutcome.Fail($"hero died on {dead} (use hero/respawn-wait; allowDead: true to keep waiting)",
                        failures, last);
                }
            }

            // "stable": [paths]: the values at these paths must also be unchanged since the previous (passing) poll.
            if (failures.Count == 0 && step["stable"] is JsonArray stablePaths) {
                var snapshot = new JsonArray(stablePaths.Select(p => {
                    var path = (string?) p ?? "";
                    return JsonPath.TrySelect(subject, path, out var v) ? v?.DeepClone() : null;
                }).ToArray());
                var same = previousStable != null && JsonNode.DeepEquals(previousStable, snapshot);
                previousStable = snapshot;
                if (!same) failures.Add(new JsonObject { ["assertion"] = "stable across two polls: " + string.Join(", ", stablePaths), ["actual"] = snapshot.DeepClone() });
            } else if (step["stable"] is JsonArray) {
                previousStable = null;
            }

            // "quiet": {on, match, where?, ms}: no matching event from those instances within the last ms.
            if (failures.Count == 0 && step["quiet"] is JsonObject quiet && await QuietFailure(quiet) is { } qf) failures.Add(qf);

            if (failures.Count == 0) {
                if (actions.Count > 0) last["meanwhile"] = actions.DeepClone();
                return StepOutcome.Pass(last, message: $"after {attempts} attempt(s)" +
                                                       (actions.Count > 0 ? $", {actions.Count} meanwhile action(s)" : "") + (ProbeSummary(actions) is { Length: > 0 } ps ? $" [{ps}]" : ""));
            }

            if (sw.ElapsedMilliseconds + interval > timeout) break;
            // "meanwhile": [{when: assertion(s) on the poll result, on?, command, args?, timeoutMs?, name?}]: while the
            // condition is not met, run the first entry whose "when" holds (e.g. press a button during a cutscene).
            if (step["meanwhile"] is JsonArray meanwhile && await Meanwhile(meanwhile, subject, targets[0], actions)) {
                await Task.Delay(Math.Min(interval, 250), _ct);
                continue;
            }

            await Task.Delay(interval, _ct);
        }

        if (actions.Count > 0) last["meanwhile"] = actions.DeepClone();
        if (trace.Active) last["trace"] = trace.ToJson();
        return StepOutcome.Fail($"condition not met within {timeout} ms ({attempts} attempts" +
                                (actions.Count > 0 ? $", {actions.Count} meanwhile action(s)" : "") + ")" + (ProbeSummary(actions) is { Length: > 0 } ps2 ? $" [{ps2}]" : "") + (trace.Active ? "; " + trace.Summary() : ""), failures, last);
    }

    /// <summary>
    /// waitFor "quiet": null if none of the instances in quiet.on (string or array) sent an event matching quiet.match
    /// (+ quiet.where) within the last quiet.ms (default 1500) by daemon receive time; else a failure entry.
    /// </summary>
    private async Task<JsonObject?> QuietFailure(JsonObject quiet) {
        var ms = (int?) quiet["ms"] ?? 1500;
        var ons = quiet["on"] is JsonArray arr ? arr.Select(x => (string?) x).OfType<string>().ToList()
            : [(string?) quiet["on"] ?? "*"];
        var assertions = new JsonArray();
        foreach (var a in Assertions.FromMatch(quiet["match"] as JsonObject)) assertions.Add(a);
        if (quiet["where"] is JsonArray where) {
            foreach (var a in where) assertions.Add(a?.DeepClone());
        }

        foreach (var on in ons.Where(o => o.Length > 0)) {
            var source = on == "*" ? null : ResolveInstance(on);
            var resp = await backend.Events(source, -1, 500);
            DateTime? newest = null;
            foreach (var e in (resp["events"] as JsonArray ?? []).OfType<JsonObject>()) {
                if (Check(e, assertions).Count != 0) continue;
                if (DateTime.TryParse((string?) e["receivedAt"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) &&
                    (newest == null || t > newest)) newest = t;
            }

            if (newest != null && (DateTime.UtcNow - newest.Value.ToUniversalTime()).TotalMilliseconds < ms) {
                return new JsonObject {
                    ["assertion"] = $"quiet: no matching event from {on} for {ms} ms",
                    ["actual"] = $"last one {(int) (DateTime.UtcNow - newest.Value.ToUniversalTime()).TotalMilliseconds} ms ago"
                };
            }
        }

        return null;
    }

    /// <summary>Runs the first matching "meanwhile" action of a waitFor; returns false if none matched.</summary>
    private async Task<bool> Meanwhile(JsonArray entries, JsonNode subject, string defaultTarget, JsonArray actions) {
        var index = -1;
        foreach (var entry in entries.OfType<JsonObject>()) {
            index++;
            // "maxRuns": after that many runs in this step the entry is skipped (a fallback entry below takes over).
            if ((int?) entry["maxRuns"] is { } maxRuns &&
                actions.OfType<JsonObject>().Count(x => (int?) x["entry"] == index) >= maxRuns) continue;
            var when = entry["when"] switch {
                JsonObject o => new JsonArray(o.DeepClone()),
                JsonArray a => (JsonArray) a.DeepClone(),
                null => new JsonArray(),
                _ => throw new ScenarioException("meanwhile.when must be an assertion or an array of assertions")
            };
            if (Check(subject, when).Count > 0) continue;
            // "every": ms: this entry runs at most once per that interval (measured from its previous run in this step).
            if (IntOf(entry["every"], 0) is > 0 and var every && actions.OfType<JsonObject>().LastOrDefault(x => (int?) x["entry"] == index)?["atUtc"] is { } lastAt
                && DateTime.TryParse((string?) lastAt, null, System.Globalization.DateTimeStyles.RoundtripKind, out var lastRun) && (DateTime.UtcNow - lastRun.ToUniversalTime()).TotalMilliseconds < every) continue;
            var target = (string?) entry["on"] ?? defaultTarget;
            var call = new JsonObject {
                ["command"] = entry["command"]?.DeepClone() ?? throw new ScenarioException("meanwhile entry needs 'command'"),
                ["args"] = entry["args"]?.DeepClone(),
                ["timeoutMs"] = entry["timeoutMs"]?.DeepClone()
            };
            var resp = await Call(target, call);
            var label = (string?) entry["name"] ?? $"{target} {entry["command"]}";
            var action = new JsonObject {
                ["entry"] = index, ["action"] = label, ["ok"] = (bool?) resp["ok"] == true, ["error"] = resp["error"]?.DeepClone(),
                ["result"] = Truncate(resp["result"]?.DeepClone()), ["atUtc"] = DateTime.UtcNow.ToString("o")
            };
            // "probe": true: an evidence hit sent while the target only looks immune; what it really took off is recorded (appliedDamage, else hpBefore - hpAfter).
            if ((bool?) entry["probe"] == true) {
                action["probe"] = true;
                action["applied"] = ProbeApplied(resp["result"]);
            }

            actions.Add(action);
            if (options.Verbose) output.WriteLine($"         meanwhile: {label}{((bool?) resp["ok"] == true ? "" : " (failed)")}");
            return true;
        }

        return false;
    }

    /// <summary>Damage a probe hit really applied: result.appliedDamage, else hpBefore - hpAfter; null when the result has neither.</summary>
    public static double? ProbeApplied(JsonNode? result) {
        if (HarnessCli.Flows.Hx.Num(result?["appliedDamage"]) is { } a) return a;
        var b = HarnessCli.Flows.Hx.Num(result?["hpBefore"]); var af = HarnessCli.Flows.Hx.Num(result?["hpAfter"]);
        return b != null && af != null ? b - af : null;
    }

    /// <summary>"3 probe hit(s) while the target looked invincible, 2 applied damage" for the step message; empty when no probe ran.</summary>
    public static string ProbeSummary(JsonArray actions) {
        var probes = actions.OfType<JsonObject>().Where(x => (bool?) x["probe"] == true).ToList();
        if (probes.Count == 0) return "";
        var applied = probes.Count(x => (x["applied"]?.GetValue<double>() ?? 0) > 0);
        return $"{probes.Count} probe hit(s) while it looked invincible, {applied} applied damage" + (applied == 0 ? " (immune in the game's own gate)" : applied == probes.Count ? " (the invincible flag did not block)" : "");
    }

    private long ResolveSince(JsonObject step) {
        var since = (string?) step["since"] ?? "prev";
        return since switch {
            "prev" => _previousStepStartSeq,
            "start" => _scenarioStartSeq,
            "now" => _currentStepStartSeq,
            _ when _stepStartSeq.TryGetValue(since, out var s) => s,
            _ => throw new ScenarioException($"since: unknown step id '{since}' (use prev, start, now or a previous step id)")
        };
    }

    private async Task<StepOutcome> WaitEventStep(JsonObject step, bool expectAbsent) {
        var on = (string?) step["on"] ?? "*";
        string? source = on == "*" ? null : ResolveInstance(on);
        var timeout = (int?) step[expectAbsent ? "withinMs" : "timeoutMs"] ??
                      (expectAbsent ? 5000 : Defaults("waitTimeoutMs", DefaultWaitTimeoutMs));
        var needed = (int?) step["count"] ?? 1;
        var assertions = new JsonArray();
        foreach (var a in Assertions.FromMatch(step["match"] as JsonObject)) assertions.Add(a);
        if (step["where"] is JsonArray where) {
            foreach (var a in where) assertions.Add(a?.DeepClone());
        }

        // failOn {match?, where?, reason, verdict?}: an event that means the awaited one will never come (e.g. the client died but spawned no corpse). Ends the wait at once as a failure
        // with that reason and detail.verdict, instead of running into the timeout. waitEvent only; the awaited event itself wins when one event matches both.
        var failOn = !expectAbsent ? step["failOn"] as JsonObject : null;
        var failAssertions = new JsonArray();
        if (failOn != null) {
            foreach (var a in Assertions.FromMatch(failOn["match"] as JsonObject)) failAssertions.Add(a);
            if (failOn["where"] is JsonArray fw) foreach (var a in fw) failAssertions.Add(a?.DeepClone());
        }

        var cursor = ResolveSince(step);
        var sw = Stopwatch.StartNew();
        var matched = new JsonArray();
        var scanned = 0;
        while (true) {
            var resp = await backend.Events(source, cursor, 2000);
            foreach (var e in ((JsonArray) resp["events"]!).OfType<JsonObject>()) {
                scanned++;
                cursor = Math.Max(cursor, (long?) e["seq"] ?? cursor);
                if (failAssertions.Count > 0 && Check(e, assertions).Count != 0 && Check(e, failAssertions).Count == 0) {
                    return StepOutcome.Fail((string?) failOn!["reason"] ?? "failOn event arrived", null,
                        new JsonObject { ["verdict"] = (string?) failOn["verdict"] ?? "fail-on-event", ["event"] = e.DeepClone() });
                }

                if (Check(e, assertions).Count == 0) {
                    matched.Add(e.DeepClone());
                    if (expectAbsent) {
                        return StepOutcome.Fail("unexpected matching event", null, e.DeepClone());
                    }

                    if (matched.Count >= needed) {
                        JsonNode saved = needed == 1 ? e.DeepClone() : matched;
                        return StepOutcome.Pass(saved);
                    }
                }
            }

            cursor = Math.Max(cursor, (long?) resp["lastSeq"] ?? cursor);
            if (sw.ElapsedMilliseconds > timeout) break;
            await Task.Delay(250, _ct);
        }

        return expectAbsent
            ? StepOutcome.Pass(null, message: $"no matching event in {timeout} ms")
            : StepOutcome.Fail($"{matched.Count}/{needed} matching event(s) from '{on}' within {timeout} ms (scanned {scanned})",
                null, new JsonObject { ["matched"] = matched, ["criteria"] = assertions });
    }

    private StepOutcome AssertStep(JsonObject step) {
        var failures = Check(_context, step["that"] as JsonArray);
        return failures.Count == 0 ? StepOutcome.Pass() : StepOutcome.Fail($"{failures.Count} assertion(s) failed", failures);
    }

    private async Task<StepOutcome> RecipeStep(JsonObject step) {
        var lines = new JsonArray();
        var failures = new List<string>();
        foreach (var t in Targets(step)) {
            var inst = ResolveInstance(t);
            if ((string?) step["name"] is { } name) {
                var r = Flows.Recipes.LoadAll().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (r == null) { failures.Add($"no recipe '{name}'"); continue; }
                var f = await Flows.Recipes.Run(backend, inst, r, (string?) step["scene"], (string?) step["boss"], l => lines.Add(l), _ct);
                if (f != null) failures.Add($"{r.Name}: {f}");
            } else {
                var (_, failed) = await Flows.Recipes.RunMatching(backend, inst, (string?) step["scene"], (string?) step["boss"], l => lines.Add(l));
                failures.AddRange(failed);
            }
        }

        return failures.Count == 0 ? StepOutcome.Pass(lines) : StepOutcome.Fail(string.Join("; ", failures), null, lines);
    }

    private async Task<StepOutcome> EngageStep(JsonObject step) {
        var name = (string?) step["bossName"] ?? throw new ScenarioException("engage needs bossName");
        bool Flag(string k, bool d) => step[k] is null ? d : (step[k]?.ToString() ?? "").ToLowerInvariant() is not ("false" or "0" or "");
        var results = new JsonArray();
        var failed = new List<string>();
        var otherName = step["otherInstance"]?.ToString() is { Length: > 0 } oi ? ResolveInstance(oi) : null;
        foreach (var t in Targets(step)) {
            var inst = ResolveInstance(t);
            // The arena only starts on the scene host's game: judge (and engage) there, not on a fixed first game.
            if (otherName != null && otherName != inst) {
                var mine = Flows.Hx.R(await Flows.Hx.Call(backend, inst, "ssmp/status", null, 8000))?["isSceneHost"]?.GetValue<bool>();
                var theirs = Flows.Hx.R(await Flows.Hx.Call(backend, otherName, "ssmp/status", null, 8000))?["isSceneHost"]?.GetValue<bool>();
                var pick = Flows.Engage.PickSceneHost(inst, otherName, mine, theirs);
                output.WriteLine($"         > engage: scene host check: {inst}={mine?.ToString() ?? "?"}, {otherName}={theirs?.ToString() ?? "?"} -> engage on {pick}");
                inst = pick;
            }

            var r = await Flows.Engage.Run(backend, inst, name, (string?) step["boss"], (string?) step["battleScene"], (int?) step["waitMs"] ?? 60000,
                Flag("writeRecipe", true), Flag("walk", true), Flag("events", true), _ct, step["graceMs"] is null ? null : IntOf(step["graceMs"], 0));
            foreach (var l in r["lines"] as JsonArray ?? []) output.WriteLine($"         > engage {inst}: {l}");
            results.Add(r);
            if ((bool?) r["engaged"] != true) failed.Add($"{inst}: not engaged");
        }

        var summary = string.Join("; ", results.OfType<JsonObject>().Select(r => $"engaged={r["engaged"]} ({r["method"]})"));
        return failed.Count == 0 ? StepOutcome.Pass(results, null, summary) : StepOutcome.Fail($"fight not engaged ({string.Join("; ", failed)}); evidence above", null, results);
    }

    private async Task<StepOutcome> ArenaStep(JsonObject step) {
        var name = (string?) step["bossName"] ?? throw new ScenarioException("arena needs bossName");
        double? D(string k) => step[k]?.ToString() is { Length: > 0 } t && double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
        var insts = Targets(step).Select(ResolveInstance).ToList();
        if (step["otherInstance"]?.ToString() is { Length: > 0 } oi && ResolveInstance(oi) is var o && !insts.Contains(o)) insts.Add(o);
        var r = await Flows.Arena.Run(backend, insts, name, (string?) step["phase"] ?? "start", new Flows.Arena.Data(D("arenaMinX"), D("arenaMaxX"), D("arenaX"), D("arenaY")),
            step["arenaRef"]?.ToString() == "arena", step["place"]?.ToString() is not ("false" or "0"), IntOf(step["waitMs"], 15000), IntOf(step["settleMs"], 800), _ct);
        foreach (var l in r["lines"] as JsonArray ?? []) output.WriteLine($"         > arena {l}");
        // Never a failure: a hero that cannot be placed is a warning in the message (the boss verdict is separate).
        return StepOutcome.Pass(r, null, (string?) r["summary"]);
    }

    private async Task<StepOutcome> ArenaCompareStep(JsonObject step) {
        var host = ResolveInstance(Targets(step)[0]);
        if (step["otherInstance"]?.ToString() is not { Length: > 0 } other) return StepOutcome.Pass(null, null, "no second instance: nothing to compare");
        var end = step["phase"]?.ToString() == "end";
        var r = await Flows.ArenaSync.Run(backend, host, ResolveInstance(other), step["bossName"]?.ToString(), end, IntOf(step["delayMs"], 0), IntOf(step["againMs"], 5000), _ct);
        var warnings = (r["warnings"] as JsonArray ?? []).Select(n => n!.ToString()).ToList();
        foreach (var w in warnings) {
            output.WriteLine($"         > WARNING arena ({(end ? "after the defeat" : "fight started")}): {w}");
            Flows.FlowContext.Result.Issues.Add($"WARNING arena ({(end ? "end" : "start")}): {w}");
        }

        return StepOutcome.Pass(r, null, warnings.Count > 0 ? $"WARNING: {warnings.Count} arena difference(s): {string.Join("; ", warnings.Take(3))}" : (r["skipped"] as JsonArray)?.Count > 0 ? "arena: " + string.Join("; ", r["skipped"]!.AsArray().Select(n => n!.ToString())) : "arena: same on both");
    }

    private static int IntOf(JsonNode? n, int def) => n != null && int.TryParse(n.ToString(), out var v) ? v : def;

    private async Task<StepOutcome> UnstickStep(JsonObject step) {
        var name = (string?) step["bossName"] ?? throw new ScenarioException("unstick needs bossName");
        var ends = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in step["endStates"] as JsonArray ?? []) if (n?.ToString() is { Length: > 0 } es && es != "__none__") ends.Add(es);
        var results = new JsonArray();
        foreach (var t in Targets(step)) {
            var inst = ResolveInstance(t);
            var r = await Flows.Unstick.Run(backend, inst, name, IntOf(step["graceMs"], 10000), IntOf(step["maxEvents"], 12), ends, _ct, (step["endFsm"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").Where(x => x.Contains('=') && x != "__none__").ToList(),
                Flows.DefeatGuard.Build(backend, inst, null, step["endFsmMatch"]?.ToString(), step["endFsmState"]?.ToString()));
            foreach (var l in r["lines"] as JsonArray ?? []) output.WriteLine($"         > {inst}: {l}");
            results.Add(r);
        }

        return StepOutcome.Pass(results, null, string.Join("; ", results.OfType<JsonObject>().Select(r => (bool?) r["needed"] == true ? $"needed, sent {(r["sent"] as JsonArray)?.Count ?? 0} event(s)" : "not needed")));
    }

    private async Task<StepOutcome> DyingPhaseStep(JsonObject step) {
        var name = (string?) step["bossName"] ?? throw new ScenarioException("dyingPhase needs bossName");
        var ends = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in step["endStates"] as JsonArray ?? []) if (n?.ToString() is { Length: > 0 } es && es != "__none__") ends.Add(es);
        var observe = ResolveInstance((string?) step["on"] ?? throw new ScenarioException("dyingPhase needs on"));
        var hitOn = ResolveInstance((string?) step["hitOn"] ?? (string?) step["on"]!);
        var r = await Flows.DyingPhase.Run(backend, observe, hitOn, name, step["amount"], IntOf(step["waitMs"], 20000), IntOf(step["gapMs"], 10000), IntOf(step["maxHits"], 3), ends, l => output.WriteLine($"         > dying {name}: {l}"), _ct,
            step["finisher"]?.ToString() == "true", (step["endFsm"] as JsonArray ?? []).Select(n => n?.ToString() ?? "").Where(x => x.Contains('=') && x != "__none__").ToList(),
            Flows.DefeatGuard.Build(backend, observe, null, step["endFsmMatch"]?.ToString(), step["endFsmState"]?.ToString()));
        return StepOutcome.Pass(r, null, (string?) r["summary"]);
    }

    private async Task<StepOutcome> ParryStep(JsonObject step) {
        var name = (string?) step["bossName"] ?? throw new ScenarioException("parry needs bossName");
        var observe = ResolveInstance((string?) step["on"] ?? throw new ScenarioException("parry needs on"));
        var hitOn = ResolveInstance((string?) step["hitOn"] ?? (string?) step["on"]!);
        var ends = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in step["endStates"] as JsonArray ?? []) if (n?.ToString() is { Length: > 0 } es && es != "__none__") ends.Add(es);
        string Str(string k, string d) => step[k]?.ToString() is { Length: > 0 } v && v != "__none__" ? v : d;
        var spec = new Flows.Parry.Spec(Str("readyState", "Parry Ready"), Str("fsm", "Control"), Str("action", "QuickCast"), IntOf(step["pressMs"], 250), 1000, IntOf(step["maxPresses"], 6),
            Str("nudgeFsm", "Death Control"), Str("nudgeState", "Ready"), IntOf(step["nudgeHits"], 6), IntOf(step["nudgeGapMs"], 600), IntOf(step["nudgeAmount"], 1));
        var r = await Flows.Parry.Run(backend, observe, hitOn, name, spec, ends, IntOf(step["timeoutMs"], 120000), l => output.WriteLine($"         > parry {name}: {l}"), _ct, 120,
            Flows.DefeatGuard.Build(backend, observe, step["flag"]?.ToString(), step["endFsmMatch"]?.ToString(), step["endFsmState"]?.ToString()));
        return StepOutcome.Pass(r, null, (string?) r["summary"]);
    }

    private async Task<StepOutcome> OriginalsStep(JsonObject step) {
        var inst = ResolveInstance((string?) step["on"] ?? throw new ScenarioException("originals needs on"));
        var action = (string?) step["action"] ?? "record";
        void Log(string l) => output.WriteLine($"         > originals {inst}: {l}");
        IEnumerable<string> Strs(string key) => (step[key] as JsonArray ?? []).Select(n => n?.ToString() ?? "").Where(s => s.Length > 0 && s != "__none__");
        if (action == "record") {
            var r = await Flows.Originals.Record(backend, inst, Strs("flags"), Strs("items"), (string?) step["tag"] ?? "", Log);
            return StepOutcome.Pass(r, null, $"{r["added"]} new, {r["kept"]} kept{((bool?) r["resumed"] == true ? " (resumed an unrestored journal)" : "")}");
        }

        if (action != "restore") throw new ScenarioException("originals action must be record or restore");
        var rr = await Flows.Originals.Restore(backend, inst, Log);
        return (bool?) rr["ok"] == true ? StepOutcome.Pass(rr, null, "originals back") : StepOutcome.Fail("ORIGINALS NOT RESTORED: " + string.Join(" | ", (rr["mismatches"] as JsonArray ?? []).Select(m => m?.ToString())), null, rr);
    }

    private async Task<StepOutcome> SleepStep(JsonObject step) {
        await Task.Delay((int?) step["ms"] ?? 1000, _ct);
        return StepOutcome.Pass();
    }

    private async Task<StepOutcome> SsmpServerStep(JsonObject step) {
        var action = (string?) step["action"] ?? "status";
        var args = step["args"] as JsonObject ?? new JsonObject();
        if (action == "input") args["line"] = step["line"]?.DeepClone() ?? args["line"]?.DeepClone();
        var result = await backend.SsmpServer(action, args);
        if (action == "start" && (bool?) result["ready"] == false) {
            return StepOutcome.Fail((string?) result["error"] ?? "SSMPServer not ready", null, result);
        }

        return StepOutcome.Pass(result);
    }

    private StepOutcome LogStep(JsonObject step) {
        output.WriteLine($"         > {JsonPath.Stringify(step["message"])}");
        return StepOutcome.Pass();
    }

    private async Task<StepOutcome> ScreenshotStep(JsonObject step) {
        var targets = Targets(step);
        var dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.ReportPath ?? Path.Combine(Program.ReportDir(), "x.json")))!, "screenshots");
        Directory.CreateDirectory(dir);
        var saved = new JsonObject();
        foreach (var t in targets) {
            var resp = await backend.Call(ResolveInstance(t), "screenshot", step["args"] as JsonObject ?? new JsonObject(),
                (int?) step["timeoutMs"] ?? DefaultCallTimeoutMs);
            if ((bool?) resp["ok"] != true) return StepOutcome.Fail($"screenshot on {t} failed", null, resp);
            var format = (string?) resp["result"]?["format"] ?? "jpg";
            var path = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{t}-{(string?) step["label"] ?? "shot"}.{format}");
            await File.WriteAllBytesAsync(path, Convert.FromBase64String((string) resp["result"]!["data"]!));
            saved[t] = path;
            CountScreenshot(t, resp, path, "step");
        }

        return StepOutcome.Pass(saved);
    }
}
