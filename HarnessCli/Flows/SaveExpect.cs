using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// A one-time expectation that an export (world-bound saves, event world_export) writes ONE single-player slot of a machine: without it an export raises the
/// save alert like any other change. Only the change an export makes passes: user{N}.dat written and, when the slot held a save, a new
/// user{N}.dat.before-export-* copy with exactly the old content. Anything else raises the alert and ends the expectation.
/// </summary>
internal static class SaveExpect {
    public enum Verdict { Expected, Pending, Unexpected }

    private static string StateFile => Path.Combine(Program.ReportDir(), "save-expect.json");

    /// <param name="changes">SaveIntegrity.Compare lines that concern save files.</param>
    /// <param name="before">The baseline of the default folder (saves/hash result).</param>
    /// <param name="now">The default folder now.</param>
    public static Verdict Judge(int slot, IReadOnlyList<string> changes, JsonNode? before, JsonNode? now) {
        var file = $"user{slot}.dat";
        var copy = new Regex($@"^{Regex.Escape(file)}\.before-export-[\d-]+$");
        var oldSha = Sha(before, file);
        var written = false;
        var copies = new List<string>();
        foreach (var line in changes) {
            var parts = line.Split(' ', 3);
            var (kind, name) = (parts[0], parts.Length > 1 ? parts[1] : "");
            if (name == file && kind == (oldSha == null ? "added" : "changed")) written = true;
            else if (kind == "added" && copy.IsMatch(name) && oldSha != null && Sha(now, name) == oldSha) copies.Add(name);
            else if (kind == "added" && name == file + ".export-tmp") return Verdict.Pending;
            else return Verdict.Unexpected;
        }

        if (written) return oldSha == null || copies.Count == 1 ? Verdict.Expected : Verdict.Unexpected;
        return copies.Count <= 1 ? Verdict.Pending : Verdict.Unexpected;
    }

    private static string? Sha(JsonNode? folder, string name) =>
        (folder?["files"] as JsonArray)?.OfType<JsonObject>()
        .FirstOrDefault(f => string.Equals((string?) f["name"], name, StringComparison.OrdinalIgnoreCase))?["sha256"]?.GetValue<string>();

    private static JsonObject Read() {
        try {
            return JsonNode.Parse(File.ReadAllText(StateFile)) as JsonObject ?? new JsonObject();
        } catch (Exception e) when (e is IOException or System.Text.Json.JsonException) {
            return new JsonObject();
        }
    }

    /// <summary>The slot an export is expected to write on this machine, null = none (or expired).</summary>
    public static int? Slot(string machine) {
        var entry = Read()[machine];
        return entry != null && DateTime.TryParse((string?) entry["until"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var until) && DateTime.UtcNow < until
            ? (int?) entry["slot"]
            : null;
    }

    public static void Set(string machine, int slot, TimeSpan valid, string reason) {
        var state = Read();
        state[machine] = new JsonObject { ["slot"] = slot, ["until"] = DateTime.UtcNow.Add(valid).ToString("o"), ["reason"] = reason };
        Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
        File.WriteAllText(StateFile, state.ToJsonString(Json.Pretty));
    }

    public static void Clear(string machine) {
        var state = Read();
        if (state.Remove(machine)) File.WriteAllText(StateFile, state.ToJsonString(Json.Pretty));
    }

    /// <summary>harness saves expect-export --slot N --reason "..." [--minutes 15] [--allow-occupied].</summary>
    public static async Task<int> Expect(IHarnessBackend backend, int slot, double minutes, bool allowOccupied, string reason, string? instance, TextWriter w) {
        if (slot is < 1 or > 4) throw new CliError("--slot must be 1..4 (the single-player slot the export writes)");
        if (SaveAlert.Active) throw new SaveAlertException(SaveAlert.Message());
        var games = (await backend.Instances()).OfType<JsonObject>().ToList();
        var game = instance == null ? games.FirstOrDefault() : games.FirstOrDefault(g => string.Equals((string?) g["instance"], instance, StringComparison.OrdinalIgnoreCase));
        if (game == null) throw new CliError(instance == null ? "No game instance connected" : $"{instance} is not connected");
        var name = (string) game["instance"]!;
        var machine = SaveWatch.MachineOf(game);
        // First the folder as it is must match the baseline, so that nothing earlier passes as part of the export
        if (!await SaveWatch.Check(a => backend.Call(name, "saves/hash", a, 120000), machine, w, "before expect-export") || SaveAlert.Active) return SaveAlert.ExitCode;
        var baseline = JsonNode.Parse(await File.ReadAllTextAsync(SaveIntegrity.BaselineFile(machine, "default")))?["folders"]?["default"];
        if (Sha(baseline, $"user{slot}.dat") != null && !allowOccupied) {
            throw new CliError($"single-player slot {slot} on {machine} HOLDS A SAVE: an export would overwrite it. Only with --allow-occupied (the user's saves: ask first).");
        }

        Set(machine, slot, TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 60)), reason);
        w.WriteLine($"one export to single-player slot {slot} on {machine} is expected for {Math.Clamp(minutes, 1, 60):0} min");
        return 0;
    }
}
