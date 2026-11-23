using System;
using System.Collections.Generic;
using Rewired;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>One remote peer's binding to a local co-op slot.</summary>
internal sealed class RemoteBinding
{
    public ulong PeerId;
    public byte PeerIndex;
    public SinglePlayerPlusPlayer? Slot;
    public string CharacterId = "";
    public int RewiredPlayerId = -1;
    public double BoundAt;
    public double NextAttempt;
    public string LastStatus = "";

    public bool Playing
    {
        get
        {
            try { return Slot is not null && Slot.Playing; }
            catch { return false; }
        }
    }
}

/// <summary>
/// Uses the game's own local co-op for every remote human: for each connected peer that owns a
/// party character other than ours, claims a free <see cref="SinglePlayerPlusPlayer"/> slot, binds
/// it to a Rewired player id nobody else uses, assigns the character the peer plays, and marks that
/// character's <see cref="PlayerInputs"/> as network-fed. From then on the game treats every peer
/// exactly like an extra controller: movement, animation, followers, combat turns, all of it is the
/// game's own code.
///
/// Observed on build 2.0.58728: <c>Join()</c> takes effect immediately but
/// <c>AssignedCharacter</c> is filled on a later frame with a default character, so the wanted
/// character is assigned explicitly afterwards.
/// </summary>
internal static class RemoteSlots
{
    private static readonly Dictionary<ulong, RemoteBinding> Bindings = new();
    private static readonly HashSet<ulong> MissingCharLogged = new();
    private static readonly HashSet<ulong> SelfSkipLogged = new();
    private static readonly HashSet<ulong> SceneSkipLogged = new();
    private static int _joins;
    // Pre-init withhold: while set, Tick leaves this peer's binding alone (no re-seat, no stale
    // removal) and WithholdRemoteSlot has already removed its slot from the manager lists.
    private static ulong _heldPeerId;
    private static SinglePlayerPlusPlayer? _heldSlot;
    // Delay-join (local-start): while held, Tick seats no peer at all, so the local body keeps the
    // party leader (ZALE) and the encounter's DoPreInitialization snapshots players=1
    // currentPlayer='ZALE' - real12's actual sequence. Released at the contact; the slot then joins
    // and the guest swaps bodies during the intro.
    private static bool _joinHeld;
    private static string _joinHoldReason = "";

    public static bool JoinHeld => _joinHeld;

    /// <summary>Delay-swap (local-start): the guest's body swap waits until this time, so the
    /// encounter's pre-init/turn build can settle before the local slot changes character
    /// (real12's swap was +0.53 s after its contact; ours was +0.08 s and the turn went to ZALE).</summary>
    public static double SwapNotBefore { get; private set; }

    public static void DelaySwap(double seconds)
    {
        SwapNotBefore = Session.Now() + seconds;
        Diag.Log($"coop: body swap delayed {seconds:F2}s (not before t={SwapNotBefore:F2})");
    }

    public static void HoldJoin(string reason)
    {
        if (_joinHeld) return;
        _joinHeld = true;
        _joinHoldReason = reason;
        Diag.Log($"coop: join held ({reason}) t={Session.Now():F2}");
    }

    public static void ReleaseJoin(string reason)
    {
        if (!_joinHeld) return;
        _joinHeld = false;
        Diag.Log($"coop: join released ({reason}; held '{_joinHoldReason}') t={Session.Now():F2}");
        _joinHoldReason = "";
    }

    /// <summary>True when at least one peer owns a playable character on this machine.</summary>
    public static bool Bound
    {
        get
        {
            foreach (var binding in Bindings.Values)
            {
                if (IsBound(binding)) return true;
            }

            return false;
        }
    }

    public static int BoundCount
    {
        get
        {
            var count = 0;
            foreach (var binding in Bindings.Values)
            {
                if (IsBound(binding)) count++;
            }

            return count;
        }
    }

    /// <summary>Compatibility surface for the single-remote path: the first bound peer's character.</summary>
    public static string BoundCharacter
    {
        get
        {
            RemoteBinding? first = null;
            foreach (var binding in Bindings.Values)
            {
                if (!IsBound(binding)) continue;
                if (first is null || binding.PeerIndex < first.PeerIndex) first = binding;
            }

            return first?.CharacterId ?? "";
        }
    }

