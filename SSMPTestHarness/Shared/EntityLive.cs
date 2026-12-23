using System;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Unity-free rules for telling the copies of one SSMP entity apart (selftested), shared by the plugin and the CLI.
/// SSMP keeps TWO objects per synced entity on a player who is not the scene host: the original (role "host", deactivated, stale hp) and the live clone ("X(Clone)", role "client");
/// on the scene host only the original is live. Any lookup by ssmpId or name must take the live copy, never the first one listed.
/// </summary>
public static class EntityLive {
    /// <summary>"X(Clone)(Clone)" / "X (Clone)" -> "X" (trailing clone markers only; the one name comparison for bosses and entities).</summary>
    public static string StripClone(string? name) {
        var n = (name ?? "").Trim();
        while (n.EndsWith("(Clone)", StringComparison.Ordinal)) n = n.Substring(0, n.Length - 7).TrimEnd();
        return n;
    }

    /// <summary>Clone markers anywhere ("A/B(Clone)/C" -> "A/B/C"): for comparing paths of the original and its clone.</summary>
    public static string RemoveCloneMarkers(string? text) => (text ?? "").Replace("(Clone)", "").Trim();

    /// <summary>Same entity name ignoring clone suffixes and case ("Skull King(Clone)" = "Skull King").</summary>
    public static bool SameName(string? a, string? b) => string.Equals(StripClone(a), StripClone(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>The filter names this synced entity: by its object name ("(Clone)" ignored) or its registry type, spaces ignored ("Father Of The Flame" = FatherOfTheFlame).</summary>
    public static bool IsEntityNamed(string? objectName, string? type, string filter) =>
        SameName(objectName, filter) || string.Equals((type ?? "").Replace(" ", ""), StripClone(filter).Replace(" ", ""), StringComparison.OrdinalIgnoreCase);

    /// <summary>The role of the copy that is simulated/shown on a player: "host" (the original) on the scene host, "client" (the clone) everywhere else.</summary>
    public static string LiveRole(bool? isSceneHost) => isSceneHost == true ? "host" : "client";

    /// <summary>Lower is better: active copies first, then the copy of the live role (a dead live copy still beats an inactive original of the other role).</summary>
    public static int Rank(bool active, string? role, string liveRole) => (active ? 0 : 2) + (string.Equals(role, liveRole, StringComparison.Ordinal) ? 0 : 1);
}
