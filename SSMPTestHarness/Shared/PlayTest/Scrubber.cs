using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace SSMPTestHarness.Shared.PlayTest;

/// <summary>
/// Removes personal data from everything the play test recorder writes: chat (dropped entirely), Windows user and
/// machine name, file paths, IP addresses, host names, links and Steam ids. In-game player names are kept.
/// </summary>
public sealed class Scrubber {
    public const int MaxString = 2000;

    /// <summary>SSMP events that are never recorded (they carry text typed by players).</summary>
    private static readonly HashSet<string> DroppedEvents = new(StringComparer.OrdinalIgnoreCase) { "chat" };

    /// <summary>Field names (without case and underscores) whose value is never recorded.</summary>
    private static readonly Regex SensitiveKey = new(
        "^(text|input|command|args|address|ip|ipaddress|endpoint|remote|host(name|address)|server(address|name|url)|port|url|uri|" +
        "lobby(id|name)?|steam(id|name)?|token|password|passphrase|auth(key|token)?|authkey|secret|machine|device|" +
        "osuser|windowsuser|directory|settingsfile|multiplayerpath)$|(path|dir|folder|(?<!pro)file)$",
        RegexOptions.IgnoreCase);

    // The mod's log lines start with the class that wrote them: "[SSMP.Util.TestEventLog] [SSMP-TEST] {...}". Only there
    // does the marker count: a line that merely quotes it (a chat line in the server's log, say) is no event.
    private static readonly Regex TestLine = new(@"^(\[[\w.+`<>]+\] )?\[SSMP-TEST\] ");

    public static bool IsTestLine(string message) => TestLine.IsMatch(message);

    private static readonly (Regex pattern, string with)[] Patterns = {
        (new Regex(@"\b[a-zA-Z][a-zA-Z0-9+.-]*://[^\s""'<>]+"), "<url>"),
        // Windows drive and network paths, then absolute Unix paths: to the end of the quoted part or line (they may contain spaces).
        (new Regex(@"(?<![a-zA-Z])[a-zA-Z]:[\\/][^""'<>|\r\n]*"), "<path>"),
        (new Regex(@"\\\\[^\\/\s""']+[\\/][^""'<>|\r\n]*"), "<path>"),
        (new Regex(@"(?<![\w.\-)])(~|/(home|Users|mnt|media|run|var|tmp|opt|srv|root|etc|usr))/[^""'<>|\r\n]*"), "<path>"),
        (new Regex(@"(?<![\d.])(\d{1,3}\.){3}\d{1,3}(:\d{1,5})?(?![\d.]|\+[0-9a-f])"), "<ip>"),
        (new Regex(@"(?<![\w:])(([0-9a-fA-F]{1,4}:){7}[0-9a-fA-F]{1,4}|([0-9a-fA-F]{1,4}:){0,6}:(:[0-9a-fA-F]{1,4}){1,6}|([0-9a-fA-F]{1,4}:){1,6}:([0-9a-fA-F]{1,4}(:[0-9a-fA-F]{1,4}){0,5})?)(%\w+)?(?![\w:])"), "<ip>"),
        (new Regex(@"\b\d{15,20}\b"), "<id>"),
        // Host names: lower-case well known endings only, so C# names such as System.Net stay.
        (new Regex(@"\b[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*\.(com|net|org|de|io|dev|me|eu|uk|fr|nl|at|ch|info|xyz|gg|internal|local|lan|home|pl|se|no|dk|fi|es|it|be|cz|ru|us|ca|au|br|jp|app|cloud|link|online|site)\b(:\d{1,5})?"), "<host>")
    };

    private readonly List<Regex> _secrets = new();
    private readonly HashSet<string> _playerNames = new(StringComparer.Ordinal);

    /// <param name="secrets">Words that must never appear, e.g. the Windows user and machine name.</param>
    public Scrubber(params string?[] secrets) {
        foreach (var s in secrets) {
            if (s == null || s.Trim().Length < 3) continue;
            _secrets.Add(new Regex(@"(?<![\p{L}\p{N}])" + Regex.Escape(s.Trim()) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase));
        }
    }