    public static int Joins => _joins;

    public static bool BoundFor(ulong peerId) =>
        Bindings.TryGetValue(peerId, out var binding) && IsBound(binding);

    public static string BoundCharacterFor(ulong peerId) =>
        Bindings.TryGetValue(peerId, out var binding) && IsBound(binding) ? binding.CharacterId : "";

    public static int SlotIndexFor(ulong peerId)
    {
        if (!Bindings.TryGetValue(peerId, out var binding) || binding.Slot is null) return -1;
        try { return binding.Slot.Index; } catch { return -1; }
    }

    public static bool JustBound(ulong peerId, double now) =>
        Bindings.TryGetValue(peerId, out var binding) &&
        IsBound(binding) &&
        now - binding.BoundAt <= 1.0;

    /// <summary>Where the character owned by <paramref name="peerId"/> currently stands on this
    /// machine. Used by the QA assertions to compare against the position the peer reports for
    /// itself.</summary>
    public static Vector3 PositionFor(ulong peerId)
    {
        var character = CharacterFor(peerId);
        if (character is null) return Vector3.zero;
        try { return character.Transform.position; }
        catch { return Vector3.zero; }
    }

    /// <summary>Pulls one peer-owned body toward the position its owner reports. Both machines
    /// simulate it from the same input; this only removes the drift (and the placement difference
    /// right after the slot is created). Small deltas are eased, large ones snapped. The
    /// authoritative position is the peer's own <c>PeerInfo.Pose</c>, not the primary's.</summary>
    public static void Correct(ulong peerId, Vector3 authoritative, double now, bool snap)
    {
        var character = CharacterFor(peerId);
        if (character is null) return;

        try
        {
            var current = character.Transform.position;
            var dx = authoritative.x - current.x;
            var dz = authoritative.z - current.z;
            var planar = MathF.Sqrt(dx * dx + dz * dz);
            if (!snap && planar < 0.35f) return;

            var t = snap || planar > 3f ? 1f : 0.25f;
            character.Transform.position = new Vector3(
                current.x + dx * t,
                current.y,
                current.z + dz * t);
        }
        catch (Exception ex)
        {
            Diag.Log("coop: pose correction failed: " + Diag.Describe(ex));
        }
    }

    public static void Reset()
    {
        foreach (var binding in Bindings.Values)
        {
            InputSync.UnbindPeer(binding.PeerId);
        }

        Bindings.Clear();
        RewiredInput.RemotePlayerId = -1;
        InputSync.Clear();
        _joinHeld = false;
        _joinHoldReason = "";
        SwapNotBefore = 0;
    }

