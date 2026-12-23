using System.Collections.Generic;

namespace SSMPTestHarness.Shared;

// Format of one room snapshot, written by the plugin (room/state) and read by `harness room-diff`.
// Transport and file: gzip of JSON lines, one RoomObject per line (parents before children), the last line is the RoomSnapshot without its objects.
// Plain public fields: Newtonsoft (plugin) and System.Text.Json with IncludeFields (CLI) both take the names as they are.

/// <summary>One GameObject, active or not.</summary>
public sealed class RoomObject {
    /// <summary>Unity instance id: the same object in two snapshots of ONE game.</summary>
    public int id;
    /// <summary>Line index of the parent object, -1 for a scene root.</summary>
    public int p = -1;
    public string n = "";
    /// <summary>activeSelf / activeInHierarchy.</summary>
    public bool self = true, hier = true;
    /// <summary>World position.</summary>
    public double x, y, z;
    /// <summary>Local position.</summary>
    public double lx, ly, lz;
    /// <summary>Local and world scale.</summary>
    public double sx = 1, sy = 1, wx = 1, wy = 1;
    /// <summary>SSMP entity id when this object is the root of a synced entity (the original or the copy), else -1.</summary>
    public int e = -1;
    public string? type, role;
    /// <summary>A pooled object in use in DontDestroyOnLoad (or below one): matched with the other game's by name and place, wherever that one lives.</summary>
    public bool? pool;
    /// <summary>Component state, key -> value: renderer.*, fade.alpha, collider*, camlock*, fsm:NAME.*, anim.*, particles, audio*.</summary>
    public Dictionary<string, string>? c;
}

public sealed class RoomSnapshot {
    /// <summary>Wall clock at the start, unix milliseconds UTC.</summary>
    public long t;
    public string scene = "";
    /// <summary>All loaded scenes that were read.</summary>
    public List<string> scenes = new();
    public string gameState = "";
    public bool? sceneHost;
    public double heroX, heroY;
    /// <summary>Room settings that are not scene objects (darkness, light, colour, blur, music, hero vignette).</summary>
    public Dictionary<string, string> settings = new();
    /// <summary>Frames the walk was spread over, its main thread time in all and in the longest frame.</summary>
    public int frames;
    public double ms, maxSliceMs;
    public bool capped;
    public int errors;
    public List<RoomObject> objects = new();
}