    /// <summary>An in-game name: a value that is exactly this name is kept, even if it equals the Windows user name.</summary>
    public void AllowPlayerName(string? name) {
        if (!string.IsNullOrEmpty(name)) _playerNames.Add(name!);
    }

    public static bool IsDropped(string? eventName) => eventName != null && DroppedEvents.Contains(eventName);

    public static bool IsSensitiveKey(string key) => SensitiveKey.IsMatch(key.Replace("_", ""));

    public string Text(string? value) {
        if (string.IsNullOrEmpty(value)) return "";
        var s = value!;
        if (_playerNames.Contains(s)) return s;
        if (s.Length > MaxString * 4) s = s.Substring(0, MaxString * 4);
        foreach (var (pattern, with) in Patterns) s = pattern.Replace(s, with);
        foreach (var secret in _secrets) s = secret.Replace(s, "<name>");
        return s.Length > MaxString ? s.Substring(0, MaxString) + "..." : s;
    }

    // Unlike the one for log lines, this one also takes an address that ends a sentence.
    private static readonly Regex TypedIp = new(@"(?<![\d.])(\d{1,3}\.){3}\d{1,3}(:\d{1,5})?(?!\.?\d)");

    /// <summary>
    /// Text a player typed into the feedback window: only the Windows user and machine name and IP addresses are cut
    /// out, everything else stays word for word. Half characters (a cut emoji) are removed.
    /// </summary>
    public string TypedText(string? value) {
        if (string.IsNullOrEmpty(value)) return "";
        var s = Regex.Replace(value!.Replace("\r\n", "\n").Replace('\r', '\n'),
            @"[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]", "");
        s = TypedIp.Replace(s, "<ip>");
        s = Patterns[5].pattern.Replace(s, Patterns[5].with); // IPv6
        foreach (var secret in _secrets) s = secret.Replace(s, "<name>");
        return s;
    }

    /// <summary>A scrubbed copy: sensitive fields removed, every remaining string (and key) scrubbed.</summary>
    public JToken Clean(JToken token, int depth = 0) {
        if (depth > 8) return JValue.CreateString("...");
        switch (token) {
            case JObject o: {
                var result = new JObject();
                foreach (var p in o.Properties()) {
                    if (IsSensitiveKey(p.Name)) continue;
                    result[Text(p.Name)] = Clean(p.Value, depth + 1);
                }

                return result;
            }
            case JArray a: {
                var result = new JArray();
                foreach (var item in a) {
                    if (result.Count >= 200) break;
                    result.Add(Clean(item, depth + 1));
                }

                return result;
            }
            case JValue { Type: JTokenType.Integer } v when v.ToString().TrimStart('-').Length >= 15:
                return JValue.CreateString("<id>");
            case JValue { Type: JTokenType.Integer or JTokenType.Float or JTokenType.Boolean or JTokenType.Null }:
                return token.DeepClone();
            default:
                return JValue.CreateString(Text(token.ToString()));
        }
    }

    /// <summary>The event of a "[SSMP-TEST] {json}" log message, scrubbed; null for other or dropped lines.</summary>
    public JObject? Event(string message) {
        var marker = TestLine.Match(message);
        if (!marker.Success) return null;
        JObject data;
        try {
            var json = message.Substring(marker.Length);
            // before parsing: a chat event is dropped whatever its other fields are called
            if (json.StartsWith("{\"event\":\"chat\"", StringComparison.Ordinal)) return null;
            data = JObject.Parse(json);
        } catch (Exception) {
            return null;
        }

        var name = (string?) data["event"];
        return name == null || IsDropped(name) ? null : (JObject) Clean(data);
    }

    /// <summary>A scrubbed error line, or null when the line may quote chat.</summary>
    public string? LogLine(string source, string message) {
        if (message.IndexOf("chat", StringComparison.OrdinalIgnoreCase) >= 0 ||
            source.IndexOf("chat", StringComparison.OrdinalIgnoreCase) >= 0) return null;
        return Text(message);
    }
}
