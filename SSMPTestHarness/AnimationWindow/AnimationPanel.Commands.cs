// Part of the SSMP fork. Licensed under the GNU LGPL, version 2.1 or later (see LICENSE).

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SSMPTestHarness.AnimationWindow;

/// <summary>The window's doings by command, and sequences read from text.</summary>
internal partial class AnimationPanel {
    private const string Usage = "play <name> | stop | sequence play|stop|copy|clear | sequence add <line>";

    public void Command(string[] arguments, Action<string> reply) {
        var rest = string.Join(" ", arguments.Skip(1));
        EnsureStore();
        _all = AnimationCatalog.All(HeroController.SilentInstance);
        switch (arguments[0]) {
            case "play" when rest.Length > 0:
                if (Resolve(rest) is { } entry) {
                    Pick(entry);
                    reply(Player.Said.Length > 0 ? Player.Said : $"Playing {entry.Name} ({entry.Source}).");
                } else {
                    reply($"No clip \"{rest}\". Nearest: {Nearest(rest)}");
                }

                break;
            case "stop":
                Player.Release("stopped");
                break;
            case "sequence":
                SequenceCommand(arguments, reply);
                break;
            default:
                reply(Usage);
                break;
        }
    }

    private void SequenceCommand(string[] arguments, Action<string> reply) {
        var line = string.Join(" ", arguments.Skip(2));
        switch (arguments.Length > 1 ? arguments[1] : "") {
            case "play":
                Player.PlaySequence(_sequence.ToList(), Find);
                reply(Player.Said.Length > 0 ? Player.Said : $"Sequence of {_sequence.Count} steps.");
                break;
            case "stop":
                Player.Release("stopped");
                break;
            case "copy":
                GUIUtility.systemCopyBuffer = SequenceText();
                reply($"Copied {_sequence.Count} steps.");
                break;
            case "clear":
                Player.Release("changed");
                _sequence.Clear();
                Store();
                reply("Sequence cleared.");
                break;
            case "add" when line.Length > 0:
                if (Read(line) is { } step) {
                    Player.Release("changed");
                    _sequence.Add(step);
                    Store();
                    reply($"Step {_sequence.Count}: {step}");
                } else {
                    var name = line.Split('|').Select(p => p.Trim()).Where(p => p.Length > 0 && p != "clip")
                                   .DefaultIfEmpty(line).First();
                    reply($"Not a step: \"{line}\". Nearest: {Nearest(name)}");
                }

                break;
            default:
                reply(Usage);
                break;
        }
    }

    private string SequenceText() => string.Join("\n", _sequence.Select(s => s.ToString()));

    /// <summary>Take what can be read, and name the rest.</summary>
    private void Paste(string text) {
        var read = new List<SequenceStep>();
        var unknown = new List<string>();
        foreach (var line in text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)) {
            if (line.Trim().Length == 0) continue;

            if (Read(line) is { } step) read.Add(step);
            else unknown.Add(line.Trim());
        }

        var said = unknown.Count == 0 ? "" : $"Not read: {string.Join("; ", unknown.Take(3))}" +
                                             (unknown.Count > 3 ? $" and {unknown.Count - 3} more" : "");
        if (read.Count == 0) {
            Player.Said = said.Length > 0 ? said : "Nothing of a sequence on the clipboard.";
            return;
        }

        Player.Release("changed");
        Player.Said = said;
        _sequence = read;
        Store();
    }

    /// <summary>
    /// A line as copied, or short of it: a special step without its time, a clip by key or name alone.
    /// </summary>
    private SequenceStep? Read(string line) {
        var parts = line.Split('|').Select(p => p.Trim()).ToList();
        var word = parts[0].ToLowerInvariant().Replace(' ', '-');
        for (var kind = SequenceKind.Wait; kind <= SequenceKind.ThreadsFly; kind++) {
            var special = SequenceStep.Special(kind);
            if (special.ToString().Split('|')[0].Trim() != word) continue;

            return parts.Count < 2 ? special : SequenceStep.Parse($"{word} | {parts[1]}");
        }

        if (word == "clip") parts.RemoveAt(0);
        if (parts.Count == 0 || Resolve(parts[0]) is not { } entry) return null;

        var last = entry.Clip.frames.Length - 1;
        var whole = new SequenceStep { Key = entry.Key, To = last };
        if (parts.Count == 1) return whole;

        // Whatever is left out is as for the whole clip
        var frames = parts[1].Contains('-') ? parts[1] : $"0-{last}";
        var speed = parts.Count > 2 ? parts[2] : "1";
        var hold = parts.Count > 3 ? parts[3] : "0";
        return SequenceStep.Parse($"clip | {entry.Key} | {frames} | {speed} | {hold}");
    }

    /// <summary>By key or by name; of several of a name her own comes first.</summary>
    private AnimationEntry? Resolve(string text) =>
        Find(text) ??
        _all.FirstOrDefault(e => e.Name == text) ??
        _all.FirstOrDefault(e => e.Name.Equals(text, StringComparison.OrdinalIgnoreCase));

    private string Nearest(string text) {
        var words = text.Split([' '], StringSplitOptions.RemoveEmptyEntries);
        var near = _all.Select(e => e.Name).Distinct()
                       .OrderByDescending(n => words.Count(w => n.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0))
                       .ThenBy(n => Distance(n.ToLowerInvariant(), text.ToLowerInvariant()))
                       .Take(5).ToList();
        return near.Count == 0 ? "no clips are loaded." : string.Join(", ", near);
    }

    /// <summary>How many letters must change to make one of the other.</summary>
    private static int Distance(string a, string b) {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++) {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++) {
                var above = row[j];
                row[j] = Mathf.Min(Mathf.Min(above, row[j - 1]) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1));
                corner = above;
            }
        }

        return row[b.Length];
    }
}
