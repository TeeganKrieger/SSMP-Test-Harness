namespace SSMPTestHarness.Shared;

/// <summary>
/// Notices a screen fader left at black while the game plays (seen on the companion after a tutorial respawn that was interrupted: the respawn marker's own script, which fades in and brings
/// the HUD back, never ran). Pure: <see cref="Update"/> says when to fade in. Needs <see cref="HoldSeconds"/> of continuous black while the hero is controllable and nothing transitions;
/// at most <see cref="MaxFixes"/> fixes per <see cref="WindowSeconds"/>.
/// </summary>
internal sealed class ScreenBlackWatch {
    public const float HoldSeconds = 4f, WindowSeconds = 60f;
    public const int MaxFixes = 3;
    private float _blackSince = -1f, _windowStart = -1000f;
    private int _fixes;
    public int Fixes { get; private set; }
    public bool Black => _blackSince >= 0;

    public bool Update(float now, bool faderBlack, bool shouldBeVisible) {
        if (!faderBlack || !shouldBeVisible) { _blackSince = -1f; return false; }
        if (_blackSince < 0) _blackSince = now;
        if (now - _blackSince < HoldSeconds) return false;
        if (now - _windowStart > WindowSeconds) { _windowStart = now; _fixes = 0; }
        if (_fixes >= MaxFixes) return false;
        _fixes++;
        Fixes++;
        _blackSince = now; // give the fade time before the next look
        return true;
    }
}
