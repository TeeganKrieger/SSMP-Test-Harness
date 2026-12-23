using System.Text.Json.Nodes;
using HarnessCli.Client;
using HarnessCli.Flows;

namespace HarnessCli;

/// <summary>Selftest of the durable originals journal (Flows/Originals.cs): first writer wins across an aborted run, exact restore with read-back, mismatch keeps the journal.</summary>
internal static class OriginalsSelfTest {
    private static int _failures;
    private static void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); if (!ok) _failures++; }

    private sealed class Game : IHarnessBackend {
        public readonly JsonObject Pd = new() { ["profileID"] = 1, ["DefeatedSwampShaman"] = true, ["blackThreadWorld"] = true };
        public bool IgnoreSets;
        public int ZeroProfileReads; // profileID reads 0 this many times first (slot not known yet)
        public string Description => "fake";
        public Task<JsonArray> Instances() => Task.FromResult(new JsonArray());
        public Task<long> LatestEventSeq() => Task.FromResult(0L);
        public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => Task.FromResult(new JsonObject());
        public Task<JsonObject> SsmpServer(string action, JsonObject? args) => Task.FromResult(new JsonObject());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
            var res = new JsonObject();
            if (command == "playerdata/get") {
                var vals = new JsonObject();
                foreach (var n in args!["names"]!.AsArray()) if (Pd.ContainsKey(n!.ToString())) vals[n.ToString()] = Pd[n.ToString()]!.DeepClone();
                if (ZeroProfileReads > 0 && args["names"]!.AsArray().Any(n => n!.ToString() == "profileID")) { ZeroProfileReads--; vals["profileID"] = 0; }
                res["values"] = vals;
            } else if (command == "playerdata/set" && !IgnoreSets) {
                foreach (var (k, v) in args!["values"]!.AsObject()) Pd[k] = v!.DeepClone();
            }
            return Task.FromResult(new JsonObject { ["ok"] = true, ["result"] = res });
        }
    }

    public static int Run() {
        _failures = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "harness-orig-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        var oldReport = Environment.GetEnvironmentVariable("HARNESS_REPORT_DIR");
        var oldOverride = Environment.GetEnvironmentVariable("HARNESS_OVERRIDE_DIR");
        Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", tmp);
        try {
            var g = new Game();
            var flags = new[] { "DefeatedSwampShaman", "blackThreadWorld", "NotAField" };
            var r1 = Originals.Record(g, "pc-a", flags, [], "run1", _ => { }).GetAwaiter().GetResult();
            Check((int) r1["added"]! == 2 && (bool?) r1["resumed"] != true, "originals: first record stores the 2 existing flags, unknown field skipped");
            g.Pd["DefeatedSwampShaman"] = false; g.Pd["blackThreadWorld"] = false; // the run changes them and is aborted
            var r2 = Originals.Record(g, "pc-a", flags, [], "run2", _ => { }).GetAwaiter().GetResult();
            Check((bool?) r2["resumed"] == true && (int) r2["kept"]! == 2 && ((JsonArray) r2["stale"]!).Count == 2, "originals: second start after an aborted run KEEPS the original (true) and reports the changed values as stale");
            g.IgnoreSets = true;
            var bad = Originals.Restore(g, "pc-a", _ => { }).GetAwaiter().GetResult();
            Check((bool?) bad["ok"] == false && ((JsonArray) bad["mismatches"]!).Count == 2 && File.Exists(Originals.PathFor("pc-a")), "originals: a restore that does not stick FAILS and keeps the journal");
            g.IgnoreSets = false;
            g.Pd["profileID"] = 2;
            var wrong = Originals.Restore(g, "pc-a", _ => { }).GetAwaiter().GetResult();
            Check((bool?) wrong["ok"] == false && (bool) g.Pd["DefeatedSwampShaman"]! == false, "originals: other save slot -> nothing written, failure");
            g.Pd["profileID"] = 1;
            var ok = Originals.Restore(g, "pc-a", _ => { }).GetAwaiter().GetResult();
            Check((bool?) ok["ok"] == true && (bool) g.Pd["DefeatedSwampShaman"]! && (bool) g.Pd["blackThreadWorld"]! && !File.Exists(Originals.PathFor("pc-a")), "originals: restore puts DefeatedSwampShaman/blackThreadWorld back to true, verified, journal removed");
            // respawn point: boss-start journals it, so boss-restore puts it back after a run that moved it
            var respawn = new[] { "respawnScene", "respawnMarkerName", "respawnType", "mapZone" };
            var g3 = new Game();
            g3.Pd["respawnScene"] = "Bay_01"; g3.Pd["respawnMarkerName"] = "RestBench"; g3.Pd["respawnType"] = 1; g3.Pd["mapZone"] = "DOCKS";
            Originals.Record(g3, "pc-c", respawn, [], "boss", _ => { }).GetAwaiter().GetResult();
            g3.Pd["respawnScene"] = "Bay_Treasure_Island"; g3.Pd["respawnMarkerName"] = "Death Respawn Marker"; g3.Pd["respawnType"] = 0; g3.Pd["mapZone"] = "UNDERSEA";
            var back = Originals.Restore(g3, "pc-c", _ => { }).GetAwaiter().GetResult();
            Check((bool?) back["ok"] == true && g3.Pd["respawnScene"]!.ToString() == "Bay_01" && g3.Pd["respawnMarkerName"]!.ToString() == "RestBench" && (int) g3.Pd["respawnType"]! == 1 && g3.Pd["mapZone"]!.ToString() == "DOCKS", "originals: restore puts the respawn point and mapZone back");
            var bossStart = Path.Combine(AppContext.BaseDirectory, "flows", "boss-start.json");
            var records = File.ReadAllLines(bossStart).Where(l => l.Contains("\"action\": \"record\"")).ToList();
            Check(records.Count == 2 && records.All(l => respawn.All(f => l.Contains("\"" + f + "\""))), "originals: boss-start records the respawn point on both instances");
            Check(SSMPTestHarness.Shared.EnumText.TryParse(typeof(DayOfWeek), "friday", out var day) && (DayOfWeek) day! == DayOfWeek.Friday &&
                  SSMPTestHarness.Shared.EnumText.TryParse(typeof(DayOfWeek), "1", out var one) && (DayOfWeek) one! == DayOfWeek.Monday, "enum text: a name (any case) or a member's number");
            Check(!SSMPTestHarness.Shared.EnumText.TryParse(typeof(DayOfWeek), "9", out _) && !SSMPTestHarness.Shared.EnumText.TryParse(typeof(DayOfWeek), "Funday", out _) &&
                  !SSMPTestHarness.Shared.EnumText.TryParse(typeof(DayOfWeek), "Monday,Friday", out _) && !SSMPTestHarness.Shared.EnumText.TryParse(typeof(DayOfWeek), "", out _), "enum text: anything else refused");
            // slot 0 / unknown slot (s25: pair B journals were written with slot 0 and every restore refused)
            var g2 = new Game();
            g2.Pd["profileID"] = 0;
            string? thrown = null;
            try { Originals.Record(g2, "pc-b", flags, [], "x", _ => { }, 600).GetAwaiter().GetResult(); } catch (InvalidOperationException e) { thrown = e.Message; }
            Check(thrown != null && thrown.Contains("unknown") && !File.Exists(Originals.PathFor("pc-b")), "originals: record with an unknown slot (0) FAILS with a clear message and writes no journal");
            g2.Pd["profileID"] = 3; g2.ZeroProfileReads = 2;
            var rs = Originals.Record(g2, "pc-b", flags, [], "x", _ => { }, 5000).GetAwaiter().GetResult();
            Check((int) rs["added"]! == 2 && (int?) ((JsonObject) JsonNode.Parse(File.ReadAllText(Originals.PathFor("pc-b")))!)["profileID"] == 3, "originals: record waits until the real slot (3) is known and stores that, never 0");
            // an old journal with slot 0 is never applied, not even when the game reports 0 as well
            File.WriteAllText(Originals.PathFor("pc-b"), "{\"instance\":\"pc-b\",\"profileID\":0,\"flags\":{\"DefeatedSwampShaman\":{\"value\":false}},\"items\":{}}");
            g2.Pd["DefeatedSwampShaman"] = true;
            var z = Originals.Restore(g2, "pc-b", _ => { }, 600).GetAwaiter().GetResult();
            Check((bool?) z["ok"] == false && (bool) g2.Pd["DefeatedSwampShaman"]! && File.Exists(Originals.PathFor("pc-b")) && z["mismatches"]!.ToJsonString().Contains("no known save slot"), "originals: a journal stored with slot 0 is not applied (nothing written, journal kept)");
            g2.Pd["profileID"] = 0;
            var z2 = Originals.Restore(g2, "pc-b", _ => { }, 600).GetAwaiter().GetResult();
            Check((bool?) z2["ok"] == false && (bool) g2.Pd["DefeatedSwampShaman"]!, "originals: slot 0 journal + slot 0 game: still not applied");
            g2.Pd["profileID"] = 3;
            var rz = Originals.Record(g2, "pc-b", flags, [], "y", _ => { }).GetAwaiter().GetResult();
            Check((bool?) rz["resumed"] != true && Directory.GetFiles(Path.GetDirectoryName(Originals.PathFor("pc-b"))!, "pc-b.json.unknown-slot-*").Length == 1, "originals: record moves a slot-0 journal aside (kept, not applied) and starts a new one");
            g2.Pd["profileID"] = 4;
            var rw = Originals.Record(g2, "pc-b", flags, [], "z", _ => { }).GetAwaiter().GetResult();
            Check((bool?) rw["resumed"] != true && Directory.GetFiles(Path.GetDirectoryName(Originals.PathFor("pc-b"))!, "pc-b.json.slot3-*").Length == 1, "originals: journal of another slot is moved aside, not resumed");
            // recipe regeneration never replaces a hand-written/verified recipe; an auto one is kept as .prev
            var ovr = Path.Combine(tmp, "ovr");
            Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", ovr);
            var rdir = Path.Combine(ovr, "recipes");
            Directory.CreateDirectory(rdir);
            var newRecipe = Engage.BuildRecipe("zzboss", "Z", "walk", []);
            File.WriteAllText(Path.Combine(rdir, "zzboss.json"), "{\"boss\":\"zzboss\",\"steps\":[]}");
            Check(Engage.WriteRecipe("zzboss", newRecipe).Contains("not overwritten"), "recipes: a hand-written recipe is not overwritten by the engage step");
            File.WriteAllText(Path.Combine(rdir, "zzboss.json"), "{\"boss\":\"zzboss\",\"auto\":true,\"verified\":true,\"steps\":[]}");
            Check(Engage.WriteRecipe("zzboss", newRecipe).Contains("verified"), "recipes: a verified auto recipe is not overwritten");
            File.WriteAllText(Path.Combine(rdir, "zzboss.json"), "{\"boss\":\"zzboss\",\"auto\":true,\"steps\":[]}");
            var wr = Engage.WriteRecipe("zzboss", newRecipe);
            Check(wr.Contains("recipe written") && Directory.GetFiles(rdir, "zzboss.json.prev-*").Length == 1, "recipes: an older auto recipe is replaced but kept as .prev");
            // corpse counting per kill
            var before = new List<Corpses.Obj> { new(1, "Corpse Old(Clone)", 5, 5) };
            var after = new List<Corpses.Obj> { new(1, "Corpse Old(Clone)", 5, 5), new(2, "Corpse Mossgrub(Clone)", 10, 3), new(3, "Corpse Far(Clone)", 200, 3) };
            var near = Corpses.NewNear(before, after, 10, 3);
            Check(near.Count == 1 && near[0].Id == 2, "corpses: only the new corpse near the killed entity counts");
            Check(Corpses.Judge(1, 1, "h", "c") is (true, _, false) && Corpses.Judge(1, 0, "h", "c") is (false, _, false) && Corpses.Judge(1, 2, "h", "c") is (false, _, false), "corpses: host 1 -> client must have exactly 1");
            Check(Corpses.Judge(0, 0, "h", "c") is (true, _, true) && Corpses.Judge(0, 1, "h", "c") is (true, _, true), "corpses: host leaves none -> informational, not a result");
            Check(Originals.SameValue(JsonValue.Create(1), JsonValue.Create(1.0)) && !Originals.SameValue(JsonValue.Create(true), JsonValue.Create(false)), "originals: value comparison");
        } catch (Exception e) {
            Check(false, "originals selftest threw " + e);
        } finally {
            Environment.SetEnvironmentVariable("HARNESS_REPORT_DIR", oldReport);
            Environment.SetEnvironmentVariable("HARNESS_OVERRIDE_DIR", oldOverride);
            try { Directory.Delete(tmp, true); } catch (IOException) { }
        }

        return _failures;
    }
}
