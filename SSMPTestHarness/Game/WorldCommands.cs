using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using GlobalEnums;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// The world-bound saves: which world and character SSMP takes without its menus, the wait for the character to be loaded, and snapshots of the worlds.
/// World files are only read or written inside SSMP's multiplayer folder, only at the main menu without a session (except listing).
/// </summary>
internal sealed class WorldCommands {
    private readonly HarnessPlugin _plugin;
    private string? _lastWorld, _lastCharacter;

    public WorldCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("ssmp/world-pick",
            "Set what SSMP picks without its world/character menus, and this game's own folder of worlds (no restart needed; set at the main menu before host/join, " +
            "lost when the game restarts). Args: world? (host; default pair-<instance>), character? (default: the username); 'last' for either = what this game took last; clear=false (ask in the menus again, also clears /joinslot; the own folder stays), " +
            "devFolder? (default: the instance name; 'shared' = the normal folder). Result: worlds (false = the mod has no world saves, nothing done), world, character, " +
            "devFolder (null = the normal folder, or the mod has no such setting: devFolderSupported), launchWorld/launchCharacter (launch options, which win).",
            Pick);
        d.Register("ssmp/world-wait",
            "Wait until the character of a world session is loaded. Args: since (event seq, e.g. lastEventSeq from before host/connect), timeoutMs=90000. " +
            "Fails with world_refused (refusal, timeout or failed hosting, with SSMP's message) or world_timeout. clear=true: when it ends, either way, the names set by " +
            "ssmp/world-pick are cleared, so the menus ask again. Result: character, new, warnings.",
            Wait);
        const string where = " folder? = whose folder of worlds (instance name; default this instance's; 'shared' = the normal one).";
        d.RegisterSync("world/list", "Worlds in a folder of worlds (folder, name, worldId, saveCounter, characters, sha256, open). Read-only." + where, List);
        d.RegisterSync("world/snapshots", "World snapshots in the snapshot folder (shared by all instances). Read-only.",
            req => new JObject { ["snapshots"] = new JArray(WorldFileOps.Snapshots(Resolve(req).SnapshotRoot).ToArray<object>()) });
        d.RegisterSync("world/snapshot",
            "Copy a world (folder or name), sha256 verified, to a snapshot outside the save folders. Args: world, name, replace=false (move an old snapshot of that name aside). " +
            "Refused for a world that a game has open. Main menu, no session." + where,
            req => Guarded(req, p => WorldFileOps.Snapshot(p.Root, req.RequireStr("world"), p.SnapshotRoot, req.RequireStr("name"), req.Bool("replace") ?? false, DateTime.UtcNow)));
        d.RegisterSync("world/restore",
            "Put a world snapshot back, sha256 verified. Args: name, to? (world folder; default where it came from). The folder there and every other copy of that world " +
            "(all instance folders) go to worlds/deleted, cached character saves of it are moved away. Refused when the folder to be written is open. Main menu, no session." + where,
            req => Guarded(req, p => WorldFileOps.Restore(p.Root, p.Multiplayer, p.SnapshotRoot, req.RequireStr("name"), req.Str("to"), DateTime.UtcNow)));
        d.RegisterSync("world/copy",
            "A new world with a new world ID from a world or a snapshot. Args: from (world folder or name; fromFolder? = whose folder of worlds) or fromSnapshot, to (new name), " +
            "replace=false (an existing one goes to worlds/deleted, unless open). Main menu, no session." + where,
            req => Guarded(req, p => WorldFileOps.Copy(p.Root, req.Str("fromFolder") is { Length: > 0 } f ? p.RootOf(f) : p.Root, p.SnapshotRoot,
                req.Str("from"), req.Str("fromSnapshot"), req.RequireStr("to"), req.Bool("replace") ?? false, DateTime.UtcNow)));
        d.RegisterSync("world/delete", "Move a world to worlds/deleted (refused when open). Args: world (folder or name). Main menu, no session." + where,
            req => Guarded(req, p => {
                var found = WorldFileOps.Find(p.Root, req.RequireStr("world")) ?? throw new IOException($"there is no readable world '{req.Str("world")}'");
                return new JObject { ["folder"] = found.Folder, ["movedTo"] = WorldFileOps.Delete(p.Root, found.Folder, DateTime.UtcNow) };
            }));
        d.RegisterSync("world/copy-multiplayer-folder",
            "Copy the whole multiplayer save folder aside (beside the snapshots, sha256 verified, only read there). Args: name. Result: dir, files, bytes.",
            req => {
                var p = Resolve(req);
                var name = req.RequireStr("name");
                if (WorldFileOps.CheckName(name) is { } bad) throw new HarnessException("bad_args", bad);
                return Files(req, () => WorldFileOps.CopyAside(p.Multiplayer,
                    Path.Combine(p.SnapshotRoot, "multiplayer-copies", $"{name}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}")));
            });
        d.RegisterSync("world/convert",
            "Make a world from save slots of the old multiplayer folder (mod's WorldConvert; the slot files are only read). Args: name, hostSlot, hostCharacter, " +
            "guestSlot=0 (none), guestCharacter, replace=false. It is made in folder? (default: this instance's; the setting stays). Main menu, no session. " +
            "Result: folder, converted (the world_converted data), rewards (world_convert_reward events).",
            req => Guarded(req, p => Convert(req)));
    }

    private string InstanceFolder() =>
        new((_plugin.Link?.InstanceName ?? "game").Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());

    private JObject Pick(CommandRequest req) {
        var ssmp = _plugin.Ssmp;
        if (!ssmp.WorldSaves) return new JObject { ["worlds"] = false };
        var clear = req.Bool("clear") ?? false;
        // Never the mod's default world "Test world": two hosts of one PC must not meet in it. "last" = what this game took last (a re-host in the same test).
        var world = NullIfEmpty(req.Str("world"));
        if (world == "last") world = _lastWorld;
        world ??= "pair-" + InstanceFolder();
        var character = NullIfEmpty(req.Str("character"));
        if (character == "last") character = _lastCharacter;
        if (!clear) (_lastWorld, _lastCharacter) = (world, character);
        var folder = NullIfEmpty(req.Str("devFolder")) ?? (clear ? null : InstanceFolder());
        var result = ssmp.SetWorldPick(clear ? null : world, clear ? null : character,
            folder != null, folder == "shared" ? null : folder);
        result["worlds"] = true;
        return result;

        static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s!.Trim();
    }

    private JObject Convert(CommandRequest req) {
        var folder = req.Str("folder") is { Length: > 0 } f ? f : InstanceFolder();
        if (_plugin.Ssmp.SetDevWorldsFolder(folder == "shared" ? null : folder) == false && folder != "shared") {
            throw new HarnessException("no_world_saves", "This SSMP build has no DevWorldsFolder setting");
        }

        var since = _plugin.Events.LastSeq;
        var created = _plugin.Ssmp.ConvertWorld(req.RequireStr("name"), req.Int("hostSlot") ?? throw new HarnessException("bad_args", "hostSlot is needed"),
            req.RequireStr("hostCharacter"), req.Int("guestSlot") ?? 0, req.Str("guestCharacter") ?? "", req.Bool("replace") ?? false);
        if (created.StartsWith("error: ", StringComparison.Ordinal)) throw new HarnessException("world_convert_failed", created);

        JObject? converted = null;
        var rewards = new JArray();
        foreach (var e in _plugin.Events.Since(since, 5000)) {
            if ((string?) e["name"] == "world_converted") converted = e["data"] as JObject;
            else if ((string?) e["name"] == "world_convert_reward") rewards.Add(e["data"]!.DeepClone());
        }

        if (converted == null) throw new HarnessException("world_convert_failed", $"WorldConvert returned '{created}' but logged no world_converted event");
        return new JObject { ["folder"] = created, ["converted"] = converted.DeepClone(), ["rewards"] = rewards };
    }

    private IEnumerator Wait(CommandRequest req) {
        var inner = WaitLoaded(req);
        try {
            while (inner.MoveNext()) yield return inner.Current;
        } finally {
            if (req.Bool("clear") ?? true) {
                try {
                    _plugin.Ssmp.SetWorldPick(null, null, false, null);
                } catch (HarnessException e) {
                    _plugin.Log.LogWarning($"ssmp/world-wait: the names could not be cleared: {e.Message}");
                }
            }
        }
    }

    private IEnumerator WaitLoaded(CommandRequest req) {
        var since = (long?) req.Args["since"] ?? throw new HarnessException("bad_args", "since is needed (lastEventSeq from before host/connect)");
        var limit = (req.Int("timeoutMs") ?? 90000) / 1000f;
        var start = Time.realtimeSinceStartup;
        var warnings = new JArray();
        var seen = new StringBuilder();
        while (!req.Cancelled) {
            foreach (var e in _plugin.Events.Since(since, 2000)) {
                since = (long) e["seq"]!;
                if ((string?) e["kind"] != "ssmp-test") continue;
                var name = (string?) e["name"];
                var data = e["data"] as JObject;
                switch (name) {
                    case "world_character_loaded":
                        req.Result = new JObject {
                            ["character"] = data?["character"]?.DeepClone(), ["new"] = data?["new"]?.DeepClone(), ["warnings"] = warnings
                        };
                        yield break;
                    case "world_client_refused" or "world_client_timeout" or "world_auto_refused" or "host_failed":
                        throw new HarnessException("world_refused", $"no character was loaded: {name} {data?.ToString(Newtonsoft.Json.Formatting.None)}",
                            new JObject { ["event"] = name, ["data"] = data?.DeepClone(), ["warnings"] = warnings });
                    case "world_client_error" or "world_newer_copy_kept" or "world_older_on_server" or "world_file_broken" or "world_loaded_from_backup":
                        warnings.Add($"{name} {data?.ToString(Newtonsoft.Json.Formatting.None)}");
                        break;
                    default:
                        if (name?.StartsWith("world_", StringComparison.Ordinal) == true) seen.Append(name).Append(' ');
                        break;
                }
            }

            if (Time.realtimeSinceStartup - start > limit) {
                throw new HarnessException("world_timeout",
                    $"no world_character_loaded within {limit:0}s. World events seen: {(seen.Length == 0 ? "none" : seen.ToString().Trim())}",
                    new JObject { ["warnings"] = warnings });
            }

            yield return new WaitForSecondsRealtime(0.25f);
        }
    }

    private sealed class Places {
        public string Multiplayer = "";
        public string Root = "";
        public string SnapshotRoot = "";

        /// <summary>The folder of worlds of an instance, checked to lie inside the multiplayer folder.</summary>
        public string RootOf(string? instance) {
            var root = Path.GetFullPath(WorldFileOps.RootOf(Multiplayer, instance));
            var error = WorldFileOps.CheckRoot(root, Multiplayer);
            return error == null ? root : throw new HarnessException(SaveGuard.Code, error);
        }
    }

    private Places Resolve(CommandRequest req) {
        if (!_plugin.Ssmp.WorldSaves) throw new HarnessException("no_world_saves", "This SSMP build has no world-bound saves");
        var folders = new SaveSnapshotCommands(_plugin).ResolveFolders(req.Command, requireDefault: true);
        var places = new Places { Multiplayer = folders.Mp, SnapshotRoot = folders.Root };
        try {
            places.Root = places.RootOf(req.Str("folder") is { Length: > 0 } f ? f : InstanceFolder());
        } catch (IOException e) {
            throw new HarnessException("bad_args", e.Message);
        }

        return places;
    }

    private JObject List(CommandRequest req) {
        var places = Resolve(req);
        return new JObject {
            ["root"] = places.Root,
            ["worlds"] = new JArray(WorldFileOps.List(places.Root).Select(w => (object) new JObject {
                ["folder"] = w.Folder, ["name"] = w.Name, ["worldId"] = w.WorldId, ["saveCounter"] = w.SaveCounter, ["act"] = w.Act,
                ["characters"] = new JArray(w.Characters.ToArray<object>()), ["sha256"] = w.Sha256, ["open"] = w.Open
            }).ToArray())
        };
    }

    private JObject Guarded(CommandRequest req, Func<Places, JObject> action) {
        var places = Resolve(req);
        var gm = global::GameManager.UnsafeInstance;
        var status = _plugin.Ssmp.Status();
        if (gm == null || gm.GameState != GameState.MAIN_MENU || (bool?) status["connected"] == true || (bool?) status["hostingServer"] == true) {
            throw new HarnessException("wrong_state", $"{req.Command}: only at the main menu, not connected and not hosting");
        }

        var result = Files(req, () => action(places));
        result["root"] ??= places.Root;
        return result;
    }

    private static JObject Files(CommandRequest req, Func<JObject> action) {
        try {
            return action();
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            throw new HarnessException("world_files", $"{req.Command}: {e.Message}");
        }
    }
}
