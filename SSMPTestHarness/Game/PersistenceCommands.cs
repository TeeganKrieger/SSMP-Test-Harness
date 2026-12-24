using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// Read/write save state in memory: PlayerData fields and SceneData persistent bools/ints (boss arenas are often
/// gated by those). Nothing is written to disk here; the game saves its in-memory state normally into the active
/// slot. Writes are refused unless SSMP's separate multiplayer save folder is active (so the user's normal saves are
/// never touched), or allowDefaultSaves=true is passed (DANGEROUS: changes end up in the normal single-player save).
///
/// From the game (build 1.1.33404): PlayerData keeps its state in public instance fields; GetBool/SetBool,
/// GetInt/SetInt, GetFloat/SetFloat, GetString/SetString access them by name (reflection or the field-access
/// optimisers). SceneData.instance.PersistentBools / PersistentInts are PersistentItemDataCollection&lt;T&gt; keyed by
/// (SceneName, ID) with TryGetValue/SetValue/Mutate; PersistentBoolItem objects read them when a scene loads.
/// </summary>
internal sealed class PersistenceCommands {
    private const int MaxEntries = 1000;

    /// <summary>diff snapshots by name: PlayerData simple fields, and SceneData items ("scene|id|type" keys).</summary>
    private static readonly Dictionary<string, Dictionary<string, JToken?>> PdSnapshots = new();
    private static readonly Dictionary<string, Dictionary<string, JToken?>> SdSnapshots = new();

    /// <summary>Undo log of this game session: every playerdata/set and scenedata/set records the old value.</summary>
    private sealed class UndoEntry {
        public int Index;
        public string Kind = ""; // "pd" | "bool" | "int" | "tool" | "crest"
        public string Scene = "";
        public string Name = "";
        public JToken? Old; // null with Created: the SceneData item did not exist
        public bool Created;
        public JToken? New;
    }

    private static readonly List<UndoEntry> UndoLog = new();
    private static int _undoCounter;
    /// <summary>Undo log position per mark (diff=snapshot names and undo/mark).</summary>
    private static readonly Dictionary<string, int> Marks = new();

    private static void LogUndo(string kind, string scene, string name, JToken? old, bool created, JToken? @new) =>
        UndoLog.Add(new UndoEntry { Index = ++_undoCounter, Kind = kind, Scene = scene, Name = name, Old = old, Created = created, New = @new });
    /// <summary>Logs a tools/unlock change (Old/New = {isUnlocked,isHidden,amountLeft,hasBeenSeen,hasBeenSelected}); playerdata/undo restores it.</summary>
    internal static void RecordToolChange(string toolName, JToken? oldData, JToken? newData) => LogUndo("tool", "", toolName, oldData, false, newData);

    /// <summary>Logs a crest/equip change (Old = {crest, previousCrest, temp} before, New = {crest}); playerdata/undo equips the old crest again.</summary>
    internal static void RecordCrestChange(string crestId, JToken oldData, JToken newData) => LogUndo("crest", "", crestId, oldData, false, newData);

    /// <summary>Logs a quest entry change (quest/set, quest/restore); playerdata/undo writes the old entry back.</summary>
    internal static void RecordQuestChange(string questName, JToken oldData, JToken newData) => LogUndo("quest", "", questName, oldData, false, newData);

    private readonly HarnessPlugin _plugin;

    public PersistenceCommands(HarnessPlugin plugin) {
        _plugin = plugin;
    }

    public void Register(CommandDispatcher d) {
        d.RegisterSync("playerdata/get",
            "PlayerData field values. Args: names? [..] (exact), match? (regex, case-insensitive, e.g. \"^defeated|Defeated\"; a pattern with * or ? that is not a valid regex, e.g. \"*irate*\", is read as a glob) or glob=PATTERN, " +
            "type? bool|int|float|string, enumNumbers=true (enum fields as numbers, their members in result.enums). Lists/complex values are summarised. Without names/match: all bool/int/float/string fields. " +
            "diff=snapshot stores all simple fields (name: snapshot=default); diff=changes lists fields changed since then " +
            "({name: {before, after}}, match/type filter apply); diff=values returns the snapshot ORIGINAL values (values; value when one field matches).",
            PlayerDataGet);
        d.RegisterSync("playerdata/set",
            "Set PlayerData fields in memory (bool/int/float/string via SetBool/SetInt/SetFloat/SetString). Args: values {name: value}, " +
            "allowDefaultSaves=false. Refused unless SSMP's multiplayer save folder is active; allowDefaultSaves=true is DANGEROUS " +
            "(the next save writes the change into the normal save slot).",
            PlayerDataSet);
        d.RegisterSync("playerdata/named",
            "Every named list of PlayerData (Collectables, Relics, Tools, QuestCompletionData, journal ...): lists {field: {name: entry}}.", NamedGet);
        d.RegisterSync("playerdata/named-set",
            "Write one entry of a PlayerData named list in memory. Args: field, name, data (the entry as playerdata/named shows it; null removes it), allowDefaultSaves=false " +
            "(same safety rule as playerdata/set; not in the undo log).", NamedSet);
        d.RegisterSync("scenedata/get",
            "SceneData persistent bools/ints. Args: scene? (default: current scene; \"*\" = all scenes), match? (regex on the item id), id? (exact id; result.value = its value), " +
            "type? bool|int. Every item reports semiPersistent (IsSemiPersistent: such items are dropped from the save file); id= also result.semiPersistent. " +
            "diff=snapshot / diff=changes as for playerdata/get (over all scenes; scene/match filter the changes).",
            SceneDataGet);
        d.RegisterSync("scenedata/set",
            "Set SceneData persistent items in memory. Args: scene? (default current), values {id: bool|int}, allowDefaultSaves=false " +
            "(same safety rule as playerdata/set), live=true (also reset the LOADED items of those ids, see result.live: needed because they write " +
            "their old value back to SceneData when the scene is left), semiPersistent? (bool: set the item's IsSemiPersistent flag too; per id also as values {id: {value, semiPersistent}}; " +
            "without it the flag is left as it is, a new item gets false). result.changed reports the flag before/after. Objects read these when the scene loads: reload the scene to see the effect.",
            SceneDataSet);
        d.RegisterSync("scenedata/list-candidates",
            "Persistent items of the loaded scene(s) with their owners: every PersistentBoolItem / PersistentIntItem " +
            "(id, scene, savedId/savedScene = what the game saves it under, semiPersistent, type, current value, value stored in SceneData, owner path, position, component types of the " +
            "owner such as Breakable/Lever/CollectableItemPickup, FSM names, activation=hit|song|null: song = needolin/song marker, not hit-activatable). Pick a key + position for world-sync-check. " +
            "Args: scene? (default all loaded), match? (regex on id).",
            ListCandidates);
        d.RegisterSync("playerdata/restore",
            "Set every PlayerData field that differs from a diff snapshot back to its snapshot value (through playerdata/set, so " +
            "it is in the undo log). Args: snapshot (required), ignore? (regex of field names to leave alone; default: counters/position/" +
            "health/silk/geo/time noise), match? (only these), dryRun=false. Result: snapshot (name), lines (what was/would be reset), " +
            "restored, ignored. not_found if the snapshot does not exist.",
            PlayerDataRestore);
        d.RegisterSync("scenedata/restore",
            "Set every SceneData persistent item that differs from a diff snapshot back to its snapshot value (through scenedata/set, " +
            "undo log). Items created after the snapshot are reported, not removed. Args: snapshot (required), scene? (default current; " +
            "\"*\" = all), match? (item id regex), dryRun=false. not_found if the snapshot does not exist.",
            SceneDataRestore);
        d.RegisterSync("playerdata/undo",
            "Revert playerdata/set and scenedata/set changes of this game session (newest first; SceneData items the " +
            "sets created are removed). Args: snapshot=NAME (changes after that diff snapshot / undo/mark) | all=true, " +
            "dryRun=false, allowDefaultSaves=false (same guard as the sets). Also lists the undo log.",
            Undo);
        d.RegisterSync("save/read",
            "READ-ONLY: decode a save slot file of SSMP's MULTIPLAYER save folder (user<slot>.dat; refused if the multiplayer folder is " +
            "unknown or is the default folder; never writes, never touches game state) the way the game does (GameManager.GetJsonForSaveBytesStatic + " +
            "SaveDataUtility.DeserializeSaveData<SaveGameData>) and return values from it. Args: slot (required, 0..9), names? [PlayerData fields] (simple " +
            "fields as values; absent in the file = the game's default), enumNumbers? (as for playerdata/get), match? (regex on PlayerData field names, simple fields), scenes? [scene names] and " +
            "ids? [item ids] (SceneData persistent bools/ints of those scenes; items missing from the file are listed in missingItems for ids given as 'Scene|id'). " +
            "Result: exists, file, size, mtimeUtc, sha256, values, items {'Scene|id': value; the last type wins}, itemsTyped {'Scene|id|bool' / 'Scene|id|int': value}, counts; at most 1500 entries (truncated=true). " +
            "Older copies (slot 1..4, hidden 5..8 while the multiplayer folder is active; no other path input): file=NAME (a file of that slot: user<N>.dat.bak*, user<N>_<version>.dat, Restore_Points<N>/[NODEL]restoreData<M>.dat; default user<N>.dat), snapshot=NAME (the same file from a harness snapshot, sha256 checked against its manifest), " +
            "list=true (the slot's files with size and mtimeUtc, from the multiplayer folder or the snapshot instead of decoding), dump=true (ALL PlayerData fields in playerData and every persistent scene item of EVERY scene in sceneItems {scene: {'id|bool': v}}, no 1500 limit; for the save-diff flow). " +
            "Restore points / version backups wrap the save (RestorePointFileWrapper.data -> RestorePointData.saveGameData): unwrapped automatically, result.layers says how.",
            SaveRead);
        d.RegisterSync("undo/mark", "Mark the current undo log position. Args: name.", req => {
            var name = req.RequireStr("name");
            Marks[name] = _undoCounter;
            ReflectCommands.MarkPosition(name);
            return new JObject { ["mark"] = name, ["position"] = _undoCounter, ["entries"] = UndoLog.Count };
        });
    }


