using System.Reflection;

namespace SSMPTestHarness.Shared;

/// <summary>Git commit this assembly was built from (MSBuild target in the csproj writes "0.1.0+abc1234[-dirty]" into the informational version). Compiled into the plugin and the CLI.</summary>
public static class BuildInfo {
    public static string Commit {
        get {
            var v = typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var plus = v.IndexOf('+');
            return plus >= 0 && plus + 1 < v.Length ? v.Substring(plus + 1) : "unknown";
        }
    }

    /// <summary>Same commit ignoring a "-dirty" suffix and the suffix of build metadata.</summary>
    public static string Base(string? commit) {
        var c = commit ?? "";
        var i = c.IndexOf("-dirty", System.StringComparison.Ordinal);
        return i >= 0 ? c.Substring(0, i) : c;
    }
}
