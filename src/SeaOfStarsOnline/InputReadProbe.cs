using System.Collections.Generic;
using HarmonyLib;
using SeaOfStarsOnline.Net;

namespace SeaOfStarsOnline;

/// <summary>Env-gated read probe (SOSO_LOG_INPUT_READS=1): logs every named PlayerInputs getter the
/// game asks, so a scenario can drive exactly what the combat/turn UI reads. Deduped per 100 ms per
/// getter; off by default and after 10 s.</summary>
internal static class InputReadProbe
{
    private static readonly Dictionary<string, double> LastLogged = new();
    private static double _until;

    public static bool On
    {
        get
        {
            var now = Session.Now();
            if (_until == 0)
            {
                if (System.Environment.GetEnvironmentVariable("SOSO_LOG_INPUT_READS") != "1") return false;
                _until = now + 30.0;
                Diag.Log("inputread: probe armed for 30 s");
            }

            return now < _until;
        }
    }

    public static void Note(string name, bool value) => Log(name, value ? "true" : "false");
    public static void Note(string name, float value) => Log(name, value.ToString("F2"));
    public static void Note(string name, bool? value) => Log(name, value is null ? "null" : value.Value ? "true" : "false");

    private static void Log(string name, string value)
    {
        if (!On) return;
        var now = Session.Now();
        if (LastLogged.TryGetValue(name, out var at) && now - at < 0.1) return;
        LastLogged[name] = now;
        Diag.Log($"inputread: {name}={value}");
    }
}

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetInteract))]
internal static class ReadInteract { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetInteract", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetInteractDown))]
internal static class ReadInteractDown { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetInteractDown", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetCancel))]
internal static class ReadCancel { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetCancel", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetCancelDown))]
internal static class ReadCancelDown { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetCancelDown", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetGameMenuDown))]
internal static class ReadGameMenu { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetGameMenuDown", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetUpDown))]
internal static class ReadUp { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetUpDown", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetDownDown))]
internal static class ReadDown { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetDownDown", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetLeftDown))]
internal static class ReadLeft { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetLeftDown", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetRightDown))]
internal static class ReadRight { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetRightDown", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetDeployParty))]
internal static class ReadDeploy { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetDeployParty", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetHighFive))]
internal static class ReadHighFive { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetHighFive", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetInputModifier))]
internal static class ReadModifier { [HarmonyPostfix] private static void Post(bool __result) => InputReadProbe.Note("GetInputModifier", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetAdvanceTime))]
internal static class ReadAdvance { [HarmonyPostfix] private static void Post(float __result) => InputReadProbe.Note("GetAdvanceTime", __result); }

[HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetRewindTime))]
internal static class ReadRewind { [HarmonyPostfix] private static void Post(float __result) => InputReadProbe.Note("GetRewindTime", __result); }
