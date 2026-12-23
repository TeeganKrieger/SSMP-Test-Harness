using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;
using SSMPTestHarness.Shared;

namespace HarnessCli;

/// <summary>`harness sound-check`: synthetic recordings with planted faults.</summary>
internal static class SoundSelfTest {
    private static int _failures;
    private const long T0 = 1_000_000;

    private static void Check(bool ok, string what) {
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
        if (!ok) _failures++;
    }

    private static long At(double sec) => T0 + (long) (sec * 1000);

    private static SoundEvent Shot(string clip, double sec, double x = 10, double vol = 0.8, string who = "", string table = "") => new() {
        kind = "shot", clip = clip, table = table, t = At(sec), t1 = At(sec + 0.6), x = x, y = 5, vol = vol, gain = vol, max = 40, min = 5, blend = 1, rolloff = "linear", who = who
    };

    private static SoundEvent Loop(string clip, double from, double to, double vol = 0.8) {
        var e = Shot(clip, from, vol: vol);
        e.kind = "loop";
        e.t1 = to < 0 ? 0 : At(to);
        return e;
    }

    private static SoundEvent Cue(double sec, string value, string who = "music") => new() { kind = "cue", who = who, clip = value, t = At(sec) };

    /// <summary>A game listening for 30 s with the ears at x = <paramref name="ears"/>, plus what it played.</summary>
    private static List<SoundEvent> Game(IEnumerable<SoundEvent> sounds, double ears = 10, double secs = 30, Func<double, string>? scene = null) =>
        Enumerable.Range(0, (int) (secs * 4) + 1).Select(k => new SoundEvent {
            kind = "at", t = At(k / 4.0), scene = scene?.Invoke(k / 4.0) ?? "Arena", state = "PLAYING", vol = 1, lx = ears, ly = 5, hx = ears - 6, hy = 5
        }).Concat(sounds).ToList();

    private static SoundResult Run(IEnumerable<SoundEvent> host, IEnumerable<SoundEvent> client) => SoundCompare.Run(Game(host), Game(client), new SoundConfig());

    public static int Run() {
        _failures = 0;
        static SoundEvent[] Fight(double late = 0) => new[] {
            Shot("boss_roar", 3 + late), Shot("boss_slash_1", 6 + late), Shot("boss_slash_2", 9 + late), Shot("boss_slash_3", 12 + late), Shot("boss_land", 15 + late),
            Loop("boss_hum", 2 + late, 20 + late), Cue(0, "BossTheme")
        };
        var r = Run(Fight(), Fight(0.3));
        Check(r is { ExitCode: 0, Verdict: "ok" } && r.Judged >= 6, "sound: the same fight, the client 0.3 s later: ok: " + r.Verdict);
        r = Run(Fight(), Fight().Where(e => e.clip != "boss_roar"));
        Check(r.ExitCode == 1 && r.Differs is [var one] && one.Contains("missing on the client: boss_roar"), "sound: a missing one-shot: " + r.Verdict);
        r = Run(Fight().Where(e => e.clip != "boss_roar"), Fight());
        Check(r.Differs is [var extra] && extra.Contains("extra on the client: boss_roar"), "sound: an extra one-shot: " + r.Verdict);
        r = Run(Fight(), Fight().Where(e => e.clip != "boss_slash_2").Append(Shot("boss_slash_3", 9)));
        Check(r.ExitCode == 0, "sound: another variant of the same family is the same sound: " + r.Verdict);
        r = Run(new[] { Shot("grunt_a_low", 3, table: "BossGrunts"), Shot("x", 8) }, new[] { Shot("yell", 3, table: "BossGrunts"), Shot("x", 8) });
        Check(r.ExitCode == 0, "sound: two picks from one random table are one family: " + r.Verdict);
        r = Run(Fight(), Fight().Where(e => e.t != At(9)));
        Check(r.ExitCode == 0 && r.Notes.Count == 1, "sound: one of three missing is a note, not a verdict: " + r.Verdict);

        r = SoundCompare.Run(Game(Fight().Append(Shot("drip", 4, x: 12))), Game(Fight(), ears: 80), new SoundConfig());
        Check(r.ExitCode != 1 && r.OutOfEarshot > 0, "sound: what the other's ears are too far from is not missing: " + r.Verdict);
        r = Run(Fight().Append(Shot("hero_jump", 4, who: "own")).Append(Shot("menu_tick", 5, who: "ui")).Append(Shot("nail_hit", 7, x: 4)), Fight());
        Check(r is { ExitCode: 0, Personal: 2, AtPlayer: 1 }, "sound: own hero, UI and at-the-hero sounds are left out: " + r.Verdict);

        var still = Fight().Where(e => e.clip != "boss_hum").ToArray();
        r = Run(still.Append(Loop("boss_hum", 2, 10)), still.Append(Loop("boss_hum", 2, -1)));
        Check(r.Differs is [var stuck] && stuck.Contains("never stops on the client: boss_hum"), "sound: a stuck loop: " + r.Verdict);
        r = Run(still.Append(Loop("boss_hum", 2, 20)), still);
        Check(r.Differs is [var gone] && gone.Contains("loop missing on the client: boss_hum"), "sound: a missing loop: " + r.Verdict);
        r = Run(still.Append(Loop("boss_hum", 2, 20)), still.Append(Loop("boss_hum", 2.4, 19.6)));
        Check(r.ExitCode == 0, "sound: a loop a little shorter at both ends is the same: " + r.Verdict);
        r = Run(Fight(), Fight().Where(e => e.kind != "cue").Append(Cue(0, "BossTheme")).Append(Cue(10, "Cradle")));
        Check(r.Differs is [var music] && music.Contains("music different: host 'BossTheme', client 'Cradle'"), "sound: wrong music: " + r.Verdict);

        static SoundEvent[] Two(double vol) => [Shot("boss_roar", 3, vol: vol), Shot("boss_roar", 12, vol: vol)];
        r = Run(Two(0.8), Two(0.2));
        Check(r.Differs is [var quiet] && quiet.Contains("much quieter on the client: boss_roar"), "sound: far too quiet: " + r.Verdict);
        Check(Run(Two(0.8), Two(0.6)).ExitCode == 0, "sound: a little quieter is nothing");

        r = SoundCompare.Run(Game(Fight()), Game([], scene: _ => "Town"), new SoundConfig());
        Check(r is { ExitCode: 2 } && r.Verdict.StartsWith("cannot judge", StringComparison.Ordinal), "sound: not in the same room: cannot judge: " + r.Verdict);
        r = SoundCompare.Run(Game(Fight()), Game(Fight().Where(e => e.t < At(5) || e.t > At(14)), scene: s => s is > 5 and < 14 ? "Town" : "Arena"), new SoundConfig());
        Check(r.ExitCode == 0, "sound: what was played while the other was elsewhere is not judged: " + r.Verdict);
        Check(Run([], []).ExitCode == 2, "sound: silence on both is not ok, it says nothing");

        // random voice lines: each game picks its own, from the same object at the same instant
        static SoundEvent From(string path, SoundEvent e) {
            e.path = path;
            return e;
        }
        static SoundEvent Voice(string clip, double sec) => From("Boss Scene/Boss", Shot(clip, sec));
        var lines = new[] { Voice("Lace_giggle_02", 3), Voice("Lace_short_laugh_03", 6), Voice("Lace_attack_word_long_01", 9) };
        r = Run(lines, [Voice("Lace_talk_haughty_03", 3.1), From("Boss", Shot("Lace_wail", 6)), Voice("Lace_attack_word_long_02b", 9)]);
        Check(r.ExitCode == 0 && r.Notes.Count == 2, "sound: other lines of one source at the same instant are one sound: " + r.Verdict);
        r = Run(lines, [Voice("Lace_talk_haughty_03", 20), Voice("Lace_short_laugh_04", 6), Voice("Lace_attack_word_long_02b", 9)]);
        Check(r.Differs.Count == 2, "sound: another time is another sound: " + r.Verdict);
        r = Run([From("Audio Player Actor", Shot("Lace_wound_03", 3)), Shot("x", 8)], [From("Audio Player Actor", Shot("Lace_defeat_02", 3)), Shot("x", 8)]);
        Check(r.Differs.Count == 2, "sound: a pooled player is no source: " + r.Verdict);

        // harness hits are made on one game only, and so are their sounds
        static SoundEvent[] Hit(params double[] at) => at.SelectMany(s => new[] {
            new SoundEvent { kind = "hit", t = At(s) }, From("Audio Player Actor(Clone)", Shot("enemy_damage_old", s + 0.02))
        }).ToArray();
        r = Run(Fight(), Fight().Concat(Hit(4, 7, 10)));
        Check(r.ExitCode == 0 && r.Notes.Any(n => n.Contains("enemy_damage_old: 3 on the client only") && n.Contains("harness hit")), "sound: a harness hit's own sound is no difference: " + r.Verdict);
        r = Run(Fight(), Fight().Concat(Hit(4)).Append(From("Audio Player Actor", Shot("gate_slam", 13))));
        Check(r.Differs is [var gate] && gate.Contains("gate_slam"), "sound: a sound long after the hit is still judged: " + r.Verdict);

        Recorded();
        return _failures;
    }

