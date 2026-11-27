using System;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// Main-thread driver. An injected MonoBehaviour works on this build, so <see cref="Ticker"/> is the
/// primary tick; the Harmony hooks exist because ClassInjector is not guaranteed on every IL2CPP
/// build (the same repo's Prince of Persia target had to use them). Re-entrancy is guarded because
/// the probe may itself run the patched method.
/// </summary>
internal static class Tick
{
    private static bool _inTick;
    private static long _frames;
    private static string _driver = "none";
    private static double _nextF9;

    public static long Frames => _frames;
    public static string Driver => _driver;

    public static void Run(string source)
    {
        if (_inTick) return;
        _inTick = true;
        try
        {
            _driver = source;
            _frames++;
            Plugin.BootOnce();
            Plugin.TryHeadlessLoad(Session.Now());
            Plugin.RefreshEndpoint();
            Hotkeys();
            GameSync.Tick();

            // Per-subsystem sync layers (own message types; no-ops until a session and gameplay exist).
            var session = GameSync.Session;
            if (session is not null)
            {
                var now = Session.Now();
                EncounterSync.Tick(session, now);
                if (GameSync.LocalInputs is not null) EncounterSync.SampleAndSendTiming(session, GameSync.LocalInputs, now);
                ActorSync.Tick(session, GameSync.LocalPosition, now);
                StorySync.Tick(session, now);
                WorldCoopSync.Tick(session, now);
                LevelTravel.Tick(session, now);
                SaveTransfer.Tick(session, now);
                TriggerDump.Tick(GameSync.LocalPosition, now);
                ScriptedInput.Tick(now);
                BattleUiDriver.Tick(now);
            }
        }
        catch (Exception ex)
        {
            Diag.Log("tick failed: " + Diag.Describe(ex));
        }
        finally
        {
            _inTick = false;
        }
    }

    private static void Hotkeys()
    {
        // Lobby creation is not gameplay-critical, so a failed read (input module missing) is fatal
        // only to hotkeys, not to an env-driven session.
        if (Input.GetKeyDown(KeyCode.F9))
        {
            if (GameSync.Session is null) Plugin.StartHosting();
            else Plugin.StopSession();
        }

        if (Input.GetKeyDown(KeyCode.F10))
        {
            if (GameSync.Session is null)
            {
                var id = ReadJoinFile() ?? ReadClipboard();
                if (string.IsNullOrWhiteSpace(id)) Diag.Log("F10: no lobby id (write it to the join file or clipboard)");
                else Plugin.StartJoining(id.Trim());
            }
            else
            {
                Plugin.Session()?.Transport.InviteFriends();
            }
        }

        if (Input.GetKeyDown(KeyCode.F8)) CoopHud.Toggle();
        if (Input.GetKeyDown(KeyCode.F11) && GameSync.Session is not null) Plugin.StopSession();
    }

    private static string? ReadJoinFile()
    {
        try
        {
            var path = Path.Combine(Net.MockTransport.Root(), "join.txt");
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadClipboard()
    {
        try { return GUIUtility.systemCopyBuffer; }
        catch { return null; }
    }
}

internal static class TickHook
{
    [HarmonyPatch(typeof(PlayerInputs), "IUpdatableUpdate")]
    internal static class PlayerInputsUpdate
    {
        [HarmonyPostfix]
        private static void Postfix() => Tick.Run("PlayerInputs.IUpdatableUpdate");
    }

    [HarmonyPatch(typeof(UnityEngine.Camera), "get_main")]
    internal static class CameraMain
    {
        [HarmonyPostfix]
        private static void Postfix(UnityEngine.Camera __result)
        {
            if (__result is not null) Tick.Run("Camera.main");
        }
    }
}
