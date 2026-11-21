using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;

namespace SeaOfStarsOnline;

/// <summary>Env-gated save-file redirect (SOSO_SAVE_DIR) — PARTIAL, and parked as such.
/// Proven 2026-11-21: the three SaveLoadStandalone operations redirect SOS_SaveDataIndex and
/// SOS_Options. NOT proven: slot files. The game still reads/writes SOS_SaveSlotN through another
/// path (likely a SaveManager directory scan), so a run with only this override stalls on
/// TitleScreen. Do not describe it as a per-copy save root. The VM guest has its own LocalLow, which
/// is the supported way to measure "the guest wrote nothing". Next step if resumed: log
/// Directory.GetFiles/File.Exists on *.sos and redirect that source too.</summary>
internal static class SaveFileRedirect
{
    private static readonly HashSet<string> Logged = new();

    public static void Rewrite(ref string fileName)
    {
        var dir = Environment.GetEnvironmentVariable("SOSO_SAVE_DIR");
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName)) return;

        var original = fileName;
        try
        {
            Directory.CreateDirectory(dir);
            var leaf = Path.GetFileName(original);
            // The game passes bare names ("SOS_SaveDataIndex") and appends SAVESLOT_FILENAME (".sos")
            // deeper in the layer; the override folder must hold real files, so add it here.
            if (string.IsNullOrEmpty(Path.GetExtension(leaf))) leaf += ".sos";
            var target = Path.Combine(dir, leaf);
            if (string.Equals(target, original, StringComparison.OrdinalIgnoreCase)) return;
            fileName = target;
            if (Logged.Add(leaf))
                Diag.Log($"savefile: redirect {original} -> {target}");
        }
        catch (Exception ex)
        {
            fileName = original;
            Diag.Log("savefile: redirect failed, using the game path: " + Diag.Describe(ex));
        }
    }
}

[HarmonyPatch(typeof(SaveLoadStandalone), nameof(SaveLoadStandalone.SaveFile))]
internal static class SaveFileRedirectSave
{
    [HarmonyPrefix]
    private static void Prefix(ref string fileName) => SaveFileRedirect.Rewrite(ref fileName);
}

[HarmonyPatch(typeof(SaveLoadStandalone), nameof(SaveLoadStandalone.LoadFile))]
internal static class SaveFileRedirectLoad
{
    [HarmonyPrefix]
    private static void Prefix(ref string fileName) => SaveFileRedirect.Rewrite(ref fileName);
}

[HarmonyPatch(typeof(SaveLoadStandalone), nameof(SaveLoadStandalone.DeleteFile))]
internal static class SaveFileRedirectDelete
{
    [HarmonyPrefix]
    private static void Prefix(ref string fileName) => SaveFileRedirect.Rewrite(ref fileName);
}
