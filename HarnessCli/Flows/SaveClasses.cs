using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HarnessCli.Flows;

/// <summary>SSMP's design tables: save-field-classes.json (PlayerData fields + scene item rules), save-item-classes.csv
/// (exact scene items) and entity-registry.json (object name -> EntityType). Paths default to the SSMP checkout.</summary>
internal sealed class SaveClasses {
    public const string DefaultDesignDir = "/srv/workspace/repos/SSMP/SSMP/docs/design";
    public const string DefaultRegistry = "/srv/workspace/repos/SSMP/SSMP/SSMP/Resource/entity-registry.json";

    public sealed record Field(string Name, string Type, string Class, string Category, string? Merge, bool InSaveData = true);

    private readonly List<(string kind, Regex rx, string cls, string cat)> _rules = new();
    private (string cls, string cat) _default = ("world", "default");
    private readonly Dictionary<string, (string cls, string cat)> _exact = new(StringComparer.Ordinal);
    public Dictionary<string, Field> PlayerData { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RegistryTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Loaded { get; private set; }

    public static SaveClasses Load(string? classesJson, string? registryJson, Action<string>? warn = null) {
        var c = new SaveClasses();
        classesJson ??= Path.Combine(DefaultDesignDir, "save-field-classes.json");
        if (File.Exists(classesJson)) {
            var doc = JsonNode.Parse(File.ReadAllText(classesJson))!;
            foreach (var f in doc["playerData"]?.AsArray() ?? []) {
                if (f is not JsonObject o) continue;
                var n = (string?) o["name"];
                if (n == null) continue;
                c.PlayerData[n] = new Field(n, (string?) o["type"] ?? "?", (string?) o["class"] ?? "?", (string?) o["category"] ?? "?", (string?) o["merge"], (bool?) o["inSaveData"] ?? true);
            }

            foreach (var r in doc["sceneItemRules"]?.AsArray() ?? []) {
                if (r is not JsonObject o) continue;
                try {
                    c._rules.Add(((string?) o["kind"] ?? "any", new Regex((string) o["idRegex"]!, RegexOptions.CultureInvariant), (string) o["class"]!, (string?) o["category"] ?? ""));
                } catch (ArgumentException e) {
                    warn?.Invoke($"rule regex skipped: {e.Message}");
                }
            }

            if (doc["sceneItemDefault"] is JsonObject d) c._default = ((string?) d["class"] ?? "world", (string?) d["category"] ?? "default");
            c.Loaded = true;
            var csv = Path.Combine(Path.GetDirectoryName(classesJson)!, "save-item-classes.csv");
            if (File.Exists(csv)) {
                foreach (var line in File.ReadLines(csv).Skip(1)) {
                    var p = line.Split(',');
                    if (p.Length >= 5) c._exact[p[1] + "|" + string.Join(",", p[2..^2])] = (p[^2], p[^1]);
                }
            }
        } else warn?.Invoke($"save-field-classes.json not found at {classesJson}: items are reported unclassified");

        registryJson ??= DefaultRegistry;
        if (File.Exists(registryJson)) {
            try {
                foreach (var e in (JsonNode.Parse(File.ReadAllText(registryJson)) as JsonArray ?? []).OfType<JsonObject>()) {
                    var type = (string?) e["type"];
                    if (type == null) continue;
                    foreach (var k in new[] { "base_object_name", "internal_name" }) {
                        if ((string?) e[k] is { Length: > 0 } n) c.RegistryTypes.TryAdd(n, type);
                    }
                }
            } catch (System.Text.Json.JsonException e) {
                warn?.Invoke($"entity registry unreadable: {e.Message}");
            }
        } else warn?.Invoke($"entity-registry.json not found at {registryJson}");

        return c;
    }

    /// <summary>Class ("world"/"personal"/"unclassified") and category of a persistent scene item.</summary>
    public (string cls, string cat) ClassifyItem(string scene, string id, string kind) {
        if (!Loaded) return ("unclassified", "");
        if (_exact.TryGetValue(scene + "|" + id, out var ex)) return ex;
        foreach (var (k, rx, cls, cat) in _rules) {
            if ((k == "any" || k == kind) && rx.IsMatch(id)) return (cls, cat);
        }

        return _default;
    }

    public string? RegistryType(string? name, string? baseName) =>
        baseName != null && RegistryTypes.TryGetValue(baseName, out var t) ? t :
        name != null && RegistryTypes.TryGetValue(name, out var t2) ? t2 : null;
}
