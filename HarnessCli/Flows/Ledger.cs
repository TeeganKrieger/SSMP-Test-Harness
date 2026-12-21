using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HarnessCli.Flows;

/// <summary>Test depth: quick = smoke (~15 min), normal = what is new / failed / stale + canaries, full = everything (release gate).</summary>
public enum Tier { Quick, Normal, Full }

/// <summary>One unit's result as a flow reports it (entity type, boss/killer, world flag ...): feeds the session rows and the results ledger.</summary>
public sealed class UnitOutcome {
    /// <summary>Ledger key: "kind:id", e.g. entity:Aknid, boss:moorwing/nonhost, world:world/defeatedMossMother, smoke:join.</summary>
    public string Id { get; init; } = "";
    /// <summary>Session report row id (e.g. ent-004-Aknid); null = no extra row (the step row covers it).</summary>
    public string? RowId { get; init; }
    public string Name { get; init; } = "";
    public bool Pass { get; init; }
    /// <summary>"not-testable" = the unit could not be tested in this world state (object inactive on the scene host: encounter already beaten ...): never a pass, never a failure/regression.</summary>
    public string? Verdict { get; init; }
    public long DurationMs { get; set; }
    public string Evidence { get; init; } = "";
    public List<string> Issues { get; } = new();
    /// <summary>Array of {name, pass, skipped, detail}.</summary>
    public JsonArray? Checks { get; init; }
    public string? Scene { get; init; }
    public string? ReportPath { get; init; }
    /// <summary>Free-form unit details (entity checks: sceneHost, preferredSceneHost; ...), kept in the ledger and the session rows.</summary>
    public JsonObject? Details { get; init; }
}

/// <summary>Where a result came from: SSMP repo commit under test, harness (CLI) build, plugin build, session name.</summary>
internal sealed record Provenance(string? Ssmp, string? Harness, string? Plugin, string? Session);

/// <summary>
/// Which SSMP build the game instances really run. Sources, best first: the plugin's own report (AssemblyInformationalVersion "0.3.2.0+b0a4f80[-dirty]"),
/// else the deployed kit name (ssmp-test-kit-&lt;ssmp&gt;-&lt;harness&gt;), else "unknown". Never the HEAD of the SSMP checkout: that is not what ran.
/// </summary>
internal static class SsmpBuild {
    public const string Unknown = "unknown";
    public const string MixedPrefix = "mixed:";
    private static readonly Regex KitRe = new(@"ssmp-test-kit-(?<ssmp>[0-9a-f]+)-[0-9a-f]+", RegexOptions.CultureInvariant);

