namespace SSMPTestHarness.Shared;

/// <summary>
/// Pure geometry about gate (transition) triggers. A hero standing in a side gate's trigger while facing outwards leaves the room at once (TransitionPoint.OnTriggerStay2D).
/// A teleport to a host who has just come through that gate puts the companion exactly there, so spots and arrivals near a gate are treated as dangerous.
/// </summary>
internal static class GateZone {
    /// <summary>The point is inside the rectangle grown by <paramref name="margin"/> on every side.</summary>
    public static bool Near(float x, float y, float minX, float minY, float maxX, float maxY, float margin) =>
        x >= minX - margin && x <= maxX + margin && y >= minY - margin && y <= maxY + margin;

    /// <summary>-1 / +1 = the horizontal direction that leaves the zone of the nearest gate (away from its centre); 0 = not near any gate.</summary>
    public static int EscapeDir(float x, float y, (float minX, float minY, float maxX, float maxY)[] gates, int count, float margin) {
        var best = 0;
        var bestD = float.MaxValue;
        for (var k = 0; k < count; k++) {
            var g = gates[k];
            if (!Near(x, y, g.minX, g.minY, g.maxX, g.maxY, margin)) continue;
            var cx = (g.minX + g.maxX) * 0.5f;
            var d = x - cx < 0 ? cx - x : x - cx;
            if (d < bestD) { bestD = d; best = x >= cx ? 1 : -1; }
        }

        return best;
    }
}