    private const int SaveReadMax = 1500;

    private JToken SaveRead(CommandRequest req) {
        var slot = req.Int("slot") ?? throw new HarnessException("bad_args", "save/read needs slot");
        if (slot < 0 || slot > 9) throw new HarnessException("bad_args", "slot must be 0..9");
        var info = _plugin.Ssmp.SaveInfo();
        var mp = (string?) info["multiplayerSaveDir"];
        if (string.IsNullOrEmpty(mp)) throw new HarnessException(SaveGuard.Code, "save/read refused: SSMP's multiplayer save folder is unknown (it only ever reads that folder)", info);
        var mpFull = System.IO.Path.GetFullPath(mp!).TrimEnd('\\', '/');
        string? defDir = null;
        // saveDirPath is swapped to the multiplayer folder while connected: use SSMP's unswapped default dir instead.
        defDir = (string?) info["defaultSaveDir"];
        if (defDir != null && string.Equals(System.IO.Path.GetFullPath(defDir).TrimEnd('\\', '/'), mpFull, StringComparison.OrdinalIgnoreCase))
            throw new HarnessException(SaveGuard.Code, "save/read refused: the multiplayer save folder equals the default save folder", info);
        var fileArg = req.Str("file");
        var snapName = req.Str("snapshot");
        var list = req.Bool("list") ?? false;
        var dump = req.Bool("dump") ?? false;
        string file;
        var result = new JObject { ["slot"] = slot };
        JObject? manifest = null;
        string? snapFilesDir = null;
        if (fileArg != null || snapName != null || list) {
            var hidden = HiddenSlots.Active(_plugin.Ssmp);
            if (SSMPTestHarness.Shared.SaveSnapshotPolicy.CheckSlot(slot, hidden) is { } slotErr) throw new HarnessException("bad_args", "file / snapshot / list: " + slotErr);
            var baseDir = mpFull;
            if (snapName != null) {
                var nameErr = SSMPTestHarness.Shared.SaveSnapshotPolicy.CheckName(snapName);
                if (nameErr != null) throw new HarnessException("bad_args", nameErr);
                var folders = new SaveSnapshotCommands(_plugin).ResolveFolders("save/read", false);
                var snapDir = SaveSnapshotCommands.Dir(folders.Root, "snapshots", snapName);
                var manifestPath = System.IO.Path.Combine(snapDir, "manifest.json");
                if (!System.IO.File.Exists(manifestPath)) throw new HarnessException("snapshot_not_found", $"no snapshot '{snapName}' (save/snapshots lists them)");
                try { manifest = JObject.Parse(System.IO.File.ReadAllText(manifestPath, System.Text.Encoding.UTF8)); }
                catch (Exception e) { throw new HarnessException("snapshot_corrupt", $"manifest of '{snapName}' is unreadable: {e.Message}"); }
                snapFilesDir = System.IO.Path.Combine(snapDir, "files");
                baseDir = snapFilesDir;
                result["snapshot"] = snapName;
            }

            if (list) {
                var files = new JArray();
                if (manifest != null) {
                    foreach (var f in (manifest["slots"]?[slot.ToString()] as JArray) ?? new JArray())
                        files.Add(new JObject { ["path"] = f["path"], ["size"] = f["size"], ["sha256"] = f["sha256"] });
                    result["createdUtc"] = manifest["createdUtc"];
                } else {
                    foreach (var (rel, full) in SaveSnapshotCommands.SlotFiles(mpFull, slot)) {
                        var fi0 = new System.IO.FileInfo(full);
                        files.Add(new JObject { ["path"] = rel, ["size"] = fi0.Length, ["mtimeUtc"] = fi0.LastWriteTimeUtc.ToString("o") });
                    }
                }

                result["files"] = files;
                result["count"] = files.Count;
                return result;
            }

            var pathErr = SSMPTestHarness.Shared.SaveSnapshotPolicy.ResolveSlotFile(baseDir, slot, fileArg, out var relName, out var resolved, hidden);
            if (pathErr != null) throw new HarnessException("bad_args", "save/read: " + pathErr);
            if (manifest != null && !((manifest["slots"]?[slot.ToString()] as JArray) ?? new JArray()).Any(f => (string?) f["path"] == relName))
                throw new HarnessException("not_found", $"snapshot '{snapName}' holds no file '{relName}' for slot {slot} (list=true snapshot=... shows them)");
            file = System.IO.Path.GetFullPath(resolved);
            result["path"] = relName;
        } else {
            file = System.IO.Path.GetFullPath(System.IO.Path.Combine(mpFull, slot == 0 ? "user.dat" : $"user{slot}.dat"));
            if (!string.Equals(System.IO.Path.GetDirectoryName(file), mpFull, StringComparison.OrdinalIgnoreCase)) throw new HarnessException("bad_args", "path escapes the multiplayer folder");
        }

        result["file"] = file;
        if (!System.IO.File.Exists(file)) { result["exists"] = false; return result; }
        byte[] bytes;
        System.IO.FileInfo fi;
        try {
            fi = new System.IO.FileInfo(file);
            using var fs = new System.IO.FileStream(file, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
            using var ms = new System.IO.MemoryStream();
            fs.CopyTo(ms);
            bytes = ms.ToArray();
        } catch (Exception e) {
            throw new HarnessException("io_error", "save/read: " + e.Message);
        }

        result["exists"] = true;
        result["size"] = bytes.Length;
        result["mtimeUtc"] = fi.LastWriteTimeUtc.ToString("o");
        result["sha256"] = SSMPTestHarness.Shared.SaveSnapshotPolicy.Sha256Hex(bytes);
        if (manifest != null) {
            var want = (string?) ((manifest["slots"]?[slot.ToString()] as JArray) ?? new JArray()).FirstOrDefault(f => (string?) f["path"] == (string?) result["path"])?["sha256"];
            result["snapshotShaOk"] = want == (string?) result["sha256"];
            if (want != (string?) result["sha256"]) throw new HarnessException("snapshot_corrupt", $"snapshot '{snapName}': {result["path"]} does not match its manifest sha256");
        }

        SaveGameData data;
        try {
            data = DecodeSaveBytes(bytes, out var layers);
            result["layers"] = layers;
        } catch (Exception e) {
            throw new HarnessException("decode_error", $"save/read: could not decode {file}: {e.GetType().Name}: {e.Message}");
        }

        var pd = data?.playerData;
        var sd = data?.sceneData;
        if (dump) return SaveDump(result, pd, sd);
        var total = 0;
        var truncated = false;
        var values = new JObject();
        var enumMembers = req.Bool("enumNumbers") == true ? new JObject() : null;
        if (pd != null) {
            var fields = pd.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance);
            var names = (req.Args["names"] as JArray)?.Select(n => (string?) n).OfType<string>().ToList();
            var missing = new JArray();
            if (names != null) {
                foreach (var n in names) {
                    var f = fields.FirstOrDefault(x => x.Name == n);
                    if (f == null) missing.Add(n);
                    else values[n] = Value(f, pd, enumMembers);
                }
            }

            if (req.Str("match") is { } m) {
                var rx = SSMPTestHarness.Shared.MatchPattern.Make(m);
                foreach (var f in fields.OrderBy(x => x.Name, StringComparer.Ordinal)) {
                    if (TypeName(f.FieldType) == null || !rx.IsMatch(f.Name)) continue;
                    if (total >= SaveReadMax) { truncated = true; break; }
                    values[f.Name] = Value(f, pd, enumMembers);
                    total++;
                }
            }

            if (missing.Count > 0) result["unknown"] = missing;
        }

        var items = new JObject();
        var itemsTyped = new JObject();
        var scenes = (req.Args["scenes"] as JArray)?.Select(n => (string?) n).OfType<string>().ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>();
        var ids = (req.Args["ids"] as JArray)?.Select(n => (string?) n).OfType<string>().ToList();
        // ids given as "Scene|id" also select their scene
        if (ids != null) foreach (var i in ids) if (i.Contains('|')) scenes.Add(i.Split('|', 2)[0]);
        var idSet = ids?.Select(i => i.Contains('|') ? i.Split('|', 2)[1] : i).ToHashSet(StringComparer.Ordinal);
        var counts = new JObject();
        void Add<T>(PersistentItemData<T> item, string tn) {
            if (item == null) return;
            counts[tn] = (int?) counts[tn] + 1 ?? 1;
            if (!scenes.Contains(item.SceneName ?? "")) return;
            if (idSet != null && !idSet.Contains(item.ID ?? "")) return;
            if (total >= SaveReadMax) { truncated = true; return; }
            items[$"{item.SceneName}|{item.ID}"] = JToken.FromObject(item.Value!);
            itemsTyped[$"{item.SceneName}|{item.ID}|{tn}"] = JToken.FromObject(item.Value!); // a scene can hold a bool and an int item of the same id
            total++;
        }

        sd?.PersistentBools?.Mutate(i => Add(i, "bool"));
        sd?.PersistentInts?.Mutate(i => Add(i, "int"));
        if (ids != null) {
            var missingItems = new JArray(ids.Where(i => i.Contains('|') && items[i] == null));
            if (missingItems.Count > 0) result["missingItems"] = missingItems;
        }

        result["values"] = values;
        result["items"] = items;
        result["itemsTyped"] = itemsTyped;
        result["counts"] = counts;
        if (truncated) result["truncated"] = true;
        return result;
    }

