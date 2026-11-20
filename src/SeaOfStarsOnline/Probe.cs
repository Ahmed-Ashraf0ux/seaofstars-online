using System;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// Read-only view of the game state the sync layer needs: which map is loaded, who the leader is,
/// where the party stands, and which single-player-plus slots exist. Every step is guarded so one
/// missing/stripped member does not hide the rest of the picture.
/// </summary>
internal static class Probe
{
    private static bool _announced;

    public static void Dump()
    {
        if (!_announced)
        {
            _announced = true;
            Diag.Log($"probe: driver={Tick.Driver}");
        }

        Log("scene", () => UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        Log("time", () => $"t={Time.time:F1} frames={Tick.Frames}");

        PlayerPartyManager? ppm = null;
        try
        {
            ppm = Manager<PlayerPartyManager>.Instance;
        }
        catch (Exception ex)
        {
            Diag.Log("Manager<PlayerPartyManager>.Instance threw: " + Diag.Describe(ex));
        }

        ppm ??= UnityEngine.Object.FindObjectOfType<PlayerPartyManager>();
        Diag.Log(ppm is null ? "party manager: <null>" : "party manager: found " + ppm.name);

        if (ppm is not null)
        {
            PlayerPartyCharacter? leader = null;
            try { leader = ppm.Leader; } catch (Exception ex) { Diag.Log("  Leader threw: " + Diag.Describe(ex)); }

            if (leader is null)
            {
                Diag.Log("  leader: <null>");
            }
            else
            {
                var t = leader.Transform;
                Diag.Log($"  leader: name={leader.name} pos=({t.position.x:F2},{t.position.y:F2},{t.position.z:F2})");
                var sr = leader.playerSpriteRenderer;
                Diag.Log(sr is null
                    ? "  leader sprite: <null renderer>"
                    : $"  leader sprite: {(sr.sprite is null ? "<null sprite>" : sr.sprite.name)} flipX={sr.flipX} order={sr.sortingOrder} layer={sr.sortingLayerName}");
            }

            try
            {
                var chars = ppm.CurrentPartyCharacters;
                Diag.Log($"  party characters: {(chars is null ? -1 : chars.Count)}");
                if (chars is not null)
                {
                    for (var i = 0; i < chars.Count && i < 6; i++)
                    {
                        var c = chars[i];
                        if (c is null) continue;
                        var pos = c.Transform.position;
                        Diag.Log($"    [{i}] {c.name} ({pos.x:F1},{pos.y:F1},{pos.z:F1})");
                    }
                }
            }
            catch (Exception ex)
            {
                Diag.Log("  CurrentPartyCharacters threw: " + Diag.Describe(ex));
            }
        }

        try
        {
            var spp = Manager<SinglePlayerPlusManager>.Instance;
            if (spp is null)
            {
                Diag.Log("spp manager: <null>");
                return;
            }

            var players = spp.allPlayers;
            Diag.Log($"spp manager: players={(players is null ? -1 : players.Count)}");
            if (players is null) return;
            for (var i = 0; i < players.Count; i++)
            {
                var p = players[i];
                if (p is null) continue;
                var assigned = p.AssignedCharacter;
                Diag.Log($"  spp[{i}] index={p.Index} playing={p.Playing} char={(assigned is null ? "<none>" : assigned.ToString())}");
            }
        }
        catch (Exception ex)
        {
            Diag.Log("spp manager threw: " + Diag.Describe(ex));
        }
    }

    private static void Log(string label, Func<string> read)
    {
        try
        {
            Diag.Log($"{label}: {read()}");
        }
        catch (Exception ex)
        {
            Diag.Log($"{label}: FAILED {Diag.Describe(ex)}");
        }
    }
}
