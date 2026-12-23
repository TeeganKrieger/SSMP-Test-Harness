using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using SSMPTestHarness.Shared;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// save/snapshot, save/restore-snapshot, save/snapshots: byte-for-byte copies of the multiplayer slot files to and from a snapshot folder OUTSIDE the save folders, with
/// sha256 checks before and after, so a driver can put a test save back exactly instead of restoring it key by key (slot files drift: world merges, bench rests, ...).
///
/// What belongs to a slot (see <see cref="SaveSnapshotPolicy"/>): user{N}.dat, its rotating user{N}.dat.bak{K} backups, user{N}_{version}.dat version backups and the
/// Restore_Points{N}/ files. shared.dat and SSMP's own settings in the same folder are never touched.
///
/// Safety, all enforced here (no override flag, no arg can widen them):
/// * only SSMP's multiplayer save folder (`&lt;default save dir&gt;/ssmp`) is read or written: refused when SSMP cannot resolve it, when it is not the `ssmp` subfolder of the default
///   save folder or equals / contains it (the save/read pattern); the snapshot folder must lie outside both save folders;
/// * restore only at the main menu, not connected / hosting, no save running, only for the slots named in the call (required, 1..4, hidden 5..8 while the multiplayer folder is active, no default), only slots the snapshot holds;
/// * before anything is overwritten the current files of those slots are copied to a pre-restore backup (itself a normal snapshot named pre-restore-STAMP-NAME);
///   writes go to a temp file next to the target (hash-checked) and are swapped in with File.Replace / File.Move, then hash-checked again;
/// * a snapshot is never deleted or overwritten: an existing name is refused (replace=true moves the old one to replaced/ instead); the temp folder of a failed snapshot is the only thing removed;
/// * four game instances share the folder: every operation holds an exclusive lock file (snapshot folder/.lock, released by the OS if a process dies); the CLI additionally refuses a restore unless every connected instance is at the main menu.
/// </summary>
internal sealed class SaveSnapshotCommands {
    private readonly HarnessPlugin _plugin;
    private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public SaveSnapshotCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.Register("save/snapshot",
            "Copy the multiplayer slot files byte for byte to a snapshot folder outside the save folders (user{N}.dat, its .bak backups, version backups and Restore_Points{N}), sha256 checked before and after. " +
            "Args: name (required; letters, digits . _ -), slots? ([1..4], hidden 5..8 while the multiplayer folder is active (ssmp/open-menu); default: every slot that has a user{N}.dat), replace=false (an existing name is refused; replace=true moves the old snapshot to replaced/, nothing is ever deleted). " +
            "Only SSMP's multiplayer save folder is read (refused when it cannot be resolved or equals the default folder). Works in game too (the game replaces slot files atomically). " +
            "Result: name, dir, slots {N: [{path, size, sha256, sha256Copy, sourceUnchanged}]}, emptySlots, files, bytes. Snapshot folder: config Saves.SnapshotDirectory / env SSMP_HARNESS_SNAPSHOT_DIR, default %LOCALAPPDATA%/ssmp-harness/save-snapshots.",
            Snapshot);
        d.Register("save/restore-snapshot",
            "Put a snapshot's slot files back (byte for byte). Args: name (required), slots (REQUIRED list, e.g. [3,4]; slot 0 and anything outside 1..4 refused (hidden slots 5..8 only while the multiplayer folder is active); only the slots named are touched; each source slot must exist in the snapshot). " +
            "fromSlots? (one per entry of slots, same order): take slots[i] from the snapshot's slot fromSlots[i], renaming the files; a different source is allowed for targets 5..8 only, e.g. slots=[5,6] fromSlots=[3,4]. " +
            "moveExtra=true (the restore after save/empty-slot or after a new game in the slot): files of the slot that the snapshot does not contain are MOVED to replaced/extra-STAMP-NAME (never deleted), and a slot the snapshot recorded as empty is accepted (its files are moved away). " +
            "Only at the main menu while not connected / hosting and with no save running. Before overwriting, the current files of those slots are copied to a pre-restore backup (a normal snapshot named pre-restore-STAMP-NAME, in the result); " +
            "files are written atomically (temp + replace) and sha256-verified before and after; files of the slot that the snapshot does not contain stay in place (leftInPlace). dryRun=true checks everything and writes nothing. " +
            "Only SSMP's multiplayer save folder is written, never the default folder; no override. Result: name, slots, backup, files [{path, sha256Snapshot, sha256Before, sha256After, ok}], leftInPlace, verified.",
            Restore);
        d.Register("save/empty-slot",
            "Make multiplayer slots EMPTY so a new game can start in them, without deleting anything. Args: slots (REQUIRED list, e.g. [3,4]; 1..4, hidden 5..8 while the multiplayer folder is active), allowSlot1=false (slot 1 holds a copy of the 100% save: refused unless allowSlot1=true is given explicitly). " +
            "Only at the main menu while not connected / hosting and with no save running. Order: (1) a verified snapshot of those slots (pre-empty-STAMP-slotsN, in the result; sha256 checked before and after), " +
            "(2) the slot files (user{N}.dat, .bak, version backups, Restore_Points{N}/) are MOVED, sha256 checked, to replaced/emptied-STAMP-slotsN/files (the primary user{N}.dat last). Only SSMP's multiplayer folder is touched, never the default folder, shared.dat or SSMP's settings. " +
            "save/restore-snapshot name=<snapshot> slots=... moveExtra=true brings it all back byte for byte. dryRun=true lists what would be moved. Result: snapshot, movedTo, slots {N: [{path, sha256}]}, emptiedSlots, alreadyEmpty.",
            EmptySlot);
        d.RegisterSync("save/snapshots",
            "List the snapshots in the snapshot folder (name, createdUtc, reason, slots, files, bytes) and the replaced/ ones. Read-only.",
            List);
    }

    // Folders -------------------------------------------------------------------------------------------------------------------------

    internal sealed class Folders {
        public string Mp = "";
        public string? Default;
        public string Root = "";
    }

    private string SnapshotRoot() {
        var env = Environment.GetEnvironmentVariable("SSMP_HARNESS_SNAPSHOT_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return env!.Trim();
        var cfg = _plugin.Settings.SnapshotDirectory.Value;
        if (!string.IsNullOrWhiteSpace(cfg)) return cfg.Trim();
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(local) ? "" : Path.Combine(local, "ssmp-harness", "save-snapshots");
    }

    internal Folders ResolveFolders(string command, bool requireDefault) {
        var info = _plugin.Ssmp.SaveInfo();
        var mp = (string?) info["multiplayerSaveDir"];
        var def = (string?) info["defaultSaveDir"];
        var err = SaveSnapshotPolicy.CheckSaveFolders(mp, def);
        if (err == null && requireDefault && string.IsNullOrWhiteSpace(def)) err = "SSMP does not report the default save folder, so the multiplayer folder cannot be told apart from it";
        if (err != null) throw new HarnessException(SaveGuard.Code, $"{command} refused: {err}", info);
        var root = SnapshotRoot();
        err = SaveSnapshotPolicy.CheckSnapshotRoot(root, mp!, def);
        if (err != null) throw new HarnessException("snapshot_dir_refused", $"{command} refused: {err} (snapshot folder: '{root}'; set Saves.SnapshotDirectory in the BepInEx config)", info);
        return new Folders { Mp = Path.GetFullPath(mp!), Default = def, Root = Path.GetFullPath(root) };
    }

    internal static string Dir(string root, string kind, string name) => Path.Combine(root, kind, name);

    // Lock ----------------------------------------------------------------------------------------------------------------------------

    private IEnumerator AcquireLock(string root, CommandRequest req, Action<FileStream> got) {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, ".lock");
        var deadline = Time.realtimeSinceStartup + 20f;
        while (true) {
            FileStream? fs = null;
            try {
                fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            } catch (IOException) {
                // held by another instance: wait
            } catch (UnauthorizedAccessException) {
                // same
            }

            if (fs != null) {
                try {
                    var info = Encoding.UTF8.GetBytes($"{_plugin.Link?.InstanceName} pid {System.Diagnostics.Process.GetCurrentProcess().Id} {req.Command} {DateTime.UtcNow:o}");
                    fs.SetLength(0);
                    fs.Write(info, 0, info.Length);
                    fs.Flush();
                } catch (Exception) {
                    // informational only
                }

                got(fs);
                yield break;
            }

            if (req.Cancelled || Time.realtimeSinceStartup > deadline)
                throw new HarnessException("lock_busy", $"another game instance holds the snapshot lock ({path}) for more than 20 s");
            yield return new WaitForSecondsRealtime(0.25f);
        }
    }

    // Files ---------------------------------------------------------------------------------------------------------------------------

    internal static List<(string Rel, string Full)> SlotFiles(string mp, int slot) => SlotFileOps.ListSlotFiles(mp, slot);

    internal static byte[] ReadShared(string path) {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static string Sha(byte[] bytes) => SaveSnapshotPolicy.Sha256Hex(bytes);

    /// <summary>Writes next to the target, verifies the temp file, swaps it in (File.Replace / File.Move) and returns the sha256 of what is on disk afterwards.</summary>
    private static string WriteAtomic(string target, byte[] bytes, string expectedSha) {
        var dir = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(dir);
        var tmp = target + ".harness-tmp";
        File.WriteAllBytes(tmp, bytes);
        if (Sha(File.ReadAllBytes(tmp)) != expectedSha) {
            File.Delete(tmp);
            throw new IOException($"temp file {tmp} does not match the snapshot after writing");
        }

        for (var attempt = 0; ; attempt++) {
            try {
                if (File.Exists(target)) File.Replace(tmp, target, null);
                else File.Move(tmp, target);
                break;
            } catch (IOException) when (attempt < 4) {
                System.Threading.Thread.Sleep(150);
            }
        }

        return Sha(File.ReadAllBytes(target));
    }

    // Snapshot ------------------------------------------------------------------------------------------------------------------------

    private IEnumerator Snapshot(CommandRequest req) {
        var name = req.Str("name");
        var nameErr = SaveSnapshotPolicy.CheckName(name);
        if (nameErr != null) throw new HarnessException("bad_args", nameErr);
        List<int>? slots = null;
        if (req.Args["slots"] != null && req.Args["slots"]!.Type != JTokenType.Null) {
            var perr = SaveSnapshotPolicy.CheckSlots(ParseSlots(req.Args["slots"]), out var ordered, HiddenSlots.Active(_plugin.Ssmp));
            if (perr != null) throw new HarnessException("bad_args", perr);
            slots = ordered;
        }

        var replace = req.Bool("replace") ?? false;
        var f = ResolveFolders(req.Command, false);
        FileStream? lockFs = null;
        yield return AcquireLock(f.Root, req, fs => lockFs = fs);
        try {
            var hidden = HiddenSlots.Active(_plugin.Ssmp); // under the lock: decided for this snapshot
            req.Result = TakeSnapshot(f, name!, slots ?? Enumerable.Range(SaveSnapshotPolicy.FirstSlot, SaveSnapshotPolicy.LastSlotFor(hidden)).ToList(), slots != null, replace, "snapshot", null);
            if (slots == null && !hidden) {
                // say so: "every slot" leaves out hidden slots that hold files
                var left = Enumerable.Range(SaveSnapshotPolicy.LastSlot + 1, SaveSnapshotPolicy.LastHiddenSlot - SaveSnapshotPolicy.LastSlot).Where(s => SlotFiles(f.Mp, s).Count > 0).ToList();
                if (left.Count > 0) req.Result["notIncluded"] = new JArray(left);
            }
        } finally {
            lockFs?.Dispose();
        }

        _plugin.Events.AddState("save.snapshot", new JObject { ["name"] = name, ["files"] = req.Result["files"], ["dir"] = req.Result["dir"] });
    }

    private JObject TakeSnapshot(Folders f, string name, IReadOnlyList<int> slots, bool explicitSlots, bool replace, string reason, string? of) {
        var finalDir = Dir(f.Root, "snapshots", name);
        string? replacedTo = null;
        if (Directory.Exists(finalDir)) {
            if (!replace) throw new HarnessException("snapshot_exists", $"snapshot '{name}' already exists ({finalDir}); snapshots are never overwritten or deleted: use another name or replace=true (moves the old one to replaced/)");
            replacedTo = Dir(f.Root, "replaced", $"{name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}");
            Directory.CreateDirectory(Path.GetDirectoryName(replacedTo)!);
        }

        var tmp = Path.Combine(f.Root, ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        var filesDir = Path.Combine(tmp, "files");
        var moved = false;
        try {
            Directory.CreateDirectory(filesDir);
            var slotsJson = new JObject();
            var emptySlots = new JArray();
            var result = new JObject();
            var total = 0;
            long bytesTotal = 0;
            foreach (var slot in slots) {
                var files = SlotFiles(f.Mp, slot);
                var hasPrimary = files.Any(x => x.Rel == SaveSnapshotPolicy.PrimaryFile(slot));
                if (explicitSlots && !hasPrimary) throw new HarnessException("slot_empty", $"slot {slot} has no {SaveSnapshotPolicy.PrimaryFile(slot)} in {f.Mp}: nothing to snapshot");
                if (files.Count == 0) {
                    emptySlots.Add(slot);
                    continue;
                }

                var list = new JArray();
                foreach (var (rel, full) in files) {
                    byte[] bytes = Array.Empty<byte>();
                    string before = "";
                    var unchanged = false;
                    for (var attempt = 0; attempt < 3 && !unchanged; attempt++) {
                        bytes = ReadShared(full);
                        before = Sha(bytes);
                        unchanged = Sha(ReadShared(full)) == before; // sha256 of the source again: a game saving at this moment changes it
                        if (!unchanged) System.Threading.Thread.Sleep(100);
                    }

                    if (!unchanged) throw new HarnessException("source_changed", $"{full} kept changing while it was copied (a game is saving?); try again");
                    var err = SaveSnapshotPolicy.ResolveInside(filesDir, rel, out var dest);
                    if (err != null) throw new HarnessException("bad_path", err);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.WriteAllBytes(dest, bytes);
                    var copySha = Sha(File.ReadAllBytes(dest));
                    if (copySha != before) throw new HarnessException("copy_mismatch", $"the copy of {rel} does not match its source (sha256 {copySha} != {before})");
                    list.Add(new JObject { ["path"] = rel, ["size"] = bytes.Length, ["sha256"] = before, ["sha256Copy"] = copySha, ["sourceUnchanged"] = true });
                    total++;
                    bytesTotal += bytes.Length;
                }

                slotsJson[slot.ToString()] = list;
            }

            if (slotsJson.Count == 0) throw new HarnessException("nothing_to_snapshot", $"none of the slots {string.Join(",", slots)} has a user{{N}}.dat in {f.Mp}");
            var manifest = new JObject {
                ["format"] = 1, ["name"] = name, ["createdUtc"] = DateTime.UtcNow.ToString("o"), ["reason"] = reason, ["of"] = of,
                ["instance"] = _plugin.Link?.InstanceName, ["machine"] = Environment.MachineName, ["multiplayerDir"] = f.Mp,
                ["slots"] = slotsJson, ["emptySlots"] = emptySlots
            };
            File.WriteAllBytes(Path.Combine(tmp, "manifest.json"), new UTF8Encoding(false).GetBytes(manifest.ToString(Newtonsoft.Json.Formatting.Indented)));
            if (replacedTo != null) Directory.Move(finalDir, replacedTo);
            Directory.CreateDirectory(Path.GetDirectoryName(finalDir)!);
            Directory.Move(tmp, finalDir);
            moved = true;
            result["name"] = name;
            result["dir"] = finalDir;
            result["reason"] = reason;
            result["slots"] = slotsJson;
            result["emptySlots"] = emptySlots;
            result["files"] = total;
            result["bytes"] = bytesTotal;
            if (replacedTo != null) result["replacedTo"] = replacedTo;
            return result;
        } finally {
            if (!moved) {
                try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch (Exception) { /* leftover temp folder: harmless */ }
            }
        }
    }

    private static List<int> ParseSlots(JToken? token) {
        var result = new List<int>();
        IEnumerable<JToken> items = token is JArray a ? a : token is JValue { Type: JTokenType.String } sv ? ((string) sv!).Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(x => (JToken) x) : token != null ? new[] { token } : Array.Empty<JToken>();
        foreach (var t in items) {
            if (t.Type == JTokenType.Integer) result.Add(t.Value<int>());
            else if (t.Type == JTokenType.String && int.TryParse((string?) t, out var n)) result.Add(n);
            else throw new HarnessException("bad_args", $"slots must be integers, got {t.ToString(Newtonsoft.Json.Formatting.None)}");
        }

        return result;
    }

    // Restore -------------------------------------------------------------------------------------------------------------------------

    private static object? ReadMember(object target, string name) {
        try {
            var t = target.GetType();
            var field = t.GetField(name, AnyInstance);
            if (field != null) return field.GetValue(target);
            return t.GetProperty(name, AnyInstance)?.GetValue(target);
        } catch (Exception) {
            return null;
        }
    }

    private void RequireMainMenuOffline(string command) {
        var gm = GameManager.SilentInstance;
        if (gm == null) throw new HarnessException("not_at_main_menu", $"{command} refused: the game has no GameManager yet (not at the main menu)");
        if (gm.GameState != GlobalEnums.GameState.MAIN_MENU)
            throw new HarnessException("not_at_main_menu", $"{command} refused: game state is {gm.GameState}; slot files are only restored at the main menu (menu/main first)");
        if (ReadMember(gm, "isLoading") as bool? == true || gm.IsInSceneTransition)
            throw new HarnessException("not_at_main_menu", $"{command} refused: a scene is loading");
        if (ReadMember(gm, "isSaveGameQueued") as bool? == true || ReadMember(gm, "isAutoSaveQueued") as bool? == true || (ReadMember(gm, "saveIconShowCounter") as int? ?? 0) > 0)
            throw new HarnessException("save_in_progress", $"{command} refused: a save is queued or in progress");
        if (_plugin.Ssmp.Present) {
            if (SafeBool(() => _plugin.Ssmp.IsConnected()) == true) throw new HarnessException("ssmp_connected", $"{command} refused: this game is connected to an SSMP server (leave first)");
            if (SafeBool(() => _plugin.Ssmp.IsHosting()) == true) throw new HarnessException("ssmp_connected", $"{command} refused: this game hosts an SSMP server (stop it first)");
        }
    }

    private static bool? SafeBool(Func<bool?> f) {
        try { return f(); } catch (Exception) { return null; }
    }

    /// <summary>
    /// Makes the main menu's slot buttons rescan the files like the game does when the save store remounts (UIManager.OnSaveStoreStateChanged -> ReloadSaves -> SaveSlotButton.ResetButton).
    /// ClearCache alone is not enough: it leaves the button's finished PreloadOperation in place, so the next Prepare reuses the OLD save (observed: "slot 3 is LoadedStats" after the files were moved away).
    /// </summary>
    internal static void ClearSlotCaches() {
        try {
            var ui = UIManager._instance;
            if (ui == null || ui.slotOne == null) return;
            ui.ClearSaveCache();
            ui.ReloadSaves();
        } catch (Exception) {
            // the main menu rebuilds its slot previews on the next swap anyway
        }
    }

    private IEnumerator Restore(CommandRequest req) {
        var name = req.Str("name");
        var nameErr = SaveSnapshotPolicy.CheckName(name);
        if (nameErr != null) throw new HarnessException("bad_args", nameErr);
        var targets = req.Args["slots"] == null || req.Args["slots"]!.Type == JTokenType.Null ? null : ParseSlots(req.Args["slots"]);
        var from = req.Args["fromSlots"] == null || req.Args["fromSlots"]!.Type == JTokenType.Null ? null : ParseSlots(req.Args["fromSlots"]);
        var slotErr = SaveSnapshotPolicy.CheckRestoreMap(targets, from, HiddenSlots.Active(_plugin.Ssmp), out var pairs);
        if (slotErr != null) throw new HarnessException("bad_args", slotErr);
        var slots = pairs.Select(p => p.To).ToList();
        var dry = req.Bool("dryRun") ?? false;
        var moveExtra = req.Bool("moveExtra") ?? false;
        var f = ResolveFolders(req.Command, true);
        RequireMainMenuOffline(req.Command);
        FileStream? lockFs = null;
        yield return AcquireLock(f.Root, req, fs => lockFs = fs);
        JObject result;
        try {
            RequireMainMenuOffline(req.Command); // again under the lock
            if (SaveSnapshotPolicy.CheckRestoreMap(targets, from, HiddenSlots.Active(_plugin.Ssmp), out _) is { } again) throw new HarnessException("bad_args", again);
            result = DoRestore(f, name!, pairs, dry, moveExtra);
        } finally {
            lockFs?.Dispose();
        }

        if (!dry) ClearSlotCaches();
        req.Result = result;
        _plugin.Events.AddState("save.restore-snapshot", new JObject { ["name"] = name, ["slots"] = result["slots"], ["fromSlots"] = result["fromSlots"], ["backup"] = result["backup"], ["verified"] = result["verified"] });
    }

    private JObject DoRestore(Folders f, string name, List<(int From, int To)> pairs, bool dry, bool moveExtra) {
        var slots = pairs.Select(p => p.To).ToList();
        var snapDir = Dir(f.Root, "snapshots", name);
        var manifestPath = Path.Combine(snapDir, "manifest.json");
        if (!File.Exists(manifestPath)) throw new HarnessException("snapshot_not_found", $"no snapshot '{name}' in {Path.Combine(f.Root, "snapshots")} (save/snapshots lists them)");
        JObject manifest;
        try {
            manifest = JObject.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        } catch (Exception e) {
            throw new HarnessException("snapshot_corrupt", $"manifest of '{name}' is unreadable: {e.Message}");
        }

        var slotObj = manifest["slots"] as JObject ?? throw new HarnessException("snapshot_corrupt", $"manifest of '{name}' has no slots");
        var sources = pairs.Select(p => p.From).Distinct().ToList();
        var inSnapshot = sources.Where(s => slotObj[s.ToString()] is JArray).ToList();
        var recordedEmpty = (manifest["emptySlots"] as JArray)?.Select(t => (int) t).ToList() ?? new List<int>();
        var missing = SaveSnapshotPolicy.RestoreMissingSlots(sources, inSnapshot, recordedEmpty, moveExtra);
        if (missing.Count > 0)
            throw new HarnessException("slot_not_in_snapshot", $"snapshot '{name}' holds no slot {string.Join(",", missing)} (it holds {string.Join(",", slotObj.Properties().Select(p => p.Name))}" +
                $"{(recordedEmpty.Count > 0 ? "; it recorded slot " + string.Join(",", recordedEmpty) + " as empty: restore that with moveExtra=true" : "")}); nothing was changed");

        // 1. verify the snapshot files (sha256 before): nothing is written when one is damaged or the manifest names something that is not a slot file
        var filesDir = Path.Combine(snapDir, "files");
        var plan = new List<(int Slot, string Rel, string Source, byte[] Bytes, string Sha, string Target)>();
        foreach (var (source0, slot) in pairs) {
            if (slotObj[source0.ToString()] is not JArray slotFiles) continue; // recorded as empty (moveExtra): nothing to write back
            foreach (var entry in slotFiles.OfType<JObject>()) {
                var rel = (string?) entry["path"] ?? "";
                var sha = (string?) entry["sha256"] ?? "";
                if (!SaveSnapshotPolicy.IsSlotFile(source0, rel)) throw new HarnessException("snapshot_corrupt", $"manifest of '{name}' lists '{rel}' for slot {source0}, which is not a file of that slot");
                var targetRel = SaveSnapshotPolicy.MapSlotFile(rel, source0, slot);
                var err = SaveSnapshotPolicy.ResolveInside(filesDir, rel, out var source) ?? SaveSnapshotPolicy.ResolveInside(f.Mp, targetRel, out var target0);
                if (err != null) throw new HarnessException("snapshot_corrupt", err);
                SaveSnapshotPolicy.ResolveInside(f.Mp, targetRel, out var target);
                if (!File.Exists(source)) throw new HarnessException("snapshot_corrupt", $"snapshot file {source} is missing");
                var bytes = File.ReadAllBytes(source);
                if (Sha(bytes) != sha) throw new HarnessException("snapshot_corrupt", $"snapshot file {rel} does not match its recorded sha256: the snapshot is damaged, nothing was changed");
                plan.Add((slot, targetRel, source, bytes, sha, target));
            }
        }

        // files of those slots that exist now but not in the snapshot stay in place (they are in the pre-restore backup)
        var planned = new HashSet<string>(plan.Select(p => p.Rel), StringComparer.Ordinal);
        var leftInPlace = new JArray();
        foreach (var slot in slots) foreach (var (rel, _) in SlotFiles(f.Mp, slot)) if (!planned.Contains(rel)) leftInPlace.Add(rel);

        var extraRels = new List<(int Slot, string Rel, string Full)>();
        if (moveExtra) {
            foreach (var slot in slots) foreach (var (rel, full) in SlotFiles(f.Mp, slot)) if (!planned.Contains(rel)) extraRels.Add((slot, rel, full));
            leftInPlace = new JArray(); // moved away below (or listed by a dry run), not left
        }

        var result = new JObject { ["name"] = name, ["slots"] = new JArray(slots), ["fromSlots"] = new JArray(pairs.Select(p => p.From)), ["dryRun"] = dry, ["leftInPlace"] = leftInPlace, ["snapshotDir"] = snapDir, ["moveExtra"] = moveExtra };
        if (dry) {
            if (moveExtra) result["wouldMoveAway"] = new JArray(extraRels.Select(x => (object) x.Rel).ToArray());
            result["files"] = new JArray(plan.Select(p => new JObject { ["slot"] = p.Slot, ["path"] = p.Rel, ["sha256Snapshot"] = p.Sha, ["exists"] = File.Exists(p.Target) }));
            result["verified"] = true;
            return result;
        }

        // 2. pre-restore backup of the current files of those slots (a normal snapshot), verified like any snapshot
        var backupName = SaveSnapshotPolicy.PreRestoreName(DateTime.UtcNow, name);
        JObject? backup = null;
        if (slots.Any(s => SlotFiles(f.Mp, s).Count > 0)) backup = TakeSnapshot(f, backupName, slots, false, false, "pre-restore", name);
        result["backup"] = backup == null ? null : backupName;
        result["backupDir"] = backup?["dir"];

        // 3. write atomically, verify after
        var files = new JArray();
        var done = 0;
        try {
            foreach (var p in plan) {
                string? before = File.Exists(p.Target) ? Sha(ReadShared(p.Target)) : null;
                var after = WriteAtomic(p.Target, p.Bytes, p.Sha);
                var ok = after == p.Sha;
                files.Add(new JObject { ["slot"] = p.Slot, ["path"] = p.Rel, ["sha256Snapshot"] = p.Sha, ["sha256Before"] = before, ["sha256After"] = after, ["ok"] = ok });
                done++;
                if (!ok) throw new IOException($"{p.Rel}: sha256 after writing ({after}) differs from the snapshot ({p.Sha})");
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            throw new HarnessException("restore_failed", $"restoring '{name}' stopped after {done} of {plan.Count} file(s): {e.Message}. The files before it were replaced; the pre-restore backup '{(backup == null ? "(none: the slots were empty)" : backupName)}' holds the previous state (save/restore-snapshot with that name and the same slots puts it back).",
                new JObject { ["done"] = done, ["total"] = plan.Count, ["backup"] = backup == null ? null : backupName, ["files"] = files });
        }

        result["files"] = files;
        result["verified"] = files.All(x => (bool?) x["ok"] == true);
        result["restored"] = done;
        if (moveExtra) {
            // files the snapshot does not have (a new game's files in the slot): moved, not deleted; they are also in the pre-restore backup
            var extraDir = Dir(f.Root, "replaced", SaveSnapshotPolicy.ExtraName(DateTime.UtcNow, name));
            var movedExtra = new JArray();
            try {
                foreach (var slot in slots) {
                    var mine = extraRels.Where(x => x.Slot == slot).Select(x => (x.Rel, x.Full)).ToList();
                    if (mine.Count == 0) continue;
                    foreach (var m in SlotFileOps.MoveAway(SlotFileOps.MoveOrder(slot, mine), Path.Combine(extraDir, "files"))) movedExtra.Add(new JObject { ["slot"] = slot, ["path"] = m.Rel, ["sha256"] = m.Sha256 });
                }
            } catch (IOException e) {
                throw new HarnessException("restore_failed", $"the snapshot files were restored, but moving the extra files away failed: {e.Message}; the pre-restore backup '{(backup == null ? "(none)" : backupName)}' holds them", new JObject { ["files"] = files, ["movedExtra"] = movedExtra });
            }

            result["movedExtra"] = movedExtra;
            result["extraDir"] = movedExtra.Count > 0 ? extraDir : null;
        }

        return result;
    }

    // Empty slots ---------------------------------------------------------------------------------------------------------------------

    private IEnumerator EmptySlot(CommandRequest req) {
        var slotErr = SaveSnapshotPolicy.CheckEmptySlots(req.Args["slots"] == null || req.Args["slots"]!.Type == JTokenType.Null ? null : ParseSlots(req.Args["slots"]), req.Bool("allowSlot1") ?? false, out var slots, HiddenSlots.Active(_plugin.Ssmp));
        if (slotErr != null) throw new HarnessException("bad_args", slotErr);
        var dry = req.Bool("dryRun") ?? false;
        var f = ResolveFolders(req.Command, true);
        RequireMainMenuOffline(req.Command);
        FileStream? lockFs = null;
        yield return AcquireLock(f.Root, req, fs => lockFs = fs);
        JObject result;
        try {
            RequireMainMenuOffline(req.Command); // again under the lock
            result = DoEmpty(f, slots, dry);
        } finally {
            lockFs?.Dispose();
        }

        if (!dry) ClearSlotCaches();
        req.Result = result;
        if (!dry) _plugin.Events.AddState("save.empty-slot", new JObject { ["slots"] = result["emptiedSlots"], ["snapshot"] = result["snapshot"], ["movedTo"] = result["movedTo"] });
    }

    private JObject DoEmpty(Folders f, List<int> slots, bool dry) {
        var perSlot = slots.ToDictionary(s => s, s => SlotFiles(f.Mp, s));
        var withFiles = slots.Where(s => perSlot[s].Count > 0).ToList();
        var result = new JObject { ["slots"] = new JArray(slots), ["dryRun"] = dry, ["alreadyEmpty"] = new JArray(slots.Where(s => perSlot[s].Count == 0).Cast<object>().ToArray()) };
        var listing = new JObject();
        foreach (var s in withFiles) listing[s.ToString()] = new JArray(perSlot[s].Select(x => (object) x.Rel).ToArray());
        result["slotFiles"] = listing;
        if (withFiles.Count == 0 || dry) {
            result["emptiedSlots"] = new JArray();
            return result;
        }

        var now = DateTime.UtcNow;
        // 1. a verified snapshot first (every file read twice, copied, copy hash-checked); a failure here changes nothing
        var snapName = SaveSnapshotPolicy.PreEmptyName(now, withFiles);
        var snap = TakeSnapshot(f, snapName, withFiles, false, false, "pre-empty", null);
        result["snapshot"] = snapName;
        result["snapshotDir"] = snap["dir"];
        // 2. move the files away (primary file last), sha256 checked after each move
        var dest = Dir(f.Root, "replaced", SaveSnapshotPolicy.EmptiedName(now, withFiles));
        var filesDir = Path.Combine(dest, "files");
        var movedJson = new JObject();
        var emptied = new JArray();
        try {
            foreach (var slot in withFiles) {
                var list = new JArray();
                foreach (var m in SlotFileOps.MoveAway(SlotFileOps.MoveOrder(slot, perSlot[slot]), filesDir)) list.Add(new JObject { ["path"] = m.Rel, ["sha256"] = m.Sha256 });
                movedJson[slot.ToString()] = list;
                emptied.Add(slot);
            }
        } catch (IOException e) {
            throw new HarnessException("empty_failed", $"emptying stopped: {e.Message}. Slots finished: {emptied.ToString(Newtonsoft.Json.Formatting.None)}. Every file is either still in place or in {dest}; the verified snapshot '{snapName}' holds the whole state " +
                $"(save/restore-snapshot name={snapName} slots=[{string.Join(",", withFiles)}] moveExtra=true puts it back).", new JObject { ["snapshot"] = snapName, ["movedTo"] = dest, ["moved"] = movedJson });
        } finally {
            if (movedJson.Count > 0 || Directory.Exists(filesDir)) WriteEmptiedManifest(dest, withFiles, movedJson, snapName);
        }

        result["movedTo"] = dest;
        result["slots"] = movedJson;
        result["emptiedSlots"] = emptied;
        return result;
    }

    private void WriteEmptiedManifest(string dest, List<int> slots, JObject moved, string snapName) {
        try {
            var manifest = new JObject {
                ["format"] = 1, ["name"] = Path.GetFileName(dest), ["createdUtc"] = DateTime.UtcNow.ToString("o"), ["reason"] = "emptied", ["of"] = snapName,
                ["instance"] = _plugin.Link?.InstanceName, ["machine"] = Environment.MachineName, ["slots"] = moved, ["emptySlots"] = new JArray()
            };
            File.WriteAllBytes(Path.Combine(dest, "manifest.json"), new UTF8Encoding(false).GetBytes(manifest.ToString(Newtonsoft.Json.Formatting.Indented)));
        } catch (Exception) {
            // informational; the files and the snapshot are what matters
        }
    }

    // List ----------------------------------------------------------------------------------------------------------------------------

    private JToken List(CommandRequest req) {
        var f = ResolveFolders(req.Command, false);
        var result = new JObject { ["root"] = f.Root };
        JArray Read(string kind) {
            var arr = new JArray();
            var dir = Path.Combine(f.Root, kind);
            if (!Directory.Exists(dir)) return arr;
            foreach (var d in Directory.GetDirectories(dir).OrderBy(x => x, StringComparer.Ordinal)) {
                var entry = new JObject { ["name"] = Path.GetFileName(d) };
                try {
                    var m = JObject.Parse(File.ReadAllText(Path.Combine(d, "manifest.json"), Encoding.UTF8));
                    entry["createdUtc"] = m["createdUtc"];
                    entry["reason"] = m["reason"];
                    entry["of"] = m["of"];
                    var slots = m["slots"] as JObject;
                    entry["slots"] = new JArray(slots?.Properties().Select(p => int.Parse(p.Name)) ?? Enumerable.Empty<int>());
                    entry["files"] = slots?.Properties().Sum(p => ((JArray) p.Value).Count) ?? 0;
                    entry["bytes"] = slots?.Properties().Sum(p => ((JArray) p.Value).Sum(x => (long?) x["size"] ?? 0)) ?? 0;
                } catch (Exception e) {
                    entry["error"] = e.Message;
                }

                arr.Add(entry);
            }

            return arr;
        }

        result["snapshots"] = Read("snapshots");
        result["replaced"] = Read("replaced");
        return result;
    }
}