    /// <summary>
    /// Decodes a slot file the way the game does and unwraps what older copies wrap the save in: a restore point file is a RestorePointFileWrapper (data = the encoded bytes of a
    /// RestorePointData), a version backup / restore point holds a RestorePointData (saveGameData = the save); user{N}.dat and .bak hold the SaveGameData itself.
    /// </summary>
    private static SaveGameData DecodeSaveBytes(byte[] bytes, out string layers) {
        var steps = new List<string>();
        var tok = JToken.Parse(GameManager.GetJsonForSaveBytesStatic(bytes));
        for (var depth = 0; depth < 5; depth++) {
            if (tok is not JObject o) throw new InvalidOperationException("decoded save is not a JSON object");
            if (o["playerData"] != null) {
                layers = string.Join(">", steps.Concat(new[] { "saveGameData" }));
                return SaveDataUtility.DeserializeSaveData<SaveGameData>(o.ToString(Newtonsoft.Json.Formatting.None));
            }

            if (o["saveGameData"] is JObject inner) { steps.Add("restorePointData"); tok = inner; continue; }
            if (o["data"] is { } d && (d.Type == JTokenType.String || d.Type == JTokenType.Array)) {
                var raw = d.Type == JTokenType.String ? Convert.FromBase64String((string) d!) : d.Select(x => (byte) (int) x).ToArray();
                steps.Add("restorePointFileWrapper");
                tok = JToken.Parse(GameManager.GetJsonForSaveBytesStatic(raw));
                continue;
            }

            throw new InvalidOperationException("unknown save layout (keys: " + string.Join(",", o.Properties().Select(p => p.Name).Take(8)) + ")");
        }

        throw new InvalidOperationException("save wrapped too deeply");
    }

    /// <summary>dump=true: every PlayerData field and every persistent scene item of every scene in the file (no limit, no scene list).</summary>
    private static JToken SaveDump(JObject result, PlayerData? pd, SceneData? sd) {
        var values = new JObject();
        if (pd != null) {
            foreach (var f in pd.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).OrderBy(x => x.Name, StringComparer.Ordinal)) {
                try { values[f.Name] = Summarise(f.GetValue(pd)); } catch (Exception) { /* unreadable field: skipped */ }
            }
        }

        var scenes = new JObject();
        var n = 0;
        void Add<T>(PersistentItemData<T> item, string tn) {
            if (item == null) return;
            var sc = item.SceneName ?? "";
            if (scenes[sc] is not JObject so) scenes[sc] = so = new JObject();
            so[$"{item.ID}|{tn}"] = JToken.FromObject(item.Value!);
            n++;
        }