    /// <summary>Two games that answer sound/record and sound/read.</summary>
    private sealed class Fake(Dictionary<string, List<SoundEvent>> games) : IHarnessBackend {
        public string Description => "fake";
        public readonly List<string> Calls = new();

        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            Calls.Add($"{instance} {command} {(string?) args?["action"]}");
            JsonObject result;
            if (command == "sound/read") {
                var since = (int) Hx.Long(args!["since"])!;
                var next = games[instance].Skip(since).Take(40).ToList();
                result = new JsonObject {
                    ["events"] = new JsonArray(next.Select(e => JsonSerializer.SerializeToNode(e, new JsonSerializerOptions { IncludeFields = true })).ToArray()),
                    ["next"] = since + next.Count, ["more"] = since + next.Count < games[instance].Count
                };
            } else result = new JsonObject { ["now"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };

            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = result });
        }

        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void Recorded() {
        var dir = Path.Combine(Path.GetTempPath(), "harness-sound-" + Guid.NewGuid().ToString("N")[..8]);
        var console = Console.Out;
        try {
            var fake = new Fake(new() {
                ["h"] = Game([Shot("boss_roar", 3), Cue(0, "BossTheme")]), ["c"] = Game([Cue(0, "BossTheme")])
            });
            var recorder = SoundRecorder.Start(fake, "h", "c", dir).GetAwaiter().GetResult();
            var r = recorder.Finish("test boss").GetAwaiter().GetResult();
            recorder.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Check(r.ExitCode == 1 && File.ReadAllText(Path.Combine(dir, "verdict.md")).Contains("| test boss | differs: missing on the client: boss_roar") &&
                  File.Exists(Path.Combine(dir, "host.jsonl.gz")) && fake.Calls.Count(c => c.EndsWith("stop", StringComparison.Ordinal)) == 2,
                "sound: recorded from two games, judged, evidence kept, both stopped: " + r.Verdict);
            Console.SetOut(TextWriter.Null);
            var rc = SoundCheck.Command(new Args(["--replay", dir])).GetAwaiter().GetResult();
            Console.SetOut(console);
            Check(rc == 1, "sound: --replay judges the evidence again, exit 1");
        } finally {
            Console.SetOut(console);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
