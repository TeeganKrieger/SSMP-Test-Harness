using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace SSMPTestHarness.Core;

/// <summary>
/// On startup: collect what the previous session(s) left behind, so crashes on the gaming PC become visible on the
/// server. Looks for
///   - Unity crash folders "Crash_*" under %TEMP%/Team Cherry/Hollow Knight Silksong/Crashes (also the
///     %LOCALAPPDATA%/Temp and TMP variants) newer than the last report (state file in BepInEx/config);
///     error.log is included (crash.dmp is not uploaded, only listed);
///   - Unity player logs in the LocalLow folder (Player-prev.log = previous session; Player.log is this session or,
///     with two instances, possibly the other running one);
///   - BepInEx LogOutput*.log files other than the one this process writes (a second instance writes
///     LogOutput.log.1 etc. when the first one is locked; the previous session's file is overwritten at startup).
/// For every log: path, modified time, size, lines with errors/exceptions among the last 300, and the last 60 lines.
/// The result is one event of kind "crash_report" (the daemon stores it under reports/crashes; `harness crashes`).
/// Two instances share these paths: each file carries its timestamp, and crash folders are reported once per PC via
/// the shared state file (best effort).
/// </summary>
internal static class CrashCollector {
    private const int TailLines = 60;
    private const int ScanLines = 300;
    private const int MaxErrorLines = 80;
    private static readonly Regex ErrorLine = new(@"exception|error|fatal|crash|nullreference|stack ?trace|\bat \S+\(", RegexOptions.IgnoreCase);

    /// <summary>Path of the BepInEx log file this process writes (DiskLogListener), if found.</summary>
    public static string? OwnBepInExLog() {
        try {
            foreach (var l in BepInEx.Logging.Logger.Listeners) {
                if (l is BepInEx.Logging.DiskLogListener d && d.LogWriter is StreamWriter sw && sw.BaseStream is FileStream fs) return fs.Name;
            }
        } catch {
            // ignore
        }

        return null;
    }

    /// <summary>Collects on a worker thread (file IO) and adds the "crash_report" event when there is something.</summary>
    public static void CollectAsync(EventLog events, string configDir) {
        var own = OwnBepInExLog();
        DateTime start;
        try {
            start = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();
        } catch {
            start = DateTime.UtcNow.AddSeconds(-Time.realtimeSinceStartup);
        }

        var persistent = Application.persistentDataPath; // main thread only
        new System.Threading.Thread(() => {
            try {
                var report = Collect(configDir, own, start, persistent);
                if (report == null) return;
                events.Add(new JObject {
                    ["kind"] = "crash_report", ["name"] = report["crashes"] is JArray { Count: > 0 } ? "crash_found" : "previous_logs",
                    ["data"] = report
                });
            } catch (Exception e) {
                events.Add(new JObject { ["kind"] = "crash_report", ["name"] = "collector_failed", ["data"] = new JObject { ["error"] = e.ToString() } });
            }
        }) { IsBackground = true, Name = "harness-crash-collector" }.Start();
    }

    public static JObject? Collect(string configDir, string? ownLogPath, DateTime processStart, string persistentDataPath) {
        var report = new JObject { ["collectedAt"] = DateTime.UtcNow.ToString("o"), ["processStart"] = processStart.ToString("o") };
        var statePath = Path.Combine(configDir, "ssmp-test-harness.crashstate");
        var lastReported = ReadState(statePath);
        var crashes = new JArray();
        var newest = lastReported;
        foreach (var dir in CrashRoots().Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase)) {
            foreach (var crash in SafeDirs(dir, "Crash_*")) {
                var time = Directory.GetLastWriteTimeUtc(crash);
                if (time <= lastReported) continue;
                if (time > newest) newest = time;
                var files = SafeFiles(crash).Select(f => new JObject {
                    ["name"] = Path.GetFileName(f), ["size"] = new FileInfo(f).Length,
                    ["modified"] = File.GetLastWriteTimeUtc(f).ToString("o")
                });
                var c = new JObject { ["folder"] = crash, ["time"] = time.ToString("o"), ["files"] = new JArray(files) };
                var errorLog = Path.Combine(crash, "error.log");
                if (File.Exists(errorLog)) c["errorLog"] = ReadCapped(errorLog, 20000);
                var playerLog = SafeFiles(crash).FirstOrDefault(f => Path.GetFileName(f).StartsWith("Player", StringComparison.OrdinalIgnoreCase));
                if (playerLog != null) c["playerLog"] = LogSummary(playerLog);
                crashes.Add(c);
            }
        }

        if (crashes.Count > 0) {
            report["crashes"] = crashes;
            WriteState(statePath, newest);
        }

