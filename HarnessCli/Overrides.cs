namespace HarnessCli;

/// <summary>
/// Hot-editable override directory. Flows, plans, data/*.json, scene lists and recipes are looked up in
/// <c>$HARNESS_OVERRIDE_DIR</c> (default <c>$XDG_DATA_HOME/ssmp-harness</c>, i.e. ~/.local/share/ssmp-harness) BEFORE the shipped copies
/// (next to the binary / in the repo), and re-read on every run, so a driver can add or change a flow, recipe or data file
/// mid-session with no rebuild or redeploy. Layout: flows/ plans/ data/ scenes/ recipes/.
/// </summary>
public static class Overrides {
    /// <summary>Root of the override tree.</summary>
    public static string Root() {
        var env = Environment.GetEnvironmentVariable("HARNESS_OVERRIDE_DIR");
        if (!string.IsNullOrEmpty(env)) return Path.GetFullPath(env);
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(data)) data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(data, "ssmp-harness");
    }

    /// <summary>Override directory of a kind (flows, plans, data, scenes, recipes). scenes honours HARNESS_SCENES_DIR (older setting).</summary>
    public static string Dir(string kind) {
        if (kind == "scenes" && Environment.GetEnvironmentVariable("HARNESS_SCENES_DIR") is { Length: > 0 } s) return Path.GetFullPath(s);
        return Path.Combine(Root(), kind);
    }

    /// <summary>First existing file: the override dir, then each shipped dir in order. Null when none has it.</summary>
    public static string? Find(string kind, string fileName, IEnumerable<string?> shippedDirs) {
        foreach (var dir in new[] { Dir(kind) }.Concat(shippedDirs)) {
            if (string.IsNullOrEmpty(dir)) continue;
            var p = Path.Combine(dir, fileName);
            if (File.Exists(p)) return Path.GetFullPath(p);
        }

        return null;
    }

    /// <summary>All files of a kind by file name, override winning over shipped (so a driver can shadow a shipped file).</summary>
    public static Dictionary<string, string> Merge(string kind, IEnumerable<string?> shippedDirs, string pattern = "*.json") {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in shippedDirs.Concat(new[] { Dir(kind) })) { // later wins
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            foreach (var f in Directory.GetFiles(dir, pattern)) result[Path.GetFileName(f)] = Path.GetFullPath(f);
        }

        return result;
    }

    public static bool IsOverride(string path, string kind) {
        var dir = Path.GetFullPath(Dir(kind)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(dir, StringComparison.Ordinal);
    }
}
