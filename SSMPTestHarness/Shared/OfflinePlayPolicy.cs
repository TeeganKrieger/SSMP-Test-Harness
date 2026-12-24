namespace SSMPTestHarness.Shared;

/// <summary>
/// When a game may stay in gameplay without a connection, where SSMP would send it to the main menu: only asked for, only in a hidden test slot (5..8) of
/// the stably active multiplayer save folder. Never the single-player folder, never a slot the user can see.
/// </summary>
public static class OfflinePlayPolicy {
    public static bool Stays(bool asked, string? gameState, int slot, bool multiplayerFolder, bool connected) =>
        asked && !connected && multiplayerFolder && gameState is "PLAYING" or "PAUSED" or "CUTSCENE" && SaveSnapshotPolicy.IsHiddenSlot(slot);
}
