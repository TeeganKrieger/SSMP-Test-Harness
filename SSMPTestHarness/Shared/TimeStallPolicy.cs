namespace SSMPTestHarness.Shared;

/// <summary>
/// A scene transition that never finishes because the game's time is (almost) frozen. GameManager.BeginSceneTransitionRoutine counts its
/// camera-fade timer down with the SCALED Time.deltaTime (cameraFadeTimer = 0.34 s); SceneLoad.WaitForFade stays true until it elapses and the scene is never activated.
/// A leaked TimeManager.TimeControlInstance (FreezeMoment / BattleScene.EndBattle slow motion whose coroutine was stopped, so its finally never released it)
/// holds Time.timeScale at about 3e-7 for ever (session 23: Dock_09 -> Shellwood_18 after a forebrothers run, timeScale 3.125e-7, sceneLoad waitForFade=true).
/// </summary>
public static class TimeStallPolicy {
    /// <summary>Below this the fade timer would need minutes; the game's own SetTimeScale rounds anything under 0.01 to 0 as well.</summary>
    public const float Threshold = 0.01f;

    /// <summary>True when Time.timeScale is stalled in a way nothing legitimate explains: not paused, cheat menu not open, scale below the threshold.</summary>
    public static bool IsStalled(float timeScale, bool paused, bool cheatMenuOpen) => !paused && !cheatMenuOpen && timeScale < Threshold;
}
