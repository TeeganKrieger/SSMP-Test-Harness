namespace HarnessCli.Flows;

/// <summary>
/// The ONE place that decides which census.json a tool reads (entity-type-check, gen-plan, summoner-table, scenes-gen, spawn parity).
/// Order: explicit value (--census / var census; a file, or a directory holding census.json) > HARNESS_CENSUS > the NEWEST (by file time)
/// of `census-latest.txt` (written by every census run: path of the census.json it wrote) and `&lt;report dir&gt;/census*/census.json`.
/// So `census/`, `census2/`, `census-new/` ... need no flag: the most recently written one wins.
/// </summary>
internal static class CensusLocator {
    internal static string PointerFile() => Path.Combine(Program.ReportDir(), "census-latest.txt");

    /// <summary>Path of the census.json to read (it may not exist when nothing was found: callers report that with the returned path).</summary>
    public static string Resolve(string? explicitPath = null) {
        foreach (var given in new[] { explicitPath, Environment.GetEnvironmentVariable("HARNESS_CENSUS") }) {
            if (string.IsNullOrWhiteSpace(given)) continue;
            return Directory.Exists(given) ? Path.Combine(Path.GetFullPath(given), "census.json") : Path.GetFullPath(given);
        }

        var cands = new List<string>();
        var dir = Program.ReportDir();
        if (Directory.Exists(dir)) cands.AddRange(Directory.GetDirectories(dir, "census*").Select(d => Path.Combine(d, "census.json")));
        try {
            if (File.Exists(PointerFile()) && File.ReadAllText(PointerFile()).Trim() is { Length: > 0 } p) cands.Add(p);
        } catch (IOException) {
            // unreadable pointer: ignore
        }

        var best = cands.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        return best ?? Path.Combine(dir, "census", "census.json");
    }

    /// <summary>Called by the census after it writes its result: remembers which file is the latest.</summary>
    public static void Remember(string censusJson) {
        try {
            Hx.WriteAtomic(PointerFile(), Path.GetFullPath(censusJson) + "\n");
        } catch (IOException) {
            // best effort
        }
    }
}
