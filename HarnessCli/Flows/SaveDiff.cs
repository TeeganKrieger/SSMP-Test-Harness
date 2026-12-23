using SSMPTestHarness.Shared;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// save-diff: compares two readings of a save slot (current slot file, backup, version backup, restore point or a harness snapshot) read with the plugin's read-only
/// save/read (dump=true: ALL PlayerData fields and the persistent items of EVERY scene in the file) and prints what was added, removed or changed, grouped by
/// the SSMP save-field classification (world / personal / unclassified); known game noise (timers, crowd values: <see cref="WorldDiff.NoisePd"/>) is listed apart.
/// Sources (vars a, b; default a=current b=current): "current" (user{slot}.dat), "file:NAME" or just NAME (a file of that slot: user2.dat.bak1, Restore_Points2/restoreData1.dat,
/// user2_1.1.33404.dat), "snapshot:NAME" (that snapshot's user{slot}.dat) or "snapshot:NAME:FILE".
/// </summary>
internal sealed class SaveDiff(IHarnessBackend backend, IReadOnlyDictionary<string, string> vars, string instance, TextWriter output) {
    private string Var(string name, string def = "") => vars.TryGetValue(name, out var v) && v.Length > 0 ? v : def;

    /// <summary>One source: snapshot name (null = the multiplayer folder) and the file inside it (relative, '/').</summary>
    internal sealed record Source(string? Snapshot, string File, string Label);

    internal static Source ParseSource(string? spec, int slot) {
        var s = (spec ?? "").Trim();
        var primary = $"user{slot}.dat";
        if (s.Length == 0 || s.Equals("current", StringComparison.OrdinalIgnoreCase)) return new Source(null, primary, $"slot {slot} {primary}");
        if (s.StartsWith("snapshot:", StringComparison.OrdinalIgnoreCase)) {
            var rest = s["snapshot:".Length..].Split(':', 2);
            if (rest[0].Length == 0) throw new CliError($"source '{spec}': snapshot needs a name (snapshot:NAME[:FILE])");
            var file = rest.Length > 1 && rest[1].Length > 0 ? rest[1] : primary;
            return new Source(rest[0], file, $"snapshot {rest[0]} {file}");
        }

        var f = s.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? s["file:".Length..] : s;
        if (f.Length == 0) throw new CliError($"source '{spec}': file name is empty");
        return new Source(null, f.Replace('\\', '/'), $"slot {slot} {f.Replace('\\', '/')}");
    }

    internal sealed record Entry(string Kind, string Key, string Change, JsonNode? Before, JsonNode? After, string Class, string Category, bool Noisy);

    private static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    /// <summary>
    /// The differences between two save/read dump=true results (a = older, b = newer). PlayerData: every field present in either; scene items: every item of every
    /// scene in either file (keys "Scene|id|bool|int"). Class/category from <paramref name="classes"/> (unclassified when it is not loaded or lacks the field).
    /// </summary>
    internal static List<Entry> Compute(JsonObject a, JsonObject b, SaveClasses classes) {
        var list = new List<Entry>();
        var pa = a["playerData"] as JsonObject ?? new JsonObject();
        var pb = b["playerData"] as JsonObject ?? new JsonObject();
        foreach (var name in pa.Select(kv => kv.Key).Concat(pb.Select(kv => kv.Key)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal)) {
            var has1 = pa.ContainsKey(name); var has2 = pb.ContainsKey(name);
            if (has1 && has2 && Same(pa[name], pb[name])) continue;
            var change = !has1 ? "added" : !has2 ? "removed" : "changed";
            var cls = classes.PlayerData.TryGetValue(name, out var f) ? (f.Class is "world" or "personal" ? f.Class : "unclassified") : "unclassified";
            list.Add(new Entry("playerData", name, change, has1 ? pa[name] : null, has2 ? pb[name] : null, cls, f?.Category ?? "", WorldDiff.NoisePd.IsMatch(name)));
        }

        var sa = Items(a); var sb = Items(b);
        foreach (var key in sa.Keys.Concat(sb.Keys).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal)) {
            var has1 = sa.TryGetValue(key, out var v1); var has2 = sb.TryGetValue(key, out var v2);
            if (has1 && has2 && Same(v1, v2)) continue;
            var parts = key.Split('|');
            var type = parts[^1];
            var scene = parts[0];
            var id = string.Join("|", parts[1..^1]);
            var (cls, cat) = classes.ClassifyItem(scene, id, type);
            list.Add(new Entry("sceneItem", key, !has1 ? "added" : !has2 ? "removed" : "changed", has1 ? v1 : null, has2 ? v2 : null, cls is "world" or "personal" ? cls : "unclassified", cat, false));
        }

