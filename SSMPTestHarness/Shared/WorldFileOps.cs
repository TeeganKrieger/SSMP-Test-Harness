using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Unity-free file operations on the multiplayer worlds of the world-bound saves (one folder each: save.json, save.json.prev, backups/), selftested on a temp folder.
/// Nothing is ever deleted: what is in the way goes to <c>worlds/deleted</c> (the mod's own trash, which it does not list). Every copy is checked by sha256.
/// </summary>
public static class WorldFileOps {
    public const string SaveFile = "save.json";
    public const string Trash = "deleted";
    private const string Manifest = "manifest.json";
    /// <summary>A server holds this file open in the folder of the world it has (mod, WorldStore.Hold).</summary>
    public const string LockFile = "in-use.lock";

    public sealed class World {
        public string Folder = "";
        public string WorldId = "";
        public string Name = "";
        public long SaveCounter;
        public int Act;
        public List<string> Characters = new();
        public string Sha256 = "";
        /// <summary>A server on this computer has it open.</summary>
        public bool Open;
    }

    public static bool IsHeld(string worldDir) {
        var path = Path.Combine(worldDir, LockFile);
        if (!File.Exists(path)) return false;
        try {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        } catch (FileNotFoundException) {
            return false;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return true;
        }
    }

    private static void RequireNotHeld(string root, string folder) {
        if (IsHeld(Path.Combine(root, folder)))
            throw new IOException($"the world '{folder}' in {root} is open in a game or server on this computer");
    }

    /// <summary>
    /// The folder of worlds of an instance inside the multiplayer folder (mod, MultiplayerSaveLocation.SessionFolder); "shared" or "" = the normal one.
    /// </summary>
    public static string RootOf(string multiplayerDir, string? instance) {
        if (string.IsNullOrEmpty(instance) || instance == "shared") return Path.Combine(multiplayerDir, "worlds");
        if (instance!.Any(c => !char.IsLetterOrDigit(c) && c != '-')) throw new IOException($"'{instance}': an instance folder has letters, digits and '-' only");
        return Path.Combine(multiplayerDir, "instances", instance, "worlds");
    }

    /// <summary>Every folder of worlds there is (the normal one and the instances'), whether it exists or not.</summary>
    public static List<string> AllRoots(string multiplayerDir) {
        var roots = new List<string> { Path.Combine(multiplayerDir, "worlds") };
        var instances = Path.Combine(multiplayerDir, "instances");
        if (Directory.Exists(instances)) roots.AddRange(Directory.GetDirectories(instances).Select(d => Path.Combine(d, "worlds")));
        return roots;
    }

    private static string CacheOf(string worldsRoot) => Path.Combine(Path.GetDirectoryName(worldsRoot)!, "worlds-cache");

    /// <summary>Null = a plain folder name.</summary>
    public static string? CheckName(string? name) {
        if (string.IsNullOrWhiteSpace(name)) return "empty name";
        if (name!.Length > 60 || name != name.Trim() || name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 ||
            name.Any(char.IsControl) || name.StartsWith(".", StringComparison.Ordinal)) return $"'{name}' is not a plain folder name";
        return name.Equals(Trash, StringComparison.OrdinalIgnoreCase) ? $"'{name}' is the folder of deleted worlds" : null;
    }