    /// <summary>Binds every connected peer that owns a character on the current map. Peers are
    /// processed in player-index order so slot and Rewired id assignment are deterministic.
    /// <paramref name="localCharacterId"/> is the body this machine drives and is never handed to a
    /// remote slot.</summary>
    public static void Tick(Session session, string localCharacterId, uint localSceneHash, double now)
    {
        // Delay-join: seat nothing while the hold is on (the stale sweep included - an existing
        // binding is left alone). Released at the encounter's contact, during the intro.
        if (_joinHeld) return;

        var active = new List<PeerInfo>();
        var activeIds = new HashSet<ulong>();
        foreach (var peer in session.Peers)
        {
            if (!peer.Connected) continue;
            if (string.IsNullOrEmpty(peer.CharacterId))
            {
                if (MissingCharLogged.Add(peer.Id))
                    Diag.Log($"coop: peer {peer.Index} has no character yet (skipped; will bind when announced)");
                continue;
            }
            if (peer.CharacterId == localCharacterId)
            {
                if (SelfSkipLogged.Add(peer.Id))
                    Diag.Log($"coop: peer {peer.Index} character '{peer.CharacterId}' is this machine's body");
                continue;
            }
            if (peer.SceneHash != 0 && peer.SceneHash != localSceneHash)
            {
                if (SceneSkipLogged.Add(peer.Id))
                    Diag.Log($"coop: peer {peer.Index} on scene {peer.SceneHash:X8} != local {localSceneHash:X8}");
                continue;
            }
            active.Add(peer);
            activeIds.Add(peer.Id);
        }

        active.Sort((a, b) => a.Index.CompareTo(b.Index));

        // A deliberately withheld peer is not re-seated and not treated as stale: the hold exists
        // so EncounterPlayersManager snapshots one player across DoPreInitialization. Without this
        // guard ClaimSlot would take a fresh free slot and Join it, and the later restore would
        // leave two peer slots (activeCoopPlayers=3).
        if (_heldPeerId != 0 && !activeIds.Contains(_heldPeerId))
        {
            Diag.Log("coop: preinit hold released (peer no longer active)");
            _heldPeerId = 0;
            _heldSlot = null;
        }

        // Forget peers that left, changed to our own body, or are no longer on this map; their
        // character and Rewired id become available again.
        List<ulong>? stale = null;
        foreach (var pair in Bindings)
        {
            if (pair.Key == _heldPeerId) continue;
            if (activeIds.Contains(pair.Key)) continue;
            stale ??= new List<ulong>();
            stale.Add(pair.Key);
        }

        if (stale is not null)
        {
            foreach (var peerId in stale)
            {
                InputSync.UnbindPeer(peerId);
                Bindings.Remove(peerId);
            }

            UpdateLegacyRemoteId();
        }

        foreach (var peer in active)
        {
            if (peer.Id == _heldPeerId) continue;   // withheld across an encounter pre-init
            if (!Bindings.TryGetValue(peer.Id, out var binding))
            {
                binding = new RemoteBinding { PeerId = peer.Id, PeerIndex = peer.Index };
                Bindings[peer.Id] = binding;
            }

            binding.PeerIndex = peer.Index;

            if (IsSeated(binding, peer))
            {
                EnsureSeated(binding, peer, now);
                continue;
            }

            if (now < binding.NextAttempt) continue;
            binding.NextAttempt = now + 1.0;
            Bind(binding, peer, localCharacterId, now);
        }
    }

    private static void Bind(RemoteBinding binding, PeerInfo peer, string localCharacterId, double now)
    {
        try
        {
            if (string.IsNullOrEmpty(peer.CharacterId)) return;
            if (peer.CharacterId == localCharacterId)
            {
                Status(binding, $"peer {peer.Index} plays our own character '{peer.CharacterId}'; not binding", now);
                return;
            }

            foreach (var other in Bindings.Values)
            {
                if (other.PeerId == binding.PeerId) continue;
                if (other.CharacterId == peer.CharacterId && other.Slot is not null)
                {
                    Status(binding, $"character '{peer.CharacterId}' already bound to peer {other.PeerIndex}", now);
                    return;
                }
            }

            var spp = Manager<SinglePlayerPlusManager>.Instance;
            if (spp is null) return;
            var ppm = Manager<PlayerPartyManager>.Instance;
            if (ppm is null) return;

            var character = FindCharacter(ppm, peer.CharacterId);
            if (character is null)
            {
                Status(binding, $"peer {peer.Index} character '{peer.CharacterId}' is not in this party", now);
                return;
            }

            var slot = ClaimSlot(spp, binding, localCharacterId);
            if (slot is null)
            {
                Status(binding, "no free co-op slot", now);
                return;
            }

            var rewiredId = ClaimRewiredId(binding);
            if (rewiredId < 0)
            {
                Status(binding, "no Rewired player left for the remote slot", now);
                return;
            }

            var rewired = ReInput.players.GetPlayer(rewiredId);
            if (rewired is null)
            {
                Status(binding, $"Rewired player {rewiredId} is not available", now);
                return;
            }

            try
            {
                if (slot.Player is null || slot.Player.id != rewiredId) slot.SetPlayer(rewired);
                Diag.Log($"coop: slot player local={RewiredInput.LocalPlayerId} remote={rewiredId} name={rewired.name}");
            }
            catch (Exception ex)
            {
                Diag.Log("coop: SetPlayer failed: " + Diag.Describe(ex));
                return;
            }

            if (!SafePlaying(slot))
            {
                slot.Join();
                _joins++;
                Diag.Log($"coop: slot joined (index={slot.Index} player={(slot.Player is null ? "null" : slot.Player.name)} joins={_joins})");
            }

            // Join assigns a default character on a later frame; force the one the peer plays.
            try { slot.UnassignCharacter(); }
            catch (Exception ex) { Diag.Log("coop: UnassignCharacter: " + Diag.Describe(ex)); }

            try
            {
                var asCoopCharacter = character.TryCast<ISinglePlayerPlusCharacter>();
                if (asCoopCharacter is null)
                {
                    Diag.Log("coop: character does not implement ISinglePlayerPlusCharacter");
                    return;
                }

                slot.AssignCharacter(asCoopCharacter);
                // AssignCharacter alone leaves the body in its follower state; the game's own join
                // flow calls this to make it actually read movement input.
                slot.EnterPlayableState(true);
            }
            catch (Exception ex)
            {
                Diag.Log("coop: AssignCharacter failed: " + Diag.Describe(ex));
                return;
            }

            binding.Slot = slot;
            binding.CharacterId = peer.CharacterId;
            binding.RewiredPlayerId = rewiredId;
            binding.BoundAt = now;
            InputSync.SetRemotePlayer(binding.PeerId, rewiredId);
            UpdateLegacyRemoteId();
            Diag.Log($"coop: peer {peer.Index} remote Rewired player id={rewiredId}");
            MarkInputs(binding);
            Diag.Log($"coop: peer {peer.Index} bound to '{binding.CharacterId}' (slot index={slot.Index}, playing={SafePlaying(slot)})");
            Status(binding, "bound", now);
        }
        catch (Exception ex)
        {
            Diag.Log("coop: bind failed: " + Diag.Describe(ex));
        }
    }

