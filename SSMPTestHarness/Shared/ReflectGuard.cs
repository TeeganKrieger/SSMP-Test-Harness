using System;
using System.Text.RegularExpressions;

namespace SSMPTestHarness.Shared;

/// <summary>
/// Denylist for the generic reflect/* commands (Unity-free so `harness selftest` can test it). Reflection must never be a way
/// around SaveGuard, so anything that can write/delete save data, touch the file system, start processes, load code or
/// leave the game is refused by type and by member name. See README "Driver guide: fixing blocked scenarios".
///
///  * Denied types (full name prefix or regex): System.IO.*, System.Diagnostics.* (Process), System.Reflection.* (Assembly.Load,
///    MethodInfo.Invoke...), System.Runtime.*, System.Net.*, System.Type/Activator/AppDomain/Environment/Delegate, UnityEngine.Application
///    (persistentDataPath, Quit), UnityEngine.PlayerPrefs/JsonUtility/Windows/Networking, BepInEx.*, HarmonyLib.*, SSMPTestHarness.*,
///    Newtonsoft.*, Mono.*, and any type whose name starts with Platform or contains SaveGame, SaveSlot, SaveProvider, SaveManager, FileUtil,
///    FileSystem, Storage, SaveRestore.
///  * Denied members (any type): names starting with Save, Write, Delete, Erase, Quit, Exit, Kill, Serialize, Deserialize, Dump or
///    ClearSave/ClearSlot, and names containing SaveGame, SaveSlot, SaveFile, WriteSave, DeleteSave, LoadAssembly, LoadFrom, LoadFile,
///    Process, Shell.
///  * In the default (non-multiplayer) save folder every mutating reflect/go/fsm op is refused anyway (SaveGuard); reflect/call is
///    treated as mutating unless the method name looks like a getter (<see cref="LooksReadOnly"/>).
/// </summary>
public static class ReflectGuard {
    private static readonly string[] DeniedNamespaces = [
        "System.IO", "System.Diagnostics", "System.Reflection", "System.Runtime", "System.Net", "System.Security",
        "UnityEngine.Windows", "UnityEngine.Networking", "UnityEngine.Application", "UnityEngine.PlayerPrefs", "UnityEngine.JsonUtility",
        "UnityEngine.Resources", "UnityEngine.SceneManagement.SceneUtility", "BepInEx", "HarmonyLib", "MonoMod", "Mono.", "SSMPTestHarness", "Newtonsoft"
    ];

    private static readonly string[] DeniedExactTypes = [
        "System.Type", "System.Activator", "System.AppDomain", "System.Environment", "System.Delegate", "System.MulticastDelegate",
        "System.GC", "System.Console", "System.Buffer", "System.IntPtr", "System.UIntPtr"
    ];

    private static readonly Regex DeniedTypeName = new(
        @"(^I?Platform|SaveGame|SaveSlot|SaveProvider|SaveManager|SaveRestore|FileUtil|FileSystem|Storage)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DeniedMemberPrefix = new(
        @"^(Save|Write|Delete|Erase|Quit|Exit|Kill|Serialize|Deserialize|Dump|ClearSave|ClearSlot)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DeniedMemberContains = new(
        @"(SaveGame|SaveSlot|SaveFile|WriteSave|DeleteSave|LoadAssembly|LoadFrom|LoadFile|Process|Shell|SetPlatform)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReadOnlyMethod = new(
        @"^(get_|Get|Is|Has|Can|Find|Contains|To|Equals|Count|Peek|Compare|Distance|Dot)", RegexOptions.Compiled);

    /// <summary>Reason string if the type may not be touched through reflection, else null.</summary>
    public static string? CheckType(string? fullName) {
        if (string.IsNullOrEmpty(fullName)) return null;
        foreach (var ns in DeniedNamespaces) {
            if (fullName == ns || fullName.StartsWith(ns.EndsWith('.') ? ns : ns + ".", StringComparison.Ordinal)) {
                return $"type {fullName} is on the reflect denylist (namespace/type {ns})";
            }
        }

        foreach (var t in DeniedExactTypes) {
            if (fullName == t) return $"type {fullName} is on the reflect denylist";
        }

        var simple = fullName[(fullName.LastIndexOf('.') + 1)..];
        if (DeniedTypeName.IsMatch(simple)) return $"type {fullName} is on the reflect denylist (save/platform/storage related name)";
        return null;
    }

    /// <summary>Reason string if the member may not be used (on any type), else null.</summary>
    public static string? CheckMember(string? declaringType, string member) {
        var t = CheckType(declaringType);
        if (t != null) return t;
        var m = member.StartsWith("get_", StringComparison.Ordinal) || member.StartsWith("set_", StringComparison.Ordinal) ? member[4..] : member;
        if (DeniedMemberPrefix.IsMatch(m) || DeniedMemberContains.IsMatch(m)) {
            return $"member {declaringType}.{member} is on the reflect denylist (save/IO/process/exit related name)";
        }

        return null;
    }

    /// <summary>
    /// Methods that switch the equipped crest without telling the hero (no TOOL EQUIPS CHANGED event): the hero keeps the previous crest's
    /// config, plays the new crest's bind clips with the old config and the game process dies natively. crest/equip does it right.
    /// </summary>
    private static readonly string[] CrestSwitchMethods = ["SetEquippedCrest"];

    /// <summary>Refusal text when a reflect/call would switch the crest the raw way, else null. <paramref name="allowRaw"/> = the caller's explicit override.</summary>
    public static string? CheckCrestCall(string? declaringType, string method, bool allowRaw) {
        if (allowRaw || Array.IndexOf(CrestSwitchMethods, method) < 0) return null;
        return $"{declaringType}.{method} changes the crest without refreshing the hero's config (binding afterwards crashes the game process): " +
               "use the crest/equip command {name} (SetEquippedCrest + SendEquippedChangedEvent + verification); pass allowRawCrestSet=true to call it anyway";
    }

    /// <summary>True when a method name looks like a pure query (allowed in the default save folder; everything else is a mutation).</summary>
    public static bool LooksReadOnly(string method) => ReadOnlyMethod.IsMatch(method);
}
