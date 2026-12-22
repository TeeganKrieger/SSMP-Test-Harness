using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Unity-free rules of save/snapshot and save/restore-snapshot (selftested): which folders may be touched, valid snapshot names and slots, which files belong to
/// a save slot, and path resolution that cannot leave a folder. All checks are lexical (no file system), so they behave the same on Windows and in `harness selftest`.
///
/// What the game writes per slot N (DesktopPlatform.WriteSaveSlot, DesktopSaveRestoreHandler, decompiled): user{N}.dat (primary; written through user{N}.dat.new and
/// File.Replace), the rotating backups user{N}.dat.bak{K} (up to 3), version backups user{N}_{gameVersion}.dat, and the restore points folder Restore_Points{N}/ with
/// restoreData{M}.dat and NODELrestoreData{M}.dat. SSMP's multiplayer folder (`&lt;default save dir&gt;/ssmp`) also holds SSMP's own settings and shared.dat: not per slot, never touched here.
/// </summary>
public static class SaveSnapshotPolicy {
    public const int FirstSlot = 1;
    public const int LastSlot = 4;

    /// <summary>
    /// Last hidden test slot. Slots 5 and 6 exist only in this harness (tests with 5 or 6 games; no UI) and only while SSMP's multiplayer save folder is stably
    /// active: the <c>hidden</c> argument of the checks below, decided by the caller at every call, never cached. File name matching (<see cref="IsSlotFile"/>)
    /// knows them always: it is not a permission.
    /// </summary>
    public const int LastHiddenSlot = 6;
    public const int MaxNameLength = 100;

    /// <summary>Folder name of SSMP's multiplayer saves inside the game's save directory (MultiplayerSaveLocation.FolderName).</summary>
    public const string MultiplayerFolderName = "ssmp";

