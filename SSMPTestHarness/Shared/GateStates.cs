using System;

namespace SSMPTestHarness.Shared;

/// <summary>Open or closed from a gate FSM's state name ('BG Control': Opened, Close 1, Close 2, Open, Quick Close, Double Close, Quick Open, Finish Open, Destroy).</summary>
internal static class GateStates {
    public static bool? Closed(string? state) {
        if (string.IsNullOrEmpty(state)) return null;
        if (state!.IndexOf("open", StringComparison.OrdinalIgnoreCase) >= 0 || state.IndexOf("destroy", StringComparison.OrdinalIgnoreCase) >= 0) return false;
        if (state.IndexOf("close", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return null;
    }
}
