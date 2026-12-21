using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;

namespace SSMPTestHarness.Game;

/// <summary>
/// quest/get, quest/set, quest/snapshot, quest/restore: the hero's quest log entries (PlayerData.QuestCompletionData: HasBeenSeen, IsAccepted, CompletedCount, IsCompleted,
/// WasEverCompleted). Arena loaders can be gated by a quest (the Savage Beastfly arena loads only while 'Beastfly Hunt' is accepted), and recipes change it through reflect/call, which
/// neither the PlayerData snapshot (simple fields only) nor the undo log sees. boss-start takes a quest snapshot, boss-restore puts the entries back, whatever changed them.
/// A quest that had no entry before is restored to the all-false default (the game cannot remove an entry).
/// </summary>
internal sealed class QuestCommands {
    private static readonly Dictionary<string, Dictionary<string, JObject>> Snapshots = new();

    public void Register(CommandDispatcher d) {
        d.RegisterSync("quest/get", "Quest log entries. Args: name? (one quest; default all). Result: quests {name: {present, HasBeenSeen, IsAccepted, CompletedCount, IsCompleted, WasEverCompleted}}.", Get);
        d.RegisterSync("quest/set", "Write a quest entry in memory (save-touching: multiplayer save folder only; undo log: playerdata/undo reverts it). Args: name, and any of HasBeenSeen, IsAccepted, IsCompleted, WasEverCompleted (bool), CompletedCount (int); others keep their value.", Set);
        d.RegisterSync("quest/snapshot", "Remember quest entries under a name (read-only). Args: snapshot (required), names [quest names] or \"A,B\" (required). Result: names, stored {name: entry}.", Snapshot);
        d.RegisterSync("quest/restore", "Put the quest entries of a quest/snapshot back (save-touching, undo-logged). Args: snapshot (required). Result: restored [{name, before, after}], none (no such snapshot = not_found).", Restore);
    }

    private static JObject Describe(string name, QuestCompletionData.Completion c, bool present) => new() {
        ["present"] = present, ["HasBeenSeen"] = c.HasBeenSeen, ["IsAccepted"] = c.IsAccepted, ["CompletedCount"] = c.CompletedCount, ["IsCompleted"] = c.IsCompleted, ["WasEverCompleted"] = c.WasEverCompleted
    };

    private static QuestCompletionData Data() => PlayerData.instance?.QuestCompletionData ?? throw new HarnessException("not_in_game", "PlayerData.QuestCompletionData is not available");

    private static JObject Read(QuestCompletionData q, string name) => Describe(name, q.GetData(name), q.GetValidNames().Contains(name));

    private static QuestCompletionData.Completion FromJson(JToken j) => new() {
        HasBeenSeen = j.Value<bool?>("HasBeenSeen") ?? false, IsAccepted = j.Value<bool?>("IsAccepted") ?? false, CompletedCount = j.Value<int?>("CompletedCount") ?? 0,
        IsCompleted = j.Value<bool?>("IsCompleted") ?? false, WasEverCompleted = j.Value<bool?>("WasEverCompleted") ?? false
    };

    /// <summary>Writes an entry given as {HasBeenSeen,...}; used by quest/set, quest/restore and the undo of both.</summary>
    internal static void Write(string name, JToken entry) => Data().SetData(name, FromJson(entry));

    private static JToken Get(CommandRequest req) {
        var q = Data();
        var quests = new JObject();
        if (req.Str("name") is { Length: > 0 } one) quests[one] = Read(q, one);
        else foreach (var n in q.GetValidNames().OrderBy(x => x, StringComparer.Ordinal)) quests[n] = Read(q, n);
        return new JObject { ["quests"] = quests, ["count"] = quests.Count };
    }

    private static JToken Set(CommandRequest req) {
        var name = req.RequireStr("name");
        var q = Data();
        var before = Read(q, name);
        var after = (JObject) before.DeepClone();
        foreach (var k in new[] { "HasBeenSeen", "IsAccepted", "IsCompleted", "WasEverCompleted" }) if (req.Bool(k) is { } b) after[k] = b;
        if (req.Int("CompletedCount") is { } n) after["CompletedCount"] = n;
        Write(name, after);
        PersistenceCommands.RecordQuestChange(name, before, Read(q, name));
        return new JObject { ["name"] = name, ["before"] = before, ["after"] = Read(q, name), ["undoLogged"] = true };
    }

    private static JToken Snapshot(CommandRequest req) {
        var snap = req.RequireStr("snapshot");
        var names = (req.Args["names"] as JArray)?.Select(x => (string?) x).OfType<string>().ToList()
                    ?? req.Str("names")?.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList()
                    ?? throw new HarnessException("bad_args", "names [quest names] (or a comma separated string) is required");
        var q = Data();
        var stored = new Dictionary<string, JObject>();
        foreach (var n in names) stored[n] = Read(q, n);
        Snapshots[snap] = stored;
        return new JObject { ["snapshot"] = snap, ["names"] = new JArray(names), ["stored"] = JObject.FromObject(stored) };
    }

    private static JToken Restore(CommandRequest req) {
        var snap = req.RequireStr("snapshot");
        if (!Snapshots.TryGetValue(snap, out var stored)) throw new HarnessException("not_found", $"no quest snapshot '{snap}' (quest/snapshot first)");
        var q = Data();
        var restored = new JArray();
        foreach (var (name, entry) in stored) {
            var now = Read(q, name);
            if (JToken.DeepEquals(Strip(now), Strip(entry))) continue;
            Write(name, entry);
            PersistenceCommands.RecordQuestChange(name, now, entry);
            restored.Add(new JObject { ["name"] = name, ["before"] = now, ["after"] = Read(q, name) });
        }

        return new JObject { ["snapshot"] = snap, ["restored"] = restored, ["count"] = restored.Count };
    }

    private static JObject Strip(JObject o) { var c = (JObject) o.DeepClone(); c.Remove("present"); return c; }
}
