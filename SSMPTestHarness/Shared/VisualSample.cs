using System;
using System.Collections.Generic;

namespace SSMPTestHarness.Shared;

// Sample format of the visual sync check, written by the plugin (visual/read) and read by `harness visual-check`.
// Plain public fields: Newtonsoft (plugin) and System.Text.Json with IncludeFields (CLI) both take the names as they are.

/// <summary>One drawn thing: an enabled, visible renderer (or a playing particle system).</summary>
public sealed class VisualItem {
    /// <summary>Path that is equal on both games (see <see cref="VisualKey"/>); several objects may share one.</summary>
    public string key = "";
    /// <summary>"s" sprite or mesh, "p" playing particle system.</summary>
    public string kind = "s";
    /// <summary>Transform position.</summary>
    public double x, y, z;
    /// <summary>Centre of the renderer bounds (used for "is it inside a view").</summary>
    public double cx, cy;
    /// <summary>Half width and height of the bounds; 0 = not recorded.</summary>
    public double ex, ey;
    public string? sprite;
    public string? clip;
    public int frame = -1;
    /// <summary>Colour alpha.</summary>
    public double a = 1;
    /// <summary>"gameplay" (can be fought, hit by, stood on or used) or "scenery"; null = unknown (old recordings), treated as gameplay.</summary>
    public string? role;
    /// <summary>World scale, negative when flipped.</summary>
    public double sx = 1, sy = 1;
    /// <summary>A sample is taken over several frames: ms after <see cref="VisualSample.t"/> this object was read.</summary>
    public int dt;
}

public sealed class VisualHero {
    public string name = "";
    public double x, y;
}

/// <summary>One moment of one game.</summary>
public sealed class VisualSample {
    public long seq;
    /// <summary>Wall clock, unix milliseconds UTC (the clock of the event times; all games run on one PC).</summary>
    public long t;
    public string scene = "";
    public string gameState = "";
    public bool heroControl = true;
    /// <summary>The game has taken the hero's control for a cutscene or dialogue (not for swimming or a bench), or the hero is dead; false with heroControl false = only the input is off. null = not recorded.</summary>
    public bool? held;
    public bool transition;
    /// <summary>Main camera: position, vertical field of view in degrees (includes the zoom), width / height, zoom factor.</summary>
    public double camX, camY, camZ, fov, aspect, zoom = 1;
    /// <summary>Alpha of the screen fader (0 = clear).</summary>
    public double fade;
    /// <summary>Main thread time this sample took in the game, ms.</summary>
    public double costMs;
    public bool capped;
    /// <summary>Items left out because of the cap.</summary>
    public int dropped;
    public List<VisualHero> heroes = new();
    public List<VisualItem> items = new();
    /// <summary>Room settings by name (lighting, colour, blur, darkness, screen effects); null = not recorded.</summary>
    public Dictionary<string, string>? settings;
    /// <summary>base64 of deflate of raw RGB, rows bottom-up; null without image.</summary>
    public string? img;
    public int imgW, imgH;
}


/// <summary>
/// One line of the activation log: something that was switched on while a recording ran, on or off camera. With an empty key: the log was watching
/// this room from t0 to t1.
/// </summary>
public sealed class VisualEvent {
    public string key = "", scene = "";
    /// <summary>"s" sprite or mesh, "p" particle system.</summary>
    public string kind = "s";
    public string? role;
    /// <summary>Unix ms (the samples' clock) of switching on and off; t1 = 0: still on when the watching ended.</summary>
    public long t0, t1;
    /// <summary>The true start was at most this many ms before t0 (time since the last look). "slow" lines: looks that far apart from t0 to t1.</summary>
    public long late;
    /// <summary>The object pool's spawn this came with (0 = none): its number, time and place.</summary>
    public int spawn;
    public long st;
    public double ox, oy;
    /// <summary>Place at the start, the last place seen while on, and where this game's own hero was then.</summary>
    public double x, y, z, x1, y1, hx, hy;
}

/// <summary>Names that are equal for the same object on the scene host (original) and on a scene client (copy "Name(Clone)" at scene root).</summary>
public static class VisualKey {
    public static string Normalize(string path) {
        var parts = EntityLive.RemoveCloneMarkers(path).Split('/');
        for (var i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();
        return WithoutContainers(string.Join("/", parts));
    }

    /// <summary>
    /// Drops the object pool and everything above it: a pooled object is logged with or without it, depending on whether it was moved out yet.
    /// Also applied to recordings as they are read, for those made before.
    /// </summary>
    public static string WithoutContainers(string key) {
        if (key.StartsWith("entity:", StringComparison.Ordinal)) return key;
        foreach (var container in new[] { "GlobalPool", "DontDestroyOnLoad" }) {
            var at = ("/" + key).LastIndexOf("/" + container + "/", StringComparison.Ordinal);
            if (at >= 0) key = key.Substring(at + container.Length + 1);
        }

        return key;
    }

    /// <summary>An object under a synced entity: the entity id replaces everything above the entity root, so scene path and copy name do not matter.</summary>
    public static string ForEntity(int id, string type, string relativePath) {
        var rel = Normalize(relativePath);
        return "entity:" + id + ":" + type + (rel.Length > 0 ? "/" + rel : "");
    }
}

/// <summary>What the perspective camera sees at a given depth (the game looks along +z).</summary>
public static class VisualView {
    /// <summary>Half width and half height of the view at depth <paramref name="z"/>; false when z is behind the camera.</summary>
    public static bool Half(VisualSample s, double z, out double halfW, out double halfH) {
        var d = z - s.camZ;
        halfH = d * Math.Tan(s.fov * Math.PI / 360.0);
        halfW = halfH * s.aspect;
        return d > 0;
    }

    /// <summary>Is the box (centre, half extents) within the view grown by <paramref name="margin"/> (negative = shrunk)?</summary>
    public static bool Contains(VisualSample s, double cx, double cy, double z, double margin, double extX = 0, double extY = 0) {
        if (!Half(s, z, out var hw, out var hh)) return false;
        return Math.Abs(cx - s.camX) <= hw + margin + extX && Math.Abs(cy - s.camY) <= hh + margin + extY;
    }
}
