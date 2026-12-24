using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace SSMPTestHarness.Shared.PlayTest;

/// <summary>
/// The local recording: JSON lines in numbered parts. When the size limit is reached the oldest part is deleted (marks
/// are also kept in an own part that is never deleted). <see cref="Pack"/> joins everything into one .jsonl.gz.
/// Parts left behind by a crash are packed at the next start (<see cref="PackLeftovers"/>).
/// </summary>
public sealed class RecordFile {
    private const int Parts = 8;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly string _dir;
    private readonly string _name;
    private readonly long _partBytes;
    private readonly List<string> _parts = new();
    private StreamWriter? _writer;
    private StreamWriter? _keep;
    private long _written;
    private int _next;

    public RecordFile(string dir, string name, long maxBytes) {
        _dir = dir;
        _name = name;
        _partBytes = Math.Max(1024, maxBytes / Parts);
        Directory.CreateDirectory(dir);
    }

    /// <summary>Appends one line. <paramref name="keep"/>: header and marks, never removed by the size limit.</summary>
    public void Write(string line, bool keep = false) {
        if (keep) {
            _keep ??= Open(Path.Combine(_dir, _name + ".keep.part"));
            _keep.Write(line);
            _keep.Write('\n');
            _keep.Flush();
            return;
        }

        if (_writer == null || _written >= _partBytes) Rotate();
        _writer!.Write(line);
        _writer.Write('\n');
        _written += Utf8.GetByteCount(line) + 1;
    }

    public void Flush() => _writer?.Flush();

    private static StreamWriter Open(string path) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read), Utf8);

    private void Rotate() {
        _writer?.Dispose();
        var path = Path.Combine(_dir, $"{_name}.{++_next:D4}.part");
        _parts.Add(path);
        _writer = Open(path);
        _written = 0;
        while (_parts.Count > Parts) {
            File.Delete(_parts[0]);
            _parts.RemoveAt(0);
        }
    }

    public string? Pack() {
        _writer?.Dispose();
        _keep?.Dispose();
        _writer = _keep = null;
        _parts.Clear();
        return PackParts(_dir, _name);
    }

    public static void PackLeftovers(string dir) {
        if (!Directory.Exists(dir)) return;
        var names = Directory.GetFiles(dir, "*.part").Select(f => {
            var file = Path.GetFileNameWithoutExtension(f);
            var dot = file.LastIndexOf('.');
            return dot > 0 ? file.Substring(0, dot) : file;
        }).Distinct().ToList();
        foreach (var name in names) {
            try {
                PackParts(dir, name);
            } catch (IOException) {
                // still open in another running copy of the game
            }
        }
    }

    private static string? PackParts(string dir, string name) {
        var keep = Path.Combine(dir, name + ".keep.part");
        var files = new List<string>();
        if (File.Exists(keep)) files.Add(keep);
        files.AddRange(Directory.GetFiles(dir, name + ".*.part").Where(f => f != keep).OrderBy(f => f, StringComparer.Ordinal));
        if (files.Count == 0) return null;
        var target = Path.Combine(dir, name + ".jsonl.gz");
        var tmp = target + ".tmp";
        using (var output = new GZipStream(new FileStream(tmp, FileMode.Create, FileAccess.Write), CompressionLevel.Optimal)) {
            foreach (var file in files) {
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
                input.CopyTo(output);
            }
        }

        if (File.Exists(target)) File.Delete(target);
        File.Move(tmp, target);
        foreach (var file in files) File.Delete(file);
        return target;
    }

    /// <summary>Keeps the newest recordings within <paramref name="maxBytes"/> (always at least the newest one).</summary>
    public static void Prune(string dir, long maxBytes) {
        if (!Directory.Exists(dir)) return;
        long total = 0;
        var newest = true;
        foreach (var file in new DirectoryInfo(dir).GetFiles("*.jsonl.gz").OrderByDescending(f => f.LastWriteTimeUtc)) {
            total += file.Length;
            if (!newest && total > maxBytes) file.Delete();
            newest = false;
        }
    }
}
