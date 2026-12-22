using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Copies the save files of the default (single-player) folder to a folder outside it. The default folder is only ever
/// READ. There is deliberately no restore: the user copies files back by hand.
/// </summary>
public static class SaveBackup {
    public const int Keep = 10;
    private const string Manifest = "manifest.sha256";
    private static readonly Regex BackupName = new(@"^\d{8}-\d{6}-\d{3}(-\d+)?$", RegexOptions.Compiled);

    public sealed class Result {
        public string Path = "";
        public bool Created;
        public int Files;
    }

    /// <summary>Makes a backup if the content differs from the newest one. Throws if it cannot be done and verified.</summary>
    public static Result Run(string defaultDir, string? excludeDir, string backupRoot, DateTime utcNow) {
        var source = Full(defaultDir);
        var root = Full(backupRoot);
        if (Within(root, source) || Within(source, root)) {
            throw new IOException($"backup folder {root} must be outside the save folder {source}");
        }

        // Missing folder: nothing that could be lost
        if (!Directory.Exists(source)) return new Result();
        var exclude = excludeDir != null ? Full(excludeDir) : null;
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var f in Directory.GetFiles(source, "*", SearchOption.AllDirectories)) {
            var full = Full(f);
            if (exclude != null && Within(full, exclude)) continue;
            var name = full.Substring(source.Length + 1).Replace('\\', '/');
            if (SaveFilePolicy.IsSaveFile(name)) files[name] = ReadShared(full);
        }

        if (files.Count == 0) return new Result();
        var manifest = string.Join("\n", files.Select(kv => $"{Sha(kv.Value)}  {kv.Value.Length}  {kv.Key}")) + "\n";
        var newest = List(root).FirstOrDefault();
        if (newest != null && ReadManifest(newest) == manifest && Verify(newest)) {
            return new Result { Path = newest, Files = files.Count };
        }

        var stamp = utcNow.ToString("yyyyMMdd-HHmmss-fff");
        var target = System.IO.Path.Combine(root, stamp);
        for (var i = 1; Directory.Exists(target); i++) target = System.IO.Path.Combine(root, $"{stamp}-{i}");
        var temp = target + ".tmp";
        Directory.CreateDirectory(temp);
        foreach (var kv in files) {
            var path = System.IO.Path.Combine(temp, kv.Key);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, kv.Value);
        }

        File.WriteAllText(System.IO.Path.Combine(temp, Manifest), manifest);
        if (!Verify(temp)) throw new IOException($"backup in {temp} does not match the saves (sha256)");
        Directory.Move(temp, target);
        foreach (var old in List(root).Skip(Keep)) Directory.Delete(old, true);
        return new Result { Path = target, Created = true, Files = files.Count };
    }

    /// <summary>Complete backups, newest first.</summary>
    public static List<string> List(string backupRoot) =>
        !Directory.Exists(backupRoot)
            ? []
            : Directory.GetDirectories(backupRoot)
                .Where(d => BackupName.IsMatch(System.IO.Path.GetFileName(d)) && File.Exists(System.IO.Path.Combine(d, Manifest)))
                .OrderByDescending(System.IO.Path.GetFileName, StringComparer.Ordinal)
                .ToList();

    /// <summary>Every file of the manifest is present with the recorded sha256.</summary>
    public static bool Verify(string backup) {
        foreach (var (sha, _, name) in Entries(backup)) {
            var path = System.IO.Path.Combine(backup, name);
            if (!File.Exists(path) || Sha(File.ReadAllBytes(path)) != sha) return false;
        }

        return true;
    }

    public static IEnumerable<(string Sha, long Size, string Name)> Entries(string backup) {
        foreach (var line in ReadManifest(backup).Split('\n')) {
            var parts = line.Split(["  "], 3, StringSplitOptions.None);
            if (parts.Length == 3 && long.TryParse(parts[1], out var size)) yield return (parts[0], size, parts[2]);
        }
    }

    private static string ReadManifest(string backup) => File.ReadAllText(System.IO.Path.Combine(backup, Manifest));

    private static string Full(string p) => System.IO.Path.GetFullPath(p).TrimEnd('\\', '/');

    private static bool Within(string path, string dir) =>
        path.Equals(dir, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(dir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static byte[] ReadShared(string path) {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    private static string Sha(byte[] data) {
        using var h = SHA256.Create();
        return BitConverter.ToString(h.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
    }
}
