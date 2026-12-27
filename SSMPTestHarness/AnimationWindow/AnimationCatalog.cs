// Part of the SSMP fork. Licensed under the GNU LGPL, version 2.1 or later (see LICENSE).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEngine;

namespace SSMPTestHarness.AnimationWindow;

/// <summary>One clip that Hornet or one of the effects on her can show.</summary>
internal class AnimationEntry {
    /// <summary>"library/clip", for an effect "fx:object/clip": what is kept in the files and copied.</summary>
    public string Key = "";

    public string Name = "";

    /// <summary>The hero library, or the path of the effect object below her.</summary>
    public string Source = "";

    /// <summary>The crest whose library it is, empty for her own and for effects.</summary>
    public string Crest = "";

    public tk2dSpriteAnimationClip Clip = null!;

    /// <summary>The effect's animator, null for a clip of the hero.</summary>
    public tk2dSpriteAnimator? Effect;

    public readonly HashSet<string> Groups = [];
}

/// <summary>Everything there is to play, read from the game once it has a hero.</summary>
internal static class AnimationCatalog {
    public static readonly string[] Groups = [
        "all", "favorites", "moves", "attacks", "bind and silk", "fall and rise", "sitting",
        "talking, story", "effects"
    ];

    /// <summary>The words of a name that put it into a group.</summary>
    private static readonly (string Group, string[] Words)[] Words = [
        ("attacks", ["slash", "attack", "stab", "spike", "tool", "throw", "art", "charge", "counter", "parry", "cross",
            "rush", "strike", "bomb", "reap"]),
        ("bind and silk", ["bind", "silk", "harpoon", "needolin", "soar", "thread", "heal"]),
        ("fall and rise", ["fall", "prostrate", "kneel", "land", "wound", "stun", "hurt", "rise", "death",
            "collapse", "lie", "wake", "faint"]),
        ("sitting", ["sit", "bench", "rest", "seat"]),
        ("talking, story", ["talk", "pray", "harp", "needolin", "play", "sing", "look", "memory", "cutscene",
            "listen", "nod", "story", "challenge", "collect", "get", "weak", "quest", "give", "take", "bow"]),
        ("moves", ["run", "walk", "jump", "dash", "sprint", "idle", "turn", "wall", "swim", "float", "umbrella",
            "climb", "mantle", "airdash", "drift", "land", "shuttle", "skid", "slide", "hang"])
    ];

    private static List<AnimationEntry>? _all;
    private static HeroController? _for;

    public static IReadOnlyList<AnimationEntry> All(HeroController? hero) {
        if (hero == null) return _all ?? [];
        if (_all != null && _for == hero) return _all;

        _for = hero;
        var all = new List<AnimationEntry>();
        var seen = new HashSet<string>();
        var own = hero.GetComponent<tk2dSpriteAnimator>();
        Add(all, seen, own.Library, "", null);
        foreach (var group in hero.configs.Concat(hero.specialConfigs)) {
            var config = group?.Config;
            if (config != null) Add(all, seen, config.heroAnimOverrideLib, config.name, null);
        }

        foreach (var effect in hero.GetComponentsInChildren<tk2dSpriteAnimator>(true)) {
            if (effect == own || effect.Library == null) continue;

            var path = effect.name;
            for (var up = effect.transform.parent; up != null && up != hero.transform; up = up.parent) {
                path = $"{up.name}/{path}";
            }

            Add(all, seen, effect.Library, "", (effect, path));
        }

        return _all = all;
    }

    /// <summary>A library that several effects share is listed for the first of them.</summary>
    private static void Add(
        List<AnimationEntry> all, HashSet<string> seen, tk2dSpriteAnimation? library, string crest,
        (tk2dSpriteAnimator Animator, string Path)? effect
    ) {
        if (library == null || library.clips == null) return;

        foreach (var clip in library.clips) {
            if (clip == null || string.IsNullOrEmpty(clip.name) || clip.frames is not { Length: > 0 } ||
                // Her own library on an effect, as on the slashes: it would only draw a second Hornet
                effect != null && seen.Contains($"{library.name}/{clip.name}") ||
                !seen.Add($"{(effect == null ? "" : "fx:")}{library.name}/{clip.name}")) continue;

            var entry = new AnimationEntry {
                Name = clip.name, Clip = clip, Crest = crest, Effect = effect?.Animator,
                Source = effect?.Path ?? library.name,
                Key = effect is { } fx ? $"fx:{fx.Path}/{clip.name}" : $"{library.name}/{clip.name}"
            };
            if (effect != null) entry.Groups.Add("effects");
            if (crest.Length > 0) entry.Groups.Add("crest " + crest);
            var words = Split(clip.name);
            foreach (var (group, known) in Words) {
                if (words.Any(w => known.Any(k => w.StartsWith(k, StringComparison.Ordinal)))) entry.Groups.Add(group);
            }

            all.Add(entry);
        }
    }

    /// <summary>The words of a name, also where only a capital parts them.</summary>
    private static List<string> Split(string name) {
        var text = new StringBuilder();
        foreach (var letter in name) {
            if (char.IsUpper(letter)) text.Append(' ');
            text.Append(char.IsLetterOrDigit(letter) ? char.ToLowerInvariant(letter) : ' ');
        }

        return text.ToString().Split([' '], StringSplitOptions.RemoveEmptyEntries).ToList();
    }
}
