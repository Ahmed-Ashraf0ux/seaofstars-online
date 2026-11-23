using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// Binds this machine's copy to the peer: publishes who we are and which map we are on, streams our
/// input, hands the peer's input to the co-op slot they own. Everything visible is the game's own
/// co-op rendering; this class never creates, moves or draws a character.
/// </summary>
internal static class GameSync
{
    private static Session? _session;
    private static double _nextSwapAttempt;
    private static int _swapAttempts;
    private static bool _warnedSceneMismatch;
    private static double _nextStatus;
    private static string _lastScene = "";
    private static int _lastWalkPhase;

    public static Session? Session => _session;

    /// <summary>Position and input object of the body this machine owns, for the encounter and
    /// actor layers. Zero/null before gameplay exists.</summary>
    public static UnityEngine.Vector3 LocalPosition { get; private set; }
    public static PlayerInputs? LocalInputs { get; private set; }

    public static void Bind(Session session)
    {
        _session = session;
        session.PeerConnected += () =>
        {
            _warnedSceneMismatch = false;
            Diag.Log($"coop: peer connected '{session.PeerName}'");
        };
        session.PeerLost += () =>
        {
            RemoteSlots.Reset();
            Diag.Log("coop: peer lost; co-op slot released");
        };
    }

    private static void ActorSync_ResetSafe()
    {
        try { ActorSync.Reset(); } catch (Exception ex) { Diag.Log("actorsync reset failed: " + Diag.Describe(ex)); }
    }

    public static void Unbind()
    {
        RemoteSlots.Reset();
        ActorSync_ResetSafe();
        _session = null;
    }

    public static void Tick()
    {
        var session = _session;
        if (session is null) return;

        var now = Session.Now();
        session.Tick(now);

        var local = ReadOwnCharacter();
        if (local is null) return;

        LocalPosition = local.Position;
        LocalInputs = local.Inputs;
        session.LocalCharacterId = local.CharacterId;
        session.LocalSceneName = local.SceneName;
        session.LocalSceneHash = local.SceneHash;

        if (local.SceneName != _lastScene)
        {
            _lastScene = local.SceneName;
            Diag.Log($"coop: entered map '{local.SceneName}' char='{local.CharacterId}'");
        }

        // The bot may only walk once the local body is actually playable and the peer's body is
        // bound; otherwise the window would measure a loading state, not input.
        if (RewiredInput.LocalPlayerId < 0)
        {
            try
            {
                var spp = Manager<SinglePlayerPlusManager>.Instance;
                var me = spp is null ? null : spp.allActivePlayers.Count > 0 ? spp.allActivePlayers[0] : null;
                if (me?.Player is not null) RewiredInput.LocalPlayerId = me.Player.id;
            }
            catch (Exception ex)
            {
                Diag.Log("coop: local Rewired player lookup failed: " + Diag.Describe(ex));
            }
        }

        if (RemoteSlots.Bound && SafeStateName().StartsWith("PlayerDefaultState")) InputSync.MarkGameplay(now);
        if (InputSync.WalkPhase != _lastWalkPhase)
        {
            _lastWalkPhase = InputSync.WalkPhase;
            _nextStatus = 0; // log a position line at the walk's start and end for the QA brackets
        }
        InputSync.Tick(session, local.Inputs, now, local.Position);
        TryBecomeSecondaryCharacter(session, local, now);

        if (session.Connected && session.PeerSceneHash != 0 && session.PeerSceneHash != local.SceneHash)
        {
            if (!_warnedSceneMismatch)
            {
                _warnedSceneMismatch = true;
                Diag.Log($"coop: peer is in '{session.PeerSceneName}' but we are in '{local.SceneName}'; co-op slot not bound until the maps match");
            }
        }
        else
        {
            _warnedSceneMismatch = false;
            if (session.PeerCharacterId != session.LocalCharacterId)
            {
                var wasBound = RemoteSlots.Bound;
                RemoteSlots.Tick(session, local.CharacterId, local.SceneHash, now);
                if (RemoteSlots.Bound && !wasBound)
                {
                    // Fresh binding: put the body where its owner is instead of where this copy's
                    // follower formation left it.
                    RemoteSlots.Correct(session.PeerId, session.PeerPosition, now, snap: true);
                }
                else if (RemoteSlots.Bound && now - session.PeerPositionAt < 1.5)
                {
                    RemoteSlots.Correct(session.PeerId, session.PeerPosition, now, snap: false);
                }
            }

            session.SendPose(local.Position, now);
        }

        CoopProbe.Tick(session, now);

        if (now >= _nextStatus)
        {
            // Route/battle runs need fine-grained positions: a 1.4 s walk is invisible at 10 s.
            var routeRun = Environment.GetEnvironmentVariable("SOSO_BATTLE_ROUTE") == "1" ||
                           !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SOSO_SCRIPT_FILE"));
            _nextStatus = now + (routeRun ? 1 : Environment.GetEnvironmentVariable("SOSO_SCRIPT_MOVE") == "1" ? 3 : 10);
            // Prefix kept byte-compatible with the pre-S1 format (the QA parser's contract); new
            // per-peer fields are appended after `joins=` so old and new parsers both work.
            Diag.Log($"sync: t={now:F1} scene={local.SceneName} char={local.CharacterId} sprite={local.SpriteName} " +
                     $"pos=({local.Position.x:F2},{local.Position.y:F2},{local.Position.z:F2}) " +
                     $"connected={session.Connected} peer='{session.PeerName}' " +
                     $"members={session.Transport.Members.Length} lobby={session.Transport.LobbyId ?? "-"} " +
                     $"remoteSlot={(RemoteSlots.Bound ? RemoteSlots.BoundCharacter : "none")} " +
                     $"remotePos=({RemoteSlots.PositionFor(session.PeerId).x:F2},{RemoteSlots.PositionFor(session.PeerId).y:F2},{RemoteSlots.PositionFor(session.PeerId).z:F2}) " +
                     $"inputIn={InputSync.FramesReceived} inputOut={InputSync.FramesSent} joins={RemoteSlots.Joins} " +
                     $"players={session.Peers.Count} " +
                     $"peers=[{string.Join("|", session.Peers.Select(p => $"{p.Index}:{p.CharacterId}:{(p.Connected ? "up" : "down")}"))}] " +
                     $"localReads={InputSync.LocalReads} gameLocalReads={InputSync.GameLocalReads} xz={InputSync.GameLocalXzReads} dir={InputSync.GameLocalDirReads} remoteReads={InputSync.RemoteReads} " +
                     $"state={SafeStateName()}");
        }
    }