    /// <summary>Keeps an already bound peer mapping fresh after the game reloads input objects.</summary>
    private static void EnsureSeated(RemoteBinding binding, PeerInfo peer, double now)
    {
        try
        {
            if (binding.RewiredPlayerId >= 0 && binding.RewiredPlayerId == RewiredInput.LocalPlayerId)
            {
                // The local human's Rewired id became known (or changed); give this peer another.
                var replacement = ClaimRewiredId(binding);
                if (replacement >= 0 && replacement != binding.RewiredPlayerId)
                {
                    binding.RewiredPlayerId = replacement;
                    var rewired = ReInput.players.GetPlayer(replacement);
                    if (rewired is not null && binding.Slot is not null &&
                        (binding.Slot.Player is null || binding.Slot.Player.id != replacement))
                    {
                        binding.Slot.SetPlayer(rewired);
                    }

                    UpdateLegacyRemoteId();
                }
            }

            InputSync.SetRemotePlayer(binding.PeerId, binding.RewiredPlayerId);
            MarkInputs(binding);
        }
        catch (Exception ex)
        {
            Diag.Log($"coop: ensuring peer {peer.Index} inputs failed: " + Diag.Describe(ex));
        }
    }

    private static bool IsSeated(RemoteBinding binding, PeerInfo peer)
    {
        if (binding.Slot is null) return false;
        if (binding.CharacterId != peer.CharacterId) return false;
        if (binding.RewiredPlayerId < 0) return false;
        if (!SafePlaying(binding.Slot)) return false;

        try
        {
            var spp = Manager<SinglePlayerPlusManager>.Instance;
            var players = spp?.allPlayers;
            if (players is null) return false;

            var present = false;
            for (var i = 0; i < players.Count; i++)
            {
                if (!SameSlot(players[i], binding.Slot)) continue;
                present = true;
                break;
            }

            if (!present) return false;
        }
        catch
        {
            return false;
        }

        return AssignedCharacterId(binding.Slot) == binding.CharacterId;
    }