    /// <summary>"0.3.2.0+b0a4f80-dirty" -> "b0a4f80-dirty"; no "+commit" part -> null.</summary>
    public static string? CommitOf(string? informationalVersion) {
        if (string.IsNullOrWhiteSpace(informationalVersion)) return null;
        var i = informationalVersion.IndexOf('+');
        if (i < 0) return null;
        var m = Regex.Match(informationalVersion[(i + 1)..].Trim(), @"^[0-9a-fA-F]{4,40}(-dirty)?");
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    /// <summary>"ssmp-test-kit-4809358-abc1234(.zip)" -> "4809358"; anything else (also the "latest" alias) -> null.</summary>
    public static string? CommitOfKit(string? kit) => kit != null && KitRe.Match(kit) is { Success: true } m ? m.Groups["ssmp"].Value : null;

    /// <summary>One value for the ledger from the per-instance commits (null = unresolved): all equal -> it; none -> "unknown"; otherwise "mixed:a,b" plus a warning.</summary>
    public static (string Value, string? Warning) Combine(IReadOnlyDictionary<string, string?> perInstance) {
        var vals = perInstance.Values.Select(v => string.IsNullOrEmpty(v) ? Unknown : v).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (vals.Count == 0) return (Unknown, "no instance to ask for its SSMP build: recorded as unknown (stale for the tiers)");
        if (vals.Count == 1) return (vals[0], vals[0] == Unknown ? "SSMP build of the instances unknown (no commit in the plugin report, kit not known): recorded as unknown (stale for the tiers)" : null);
        return (MixedPrefix + string.Join(",", vals), "instances run DIFFERENT SSMP builds (" + string.Join(", ", perInstance.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={(string.IsNullOrEmpty(kv.Value) ? Unknown : kv.Value)}")) + "): recorded as " + MixedPrefix + string.Join(",", vals));
    }

    /// <summary>A recorded value that does not name one clean commit: never counts as "already tested".</summary>
    public static string? NotACommit(string? v) =>
        string.IsNullOrEmpty(v) ? "no SSMP commit recorded with the pass" :
        v == Unknown ? "the SSMP build of the pass was unknown" :
        v.StartsWith(MixedPrefix, StringComparison.Ordinal) ? "the pass ran on instances with different SSMP builds" :
        v.EndsWith("-dirty", StringComparison.Ordinal) ? $"the pass ran on a dirty build ({v}): uncommitted changes cannot be diffed" : null;
}

/// <summary>Shipped data files (data/*.json) with the usual override directory.</summary>
internal static class DataFiles {
    public static string? Find(string name, string? explicitPath = null) {
        if (!string.IsNullOrEmpty(explicitPath) && File.Exists(explicitPath)) return Path.GetFullPath(explicitPath);
        return Overrides.Find("data", name, [Path.Combine(AppContext.BaseDirectory, "data"), Path.Combine(Program.FlowsDir(), "..", "data"), "data"]);
    }

    public static JsonObject? Load(string name, string? explicitPath = null) {
        var p = Find(name, explicitPath);
        return p == null ? null : JsonNode.Parse(File.ReadAllText(p), documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
    }
}

/// <summary>data/not-synced-types.json: types SSMP deliberately does not sync (entity-coverage.md "Skipped"), with the reason.</summary>
internal static class NotSynced {
    public static string? Reason(string type, JsonObject? doc = null) {
        doc ??= DataFiles.Load("not-synced-types.json");
        foreach (var (k, v) in doc?["types"] as JsonObject ?? new JsonObject()) {
            var rx = new Regex("^" + Regex.Escape(k).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase);
            if (rx.IsMatch(type)) return (string?) v ?? "not synced by design";
        }

        return null;
    }
}

/// <summary>data/tiers.json: canary percentage, timing defaults for estimates, sample windows, quick-tier smoke set.</summary>
internal sealed class TierConfig {
    public JsonObject Doc { get; }
    public TierConfig(JsonObject? doc) { Doc = doc ?? new JsonObject(); }
    public static TierConfig Load(string? explicitPath = null) => new(DataFiles.Load("tiers.json", explicitPath));
    public double CanaryPercent => Hx.Num(Doc["canaryPercent"]) ?? 5;
    public double BringupSecondsPerInstance => Hx.Num(Doc["bringupSecondsPerInstance"]) ?? 60;
    public double WorldBatchOverheadSeconds => Hx.Num(Doc["worldBatchOverheadSeconds"]) ?? 20;
    public double WorldRejoinSeconds => Hx.Num(Doc["worldRejoinSeconds"]) ?? 70;
    public double EntitySceneOverheadSeconds => Hx.Num(Doc["entitySceneOverheadSeconds"]) ?? 25;
    public int MaxTypesPerScene => (int?) Doc["entityBatch"]?["maxTypesPerScene"] ?? 10;
    public double DefaultSeconds(string kind) => Hx.Num(Doc["defaultSecondsPerUnit"]?[kind]) ?? kind switch { "entity" => 8, "boss" => 75, "world" => 3, _ => 45 };
    public string Sample(string key, string fallback) => (string?) Doc["samples"]?[key] ?? Doc["samples"]?[key]?.ToJsonString() ?? fallback;
    public int RejoinEvery(Tier t) => (int?) Doc["rejoinEvery"]?[t.ToString().ToLowerInvariant()] ?? (t == Tier.Full ? 1 : t == Tier.Normal ? 3 : 0);
    public JsonObject Quick => Doc["quick"] as JsonObject ?? new JsonObject();
    public List<string> QuickList(string key) => (Quick[key] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
}

/// <summary>Persistent results ledger (JSON): every unit's last result, last pass, timings and provenance. Sessions append automatically.</summary>
internal sealed class LedgerStore {
    public string Path { get; }
    private readonly object _lock = new();
    private JsonObject _doc;

    public LedgerStore(string path) {
        Path = path;
        _doc = Read();
    }

    public static string DefaultPath() {
        var env = Environment.GetEnvironmentVariable("HARNESS_LEDGER");
        if (!string.IsNullOrEmpty(env)) return System.IO.Path.GetFullPath(env);
        var rd = Program.ReportDir();
        return System.IO.Path.Combine(Directory.GetParent(rd)?.FullName ?? rd, "ledger.json");
    }

    public static LedgerStore Open(string? path = null) => new(path ?? DefaultPath());

    private JsonObject Read() {
        if (!File.Exists(Path)) return new JsonObject { ["version"] = 1, ["units"] = new JsonObject() };
        try {
            var o = JsonNode.Parse(File.ReadAllText(Path)) as JsonObject ?? throw new CliError("not a JSON object");
            o["units"] ??= new JsonObject();
            return o;
        } catch (Exception e) when (e is System.Text.Json.JsonException or CliError) {
            throw new CliError($"ledger {Path} is unreadable ({e.Message}); fix or delete it (nothing was overwritten)");
        }
    }

    private JsonObject Units => (JsonObject) _doc["units"]!;
    public static string KindOf(string id) { var i = id.IndexOf(':'); return i < 0 ? id : id[..i]; }

    public JsonObject? Get(string id) { lock (_lock) return Units[id] as JsonObject; }
    public List<(string id, JsonObject u)> All() { lock (_lock) return Units.Select(kv => (kv.Key, (JsonObject) kv.Value!)).ToList(); }
    public int Count { get { lock (_lock) return Units.Count; } }

    /// <summary>Appends a result: last result, last pass (with provenance), average duration, a short history. Re-reads the file first (other sessions may have written).</summary>
    public JsonObject? Record(UnitOutcome o, Provenance p, DateTime? now = null) {
        lock (_lock) using (FileLock()) {
            if (File.Exists(Path)) _doc = Read();
            var units = Units;
            if (units[o.Id] is not JsonObject u) units[o.Id] = u = new JsonObject();
            var regression = o.Verdict == "not-testable" ? null : RegressionOf(o.Id, u, o.Pass, p, o.Evidence);
            var at = (now ?? DateTime.UtcNow).ToString("o");
            u["kind"] = KindOf(o.Id);
            u["pass"] = o.Pass;
            if (o.Verdict != null) u["verdict"] = o.Verdict; else u.Remove("verdict");
            u["at"] = at;
            u["ssmp"] = p.Ssmp; u["harness"] = p.Harness; u["plugin"] = p.Plugin; u["session"] = p.Session;
            u["durationMs"] = o.DurationMs;
            u["scene"] = o.Scene;
            u["details"] = o.Details?.DeepClone();
            u["evidence"] = Hx.Trunc(o.Evidence, 300);
            var checks = new JsonObject();
            foreach (var c in (o.Checks ?? []).OfType<JsonObject>())
                if ((string?) c["name"] is { } n) checks[n] = new JsonObject { ["pass"] = (bool?) c["pass"] ?? false, ["skipped"] = (bool?) c["skipped"] ?? false, ["detail"] = Hx.Trunc((string?) c["detail"], 200) };
            u["checks"] = checks;
            u["issues"] = new JsonArray(o.Issues.Take(5).Select(x => (JsonNode) JsonValue.Create(Hx.Trunc(x, 200))!).ToArray());
            u["runs"] = ((int?) u["runs"] ?? 0) + 1;
            if (o.Pass) {
                u["passes"] = ((int?) u["passes"] ?? 0) + 1;
                u["lastPass"] = new JsonObject { ["at"] = at, ["ssmp"] = p.Ssmp, ["harness"] = p.Harness, ["plugin"] = p.Plugin };
            }

            if (o.DurationMs > 0) { var prev = Hx.Num(u["avgMs"]); u["avgMs"] = Math.Round(prev == null ? o.DurationMs : prev.Value * 0.5 + o.DurationMs * 0.5); }
            var hist = u["history"] as JsonArray ?? [];
            var entry = new JsonObject { ["at"] = at, ["pass"] = o.Pass, ["ssmp"] = p.Ssmp };
            if (o.Verdict != null) entry["verdict"] = o.Verdict;
            var items = hist.OfType<JsonObject>().Select(x => (JsonNode) x.DeepClone()).ToList();
            items.Add(entry);
            u["history"] = new JsonArray(items.TakeLast(10).ToArray());
            Write();
            return regression;
        }
    }

    /// <summary>
    /// A regression = the unit passed at some earlier point (ledger lastPass) and fails now. Result: unit, when it last passed, and the SSMP / harness / plugin
    /// commit range since that pass ("abc1234..def5678"; same commit = "unchanged: flaky or environment"). Null when it passes now or never passed before.
    /// Call BEFORE the ledger entry is updated with the new result.
    /// </summary>
    internal static JsonObject? RegressionOf(string id, JsonObject? prev, bool passNow, Provenance now, string? evidence) {
        if (passNow || prev?["lastPass"] is not JsonObject lp) return null;
        string Range(string? a, string? b) => string.IsNullOrEmpty(a) ? "unknown" : a == b ? a + " (unchanged)" : a + ".." + (b ?? "?");
        return new JsonObject {
            ["unit"] = id, ["lastPassAt"] = (string?) lp["at"], ["ssmp"] = Range((string?) lp["ssmp"], now.Ssmp), ["harness"] = Range((string?) lp["harness"], now.Harness),
            ["plugin"] = Range((string?) lp["plugin"], now.Plugin), ["evidence"] = Hx.Trunc(evidence, 200)
        };
    }

    /// <summary>
    /// Cross-process lock (ledger.json.lock, exclusive open, released by the OS when the process dies) around read-merge-write, so concurrent sessions never
    /// overwrite each other's units: Record/Reset re-read the file inside the lock. Waits up to 30 s, then proceeds without it (the unique temp name keeps the write itself safe).
    /// </summary>
    private IDisposable FileLock() {
        var lockPath = Path + ".lock";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true) {
            try { return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(50); }
            catch (IOException) { Console.Error.WriteLine($"warning: ledger lock {lockPath} busy for 30 s, writing without it"); return new NoLock(); }
        }
    }

    private sealed class NoLock : IDisposable { public void Dispose() { } }

    private void Write() {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        Hx.WriteAtomic(Path, _doc.ToJsonString(Json.Pretty));
    }

    /// <summary>
    /// Rewrites the SSMP commit of results recorded in [since, until] (UTC) from <paramref name="from"/> to <paramref name="to"/> (prefix match either way, since the ledger holds
    /// 10-char and builds 7-char commits): unit "ssmp", "lastPass.ssmp" when that pass is in the window, history entries in the window. Entries outside the window are untouched.
    /// Backup (ledger.json.bak-&lt;utc&gt;) first, then atomic write, all under the cross-process lock.
    /// </summary>
    public (int Entries, int Fields, string? Backup, List<string> Lines) FixProvenance(DateTime since, DateTime until, string from, string to, bool dryRun) {
        lock (_lock) using (FileLock()) {
            if (File.Exists(Path)) _doc = Read();
            bool Match(string? v) => !string.IsNullOrEmpty(v) && (v.StartsWith(from, StringComparison.OrdinalIgnoreCase) || from.StartsWith(v, StringComparison.OrdinalIgnoreCase));
            bool InWindow(string? at) => DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t) && t >= since && t <= until;
            var lines = new List<string>();
            int entries = 0, fields = 0;
            foreach (var (id, u) in Units.Select(kv => (kv.Key, (JsonObject) kv.Value!)).ToList()) {
                var n = 0;
                if (InWindow((string?) u["at"]) && Match((string?) u["ssmp"])) { u["ssmp"] = to; n++; }
                if (u["lastPass"] is JsonObject lp && InWindow((string?) lp["at"]) && Match((string?) lp["ssmp"])) { lp["ssmp"] = to; n++; }
                foreach (var h in (u["history"] as JsonArray ?? []).OfType<JsonObject>())
                    if (InWindow((string?) h["at"]) && Match((string?) h["ssmp"])) { h["ssmp"] = to; n++; }
                if (n > 0) { entries++; fields += n; lines.Add($"  {id}: {n} field(s)"); }
            }

            string? backup = null;
            if (!dryRun && fields > 0) {
                if (File.Exists(Path)) { backup = Path + ".bak-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff"); File.Copy(Path, backup, false); }
                Write();
            }

            return (entries, fields, backup, lines);
        }
    }

    /// <summary>Removes units: exact id, "kind:*" / prefix wildcard, or "*" for all. Returns how many.</summary>
    public int Reset(string spec) {
        lock (_lock) using (FileLock()) {
            if (File.Exists(Path)) _doc = Read();
            var rx = new Regex("^" + Regex.Escape(spec).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase);
            var gone = Units.Select(kv => kv.Key).Where(k => rx.IsMatch(k)).ToList();
            foreach (var k in gone) Units.Remove(k);
            if (gone.Count > 0) Write();
            return gone.Count;
        }
    }
}

/// <summary>Source of "what changed in SSMP since commit X": git in the SSMP repo, or a fake in selftests.</summary>
internal interface IChangeSource {
    string? Head { get; }
    /// <summary>Files changed in from..HEAD; null when it cannot be told (unknown commit, no repo).</summary>
    IReadOnlyList<string>? ChangedFiles(string from);
    string? FileAt(string commit, string path);
}

internal sealed class GitChangeSource : IChangeSource {
    private readonly string _repo;
    private readonly Dictionary<string, IReadOnlyList<string>?> _cache = new();
    private string? _head;
    private bool _headDone;