        sd?.PersistentBools?.Mutate(i => Add(i, "bool"));
        sd?.PersistentInts?.Mutate(i => Add(i, "int"));
        result["playerData"] = values;
        result["sceneItems"] = scenes;
        result["counts"] = new JObject { ["playerData"] = values.Count, ["scenes"] = scenes.Count, ["sceneItems"] = n };
        return result;
    }

    private const string DefaultPdIgnore = "^(playTime|health|healthBlue|maxHealth.*|silk.*|geo|ShellShards|rosaries|version|.*Pos[XY]?|.*Position.*|respawn.*|.*[Tt]ime|mapZone|date.*|lastSaved.*)$";

    private JToken PlayerDataRestore(CommandRequest req) {
        var pd = RequirePlayerData();
        var name = req.RequireStr("snapshot");
        var dry = req.Bool("dryRun") ?? false;
        var ignore = new Regex(req.Str("ignore") ?? DefaultPdIgnore, RegexOptions.IgnoreCase);
        var only = req.Str("match") is { } m ? SSMPTestHarness.Shared.MatchPattern.Make(m) : null;
        var diff = Diff(new CommandRequest(req.Id, "playerdata/get", new JObject { ["diff"] = "changes", ["snapshot"] = name }, req.TimeoutSeconds),
            PdSnapshots, () => SnapshotPlayerData(pd), k => only == null || only.IsMatch(k))!;
        var values = new JObject();
        var lines = new JArray();
        var ignored = new JArray();
        foreach (var p in ((JObject) diff["changes"]!).Properties()) {
            var before = p.Value["before"];
            var after = p.Value["after"];
            if (before == null || before.Type == JTokenType.Null && TypeName(pd.GetType().GetField(p.Name)?.FieldType ?? typeof(object)) != "string") continue;
            if (ignore.IsMatch(p.Name)) { ignored.Add($"{p.Name}: {after?.ToString(Newtonsoft.Json.Formatting.None)} (was {before.ToString(Newtonsoft.Json.Formatting.None)}) ignored"); continue; }
            values[p.Name] = before.DeepClone();
            lines.Add($"PlayerData.{p.Name}: {after?.ToString(Newtonsoft.Json.Formatting.None)} -> {before.ToString(Newtonsoft.Json.Formatting.None)}{(dry ? " (dry run)" : "")}");
        }

        if (!dry && values.Count > 0) {
            PlayerDataSet(new CommandRequest(req.Id, "playerdata/set",
                new JObject { ["values"] = values, ["allowDefaultSaves"] = req.Bool("allowDefaultSaves") ?? false }, req.TimeoutSeconds));
        }

        _plugin.Log.LogInfo($"[playerdata/restore] {name}: {values.Count} reset, {ignored.Count} ignored{(dry ? " (dry run)" : "")}");
        return new JObject { ["snapshot"] = name, ["restored"] = dry ? 0 : values.Count, ["count"] = values.Count, ["lines"] = lines, ["ignored"] = ignored };
    }

    private JToken SceneDataRestore(CommandRequest req) {
        var sd = SceneData.instance ?? throw new HarnessException("not_in_game", "SceneData.instance is null");
        var name = req.RequireStr("snapshot");
        var dry = req.Bool("dryRun") ?? false;
        var scene = SceneArg(req);
        var idRx = req.Str("match") is { } m ? SSMPTestHarness.Shared.MatchPattern.Make(m) : null;
        var diff = Diff(new CommandRequest(req.Id, "scenedata/get", new JObject { ["diff"] = "changes", ["snapshot"] = name }, req.TimeoutSeconds),
            SdSnapshots, () => SnapshotSceneData(sd), k => {
                var parts = k.Split('|');
                return (scene == "*" || parts[0] == scene) && (idRx == null || idRx.IsMatch(parts[1]));
            })!;
        var perScene = new Dictionary<string, JObject>();
        var lines = new JArray();
        var left = new JArray();
        foreach (var p in ((JObject) diff["changes"]!).Properties()) {
            var parts = p.Name.Split('|');
            var before = p.Value["before"];
            var after = p.Value["after"];
            if (before == null || before.Type == JTokenType.Null) { left.Add($"SceneData {parts[0]}/{parts[1]}: created after the snapshot ({after?.ToString(Newtonsoft.Json.Formatting.None)}), left alone"); continue; }
            if (!perScene.TryGetValue(parts[0], out var vals)) perScene[parts[0]] = vals = new JObject();
            vals[parts[1]] = before.DeepClone();
            lines.Add($"SceneData {parts[0]}/{parts[1]}: {after?.ToString(Newtonsoft.Json.Formatting.None)} -> {before.ToString(Newtonsoft.Json.Formatting.None)}{(dry ? " (dry run)" : "")}");
        }

        if (!dry) {
            foreach (var kv in perScene) {
                SceneDataSet(new CommandRequest(req.Id, "scenedata/set",
                    new JObject { ["scene"] = kv.Key, ["values"] = kv.Value, ["allowDefaultSaves"] = req.Bool("allowDefaultSaves") ?? false }, req.TimeoutSeconds));
            }
        }

        _plugin.Log.LogInfo($"[scenedata/restore] {name}: {lines.Count} reset, {left.Count} left{(dry ? " (dry run)" : "")}");
        return new JObject { ["snapshot"] = name, ["restored"] = dry ? 0 : lines.Count, ["count"] = lines.Count, ["lines"] = lines, ["left"] = left };
    }

    private JToken Undo(CommandRequest req) {
        var all = req.Bool("all") ?? false;
        var snapshot = req.Str("snapshot");
        if (!all && snapshot == null) {
            return new JObject {
                ["log"] = new JArray(UndoLog.Select(Describe)), ["marks"] = JObject.FromObject(Marks),
                ["note"] = "pass snapshot=NAME or all=true to revert"
            };
        }

        var from = 0;
        if (!all && !Marks.TryGetValue(snapshot!, out from)) {
            throw new HarnessException("not_found", $"No snapshot/mark '{snapshot}' (marks: {string.Join(", ", Marks.Keys)})");
        }

        var entries = UndoLog.Where(e => e.Index > from).OrderByDescending(e => e.Index).ToList();
        var dry = req.Bool("dryRun") ?? false;
        if (!dry && entries.Count > 0) RequireWritable(req);
        var pd = PlayerData.instance;
        var sd = SceneData.instance;
        var lines = new JArray();
        foreach (var e in entries) {
            lines.Add(Describe(e) + (dry ? " (dry run)" : ""));
            if (dry) continue;
            switch (e.Kind) {
                case "pd" when pd != null:
                    var f = pd.GetType().GetField(e.Name);
                    switch (f != null ? TypeName(f.FieldType) ?? (f.FieldType.IsEnum ? "enum" : null) : null) {
                        case "enum": SetEnum(pd, e.Name, e.Old!); break;
                        case "bool": pd.SetBool(e.Name, e.Old!.Value<bool>()); break;
                        case "int": pd.SetInt(e.Name, e.Old!.Value<int>()); break;
                        case "float": pd.SetFloat(e.Name, e.Old!.Value<float>()); break;
                        case "string": pd.SetString(e.Name, e.Old?.Type == JTokenType.Null ? null : e.Old?.Value<string>()); break;
                    }

                    break;
                case "tool" when pd != null && e.Old != null:
                    ToolCommands.RestoreToolData(e.Name, e.Old);
                    break;
                case "quest" when pd != null && e.Old != null:
                    QuestCommands.Write(e.Name, e.Old);
                    break;
                case "crest" when pd != null && e.Old != null:
                    ToolCommands.RestoreCrest(e.Old);
                    break;
                case "bool" when sd != null:
                    if (e.Created) sd.PersistentBools.Remove(e.Scene, e.Name);
                    else if (sd.PersistentBools.TryGetValue(e.Scene, e.Name, out var b)) b.Value = e.Old!.Value<bool>();
                    break;
                case "int" when sd != null:
                    if (e.Created) sd.PersistentInts.Remove(e.Scene, e.Name);
                    else if (sd.PersistentInts.TryGetValue(e.Scene, e.Name, out var i)) i.Value = e.Old!.Value<int>();
                    break;
            }
        }

        if (!dry) {
            UndoLog.RemoveAll(e => e.Index > from);
            _plugin.Log.LogInfo($"[playerdata/undo] reverted {entries.Count} change(s){(all ? "" : " since " + snapshot)}");
        }

        return new JObject { ["reverted"] = dry ? 0 : entries.Count, ["lines"] = lines };
    }

    private static string Describe(UndoEntry e) =>
        e.Kind == "pd"
            ? $"#{e.Index} PlayerData.{e.Name}: {e.New?.ToString(Newtonsoft.Json.Formatting.None)} -> {e.Old?.ToString(Newtonsoft.Json.Formatting.None)}"
            : e.Kind == "quest"
                ? $"#{e.Index} Quest {e.Name}: {e.New?.ToString(Newtonsoft.Json.Formatting.None)} -> {e.Old?.ToString(Newtonsoft.Json.Formatting.None)}"
            : e.Kind == "crest"
                ? $"#{e.Index} Crest: {e.New?["crest"]} -> {e.Old?["crest"]}"
            : e.Kind == "tool"
                ? $"#{e.Index} Tool {e.Name}: {e.New?.ToString(Newtonsoft.Json.Formatting.None)} -> {e.Old?.ToString(Newtonsoft.Json.Formatting.None)}"
            : $"#{e.Index} SceneData {e.Scene}/{e.Name} ({e.Kind}): {e.New?.ToString(Newtonsoft.Json.Formatting.None)} -> " +
              (e.Created ? "(removed)" : e.Old?.ToString(Newtonsoft.Json.Formatting.None));

    // Safety ----------------------------------------------------------------------------------------------------------

    private JObject RequireWritable(CommandRequest req) => SaveGuard.Require(_plugin.Ssmp, req, _plugin.Log);

    // PlayerData ------------------------------------------------------------------------------------------------------

    private static PlayerData RequirePlayerData() =>
        PlayerData.instance ?? throw new HarnessException("not_in_game", "PlayerData.instance is null");

    private static string? TypeName(Type t) =>
        t == typeof(bool) ? "bool" : t == typeof(int) ? "int" : t == typeof(float) ? "float" : t == typeof(string) ? "string" : null;

    /// <summary>Enum fields (mapZone) have no PlayerData setter: the field is written directly.</summary>
    private static void SetEnum(PlayerData pd, string name, JToken value) {
        var f = pd.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance)!;
        if (SSMPTestHarness.Shared.EnumText.TryParse(f.FieldType, value.ToString(), out var v)) f.SetValue(pd, v);
    }

    internal static JToken? Summarise(object? v) {
        switch (v) {
            case null: return null;
            case bool or int or float or string: return JToken.FromObject(v);
            case Enum e: return e.ToString();
            case IEnumerable en: return Complex(v, en.Cast<object>().Count());
            default:
                var t = v.GetType();
                if (t.IsPrimitive || t == typeof(decimal)) return JToken.FromObject(v);
                return Complex(v, null);
        }
    }

    /// <summary>Complex PlayerData values (collections, serializable classes) as JSON; collections as {type,count,items (max 200)}.</summary>
    private static JToken Complex(object v, int? count) {
        try {
            var ser = new Newtonsoft.Json.JsonSerializer { ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore, MaxDepth = 6 };
            var tok = JToken.FromObject(v, ser);
            if (count.HasValue || tok is JArray) {
                var n = count ?? ((JArray) tok).Count;
                if (tok is JArray a && a.Count > 200) tok = new JArray(a.Take(200));
                else if (tok is JObject o && o.Count > 200) tok = new JObject(o.Properties().Take(200));
                return new JObject { ["type"] = v.GetType().Name, ["count"] = n, ["items"] = tok };
            }

            // A serializable object holding exactly one list (e.g. DiscoveredLocations {savedData: [...]}): add its length as "count".
            int? listCount = null;
            if (tok is JObject obj) {
                var lists = obj.Properties().Where(p => p.Value is JArray).ToList();
                if (lists.Count == 1 && obj["count"] == null) listCount = ((JArray) lists[0].Value).Count;
            }

            var text = tok.ToString(Newtonsoft.Json.Formatting.None);
            if (text.Length > 4000) return new JObject { ["type"] = v.GetType().Name, ["count"] = listCount, ["json"] = text.Substring(0, 4000) + "...", ["truncated"] = true };
            if (listCount.HasValue) ((JObject) tok)["count"] = listCount.Value;
            return tok;
        } catch (Exception e) {
            var s = v.ToString() ?? "";
            return new JObject { ["type"] = v.GetType().Name, ["count"] = count, ["text"] = s.Length > 120 ? s.Substring(0, 117) + "..." : s, ["serializeError"] = e.GetType().Name };
        }
    }

    private static Dictionary<string, JToken?> SnapshotPlayerData(PlayerData pd) {
        var d = new Dictionary<string, JToken?>();
        foreach (var f in pd.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance)) {
            if (TypeName(f.FieldType) != null) d[f.Name] = Summarise(f.GetValue(pd));
        }

        return d;
    }

    /// <summary>diff=snapshot|changes handling shared by playerdata/get and scenedata/get.</summary>
    private static JObject? Diff(CommandRequest req, Dictionary<string, Dictionary<string, JToken?>> store,
        Func<Dictionary<string, JToken?>> take, Func<string, bool> filter) {
        var mode = req.Str("diff");
        if (mode == null) return null;
        var name = req.Str("snapshot") ?? "default";
        if (mode == "snapshot") {
            store[name] = take();
            Marks[name] = _undoCounter; // playerdata/undo {snapshot: name} reverts sets made after this
            return new JObject { ["snapshot"] = name, ["stored"] = store[name].Count };
        }

        if (mode != "changes" && mode != "values") throw new HarnessException("bad_args", "diff must be snapshot, changes or values");
        if (!store.TryGetValue(name, out var before)) {
            throw new HarnessException("not_found", $"No snapshot '{name}'; call with diff=snapshot first");
        }

        if (mode == "values") {
            // The ORIGINAL values stored in the snapshot (boss-restore puts server flags back to these); value = the only one when one key matches.
            var vals = new JObject();
            foreach (var k in before.Keys.OrderBy(k => k, StringComparer.Ordinal)) if (filter(k)) vals[k] = before[k];
            return new JObject { ["snapshot"] = name, ["count"] = vals.Count, ["values"] = vals, ["value"] = vals.Count == 1 ? vals.Properties().First().Value : null };
        }

        var now = take();
        var changes = new JObject();
        foreach (var k in before.Keys.Union(now.Keys).OrderBy(k => k, StringComparer.Ordinal)) {
            if (!filter(k)) continue;
            before.TryGetValue(k, out var b);
            now.TryGetValue(k, out var a);
            if (!JToken.DeepEquals(b, a)) changes[k] = new JObject { ["before"] = b, ["after"] = a };
        }

        return new JObject { ["snapshot"] = name, ["count"] = changes.Count, ["changes"] = changes };
    }

    /// <summary>A field for a get: with <paramref name="enums"/> (arg enumNumbers) an enum is its number, and its members are listed there.</summary>
    private static JToken? Value(FieldInfo f, PlayerData pd, JObject? enums) {
        var v = f.GetValue(pd);
        if (enums == null || v is not Enum e) return Summarise(v);
        enums[f.Name] = new JArray(Enum.GetValues(f.FieldType).Cast<object>().Select(Convert.ToInt64).Distinct().OrderBy(x => x));
        return Convert.ToInt64(e);
    }

    private JToken PlayerDataGet(CommandRequest req) {
        var pd = RequirePlayerData();
        {
            var dm = req.Str("match");
            var dr = dm != null ? SSMPTestHarness.Shared.MatchPattern.Make(dm) : null;
            var dtype = req.Str("type")?.ToLowerInvariant();
            var diff = Diff(req, PdSnapshots, () => SnapshotPlayerData(pd), k =>
                (dr == null || dr.IsMatch(k)) &&
                (dtype == null || TypeName(pd.GetType().GetField(k)?.FieldType ?? typeof(object)) == dtype));
            if (diff != null) return diff;
        }

        var names = (req.Args["names"] as JArray)?.Select(n => (string?) n).OfType<string>().ToList();
        var match = req.Str("match");
        var regex = match != null ? SSMPTestHarness.Shared.MatchPattern.Make(match) : null;
        var type = req.Str("type")?.ToLowerInvariant();
        var values = new JObject();
        var enums = req.Bool("enumNumbers") == true ? new JObject() : null;
        var missing = new JArray();
        var fields = pd.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance);
        if (names != null) {
            foreach (var n in names) {
                var f = fields.FirstOrDefault(x => x.Name == n);
                if (f == null) missing.Add(n);
                else values[n] = Value(f, pd, enums);
            }
        }

        if (regex != null || names == null) {
            foreach (var f in fields.OrderBy(x => x.Name, StringComparer.Ordinal)) {
                if (values.Count >= MaxEntries) break;
                var tn = TypeName(f.FieldType);
                if (regex == null && tn == null) continue; // without a filter only simple values
                if (type != null && tn != type) continue;
                if (regex != null && !regex.IsMatch(f.Name)) continue;
                values[f.Name] = Value(f, pd, enums);
            }
        }

        var result = new JObject { ["count"] = values.Count, ["values"] = values, ["saveFolder"] = _plugin.Ssmp.SaveInfo()["saveFolder"] };
        if (enums != null) result["enums"] = enums;
        if (missing.Count > 0) result["unknown"] = missing;
        if (values.Count >= MaxEntries) result["truncated"] = true;
        return result;
    }

    private JToken PlayerDataSet(CommandRequest req) {
        var values = req.Args["values"] as JObject ?? throw new HarnessException("bad_args", "playerdata/set needs values {name: value}");
        var pd = RequirePlayerData();
        var info = RequireWritable(req);
        // Validate everything first: all or nothing.
        var plan = values.Properties().Select(p => {
            var f = pd.GetType().GetField(p.Name, BindingFlags.Public | BindingFlags.Instance) ??
                    throw new HarnessException("not_found", $"PlayerData has no public field '{p.Name}'");
            var tn = TypeName(f.FieldType) ?? (f.FieldType.IsEnum ? "enum" : null) ??
                     throw new HarnessException("bad_args", $"PlayerData.{p.Name} is {f.FieldType.Name}; only bool/int/float/string/enum can be set");
            if (tn == "enum" && !SSMPTestHarness.Shared.EnumText.TryParse(f.FieldType, p.Value.ToString(), out _)) {
                throw new HarnessException("bad_args", $"PlayerData.{p.Name}: {p.Value.ToString(Newtonsoft.Json.Formatting.None)} is not a {f.FieldType.Name}");
            }
            return (p.Name, tn, p.Value, before: f.GetValue(pd));
        }).ToList();
        var changed = new JObject();
        foreach (var (name, tn, value, before) in plan) {
            try {
                switch (tn) {
                    case "bool": pd.SetBool(name, value.Value<bool>()); break;
                    case "int": pd.SetInt(name, value.Value<int>()); break;
                    case "float": pd.SetFloat(name, value.Value<float>()); break;
                    case "enum": SetEnum(pd, name, value); break;
                    default: pd.SetString(name, value.Type == JTokenType.Null ? null : value.Value<string>()); break;
                }
            } catch (FormatException) {
                throw new HarnessException("bad_args", $"PlayerData.{name} is {tn}; cannot use {value.ToString(Newtonsoft.Json.Formatting.None)}");
            }

            LogUndo("pd", "", name, Summarise(before), false, value.DeepClone());
            changed[name] = new JObject {
                ["before"] = Summarise(before),
                ["after"] = Summarise(pd.GetType().GetField(name)!.GetValue(pd))
            };
        }

        _plugin.Log.LogInfo($"[playerdata/set] {changed.ToString(Newtonsoft.Json.Formatting.None)}");
        return new JObject { ["changed"] = changed, ["saveFolder"] = info["saveFolder"], ["note"] = "in memory; saved with the game's next save" };
    }

    // Named lists (SerializableNamedList<TData, TContainer>) ------------------------------------------------------------

    private static (System.Type data, System.Type list)? NamedType(System.Type t) {
        for (var b = t.BaseType; b != null; b = b.BaseType)
            if (b.IsGenericType && b.Name.StartsWith("SerializableNamedList", StringComparison.Ordinal)) return (b.GetGenericArguments()[0], b);
        return null;
    }

    private JToken NamedGet(CommandRequest req) {
        var pd = RequirePlayerData();
        var lists = new JObject();
        foreach (var f in pd.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance)) {
            if (NamedType(f.FieldType) is not { } type || f.GetValue(pd) is not { } list) continue;
            var names = (IEnumerable) type.list.GetMethod("GetValidNames")!.Invoke(list, [null]);
            var get = type.list.GetMethod("GetData")!;
            var entries = new JObject();
            foreach (string name in names) {
                var value = get.Invoke(list, [name]);
                entries[name] = value == null ? JValue.CreateNull() : JToken.FromObject(value);
            }

            lists[f.Name] = entries;
        }

        return new JObject { ["lists"] = lists };
    }

    private JToken NamedSet(CommandRequest req) {
        var field = req.RequireStr("field");
        var name = req.RequireStr("name");
        var pd = RequirePlayerData();
        RequireWritable(req);
        var f = pd.GetType().GetField(field, BindingFlags.Public | BindingFlags.Instance);
        if (f == null || NamedType(f.FieldType) is not { } type || f.GetValue(pd) is not { } list)
            throw new HarnessException("not_found", $"PlayerData has no named list '{field}'");
        var data = req.Args["data"];
        if (data == null || data.Type == JTokenType.Null) {
            var runtime = (IDictionary) type.list.GetField("RuntimeData", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(list);
            runtime.Remove(name);
        } else {
            type.list.GetMethod("SetData")!.Invoke(list, [name, data.ToObject(type.data)]);
        }

        _plugin.Log.LogInfo($"[playerdata/named-set] {field}/{name} = {data?.ToString(Newtonsoft.Json.Formatting.None) ?? "removed"}");
        return new JObject { ["field"] = field, ["name"] = name };
    }

    // SceneData -------------------------------------------------------------------------------------------------------

    private static string SceneArg(CommandRequest req) {
        var scene = req.Str("scene");
        if (!string.IsNullOrEmpty(scene)) return scene!;
        return GameCommands.CurrentScene() ?? throw new HarnessException("bad_args", "No current scene; pass scene");
    }

    private static Dictionary<string, JToken?> SnapshotSceneData(SceneData sd) {
        var d = new Dictionary<string, JToken?>();
        sd.PersistentBools?.Mutate(i => { if (i != null) d[$"{i.SceneName}|{i.ID}|bool"] = i.Value; });
        sd.PersistentInts?.Mutate(i => { if (i != null) d[$"{i.SceneName}|{i.ID}|int"] = i.Value; });
        return d;
    }

    private JToken SceneDataGet(CommandRequest req) {
        var sd = SceneData.instance ?? throw new HarnessException("not_in_game", "SceneData.instance is null");
        {
            var dscene = req.Str("scene");
            var dm = req.Str("match");
            var dr = dm != null ? SSMPTestHarness.Shared.MatchPattern.Make(dm) : null;
            var dtype = req.Str("type")?.ToLowerInvariant();
            var diff = Diff(req, SdSnapshots, () => SnapshotSceneData(sd), k => {
                var parts = k.Split('|');
                return (string.IsNullOrEmpty(dscene) || dscene == "*" || parts[0] == dscene) &&
                       (dr == null || dr.IsMatch(parts[1])) && (dtype == null || parts[2] == dtype);
            });
            if (diff != null) return diff;
        }

        var scene = SceneArg(req);
        var all = scene == "*";
        var match = req.Str("match");
        var regex = match != null ? SSMPTestHarness.Shared.MatchPattern.Make(match) : null;
        var type = req.Str("type")?.ToLowerInvariant();
        var exactId = req.Str("id");
        var items = new JArray();

        void Add<T>(PersistentItemData<T> item, string tn) {
            if (items.Count >= MaxEntries || item == null) return;
            if (!all && item.SceneName != scene) return;
            if (regex != null && !regex.IsMatch(item.ID ?? "")) return;
            if (exactId != null && item.ID != exactId) return;
            items.Add(new JObject {
                ["scene"] = item.SceneName, ["id"] = item.ID, ["type"] = tn, ["value"] = JToken.FromObject(item.Value!),
                ["semiPersistent"] = item.IsSemiPersistent, ["mutator"] = item.Mutator.ToString()
            });
        }

        // Mutate only iterates here (the action changes nothing): it is the collection's public way to visit items.
        if (type is null or "bool") sd.PersistentBools?.Mutate(i => Add(i, "bool"));
        if (type is null or "int") sd.PersistentInts?.Mutate(i => Add(i, "int"));
        var result = new JObject { ["scene"] = scene, ["count"] = items.Count, ["items"] = items };
        // id=EXACT: also "value" directly, for flows. The live value of the item's object in the loaded scene
        // (PersistentItem.GetCurrentValue: SceneData is only written when the item saves, e.g. on scene exit) wins;
        // else the SceneData value (null when the item does not exist yet). "storedValue"/"liveValue" both reported.
        if (exactId != null) {
            var stored = items.Count > 0 ? items[0]["value"]!.DeepClone() : JValue.CreateNull();
            var live = LiveValue(all ? null : scene, exactId, type);
            result["storedValue"] = stored;
            result["liveValue"] = live ?? JValue.CreateNull();
            result["value"] = live ?? stored;
            result["valueSource"] = live != null ? "live" : "sceneData";
            result["semiPersistent"] = items.Count > 0 ? items[0]["semiPersistent"]!.DeepClone() : JValue.CreateNull();
        }
        if (items.Count >= MaxEntries) result["truncated"] = true;
        return result;
    }

    /// <summary>Current value of the loaded PersistentBoolItem/PersistentIntItem with this id (null if none is loaded).</summary>
    private static JToken? LiveValue(string? scene, string id, string? type) {
        if (type is null or "bool") {
            foreach (var b in UnityEngine.Object.FindObjectsByType<PersistentBoolItem>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
                try {
                    if (b == null || b.GetId() != id || (scene != null && b.GetSceneName() != scene)) continue;
                    return b.GetCurrentValue();
                } catch {
                    // destroyed/broken item: try the next one
                }
            }
        }

        if (type is null or "int") {
            foreach (var n in UnityEngine.Object.FindObjectsByType<PersistentIntItem>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
                try {
                    if (n == null || n.GetId() != id || (scene != null && n.GetSceneName() != scene)) continue;
                    return n.GetCurrentValue();
                } catch {
                    // ignore
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Set the LIVE state of the loaded persistent items with this id: SetValueOverride (their scene-exit SaveState then stores
    /// this value instead of re-reading the owner), the item's PlayMaker "Activated"/"Value" variable if any, and for a
    /// BattleScene owner its private "completed" flag (the item's OnGetSaveState reads it; Tut_03 "Battle Scene").
    /// Returns a description per item touched.
    /// </summary>
    private static JArray ApplyLive(string scene, string id, JToken value) {
        var done = new JArray();
        if (value.Type == JTokenType.Boolean) {
            var v = value.Value<bool>();
            foreach (var b in UnityEngine.Object.FindObjectsByType<PersistentBoolItem>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
                try {
                    if (b == null || b.GetId() != id || b.GetSceneName() != scene) continue;
                    var what = new List<string> { "override" };
                    b.SetValueOverride(v);
                    var fsm = FSMUtility.FindFSMWithPersistentBool(b.GetComponents<PlayMakerFSM>());
                    if (fsm != null) { fsm.FsmVariables.FindFsmBool("Activated").Value = v; what.Add("fsm Activated"); }
                    var bs = b.GetComponent<BattleScene>();
                    var f = bs != null ? HarmonyLib.AccessTools.Field(typeof(BattleScene), "completed") : null;
                    if (f != null) { f.SetValue(bs, v); what.Add("BattleScene.completed"); }
                    done.Add($"{b.gameObject.name}: {string.Join(", ", what)}");
                } catch (Exception e) {
                    done.Add($"error: {e.Message}");
                }
            }
        } else if (value.Type == JTokenType.Integer) {
            var v = value.Value<int>();
            foreach (var n in UnityEngine.Object.FindObjectsByType<PersistentIntItem>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
                try {
                    if (n == null || n.GetId() != id || n.GetSceneName() != scene) continue;
                    n.SetValueOverride(v);
                    done.Add($"{n.gameObject.name}: override");
                } catch (Exception e) {
                    done.Add($"error: {e.Message}");
                }
            }
        }

        return done;
    }

    private JToken SceneDataSet(CommandRequest req) {
        var values = req.Args["values"] as JObject ?? throw new HarnessException("bad_args", "scenedata/set needs values {id: bool|int}");
        var sd = SceneData.instance ?? throw new HarnessException("not_in_game", "SceneData.instance is null");
        var scene = SceneArg(req);
        if (scene == "*") throw new HarnessException("bad_args", "scenedata/set needs one scene");
        var info = RequireWritable(req);
        // semiPersistent: top-level default and/or per id {value, semiPersistent}; null = leave the flag alone.
        var semiDefault = req.Bool("semiPersistent");
        var semiFor = new Dictionary<string, bool?>(StringComparer.Ordinal);
        foreach (var p in values.Properties().ToList()) {
            if (p.Value is JObject wrapped) {
                if (!wrapped.ContainsKey("value")) throw new HarnessException("bad_args", $"{p.Name}: an object value needs 'value' (and optionally 'semiPersistent')");
                var sp = wrapped["semiPersistent"];
                semiFor[p.Name] = sp == null || sp.Type == JTokenType.Null ? null : sp.Type == JTokenType.Boolean ? sp.Value<bool>() : bool.TryParse(sp.ToString(), out var spb) ? spb : throw new HarnessException("bad_args", $"{p.Name}: semiPersistent must be a bool");
                values[p.Name] = wrapped["value"];
            }
        }

        // Flows pass vars as strings: "true"/"false" -> bool, "12" -> int.
        foreach (var p in values.Properties().ToList()) {
            if (p.Value.Type != JTokenType.String) continue;
            var str = p.Value.Value<string>()!.Trim();
            if (bool.TryParse(str, out var bv)) values[p.Name] = bv;
            else if (int.TryParse(str, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var iv)) values[p.Name] = iv;
        }

        foreach (var p in values.Properties()) {
            if (p.Value.Type is not (JTokenType.Boolean or JTokenType.Integer)) {
                throw new HarnessException("bad_args", $"{p.Name}: value must be a bool or an int");
            }
        }

        var changed = new JObject();
        foreach (var p in values.Properties()) {
            JToken? before = null;
            bool? semiBefore = null;
            var semiWanted = semiFor.TryGetValue(p.Name, out var perId) && perId.HasValue ? perId : semiDefault;
            bool semiAfter;
            if (p.Value.Type == JTokenType.Boolean) {
                var v = p.Value.Value<bool>();
                if (sd.PersistentBools.TryGetValue(scene, p.Name, out var item)) {
                    before = item.Value;
                    semiBefore = item.IsSemiPersistent;
                    item.Value = v;
                    if (semiWanted.HasValue) item.IsSemiPersistent = semiWanted.Value;
                    semiAfter = item.IsSemiPersistent;
                } else {
                    semiAfter = semiWanted ?? false;
                    sd.PersistentBools.SetValue(new PersistentItemData<bool> { SceneName = scene, ID = p.Name, Value = v, IsSemiPersistent = semiAfter });
                }
            } else {
                var v = p.Value.Value<int>();
                if (sd.PersistentInts.TryGetValue(scene, p.Name, out var item)) {
                    before = item.Value;
                    semiBefore = item.IsSemiPersistent;
                    item.Value = v;
                    if (semiWanted.HasValue) item.IsSemiPersistent = semiWanted.Value;
                    semiAfter = item.IsSemiPersistent;
                } else {
                    semiAfter = semiWanted ?? false;
                    sd.PersistentInts.SetValue(new PersistentItemData<int> { SceneName = scene, ID = p.Name, Value = v, IsSemiPersistent = semiAfter });
                }
            }

            LogUndo(p.Value.Type == JTokenType.Boolean ? "bool" : "int", scene, p.Name, before, before == null, p.Value.DeepClone());
            changed[p.Name] = new JObject { ["before"] = before, ["after"] = p.Value.DeepClone(), ["created"] = before == null, ["semiPersistentBefore"] = semiBefore, ["semiPersistentAfter"] = semiAfter };
        }

        // The loaded items write their own (old) value back into SceneData when the scene is left (GameManager.SavePersistentObjects),
        // i.e. during the very reload that was meant to pick up this reset. So the loaded owners are reset too.
        var live = new JObject();
        if (req.Bool("live") ?? true) {
            foreach (var p in values.Properties()) {
                var n = ApplyLive(scene, p.Name, p.Value);
                if (n.Count > 0) live[p.Name] = n;
            }
        }

        _plugin.Log.LogInfo($"[scenedata/set] {scene} {changed.ToString(Newtonsoft.Json.Formatting.None)} live={live.ToString(Newtonsoft.Json.Formatting.None)}");
        return new JObject {
            ["scene"] = scene, ["changed"] = changed, ["saveFolder"] = info["saveFolder"], ["live"] = live,
            ["note"] = "in memory; objects read it when the scene loads (reload the scene), saved with the game's next save. " +
                       "live: loaded items of the same id were set too (value override + FSM variable + BattleScene.completed) so their scene-exit save keeps it."
        };
    }

    private static readonly HashSet<string> BoringOwnerComponents = new(StringComparer.Ordinal) {
        "Transform", "SpriteRenderer", "MeshRenderer", "MeshFilter", "Animator", "AudioSource", "tk2dSprite",
        "tk2dSpriteAnimator", "PersistentBoolItem", "PersistentIntItem", "PlayMakerFSM"
    };

    private JToken ListCandidates(CommandRequest req) {
        var sceneFilter = req.Str("scene");
        var match = req.Str("match");
        var regex = match != null ? SSMPTestHarness.Shared.MatchPattern.Make(match) : null;
        var sd = SceneData.instance;
        var list = new JArray();

        void Add(MonoBehaviour item, string id, string scene, string type, JToken current, JToken? stored, bool semi) {
            if (sceneFilter != null && !string.Equals(scene, sceneFilter, StringComparison.Ordinal)) return;
            if (regex != null && !regex.IsMatch(id)) return;
            var go = item.gameObject;
            var comps = new JArray();
            for (var t = go.transform; t != null && comps.Count < 12; t = t.parent) {
                foreach (var c in t.GetComponents<Component>()) {
                    if (c == null) continue;
                    var n = c.GetType().Name;
                    if (BoringOwnerComponents.Contains(n) || n.EndsWith("Collider2D", StringComparison.Ordinal) ||
                        comps.Any(x => (string?) x == n)) continue;
                    comps.Add(t == go.transform ? n : n + "@parent");
                }

                if (t != go.transform) break; // owner + its direct parent only
            }

            list.Add(new JObject {
                ["id"] = id, ["scene"] = scene, ["type"] = type, ["current"] = current, ["stored"] = stored,
                // What the game saves it under: an item that was not set up yet has an empty id/scene above
                ["savedId"] = string.IsNullOrEmpty(id) ? go.name : id,
                ["savedScene"] = string.IsNullOrEmpty(scene) ? global::GameManager.GetBaseSceneName(go.scene.name) : scene,
                ["semiPersistent"] = semi, ["path"] = EntityCommands.PathOf(go.transform), ["active"] = go.activeInHierarchy,
                ["position"] = GameCommands.Vec(go.transform.position), ["components"] = comps,
                ["activation"] = ActCommands.ActivationKind(go), ["songReason"] = ActCommands.SongActivationReason(go),
                ["fsms"] = new JArray(go.GetComponents<PlayMakerFSM>().Where(f => f != null).Select(f => f.FsmName).Distinct())
            });
        }

        foreach (var b in UnityEngine.Object.FindObjectsByType<PersistentBoolItem>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
            if (b == null) continue;
            string id, scene;
            try {
                id = b.GetId();
                scene = b.GetSceneName();
            } catch {
                continue;
            }

            JToken? stored = sd != null && sd.PersistentBools.TryGetValue(scene, id, out var v) ? v.Value : null;
            JToken current;
            try {
                current = b.GetCurrentValue();
            } catch {
                current = JValue.CreateNull();
            }

            Add(b, id, scene, "bool", current, stored, SafeSemi(b));
        }

        foreach (var n in UnityEngine.Object.FindObjectsByType<PersistentIntItem>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
            if (n == null) continue;
            string id, scene;
            try {
                id = n.GetId();
                scene = n.GetSceneName();
            } catch {
                continue;
            }

            JToken? stored = sd != null && sd.PersistentInts.TryGetValue(scene, id, out var v) ? v.Value : null;
            JToken current;
            try {
                current = n.GetCurrentValue();
            } catch {
                current = JValue.CreateNull();
            }

            Add(n, id, scene, "int", current, stored, SafeSemi(n));
        }

        var lines = new JArray(list.OfType<JObject>().Select(o =>
            $"{o["scene"]}|{o["id"]} ({o["type"]}) = {o["current"]} stored {(o["stored"]?.Type == JTokenType.Null || o["stored"] == null ? "-" : o["stored"]!.ToString())} " +
            $"at {o["position"]?["x"]},{o["position"]?["y"]} [{string.Join(",", ((JArray) o["components"]!).Select(x => (string?) x))}]" +
            ((bool?) o["active"] == false ? " (inactive)" : "")));
        return new JObject { ["count"] = list.Count, ["items"] = list, ["lines"] = lines };
    }

    private static bool SafeSemi(IPersistentItem item) {
        try {
            return item.GetIsSemiPersistent();
        } catch {
            return false;
        }
    }
}
