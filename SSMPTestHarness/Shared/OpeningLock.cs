namespace SSMPTestHarness.Shared;

/// <summary>
/// The opening of a new game: Tut_01 holds the hero (control relinquished, input not accepted) until Bind is pressed; the same lock returns after a death + respawn
/// there. Nothing may take control away from that lock (Submit presses, regain-control, /unstick): it breaks the intro (user session 2026-12-21). Only Bind.
/// </summary>
internal static class OpeningLock {
    public const string Scene = "Tut_01";

    public static bool Holds(string? scene, bool controlRelinquished, bool acceptingInput, bool atBench = false) =>
        scene == Scene && controlRelinquished && !acceptingInput && !atBench;
}