    /// <summary>Null = <paramref name="root"/> (the folder of the worlds) lies inside the multiplayer folder.</summary>
    public static string? CheckRoot(string? root, string? multiplayerDir) {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(multiplayerDir)) return "the folder of the worlds or the multiplayer folder is unknown";
        var r = Path.GetFullPath(root!).Replace('\\', '/').TrimEnd('/');
        var mp = Path.GetFullPath(multiplayerDir!).Replace('\\', '/').TrimEnd('/');
        return r.StartsWith(mp + "/", StringComparison.Ordinal) && r.EndsWith("/worlds", StringComparison.Ordinal)
            ? null
            : $"'{root}' is not a 'worlds' folder inside the multiplayer folder";
    }

    private static JObject? ReadJson(string path) {
        try {
            using var reader = new JsonTextReader(new StringReader(File.ReadAllText(path))) { DateParseHandling = DateParseHandling.None };
            return JObject.Load(reader);
        } catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) {
            return null;
        }
    }

    public static World? Read(string root, string folder) {
        var path = Path.Combine(root, folder, SaveFile);
        if (!File.Exists(path) || ReadJson(path) is not { } json || json["meta"] is not JObject meta) return null;
        return new World {
            Folder = folder,
            WorldId = (string?) meta["worldId"] ?? "",
            Name = (string?) meta["name"] ?? "",
            SaveCounter = (long?) meta["saveCounter"] ?? 0,
            Act = (int?) meta["act"] ?? 1,
            Characters = (json["characters"] as JObject)?.Properties().Select(p => (string?) p.Value["name"] ?? "").ToList() ?? new List<string>(),
            Sha256 = Hash(path),
            Open = IsHeld(Path.Combine(root, folder))
        };
    }

    public static List<World> List(string root) =>
        !Directory.Exists(root)
            ? new List<World>()
            : Directory.GetDirectories(root).Select(Path.GetFileName).Where(f => f != Trash)
                .Select(f => Read(root, f!)).Where(w => w != null).Select(w => w!)
                .OrderBy(w => w.Folder, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>A world by folder name, else by its name.</summary>
    public static World? Find(string root, string name) {
        var all = List(root);
        return all.FirstOrDefault(w => w.Folder.Equals(name, StringComparison.OrdinalIgnoreCase)) ??
               all.FirstOrDefault(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    public static string Hash(string path) {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return SaveSnapshotPolicy.Sha256Hex(ms.ToArray());
    }

    /// <summary>Copy the files of a world folder (no temporary files), each one verified. Returns relative name to sha256.</summary>
    private static SortedDictionary<string, string> CopyVerified(string from, string to) {
        var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file) == LockFile) continue;
            var rel = file.Substring(from.TrimEnd('/', '\\').Length + 1).Replace('\\', '/');
            var target = Path.Combine(to, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var before = Hash(file);
            File.Copy(file, target, false);
            if (Hash(target) != before) throw new IOException($"{rel}: the copy differs from the original (was the world being written?)");
            hashes[rel] = before;
        }

        return hashes;
    }

    public static string SnapshotDir(string snapshotRoot, string name) => Path.Combine(snapshotRoot, "worlds", name);

    /// <summary>Copy a world to the snapshot <paramref name="name"/>. An existing snapshot is refused, or moved aside with <paramref name="replace"/>.</summary>
    public static JObject Snapshot(string root, string world, string snapshotRoot, string name, bool replace, DateTime now) {
        if (CheckName(name) is { } bad) throw new IOException(bad);
        var found = Find(root, world) ?? throw new IOException($"there is no readable world '{world}' in {root}");
        RequireNotHeld(root, found.Folder);
        var dir = SnapshotDir(snapshotRoot, name);
        if (Directory.Exists(dir)) {
            if (!replace) throw new IOException($"the world snapshot '{name}' exists (replace=true moves it aside)");
            var aside = Path.Combine(snapshotRoot, "replaced", $"world-{Stamp(now)}-{name}");
            Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
            Directory.Move(dir, aside);
        }

        var files = CopyVerified(Path.Combine(root, found.Folder), Path.Combine(dir, "files"));
        var manifest = new JObject {
            ["name"] = name, ["folder"] = found.Folder, ["worldId"] = found.WorldId, ["worldName"] = found.Name, ["saveCounter"] = found.SaveCounter,
            ["characters"] = new JArray(found.Characters.ToArray<object>()), ["createdUtc"] = now.ToString("o"),
            ["files"] = new JObject(files.Select(f => new JProperty(f.Key, f.Value)))
        };
        File.WriteAllText(Path.Combine(dir, Manifest), manifest.ToString());
        return manifest;
    }

    public static List<JObject> Snapshots(string snapshotRoot) {
        var dir = Path.Combine(snapshotRoot, "worlds");
        return !Directory.Exists(dir)
            ? new List<JObject>()
            : Directory.GetDirectories(dir).Select(d => ReadJson(Path.Combine(d, Manifest))).Where(m => m != null).Select(m => m!).ToList();
    }

    /// <summary>The manifest and files of a snapshot, every file checked against the manifest.</summary>
    private static (JObject Manifest, string Files) Verified(string snapshotRoot, string name) {
        if (CheckName(name) is { } bad) throw new IOException(bad);
        var dir = SnapshotDir(snapshotRoot, name);
        var manifest = ReadJson(Path.Combine(dir, Manifest)) ?? throw new IOException($"there is no world snapshot '{name}'");
        var files = Path.Combine(dir, "files");
        foreach (var f in ((JObject) manifest["files"]!).Properties()) {
            var path = Path.Combine(files, f.Name);
            if (!File.Exists(path) || Hash(path) != (string?) f.Value) throw new IOException($"snapshot '{name}': {f.Name} is missing or changed");
        }

        return (manifest, files);
    }

    private static string Stamp(DateTime now) => now.ToString("yyyyMMdd-HHmmss-fff");

    /// <summary>Move a world folder to the folder of deleted ones.</summary>
    public static string Delete(string root, string folder, DateTime now) {
        if (CheckName(folder) is { } bad) throw new IOException(bad);
        var path = Path.Combine(root, folder);
        if (!Directory.Exists(path)) throw new IOException($"there is no world folder '{folder}'");
        RequireNotHeld(root, folder);
        var trash = Path.Combine(root, Trash);
        Directory.CreateDirectory(trash);
        var target = Path.Combine(trash, $"{Stamp(now)}-{folder}");
        for (var i = 2; Directory.Exists(target); i++) target = Path.Combine(trash, $"{Stamp(now)}-{i}-{folder}");
        Directory.Move(path, target);
        return target;
    }

    /// <summary>
    /// Put a snapshot back as folder <paramref name="to"/> (default: the folder it came from) of <paramref name="root"/>. The folder there now and every other
    /// copy of the same world, in any folder of worlds (a mirror would count as the newer one), go to the deleted ones, and cached character saves of that world
    /// are moved away, or they would be offered to the restored world. Copies in other folders that a game has open stay, and then the caches stay too.
    /// </summary>
    public static JObject Restore(string root, string multiplayerDir, string snapshotRoot, string name, string? to, DateTime now) {
        var (manifest, files) = Verified(snapshotRoot, name);
        var folder = string.IsNullOrEmpty(to) ? (string) manifest["folder"]! : to!;
        if (CheckName(folder) is { } bad) throw new IOException(bad);
        var worldId = (string?) manifest["worldId"] ?? "";

        // Everything is looked at before anything is moved
        Directory.CreateDirectory(root);
        var here = List(root).Where(w => w.WorldId == worldId).Select(w => w.Folder).ToList();
        if (Directory.Exists(Path.Combine(root, folder)) && !here.Contains(folder)) here.Add(folder);
        foreach (var f in here) RequireNotHeld(root, f);

        var moved = new JArray();
        foreach (var f in here) moved.Add(Delete(root, f, now));
        var openElsewhere = new JArray();
        var full = Path.GetFullPath(root);
        foreach (var other in AllRoots(multiplayerDir).Where(r => Path.GetFullPath(r) != full)) {
            foreach (var w in List(other).Where(w => w.WorldId == worldId)) {
                if (w.Open) openElsewhere.Add(Path.Combine(other, w.Folder));
                else moved.Add(Delete(other, w.Folder, now));
            }
        }

        var hashes = CopyVerified(files, Path.Combine(root, folder));
        foreach (var f in ((JObject) manifest["files"]!).Properties()) {
            if (!hashes.TryGetValue(f.Name, out var h) || h != (string?) f.Value) throw new IOException($"{f.Name}: not restored as in the snapshot");
        }

        var cached = new JArray();
        if (openElsewhere.Count == 0) {
            var i = 0;
            foreach (var other in AllRoots(multiplayerDir)) {
                foreach (var f in MoveCache(CacheOf(other), worldId, Path.Combine(snapshotRoot, "replaced", $"cache-{Stamp(now)}-{name}", (i++).ToString()))) cached.Add(f);
            }
        }

        return new JObject {
            ["name"] = name, ["folder"] = folder, ["worldId"] = worldId, ["movedToDeleted"] = moved, ["openElsewhere"] = openElsewhere,
            ["cachedSavesMovedAway"] = cached, ["files"] = hashes.Count, ["sha256"] = Hash(Path.Combine(root, folder, SaveFile)), ["verified"] = true
        };
    }

    private static List<string> MoveCache(string cacheDir, string worldId, string target) {
        var moved = new List<string>();
        var characters = Path.Combine(cacheDir, "characters");
        var id = new string(worldId.Where(char.IsLetterOrDigit).Take(64).ToArray());
        if (id.Length == 0 || !Directory.Exists(characters)) return moved;
        foreach (var file in Directory.GetFiles(characters, id + "-*.json")) {
            Directory.CreateDirectory(target);
            File.Move(file, Path.Combine(target, Path.GetFileName(file)));
            moved.Add(file);
        }

        return moved;
    }

    /// <summary>
    /// A new world (new ID, name <paramref name="newName"/>) with the contents of a world or a snapshot, so that each pair gets an own copy of the same start.
    /// Only the ID, name and host list of the file change; everything else stays byte for byte.
    /// </summary>
    public static JObject Copy(string root, string fromRoot, string snapshotRoot, string? from, string? fromSnapshot, string newName, bool replace, DateTime now) {
        if (CheckName(newName) is { } bad) throw new IOException(bad);
        string source;
        if (!string.IsNullOrEmpty(fromSnapshot)) {
            source = Path.Combine(Verified(snapshotRoot, fromSnapshot!).Files, SaveFile);
        } else {
            var found = Find(fromRoot, from ?? "") ?? throw new IOException($"there is no readable world '{from}' in {fromRoot}");
            source = Path.Combine(fromRoot, found.Folder, SaveFile);
        }

        var text = File.ReadAllText(source);
        var newId = Guid.NewGuid().ToString("N");
        var changed = WithNewIdentity(text, newId, newName) ?? throw new IOException($"{source}: not a world file of the known form");

        Directory.CreateDirectory(root);
        var taken = List(root).Where(w => w.Folder.Equals(newName, StringComparison.OrdinalIgnoreCase) || w.Name.Equals(newName, StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Folder).ToList();
        if (Directory.Exists(Path.Combine(root, newName)) && !taken.Contains(newName)) taken.Add(newName);
        if (taken.Count > 0 && !replace) throw new IOException($"a world '{newName}' exists (replace=true moves it to the deleted ones)");
        foreach (var t in taken) RequireNotHeld(root, t);
        foreach (var t in taken) Delete(root, t, now);

        var dir = Path.Combine(root, newName);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, SaveFile);
        File.WriteAllText(path + ".tmp", changed);
        File.Move(path + ".tmp", path);
        var world = Read(root, newName);
        if (world == null || world.WorldId != newId || world.Name != newName) throw new IOException($"{path}: the written copy does not read back");
        return new JObject {
            ["folder"] = newName, ["worldId"] = newId, ["name"] = newName, ["saveCounter"] = world.SaveCounter,
            ["characters"] = new JArray(world.Characters.ToArray<object>()), ["sha256"] = world.Sha256
        };
    }

    /// <summary>Copy the whole multiplayer folder to <paramref name="target"/> (new), each file verified. A file that a running game changes is read again.</summary>
    public static JObject CopyAside(string multiplayerDir, string target) {
        if (Directory.Exists(target)) throw new IOException($"{target} exists");
        var root = multiplayerDir.TrimEnd('/', '\\');
        var files = 0;
        long bytes = 0;
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories)) {
            if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file) == LockFile) continue;
            var copy = Path.Combine(target, file.Substring(root.Length + 1));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            for (var i = 0;; i++) {
                try {
                    File.Copy(file, copy, true);
                    if (Hash(file) == Hash(copy)) break;
                } catch (IOException) when (i < 2) {
                    continue;
                }

                if (i >= 2) throw new IOException($"{file}: changed while it was copied");
            }

            files++;
            bytes += new FileInfo(copy).Length;
        }

        return new JObject { ["dir"] = target, ["files"] = files, ["bytes"] = bytes };
    }

    private const string StringValue = "\"(?:[^\"\\\\]|\\\\.)*\"";

    /// <summary>Replace worldId, name and hosts inside "meta" (the first object of the file) without rewriting anything else; null = not found.</summary>
    public static string? WithNewIdentity(string json, string worldId, string name) {
        var meta = Regex.Match(json, "\"meta\"\\s*:\\s*\\{");
        if (!meta.Success) return null;
        var head = json.Substring(0, meta.Index);
        var rest = json.Substring(meta.Index);

        var ok = true;
        rest = Replace(rest, "(\"worldId\"\\s*:\\s*)" + StringValue, JsonConvert.ToString(worldId), ref ok);
        rest = Replace(rest, "(\"name\"\\s*:\\s*)" + StringValue, JsonConvert.ToString(name), ref ok);
        rest = Replace(rest, "(\"hosts\"\\s*:\\s*)\\{[^{}]*\\}", "{}", ref ok);
        return ok ? head + rest : null;

        static string Replace(string text, string pattern, string value, ref bool ok) {
            var regex = new Regex(pattern);
            if (!regex.IsMatch(text)) ok = false;
            return regex.Replace(text, m => m.Groups[1].Value + value, 1);
        }
    }
}
