using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;

namespace SeaOfStarsOnline;

/// <summary>Env-gated per-copy save root (SOSO_SAVE_DIR). The game's file layer is
/// <c>SaveLoadStandalone</c>, not <c>Application.persistentDataPath</c> (the path getter patch was
/// proven ineffective on 2026-11-21). Each of the three file operations rewrites the name into the
/// override folder; unset means the original call, untouched. Every distinct name is logged once.</summary>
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
