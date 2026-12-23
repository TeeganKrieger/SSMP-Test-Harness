using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SSMPTestHarness.Shared;

namespace HarnessCli.Flows;

/// <summary>
/// `harness visual-check --client2`: the pair rules run on host/client 1, host/client 2 and client 1/client 2, and every difference is judged by the
/// three: the game that two others disagree with is the one that is off; one that differs between every two is chance.
/// </summary>
internal static class VisualThree {
    internal static readonly string[] Files = ["host", "client", "client2"];
    private static readonly string[] Names = ["host", "client 1", "client 2"];
    private static readonly (int a, int b)[] Pairs = [(0, 1), (0, 2), (1, 2)];

    internal sealed class Vote {
        public required VisualFinding Finding;
        /// <summary>The finding per pair (indexes of <see cref="Pairs"/>).</summary>
        public readonly SortedDictionary<int, VisualFinding> In = new();
        public string Verdict = "", Game = "";
        public bool High;
        /// <summary>Scenery that comes and goes by itself (smoke, sparks): listed low.</summary>
        public bool Ambient;
        /// <summary>The one line for what differs from the start: a quest or another save, as likely as a fault.</summary>
        public bool Room;
        public string Section => Verdict.StartsWith("not confirmed", StringComparison.Ordinal) ? "not confirmed" : Room ? "from the start" : Ambient ? "low" : High ? "look" : "other";
    }

    private static string Class(string kind) => kind switch {
        "missing" or "extra" or "particles-missing" or "particles-extra" or "elsewhere" or "one-sided" or "out-of-step" => "there",
        "unexplained" or "tiles" => "image",
        _ => kind
    };

    private static bool Whole(VisualFinding f) => f.Kind is "one-sided" or "out-of-step" or "aims-own" or "lasts";

    private static IEnumerable<(string key, double x, double y)> Objects(VisualFinding f) => f.Members.Count > 0 ? f.Members : [(f.Key, f.X, f.Y)];

    private static HashSet<string> ObjectNames(VisualFinding f) => Objects(f).Select(o => VisualTiming.Kind(o.key)).Append(VisualTiming.Kind(f.Key)).ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<(long from, long to)> When(VisualFinding f) => f.Spans.Count > 0 ? f.Spans : [(f.FirstMs, f.LastMs)];

