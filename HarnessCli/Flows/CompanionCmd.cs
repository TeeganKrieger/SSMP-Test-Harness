using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>`harness companion &lt;instance&gt; start|stop|status [...]`: thin wrapper around the plugin commands companion/start, companion/stop, companion/status.</summary>
public static class CompanionCmd {
    public static async Task<int> Command(Args a) {
        if (a.Positional.Count != 2 || a.Positional[1] is not ("start" or "stop" or "status")) {
            throw new UsageException("companion needs <instance> start|stop|status [--player NAME] [--aggressiveness 0..1|low|medium|high] [--no-teleport] [--invulnerable] [--no-wander] [--wander-radius N] [--leash N]");
        }

        var args = new JsonObject();
        if (a.Positional[1] == "start") {
            if (a.Option("player") is { } p) args["player"] = p;
            if (a.Option("aggressiveness") is { } g) args["aggressiveness"] = double.TryParse(g, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : g;
            if (a.Flag("no-teleport")) args["teleport"] = false;
            if (a.Flag("invulnerable")) args["invulnerable"] = true;
            if (a.Flag("no-wander")) args["wander"] = false;
            if (a.Option("wander-radius") is { } wr && double.TryParse(wr, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var wrd)) args["wanderRadius"] = wrd;
            if (a.Option("leash") is { } l && double.TryParse(l, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ld)) args["leash"] = ld;
        }

        await using var backend = await Program.BackendFor(a);
        var resp = await backend.Call(a.Positional[0], "companion/" + a.Positional[1], args, 10000);
        Console.WriteLine(resp.ToJsonString(Json.Pretty));
        return (bool?) resp["ok"] == true ? 0 : 1;
    }
}
