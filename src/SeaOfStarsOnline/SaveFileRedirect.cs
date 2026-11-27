using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

namespace SeaOfStarsOnline;

/// <summary>Env-gated per-copy save-file redirect (SOSO_SAVE_DIR).
/// When SOSO_SAVE_DIR is set, intercepts SaveLoadStandalone.SaveFile/LoadFile/DeleteFile and
/// performs the file I/O directly against SOSO_SAVE_DIR instead of letting SaveLoadStandalone
/// prepend Application.persistentDataPath and double-append ".sos".</summary>
internal static class SaveFileRedirect
{
    private static readonly HashSet<string> Logged = new();

    public static bool TryResolveTarget(string? fileName, out string target)
    {
        target = "";
        var dir = Environment.GetEnvironmentVariable("SOSO_SAVE_DIR");
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName)) return false;

        try
        {
            Directory.CreateDirectory(dir);
            var leaf = Path.GetFileName(fileName);
            if (string.IsNullOrEmpty(Path.GetExtension(leaf))) leaf += ".sos";
            target = Path.Combine(dir, leaf);
            if (Logged.Add(leaf))
                Diag.Log($"savefile: redirect {fileName} -> {target}");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("savefile: redirect failed, using the game path: " + Diag.Describe(ex));
            return false;
        }
    }
}

[HarmonyPatch(typeof(SaveLoadStandalone), nameof(SaveLoadStandalone.SaveFile))]
internal static class SaveFileRedirectSave
{
    [HarmonyPrefix]
    private static bool Prefix(Il2CppStructArray<byte> data, string fileName, ref Il2CppSystem.Threading.Tasks.Task __result)
    {
        if (!SaveFileRedirect.TryResolveTarget(fileName, out var target)) return true;
        try
        {
            var managed = data is null ? Array.Empty<byte>() : (byte[])data;
            File.WriteAllBytes(target, managed);
            Diag.Log($"savefile: saved {managed.Length} bytes -> {target}");
            __result = Il2CppSystem.Threading.Tasks.Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            Diag.Log("savefile: SaveFile override failed: " + Diag.Describe(ex));
            return true;
        }
    }
}

[HarmonyPatch(typeof(SaveLoadStandalone), nameof(SaveLoadStandalone.LoadFile))]
internal static class SaveFileRedirectLoad
{
    [HarmonyPrefix]
    private static bool Prefix(string fileName, ref Il2CppSystem.Threading.Tasks.Task<Il2CppStructArray<byte>> __result)
    {
        if (!SaveFileRedirect.TryResolveTarget(fileName, out var target)) return true;
        try
        {
            Il2CppStructArray<byte>? bytes = File.Exists(target)
                ? new Il2CppStructArray<byte>(File.ReadAllBytes(target))
                : null;
            Diag.Log($"savefile: loaded {(bytes is null ? "missing" : bytes.Length + " bytes")} <- {target}");
            __result = Il2CppSystem.Threading.Tasks.Task.FromResult(bytes!);
            return false;
        }
        catch (Exception ex)
        {
            Diag.Log("savefile: LoadFile override failed: " + Diag.Describe(ex));
            return true;
        }
    }
}

[HarmonyPatch(typeof(SaveLoadStandalone), nameof(SaveLoadStandalone.DeleteFile))]
internal static class SaveFileRedirectDelete
{
    [HarmonyPrefix]
    private static bool Prefix(string fileName, ref Il2CppSystem.Threading.Tasks.Task __result)
    {
        if (!SaveFileRedirect.TryResolveTarget(fileName, out var target)) return true;
        try
        {
            if (File.Exists(target)) File.Delete(target);
            Diag.Log($"savefile: deleted {target}");
            __result = Il2CppSystem.Threading.Tasks.Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            Diag.Log("savefile: DeleteFile override failed: " + Diag.Describe(ex));
            return true;
        }
    }
}
