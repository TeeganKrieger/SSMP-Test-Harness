using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Unity-free file operations on multiplayer slot files (plain System.IO, selftested on a temp folder): listing the files of a slot and MOVING files away
/// (never deleting): used by save/empty-slot and by save/restore-snapshot moveExtra=true. A move keeps the bytes: the sha256 is taken before, the file is moved
/// (rename on the same volume, copy + delete across volumes, both done by File.Move) and the sha256 of the moved file is compared before the call reports success.
/// </summary>
public static class SlotFileOps {
    public sealed class Moved {
        public string Rel { get; }
        public string Sha256 { get; }
        public string Target { get; }

        public Moved(string rel, string sha256, string target) {
            Rel = rel;
            Sha256 = sha256;
            Target = target;
        }
    }

    /// <summary>Files of one slot in <paramref name="mp"/> (relative name with '/', full path), sorted; primary user{N}.dat last in <see cref="MoveOrder"/>.</summary>
    public static List<(string Rel, string Full)> ListSlotFiles(string mp, int slot) {
        var result = new List<(string, string)>();
        if (Directory.Exists(mp)) {
            foreach (var f in Directory.GetFiles(mp)) {
                var name = Path.GetFileName(f);
                if (SaveSnapshotPolicy.IsSlotFile(slot, name)) result.Add((name, f));
            }
        }

        var restoreDir = Path.Combine(mp, SaveSnapshotPolicy.RestorePointsFolder(slot));
        if (Directory.Exists(restoreDir)) {
            foreach (var f in Directory.GetFiles(restoreDir)) {
                var rel = SaveSnapshotPolicy.RestorePointsFolder(slot) + "/" + Path.GetFileName(f);
                if (SaveSnapshotPolicy.IsSlotFile(slot, rel)) result.Add((rel, f));
            }
        }

        result.Sort((a, b) => string.CompareOrdinal(a.Item1, b.Item1));
        return result;
    }

    /// <summary>Order to move a slot's files in: everything else first, the primary user{N}.dat last, so a move that stops half way still leaves a slot that looks like the old save.</summary>
    public static List<(string Rel, string Full)> MoveOrder(int slot, IEnumerable<(string Rel, string Full)> files) =>
        files.OrderBy(f => f.Rel == SaveSnapshotPolicy.PrimaryFile(slot) ? 1 : 0).ThenBy(f => f.Rel, StringComparer.Ordinal).ToList();

    /// <summary>The slot files that exist now but are not part of the snapshot (what a restore with moveExtra moves away).</summary>
    public static List<string> ExtraFiles(IEnumerable<string> currentRels, IEnumerable<string> snapshotRels) {
        var keep = new HashSet<string>(snapshotRels, StringComparer.Ordinal);
        return currentRels.Where(r => !keep.Contains(r)).OrderBy(r => r, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Moves the given files to <paramref name="destFilesDir"/> (same relative names; an existing target is an error: nothing is overwritten). Each moved file is verified
    /// (sha256 of the target equals the sha256 of the source before, the source is gone). Throws IOException at the first problem; the files moved so far stay moved
    /// (the caller holds a verified snapshot of them).
    /// </summary>
    public static List<Moved> MoveAway(IEnumerable<(string Rel, string Full)> files, string destFilesDir) {
        var done = new List<Moved>();
        foreach (var (rel, full) in files) {
            var err = SaveSnapshotPolicy.ResolveInside(destFilesDir, rel, out var target);
            if (err != null) throw new IOException(err);
            if (File.Exists(target)) throw new IOException($"{target} already exists; nothing is overwritten");
            var before = SaveSnapshotPolicy.Sha256Hex(ReadShared(full));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(full, target);
            var after = SaveSnapshotPolicy.Sha256Hex(File.ReadAllBytes(target));
            if (after != before) throw new IOException($"{rel}: sha256 after the move ({after}) differs from before ({before}); the moved copy is in {target}");
            if (File.Exists(full)) throw new IOException($"{rel}: still present at its old place after the move");
            done.Add(new Moved(rel, before, target));
        }

        return done;
    }

    public static byte[] ReadShared(string path) {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }
}
