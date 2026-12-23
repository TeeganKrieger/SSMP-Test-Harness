using System.Diagnostics;
using System.Text.Json.Nodes;

namespace HarnessCli.Flows;

/// <summary>
/// `--stop --host X`: asks the running late-batch or fight-batch of that host to end after the boss it is at has been put back. A running batch says where it
/// is in a small file per command and host (pid and out folder); the request is a file in that folder. No process is signalled, so no other run is hit.
/// </summary>
internal sealed class BatchControl : IDisposable {
    public const string StopFile = "stop-requested";
    private readonly string _file, _dir;

    private BatchControl(string file, string dir) => (_file, _dir) = (file, dir);

    private static string Registry() {
        if (Environment.GetEnvironmentVariable("HARNESS_BATCH_DIR") is { Length: > 0 } env) return env;
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(state)) state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return Path.Combine(state, "ssmp-harness", "batches");
    }

    private static string FileOf(string command, string host) => Path.Combine(Registry(), $"{command}-{string.Concat(host.Split(Path.GetInvalidFileNameChars()))}.json");

    private static JsonNode? Entry(string file) => File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) : null;

    public static BatchControl Start(string command, string host, string dir) {
        dir = Path.GetFullPath(dir);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Registry());
        // a request made to an earlier run of this folder
        File.Delete(Path.Combine(dir, StopFile));
        var file = FileOf(command, host);
        File.WriteAllText(file, new JsonObject { ["pid"] = Environment.ProcessId, ["dir"] = dir }.ToJsonString());
        return new BatchControl(file, dir);
    }

    private static bool Running(int pid) {
        try {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        } catch (ArgumentException) {
            return false;
        }
    }

    /// <summary>Exit code: 0 asked, 1 no such run.</summary>
    public static int Stop(string command, string host, TextWriter output) {
        var entry = Entry(FileOf(command, host));
        if ((int?) entry?["pid"] is not { } pid || (string?) entry["dir"] is not { } dir || !Running(pid)) {
            output.WriteLine($"{command}: no running batch of {host}");
            return 1;
        }

        File.WriteAllText(Path.Combine(dir, StopFile), "");
        output.WriteLine($"{command}: asked the batch of {host} (pid {pid}, {dir}) to stop after its current boss is put back");
        return 0;
    }

    public void Dispose() {
        File.Delete(Path.Combine(_dir, StopFile));
        if ((int?) Entry(_file)?["pid"] == Environment.ProcessId) File.Delete(_file);
    }
}
