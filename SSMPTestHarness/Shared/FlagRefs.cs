using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace SSMPTestHarness.Shared;

/// <summary>Unity-free rules of scene/flag-refs and `harness flag-map` (selftested).</summary>
public static class FlagRefs {
    public const string Read = "read", Write = "write", Ref = "ref";

    private static readonly Regex WriteName = new(@"(Set(?!tings)|Increment|Decrement|Add(?!ressable|itive)|Subtract|Toggle)", RegexOptions.Compiled);
    private static readonly Regex ReadName = new(@"(Get|Test|Check|Compare|Condition|Wait|Has|Is[A-Z]|If[A-Z]|AllTrue|TrueAndFalse|Switch)", RegexOptions.Compiled);

    /// <summary>Read or write, judged by the name of the action, component or called method ("ref" = the name says neither).</summary>
    public static string ModeOf(string name) {
        // "DeactivateIfPlayerdataTrue" must not count its "Activate" or "Data" parts: the If/Test words decide first.
        if (name.IndexOf("IfPlayerdata", StringComparison.OrdinalIgnoreCase) >= 0) return Read;
        if (WriteName.IsMatch(name)) return Write;
        return ReadName.IsMatch(name) ? Read : Ref;
    }

    private static readonly Regex Additive = new(@"^(?<parent>.+?)(_boss(_.*)?|_caravan|_festival|_pre)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The room an additive scene is loaded on top of (Bone_East_08_boss_golem -> Bone_East_08); null for an ordinary room.</summary>
    public static string? AdditiveParent(string scene) {
        var m = Additive.Match(scene);
        return m.Success ? m.Groups["parent"].Value : null;
    }

    /// <summary>--scenes: "all", or a comma list of names and prefixes ("Bay_*").</summary>
    public static bool Selected(string scene, string spec) =>
        spec == "all" || spec.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).Any(s =>
            s.EndsWith("*", StringComparison.Ordinal)
                ? scene.StartsWith(s.Substring(0, s.Length - 1), StringComparison.OrdinalIgnoreCase)
                : scene.Equals(s, StringComparison.OrdinalIgnoreCase));
}
