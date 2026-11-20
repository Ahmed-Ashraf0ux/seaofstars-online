using System;
using System.Linq;
using HarmonyLib;

namespace SeaOfStarsOnline;

/// <summary>Guards the class of bug that killed PatchAll on 2026-11-20: a Harmony prefix declared
/// <c>System.Threading.Tasks.Task&lt;bool&gt;</c> while the game's method returns
/// <c>Il2CppSystem.Threading.Tasks.Task&lt;bool&gt;</c>, so IL compilation threw and every patch
/// after it was skipped. Signatures are compared against the game's own reflected types.</summary>
internal static class HarmonyTypeGuards
{
    public static void Verify()
    {
        var method = AccessTools.Method(typeof(SaveManager), nameof(SaveManager.SaveSlotFile));
        if (method is null)
            throw new InvalidOperationException("harmony type guard: SaveManager.SaveSlotFile not found");

        var expected = typeof(Il2CppSystem.Threading.Tasks.Task<bool>);
        if (method.ReturnType != expected)
            throw new InvalidOperationException(
                $"harmony type guard: SaveManager.SaveSlotFile returns {method.ReturnType}, " +
                $"but SaveBlockSlotFilePatch declares {expected}");

        Console.WriteLine("harmony: type guard ok (SaveSlotFile -> " + expected.Name + ")");
    }

    /// <summary>True when the patches InputSync relies on are actually present after PatchAll.</summary>
    public static bool InputPatchesPresent(Harmony harmony)
    {
        var patched = harmony.GetPatchedMethods().ToList();
        var inputTargets = patched.Count(m =>
            m.DeclaringType?.Name is "PlayerInputs" or "Player" or "RewiredInput");
        return inputTargets >= 5;
    }
}
