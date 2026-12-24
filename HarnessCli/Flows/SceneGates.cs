using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>
/// The real transition gates of a loaded scene (scene/map include=[transitions]) and the choice of the one to enter by. A gate that the scene does not have must
/// never be used: the game then takes the first one it finds, and a top gate can drop the hero into the room below, where it hangs in ENTERING_LEVEL.
/// </summary>
internal static class SceneGates {
    public sealed record Gate(string Name, double X, double Y, bool Door, bool Inactive) {
        public bool Side => !Door && (Name.StartsWith("left", StringComparison.Ordinal) || Name.StartsWith("right", StringComparison.Ordinal));
        public bool Vertical => !Door && (Name.StartsWith("top", StringComparison.Ordinal) || Name.StartsWith("bot", StringComparison.Ordinal));
    }

    /// <summary>Gates of a scene/map result (x/y = the trigger's centre).</summary>
    public static List<Gate> Parse(JsonNode? map) => (map?["transitions"] as JsonArray ?? []).OfType<JsonObject>().Select(g => new Gate(
        (string?) g["name"] ?? "", (Hx.Num(g["x"]) ?? 0) + (Hx.Num(g["w"]) ?? 0) / 2, (Hx.Num(g["y"]) ?? 0) + (Hx.Num(g["h"]) ?? 0) / 2,
        (bool?) g["door"] == true, (bool?) g["inactive"] == true)).Where(g => g.Name.Length > 0).ToList();

    /// <summary>
    /// The gate to enter by: a side gate (the wanted one first, then those with a floor), else a wanted top/door gate, else doors, bottom, top. Never one that
    /// already failed. With no list of the scene's gates: the wanted one while it has not failed. Null: nothing left to try.
    /// </summary>
    public static string? Choose(IReadOnlyList<Gate> gates, string wanted, IReadOnlySet<string> failed, IReadOnlySet<string>? noFloor = null) {
        if (gates.Count == 0) return failed.Contains(wanted) ? null : wanted;
        // A memory switches its wake door off once it was used (the list then says inactive) and often has no other way in: a load by it still works
        if (wanted.StartsWith("door_wake", StringComparison.Ordinal) && !failed.Contains(wanted) && gates.Any(g => g.Name == wanted)) return wanted;
        // a scene whose gates are all switched off (Blueblood's island: the arrival is a scene script's job) is loaded by the wanted one
        if (gates.All(g => g.Inactive) && !failed.Contains(wanted) && gates.Any(g => g.Name == wanted)) return wanted;
        return gates.Where(g => !g.Inactive && !failed.Contains(g.Name))
            .OrderBy(g => g.Side ? (noFloor?.Contains(g.Name) == true ? 1 : 0) : g.Name == wanted ? 2 : g.Door ? 3 : g.Name.StartsWith("bot", StringComparison.Ordinal) ? 4 : 5)
            .ThenBy(g => g.Name == wanted ? 0 : 1).ThenBy(g => g.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;
    }
}