        var logs = new JArray();
        var localLow = Path.GetDirectoryName(persistentDataPath); // .../LocalLow/Team Cherry
        foreach (var dir in new[] { persistentDataPath, localLow }.Where(d => d != null && Directory.Exists(d)).Distinct()) {
            foreach (var name in new[] { "Player-prev.log", "Player.log" }) {
                var f = Path.Combine(dir!, name);
                if (!File.Exists(f)) continue;
                var s = LogSummary(f);
                s["note"] = name == "Player-prev.log"
                    ? "previous session (renamed by Unity at startup; with two instances it may be the other instance's)"
                    : File.GetLastWriteTimeUtc(f) >= processStart ? "current session (this or the other running instance)" : "older session";
                logs.Add(s);
            }
        }

        try {
            var bepRoot = BepInEx.Paths.BepInExRootPath;
            foreach (var f in SafeFiles(bepRoot).Where(f => Path.GetFileName(f).StartsWith("LogOutput", StringComparison.OrdinalIgnoreCase))) {
                if (ownLogPath != null && string.Equals(Path.GetFullPath(f), Path.GetFullPath(ownLogPath), StringComparison.OrdinalIgnoreCase)) continue;
                var s = LogSummary(f);
                s["note"] = File.GetLastWriteTimeUtc(f) < processStart ? "older than this process (previous session)" : "written during this process (other instance?)";
                logs.Add(s);
            }
        } catch (Exception e) {
            report["bepinexError"] = e.Message;
        }

        report["logs"] = logs;
        report["ownLog"] = ownLogPath;
        return crashes.Count > 0 || logs.Count > 0 ? report : null;
    }

    private static IEnumerable<string> CrashRoots() {
        const string rel = "Team Cherry/Hollow Knight Silksong/Crashes";
        var bases = new List<string?> {
            Path.GetTempPath(), Environment.GetEnvironmentVariable("TEMP"), Environment.GetEnvironmentVariable("TMP")
        };
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local)) bases.Add(Path.Combine(local, "Temp"));
        return bases.Where(b => !string.IsNullOrEmpty(b)).Select(b => Path.GetFullPath(Path.Combine(b!, rel)));
    }

    private static JObject LogSummary(string path) {
        var o = new JObject { ["file"] = path };
        try {
            var info = new FileInfo(path);
            o["modified"] = info.LastWriteTimeUtc.ToString("o");
            o["size"] = info.Length;
            var lines = ReadTail(path, ScanLines);
            o["errors"] = new JArray(lines.Where(l => ErrorLine.IsMatch(l)).Take(MaxErrorLines).Select(Cap));
            o["tail"] = new JArray(lines.Skip(Math.Max(0, lines.Count - TailLines)).Select(Cap));
        } catch (Exception e) {
            o["error"] = e.Message;
        }

        return o;
    }

    private static string Cap(string s) => s.Length > 400 ? s.Substring(0, 400) + "…" : s;

    /// <summary>Last <paramref name="n"/> lines, reading at most the last 256 KB; shared read (the file may be open).</summary>
    private static List<string> ReadTail(string path, int n) {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var start = Math.Max(0, fs.Length - 256 * 1024);
        fs.Seek(start, SeekOrigin.Begin);
        using var sr = new StreamReader(fs);
        var text = sr.ReadToEnd();
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (start > 0 && lines.Count > 0) lines.RemoveAt(0); // partial first line
        return lines.Skip(Math.Max(0, lines.Count - n)).ToList();
    }

    private static string ReadCapped(string path, int max) {
        try {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            var text = sr.ReadToEnd();
            return text.Length > max ? text.Substring(0, max) + "\n…(truncated)" : text;
        } catch (Exception e) {
            return "(unreadable: " + e.Message + ")";
        }
    }

    private static IEnumerable<string> SafeDirs(string dir, string pattern) {
        try {
            return Directory.GetDirectories(dir, pattern);
        } catch {
            return Array.Empty<string>();
        }
    }

    private static IEnumerable<string> SafeFiles(string dir) {
        try {
            return Directory.GetFiles(dir);
        } catch {
            return Array.Empty<string>();
        }
    }

    private static DateTime ReadState(string path) {
        try {
            return File.Exists(path) && DateTime.TryParse(File.ReadAllText(path).Trim(), null,
                System.Globalization.DateTimeStyles.RoundtripKind, out var t)
                ? t
                : DateTime.UtcNow.AddDays(-2); // first run: only crashes of the last two days
        } catch {
            return DateTime.UtcNow.AddDays(-2);
        }
    }

    private static void WriteState(string path, DateTime t) {
        try {
            File.WriteAllText(path, t.ToString("o"));
        } catch {
            // best effort
        }
    }
}
