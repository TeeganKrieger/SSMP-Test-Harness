namespace SSMPTestHarness.Shared;

/// <summary>Decisions about the main menu's cached slot previews versus the files on disk (pure).</summary>
internal static class SlotStatePolicy {
    /// <summary>
    /// True when the button shows a save but the active folder holds no file of the slot (so the preview is cached/stale and must be rescanned).
    /// <paramref name="fileCount"/> = -1 means unknown: the cache is then believed.
    /// </summary>
    public static bool CacheIsStale(bool buttonEmpty, int fileCount) => !buttonEmpty && fileCount == 0;
}
