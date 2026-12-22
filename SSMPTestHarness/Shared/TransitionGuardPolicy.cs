namespace SSMPTestHarness.Shared;

/// <summary>
/// May the harness start a scene load (or a quit to the menu) now? Not while the hero is dead or respawning: GameManager.PlayerDead preloads the respawn scene, and a
/// second load started then never finishes, so the game hangs for good (sessions 27 and 30). Not on top of another transition either.
/// </summary>
internal static class TransitionGuardPolicy {
    public const float TimeoutSeconds = 30f;

    /// <summary>null when a load may start, else (error code, why). <paramref name="includeTransition"/>=false for the tools that rescue a stuck transition.</summary>
    public static (string Code, string Why)? Blocked(bool heroDead, bool hazardDeath, bool hazardRespawning, bool respawningHero, bool inTransition, bool includeTransition = true) {
        if (heroDead) return ("hero_dead", "the hero is dead (the respawn has not finished)");
        if (hazardDeath || hazardRespawning) return ("hero_dead", "the hero is in a hazard death / hazard respawn");
        if (respawningHero) return ("hero_dead", "the game is respawning the hero");
        if (includeTransition && inTransition) return ("busy", "a scene transition is in progress");
        return null;
    }
}
