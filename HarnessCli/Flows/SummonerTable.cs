using System.Text;
using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>`harness summoner-table [--census census.json] [--format csv|md] [--out FILE]`: the census "summoners" as CSV (default) or markdown.</summary>
internal static class SummonerTable {
    public static int Command(Args a) {
        var path = a.Option("census") ?? Path.Combine(Program.ReportDir(), "census", "census.json");
        if (!File.Exists(path)) throw new CliError($"census not found: {path} (run the census first; the summoners come from `entities spawns=true`)");
        var doc = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new CliError("census.json is not an object");
        var text = Render(doc, (a.Option("format") ?? "csv").ToLowerInvariant());
        if (a.Option("out") is { } o) { Hx.WriteAtomic(o, text); Console.Error.WriteLine($"wrote {o}"); } else Console.Write(text);
        return 0;
    }

    private static string Csv(string? s) => s != null && s.IndexOfAny([',', '"', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s ?? "";

    public static string Render(JsonObject census, string format) {
        var rows = new List<string[]>();
        foreach (var t in (census["summoners"] as JsonArray ?? []).OfType<JsonObject>()) {
            foreach (var s in (t["spawns"] as JsonArray ?? []).OfType<JsonObject>()) {
                rows.Add([(string?) t["type"] ?? "", (string?) s["prefab"] ?? "", (string?) s["spawnedType"] ?? "", (string?) s["mechanism"] ?? "", (string?) s["action"] ?? "",
                          (string?) s["fsm"] ?? "", (string?) s["state"] ?? "", (string?) s["from"] ?? "", ((int?) s["entities"] ?? 0).ToString(), string.Join(" ", (s["scenes"] as JsonArray ?? []).Select(x => (string?) x))]);
            }
        }

        string[] head = ["type", "prefab", "spawnedType", "mechanism", "action", "fsm", "state", "from", "entities", "scenes"];
        var sb = new StringBuilder();
        if (format == "md") {
            sb.AppendLine("| " + string.Join(" | ", head) + " |").AppendLine("|" + string.Concat(head.Select(_ => " --- |")));
            foreach (var r in rows) sb.AppendLine("| " + string.Join(" | ", r.Select(x => Hx.Md(x))) + " |");
        } else {
            sb.AppendLine(string.Join(",", head));
            foreach (var r in rows) sb.AppendLine(string.Join(",", r.Select(Csv)));
        }

        return sb.ToString();
    }
}
