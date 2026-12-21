using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using SSMPTestHarness.Core;
using UnityEngine;

namespace SSMPTestHarness.Game;

/// <summary>
/// tools/list, tools/equip, tools/use: the hero's tools (ToolItemManager) and using one the way the tool button does. From the game
/// (decompiled): ToolItemManager.GetUnlockedTools / GetToolByName / GetEquippedToolsForCrest / SetEquippedTools(crestId, names per slot);
/// the Quick Cast button runs HeroController.GetWillThrowTool (picks the tool bound to Up/Down/Neutral) then the private ThrowTool(isAutoThrow=false),
/// which checks the cooldown (canThrowTime) and CanThrowTool (silk / amount), spawns the tool object / fires the skill FSM event and consumes it.
/// tools/use sets the private willThrowTool to the named (equipped, attack-type) tool and calls ThrowTool, so every hook SSMP has on tool usage fires.
/// </summary>
internal sealed class ToolCommands {
    private const BindingFlags Priv = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

    public void Register(CommandDispatcher d) {
        d.RegisterSync("tools/list",
            "Tools of the hero: every unlocked tool (name, display, type red|blue|yellow|skill, equipped, binding (attack tools) = neutral|up|down, amountLeft/storage, isEmpty) and the " +
            "current crest's slots (index, type, binding, locked, equipped tool name). Args: all=false (true = also locked/not-owned tools).",
            ToolsList);
        d.RegisterSync("tools/equip",
            "Equip a tool into a slot of the current crest (in memory, like the inventory does; save-touching, so only with the multiplayer save folder). Args: name (ToolItem name, e.g. \"Curve Claws\"; case-insensitive, " +
            "display name also accepted), slot? (crest slot index; default: first empty slot of the tool's type, else the first slot of that type). Result: slot, previous, equipped list.",
            ToolsEquip);
        d.RegisterSync("tools/use",
            "Use/throw an equipped attack tool (red tool or skill) as if the tool button was pressed: the hero throws it (animation, object, silk/amount cost) and SSMP sends the tool effect. Args: name. " +
            "Fails with not_equipped, not_attack_tool, cannot_throw (cooldown/silk/empty/hero busy; says why). Result: thrown, isToolThrowing, amount/silk before/after.",
            ToolsUse);
        d.RegisterSync("tools/unlock",
            "Unlock tools in memory (no popup/tutorial/replacement, like the game's infinite-tool code writes the saved data) so tool sync can be tested on saves that do not own them; save-touching, so only with the multiplayer save folder. " +
            "Args: name (tool name or display name, or \"all\") or all=true; refill=true (also set the ammo of every touched tool to its storage amount; with all also tools already owned); type? (red|blue|yellow|skill, filter for all). " +
            "Unlocking does NOT equip (use tools/equip). Recorded in the undo log: playerdata/undo reverts it. Result: unlocked, refilled, alreadyOwned, skipped [{name,reason}], count, undoLogged.",
            ToolsUnlock);
    }

    private static JObject DataToJson(ToolItemsData.Data d) => new() {
        ["isUnlocked"] = d.IsUnlocked, ["isHidden"] = d.IsHidden, ["amountLeft"] = d.AmountLeft, ["hasBeenSeen"] = d.HasBeenSeen, ["hasBeenSelected"] = d.HasBeenSelected
    };

    private static ToolItemsData.Data DataFromJson(JToken j) {
        var d = new ToolItemsData.Data {
            IsUnlocked = j.Value<bool?>("isUnlocked") ?? false, IsHidden = j.Value<bool?>("isHidden") ?? false, AmountLeft = j.Value<int?>("amountLeft") ?? 0,
            HasBeenSeen = j.Value<bool?>("hasBeenSeen") ?? false, HasBeenSelected = j.Value<bool?>("hasBeenSelected") ?? false
        };
        return d;
    }

