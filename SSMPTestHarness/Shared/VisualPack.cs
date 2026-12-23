using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace SSMPTestHarness.Shared;

/// <summary>
/// A sample as one short string: binary, the picture's raw bytes behind it, deflated, base64. Written off the game's main thread into reused
/// buffers, so that a recording makes little garbage (the game collects only now and then, and then for long).
/// </summary>
public static class VisualPack {
    private const int Version = 1;

    public static void Write(BinaryWriter w, VisualSample s, byte[]? rgb) {
        w.Write(Version);
        w.Write(s.seq); w.Write(s.t); Text(w, s.scene); Text(w, s.gameState);
        w.Write(s.heroControl);
        w.Write((byte) (s.held == null ? 2 : s.held.Value ? 1 : 0));
        w.Write(s.transition);
        w.Write(s.camX); w.Write(s.camY); w.Write(s.camZ); w.Write(s.fov); w.Write(s.aspect); w.Write(s.zoom); w.Write(s.fade); w.Write(s.costMs);
        w.Write(s.capped); w.Write(s.dropped);
        w.Write(s.heroes.Count);
        foreach (var h in s.heroes) { Text(w, h.name); w.Write(h.x); w.Write(h.y); }
        w.Write(s.items.Count);
        foreach (var i in s.items) {
            Text(w, i.key); Text(w, i.kind);
            w.Write(i.x); w.Write(i.y); w.Write(i.z); w.Write(i.cx); w.Write(i.cy); w.Write(i.ex); w.Write(i.ey);
            Text(w, i.sprite); Text(w, i.clip);
            w.Write(i.frame); w.Write(i.a); Text(w, i.role); w.Write(i.sx); w.Write(i.sy); w.Write(i.dt);
        }

        w.Write(s.settings?.Count ?? -1);
        if (s.settings != null)
            foreach (var p in s.settings) { Text(w, p.Key); Text(w, p.Value); }
        w.Write(rgb?.Length ?? -1);
        if (rgb != null) w.Write(rgb);
        w.Write(s.imgW); w.Write(s.imgH);
    }

    private static void Text(BinaryWriter w, string? text) {
        w.Write(text != null);
        if (text != null) w.Write(text);
    }

    private static string? Text(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    /// <summary>The picture's bytes as they go into <see cref="VisualSample.img"/>.</summary>
    public static string Image(byte[] rgb) {
        using var m = new MemoryStream();
        using (var z = new DeflateStream(m, CompressionLevel.Fastest, true)) z.Write(rgb, 0, rgb.Length);
        return Convert.ToBase64String(m.GetBuffer(), 0, (int) m.Length);
    }

    public static VisualSample Read(string packed) {
        using var z = new DeflateStream(new MemoryStream(Convert.FromBase64String(packed)), CompressionMode.Decompress);
        using var r = new BinaryReader(z);
        if (r.ReadInt32() != Version) throw new InvalidDataException("sample packed by another version of the plugin");
        var s = new VisualSample { seq = r.ReadInt64(), t = r.ReadInt64(), scene = Text(r)!, gameState = Text(r)!, heroControl = r.ReadBoolean() };
        var held = r.ReadByte();
        s.held = held == 2 ? null : held == 1;
        s.transition = r.ReadBoolean();
        s.camX = r.ReadDouble(); s.camY = r.ReadDouble(); s.camZ = r.ReadDouble(); s.fov = r.ReadDouble(); s.aspect = r.ReadDouble();
        s.zoom = r.ReadDouble(); s.fade = r.ReadDouble(); s.costMs = r.ReadDouble();
        s.capped = r.ReadBoolean(); s.dropped = r.ReadInt32();
        for (var n = r.ReadInt32(); n > 0; n--) s.heroes.Add(new VisualHero { name = Text(r)!, x = r.ReadDouble(), y = r.ReadDouble() });
        for (var n = r.ReadInt32(); n > 0; n--)
            s.items.Add(new VisualItem {
                key = Text(r)!, kind = Text(r)!, x = r.ReadDouble(), y = r.ReadDouble(), z = r.ReadDouble(), cx = r.ReadDouble(), cy = r.ReadDouble(),
                ex = r.ReadDouble(), ey = r.ReadDouble(), sprite = Text(r), clip = Text(r), frame = r.ReadInt32(), a = r.ReadDouble(), role = Text(r),
                sx = r.ReadDouble(), sy = r.ReadDouble(), dt = r.ReadInt32()
            });
        var settings = r.ReadInt32();
        if (settings >= 0) {
            s.settings = new Dictionary<string, string>();
            for (var n = 0; n < settings; n++) s.settings[Text(r)!] = Text(r)!;
        }

        var bytes = r.ReadInt32();
        if (bytes >= 0) s.img = Image(r.ReadBytes(bytes));
        s.imgW = r.ReadInt32();
        s.imgH = r.ReadInt32();
        return s;
    }
}