        return list;
    }

    private static Dictionary<string, JsonNode?> Items(JsonObject dump) {
        var d = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (scene, node) in dump["sceneItems"] as JsonObject ?? new JsonObject()) {
            foreach (var (idType, v) in node as JsonObject ?? new JsonObject()) d[scene + "|" + idType] = v;
        }

        return d;
    }

    private static string V(JsonNode? n) {
        var s = n?.ToJsonString(Json.Compact) ?? "(absent)";
        return s.Length > 160 ? s[..157] + "..." : s;
    }

    internal static string Line(Entry e) => e.Change switch {
        "added" => $"+ {e.Key} = {V(e.After)}",
        "removed" => $"- {e.Key} (was {V(e.Before)})",
        _ => $"~ {e.Key}: {V(e.Before)} -> {V(e.After)}"
    };

    /// <summary>The printed report: counts, then world / personal / unclassified groups, then the noisy fields.</summary>
    internal static string Format(string labelA, string labelB, List<Entry> entries, JsonObject a, JsonObject b, int maxLines) {
        var sb = new StringBuilder();
        string Count(JsonObject d) => $"{(d["counts"]?["playerData"] ?? 0)} PlayerData fields, {(d["counts"]?["sceneItems"] ?? 0)} scene items in {(d["counts"]?["scenes"] ?? 0)} scenes, {(d["size"] ?? "?")} bytes";
        sb.AppendLine($"A: {labelA}  ({Count(a)})");
        sb.AppendLine($"B: {labelB}  ({Count(b)})");
        var real = entries.Where(e => !e.Noisy).ToList();
        sb.AppendLine($"{entries.Count} difference(s): {real.Count} real, {entries.Count - real.Count} noisy; added {entries.Count(e => e.Change == "added")}, removed {entries.Count(e => e.Change == "removed")}, changed {entries.Count(e => e.Change == "changed")}");
        foreach (var cls in new[] { "world", "personal", "unclassified" }) {
            var g = real.Where(e => e.Class == cls).ToList();
            if (g.Count == 0) continue;
            sb.AppendLine($"== {cls}: {g.Count} (+{g.Count(e => e.Change == "added")} -{g.Count(e => e.Change == "removed")} ~{g.Count(e => e.Change == "changed")}); PlayerData {g.Count(e => e.Kind == "playerData")}, scene items {g.Count(e => e.Kind == "sceneItem")}");
            foreach (var e in g.OrderBy(x => x.Kind).ThenBy(x => x.Change == "removed" ? 0 : x.Change == "changed" ? 1 : 2).Take(maxLines)) sb.AppendLine("  " + Line(e));
            if (g.Count > maxLines) sb.AppendLine($"  ... {g.Count - maxLines} more (see the report file)");
        }

        var noisy = entries.Where(e => e.Noisy).ToList();
        if (noisy.Count > 0) {
            sb.AppendLine($"== noisy (timers, crowd values, positions: expected to differ): {noisy.Count}");
            foreach (var e in noisy.Take(maxLines)) sb.AppendLine("  " + Line(e));
            if (noisy.Count > maxLines) sb.AppendLine($"  ... {noisy.Count - maxLines} more (see the report file)");
        }

        return sb.ToString().TrimEnd();
    }

    private async Task<JsonObject?> Read(Source src, int slot) {
        var args = new JsonObject { ["slot"] = slot, ["dump"] = true, ["file"] = src.File };
        if (src.Snapshot != null) args["snapshot"] = src.Snapshot;
        var r = await Hx.Call(backend, instance, "save/read", args, 120000);
        if (!Hx.Ok(r)) { output.WriteLine($"error: save/read ({src.Label}) on {instance}: {Hx.Err(r)}"); return null; }
        var res = Hx.R(r) as JsonObject;
        if ((bool?) res?["exists"] != true) { output.WriteLine($"error: {src.Label}: file does not exist (save/read list=true{(src.Snapshot != null ? " snapshot=" + src.Snapshot : "")} lists the files of the slot)"); return null; }
        return res;
    }

    public async Task<int> Run() {
        if (string.IsNullOrEmpty(instance)) throw new CliError("save-diff needs an instance (--instance pc-a): the files are read through its plugin");
        if (!int.TryParse(Var("slot"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot) || !SaveSnapshotPolicy.IsSlotNumber(slot)) throw new CliError("save-diff needs --var slot=1..4 (hidden test slots 5..8 while the multiplayer folder is active)");
        var slotA = int.TryParse(Var("slotA"), out var sa) ? sa : slot;
        var slotB = int.TryParse(Var("slotB"), out var sb) ? sb : slot;
        var a = ParseSource(Var("a", "current"), slotA);
        var b = ParseSource(Var("b", "current"), slotB);
        var maxLines = int.TryParse(Var("maxLines", "150"), out var ml) && ml > 0 ? ml : 150;
        var classes = SaveClasses.Load(Var("classes") is { Length: > 0 } c ? c : null, null, w => output.WriteLine("warning: " + w));
        if (!classes.Loaded) output.WriteLine("warning: save field classes not found: everything is listed as unclassified (--var classes=PATH to save-field-classes.json)");
        var ra = await Read(a, slotA);
        var rb = ra == null ? null : await Read(b, slotB);
        if (ra == null || rb == null) return 2;
        var entries = Compute(ra, rb, classes);
        output.WriteLine(Format(a.Label, b.Label, entries, ra, rb, maxLines));
        var report = Path.Combine(Program.ReportDir(), $"save-diff-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        await File.WriteAllTextAsync(report, new JsonObject {
            ["a"] = a.Label, ["b"] = b.Label, ["sizeA"] = ra["size"]?.DeepClone(), ["sizeB"] = rb["size"]?.DeepClone(), ["shaA"] = ra["sha256"]?.DeepClone(), ["shaB"] = rb["sha256"]?.DeepClone(),
            ["layersA"] = ra["layers"]?.DeepClone(), ["layersB"] = rb["layers"]?.DeepClone(),
            ["entries"] = new JsonArray(entries.Select(e => (JsonNode) new JsonObject {
                ["kind"] = e.Kind, ["key"] = e.Key, ["change"] = e.Change, ["class"] = e.Class, ["category"] = e.Category, ["noisy"] = e.Noisy, ["before"] = e.Before?.DeepClone(), ["after"] = e.After?.DeepClone()
            }).ToArray())
        }.ToJsonString(Json.Pretty));
        output.WriteLine($"report: {report}");
        FlowContext.Result.Evidence = $"{entries.Count} difference(s) between {a.Label} and {b.Label}";
        return 0;
    }
}