    /// <summary>Writes saved tool data (the underlying call of ToolItem.SavedData) and refreshes the inventory/tool UI; used by tools/unlock and its undo.</summary>
    internal static void RestoreToolData(string toolName, JToken data) {
        PlayerData.instance.SetToolData(toolName, DataFromJson(data));
        RefreshToolUi(ToolItemManager.GetToolByName(toolName));
    }

    private static void RefreshToolUi(ToolItem? tool) {
        try {
            if (tool != null) {
                var b = ToolItemManager.GetAttackToolBinding(tool);
                if (b.HasValue) ToolItemManager.ReportBoundAttackToolUpdated(b.Value);
            }
        } catch (Exception) { /* UI refresh only */ }
        try { ToolItemManager.IncrementVersion(); } catch (Exception) { /* ignore */ }
        try { CollectableItemManager.IncrementVersion(); } catch (Exception) { /* ignore */ }
        try { ToolItemManager.SendEquippedChangedEvent(true); } catch (Exception) { /* ignore */ }
    }

    private static JToken ToolsUnlock(CommandRequest req) {
        var name = req.Str("name");
        var all = req.Bool("all") ?? false;
        if (string.Equals(name, "all", StringComparison.OrdinalIgnoreCase)) all = true;
        if (!all && string.IsNullOrEmpty(name)) throw new HarnessException("bad_args", "give name (tool name, display name or \"all\") or all=true");
        var refill = req.Bool("refill") ?? true;
        var typeArg = req.Str("type")?.ToLowerInvariant();
        if (typeArg != null && typeArg != "red" && typeArg != "blue" && typeArg != "yellow" && typeArg != "skill") throw new HarnessException("bad_args", "type must be red|blue|yellow|skill");
        List<ToolItem> targets;
        if (all) targets = ToolItemManager.GetAllTools().Where(t => t != null && (typeArg == null || TypeName(t.Type) == typeArg)).ToList();
        else targets = new List<ToolItem> { Find(name!) ?? throw new HarnessException("not_found", $"no tool named '{name}' (tools/list all=true lists them)") };
        var unlocked = new JArray(); var refilled = new JArray(); var already = new JArray(); var skipped = new JArray();
        var count = 0;
        var pd = PlayerData.instance;
        foreach (var tool in targets) {
            try {
                var old = pd.GetToolData(tool.name);
                var nw = old;
                var wasOwned = old.IsUnlocked;
                nw.IsUnlocked = true;
                nw.IsHidden = false;
                if (refill) nw.AmountLeft = ToolItemManager.GetToolStorageAmount(tool);
                var oldJ = DataToJson(old); var newJ = DataToJson(nw);
                if (JToken.DeepEquals(oldJ, newJ)) { if (wasOwned) already.Add(tool.name); continue; }
                pd.SetToolData(tool.name, nw);
                RefreshToolUi(tool);
                PersistenceCommands.RecordToolChange(tool.name, oldJ, newJ);
                count++;
                if (!wasOwned) unlocked.Add(tool.name); else already.Add(tool.name);
                if (old.AmountLeft != nw.AmountLeft) refilled.Add(tool.name);
            } catch (Exception e) { skipped.Add(new JObject { ["name"] = tool?.name, ["reason"] = e.GetType().Name + ": " + e.Message }); }
        }

        return new JObject { ["unlocked"] = unlocked, ["refilled"] = refilled, ["alreadyOwned"] = already, ["skipped"] = skipped, ["count"] = count, ["undoLogged"] = true };
    }

    private static string DisplayOf(ToolItem t) {
        try { return t.DisplayName.ToString() ?? ""; } catch (Exception) { return ""; }
    }

