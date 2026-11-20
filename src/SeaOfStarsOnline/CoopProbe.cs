using System;
using System.Collections.Generic;
using System.Reflection;
using Rewired;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// One-shot reconnaissance for the native-co-op transport: create a second local co-op player that
/// no hardware owns, and log what the game does (slot state, assigned character, its input object),
/// so the input override can be bound to the right instance. Enabled only with SOSO_PROBE_COOP=1.
/// </summary>
internal static class CoopProbe
{
    private static int _attempts;
    private static double _nextAttempt;

    public static bool Requested { get; } = Environment.GetEnvironmentVariable("SOSO_PROBE_COOP") == "1";

    public static void Tick(Session session, double now)
    {
        if (!Requested || !session.Connected || _attempts >= 3 || now < _nextAttempt) return;
        _nextAttempt = now + 4.0;
        _attempts++;

        try
        {
            var spp = Manager<SinglePlayerPlusManager>.Instance;
            if (spp is null)
            {
                Diag.Log("coop-probe: no SinglePlayerPlusManager");
                return;
            }

            Diag.Log($"coop-probe attempt {_attempts}: players={spp.allPlayers.Count} active={spp.allActivePlayers.Count} additional={spp.activeAdditionalPlayers.Count}");

            var helper = ReInput.players;
            Diag.Log($"coop-probe: rewired playerCount={helper.playerCount} all={helper.allPlayerCount}");

            Player? rewired = null;
            try { rewired = helper.GetPlayer(1); }
            catch (Exception ex) { Diag.Log("coop-probe: GetPlayer(1) threw " + Diag.Describe(ex)); }

            if (rewired is null)
            {
                Diag.Log("coop-probe: no Rewired player 1; cannot fill a co-op slot");
                return;
            }

            Diag.Log($"coop-probe: rewired[1] id={rewired.id} name='{rewired.name}'");

            for (var i = 0; i < spp.allPlayers.Count; i++)
            {
                var p = spp.allPlayers[i];
                if (p is null) continue;
                Diag.Log($"coop-probe: slot[{i}] index={p.Index} playing={p.Playing} player={(p.Player is null ? "null" : p.Player.name)} char={(p.AssignedCharacter is null ? "none" : p.AssignedCharacter.ToString())}");
            }

            // Pick the first slot that is not the local human's.
            SinglePlayerPlusPlayer? target = null;
            for (var i = 0; i < spp.allPlayers.Count; i++)
            {
                var p = spp.allPlayers[i];
                if (p is null || p.Playing) continue;
                target = p;
                break;
            }

            if (target is null)
            {
                Diag.Log("coop-probe: no free co-op slot");
                return;
            }

            try
            {
                target.SetPlayer(rewired);
                Diag.Log("coop-probe: SetPlayer ok");
            }
            catch (Exception ex)
            {
                Diag.Log("coop-probe: SetPlayer threw " + Diag.Describe(ex));
            }

            try
            {
                target.Join();
                Diag.Log($"coop-probe: Join ok -> playing={target.Playing} index={target.Index} char={(target.AssignedCharacter is null ? "none" : target.AssignedCharacter.ToString())}");
            }
            catch (Exception ex)
            {
                Diag.Log("coop-probe: Join threw " + Diag.Describe(ex));
            }

            LogPartyCharacterInputs(target);
        }
        catch (Exception ex)
        {
            Diag.Log("coop-probe failed: " + Diag.Describe(ex));
        }
    }

    /// <summary>Logs the input object bound to the co-op player's character and its fields, which is
    /// what the remote override must target.</summary>
    private static void LogPartyCharacterInputs(SinglePlayerPlusPlayer target)
    {
        try
        {
            var assigned = target.AssignedCharacter;
            if (assigned is null)
            {
                Diag.Log("coop-probe: assigned character is null");
                return;
            }

            Diag.Log("coop-probe: assigned=" + assigned.ToString());
            var character = assigned.TryCast<PlayerPartyCharacter>();
            if (character is null)
            {
                Diag.Log("coop-probe: assigned character is not a PlayerPartyCharacter");
                return;
            }

            Diag.Log($"coop-probe: character '{character.name}' def='{character.characterDefinitionId.characterId}' inputsPtr=0x{character.playerInputs.Pointer.ToInt64():X}");

            var type = character.playerInputs.GetType();
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                object value;
                try { value = field.GetValue(character.playerInputs)!; }
                catch (Exception ex) { value = "<" + ex.GetType().Name + ">"; }
                Diag.Log($"coop-probe:   PlayerInputs.{field.Name} ({field.FieldType.Name}) = {value}");
            }

            Diag.Log($"coop-probe: controllable={Manager<SinglePlayerPlusManager>.Instance.GetControllableCharacters().Count}");
        }
        catch (Exception ex)
        {
            Diag.Log("coop-probe: input inspection failed: " + Diag.Describe(ex));
        }
    }
}
