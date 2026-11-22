using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using SeaOfStarsOnline.Net;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace SeaOfStarsOnline;

/// <summary>Test-only UI bridge for the combat command popup, which is Unity UI (EventSystem), not the
/// gameplay input path. SOSO_UI_PROBE=1 logs the selection each second; SOSO_UI_SUBMIT=1 also drives
/// the game's own selector through the UI event handlers (ExecuteEvents → ISubmitHandler) and logs
/// every item it sees and every submit that was accepted. Nothing here runs unless the env flags are
/// set; default behaviour is untouched.</summary>
internal static class BattleUiDriver
{
    private static readonly bool Probe = Env("SOSO_UI_PROBE") == "1";
    private static readonly bool Submit = Env("SOSO_UI_SUBMIT") == "1";
    private static double _nextProbe;
    private static double _nextSubmit;

    private static string Env(string name)
    {
        try { return Environment.GetEnvironmentVariable(name) ?? ""; } catch { return ""; }
    }

    public static void Tick(double now)
    {
        if (!Probe && !Submit) return;

        if (now >= _nextProbe)
        {
            _nextProbe = now + 1.0;
            try { LogSelection(now); }
            catch (Exception ex) { Diag.Log("ui: probe failed: " + Diag.Describe(ex)); }
        }

        if (Submit && now >= _nextSubmit)
        {
            _nextSubmit = now + 0.6;
            try { SubmitOne(now); }
            catch (Exception ex) { Diag.Log("ui: submit failed: " + Diag.Describe(ex)); }
        }
    }

    private static bool _dumped;
    private static string _lastHierarchy = "";

    private static void DumpChildren(Transform t, string label)
    {
        try
        {
            var names = new List<string>();
            for (var i = 0; i < t.childCount && i < 24; i++) names.Add($"{i}:{t.GetChild(i).name}");
            Diag.Log($"ui: {label}='{t.name}' children=[{string.Join(",", names)}]");
        }
        catch { }
    }

    /// <summary>Walk the selected item's real hierarchy. 'ItemsContainer' is the only parent name the
    /// probe has shown; the chain and siblings say whether it is the command list or an item list.</summary>
    private static void DumpHierarchy(GameObject go)
    {
        try
        {
            var chain = new List<string>();
            var t = go.transform;
            for (var i = 0; i < 10 && t is not null; i++) { chain.Add(t.name); t = t.parent; }
            Diag.Log("ui: hierarchy '" + string.Join(" < ", chain) + "'");
            DumpChildren(go.transform, "sel");
            var p = go.transform.parent;
            if (p is not null)
            {
                DumpChildren(p, "parent");
                if (p.parent is not null) DumpChildren(p.parent, "grandparent");
            }
        }
        catch (Exception ex) { Diag.Log("ui: hierarchy failed: " + Diag.Describe(ex)); }
    }

    /// <summary>Any text on the item: UnityEngine.UI.Text or TextMeshPro, read by reflection because
    /// the project does not reference TMPro. The label is what makes an accepted step legible.</summary>
    private static string TextOf(GameObject go)
    {
        try
        {
            var parts = new List<string>();
            foreach (var c in go.GetComponentsInChildren<Component>(true))
            {
                if (c is null) continue;
                string? typeName = null;
                try { typeName = c.GetIl2CppType()?.Name; } catch { }
                if (typeName is null) continue;
                if (typeName.IndexOf("Text", StringComparison.OrdinalIgnoreCase) < 0) continue;
                try
                {
                    var value = c.GetType().GetProperty("text")?.GetValue(c) as string;
                    if (!string.IsNullOrWhiteSpace(value)) parts.Add(value);
                }
                catch { }
            }
            return parts.Count == 0 ? "" : string.Join("|", parts);
        }
        catch { return "?"; }
    }

    private static bool IsCommandItem(GameObject go)
    {
        try
        {
            foreach (var c in go.GetComponents<Component>())
            {
                if (c is null) continue;
                string? n = null;
                try { n = c.GetIl2CppType()?.Name; } catch { }
                if (n is not null && n.StartsWith("BattleCommandSelectorItem", StringComparison.Ordinal)) return true;
            }
        }
        catch { }
        return false;
    }

    private static void DumpOnce(GameObject go)
    {
        if (_dumped) return;
        _dumped = true;
        foreach (var c in go.GetComponentsInChildren<Component>(true))
        {
            if (c is null) continue;
            string? typeName = null;
            try { typeName = c.GetIl2CppType()?.Name; } catch { }
            var props = "";
            try { props = string.Join(",", c.GetType().GetProperties().Select(p => p.Name).Take(20)); } catch { }
            Diag.Log($"ui: dump component='{typeName}' props=[{props}]");
        }
    }

    private static void LogSelection(double now)
    {
        var es = EventSystem.current;
        if (es is null)
        {
            Diag.Log($"ui: eventSystem=null t={now:F1}");
            return;
        }

        var selected = es.currentSelectedGameObject;
        var name = selected is null ? "<none>" : selected.name;
        var text = selected is null ? "" : TextOf(selected);
        if (selected is not null) DumpOnce(selected);
        var comps = selected is null ? "" : string.Join(",", selected.GetComponents<Component>().Select(c => c?.GetIl2CppType().Name).Where(n => n is not null));
        var index = -1;
        var parent = "";
        try
        {
            if (selected is not null)
            {
                index = selected.transform.GetSiblingIndex();
                parent = selected.transform.parent is null ? "" : selected.transform.parent.name;
            }
        }
        catch { }
        if (selected is not null && parent != _lastHierarchy)
        {
            _lastHierarchy = parent;
            DumpHierarchy(selected);
        }
        var items = UnityEngine.Object.FindObjectsOfType<BattleCommandSelectorItem>(true);
        Diag.Log($"ui: selected='{name}' text='{text}' index={index} parent='{parent}' comps=[{comps}] items={items.Length} t={now:F1}");
        foreach (var item in items.Take(20))
        {
            var go = item.gameObject;
            Diag.Log($"ui: item name='{go.name}' text='{TextOf(go)}' active={go.activeInHierarchy}");
        }
    }