    private static readonly Regex NameRx = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled);
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase) {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Null = valid. A snapshot name is one folder name: letters, digits, '.', '_', '-', starting with a letter or digit, no "..", no trailing dot, no device names.</summary>
    public static string? CheckName(string? name) {
        if (string.IsNullOrEmpty(name)) return "snapshot name is required";
        if (name!.Length > MaxNameLength) return $"snapshot name is longer than {MaxNameLength} characters";
        if (!NameRx.IsMatch(name)) return "snapshot name may only contain letters, digits, '.', '_' and '-' and must start with a letter or digit (no path separators)";
        if (name.Contains("..")) return "snapshot name must not contain '..'";
        if (name.EndsWith(".", StringComparison.Ordinal)) return "snapshot name must not end with '.'";
        if (ReservedDeviceNames.Contains(name.Split('.')[0])) return $"'{name}' is a reserved device name";
        return null;
    }

    public static bool IsHiddenSlot(int slot) => slot is > LastSlot and <= LastHiddenSlot;

    /// <summary>A slot number that has files at all (1..6), whatever folder is active.</summary>
    public static bool IsSlotNumber(int slot) => slot is >= FirstSlot and <= LastHiddenSlot;

    /// <summary>1..4 always; 5 and 6 only with <paramref name="hidden"/> (multiplayer folder active now).</summary>
    public static bool IsValidSlot(int slot, bool hidden = false) => slot >= FirstSlot && slot <= LastSlotFor(hidden);

    public static int LastSlotFor(bool hidden) => hidden ? LastHiddenSlot : LastSlot;

    /// <summary>Null = valid. The message for a slot that <see cref="IsValidSlot"/> refuses.</summary>
    public static string? CheckSlot(int slot, bool hidden = false) {
        if (IsValidSlot(slot, hidden)) return null;
        if (slot == 0) return $"slot 0 is not a multiplayer save slot (slots are {FirstSlot}..{LastSlotFor(hidden)})";
        if (IsHiddenSlot(slot)) return $"unknown slot {slot} while SSMP's multiplayer save folder is not active: the hidden test slots {LastSlot + 1}..{LastHiddenSlot} exist only there (open the multiplayer menu first: ssmp/open-menu)";
        return $"unknown slot {slot} (slots are {FirstSlot}..{LastSlotFor(hidden)})";
    }

    /// <summary>
    /// The game asks <c>Platform.IsSaveSlotIndexValid</c>: its own answer is kept, except that a hidden slot becomes valid while the multiplayer folder is active.
    /// <paramref name="multiplayerActive"/> is only asked for slots 5 and 6.
    /// </summary>
    public static bool GameSlotValid(int slot, bool gameAnswer, Func<bool> multiplayerActive) => gameAnswer || (IsHiddenSlot(slot) && multiplayerActive());

    /// <summary>
    /// Null = valid. Slots are required (no default): a non-empty list of distinct slots 1..4 (1..6 with <paramref name="hidden"/>). Slot 0 (user.dat) and anything
    /// outside is refused. <paramref name="ordered"/> = the slots, ascending.
    /// </summary>
    public static string? CheckSlots(IReadOnlyCollection<int>? slots, out List<int> ordered, bool hidden = false) {
        ordered = new List<int>();
        if (slots == null || slots.Count == 0) return "slots is required (a list such as [3,4]); there is no default";
        foreach (var s in slots) {
            if (CheckSlot(s, hidden) is { } bad) return bad;
            if (ordered.Contains(s)) return $"slot {s} is listed twice";
            ordered.Add(s);
        }

        ordered.Sort();
        return null;
    }

    // Lexical paths ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Normal form of an absolute path for comparisons: '/' separators, no '.', '..' resolved, no trailing '/', null when the path is not absolute
    /// ("C:/x", "C:\x", "/x", "//server/share") or '..' climbs above the root. Case is kept (compare with <see cref="SamePath"/>).
    /// </summary>
    public static string? Lexical(string? path) {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path!.Replace('\\', '/');
        string root;
        string rest;
        if (p.Length >= 3 && char.IsLetter(p[0]) && p[1] == ':' && p[2] == '/') { root = p.Substring(0, 2).ToUpperInvariant() + "/"; rest = p.Substring(3); }
        else if (p.StartsWith("//", StringComparison.Ordinal)) { root = "//"; rest = p.Substring(2); }
        else if (p.StartsWith("/", StringComparison.Ordinal)) { root = "/"; rest = p.Substring(1); }
        else return null;
        var parts = new List<string>();
        foreach (var seg in rest.Split('/')) {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..") {
                if (parts.Count == 0) return null;
                parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(seg);
        }

        return root + string.Join("/", parts);
    }

    public static bool SamePath(string a, string b) => string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="child"/> is <paramref name="parent"/> or below it (both in <see cref="Lexical"/> form).</summary>
    public static bool IsInside(string child, string parent) {
        var c = child.TrimEnd('/');
        var p = parent.TrimEnd('/');
        return string.Equals(c, p, StringComparison.OrdinalIgnoreCase) || c.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string Parent(string lexical) {
        var i = lexical.LastIndexOf('/');
        return i <= 0 ? lexical.Substring(0, Math.Max(i + 1, 1)) : lexical.Substring(0, i);
    }

    private static string Leaf(string lexical) => lexical.Substring(lexical.LastIndexOf('/') + 1);

    /// <summary>
    /// Null = ok. The multiplayer save folder must be resolved, absolute, SSMP's own `ssmp` folder, and not the real default save folder
    /// (<paramref name="defaultDir"/>, SSMP's unswapped save dir; when known the multiplayer folder must be exactly its `ssmp` subfolder).
    /// This is the pattern of save/read, applied to writes too, with no override.
    /// </summary>
    public static string? CheckSaveFolders(string? multiplayerDir, string? defaultDir) {
        if (string.IsNullOrWhiteSpace(multiplayerDir)) return "SSMP's multiplayer save folder is unknown (SSMP not present or not initialised)";
        var mp = Lexical(multiplayerDir);
        if (mp == null) return $"the multiplayer save folder '{multiplayerDir}' is not an absolute path";
        if (!string.Equals(Leaf(mp), MultiplayerFolderName, StringComparison.OrdinalIgnoreCase)) return $"'{multiplayerDir}' is not SSMP's '{MultiplayerFolderName}' folder";
        if (!string.IsNullOrWhiteSpace(defaultDir)) {
            var def = Lexical(defaultDir);
            if (def == null) return $"the default save folder '{defaultDir}' is not an absolute path";
            if (SamePath(mp, def)) return "the multiplayer save folder equals the default save folder";
            if (IsInside(def, mp)) return "the multiplayer save folder contains the default save folder";
            if (!SamePath(Parent(mp), def)) return $"the multiplayer save folder is not the '{MultiplayerFolderName}' subfolder of the default save folder";
        }

        return null;
    }

    /// <summary>Null = ok. The snapshot folder must be absolute and outside both the multiplayer save folder and the default save folder (neither inside the other).</summary>
    public static string? CheckSnapshotRoot(string? root, string multiplayerDir, string? defaultDir) {
        if (string.IsNullOrWhiteSpace(root)) return "the snapshot folder is not set";
        var r = Lexical(root);
        if (r == null) return $"the snapshot folder '{root}' is not an absolute path";
        var mp = Lexical(multiplayerDir) ?? throw new ArgumentException("multiplayerDir must be absolute", nameof(multiplayerDir));
        if (IsInside(r, mp)) return "the snapshot folder must be outside the multiplayer save folder";
        if (IsInside(mp, r)) return "the snapshot folder must not contain the multiplayer save folder";
        if (!string.IsNullOrWhiteSpace(defaultDir) && Lexical(defaultDir) is { } def) {
            if (IsInside(r, def)) return "the snapshot folder must be outside the default save folder";
            if (IsInside(def, r)) return "the snapshot folder must not contain the default save folder";
        }

        return null;
    }

    /// <summary>
    /// Joins <paramref name="relative"/> (forward or back slashes) onto <paramref name="baseDir"/> without ever leaving it. Null error = ok, <paramref name="full"/> = the path
    /// ('/' separators). Refused: empty, rooted, drive letters / ':', '.' or '..' segments, empty segments, characters that Windows forbids, trailing dots or spaces in a segment.
    /// </summary>
    public static string? ResolveInside(string baseDir, string? relative, out string full) {
        full = "";
        var b = Lexical(baseDir);
        if (b == null) return "base folder is not an absolute path";
        if (string.IsNullOrEmpty(relative)) return "empty path";
        var rel = relative!.Replace('\\', '/');
        if (rel.StartsWith("/", StringComparison.Ordinal)) return $"'{relative}' is rooted";
        foreach (var seg in rel.Split('/')) {
            if (seg.Length == 0) return $"'{relative}' has an empty path segment";
            if (seg is "." or "..") return $"'{relative}' contains '{seg}'";
            if (seg.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 || seg.Any(char.IsControl)) return $"'{relative}' contains a character that is not allowed";
            if (seg.EndsWith(".", StringComparison.Ordinal) || seg.EndsWith(" ", StringComparison.Ordinal)) return $"'{relative}' has a segment ending in '.' or ' '";
        }

        full = b.TrimEnd('/') + "/" + rel;
        return Lexical(full) is { } check && IsInside(check, b) && !SamePath(check, b) ? null : $"'{relative}' leaves the folder";
    }

    // Slot files ------------------------------------------------------------------------------------------------------------------

    public static string PrimaryFile(int slot) => $"user{slot}.dat";

    /// <summary>Relative name (forward slashes) of the restore points folder of a slot.</summary>
    public static string RestorePointsFolder(int slot) => $"Restore_Points{slot}";

    /// <summary>
    /// True when a file (path relative to the multiplayer folder, '/' or '\') belongs to slot <paramref name="slot"/>: user{N}.dat, user{N}.dat.bak[K], user{N}_{version}.dat,
    /// Restore_Points{N}/[NODEL]restoreData{M}.dat. Never the temp files (.new, .harness-tmp), .del, other slots, shared.dat or SSMP's settings.
    /// </summary>
    public static bool IsSlotFile(int slot, string? relative) {
        if (!IsSlotNumber(slot) || string.IsNullOrEmpty(relative)) return false;
        var rel = relative!.Replace('\\', '/');
        var n = slot.ToString();
        if (rel == $"user{n}.dat") return true;
        if (Regex.IsMatch(rel, $@"^user{n}\.dat\.bak[0-9]*$")) return true;
        if (Regex.IsMatch(rel, $@"^user{n}_[A-Za-z0-9._+-]+\.dat$")) return true;
        return Regex.IsMatch(rel, $@"^Restore_Points{n}/(NODEL)?restoreData[0-9]+\.dat$");
    }

    /// <summary>
    /// save/read's `file` argument: null = ok. Only a file that belongs to the slot (<see cref="IsSlotFile"/>: user{N}.dat, backups, version backups, Restore_Points{N}/...) is accepted,
    /// slot 1..4 only (1..6 with <paramref name="hidden"/>); the path is then resolved inside <paramref name="baseDir"/> (the multiplayer folder, or a snapshot's files folder) with <see cref="ResolveInside"/>.
    /// <paramref name="rel"/> = the name with '/' separators.
    /// </summary>
    public static string? ResolveSlotFile(string baseDir, int slot, string? file, out string rel, out string full, bool hidden = false) {
        rel = ""; full = "";
        if (CheckSlot(slot, hidden) is { } bad) return "file/snapshot/list: " + bad;
        rel = string.IsNullOrEmpty(file) ? PrimaryFile(slot) : file!.Replace('\\', '/');
        if (!IsSlotFile(slot, rel)) return $"'{file}' is not a file of slot {slot} (allowed: user{slot}.dat, user{slot}.dat.bak*, user{slot}_<version>.dat, Restore_Points{slot}/[NODEL]restoreData<N>.dat; list=true shows them)";
        return ResolveInside(baseDir, rel, out full);
    }

    /// <summary>Which slot a snapshot file name belongs to (1..6), 0 when none.</summary>
    public static int SlotOfFile(string? relative) {
        for (var s = FirstSlot; s <= LastHiddenSlot; s++) if (IsSlotFile(s, relative)) return s;
        return 0;
    }

    // Restore into another slot ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// The slot pairs of a restore. <paramref name="targets"/> = the slots written (checked like <see cref="CheckSlots"/>), <paramref name="from"/> = null (every slot
    /// from itself) or the snapshot's slot for each target, in the order the targets were given. A slot may only be filled from ANOTHER slot when it is a hidden
    /// slot (5/6): real slots 1..4 never receive another slot's files. <paramref name="pairs"/> is ordered by target.
    /// </summary>
    public static string? CheckRestoreMap(IReadOnlyList<int>? targets, IReadOnlyList<int>? from, bool hidden, out List<(int From, int To)> pairs) {
        pairs = new List<(int From, int To)>();
        var err = CheckSlots(targets?.ToList(), out _, hidden);
        if (err != null) return err;
        if (from != null && from.Count != targets!.Count) return $"fromSlots needs one entry per slot ({targets.Count}), got {from.Count}";
        for (var i = 0; i < targets!.Count; i++) {
            var to = targets[i];
            var source = from?[i] ?? to;
            if (source != to) {
                if (!IsHiddenSlot(to)) return $"slot {to} can only be restored from itself: copying slot {source} into another slot is allowed for the hidden targets {LastSlot + 1}..{LastHiddenSlot} only";
                if (CheckSlot(source, hidden) is { } bad) return "fromSlots: " + bad;
            }

            pairs.Add((source, to));
        }

        pairs.Sort((a, b) => a.To.CompareTo(b.To));
        return null;
    }

    /// <summary>The name a slot file of slot <paramref name="from"/> has in slot <paramref name="to"/>. <paramref name="rel"/> must be <see cref="IsSlotFile"/> of <paramref name="from"/>.</summary>
    public static string MapSlotFile(string rel, int from, int to) {
        var r = rel.Replace('\\', '/');
        if (!IsSlotFile(from, r)) throw new ArgumentException($"'{rel}' is not a file of slot {from}", nameof(rel));
        var folder = RestorePointsFolder(from) + "/";
        return r.StartsWith(folder, StringComparison.Ordinal)
            ? RestorePointsFolder(to) + "/" + r.Substring(folder.Length)
            : $"user{to}" + r.Substring($"user{from}".Length);
    }

    // Emptying slots / restore of slots that were empty ---------------------------------------------------------------------------

    /// <summary>
    /// Null = valid. Like <see cref="CheckSlots"/>, plus: slot 1 holds a copy of the user's 100% save in the harness setup and is refused unless
    /// <paramref name="allowSlot1"/> is given explicitly.
    /// </summary>
    public static string? CheckEmptySlots(IReadOnlyCollection<int>? slots, bool allowSlot1, out List<int> ordered, bool hidden = false) {
        var err = CheckSlots(slots, out ordered, hidden);
        if (err != null) return err;
        if (ordered.Contains(1) && !allowSlot1) return "slot 1 holds a copy of the 100% save: it is only emptied with the explicit extra argument allowSlot1=true";
        return null;
    }

    /// <summary>Name of the snapshot that save/empty-slot takes first: pre-empty-yyyyMMdd-HHmmss-slots3-4.</summary>
    public static string PreEmptyName(DateTime utc, IReadOnlyCollection<int> slots) => $"pre-empty-{utc:yyyyMMdd-HHmmss}-slots{string.Join("-", slots)}";

    /// <summary>Name of the folder under replaced/ that receives the emptied files: emptied-yyyyMMdd-HHmmss-slots3-4.</summary>
    public static string EmptiedName(DateTime utc, IReadOnlyCollection<int> slots) => $"emptied-{utc:yyyyMMdd-HHmmss}-slots{string.Join("-", slots)}";

    /// <summary>Name of the folder under replaced/ that receives the files a restore moved away (moveExtra): extra-yyyyMMdd-HHmmss-NAME.</summary>
    public static string ExtraName(DateTime utc, string snapshotName) => $"extra-{utc:yyyyMMdd-HHmmss}-{(snapshotName.Length > 40 ? snapshotName.Substring(0, 40) : snapshotName)}";

    /// <summary>
    /// Slots of a restore that the snapshot cannot serve. A slot the snapshot holds is fine; a slot the snapshot recorded as EMPTY is fine only with
    /// <paramref name="moveExtra"/> (restoring it = moving the slot's current files away); anything else is missing.
    /// </summary>
    public static List<int> RestoreMissingSlots(IEnumerable<int> wanted, ICollection<int> snapshotSlots, ICollection<int> snapshotEmptySlots, bool moveExtra) =>
        wanted.Where(s => !snapshotSlots.Contains(s) && !(moveExtra && snapshotEmptySlots.Contains(s))).ToList();

    // Misc ------------------------------------------------------------------------------------------------------------------------

    public static string Sha256Hex(byte[] bytes) {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>Name of the automatic pre-restore backup (a normal snapshot): pre-restore-yyyyMMdd-HHmmss-NAME (NAME cut to 40 characters).</summary>
    public static string PreRestoreName(DateTime utc, string snapshotName) {
        var n = snapshotName.Length > 40 ? snapshotName.Substring(0, 40) : snapshotName;
        return $"pre-restore-{utc:yyyyMMdd-HHmmss}-{n}";
    }
}
