using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// Best-effort in-game status overlay updates (plugin command ui/label) from sessions, flows and the census.
/// Fire-and-forget, serialised per instance (so updates arrive in order), never throws, never slows the caller.
/// An instance whose plugin does not know ui/label (old build) is skipped from then on. HARNESS_NO_OVERLAY=1 disables it.
/// </summary>
public static class OverlayLabel {
    private static readonly ConcurrentDictionary<string, Task> Chains = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> Unsupported = new(StringComparer.OrdinalIgnoreCase);
    private static bool Off => Environment.GetEnvironmentVariable("HARNESS_NO_OVERLAY") is "1" or "true";

    /// <summary>Instance names, or null/empty = every connected instance ("all").</summary>
    public static void Set(IHarnessBackend backend, IEnumerable<string>? instances, JsonObject args) {
        if (Off) return;
        try {
            var list = instances?.ToList();
            if (list == null || list.Count == 0) {
                // Resolve "all" off the caller's path.
                _ = Task.Run(async () => {
                    try { Send(backend, (await Hx.Connected(backend)), args); } catch { /* best effort */ }
                });
                return;
            }

            Send(backend, list, args);
        } catch {
            // never throw into a flow
        }
    }

    private static void Send(IHarnessBackend backend, IEnumerable<string> instances, JsonObject args) {
        foreach (var inst in instances.Distinct(StringComparer.OrdinalIgnoreCase)) {
            if (inst.Length == 0 || Unsupported.ContainsKey(inst)) continue;
            var payload = (JsonObject) args.DeepClone();
            Chains.AddOrUpdate(inst, _ => Run(backend, inst, payload, Task.CompletedTask), (_, prev) => Run(backend, inst, payload, prev));
        }
    }

    private static async Task Run(IHarnessBackend backend, string inst, JsonObject payload, Task prev) {
        try { await prev; } catch { /* ignored */ }
        try {
            var r = await backend.Call(inst, "ui/label", payload, 5000);
            if ((string?) r["error"]?["code"] == "unknown_command") Unsupported[inst] = true;
        } catch {
            // best effort
        }
    }

    /// <summary>Waits (max <paramref name="maxMs"/>) for queued updates so a short-lived CLI process does not drop the last one.</summary>
    public static async Task Flush(int maxMs = 3000) {
        try {
            await Task.WhenAny(Task.WhenAll(Chains.Values.ToArray()), Task.Delay(maxMs));
        } catch {
            // ignored
        }
    }

    public static string Eta(double seconds) => Math.Max(0, Math.Round(seconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>`harness label &lt;inst|all|a,b&gt; [--title T] [--desc D] [--phase P] [--progress 3/10] [--eta 12m] [--role R] [--toast T] [--toast-seconds N] [--hide|--show] [--clear | --unset title,phase,...]`.</summary>
    public static async Task<int> Command(Args a) {
        if (a.Positional.Count != 1) throw new UsageException("label needs <instance|all|a,b> and options (--title --desc --phase --progress --eta --role --toast --clear --unset --hide --show)");
        var args = new JsonObject();
        foreach (var (opt, key) in new[] { ("title", "title"), ("desc", "description"), ("description", "description"), ("phase", "phase"), ("progress", "progress"), ("eta", "eta"), ("role", "role"), ("toast", "toast") }) {
            if (a.Option(opt) is { } v) args[key] = v;
        }

        if (a.Option("toast-seconds") is { } ts && double.TryParse(ts, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tsv)) args["toastSeconds"] = tsv;
        if (a.Option("unset") is { } fields) args["clear"] = new JsonArray(fields.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(f => (JsonNode) JsonValue.Create(f)!).ToArray());
        if (a.Flag("clear")) args["clear"] = true; // all fields; combine with --title etc. to replace everything

        if (a.Flag("hide")) args["visible"] = false;
        if (a.Flag("show")) args["visible"] = true;
        if (args.Count == 0) throw new UsageException("label: nothing to set (use --title/--desc/--phase/--progress/--eta/--role/--toast/--clear/--unset/--hide/--show)");
        await using var backend = await Program.BackendFor(a);
        var target = a.Positional[0];
        var names = target.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? await Hx.Connected(backend)
            : target.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var bad = 0;
        foreach (var n in names) {
            var r = await backend.Call(n, "ui/label", (JsonObject) args.DeepClone(), 10000);
            if ((bool?) r["ok"] == true) Console.WriteLine($"{n}: ok");
            else { bad++; Console.WriteLine($"{n}: {Hx.Err(r)}"); }
        }

        if (names.Count == 0) { Console.WriteLine("no instances connected"); return 1; }
        return bad == 0 ? 0 : 1;
    }
}