    internal static ToolItem? Find(string name) {
        var t = ToolItemManager.GetToolByName(name);
        if (t != null) return t;
        return ToolItemManager.GetAllTools().FirstOrDefault(x => x != null && (string.Equals(x.name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(DisplayOf(x), name, StringComparison.OrdinalIgnoreCase)));
    }

    private static string TypeName(ToolItemType t) => t == ToolItemType.Skill ? "skill" : t.ToString().ToLowerInvariant();

    private static JObject Describe(ToolItem t) {
        var o = new JObject { ["name"] = t.name, ["display"] = DisplayOf(t), ["type"] = TypeName(t.Type), ["unlocked"] = t.IsUnlocked };
        try { o["equipped"] = t.IsEquipped; } catch (Exception) { /* ignore */ }
        try { var b = ToolItemManager.GetAttackToolBinding(t); o["binding"] = b?.ToString().ToLowerInvariant(); } catch (Exception) { /* ignore */ }
        try { o["amountLeft"] = t.SavedData.AmountLeft; o["isEmpty"] = t.IsEmpty; } catch (Exception) { /* ignore */ }
        return o;
    }

    private static JToken ToolsList(CommandRequest req) {
        var all = req.Bool("all") ?? false;
        var tools = (all ? ToolItemManager.GetAllTools() : ToolItemManager.GetUnlockedTools()).Where(t => t != null).Select(Describe);
        var crestId = PlayerData.instance.CurrentCrestID;
        var crest = ToolItemManager.GetCrestByName(crestId);
        var equipped = ToolItemManager.GetEquippedToolsForCrest(crestId);
        var slots = new JArray();
        if (crest != null) {
            for (var i = 0; i < crest.Slots.Length; i++) {
                var s = crest.Slots[i];
                slots.Add(new JObject {
                    ["index"] = i, ["type"] = TypeName(s.Type), ["binding"] = s.Type.IsAttackType() ? s.AttackBinding.ToString().ToLowerInvariant() : null,
                    ["locked"] = s.IsLocked, ["equipped"] = equipped != null && i < equipped.Count ? equipped[i]?.name : null
                });
            }
        }

        return new JObject { ["crest"] = crestId, ["slots"] = slots, ["tools"] = new JArray(tools) };
    }

    private static JToken ToolsEquip(CommandRequest req) {
        var name = req.RequireStr("name");
        var tool = Find(name) ?? throw new HarnessException("not_found", $"no tool named '{name}' (tools/list all=true lists them)");
        if (!tool.IsUnlocked) throw new HarnessException("not_owned", $"tool '{tool.name}' is not unlocked");
        var crestId = PlayerData.instance.CurrentCrestID;
        var crest = ToolItemManager.GetCrestByName(crestId) ?? throw new HarnessException("not_found", $"crest '{crestId}' not found");
        var equipped = ToolItemManager.GetEquippedToolsForCrest(crestId);
        var names = new List<string>(crest.Slots.Length);
        for (var i = 0; i < crest.Slots.Length; i++) names.Add(equipped != null && i < equipped.Count && equipped[i] != null ? equipped[i].name : string.Empty);
        var slot = req.Int("slot");
        if (slot == null) {
            int firstOfType = -1, firstEmpty = -1;
            for (var i = 0; i < crest.Slots.Length; i++) {
                if (crest.Slots[i].Type != tool.Type || crest.Slots[i].IsLocked) continue;
                if (firstOfType < 0) firstOfType = i;
                if (firstEmpty < 0 && names[i].Length == 0) firstEmpty = i;
            }

            slot = firstEmpty >= 0 ? firstEmpty : firstOfType;
            if (slot < 0) throw new HarnessException("no_slot", $"crest '{crestId}' has no unlocked {TypeName(tool.Type)} slot");
        }

        if (slot < 0 || slot >= crest.Slots.Length) throw new HarnessException("bad_args", $"slot must be 0..{crest.Slots.Length - 1}");
        if (crest.Slots[slot.Value].Type != tool.Type) throw new HarnessException("bad_args", $"slot {slot} is a {TypeName(crest.Slots[slot.Value].Type)} slot, '{tool.name}' is {TypeName(tool.Type)}");
        // The same tool cannot sit in two slots.
        for (var i = 0; i < names.Count; i++) if (names[i] == tool.name) names[i] = string.Empty;
        var previous = names[slot.Value];
        names[slot.Value] = tool.name;
        ToolItemManager.SetEquippedTools(crestId, names);
        ToolItemManager.SendEquippedChangedEvent();
        return new JObject { ["tool"] = tool.name, ["slot"] = slot, ["previous"] = previous.Length == 0 ? null : previous, ["equipped"] = new JArray(names) };
    }

    private static JToken ToolsUse(CommandRequest req) {
        var name = req.RequireStr("name");
        var hero = SceneMapCommands.RequireHero();
        var tool = Find(name) ?? throw new HarnessException("not_found", $"no tool named '{name}'");
        var binding = ToolItemManager.GetAttackToolBinding(tool);
        if (!tool.Type.IsAttackType()) throw new HarnessException("not_attack_tool", $"'{tool.name}' is a {TypeName(tool.Type)} tool: only red tools and skills are thrown with the tool button");
        if (binding == null) throw new HarnessException("not_equipped", $"'{tool.name}' is not equipped in an attack slot of the current crest (tools/equip first)");
        var t = typeof(HeroController);
        var willField = t.GetField("willThrowTool", Priv) ?? throw new HarnessException("api_changed", "HeroController.willThrowTool not found");
        var throwMethod = t.GetMethod("ThrowTool", Priv, null, new[] { typeof(bool) }, null) ?? throw new HarnessException("api_changed", "HeroController.ThrowTool(bool) not found");
        var canTimeField = t.GetField("canThrowTime", Priv);
        var why = new List<string>();
        if (canTimeField != null && Time.timeAsDouble < (double) canTimeField.GetValue(hero)!) why.Add($"cooldown {((double) canTimeField.GetValue(hero)! - Time.timeAsDouble):0.00}s left");
        if (!hero.CanThrowTool(false)) why.Add("hero cannot throw now (attack/busy/cooldown state, see HeroController.CanThrowTool)");
        var pd = PlayerData.instance;
        if (tool.Type == ToolItemType.Skill) { if (pd.silk < pd.SilkSkillCost) why.Add($"silk {pd.silk} < skill cost {pd.SilkSkillCost}"); }
        else {
            if (tool.IsEmpty && !(tool.UsableWhenEmpty && !tool.UsableWhenEmptyPrevented)) why.Add("tool is empty");
            if (tool.Usage.SilkRequired > 0 && pd.silk < tool.Usage.SilkRequired) why.Add($"silk {pd.silk} < required {tool.Usage.SilkRequired}");
        }

        if (why.Count > 0) throw new HarnessException("cannot_throw", $"'{tool.name}': " + string.Join("; ", why));
        var amountBefore = SafeAmount(tool);
        var silkBefore = pd.silk;
        willField.SetValue(hero, tool);
        try { throwMethod.Invoke(hero, new object[] { false }); }
        catch (TargetInvocationException e) { throw new HarnessException("throw_failed", $"ThrowTool threw {e.InnerException?.GetType().Name}: {e.InnerException?.Message}"); }
        return new JObject {
            ["tool"] = tool.name, ["type"] = TypeName(tool.Type), ["binding"] = binding.ToString()!.ToLowerInvariant(),
            ["thrown"] = hero.cState.isToolThrowing || SafeAmount(tool) != amountBefore || pd.silk != silkBefore || tool.Type == ToolItemType.Skill,
            ["isToolThrowing"] = hero.cState.isToolThrowing,
            ["amountBefore"] = amountBefore, ["amountAfter"] = SafeAmount(tool), ["silkBefore"] = silkBefore, ["silkAfter"] = pd.silk
        };
    }

    private static int SafeAmount(ToolItem t) { try { return t.SavedData.AmountLeft; } catch (Exception) { return -1; } }
}
