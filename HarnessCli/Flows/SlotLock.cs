using System.Text.Json;
using System.Text.Json.Nodes;
using HarnessCli.Client;

namespace HarnessCli.Flows;

/// <summary>
/// One game per save slot and one hosting game per port on a PC. The games of one PC share the save folder: a second game that loads a slot writes into the
/// first one's save (s31: a rerun of pair D's sweep plan loaded slot 8 while pc-a-8 played it, and the batch saved slot 2's values into it). So every load
/// (ssmp/connect, ssmp/host, save/load with a slot) is refused when another CONNECTED game of the same PC has that slot loaded, or used it last within
/// <see cref="Ttl"/> (it is between leaving and rejoining). Who used what is kept in a small file that all CLIs of this user share.
/// </summary>
internal sealed class SlotLocks(string? path = null, Func<DateTime>? clock = null) {
    public const string Code = "slot_in_use";
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private readonly string _path = path ?? DefaultPath();
    private readonly Func<DateTime> _now = clock ?? (() => DateTime.UtcNow);

    /// <summary>Slot and time of a game's last load; Port = the port it last hosted on.</summary>
    internal sealed record Entry(int? Slot, DateTime? At, int? Port, DateTime? PortAt);

    private sealed record Game(string Name, string Key, string Machine);

