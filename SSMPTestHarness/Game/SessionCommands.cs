using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using SSMPTestHarness.Ssmp;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// Frame-time sampler (called from the plugin's Update): a ring of the last 5 s of unscaled frame times, plus the
/// newest SSMP "net_stats" [SSMP-TEST] event seen in the log (the SSMP fork may emit it periodically).
/// </summary>
internal static class Perf {
    private const int Capacity = 2048;
    private static readonly float[] Times = new float[Capacity];
    private static readonly float[] Stamps = new float[Capacity];
    private static int _next;
    private static int _count;
    private static JObject? _netStats;
    private static DateTime _netStatsAt;
    private static JObject? _serverStats;
    private static DateTime _serverStatsAt;

    public static void Attach(EventLog events) {
        events.EventAdded += e => {
            if (e.Value<string>("kind") != "ssmp-test" || e.Value<string>("name") is not ("net_stats" or "netstats")) return;
            // A hosting game logs both the client variant (role host/client) and the server variant (role server).
            if (e["data"] is not JObject data) return;
            if (data.Value<string>("role") == "server") {
                _serverStats = data;
                _serverStatsAt = DateTime.UtcNow;
            } else {
                _netStats = data;
                _netStatsAt = DateTime.UtcNow;
            }
        };
    }

    public static void Sample() {
        Times[_next] = Time.unscaledDeltaTime;
        Stamps[_next] = Time.realtimeSinceStartup;
        _next = (_next + 1) % Capacity;
        if (_count < Capacity) _count++;
    }

    public static JObject Snapshot(float window = 5f) {
        var now = Time.realtimeSinceStartup;
        var list = new System.Collections.Generic.List<float>();
        for (var i = 0; i < _count; i++) {
            var idx = (_next - 1 - i + Capacity) % Capacity;
            if (now - Stamps[idx] > window) break;
            list.Add(Times[idx]);
        }

        var o = new JObject { ["windowSeconds"] = window, ["frames"] = list.Count };
        if (list.Count > 0) {
            var total = list.Sum();
            var sorted = list.OrderBy(x => x).ToList();
            o["fpsAvg"] = Math.Round(total > 0 ? list.Count / total : 0, 1);
            o["fpsMin"] = Math.Round(sorted[^1] > 0 ? 1f / sorted[^1] : 0, 1);
            o["frameMsP95"] = Math.Round(sorted[Math.Min(sorted.Count - 1, (int) (sorted.Count * 0.95))] * 1000f, 1);
            o["frameMsMax"] = Math.Round(sorted[^1] * 1000f, 1);
        }

        o["gc"] = new JObject { ["gen0"] = GC.CollectionCount(0), ["gen1"] = GC.CollectionCount(1), ["gen2"] = GC.CollectionCount(2) };
        o["memory"] = new JObject {
            ["managedMB"] = Math.Round(GC.GetTotalMemory(false) / 1048576.0, 1),
            ["unityAllocatedMB"] = Try(() => Math.Round(UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0, 1)),
            ["unityReservedMB"] = Try(() => Math.Round(UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576.0, 1))
        };
        o["timeScale"] = Time.timeScale;
        o["fpsCap"] = FpsCap.Cap;
        o["vSyncCount"] = QualitySettings.vSyncCount;
        o["targetFrameRate"] = Application.targetFrameRate;
        if (_netStats != null) {
            o["net"] = _netStats.DeepClone();
            o["netAgeSeconds"] = Math.Round((DateTime.UtcNow - _netStatsAt).TotalSeconds, 1);
        } else {
            o["net"] = null;
            o["netNote"] = "no [SSMP-TEST] net_stats event seen yet (SSMP logs one every 5 s while connected; /netstats forces one)";
        }

        if (_serverStats != null) {
            o["netServer"] = _serverStats.DeepClone();
            o["netServerAgeSeconds"] = Math.Round((DateTime.UtcNow - _serverStatsAt).TotalSeconds, 1);
        }

        return o;
    }

    private static double? Try(Func<double> f) {
        try {
            return f();
        } catch {
            return null;
        }
    }
}

