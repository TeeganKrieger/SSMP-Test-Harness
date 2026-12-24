using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// What <c>harness flow</c> refuses before it does anything: an option it does not know (a flow always RUNS), and picking its games by itself while a game is
/// in a session (somebody's test).
/// </summary>
internal static class FlowGuard {
    private static readonly string[] Options = ["instance", "var", "verbose", "no-screenshots", "report", "daemon", "no-daemon", "listen", "token"];

    public static void CheckOptions(Args a) {
        var unknown = a.OptionNames.Where(o => !Options.Contains(o)).Distinct().ToList();
        if (unknown.Count > 0) {
            throw new UsageException($"harness flow has no option {string.Join(", ", unknown.Select(o => "--" + o))} (options: {string.Join(", ", Options.Select(o => "--" + o))}). " +
                                     "Nothing was run. To only check or show a flow: harness flows validate NAME, harness flows NAME.");
        }

        foreach (var kv in a.Options("var")) {
            if (!kv.Contains('=')) throw new UsageException($"--var needs name=value, not '{kv}'. Nothing was run.");
        }
    }

    /// <summary>Why the flow must not start, null = it may.</summary>
    /// <param name="multi">A multi-instance flow: its games come from its variables, not from --instance.</param>
    /// <param name="instanceNamed">--instance was given.</param>
    /// <param name="busy">Connected games that are in a session (or did not answer).</param>
    /// <param name="connected">All connected games.</param>
    /// <param name="defaults">The flow's declared variables with their defaults.</param>
    /// <param name="given">The --var values.</param>
    public static string? Refusal(bool multi, bool instanceNamed, IReadOnlyCollection<string> busy, IReadOnlyCollection<string> connected,
        IReadOnlyDictionary<string, string> defaults, IReadOnlyDictionary<string, string> given) {
        if (busy.Count == 0) return null;
        var games = string.Join(", ", busy);
        if (!multi) {
            return instanceNamed ? null : $"{games} in a session: name the game with --instance NAME. Nothing was run.";
        }

        bool Names(string value) => value.Split(',').Any(v => connected.Contains(v.Trim(), StringComparer.OrdinalIgnoreCase));
        var byDefault = defaults.Where(d => !given.ContainsKey(d.Key))
            .SelectMany(d => d.Value.Split(',').Select(v => (d.Key, Game: v.Trim())))
            .Where(x => busy.Contains(x.Game, StringComparer.OrdinalIgnoreCase)).ToList();
        if (byDefault.Count > 0) {
            return $"{string.Join(", ", byDefault.Select(x => $"{x.Game} (the default of {x.Key})"))} is in a session: name every game of this flow with --var. Nothing was run.";
        }

        return given.Values.Any(Names) ? null : $"{games} in a session: name the games of this flow with --var (e.g. --var hostInstance=NAME). Nothing was run.";
    }

    public static async Task Require(IHarnessBackend backend, JsonObject flow, Args a) {
        var connected = (await backend.Instances()).Select(i => (string?) i?["instance"]).OfType<string>().ToList();
        var busy = new List<string>();
        foreach (var name in connected) {
            try {
                var r = await backend.Call(name, "ssmp/status", null, 8000);
                if ((bool?) r["ok"] != true || (bool?) r["result"]?["connected"] == true || (bool?) r["result"]?["hostingServer"] == true) busy.Add(name);
            } catch (Exception e) when (e is HttpRequestException or TimeoutException or CliError) {
                busy.Add(name);
            }
        }

        static string Text(JsonNode? v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : v?.ToJsonString() ?? "";
        var defaults = (flow["vars"] as JsonObject ?? new JsonObject()).ToDictionary(kv => kv.Key, kv => Text(kv.Value));
        var given = new Dictionary<string, string>();
        foreach (var kv in a.Options("var")) {
            var eq = kv.IndexOf('=');
            given[kv[..eq]] = kv[(eq + 1)..];
        }

        if (Refusal((bool?) flow["multiInstance"] == true, a.Options("instance").Any(), busy, connected, defaults, given) is { } why) throw new CliError(why);
    }
}