    /// <summary>Select and submit one command item through the UI event handlers. Prefers the item
    /// the game's own selector has selected (BattleCommandSelector.SelectedItemIndex into its items
    /// list), because FindObjectsOfType order picks pooled entries that the selector does not own.
    /// Logs the label, so a menu that ignored the input is distinguishable from one that was never
    /// open.</summary>
    private static void SubmitOne(double now)
    {
        var es = EventSystem.current;
        if (es is null) { Diag.Log("ui: submit skipped: EventSystem.current is null"); return; }

        GameObject? go = null;
        var selected = es.currentSelectedGameObject;
        if (selected is not null && IsCommandItem(selected)) go = selected;

        // The selector's own current item beats any scene-wide search.
        if (go is null)
        {
            try
            {
                var selector = UnityEngine.Object.FindObjectOfType<BattleCommandSelector>(true);
                if (selector is not null)
                {
                    Safe(() => selector.GetFocus());
                    var idx = selector.SelectedItemIndex;
                    var items = selector.items;
                    if (items is not null && idx >= 0 && idx < items.Count)
                    {
                        var item = items[idx];
                        if (item is not null) go = item.gameObject;
                    }
                }
            }
            catch (Exception ex) { Diag.Log("ui: selector pick failed: " + Diag.Describe(ex)); }
        }

        if (go is null)
        {
            var items = UnityEngine.Object.FindObjectsOfType<BattleCommandSelectorItem>(true)
                .Where(i => i is not null && i.gameObject.activeInHierarchy)
                .ToList();
            if (items.Count == 0)
            {
                Diag.Log("ui: submit skipped: no BattleCommandSelectorItem in scene");
                return;
            }
            go = items[0].gameObject;
        }
        var label = TextOf(go);
        es.SetSelectedGameObject(go);
        var data = new PointerEventData(es) { selectedObject = go };
        try
        {
            ExecuteEvents.Execute<ISelectHandler>(go, data, ExecuteEvents.selectHandler);
            Diag.Log($"ui: select '{go.name}' text='{label}' ok t={now:F1}");
        }
        catch (Exception ex) { Diag.Log($"ui: select '{go.name}' text='{label}' failed: {Diag.Describe(ex)}"); }

        try
        {
            ExecuteEvents.Execute<ISubmitHandler>(go, data, ExecuteEvents.submitHandler);
            Diag.Log($"ui: submit '{go.name}' text='{label}' accepted t={now:F1}");
        }
        catch (Exception ex) { Diag.Log($"ui: submit '{go.name}' text='{label}' failed: {Diag.Describe(ex)}"); }

        // The item also carries a Button; some menus wire the action to onClick rather than OnSubmit.
        try
        {
            var button = go.GetComponent<Button>();
            if (button is not null)
            {
                button.onClick.Invoke();
                Diag.Log($"ui: click '{go.name}' text='{label}' invoked t={now:F1}");
            }
        }
        catch (Exception ex) { Diag.Log($"ui: click '{go.name}' failed: {Diag.Describe(ex)}"); }
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { Diag.Log("ui: call failed: " + Diag.Describe(ex)); }
    }
}

/// <summary>Logs when the game's own UI submit handler runs, so a press that never becomes a UI
/// submit is distinguishable from a menu that received it and did nothing.</summary>
[HarmonyPatch(typeof(BattleCommandSelectorItem), "OnSubmit", new[] { typeof(BaseEventData) })]
internal static class BattleCommandSubmitLog
{
    [HarmonyPostfix]
    private static void Postfix(BattleCommandSelectorItem __instance)
    {
        try { Diag.Log($"battle: ui submit item='{__instance.gameObject.name}' t={Session.Now():F2}"); }
        catch { }
    }
}

/// <summary>Logs the selector's confirm handler: which command item it received, its label from
/// BattleCommandSelectorItem.nameField (read by reflection so TMPro needs no reference), and the
/// selector's current index. Read-only postfix.</summary>
[HarmonyPatch(typeof(BattleCommandSelector), "OnItemSubmitted", new[] { typeof(CombatActionSelectorListItem), typeof(int) })]
internal static class BattleCommandSubmittedLog
{
    private static void Postfix(BattleCommandSelector __instance, CombatActionSelectorListItem item, int itemIndex)
    {
        try
        {
            var go = item is null ? "null" : item.gameObject.name;
            var sel = -1;
            try { sel = __instance is null ? -1 : __instance.SelectedItemIndex; } catch { }
            Diag.Log($"battle: command submitted item='{go}' label='{LabelOf(item)}' " +
                     $"itemIndex={itemIndex} selected={sel} t={Session.Now():F2}");
        }
        catch { }
    }

    private static string LabelOf(object? item)
    {
        try
        {
            if (item is null) return "";
            var field = item.GetType().GetProperty("nameField")?.GetValue(item);
            if (field is null) return "";
            var text = field.GetType().GetProperty("text")?.GetValue(field) as string;
            return text ?? "";
        }
        catch { return ""; }
    }
}