/// <summary>perf and saves/hash.</summary>
internal sealed class SessionCommands {
    private readonly HarnessPlugin _plugin;

    public SessionCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("perf",
            "Performance: fpsAvg / fpsMin / frameMsP95 / frameMsMax over the last windowSeconds (default 5), GC counts, " +
            "memory, and SSMP network stats from the newest [SSMP-TEST] net_stats events: net = this client (role host|client: " +
            "rtt, pktIn/Out, bytesIn/Out, entityIn/Out, entities, isSceneHost, players, scenePlayers), netServer = the in-game " +
            "server's per-player view (hosting instance only). " +
            "Args: window=5.",
            req => Perf.Snapshot(Mathf.Clamp(req.Float("window") ?? 5f, 0.5f, 30f)));
        d.RegisterSync("perf/fps-cap",
            "Get/set the harness frame-rate cap (runtime only, not saved; the game's vsync/target fps are restored when set to 0). " +
            "Args: value=<fps> (0 = off/uncapped; omit to read). Re-applied on scene load and every 2 s if the game changes it. " +
            "Returns fpsCap, applied, vSyncCount, targetFrameRate, original values.",
            req => {
                var v = req.Int("value") ?? req.Int("fps") ?? req.Int("cap");
                if (v == null) return FpsCap.Status();
                if (v < 0 || v > 1000) throw new HarnessException("bad_args", "perf/fps-cap value must be 0 (off) or 1..1000");
                return FpsCap.Set(v.Value, "command");
            });
        d.RegisterSync("saves/backups",
            "List the backups of the default (single-player) saves (kept outside the save folder), newest first. " +
            "There is no restore command: copy files back by hand.",
            _ => Backups());
        d.Register("saves/swap-test",
            "Proof that a save stays in the folder it was started in: in game with the multiplayer folder active, starts a real " +
            "save with a restore point, points the game to an EMPTY SCRATCH folder outside all saves while the save is in " +
            "flight, and reports where each file went. Never uses the default folder. Args: seconds=4.",
            SwapTest);
        d.Register("saves/hash",
            "Save files of a folder with size, mtime (UTC) and SHA-256, hashed off the main thread. Args: folder=default|" +
            "multiplayer (default: the game's unswapped save folder without SSMP's 'ssmp' subfolder; multiplayer: SSMP's " +
            "folder), or path=DIR.",
            Hash);
    }

    /// <summary>saves/backups: what SaveBackup made. Read only; restoring is done by hand.</summary>
    private static JObject Backups() {
        var list = new JArray();
        foreach (var dir in SaveBackup.List(SaveGuard.BackupRoot)) {
            var files = new JArray();
            foreach (var (sha, size, name) in SaveBackup.Entries(dir)) {
                files.Add(new JObject { ["name"] = name, ["size"] = size, ["sha256"] = sha });
            }

            list.Add(new JObject { ["path"] = dir, ["verified"] = SaveBackup.Verify(dir), ["files"] = files });
        }

        return new JObject { ["root"] = SaveGuard.BackupRoot, ["backups"] = list };
    }

    /// <summary>Default (single-player) and multiplayer save folders, even while SSMP has swapped them.</summary>
    internal static (string? defaultDir, string? multiplayerDir) Folders(SsmpBridge ssmp) {
        string? mp = null;
        try {
            if (ssmp.Present) mp = (string?) ssmp.SaveInfo()["multiplayerSaveDir"];
        } catch (HarnessException) {
            // SSMP not ready
        }

        string? def = mp != null ? Path.GetDirectoryName(mp) : null;
        if (def == null) {
            try {
                def = (Platform.Current as DesktopPlatform)?.saveDirPath;
            } catch {
                // ignore
            }
        }

        return (def, mp);
    }

    private IEnumerator SwapTest(CommandRequest req) {
        SaveGuard.Require(_plugin.Ssmp, req);
        var gm = global::GameManager.SilentInstance;
        if (Platform.Current is not DesktopPlatform platform || gm == null || gm.GameState != GlobalEnums.GameState.PLAYING) {
            throw new HarnessException("bad_state", "saves/swap-test needs a loaded game on the desktop platform");
        }

        var dir = platform.saveDirPath;
        var handler = platform.desktopSaveRestoreHandler;
        var scratch = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ssmp-harness",
            "swap-test", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(scratch);
        var before = HashDir(dir, null);
        bool? done = null;
        try {
            gm.SaveGame(gm.profileID, ok => done = ok, true, AutoSaveName.NONE);
            // Same frame: nothing can have been written yet, the save is serialized on another thread first
            platform.saveDirPath = scratch;
            platform.desktopSaveRestoreHandler = new DesktopSaveRestoreHandler(scratch);
            var end = Time.realtimeSinceStartup + Mathf.Clamp(req.Float("seconds") ?? 4f, 1f, 20f);
            while (Time.realtimeSinceStartup < end) yield return null;
        } finally {
            platform.saveDirPath = dir;
            platform.desktopSaveRestoreHandler = handler;
        }

        var strays = HashDir(scratch, null);
        var old = ((JArray) before["files"]!).ToDictionary(f => (string) f["name"]!, f => (string?) f["mtime"]);
        var written = new JArray(((JArray) HashDir(dir, null)["files"]!)
            .Where(f => !old.TryGetValue((string) f["name"]!, out var m) || m != (string?) f["mtime"]).Select(f => f["name"]!));
        var slot = $"user{gm.profileID}.dat";
        req.Result = new JObject {
            ["passed"] = ((JArray) strays["files"]!).Count == 0 && written.Any(n => (string?) n == slot),
            ["slot"] = gm.profileID, ["saveCallback"] = done, ["originDir"] = dir, ["scratchDir"] = scratch,
            ["writtenToOrigin"] = written, ["writtenToScratch"] = strays["files"]
        };
    }

    private IEnumerator Hash(CommandRequest req) {
        var (def, mp) = Folders(_plugin.Ssmp);
        var folder = (req.Str("folder") ?? "default").ToLowerInvariant();
        var dir = req.Str("path") ?? folder switch {
            "default" => def,
            "multiplayer" => mp,
            _ => throw new HarnessException("bad_args", "folder must be default or multiplayer (or give path)")
        };
        if (dir == null) throw new HarnessException("not_found", $"Save folder '{folder}' unknown (SSMP absent or platform not desktop)");
        var exclude = folder == "default" && mp != null ? Path.GetFullPath(mp) : null;
        JObject? result = null;
        string? error = null;
        var worker = new Thread(() => {
            try {
                result = HashDir(dir, exclude);
            } catch (Exception e) {
                error = e.Message;
            }
        }) { IsBackground = true, Name = "harness-save-hash" };
        worker.Start();
        while (worker.IsAlive) {
            if (req.Cancelled) yield break;
            yield return null;
        }

        if (error != null) throw new HarnessException("io_error", error);
        result!["folder"] = folder;
        result["defaultDir"] = def;
        result["multiplayerDir"] = mp;
        req.Result = result;
    }

    /// <summary>All files below dir (recursively; the excluded subfolder skipped), relative paths with '/'.</summary>
    internal static JObject HashDir(string dir, string? excludeDir) {
        var files = new JArray();
        if (!Directory.Exists(dir)) return new JObject { ["dir"] = dir, ["exists"] = false, ["files"] = files };
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories).OrderBy(x => x, StringComparer.Ordinal)) {
            var full = Path.GetFullPath(f);
            if (excludeDir != null && full.StartsWith(excludeDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var info = new FileInfo(full);
            string sha;
            try {
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var h = SHA256.Create();
                sha = BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            } catch (Exception e) {
                sha = "unreadable: " + e.Message;
            }

            files.Add(new JObject {
                ["name"] = full.Substring(Path.GetFullPath(dir).TrimEnd('\\', '/').Length + 1).Replace('\\', '/'),
                ["size"] = info.Length, ["mtime"] = info.LastWriteTimeUtc.ToString("o"), ["sha256"] = sha
            });
        }

        return new JObject { ["dir"] = dir, ["exists"] = true, ["count"] = files.Count, ["files"] = files };
    }
}