    private static SinglePlayerPlusPlayer? ClaimSlot(SinglePlayerPlusManager spp, RemoteBinding binding, string localCharacterId)
    {
        var players = spp.allPlayers;
        if (players is null) return null;

        // Reuse the slot this peer already owns, if the game kept it.
        if (binding.Slot is not null)
        {
            var present = false;
            for (var i = 0; i < players.Count; i++)
            {
                if (!SameSlot(players[i], binding.Slot)) continue;
                present = true;
                break;
            }

            if (present &&
                !IsLocalSlot(spp, binding.Slot, localCharacterId) &&
                !SlotClaimedByOther(binding.PeerId, binding.Slot))
            {
                return binding.Slot;
            }
        }

        // Free slots first (not joined to any player yet).
        for (var i = 0; i < players.Count; i++)
        {
            var candidate = players[i];
            if (candidate is null) continue;
            if (SafeIndex(candidate) >= 0) continue; // already an active player
            if (IsLocalSlot(spp, candidate, localCharacterId)) continue;
            if (SlotClaimedByOther(binding.PeerId, candidate)) continue;
            return candidate;
        }

        // Fall back to a playing slot this peer (or a departed peer) left behind.
        for (var i = 0; i < players.Count; i++)
        {
            var candidate = players[i];
            if (candidate is null) continue;
            if (!SafePlaying(candidate)) continue;
            if (IsLocalSlot(spp, candidate, localCharacterId)) continue;
            if (SlotClaimedByOther(binding.PeerId, candidate)) continue;
            return candidate;
        }

        return null;
    }

    private static int ClaimRewiredId(RemoteBinding binding)
    {
        try
        {
            var localId = RewiredInput.LocalPlayerId;
            if (binding.RewiredPlayerId >= 0 &&
                binding.RewiredPlayerId != localId &&
                !RewiredClaimedByOther(binding.PeerId, binding.RewiredPlayerId))
            {
                return binding.RewiredPlayerId;
            }

            var count = ReInput.players.playerCount;
            for (var i = 0; i < count; i++)
            {
                var candidate = ReInput.players.GetPlayer(i);
                if (candidate is null) continue;
                if (candidate.id == localId) continue;
                if (RewiredClaimedByOther(binding.PeerId, candidate.id)) continue;
                return candidate.id;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("coop: Rewired player lookup failed: " + Diag.Describe(ex));
        }

        return -1;
    }

    /// <summary>Single-remote compatibility: keep <see cref="RewiredInput.RemotePlayerId"/> set only
    /// while exactly one peer is bound, so the legacy path cannot route one peer's input to another.</summary>
    private static void UpdateLegacyRemoteId()
    {
        if (Bindings.Count == 1)
        {
            foreach (var binding in Bindings.Values)
            {
                RewiredInput.RemotePlayerId = binding.RewiredPlayerId;
                return;
            }
        }

        RewiredInput.RemotePlayerId = -1;
    }

    private static PlayerPartyCharacter? CharacterFor(ulong peerId)
    {
        if (!Bindings.TryGetValue(peerId, out var binding)) return null;
        var slot = binding.Slot;
        if (slot is null) return null;
        try
        {
            var assigned = slot.AssignedCharacter;
            if (assigned is null) return null;
            return assigned.TryCast<PlayerPartyCharacter>();
        }
        catch
        {
            return null;
        }
    }

    private static PlayerPartyCharacter? FindCharacter(PlayerPartyManager ppm, string characterId)
    {
        var chars = ppm.CurrentPartyCharacters;
        if (chars is null) return null;
        for (var i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c is null) continue;
            if (c.characterDefinitionId.characterId == characterId) return c;
        }

        return null;
    }