    public static string DefaultPath() {
        if (Environment.GetEnvironmentVariable("HARNESS_SLOT_LOCKS") is { Length: > 0 } env) return env;
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(state)) state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return Path.Combine(state, "ssmp-harness", "slot-locks.json");
    }

    /// <summary>The port <paramref name="instance"/> last hosted on through the harness (null: not known).</summary>
    public async Task<int?> HostPort(IHarnessBackend b, string instance) {
        var me = (await Games(b)).FirstOrDefault(g => g.Name == instance);
        if (me == null) return null;
        using var file = await Open();
        return Read(file).GetValueOrDefault(me.Key)?.Port;
    }

    /// <summary>
    /// Takes the slot (and the port, for a host) for <paramref name="instance"/>. Refusal = why it must not load; else Release puts the entry back as it was
    /// (call it when the load failed). A game may always load the slot it has loaded or used last itself.
    /// </summary>
    public async Task<(string? Refusal, Func<Task> Release)> Claim(IHarnessBackend b, string instance, int? slot, int? hostPort) {
        Func<Task> nothing = () => Task.CompletedTask;
        var games = await Games(b);
        var me = games.FirstOrDefault(g => g.Name == instance);
        if (me == null) return (null, nothing); // not connected: the command itself says so
        using var file = await Open();
        var entries = Read(file);
        var mine = entries.GetValueOrDefault(me.Key);
        var myLoaded = (await Look(b, instance)).Slot;
        foreach (var other in games.Where(g => g.Name != instance && g.Machine == me.Machine)) {
            var (loaded, hosting) = await Look(b, other.Name);
            var seen = entries.GetValueOrDefault(other.Key);
            if (loaded != null) entries[other.Key] = seen = new Entry(loaded, _now(), seen?.Port, seen?.PortAt);
            if (slot != null) {
                if (loaded == slot) return Refuse(file, entries, $"save slot {slot} is loaded by {other.Name} right now: {instance} must not load it (one game per slot, they share the save folder)");
                var own = myLoaded == slot || (mine?.Slot == slot && mine.At >= seen?.At);
                if (!own && loaded == null && seen?.Slot == slot && _now() - seen.At < Ttl)
                    return Refuse(file, entries, $"save slot {slot} was used last by {other.Name} {(_now() - seen.At)!.Value.TotalMinutes:0} min ago (it may be between leaving and rejoining): " +
                                                 $"{instance} must not load it for {Ttl.TotalMinutes:0} min after that");
            }

            if (hostPort != null && seen?.Port == hostPort && (hosting || (mine?.Port != hostPort && _now() - seen.PortAt < Ttl)))
                return Refuse(file, entries, $"port {hostPort} is {(hosting ? "hosted by" : "the port last hosted by")} {other.Name}: give {instance}'s pair its own port");
        }

        entries[me.Key] = new Entry(slot ?? mine?.Slot, slot != null ? _now() : mine?.At, hostPort ?? mine?.Port, hostPort != null ? _now() : mine?.PortAt);
        Write(file, entries);
        return (null, async () => {
            using var again = await Open();
            var now = Read(again);
            if (mine == null) now.Remove(me.Key);
            else now[me.Key] = mine;
            Write(again, now);
        });

        (string?, Func<Task>) Refuse(FileStream f, Dictionary<string, Entry> all, string why) {
            Write(f, all);
            return (why, nothing);
        }
    }

    /// <summary>Notes what the game has loaded now, before it leaves it: the ten minutes count from here.</summary>
    public async Task Remember(IHarnessBackend b, string instance) {
        var me = (await Games(b)).FirstOrDefault(g => g.Name == instance);
        if (me == null) return;
        var (loaded, hosting) = await Look(b, instance);
        if (loaded == null) return;
        using var file = await Open();
        var entries = Read(file);
        var old = entries.GetValueOrDefault(me.Key);
        entries[me.Key] = new Entry(loaded, _now(), old?.Port, hosting ? _now() : old?.PortAt);
        Write(file, entries);
    }

    private static async Task<List<Game>> Games(IHarnessBackend b) => (await b.Instances()).OfType<JsonObject>()
        .Select(i => ((string?) i["instance"] ?? "", (string?) i["hello"]?["machine"] ?? ""))
        .Where(x => x.Item1.Length > 0).Select(x => new Game(x.Item1, x.Item2 + "|" + x.Item1, x.Item2)).ToList();

    /// <summary>The slot the game has loaded in the multiplayer (or an unknown) save folder, null at the menu or unknown; and whether it hosts a server.</summary>
    private static async Task<(int? Slot, bool Hosting)> Look(IHarnessBackend b, string instance) {
        var st = await Hx.Call(b, instance, "status", null, 5000);
        if (!Hx.Ok(st)) return (null, false);
        var hosting = (bool?) Hx.R(st)?["ssmp"]?["hostingServer"] == true;
        var state = (string?) Hx.R(st)?["game"]?["gameState"];
        // a single-player game holds a slot of the other (default) folder: nothing a multiplayer load writes to
        if (state is null or "MAIN_MENU" || (string?) Hx.R(st)?["ssmp"]?["saveFolder"] == "default") return (null, hosting);
        // a character of a world lies in the game's own folder (its slot number is always 1): shared with nobody
        if (InOwnWorldFolder(Hx.R(st)?["ssmp"], instance)) return (null, hosting);
        return (await LoadedSlot(b, instance), hosting);
    }

    private static bool InOwnWorldFolder(JsonNode? ssmp, string instance) =>
        ((string?) ssmp?["saveDir"])?.Replace('\\', '/').TrimEnd('/').EndsWith($"/instances/{instance}/worlds-cache", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Whether hosting or joining will load a character of a world and no save slot: the mod has world-bound saves and full sync is on (the plugin's own rule).
    /// </summary>
    public static bool LoadsWorld(JsonNode? ssmp, JsonObject? args) {
        if ((bool?) ssmp?["worlds"] != true) return false;
        var fullSync = args?["fullSync"]?.ToString();
        if (string.IsNullOrEmpty(fullSync)) fullSync = ssmp["fullSyncSetting"]?.ToString();
        return !string.Equals(fullSync, "false", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<int?> LoadedSlot(IHarnessBackend b, string instance) {
        var p = await Hx.Call(b, instance, "reflect/get", new JsonObject { ["type"] = "GameManager", ["member"] = "instance.profileID" }, 5000);
        return Hx.Ok(p) && int.TryParse(Hx.R(p)?["value"]?.ToString(), out var id) && id > 0 ? id : null;
    }

    /// <summary>The file, held exclusively: CLIs that load at the same moment take turns.</summary>
    private async Task<FileStream> Open() {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        for (var i = 0;; i++) {
            try {
                return new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            } catch (IOException) when (i < 600) {
                await Task.Delay(100);
            }
        }
    }

    private static Dictionary<string, Entry> Read(FileStream file) {
        file.Position = 0;
        using var reader = new StreamReader(file, leaveOpen: true);
        try {
            return JsonSerializer.Deserialize<Dictionary<string, Entry>>(reader.ReadToEnd()) ?? new();
        } catch (JsonException) {
            return new(); // empty or broken: start again
        }
    }

    private static void Write(FileStream file, Dictionary<string, Entry> entries) {
        file.SetLength(0);
        file.Position = 0;
        JsonSerializer.Serialize(file, entries);
        file.Flush();
    }
}

/// <summary>Refuses a load of a slot or port that another game holds (<see cref="SlotLocks"/>); every flow and command of the CLI goes through it.</summary>
internal sealed class SlotLockBackend(IHarnessBackend inner, SlotLocks? locks = null) : IHarnessBackend {
    private readonly SlotLocks _locks = locks ?? new SlotLocks();

    public string Description => inner.Description;
    public Task<JsonArray> Instances() => inner.Instances();
    public Task<JsonObject> Events(string? source, long since, int limit, string? kind = null, bool allProcesses = false) => inner.Events(source, since, limit, kind, allProcesses);
    public Task<long> LatestEventSeq() => inner.LatestEventSeq();
    public Task<JsonObject> EventTally() => inner.EventTally();
    public Task<JsonObject> SsmpServer(string action, JsonObject? args) => inner.SsmpServer(action, args);
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private static int? Int(JsonNode? n) => int.TryParse(n?.ToString(), out var i) ? i : null;

    public async Task<JsonObject> Call(string instance, string command, JsonObject? args, int timeoutMs) {
        var name = command.Trim('/').Replace('.', '/').ToLowerInvariant();
        if (name is "menu/main" or "ssmp/disconnect" or "game/quit") await _locks.Remember(inner, instance);
        if (name is not ("ssmp/connect" or "ssmp/host" or "save/load")) return await inner.Call(instance, command, args, timeoutMs);
        var slot = Int(args?["slot"]);
        int? port = name == "ssmp/host" ? Int(args?["port"]) ?? 26960 : null;
        if (slot == null && port == null) return await inner.Call(instance, command, args, timeoutMs);
        if (name != "save/load") {
            var ssmp = (await inner.Call(instance, "status", null, 10000))["result"]?["ssmp"];
            // a game that is connected already loads nothing
            if (args?["skipIfConnected"]?.ToString() != "false" && (bool?) ssmp?["connected"] == true) return await inner.Call(instance, command, args, timeoutMs);
            if (SlotLocks.LoadsWorld(ssmp, args)) slot = null; // the port stays guarded
        }

        var (refusal, release) = await _locks.Claim(inner, instance, slot, port);
        if (refusal != null) return new JsonObject { ["ok"] = false, ["error"] = new JsonObject { ["code"] = SlotLocks.Code, ["message"] = refusal } };
        var ok = false;
        try {
            var r = await inner.Call(instance, command, args, timeoutMs);
            ok = Hx.Ok(r);
            return r;
        } finally {
            if (!ok) await release();
        }
    }
}