    /// <summary>Is it the same difference, seen from another pair? How far apart, or null.</summary>
    private static double? Same(VisualFinding f, VisualFinding g) {
        if (Class(f.Kind) != Class(g.Kind) || f.Scene != g.Scene) return null;
        var together = Whole(f) || Whole(g) || When(f).Any(s => When(g).Any(t => s.from <= t.to + 2000 && t.from <= s.to + 2000));
        if (!together) return null;
        if (Class(f.Kind) == "image") return f.Tiles.Intersect(g.Tiles).Any() || (f.Tiles.Count == 0 && g.Tiles.Count == 0) ? 0 : null;
        if (f.Kind == "setting") return f.Key == g.Key ? 0 : null;
        if (!ObjectNames(f).Overlaps(ObjectNames(g))) return null;
        var d = Objects(f).Min(a => Objects(g).Min(b => Math.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y))));
        return Whole(f) || Whole(g) || d <= 12 ? d : null;
    }

    private sealed class Game {
        public required List<VisualSample> Samples;
        public VisualLog? Log;
    }

    /// <summary>Could this game have shown it: in that room and in play, with the spot in view (or, for the log rules, its log watching), for half the times at least?</summary>
    private static bool CanSee(Game g, VisualFinding f, VisualSample pairSample, VisualConfig cfg) {
        var spans = When(f).ToList();
        var seen = spans.Count(span => {
            if (Whole(f) && g.Log != null) return g.Log.Watching(f.Scene, span.from, span.from);
            return g.Samples.Any(s => s.t >= span.from - 1000 && s.t <= span.to + 1000 && s.scene == f.Scene && s.gameState == "PLAYING" && !s.transition && s.fade <= cfg.FadeMax &&
                                      (Class(f.Kind) == "image" ? VisualCompare.SameView(s, pairSample, cfg)
                                          : f.Kind == "setting" ? Math.Abs(s.camX - pairSample.camX) <= cfg.SettingNear && Math.Abs(s.camY - pairSample.camY) <= cfg.SettingNear
                                          : Objects(f).Any(o => VisualView.Contains(s, o.x, o.y, 0, 0))));
        });
        return seen * 2 >= spans.Count;
    }

    private static void Judge(Vote v, Game[] games, List<VisualSample>[][] samples, VisualConfig cfg) {
        var first = v.In.First();
        var sample = samples[first.Key][0][Math.Max(0, first.Value.PairA)];
        bool Sees(int g) => CanSee(games[g], first.Value, sample, cfg);
        if (v.In.Count == 3) {
            (v.Verdict, v.Game) = ("different in every game", "");
            return;
        }

        if (v.In.Count == 2) {
            var other = Enumerable.Range(0, 3).Single(p => !v.In.ContainsKey(p));
            var (a, b) = Pairs[other];
            // the odd game must be longer than both others, or shorter than both
            if (first.Value.Kind == "lasts" && Longer(first.Key, first.Value, 3 - a - b) != Longer(v.In.Last().Key, v.In.Last().Value, 3 - a - b)) {
                v.Verdict = "not confirmed: longer than one game and shorter than the other";
                return;
            }

            if (Sees(a) && Sees(b)) {
                // the game in both pairs that differ
                var off = 3 - a - b;
                // a picture alone (no object differs) is weak: both pairs must differ together as long as particles must
                v.High = Class(first.Value.Kind) != "image" || Together(first.Value, v.In.Last().Value) >= cfg.ParticleSec * 1000;
                v.Game = Names[off];
                v.Finding = v.In[off == 2 ? 1 : 0];
                v.Verdict = off > 0 ? $"{Names[off]} is off (the other two agree)" : $"{HostOnly(v.Finding)}: sent wrongly or never sent (the clients agree)";
                return;
            }
        } else {
            var (a, b) = Pairs[first.Key];
            if (Sees(3 - a - b)) {
                v.Verdict = $"not confirmed: {Names[3 - a - b]} matches both";
                return;
            }
        }

        v.Verdict = "only two could judge: " + string.Join(", ", v.In.Keys.Select(p => $"{Names[Pairs[p].a]} / {Names[Pairs[p].b]}"));
    }

    private static bool Longer(int pair, VisualFinding f, int game) => (f.SecondLonger ? Pairs[pair].b : Pairs[pair].a) == game;

    private static long Together(VisualFinding f, VisualFinding g) =>
        When(f).Sum(s => When(g).Sum(t => Math.Max(0, Math.Min(s.to, t.to) - Math.Max(s.from, t.from))));

    /// <summary>
    /// Scenery there in one game and not in another, of a kind that switches on and off by itself in at least two games, and not for
    /// most of the time its place was in view: ambient particles.
    /// </summary>
    private static bool Ambient(Vote v, Game[] games) {
        var f = v.Finding;
        if (!f.Scenery || f.Kind is not ("missing" or "extra" or "particles-missing" or "particles-extra")) return false;
        var objects = Objects(f).ToList();
        int flickering = 0, inView = 0;
        foreach (var game in games) {
            var changes = 0;
            bool? was = null;
            var seen = 0;
            foreach (var s in game.Samples) {
                if (s.scene != f.Scene || s.gameState != "PLAYING" || s.transition || !objects.Any(o => VisualView.Contains(s, o.x, o.y, 0, 0))) continue;
                seen++;
                var there = s.items.Any(i => objects.Any(o => i.key == o.key && Math.Abs(i.x - o.x) <= 3 && Math.Abs(i.y - o.y) <= 3));
                if (was != null && was != there) changes++;
                was = there;
            }

            if (changes >= 2) flickering++;
            inView = Math.Max(inView, seen);
        }

        // samples are half a second apart
        return flickering >= 2 && f.Seconds < 0.8 * inView * 0.5;
    }

    /// <summary>
    /// Scenery (no entity) that one and the same game has, or lacks, from the first 15 s for half a minute or more: what a personal quest or a
    /// different save shows. Three or more such lines become one; a single one stays by itself.
    /// </summary>
    private static void FromTheStart(List<Vote> votes, long start) {
        static long Last(VisualFinding f) => f.Spans.Count > 0 ? f.Spans.Max(s => s.to) : f.LastMs;
        var groups = votes.Where(v => v.Section == "look" && v.Finding.Scenery && !v.Finding.Key.StartsWith("entity:", StringComparison.Ordinal) &&
                                      v.Finding.Kind is not ("unexplained" or "tiles") && v.Finding.FirstMs - start <= 15_000 && Last(v.Finding) - v.Finding.FirstMs >= 30_000)
            .GroupBy(v => (v.Finding.Scene, v.Game)).Where(g => g.Count() >= 3).ToList();
        foreach (var g in groups) {
            var members = g.OrderBy(v => v.Finding.FirstMs).ToList();
            var first = members[0];
            var f = first.Finding;
            var one = new VisualFinding {
                Kind = "from-start", Scene = f.Scene, Scenery = true, X = f.X, Y = f.Y, Key = $"{members.Count} scenery things ({g.Key.Game})",
                FirstMs = f.FirstMs, LastMs = members.Max(v => Last(v.Finding)), PairA = f.PairA, PairB = f.PairB, Count = members.Count,
                Members = members.SelectMany(v => Objects(v.Finding)).ToList(),
                Detail = "there in one game only from the start: " + string.Join(", ", members.Select(v => $"{v.Finding.Key} ({v.Finding.Kind})"))
            };
            var vote = new Vote { Finding = one, Room = true, High = first.High, Game = first.Game, Verdict = first.Verdict };
            vote.In[first.In.First(x => ReferenceEquals(x.Value, f)).Key] = one;
            votes.RemoveAll(members.Contains);
            votes.Add(vote);
        }
    }

    private static string HostOnly(VisualFinding f) =>
        f.Kind is "missing" or "particles-missing" || (f.Kind == "one-sided" && f.Detail.Contains("on the host, never")) ? "only the host has it"
        : f.Kind is "extra" or "particles-extra" || f.Kind == "one-sided" ? "only the host lacks it"
        : "only the host differs";

    /// <summary>The pair rules say "host" and "client"; say which games those are.</summary>
    private static string Relabel(string detail, int pair) {
        var (a, b) = Pairs[pair];
        return detail.Replace("client", "\u0002").Replace("host", "\u0001").Replace("\u0001", Names[a]).Replace("\u0002", Names[b]);
    }

    /// <summary>Matches the three pairs' differences: each gets at most one of every other pair, the closest.</summary>
    internal static List<Vote> Match(List<VisualFinding>[] found) {
        var votes = new List<Vote>();
        for (var p = 0; p < found.Length; p++) {
            foreach (var f in found[p].Where(f => f.Explainer == null)) {
                var into = votes.Where(v => !v.In.ContainsKey(p)).Select(v => (v, d: v.In.Values.Select(g => Same(g, f)).Min()))
                    .Where(x => x.d != null).OrderBy(x => x.d).Select(x => x.v).FirstOrDefault();
                if (into == null) votes.Add(into = new Vote { Finding = f });
                into.In[p] = f;
            }
        }

        return votes;
    }

    public static int Analyse(string dir, string outDir, string? baseline, List<VisualAccepted> accepted, VisualConfig cfg, List<string> notes) {
        var found = new List<VisualFinding>[3];
        var results = new VisualResult[3];
        var samples = new List<VisualSample>[3][];
        var games = new Game[3];
        for (var p = 0; p < 3; p++) {
            var (a, b) = Pairs[p];
            // a baseline without a third game serves the pairs it has
            var rest = baseline != null && File.Exists(Path.Combine(baseline, Files[a] + ".jsonl")) && File.Exists(Path.Combine(baseline, Files[b] + ".jsonl")) ? baseline : null;
            var (res, x, y) = VisualCheck.Pipeline(dir, Files[a], Files[b], rest, accepted, cfg);
            results[p] = res;
            samples[p] = [x, y];
            foreach (var f in res.Findings.Concat(res.Ignored)) f.Detail = Relabel(f.Detail, p);
            found[p] = res.Findings;
        }

        for (var g = 0; g < 3; g++) {
            var list = g == 0 ? samples[0][0] : samples[g - 1][1];
            var log = cfg.Log ? VisualCheck.ReadShiftedEvents(dir, Files[g]) : null;
            games[g] = new Game { Samples = list, Log = log != null && list.Count > 0 ? new VisualLog(log, list) : null };
        }

        var votes = Match(found);
        foreach (var v in votes) {
            Judge(v, games, samples, cfg);
            v.Ambient = Ambient(v, games);
        }
        FromTheStart(votes, games[0].Samples.Count > 0 ? games[0].Samples[0].t : 0);
        var chance = votes.Where(v => v.Verdict == "different in every game").ToList();
        string[] sections = ["look", "from the start", "other", "low", "not confirmed"];
        var listed = votes.Except(chance).OrderBy(v => Array.IndexOf(sections, v.Section)).ThenBy(v => v.Finding.Scenery).ThenByDescending(v => v.Finding.Weight).ThenBy(v => v.Finding.FirstMs).ToList();

        Directory.CreateDirectory(outDir);
        var pictures = Path.Combine(outDir, "pairs");
        if (Directory.Exists(pictures)) foreach (var f in Directory.GetFiles(pictures, "*.png")) File.Delete(f);
        var t0 = games[0].Samples.Count > 0 ? games[0].Samples[0].t : 0;
        // the three samples of a finding's moment: the pair's own two and the third game's nearest
        VisualSample[]? Moment(Vote v) {
            var pair = v.In.First(x => ReferenceEquals(x.Value, v.Finding)).Key;
            var f = v.Finding;
            if (f.PairA < 0) return null;
            var (a, b) = Pairs[pair];
            var res = new VisualSample[3];
            res[a] = samples[pair][0][f.PairA];
            res[b] = samples[pair][1][f.PairB];
            var third = games[3 - a - b].Samples;
            if (third.Count == 0) return null;
            res[3 - a - b] = third.MinBy(s => Math.Abs(s.t - res[a].t))!;
            return res;
        }

        var json = new JsonArray();
        for (var i = 0; i < listed.Count; i++) {
            var (v, f) = (listed[i], listed[i].Finding);
            var boxes = new JsonObject();
            if (Moment(v) is { } m) {
                var images = m.Select(VisualCompare.Rgb).ToArray();
                if (images.Any(x => x != null)) {
                    Directory.CreateDirectory(pictures);
                    f.Picture = $"pairs/{i + 1:000}-{f.Kind}.png";
                    VisualCheck.WritePng(Path.Combine(outDir, f.Picture), images, Names);
                }

                for (var g = 0; g < 3; g++) {
                    // where the finding is in this game's picture; an absent object's place is taken from a game that has it
                    var other = Enumerable.Range(0, 3).Where(o => o != g).Select(o => m[o]).MaxBy(s => s.items.Count(it => Objects(f).Any(o => o.key == it.key)))!;
                    if (VisualCompare.Box(f, m[g], other) is var (box, present))
                        boxes[Files[g]] = new JsonObject { ["rect"] = new JsonArray(box.Select(n => (JsonNode) n).ToArray()), ["drawn"] = present };
                }
            }

            json.Add(new JsonObject {
                ["verdict"] = v.Verdict, ["off"] = v.Game.Length > 0 ? v.Game : null, ["priority"] = v.Section is "look" or "from the start" ? "high" : v.Section == "other" ? "normal" : "low",
                ["section"] = v.Section, ["kind"] = f.Kind,
                ["level"] = f.Scenery ? "scenery" : "gameplay", ["object"] = f.Key, ["scene"] = f.Scene, ["seconds"] = Math.Round(f.Seconds, 1),
                ["atSec"] = Math.Round((f.FirstMs - t0) / 1000.0, 1), ["times"] = f.Times, ["box"] = boxes, ["detail"] = f.Detail, ["picture"] = f.Picture
            });
        }

        var every = chance.GroupBy(v => (v.Finding.Scene, cls: Class(v.Finding.Kind), name: VisualTiming.Kind(v.Finding.Key)))
            .Select(g => (g.Key.Scene, what: g.Key.cls == "there" ? "there / place / time" : g.Key.cls, g.Key.name, n: g.Count(), detail: g.First().Finding.Detail))
            .OrderBy(x => x.Scene, StringComparer.Ordinal).ThenBy(x => x.name, StringComparer.Ordinal).ToList();
        var warnings = notes.ToList();
        for (var p = 0; p < 3; p++)
            warnings.AddRange(VisualCheck.Warnings(results[p], cfg).Select(w => p == 0 ? w : $"{Names[Pairs[p].a]} / {Names[Pairs[p].b]}: {w}"));
        var ignored = results.SelectMany(r => r.Ignored).Where(f => f.Explainer == null).DistinctBy(f => (f.Kind, f.Key, f.Scene)).ToList();
        var doc = new JsonObject {
            ["needsLook"] = listed.Count(v => v.Section == "look"), ["games"] = 3, ["incomplete"] = warnings.Count > 0 ? string.Join(" ", warnings) : null, ["activationLog"] = results.All(r => r.Logged),
            ["findings"] = json,
            ["everyGame"] = new JsonArray(every.Select(x => (JsonNode) new JsonObject { ["scene"] = x.Scene, ["object"] = x.name, ["what"] = x.what, ["findings"] = x.n }).ToArray()),
            ["ignored"] = new JsonArray(ignored.Select(f => (JsonNode) new JsonObject { ["kind"] = f.Kind, ["object"] = f.Key, ["scene"] = f.Scene, ["ignored"] = f.Ignored }).ToArray()),
            ["samples"] = new JsonArray(games.Select(g => (JsonNode) g.Samples.Count).ToArray()),
            ["compared"] = new JsonArray(results.Select(r => (JsonNode) r.Compared).ToArray())
        };
        File.WriteAllText(Path.Combine(outDir, "summary.json"), doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        var look = listed.Count(v => v.Section == "look");
        var groups = listed.Count(v => v.Section == "from the start");
        var fromStart = groups > 0 ? $" (and {groups} group of things that differ from the start: quest or save)" : "";
        var md = new StringBuilder($"# Visual sync check, three games\n\n**Findings that need a look: {look}**{fromStart}\n\n");
        foreach (var w in warnings) md.Append($"**{w}**\n\n");
        md.Append($"Recording: {dir}\n\nSamples: {string.Join(", ", games.Select((g, i) => $"{Names[i]} {g.Samples.Count}"))}; pairs compared: {string.Join(", ", results.Select((r, p) => $"{Names[Pairs[p].a]} / {Names[Pairs[p].b]} {r.Compared}"))}.\n");
        md.Append("Pictures: host, client 1, client 2.\n");
        void Table(string title, IReadOnlyList<Vote> rows) {
            md.Append($"\n## {title} ({rows.Count})\n\n");
            if (rows.Count == 0) {
                md.Append("none\n");
                return;
            }

            md.Append("| verdict | kind | level | scene | object | times | seconds | first | detail | picture |\n|---|---|---|---|---|---|---|---|---|---|\n");
            foreach (var v in rows) {
                var f = v.Finding;
                md.Append($"| {v.Verdict} | {f.Kind} | {(f.Scenery ? "scenery" : "gameplay")} | {f.Scene} | {Hx.Md(f.Key)} | {f.Times} | {Hx.F(f.Seconds)} | +{Hx.F((f.FirstMs - t0) / 1000.0)} s | {Hx.Md(f.Detail)} | {Hx.Md(f.Picture)} |\n");
            }
        }

        var shown = listed.Where(v => v.Section is "look" or "other").ToList();
        Table("Differences", shown);
        var room = listed.Where(v => v.Section == "from the start").ToList();
        if (room.Count > 0) Table("There from the start in one game only: a personal quest or another save? Check once", room);
        var low = listed.Where(v => v.Section == "low").ToList();
        if (low.Count > 0) Table("Low: ambient scenery particles", low);
        md.Append($"\n## Different in every game: chance, not counted ({every.Count})\n\n");
        foreach (var x in every) md.Append($"- {x.Scene} {x.name} ({x.what}{(x.n > 1 ? $", {x.n} findings" : "")})\n");
        if (every.Count == 0) md.Append("none\n");
        md.Append($"\n## Ignored ({ignored.Count})\n\n");
        foreach (var f in ignored) md.Append($"- {f.Kind} {f.Scene} {f.Key}: {f.Ignored}\n");
        if (ignored.Count == 0) md.Append("none\n");
        md.Append($"\nNot confirmed (the third game matches both, or the pairs differ at different times), not findings: {listed.Count(v => v.Section == "not confirmed")}. Listed in summary.json.\n");
        File.WriteAllText(Path.Combine(outDir, "summary.md"), md.ToString());

        var counts = $"{look} to look at{fromStart}; {shown.Count - look} other, {low.Count} low, {listed.Count(v => v.Section == "not confirmed")} not confirmed, {every.Count} chance (different in every game, not counted)";
        Console.WriteLine($"visual-check: {(warnings.Count > 0 ? "NOT A FULL CHECK (see the last line): " : "")}{counts}. Report: {Path.Combine(outDir, "summary.md")}");
        foreach (var v in room.Concat(shown).Take(30)) Console.WriteLine($"  [{v.Verdict}] {v.Finding.Kind} {v.Finding.Scene} {v.Finding.Key}: {v.Finding.Detail}");
        if (warnings.Count > 0) Console.WriteLine($"visual-check: {string.Join(" ", warnings)} [{counts}]");
        return 0;
    }
}
