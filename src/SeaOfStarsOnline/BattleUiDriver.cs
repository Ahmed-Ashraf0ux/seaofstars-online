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
/// the game's own selector (GetFocus, SetSelectedGameObject, item.OnSubmit) and logs every submit.
/// Nothing here runs unless the env flags are set; default behaviour is untouched.</summary>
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
            _nextSubmit = now + 1.0;
            try { SubmitFirst(now); }
            catch (Exception ex) { Diag.Log("ui: submit failed: " + Diag.Describe(ex)); }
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
        var comps = selected is null ? "" : string.Join(",", selected.GetComponents<Component>().Select(c => c?.GetIl2CppType().Name).Where(n => n is not null));
        var items = UnityEngine.Object.FindObjectsOfType<BattleCommandSelectorItem>(true).Length;
        Diag.Log($"ui: selected='{name}' comps=[{comps}] items={items} t={now:F1}");
    }

    private static void SubmitFirst(double now)
    {
        var es = EventSystem.current;
        if (es is null)
        {
            Diag.Log("ui: submit skipped: EventSystem.current is null");
            return;
        }

        var selected = es.currentSelectedGameObject?.GetComponent<BattleCommandSelectorItem>();
        if (selected is null)
        {
            var selector = UnityEngine.Object.FindObjectOfType<BattleCommandSelector>(true);
            if (selector is not null)
            {
                Diag.Log("ui: selector present, taking focus");
                Safe(() => selector.GetFocus());
            }

            var item = UnityEngine.Object.FindObjectsOfType<BattleCommandSelectorItem>(true).FirstOrDefault();
            if (item is null)
            {
                Diag.Log("ui: submit skipped: no BattleCommandSelectorItem in scene");
                return;
            }

            Diag.Log($"ui: select '{item.gameObject.name}' [{Components(item.gameObject)}]");
            es.SetSelectedGameObject(item.gameObject);
            selected = item;
        }

        var data = new PointerEventData(es) { button = PointerEventData.InputButton.Left };
        var go = selected.gameObject;
        var selectHandled = ExecuteEvents.Execute(go, data, ExecuteEvents.selectHandler);
        Diag.Log($"ui: select event '{go.name}' handled={selectHandled}");
        var clickHandled = ExecuteEvents.Execute(go, data, ExecuteEvents.pointerClickHandler);
        Diag.Log($"ui: pointerClick '{go.name}' handled={clickHandled} t={now:F1}");
        if (!clickHandled)
        {
            var submitHandled = ExecuteEvents.Execute(go, data, ExecuteEvents.submitHandler);
            Diag.Log($"ui: submit '{go.name}' handled={submitHandled}");
        }
    }

    private static void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { Diag.Log("ui: call failed: " + Diag.Describe(ex)); }
    }

    private static string Components(GameObject go)
    {
        try
        {
            return string.Join(",", go.GetComponents<Component>().Select(c => c?.GetIl2CppType().Name).Where(n => n is not null));
        }
        catch { return "?"; }
    }
}