    public GitChangeSource(string repo) { _repo = repo; }
    public string Repo => _repo;

    /// <summary>--ssmp-repo, HARNESS_SSMP_REPO / SSMP_REPO, or the usual checkout next to this repo. Null when none is a git repo.</summary>
    public static GitChangeSource? Locate(string? explicitRepo = null) {
        var cands = new List<string?> { explicitRepo, Environment.GetEnvironmentVariable("HARNESS_SSMP_REPO"), Environment.GetEnvironmentVariable("SSMP_REPO"), "/srv/workspace/repos/SSMP/SSMP" };
        foreach (var c in cands) {
            if (string.IsNullOrEmpty(c) || !Directory.Exists(c)) continue;
            var g = new GitChangeSource(Path.GetFullPath(c));
            if (g.Head != null) return g;
        }

        return null;
    }

    public string? Head { get { if (!_headDone) { _head = Git("rev-parse", "--short=10", "HEAD")?.Trim(); _headDone = true; } return string.IsNullOrEmpty(_head) ? null : _head; } }

    public IReadOnlyList<string>? ChangedFiles(string from) {
        if (_cache.TryGetValue(from, out var c)) return c;
        var o = Git("diff", "--name-only", $"{from}..HEAD");
        return _cache[from] = o?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    public string? FileAt(string commit, string path) => Git("show", $"{commit}:{path}");

    private string? Git(params string[] args) {
        try {
            var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("-C"); psi.ArgumentList.Add(_repo);
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            var o = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(30000)) { try { p.Kill(); } catch (InvalidOperationException) { } return null; }
            _ = err.Result;
            return p.ExitCode == 0 ? o : null;
        } catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) {
            return null;
        }
    }
}

