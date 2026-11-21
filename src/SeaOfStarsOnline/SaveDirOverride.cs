using System;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>Env-gated per-copy save root (SOSO_SAVE_DIR): makes the guest's save folder a different
/// directory from the host's, so "the guest wrote nothing to disk" is measurable on one Windows user.
/// Unset means the game's own persistentDataPath, unchanged.</summary>
[HarmonyPatch(typeof(Application), "get_persistentDataPath")]
internal static class SaveDirOverride
{
    [HarmonyPrefix]
    private static bool Prefix(ref string __result)
    {
        var dir = Environment.GetEnvironmentVariable("SOSO_SAVE_DIR");
        if (string.IsNullOrEmpty(dir)) return true;
        try
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            __result = dir;
            return false;
        }
        catch (Exception ex)
        {
            Diag.Log("save: SOSO_SAVE_DIR failed, using the game path: " + Diag.Describe(ex));
            return true;
        }
    }
}
