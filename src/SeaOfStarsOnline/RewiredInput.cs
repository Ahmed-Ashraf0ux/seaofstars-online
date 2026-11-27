using System;
using HarmonyLib;
using Rewired;

namespace SeaOfStarsOnline;

/// <summary>
/// Replaces one Rewired player's controller reads with the peer's stream, and (for the test bot)
/// with a scripted stick. This is the controller-level binding: whichever code path asks the player
/// for an axis or a button — movement state, interact handler, UI — sees the substituted value,
/// exactly as if a second gamepad were plugged in. Patching the game's PlayerInputs category alone
/// was not enough: movement does not read it on every state.
/// </summary>
internal static class RewiredInput
{
    public static int RemotePlayerId { get; set; } = -1;
    public static int LocalPlayerId { get; set; } = -1;

    public static void Reset()
    {
        RemotePlayerId = -1;
        LocalPlayerId = -1;
    }


    private static readonly System.Collections.Generic.Dictionary<int, string> ActionNames = new();

    /// <summary>Rewired can be read by action id; resolve the id to its name once so both overloads
    /// share the same mapping. This is the path the character controller uses on this build.</summary>
    public static string? ActionName(int actionId)
    {
        if (ActionNames.TryGetValue(actionId, out var cached)) return cached;
        try
        {
            var action = ReInput.mapping.GetAction(actionId);
            if (action is null) return null;
            var name = action.name;
            if (!string.IsNullOrEmpty(name)) ActionNames[actionId] = name;
            return name;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsRemote(Player player) => RemotePlayerId >= 0 && player.id == RemotePlayerId;
    private static bool IsLocal(Player player) => LocalPlayerId >= 0 && player.id == LocalPlayerId;

    /// <summary>Axis value for an action name, or null when the action is not one we own.</summary>
    public static float? Axis(string? actionName, bool remote) => Axis(actionName, remote, -1);

    /// <summary>
    /// Axis value for an action name. The remote path answers from the peer's last frame; the local
    /// path first honours the <c>SOSO_SCRIPT_MOVE</c> bot exactly as before, and otherwise lets a
    /// loaded scenario drive it. <paramref name="playerId"/> is the Rewired player the game asked
    /// about, so a scenario never drives a body this machine does not own.
    /// </summary>
    public static float? Axis(string? actionName, bool remote, int playerId)
    {
        if (string.IsNullOrEmpty(actionName)) return null;
        if (EncounterSync.HookEnabled && EncounterSync.HookWindowOpen)
            EncounterSync.HookRead($"axis player={playerId} action='{actionName}' remote={remote}");
        if (EncounterSync.TraceAction(actionName))
            EncounterSync.HookReadAll($"axis player={playerId} action='{actionName}' remote={remote}");

        if (remote)
        {
            if (actionName.IndexOf("Horizontal", StringComparison.OrdinalIgnoreCase) >= 0) return InputSync.AxisX;
            if (actionName.IndexOf("Vertical", StringComparison.OrdinalIgnoreCase) >= 0) return InputSync.AxisY;
            return null;
        }

        // Local-start walk: the test driver owns the stick while it walks the body to a trigger.
        var walk = InputSync.WalkAxis(actionName);
        if (walk is not null) return walk;

        if (InputSync.Scripted)
        {
            if (actionName.IndexOf("Horizontal", StringComparison.OrdinalIgnoreCase) >= 0) return InputSync.ScriptAxisNow();
            if (actionName.IndexOf("Vertical", StringComparison.OrdinalIgnoreCase) >= 0) return 0f;
            return null;
        }

        return ScriptedInput.Axis(actionName, playerId);
    }

    /// <summary>Button state for an action name, with press edges latched by the receiver.</summary>
    public static bool? Button(string? actionName, bool down, bool up, bool remote) =>
        Button(actionName, down, up, remote, -1);

    public static bool? Button(string? actionName, bool down, bool up, bool remote, int playerId)
    {
        if (string.IsNullOrEmpty(actionName)) return null;
        if (EncounterSync.HookEnabled && EncounterSync.HookWindowOpen)
            EncounterSync.HookRead($"button player={playerId} action='{actionName}' down={down} up={up} remote={remote}");
        if (EncounterSync.TraceAction(actionName))
            EncounterSync.HookReadAll($"button player={playerId} action='{actionName}' down={down} up={up} remote={remote}");

        // Lowest-layer crash block: while the game waits for a QTE result, no button of any
        // player may read as pressed or held (a press in that state killed the runtime five
        // times with 0xc0000005). Releases still pass so nothing stays latched. Placed here so
        // neither the driver nor the scenario can bypass it.
        if (EncounterSync.PendingResults())
        {
            EncounterSync.LogTapSkipped(actionName);
            return up;
        }

        if (!remote)
        {
            // Debug timed-input driver: while the game's timed window is open, suppress the
            // scenario's taps for the timed actions and answer only in the last 60 ms before the
            // deadline. Pressing at the phase start latches inputPressed and gives base damage.
            if (EncounterSync.TimedWindowOpen && EncounterSync.IsTimedAction(actionName))
            {
                var press = EncounterSync.IsPressWindowNow();
                return down ? press : (up ? !press : press);
            }
            // The SOSO_SCRIPT_MOVE bot only walks; its buttons stay on hardware, as before.
            var scripted = InputSync.Scripted ? null : ScriptedInput.Button(actionName, down, up, playerId);
            if (down && EncounterSync.TimedDebugEnabled)
                // Log the SCENARIO's answer, not only the game's query: the game asks every
                // action every frame, so a bare action list looks like the harness pressing
                // Player_GameMenu/Cancel (kill35: 46k such lines were queries; the scenario holds
                // only UI_Confirm). scripted=none means the scenario does not address that action.
                Diag.Log($"battle: press action='{actionName}' " +
                         $"scripted={(scripted is null ? "none" : scripted.Value ? "down" : "up")} " +
                         $"{EncounterSync.StateBrief()} t={Session.Now():F2}");
            return scripted;
        }

        var held = InputSync.Buttons;
        var isDown = false;
        var isUp = false;

        if (actionName.IndexOf("UI_Confirm", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            if (!EncounterSync.IsHost && ScriptedInput.Active)
            {
                // On the guest, VALERE's SinglePlayerPlus battle menu polls player=1 (which is
                // marked RemotePlayerId=1), so the guest's own scenario must answer UI_Confirm here.
                var guestLocal = ScriptedInput.Button(actionName, down, up, -1);
                if (guestLocal is not null) return guestLocal;
            }
            var confirmHeld = (held & InputSync.UiConfirm) != 0;
            isDown = InputSync.Consume(InputSync.UiConfirmDown) || confirmHeld;
            return down ? isDown : up ? false : confirmHeld;
        }

        if (actionName.IndexOf("Interact", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            isDown = InputSync.Consume(InputSync.InteractDown);
            isUp = false;
            return down ? isDown : up ? isUp : (held & InputSync.Interact) != 0;
        }

        if (actionName.IndexOf("HighFive", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return down ? (held & InputSync.HighFive) != 0 : (held & InputSync.HighFive) != 0;
        }

        if (actionName.IndexOf("Cancel", StringComparison.OrdinalIgnoreCase) >= 0 ||
            actionName.IndexOf("UI_Back", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            isDown = InputSync.Consume(InputSync.CancelDown);
            return down ? isDown : (held & InputSync.Cancel) != 0;
        }

        if (actionName.IndexOf("UI_Up", StringComparison.OrdinalIgnoreCase) >= 0)
            return down ? InputSync.Consume(InputSync.UpDown) : false;
        if (actionName.IndexOf("UI_Down", StringComparison.OrdinalIgnoreCase) >= 0)
            return down ? InputSync.Consume(InputSync.DownDown) : false;
        if (actionName.IndexOf("UI_Left", StringComparison.OrdinalIgnoreCase) >= 0)
            return down ? InputSync.Consume(InputSync.LeftDown) : false;
        if (actionName.IndexOf("UI_Right", StringComparison.OrdinalIgnoreCase) >= 0)
            return down ? InputSync.Consume(InputSync.RightDown) : false;

        if (actionName.IndexOf("GameMenu", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            isDown = InputSync.Consume(InputSync.GameMenuDown);
            return down ? isDown : false;
        }

        return down || up ? (bool?)false : null;
    }

    public static bool Handles(string actionName) =>
        !string.IsNullOrEmpty(actionName) &&
        (actionName.IndexOf("Horizontal", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("Vertical", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("Interact", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("HighFive", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("Cancel", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("GameMenu", StringComparison.OrdinalIgnoreCase) >= 0);
}

internal static class RewiredPatches
{

    [HarmonyPatch(typeof(Player), nameof(Player.GetAxis), new[] { typeof(int) })]
    internal static class GetAxisId
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, int actionId, ref float __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var name = RewiredInput.ActionName(actionId);
            var value = RewiredInput.Axis(name, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetAxisRaw), new[] { typeof(int) })]
    internal static class GetAxisRawId
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, int actionId, ref float __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var name = RewiredInput.ActionName(actionId);
            var value = RewiredInput.Axis(name, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButton), new[] { typeof(int) })]
    internal static class GetButtonId
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, int actionId, ref bool __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var name = RewiredInput.ActionName(actionId);
            var value = RewiredInput.Button(name, down: false, up: false, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButtonDown), new[] { typeof(int) })]
    internal static class GetButtonDownId
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, int actionId, ref bool __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var name = RewiredInput.ActionName(actionId);
            var value = RewiredInput.Button(name, down: true, up: false, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButtonUp), new[] { typeof(int) })]
    internal static class GetButtonUpId
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, int actionId, ref bool __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var name = RewiredInput.ActionName(actionId);
            var value = RewiredInput.Button(name, down: false, up: true, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetAxis), new[] { typeof(string) })]
    internal static class GetAxis
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, string actionName, ref float __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var value = RewiredInput.Axis(actionName, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButton), new[] { typeof(string) })]
    internal static class GetButton
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, string actionName, ref bool __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var value = RewiredInput.Button(actionName, down: false, up: false, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButtonDown), new[] { typeof(string) })]
    internal static class GetButtonDown
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, string actionName, ref bool __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var value = RewiredInput.Button(actionName, down: true, up: false, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButtonUp), new[] { typeof(string) })]
    internal static class GetButtonUp
    {
        [HarmonyPostfix]
        private static void Postfix(Player __instance, string actionName, ref bool __result)
        {
            var remote = RewiredInput.RemotePlayerId >= 0 && __instance.id == RewiredInput.RemotePlayerId;
            var value = RewiredInput.Button(actionName, down: false, up: true, remote, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }
}
