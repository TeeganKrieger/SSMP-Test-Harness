// Part of the SSMP fork. Licensed under the GNU LGPL, version 2.1 or later (see LICENSE).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using UnityEngine;

namespace SSMPTestHarness.AnimationWindow;

internal enum SequenceKind { Clip, Wait, BlackOut, BlackIn, CocoonBreaks, ShadowGlows, ThreadsFly }

/// <summary>One step of a sequence of the animation window.</summary>
internal class SequenceStep {
    private static readonly string[] Words = [
        "clip", "wait", "black-out", "black-in", "cocoon-breaks", "shadow-glows", "threads-fly"
    ];

    public SequenceKind Kind;
    public string Key = "";
    public int From, To;
    public float Speed = 1f;

    /// <summary>For a clip how long its last frame is held after it, else how long the step takes.</summary>
    public float Seconds;

    public string Label => Kind switch {
        SequenceKind.Clip => Key.Substring(Key.LastIndexOf('/') + 1),
        SequenceKind.Wait => "Wait",
        SequenceKind.BlackOut => "Black fade out",
        SequenceKind.BlackIn => "Black fade in",
        SequenceKind.CocoonBreaks => "Cocoon breaks",
        SequenceKind.ShadowGlows => "Shadow glows",
        _ => "Threads fly to her"
    };

    public static SequenceStep Special(SequenceKind kind) => new() {
        Kind = kind,
        Seconds = kind switch {
            SequenceKind.BlackOut => 0.25f, SequenceKind.BlackIn => 0.6f, SequenceKind.CocoonBreaks => 0.3f,
            SequenceKind.ShadowGlows => 0.75f, SequenceKind.ThreadsFly => 1.3f, _ => 0.5f
        }
    };

    /// <summary>One line: the word, and for a clip its key, frames, speed and hold.</summary>
    public override string ToString() => Kind == SequenceKind.Clip
        ? string.Join(" | ", "clip", Key, $"{From}-{To}", Number(Speed), Number(Seconds))
        : $"{Words[(int) Kind]} | {Number(Seconds)}";

    public static SequenceStep? Parse(string line) {
        var parts = line.Split('|').Select(p => p.Trim()).ToArray();
        var kind = Array.IndexOf(Words, parts[0]);
        if (kind == 0 && parts.Length >= 5) {
            var frames = parts[2].Split('-');
            return frames.Length == 2 && int.TryParse(frames[0], out var from) && int.TryParse(frames[1], out var to) &&
                   Read(parts[3], out var speed) && Read(parts[4], out var hold)
                ? new SequenceStep { Key = parts[1], From = from, To = to, Speed = speed, Seconds = hold }
                : null;
        }

        return kind > 0 && parts.Length >= 2 && Read(parts[1], out var seconds)
            ? new SequenceStep { Kind = (SequenceKind) kind, Seconds = seconds }
            : null;
    }

    private static string Number(float value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool Read(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}

/// <summary>What the animation window keeps over a restart: the starred clips and the sequence.</summary>
internal class AnimationStore {
    private const string FileName = "animation_window.json";

    public List<string> Favorites = [];
    public List<string> Sequence = [];

    private static string FilePath => Path.Combine(ModBridge.ConfigFolder, FileName);

    public static AnimationStore Load() {
        try {
            if (File.Exists(FilePath) &&
                JsonConvert.DeserializeObject<AnimationStore>(File.ReadAllText(FilePath)) is { } read) {
                read.Favorites ??= [];
                read.Sequence ??= [];
                return read;
            }
        } catch (Exception e) {
            Debug.LogWarning($"Could not read the file of the animation window: {e.Message}");
        }

        return new AnimationStore { _unread = File.Exists(FilePath) };
    }

    private bool _unread;

    public void Save() {
        if (_unread) return;

        try {
            Directory.CreateDirectory(ModBridge.ConfigFolder);
            File.WriteAllText(FilePath, JsonConvert.SerializeObject(this, Formatting.Indented));
        } catch (Exception e) {
            Debug.LogWarning($"Could not write the file of the animation window: {e.Message}");
        }
    }
}
