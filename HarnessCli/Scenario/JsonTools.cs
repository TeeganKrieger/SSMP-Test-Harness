using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HarnessCli.Scenario;

/// <summary>
/// Minimal JSON path used by scenarios:
///   a.b.c          object members
///   a[0], a[-1]    array index (negative = from end)
///   a[?k=v]        first array element whose member k (may be dotted) equals v (string comparison)
///   a[?k~=v]       ... contains v (case-insensitive);  a[?k!=v] ... not equal
///   a[??k~=v]      all matching elements (array)
///   a.length       element count of an array/object or length of a string
///   ['odd key']    quoted member name
/// </summary>
public static class JsonPath {
    public static bool TrySelect(JsonNode? root, string path, out JsonNode? value) {
        value = root;
        if (string.IsNullOrWhiteSpace(path) || path == "$") return true;
        if (path.StartsWith("$.")) path = path[2..];

        var i = 0;
        while (i < path.Length) {
            if (path[i] == '.') {
                i++;
                continue;
            }

            if (path[i] == '[') {
                var end = FindClose(path, i);
                var inner = path[(i + 1)..end];
                i = end + 1;
                if (!ApplyBracket(ref value, inner)) return false;
                continue;
            }

            var start = i;
            while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
            var name = path[start..i];
            if (!ApplyMember(ref value, name)) return false;
        }

        return true;
    }

    public static JsonNode? Select(JsonNode? root, string path) => TrySelect(root, path, out var v) ? v : null;

    private static int FindClose(string path, int open) {
        var depth = 0;
        char? quote = null;
        for (var j = open; j < path.Length; j++) {
            var c = path[j];
            if (quote != null) {
                if (c == quote) quote = null;
                continue;
            }

            if (c is '\'' or '"') quote = c;
            else if (c == '[') depth++;
            else if (c == ']' && --depth == 0) return j;
        }

        throw new FormatException($"Unclosed '[' in path '{path}'");
    }

    private static bool ApplyMember(ref JsonNode? node, string name) {
        switch (node) {
            case JsonObject obj when obj.TryGetPropertyValue(name, out var v):
                node = v;
                return true;
            case JsonObject obj when name == "length":
                node = obj.Count;
                return true;
            case JsonArray arr when name == "length":
                node = arr.Count;
                return true;
            case JsonValue val when name == "length" && val.TryGetValue<string>(out var s):
                node = s.Length;
                return true;
            default:
                return false;
        }
    }

    private static bool ApplyBracket(ref JsonNode? node, string inner) {
        inner = inner.Trim();
        if (inner.Length >= 2 && (inner[0] == '\'' || inner[0] == '"')) {
            return ApplyMember(ref node, inner[1..^1]);
        }

        if (inner.StartsWith('?')) {
            var all = inner.StartsWith("??");
            var expr = inner[(all ? 2 : 1)..];
            if (node is not JsonArray arr) return false;
            var (key, op, expected) = ParseFilter(expr);
            var matches = arr.Where(e => FilterMatch(e, key, op, expected)).ToList();
            if (all) {
                node = new JsonArray(matches.Select(m => m?.DeepClone()).ToArray());
                return true;
            }

            if (matches.Count == 0) return false;
            node = PreferLive(matches);
            return true;
        }

        if (int.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)) {
            if (node is not JsonArray a) return false;
            if (idx < 0) idx += a.Count;
            if (idx < 0 || idx >= a.Count) return false;
            node = a[idx];
            return true;
        }