/// <summary>data/code-areas.json: unit kind -> SSMP code areas. A passed unit is stale when a changed file matches its kind's globs, or its entry in the kind's registry file changed.</summary>
internal sealed class CodeAreas {
    private sealed record Area(List<Regex> Globs, string? RegFile, string? RegField);
    private readonly Dictionary<string, Area> _kinds = new(StringComparer.OrdinalIgnoreCase);

    public static CodeAreas Load(string? explicitPath = null) => Parse(DataFiles.Load("code-areas.json", explicitPath) ?? new JsonObject());

    public static CodeAreas Parse(JsonObject doc) {
        var r = new CodeAreas();
        foreach (var (kind, node) in doc["kinds"] as JsonObject ?? new JsonObject()) {
            if (node is not JsonObject o) continue;
            r._kinds[kind] = new Area((o["globs"] as JsonArray ?? []).Select(g => Glob(g!.ToString())).ToList(), (string?) o["registry"]?["file"], (string?) o["registry"]?["field"]);
        }

        return r;
    }

    public bool Knows(string kind) => _kinds.ContainsKey(kind);

    /// <summary>** crosses directories, * and ? do not.</summary>
    public static Regex Glob(string g) {
        var sb = new System.Text.StringBuilder("^");
        for (var i = 0; i < g.Length; i++) {
            if (g[i] == '*' && i + 1 < g.Length && g[i + 1] == '*') { sb.Append(".*"); i++; }
            else if (g[i] == '*') sb.Append("[^/]*");
            else if (g[i] == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(g[i].ToString()));
        }

        return new Regex(sb.Append('$').ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>Is a unit that last passed at <paramref name="passedCommit"/> stale now? Conservative: anything unknown = stale.</summary>
    public (bool Stale, string Reason) Check(string unitId, string? passedCommit, IChangeSource? src) {
        var kind = LedgerStore.KindOf(unitId);
        var id = unitId.Contains(':') ? unitId[(unitId.IndexOf(':') + 1)..] : unitId;
        if (!_kinds.TryGetValue(kind, out var area)) return (true, $"no code-area mapping for kind '{kind}'");
        if (SsmpBuild.NotACommit(passedCommit) is { } bad) return (true, bad);
        if (src == null) return (true, "SSMP repo not found: cannot tell what changed");
        var changed = src.ChangedFiles(passedCommit);
        if (changed == null) return (true, $"cannot diff {passedCommit}..HEAD (unknown commit?)");
        foreach (var f in changed) {
            var g = area.Globs.FirstOrDefault(x => x.IsMatch(f));
            if (g != null) return (true, $"{f} changed since {passedCommit}");
        }

        if (area.RegFile != null && area.RegField != null && changed.Contains(area.RegFile)) {
            var now = src.FileAt("HEAD", area.RegFile);
            var then = src.FileAt(passedCommit, area.RegFile);
            var key = id.TrimStart('?');
            var a = Entries(then, area.RegField, key);
            var b = Entries(now, area.RegField, key);
            if (a == null || b == null) return (true, $"{area.RegFile} changed and cannot be compared");
            if (a != b) return (true, $"registry entry of {key} changed since {passedCommit}");
        }

        return (false, "");
    }

    private static string? Entries(string? json, string field, string id) {
        if (json == null) return null;
        try {
            if (JsonNode.Parse(json) is not JsonArray arr) return null;
            return new JsonArray(arr.OfType<JsonObject>().Where(e => (string?) e[field] == id).Select(e => (JsonNode) e.DeepClone()).ToArray()).ToJsonString();
        } catch (System.Text.Json.JsonException) {
            return null;
        }
    }
}

internal sealed record Choice(string Unit, bool Run, string Reason);

/// <summary>Which units a tier runs. quick: the smoke set; full: all; normal: never passed, last failed, stale, plus a canary sample of the rest.</summary>
internal static class TierSelector {
    public static Tier Parse(string? s) => (s ?? "normal").ToLowerInvariant() switch {
        "quick" => Tier.Quick, "normal" => Tier.Normal, "full" => Tier.Full,
        _ => throw new UsageException($"unknown tier '{s}' (quick | normal | full)")
    };

    public static List<Choice> Select(IEnumerable<string> units, Tier tier, LedgerStore ledger, CodeAreas areas, IChangeSource? src, double canaryPercent, Random rng, ISet<string>? smoke = null) {
        var list = units.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var result = new List<Choice>();
        if (tier == Tier.Full) return list.Select(u => new Choice(u, true, "full")).ToList();
        if (tier == Tier.Quick) return list.Select(u => smoke != null && smoke.Contains(u) ? new Choice(u, true, "smoke") : new Choice(u, false, "not in the quick smoke set")).ToList();
        var clean = new List<(string unit, string why)>();
        foreach (var u in list) {
            var rec = ledger.Get(u);
            if (rec == null || rec["lastPass"] is not JsonObject lp) { result.Add(new Choice(u, true, rec == null ? "never run" : "never passed")); continue; }
            if ((bool?) rec["pass"] != true) { result.Add(new Choice(u, true, "last run failed")); continue; }
            var (stale, why) = areas.Check(u, (string?) lp["ssmp"], src);
            if (stale) { result.Add(new Choice(u, true, "stale: " + why)); continue; }
            clean.Add((u, $"passed {((string?) lp["at"])?[..Math.Min(10, ((string?) lp["at"])!.Length)]} @ {lp["ssmp"]}"));
        }

        var canaries = new HashSet<string>(StringComparer.Ordinal);
        if (clean.Count > 0 && canaryPercent > 0) {
            var n = Math.Min(clean.Count, Math.Max(1, (int) Math.Round(clean.Count * canaryPercent / 100.0)));
            var shuffled = clean.Select(c => c.unit).ToList();
            for (var i = shuffled.Count - 1; i > 0; i--) { var j = rng.Next(i + 1); (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]); }
            foreach (var u in shuffled.Take(n)) canaries.Add(u);
        }

        foreach (var (u, why) in clean) result.Add(canaries.Contains(u) ? new Choice(u, true, "canary (" + why + ")") : new Choice(u, false, why));
        return result.OrderBy(c => c.Unit, StringComparer.Ordinal).ToList();
    }

    /// <summary>Seconds one unit takes: its average in the ledger, else the default of its kind.</summary>
    public static double UnitSeconds(string unit, LedgerStore ledger, TierConfig cfg) =>
        Hx.Num(ledger.Get(unit)?["avgMs"]) is { } ms && ms > 0 ? ms / 1000.0 : cfg.DefaultSeconds(LedgerStore.KindOf(unit));
}

internal sealed record SceneBatch(string Scene, List<string> Types);

/// <summary>Greedy set cover: group entity types by the scene that covers the most remaining types, so each scene is loaded once per pair.</summary>
internal static class SceneCover {
    /// <param name="typesByScene">scene -> types that can be checked there (active in the census)</param>
    /// <param name="sceneCost">scene -> (active entities, load ms) tie-breakers: fewer entities, then faster</param>
    /// <param name="wanted">the types to cover</param>
    /// <param name="maxPerScene">cap per batch (the rarest types, i.e. with the fewest scene options, go first)</param>
    public static (List<SceneBatch> Batches, List<string> Uncovered) Group(IReadOnlyDictionary<string, IReadOnlySet<string>> typesByScene, IReadOnlyDictionary<string, (int active, long ms)> sceneCost, IEnumerable<string> wanted, int maxPerScene) {
        var remaining = new HashSet<string>(wanted, StringComparer.Ordinal);
        var options = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in remaining) options[t] = typesByScene.Count(kv => kv.Value.Contains(t));
        var batches = new List<SceneBatch>();
        var cap = Math.Max(1, maxPerScene);
        while (remaining.Count > 0) {
            string? bestScene = null;
            var bestCover = 0;
            foreach (var (scene, types) in typesByScene.OrderBy(kv => kv.Key, StringComparer.Ordinal)) {
                var cover = Math.Min(cap, types.Count(remaining.Contains));
                if (cover == 0) continue;
                if (bestScene == null || cover > bestCover || (cover == bestCover && Cheaper(scene, bestScene, sceneCost))) { bestScene = scene; bestCover = cover; }
            }

            if (bestScene == null) break;
            var take = typesByScene[bestScene].Where(remaining.Contains).OrderBy(t => options[t]).ThenBy(t => t, StringComparer.Ordinal).Take(cap).ToList();
            foreach (var t in take) remaining.Remove(t);
            batches.Add(new SceneBatch(bestScene, take.OrderBy(t => t, StringComparer.Ordinal).ToList()));
        }