    private static string AssignedCharacterId(SinglePlayerPlusPlayer slot)
    {
        try
        {
            var assigned = slot.AssignedCharacter;
            if (assigned is null) return "";
            var character = assigned.TryCast<PlayerPartyCharacter>();
            return character is null ? "" : character.characterDefinitionId.characterId ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static bool IsLocalSlot(SinglePlayerPlusManager spp, SinglePlayerPlusPlayer slot, string localCharacterId)
    {
        try
        {
            if (SafeIndex(slot) == 0) return true;
            var localId = RewiredInput.LocalPlayerId;
            if (localId >= 0 && slot.Player is not null && slot.Player.id == localId) return true;
            var active = spp.allActivePlayers;
            if (active is not null && active.Count > 0 && SameSlot(active[0], slot)) return true;
            if (!string.IsNullOrEmpty(localCharacterId) && AssignedCharacterId(slot) == localCharacterId) return true;
        }
        catch
        {
            // Fall through: an unreadable slot is treated as claimable; SetPlayer/Assign will log.
        }

        return false;
    }

    private static bool SlotClaimedByOther(ulong peerId, SinglePlayerPlusPlayer slot)
    {
        foreach (var other in Bindings.Values)
        {
            if (other.PeerId == peerId || other.Slot is null) continue;
            if (SameSlot(other.Slot, slot)) return true;
        }

        return false;
    }

    private static bool RewiredClaimedByOther(ulong peerId, int rewiredId)
    {
        foreach (var other in Bindings.Values)
        {
            if (other.PeerId == peerId) continue;
            if (other.RewiredPlayerId == rewiredId) return true;
        }

        return false;
    }

    private static bool SameSlot(SinglePlayerPlusPlayer a, SinglePlayerPlusPlayer b)
    {
        if (a is null || b is null) return false;
        if (ReferenceEquals(a, b)) return true;
        try { return a.Pointer == b.Pointer; }
        catch { return false; }
    }

    private static int SafeIndex(SinglePlayerPlusPlayer slot)
    {
        try { return slot.Index; }
        catch { return -1; }
    }

    private static bool SafePlaying(SinglePlayerPlusPlayer slot)
    {
        try { return slot.Playing; }
        catch { return false; }
    }

    /// <summary>Local-start experiment: the peer's co-op slot, withheld from the manager lists
    /// across the encounter's DoPreInitialization so the fight snapshots one local player.</summary>
    internal readonly struct RemoteWithhold
    {
        public readonly SinglePlayerPlusPlayer? Slot;
        public readonly int AllIndex;
        public readonly int ActiveIndex;
        public RemoteWithhold(SinglePlayerPlusPlayer? slot, int allIndex, int activeIndex)
        {
            Slot = slot; AllIndex = allIndex; ActiveIndex = activeIndex;
        }
        public bool Valid => Slot is not null;
    }

    /// <summary>Remove the bound peer slot from SinglePlayerPlusManager's lists (allPlayers,
    /// allActivePlayers, activeAdditionalPlayers) so EncounterPlayersManager snapshots one player.</summary>
    public static RemoteWithhold WithholdRemoteSlot()
    {
        try
        {
            var spp = Manager<SinglePlayerPlusManager>.Instance;
            if (spp is null) { Diag.Log("coop: preinit withhold skipped: no SinglePlayerPlusManager"); return default; }
            SinglePlayerPlusPlayer? target = null;
            foreach (var b in Bindings.Values)
            {
                if (b.Slot is not null && SafePlaying(b.Slot)) { target = b.Slot; break; }
            }
            if (target is null) { Diag.Log("coop: preinit withhold skipped: no bound playing slot"); return default; }
            foreach (var b in Bindings.Values)
            {
                if (b.Slot is not null && SameSlot(b.Slot, target)) { _heldPeerId = b.PeerId; break; }
            }
            _heldSlot = target;
            var allIndex = IndexOfPointer(spp.allPlayers, target);
            var activeIndex = IndexOfPointer(spp.allActivePlayers, target);
            var removed = 0;
            if (allIndex >= 0) { spp.allPlayers.RemoveAt(allIndex); removed++; }
            if (activeIndex >= 0) { spp.allActivePlayers.RemoveAt(activeIndex); removed++; }
            try
            {
                var ai = IndexOfPointer(spp.activeAdditionalPlayers, target);
                if (ai >= 0) spp.activeAdditionalPlayers.RemoveAt(ai);
            }
            catch { }
            Diag.Log($"coop: preinit withhold remote slot index={SafeIndex(target)} allIndex={allIndex} activeIndex={activeIndex} " +
                     $"removed={removed} heldPeer={_heldPeerId} lists all={spp.allPlayers.Count} active={spp.allActivePlayers.Count}");
            return new RemoteWithhold(target, allIndex, activeIndex);
        }
        catch (Exception ex)
        {
            Diag.Log("coop: preinit withhold failed: " + Diag.Describe(ex));
            return default;
        }
    }

    /// <summary>Put the withheld peer slot back (during the intro) so the peer is attached for the turn.
    /// Idempotent: if the peer is already seated (the same slot, or a replacement slot the game
    /// re-joined for the same character), nothing is inserted and the restore logs it.</summary>
    public static void RestoreRemoteSlot(RemoteWithhold held)
    {
        var slot = held.Slot;
        if (slot is null) { _heldPeerId = 0; _heldSlot = null; return; }
        try
        {
            var spp = Manager<SinglePlayerPlusManager>.Instance;
            if (spp is null) { Diag.Log("coop: preinit restore skipped: no SinglePlayerPlusManager"); _heldPeerId = 0; _heldSlot = null; return; }
            // Release the hold first so Tick can seat this peer again from now on.
            _heldPeerId = 0;
            _heldSlot = null;
            var presentAll = IndexOfPointer(spp.allPlayers, slot) >= 0;
            var presentActive = IndexOfPointer(spp.allActivePlayers, slot) >= 0;
            var replacement = presentAll && presentActive ? null : FindReplacementSlot(spp, slot);
            if ((presentAll && presentActive) || replacement is not null)
            {
                Diag.Log($"coop: restore: already present slot index={SafeIndex(slot)} all={presentAll} active={presentActive} " +
                         $"replacement={(replacement is null ? "none" : SafeIndex(replacement).ToString())} " +
                         $"lists all={spp.allPlayers.Count} active={spp.allActivePlayers.Count} " +
                         $"activeCoopPlayers={spp.allActivePlayers.Count}");
                return;
            }
            if (!presentAll)
            {
                if (held.AllIndex >= 0 && held.AllIndex <= spp.allPlayers.Count) spp.allPlayers.Insert(held.AllIndex, slot);
                else spp.allPlayers.Add(slot);
            }
            if (!presentActive)
            {
                if (held.ActiveIndex >= 0 && held.ActiveIndex <= spp.allActivePlayers.Count) spp.allActivePlayers.Insert(held.ActiveIndex, slot);
                else spp.allActivePlayers.Add(slot);
            }
            Diag.Log($"coop: preinit peer attached at intro slot index={SafeIndex(slot)} " +
                     $"lists all={spp.allPlayers.Count} active={spp.allActivePlayers.Count} " +
                     $"activeCoopPlayers={spp.allActivePlayers.Count}");
        }
        catch (Exception ex)
        {
            Diag.Log("coop: preinit restore failed: " + Diag.Describe(ex));
        }
    }

    /// <summary>Another playing slot already seated for the same character (the game re-joined one
    /// while our hold was in effect). Used to keep the restore from adding a duplicate.</summary>
    private static SinglePlayerPlusPlayer? FindReplacementSlot(SinglePlayerPlusManager spp, SinglePlayerPlusPlayer held)
    {
        try
        {
            var wanted = AssignedCharacterId(held);
            if (string.IsNullOrEmpty(wanted)) return null;
            var players = spp.allPlayers;
            if (players is null) return null;
            for (var i = 0; i < players.Count; i++)
            {
                var candidate = players[i];
                if (candidate is null || SameSlot(candidate, held)) continue;
                if (!SafePlaying(candidate)) continue;
                if (AssignedCharacterId(candidate) == wanted) return candidate;
            }
        }
        catch { }
        return null;
    }

    private static int IndexOfPointer(Il2CppSystem.Collections.Generic.List<SinglePlayerPlusPlayer>? list, SinglePlayerPlusPlayer target)
    {
        if (list is null) return -1;
        try
        {
            for (var i = 0; i < list.Count; i++)
            {
                var item = list[i];
                if (item is not null && item.Pointer == target.Pointer) return i;
            }
        }
        catch { }
        return -1;
    }

    private static bool IsBound(RemoteBinding binding) =>
        binding.Slot is not null && !string.IsNullOrEmpty(binding.CharacterId);

    private static void MarkInputs(RemoteBinding binding)
    {
        try
        {
            var slot = binding.Slot;
            if (slot is null) return;
            var assigned = slot.AssignedCharacter;
            if (assigned is null) return;
            var character = assigned.TryCast<PlayerPartyCharacter>();
            var inputs = character?.playerInputs;
            if (inputs is null) return;
            InputSync.MarkRemote(binding.PeerId, inputs);
        }
        catch (Exception ex)
        {
            Diag.Log($"coop: marking peer {binding.PeerIndex} inputs failed: " + Diag.Describe(ex));
        }
    }

    private static void Status(RemoteBinding binding, string text, double now)
    {
        if (binding.LastStatus == text) return;
        binding.LastStatus = text;
        Diag.Log("coop: " + text);
    }
}