        return ApplyMember(ref node, inner);
    }

    /// <summary>
    /// First match, except for entity lists: SSMP lists the stale deactivated original and the live "(Clone)" under one ssmpId, so a first-match lookup read the stale hp. When the
    /// matches carry the plugin's live flag the live one wins; against an older plugin an ssmpId entry that is active wins over an inactive one.
    /// </summary>
    private static JsonNode? PreferLive(List<JsonNode?> matches) {
        if (matches.Count < 2) return matches[0];
        var objs = matches.OfType<JsonObject>().ToList();
        if (objs.Count != matches.Count) return matches[0];
        if (objs.Any(o => o.ContainsKey("live"))) return objs.FirstOrDefault(o => o["live"] is JsonValue v && v.TryGetValue<bool>(out var b) && b) ?? matches[0];
        if (objs.All(o => o.ContainsKey("ssmpId") && o.ContainsKey("active"))) return objs.FirstOrDefault(o => (bool?) o["active"] != false) ?? matches[0];
        return matches[0];
    }

    private static (string key, string op, string expected) ParseFilter(string expr) {
        foreach (var op in new[] { "~=", "!=", "=" }) {
            var idx = expr.IndexOf(op, StringComparison.Ordinal);
            if (idx > 0) {
                var value = expr[(idx + op.Length)..].Trim();
                if (value.Length >= 2 && (value[0] == '\'' || value[0] == '"') && value[^1] == value[0]) value = value[1..^1];
                return (expr[..idx].Trim(), op, value);
            }
        }

        throw new FormatException($"Invalid filter '[?{expr}]' (use key=value, key~=value or key!=value)");
    }

    private static bool FilterMatch(JsonNode? element, string key, string op, string expected) {
        var found = TrySelect(element, key, out var v);
        var actual = found ? Stringify(v) : null;
        return op switch {
            "=" => actual == expected,
            "!=" => actual != expected,
            "~=" => actual != null && actual.Contains(expected, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    /// <summary>String form used for comparisons/interpolation: raw string for strings, JSON otherwise.</summary>
    public static string? Stringify(JsonNode? node) {
        if (node == null) return null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        if (node is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False) {
            return b.GetValue<bool>() ? "true" : "false";
        }

        return node.ToJsonString(Json.Compact);
    }

    public static bool TryNumber(JsonNode? node, out double d) {
        d = 0;
        if (node is not JsonValue v) return false;
        switch (v.GetValueKind()) {
            case JsonValueKind.Number:
                // In-memory values may be backed by int/long/float; parse the JSON text to be type-agnostic.
                return double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
            case JsonValueKind.String:
                return double.TryParse(v.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
            default:
                return false;
        }
    }
}

/// <summary>
/// ${path} interpolation against the scenario context. A string that is exactly "${path}" is replaced by the
/// referenced JSON value (type preserved); otherwise each ${...} is replaced by its string form.
/// ${env.NAME} reads environment variables. Unresolvable references raise an error.
/// </summary>
public static partial class Interpolator {
    // An innermost reference: ${...} without nested ${ or braces inside. Nested references such as
    // ${host.result.entities[?ssmpId=${hit.ssmpId}].hp} are resolved inside-out.
    [GeneratedRegex(@"\$\{([^${}]+)\}")]
    private static partial Regex Innermost();

    [GeneratedRegex(@"^\$\{([^${}]+)\}$")]
    private static partial Regex Whole();

    public static JsonNode? Apply(JsonNode? node, JsonObject context) {
        switch (node) {
            case null:
                return null;
            case JsonObject obj: {
                var copy = new JsonObject();
                foreach (var (k, v) in obj) {
                    // Property names are interpolated too ("values": {"${key}": false}).
                    var key = k.Contains("${", StringComparison.Ordinal) ? JsonPath.Stringify(ApplyString(k, context)) ?? k : k;
                    copy[key] = CoerceNumeric(key, Apply(v, context));
                }

                return copy;
            }
            case JsonArray arr:
                return new JsonArray(arr.Select(e => Apply(e, context)).ToArray());
            case JsonValue val when val.TryGetValue<string>(out var s):
                return ApplyString(s, context);
            default:
                return node.DeepClone();
        }
    }

    // Keys whose value is always a number (durations, counts, coordinates): a numeric STRING (flow var defaults and --var values are
    // strings) becomes a JSON number, so `(int?) step["timeoutMs"]` and command args like {"timeoutMs": "60000"} do not throw
    // "String/Double cannot be converted to Int32". Other keys (names, values, ids) are left alone.
    [GeneratedRegex(@"^(.*Ms|timeout|count|maxRuns|limit|tail|max|x|y|z|dx|dy|dz|radius|slot|port|seq|since|hp|damage|times|retries|attempts)$", RegexOptions.IgnoreCase)]
    private static partial Regex NumericKey();

    /// <summary>
    /// A JSON number node for <paramref name="d"/>: an int/long when it is integral, otherwise a double. JsonValue.Create(double) makes a
    /// double-backed node whose explicit (int?) cast throws "A value of type 'System.Double' cannot be converted to a 'System.Int32'"
    /// (that is what a --var / plan var like controllableTimeoutMs=60000 produced).
    /// </summary>
    public static JsonNode NumberNode(double d) {
        if (Math.Abs(d - Math.Round(d)) < 1e-9 && Math.Abs(d) < int.MaxValue) return JsonValue.Create((int) Math.Round(d));
        if (Math.Abs(d - Math.Round(d)) < 1e-9 && Math.Abs(d) < long.MaxValue / 2.0) return JsonValue.Create((long) Math.Round(d));
        return JsonValue.Create(d);
    }

    /// <summary>Re-creates double-backed numeric nodes with integral values as int/long (no-op for strings, ints and JSON-parsed nodes).</summary>
    public static JsonNode? NormalizeNumber(JsonNode? v) {
        if (v is JsonValue jv && !jv.TryGetValue<int>(out _) && !jv.TryGetValue<long>(out _) && jv.TryGetValue<double>(out var d) && double.IsFinite(d)) return NumberNode(d);
        return v;
    }

    public static JsonNode? CoerceNumeric(string key, JsonNode? v) {
        if (v is JsonValue nv && NumericKey().IsMatch(key)) v = NormalizeNumber(nv);
        if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length > 0 && s.Length < 20 && NumericKey().IsMatch(key)
            && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)) {
            return NumberNode(d);
        }

        return v;
    }

    public static JsonNode? ApplyString(string s, JsonObject context) {
        for (var guard = 0; guard < 32; guard++) {
            // Exactly one reference: substitute the JSON value itself (keeps numbers, booleans, objects).
            var whole = Whole().Match(s);
            if (whole.Success) return Resolve(whole.Groups[1].Value.Trim(), context)?.DeepClone();

            var matches = Innermost().Matches(s);
            if (matches.Count == 0) return JsonValue.Create(s);

            // If the string is a single outer reference containing nested ones, only resolve the nested ones now so
            // the outer reference can still be substituted with its typed value.
            var nestedOnly = s.StartsWith("${", StringComparison.Ordinal) && s.EndsWith('}') && IsSingleOuter(s);
            var sb = new StringBuilder();
            var last = 0;
            foreach (Match m in matches) {
                if (nestedOnly && m.Index == 0 && m.Length == s.Length) continue;
                sb.Append(s, last, m.Index - last);
                sb.Append(JsonPath.Stringify(Resolve(m.Groups[1].Value.Trim(), context)) ?? "null");
                last = m.Index + m.Length;
            }

            sb.Append(s, last, s.Length - last);
            s = sb.ToString();
        }

        throw new ScenarioException($"Interpolation did not converge for '{s}'");
    }

    /// <summary>True if the string is one ${...} whose closing brace is the last character.</summary>
    private static bool IsSingleOuter(string s) {
        var depth = 0;
        for (var i = 0; i < s.Length; i++) {
            if (s[i] == '$' && i + 1 < s.Length && s[i + 1] == '{') {
                depth++;
                i++;
            } else if (s[i] == '}') {
                depth--;
                if (depth == 0 && i != s.Length - 1) return false;
            }
        }

        return depth == 0;
    }

    private static JsonNode? Resolve(string expr, JsonObject context) {
        // ${=expression}: arithmetic over numbers (after inner references are substituted), e.g.
        // ${=round(${d.data.oldHp} / ${d.data.oldFactor})} or ${=1 + ${enemyPercent} / 100}.
        if (expr.StartsWith('=')) {
            var value = Calc.Evaluate(expr[1..]);
            if (Math.Abs(value - Math.Round(value)) >= 1e-9 || Math.Abs(value) >= 9e15) return JsonValue.Create(value);
            var whole = (long) Math.Round(value);
            // int when it fits, so step fields read as (int?) (timeoutMs, ms, count) accept it
            return whole is >= int.MinValue and <= int.MaxValue ? JsonValue.Create((int) whole) : JsonValue.Create(whole);
        }

        // ${text.buttons.yes|YES}: the words the mod shows, from its texts.json, so that a reworded button is still found
        if (expr.StartsWith("text.")) return JsonValue.Create(ModTexts.Resolve(expr[5..]));

        if (expr.StartsWith("env.")) {
            var value = Environment.GetEnvironmentVariable(expr[4..]);
            if (value == null) throw new ScenarioException($"Environment variable '{expr[4..]}' is not set");
            return JsonValue.Create(value);
        }

        if (!JsonPath.TrySelect(context, expr, out var v)) {
            throw new ScenarioException($"Cannot resolve '${{{expr}}}'");
        }

        return v;
    }
}

/// <summary>
/// The words of the mod by their key in texts.json: first from the file HARNESS_TEXTS_JSON (the own file of a game, it
/// may hold only some), then from SSMP/Resource/texts.json of the mod's checkout (HARNESS_SSMP_REPO, SSMP_REPO or the
/// usual one). What stands after "|" is for a checkout without the file.
/// </summary>
public static class ModTexts {
    public static string Resolve(string reference) {
        var bar = reference.IndexOf('|');
        var key = bar < 0 ? reference : reference[..bar];
        var repo = Environment.GetEnvironmentVariable("HARNESS_SSMP_REPO") ??
                   Environment.GetEnvironmentVariable("SSMP_REPO") ?? "/srv/workspace/repos/SSMP/SSMP";
        var files = new[] {
            Environment.GetEnvironmentVariable("HARNESS_TEXTS_JSON"), Path.Combine(repo, "SSMP", "Resource", "texts.json")
        };
        foreach (var file in files) {
            if (Find(file, key) is { } text) return text;
        }

        return bar < 0
            ? throw new ScenarioException($"No text '{key}' in texts.json of {repo}")
            : reference[(bar + 1)..];
    }

    private static string? Find(string? file, string key) {
        if (string.IsNullOrEmpty(file) || !File.Exists(file)) return null;

        var options = new System.Text.Json.JsonDocumentOptions {
            CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true
        };
        JsonNode? node;
        try {
            node = JsonNode.Parse(File.ReadAllText(file), documentOptions: options);
        } catch (System.Text.Json.JsonException e) {
            throw new ScenarioException($"{file} cannot be read: {e.Message}");
        }

        foreach (var part in key.Split('.')) node = (node as JsonObject)?[part];
        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }
}

public sealed class ScenarioException(string message) : Exception(message);

/// <summary>Tiny arithmetic evaluator for ${=...}: + - * / %, parentheses, unary minus, round(x[, digits]), floor,
/// ceil, abs, min(a, b), max(a, b). Numbers use '.' as decimal separator.</summary>
public static class Calc {
    public static double Evaluate(string text) {
        var pos = 0;
        var v = Expr(text, ref pos);
        Skip(text, ref pos);
        if (pos != text.Length) throw new ScenarioException($"${{={text}}}: unexpected '{text[pos..]}'");
        return v;
    }

    private static void Skip(string t, ref int p) {
        while (p < t.Length && char.IsWhiteSpace(t[p])) p++;
    }

    private static double Expr(string t, ref int p) {
        var v = Term(t, ref p);
        while (true) {
            Skip(t, ref p);
            if (p < t.Length && t[p] is '+' or '-') {
                var op = t[p++];
                var r = Term(t, ref p);
                v = op == '+' ? v + r : v - r;
            } else {
                return v;
            }
        }
    }

    private static double Term(string t, ref int p) {
        var v = Factor(t, ref p);
        while (true) {
            Skip(t, ref p);
            if (p < t.Length && t[p] is '*' or '/' or '%') {
                var op = t[p++];
                var r = Factor(t, ref p);
                v = op == '*' ? v * r : op == '/' ? v / r : v % r;
            } else {
                return v;
            }
        }
    }

    private static double Factor(string t, ref int p) {
        Skip(t, ref p);
        if (p >= t.Length) throw new ScenarioException($"${{={t}}}: unexpected end");
        if (t[p] == '-') {
            p++;
            return -Factor(t, ref p);
        }

        if (t[p] == '(') {
            p++;
            var v = Expr(t, ref p);
            Skip(t, ref p);
            if (p >= t.Length || t[p] != ')') throw new ScenarioException($"${{={t}}}: missing ')'");
            p++;
            return v;
        }

        if (char.IsLetter(t[p])) {
            var start = p;
            while (p < t.Length && char.IsLetter(t[p])) p++;
            var name = t[start..p].ToLowerInvariant();
            Skip(t, ref p);
            if (p >= t.Length || t[p] != '(') throw new ScenarioException($"${{={t}}}: '{name}' needs '('");
            p++;
            var args = new List<double> { Expr(t, ref p) };
            Skip(t, ref p);
            while (p < t.Length && t[p] == ',') {
                p++;
                args.Add(Expr(t, ref p));
                Skip(t, ref p);
            }

            if (p >= t.Length || t[p] != ')') throw new ScenarioException($"${{={t}}}: missing ')'");
            p++;
            return name switch {
                "round" => args.Count > 1 ? Math.Round(args[0], (int) args[1], MidpointRounding.AwayFromZero)
                    : Math.Round(args[0], MidpointRounding.AwayFromZero),
                "floor" => Math.Floor(args[0]),
                "ceil" => Math.Ceiling(args[0]),
                "abs" => Math.Abs(args[0]),
                "min" => args.Min(),
                "max" => args.Max(),
                // if(c, a, b): a when c is non-zero, else b (both are evaluated).
                "if" when args.Count == 3 => args[0] != 0 ? args[1] : args[2],
                _ => throw new ScenarioException($"${{={t}}}: unknown function '{name}'")
            };
        }

        var s = p;
        while (p < t.Length && (char.IsDigit(t[p]) || t[p] is '.' or 'e' or 'E' ||
                                (t[p] is '+' or '-' && p > s && t[p - 1] is 'e' or 'E'))) p++;
        if (s == p || !double.TryParse(t[s..p], NumberStyles.Float, CultureInfo.InvariantCulture, out var num)) {
            throw new ScenarioException($"${{={t}}}: expected a number at '{t[s..]}'");
        }

        return num;
    }
}

/// <summary>Assertion evaluation. See README "Assertions" for the operator list.</summary>
public static class Assertions {
    public sealed record Outcome(bool Pass, string Description, JsonNode? Actual);

    public static readonly string[] Ops = [
        "eq", "ne", "gt", "gte", "lt", "lte", "approx", "exists", "notExists", "contains", "notContains",
        "matches", "in", "truthy", "falsy", "sameItems"
    ];

    /// <summary>
    /// Evaluates {path|left, op=eq, value|right, tolerance?} against <paramref name="subject"/>. Values must already be
    /// interpolated.
    /// </summary>
    public static Outcome Evaluate(JsonNode? subject, JsonObject a) {
        // Combinators: {"any": [assertions]} passes if one does, {"all": [...]} if every one does.
        if (a.Count is 1 or 2 && (a["any"] ?? a["all"]) is JsonArray list && (a.Count == 1 || a.ContainsKey("message"))) {
            var isAny = a.ContainsKey("any");
            var results = list.OfType<JsonObject>().Select(x => Evaluate(subject, x)).ToList();
            var anyPass = isAny ? results.Any(r => r.Pass) : results.All(r => r.Pass);
            var comboDesc = (string?) a["message"] ??
                       $"{(isAny ? "any" : "all")}({string.Join(" | ", results.Select(r => r.Description))})";
            var comboActual = new JsonArray(results.Select(r => r.Actual?.DeepClone()).ToArray());
            return new Outcome(anyPass, comboDesc, comboActual);
        }

        var op = (string?) a["op"] ?? "eq";
        bool found;
        JsonNode? actual;
        string what;
        if (a.ContainsKey("left")) {
            actual = a["left"];
            found = true;
            what = $"left({JsonPath.Stringify(actual) ?? "null"})";
        } else {
            var path = (string?) a["path"] ?? "";
            found = JsonPath.TrySelect(subject, path, out actual);
            what = path.Length == 0 ? "value" : path;
        }

        JsonNode? expected;
        if ((string?) a["valuePath"] is { } valuePath) {
            // Compare with another value of the same subject, e.g. host vs client in a multi-instance waitFor.
            if (!JsonPath.TrySelect(subject, valuePath, out expected) && op is not ("exists" or "notExists" or "truthy" or "falsy")) {
                return new Outcome(false, $"{what} {op} <{valuePath}> (valuePath not found)", found ? actual?.DeepClone() : null);
            }
        } else {
            expected = a.ContainsKey("value") ? a["value"] : a["right"];
        }
        var tolerance = (double?) a["tolerance"];
        if (op == "sameItems") return SameItems(what, actual, expected, a);
        var pass = op switch {
            "exists" => found && actual != null,
            "notExists" => !found || actual == null,
            "truthy" => found && Truthy(actual),
            "falsy" => !found || !Truthy(actual),
            _ when !found => false,
            "eq" => EqualsLoose(actual, expected),
            "ne" => !EqualsLoose(actual, expected),
            "gt" => Compare(actual, expected) is > 0,
            "gte" => Compare(actual, expected) is >= 0,
            "lt" => Compare(actual, expected) is < 0,
            "lte" => Compare(actual, expected) is <= 0,
            "approx" => Approx(actual, expected, tolerance ?? 0.01),
            "contains" => Contains(actual, expected),
            "notContains" => !Contains(actual, expected),
            "matches" => JsonPath.Stringify(actual) is { } s && Regex.IsMatch(s, JsonPath.Stringify(expected) ?? ""),
            "in" => expected is JsonArray arr && arr.Any(e => EqualsLoose(actual, e)),
            _ => throw new ScenarioException($"Unknown assertion op '{op}' (valid: {string.Join(", ", Ops)})")
        };

        var shownExpected = (string?) a["valuePath"] is { } vp ? $" <{vp}>={(expected != null ? Short(expected) : "null")}" :
            expected != null ? " " + Short(expected) : "";
        var desc = (string?) a["message"] ??
                   $"{what} {op}{shownExpected}{(tolerance != null ? $" ±{tolerance}" : "")}";
        return new Outcome(pass, desc, found ? actual?.DeepClone() : null);
    }

    /// <summary>
    /// op "sameItems": two arrays of objects (path vs value/valuePath) hold the same items, matched by "key" (items
    /// without the key are ignored), with equal "fields" (array of paths inside an item, compared loosely).
    /// E.g. both instances list the same ssmpIds with equal hp. Actual = the differences.
    /// </summary>
    private static Outcome SameItems(string what, JsonNode? left, JsonNode? right, JsonObject a) {
        var key = (string?) a["key"] ?? throw new ScenarioException("op sameItems needs 'key'");
        var fields = (a["fields"] as JsonArray)?.Select(f => (string) f!).ToList() ?? [];
        var desc = (string?) a["message"] ?? $"{what} sameItems by {key}{(fields.Count > 0 ? $" ({string.Join(", ", fields)} equal)" : "")}";
        if (left is not JsonArray la || right is not JsonArray ra) {
            return new Outcome(false, desc + " (both sides must be arrays)", left?.DeepClone());
        }

        static Dictionary<string, JsonNode?> Index(JsonArray arr, string key) {
            var d = new Dictionary<string, JsonNode?>();
            foreach (var e in arr) {
                if (JsonPath.TrySelect(e, key, out var k) && k != null && JsonPath.Stringify(k) is { } ks) d.TryAdd(ks, e);
            }

            return d;
        }

        var l = Index(la, key);
        var r = Index(ra, key);
        var diffs = new JsonArray();
        foreach (var k in l.Keys.Except(r.Keys)) diffs.Add($"{key}={k} only on the left");
        foreach (var k in r.Keys.Except(l.Keys)) diffs.Add($"{key}={k} only on the right");
        foreach (var k in l.Keys.Intersect(r.Keys)) {
            foreach (var f in fields) {
                JsonPath.TrySelect(l[k], f, out var lv);
                JsonPath.TrySelect(r[k], f, out var rv);
                if (!EqualsLoose(lv, rv)) diffs.Add($"{key}={k}: {f} {JsonPath.Stringify(lv) ?? "null"} vs {JsonPath.Stringify(rv) ?? "null"}");
            }
        }

        var pass = diffs.Count == 0 && (l.Count > 0 || (bool?) a["allowEmpty"] == true);
        if (l.Count == 0 && diffs.Count == 0) diffs.Add($"no items with '{key}'");
        return new Outcome(pass, $"{desc} [{l.Count} vs {r.Count} keyed items]", diffs);
    }

    private static string Short(JsonNode n) {
        var s = n.ToJsonString();
        return s.Length > 120 ? s[..117] + "..." : s;
    }

    public static bool Truthy(JsonNode? n) => n switch {
        null => false,
        JsonValue v when v.GetValueKind() == JsonValueKind.False => false,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => JsonPath.TryNumber(v, out var d) && d != 0,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().Length > 0,
        _ => true
    };

    public static bool EqualsLoose(JsonNode? a, JsonNode? b) {
        if (a == null || b == null) return a == null && b == null;
        if (a is JsonValue && b is JsonValue) {
            // Numeric comparison when at least one side is a JSON number ("3" == 3, 3.0 == 3).
            var numeric = a.GetValueKind() == JsonValueKind.Number || b.GetValueKind() == JsonValueKind.Number;
            if (numeric && JsonPath.TryNumber(a, out var x) && JsonPath.TryNumber(b, out var y)) {
                return Math.Abs(x - y) < 1e-9;
            }

            return JsonPath.Stringify(a) == JsonPath.Stringify(b);
        }

        return JsonNode.DeepEquals(a, b);
    }

    private static int? Compare(JsonNode? a, JsonNode? b) {
        if (JsonPath.TryNumber(a, out var x) && JsonPath.TryNumber(b, out var y)) return x.CompareTo(y);
        var sa = JsonPath.Stringify(a);
        var sb = JsonPath.Stringify(b);
        return sa == null || sb == null ? null : string.CompareOrdinal(sa, sb);
    }

    /// <summary>Numbers: |a-b| ≤ tol. Objects with x/y: Euclidean distance ≤ tol (positions).</summary>
    private static bool Approx(JsonNode? a, JsonNode? b, double tol) {
        if (JsonPath.TryNumber(a, out var x) && JsonPath.TryNumber(b, out var y)) return Math.Abs(x - y) <= tol;
        if (a is JsonObject oa && b is JsonObject ob &&
            JsonPath.TryNumber(oa["x"], out var ax) && JsonPath.TryNumber(oa["y"], out var ay) &&
            JsonPath.TryNumber(ob["x"], out var bx) && JsonPath.TryNumber(ob["y"], out var by)) {
            return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by)) <= tol;
        }

        return false;
    }

    private static bool Contains(JsonNode? actual, JsonNode? expected) => actual switch {
        JsonArray arr => arr.Any(e => EqualsLoose(e, expected)),
        JsonObject obj => expected != null && obj.ContainsKey(JsonPath.Stringify(expected) ?? ""),
        _ => JsonPath.Stringify(actual) is { } s && s.Contains(JsonPath.Stringify(expected) ?? "", StringComparison.OrdinalIgnoreCase)
    };

    /// <summary>Converts a `match` shorthand object ({path: expected}) into eq assertions.</summary>
    public static IEnumerable<JsonObject> FromMatch(JsonObject? match) {
        if (match == null) yield break;
        foreach (var (k, v) in match) {
            yield return new JsonObject { ["path"] = k, ["op"] = "eq", ["value"] = v?.DeepClone() };
        }
    }
}