        return (batches, remaining.OrderBy(t => t, StringComparer.Ordinal).ToList());
    }

    private static bool Cheaper(string a, string b, IReadOnlyDictionary<string, (int active, long ms)> cost) {
        var ca = cost.GetValueOrDefault(a, (int.MaxValue, long.MaxValue));
        var cb = cost.GetValueOrDefault(b, (int.MaxValue, long.MaxValue));
        if (ca.Item1 != cb.Item1) return ca.Item1 < cb.Item1;
        if (ca.Item2 != cb.Item2) return ca.Item2 < cb.Item2;
        return string.CompareOrdinal(a, b) < 0;
    }
}

/// <summary>`harness ledger show|stale|reset`.</summary>
internal static class LedgerCommand {
    public static int Command(Args a) {
        var sub = a.Positional.FirstOrDefault() ?? "show";
        var ledger = LedgerStore.Open(a.Option("ledger"));
        switch (sub) {
            case "show": return Show(a, ledger);
            case "stale": return Stale(a, ledger);
            case "reset": {
                var spec = a.Positional.Skip(1).FirstOrDefault() ?? (a.Flag("all") ? "*" : throw new UsageException("ledger reset needs a unit (entity:Aknid, entity:*, boss:moorwing/*) or --all"));
                Console.WriteLine($"ledger reset {spec}: {ledger.Reset(spec)} unit(s) removed ({ledger.Path})");
                return 0;
            }
            case "fix-provenance": return FixProvenance(a, ledger);
            default: throw new UsageException("ledger needs show [unit|kind] | stale [kind] | reset <unit|glob>|--all | fix-provenance --session-since UTC --session-until UTC --from COMMIT --to COMMIT [--dry-run]");
        }
    }

