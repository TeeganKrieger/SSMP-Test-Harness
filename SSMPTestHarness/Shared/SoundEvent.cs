using System;

namespace SSMPTestHarness.Shared;

/// <summary>
/// One line of a sound recording (plugin sound/record, `harness sound-check`). Kinds: "shot" (PlayOneShot), "play" (a source playing a clip once),
/// "loop", "at" (where this game's ears and hero are, a few times a second),
/// "hit" (entities/damage hits something here), "cue" (music or atmos cue now set), "snap" (audio mixer snapshot).
/// </summary>
public sealed class SoundEvent {
    public string kind = "";
    /// <summary>Unix ms on the game's clock; t1 = end (0: still playing when the recording stopped).</summary>
    public long t, t1;
    /// <summary>Clip name; for "cue"/"snap" the cue or snapshot name. <see cref="table"/>: the random clip table it was picked from, if seen.</summary>
    public string clip = "", table = "", path = "", group = "", scene = "";
    /// <summary>"own" (this game's hero), "remote" (the other player's figure), "ui", or empty. For "cue": "music"/"atmos"; for "snap": the mixer.</summary>
    public string who = "";
    /// <summary>vol: source volume times one-shot scale (no distance). gain: the same after distance, as this game heard it at its loudest.</summary>
    public double vol, gain, pitch = 1;
    /// <summary>The source, and how it fades with distance, so that the other game's ears can be put to it.</summary>
    public double x, y, z, min = 1, max = 500, blend;
    public string rolloff = "log";
    /// <summary>"at" only: the listener and the own hero; state = game state.</summary>
    public double lx, ly, lz, hx, hy;
    public string state = "";

    /// <summary>Loudness after distance (Unity's rolloffs; a custom curve is taken as linear).</summary>
    public static double Gain(double vol, double blend, string rolloff, double min, double max, double distance) {
        double near;
        if (distance <= min) near = 1;
        else if (rolloff == "log") near = min / Math.Max(min, Math.Min(distance, max));
        else near = max > min ? Math.Max(0, 1 - (distance - min) / (max - min)) : 0;
        return vol * (1 - blend + blend * near);
    }
}