    private sealed class LocalCharacter
    {
        public string CharacterId = "";
        public string SpriteName = "";
        public Vector3 Position;
        public string SceneName = "";
        public uint SceneHash;
        public PlayerInputs? Inputs;
    }

    private static LocalCharacter? ReadOwnCharacter()
    {
        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            if (ppm is null) return null;
            var leader = ppm.Leader;
            if (leader is null) return null;

            var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
            var renderer = leader.playerSpriteRenderer;
            var sprite = renderer is null ? null : renderer.sprite;
            return new LocalCharacter
            {
                CharacterId = SafeCharacterId(leader),
                SpriteName = sprite is null ? "" : sprite.name,
                Position = leader.Transform.position,
                SceneName = scene.name,
                SceneHash = Session.HashScene(scene.name),
                Inputs = leader.playerInputs
            };
        }
        catch (Exception ex)
        {
            Diag.Log("sync: reading own character failed: " + Diag.Describe(ex));
            return null;
        }
    }

    private static string SafeStateName()
    {
        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            var leader = ppm?.Leader;
            if (leader is null) return "none";
            var state = leader.stateMachine?.CurrentState;
            if (state is null) return "none";
            var playerState = state.TryCast<PlayerState>();
            var enumValue = playerState is null ? "?" : playerState.GetEnumValue().ToString();
            return state.GetIl2CppType().Name + "/" + enumValue;
        }
        catch
        {
            return "?";
        }
    }

    private static string SafeCharacterId(PlayerPartyCharacter leader)
    {
        try
        {
            return leader.characterDefinitionId.characterId ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// The joining player must not drive the same body as the host: both copies start from the same
    /// save with the same leader. The guest moves to the first party character that is neither its
    /// own nor the peer's.
    /// </summary>
    private static void TryBecomeSecondaryCharacter(Session session, LocalCharacter local, double now)
    {
        if (session.Transport.IsOwner) return;
        if (string.IsNullOrEmpty(session.PeerCharacterId)) return;
        if (local.CharacterId != session.PeerCharacterId) return;
        // Delay-join (local-start): keep the party leader as-is until the encounter's contact, so
        // pre-init snapshots ZALE. The swap happens during the intro, as it did in real12.
        if (RemoteSlots.JoinHeld) return;
        if (!EncounterSync.SwapGateAllows(now)) return;
        if (_swapAttempts >= 5) return;
        if (now < _nextSwapAttempt) return;
        _nextSwapAttempt = now + 3.0;

        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            if (ppm is null) return;
            var chars = ppm.CurrentPartyCharacters;
            if (chars is null || chars.Count < 2) return;

            for (var i = 0; i < chars.Count; i++)
            {
                var candidate = chars[i];
                if (candidate is null) continue;
                var id = candidate.characterDefinitionId;
                if (id.characterId == local.CharacterId) continue;
                if (id.characterId == session.PeerCharacterId) continue;
                _swapAttempts++;
                ppm.SetLeader(id);
                Diag.Log($"coop: guest leader '{local.CharacterId}' -> '{id.characterId}'");

                // SetLeader reorders the party but leaves the new leader in its follower state:
                // the game's own join flow hands a character to a player and calls
                // EnterPlayableState, which is what actually enables movement input.
                var spp = Manager<SinglePlayerPlusManager>.Instance;
                var me = spp is null ? null : spp.allActivePlayers.Count > 0 ? spp.allActivePlayers[0] : null;
                if (me is null)
                {
                    Diag.Log("coop: no local co-op player to hand the new leader to");
                    return;
                }

                var asCharacter = candidate.TryCast<ISinglePlayerPlusCharacter>();
                if (asCharacter is null)
                {
                    Diag.Log("coop: candidate is not an ISinglePlayerPlusCharacter");
                    return;
                }

                me.UnassignCharacter();
                me.AssignCharacter(asCharacter);
                me.EnterPlayableState(true);
                Diag.Log($"coop: local player now owns '{id.characterId}' (playing={me.Playing})");
                return;
            }
        }
        catch (Exception ex)
        {
            _swapAttempts++;
            Diag.Log("coop: leader swap failed: " + Diag.Describe(ex));
        }
    }
}