    private static int FixProvenance(Args a, LedgerStore ledger) {
        string Need(string k) => a.Option(k) ?? throw new UsageException($"ledger fix-provenance needs --{k}");
        if (!DateTime.TryParse(Need("session-since"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var since)
            || !DateTime.TryParse(Need("session-until"), null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var until))
            throw new UsageException("--session-since / --session-until must be UTC timestamps (2026-12-21T01:00:00Z)");
        var res = ledger.FixProvenance(since, until, Need("from"), Need("to"), a.Flag("dry-run"));
        foreach (var l in res.Lines) Console.WriteLine(l);
        Console.WriteLine($"{(a.Flag("dry-run") ? "would change" : "changed")} {res.Entries} unit(s) ({res.Fields} field(s)) with a result in {since:u}..{until:u} from ssmp {a.Option("from")} to {a.Option("to")}{(res.Backup != null ? "; backup " + res.Backup : "")}");
        return 0;
    }

    private static string Short(string? iso) => iso == null ? "-" : iso[..Math.Min(16, iso.Length)].Replace('T', ' ');

    private static int Show(Args a, LedgerStore ledger) {
        var spec = a.Positional.Skip(1).FirstOrDefault();
        var all = ledger.All();
        if (spec != null && ledger.Get(spec) is { } one) {
            Console.WriteLine($"{spec}\n{one.ToJsonString(Json.Pretty)}");
            return 0;
        }

        if (spec == null) {
            Console.WriteLine($"ledger {ledger.Path}: {all.Count} unit(s)");
            foreach (var g in all.GroupBy(x => LedgerStore.KindOf(x.id)).OrderBy(x => x.Key)) {
                var pass = g.Count(x => (bool?) x.u["pass"] == true);
                var secs = g.Sum(x => Hx.Num(x.u["avgMs"]) ?? 0) / 1000.0;
                Console.WriteLine($"  {g.Key,-8} {g.Count(),5} units: {pass} last-passed, {g.Count() - pass} last-failed, never-passed {g.Count(x => x.u["lastPass"] == null)}, total avg {secs / 60:0.#} min, last run {Short(g.Max(x => (string?) x.u["at"]))}");
            }

            foreach (var (id, u) in all.Where(x => (bool?) x.u["pass"] != true).OrderBy(x => x.id, StringComparer.Ordinal).Take(40)) Console.WriteLine($"  FAIL {id}: {Hx.Trunc((string?) u["evidence"], 120)}");
            return 0;
        }

        var rx = spec.Contains('*') ? new Regex("^" + Regex.Escape(spec).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase) : null;
        var rows = all.Where(x => rx != null ? rx.IsMatch(x.id) : LedgerStore.KindOf(x.id).Equals(spec, StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.id, StringComparer.Ordinal).ToList();
        if (rows.Count == 0) { Console.WriteLine($"no ledger unit matches '{spec}'"); return 1; }
        if (a.Flag("json")) { Console.WriteLine(new JsonObject(rows.Select(r => KeyValuePair.Create(r.id, (JsonNode?) r.u.DeepClone()))).ToJsonString(Json.Pretty)); return 0; }
        foreach (var (id, u) in rows) Console.WriteLine($"{((bool?) u["pass"] == true ? "pass" : (string?) u["verdict"] == "not-testable" ? "n/t " : "FAIL")} {id,-44} {Short((string?) u["at"])} ssmp {u["ssmp"]} {(Hx.Num(u["avgMs"]) ?? 0) / 1000.0,5:0.#}s  runs {u["runs"]}  {(u["lastPass"] == null ? "never passed" : "")}");
        return 0;
    }

    private static int Stale(Args a, LedgerStore ledger) {
        var src = GitChangeSource.Locate(a.Option("ssmp-repo"));
        var areas = CodeAreas.Load();
        var kind = a.Positional.Skip(1).FirstOrDefault();
        Console.WriteLine($"SSMP repo: {(src == null ? "NOT FOUND (every passed unit counts as stale)" : src.Repo + " @ " + src.Head)}");
        int stale = 0, fresh = 0, failed = 0;
        foreach (var (id, u) in ledger.All().OrderBy(x => x.id, StringComparer.Ordinal)) {
            if (kind != null && !LedgerStore.KindOf(id).Equals(kind, StringComparison.OrdinalIgnoreCase)) continue;
            if (u["lastPass"] is not JsonObject lp) { failed++; Console.WriteLine($"never passed  {id}"); continue; }
            if ((bool?) u["pass"] != true) { failed++; Console.WriteLine($"last failed   {id}"); continue; }
            var (s, why) = areas.Check(id, (string?) lp["ssmp"], src);
            if (s) { stale++; Console.WriteLine($"stale         {id}: {why}"); } else fresh++;
        }

        Console.WriteLine($"{fresh} up to date, {stale} stale, {failed} failed/never passed");
        return 0;
    }
}
