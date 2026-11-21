using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SeaOfStarsOnline;

/// <summary>
/// Host-authoritative streaming of world actors (enemies, NPCs, moving interactables).
///
/// The host samples the actors its players can see at 10 Hz and broadcasts one aggregate snapshot
/// per tick. Peers never spawn anything: they look the actor up by a stable key in their own copy
/// of the map and correct its transform / facing / HP. An actor that disappears or dies on the
/// authority is tombstoned with an incremented epoch and hidden once on every peer.
///
/// Ownership
///   Every actor carries <c>(key, ownerIndex, epoch)</c>. The lobby owner is player index 0 and
///   initially owns every actor it discovers. <see cref="SetOwner"/> hands one actor to another
///   player and bumps the epoch. Both sides keep the highest epoch they have seen; an update from
///   a superseded owner (or an older epoch) is dropped, so a stale owner cannot resurrect a dead
///   actor. Only the machine that owns a key streams it.
///
/// Wire format (all frames start with 'S', Session.ProtocolVersion, type; sent on data channel 0)
///
///   32 Snapshot (unreliable, one or more parts per tick, split at 59900 body bytes)
///      u32 tick, u32 sceneHash, u8 senderIndex, u8 part, u8 parts, u16 count
///      per actor (27 bytes):
///        u64 key, i16 x, i16 y, i16 z  (1/20 m), u8 facing,
///        u8 hpRatio (255 = full/unknown), u8 flags (1 alive, 2 hasAnim, 4 moved),
///        u32 animHash (state type name hash), u8 animTime, u32 epoch, u8 ownerIndex
///
///   33 Ownership / revive (reliable)
///      u32 sceneHash, u64 key, u8 ownerIndex, u32 epoch, u8 flags (1 = alive, 0 = dead)
///
///   34 Despawn (reliable)
///      u32 sceneHash, u64 key, u32 epoch, u8 ownerIndex, u8 reason (0 destroyed, 1 inactive/dead)
///
/// Integration (main agent owns these files):
///   * GameSync.Tick, after session.SendPose:  ActorSync.Tick(session, local.Position, now);
///   * Session.OnEnvelope default case:       if (ActorSync.TryHandle(type, r, envelope.Peer)) break;
///   * GameSync.Unbind / Plugin.StopSession:   ActorSync.Reset();
///
/// <see cref="Session.ProtocolVersion"/> is deliberately unchanged: these are new message types on
/// the existing framed data channel, ignored by older builds.
/// </summary>
internal static class ActorSync
{
    // Message types on the data channel (>= 32 is this module's range).
    public const byte MsgSnapshot = 32;
    public const byte MsgOwnership = 33;
    public const byte MsgDespawn = 34;

    private const byte ChannelData = 0;
    private const float SampleRadius = 32f;
    private const float SampleRadiusSq = SampleRadius * SampleRadius;
    private const int MaxActors = 120;
    private const int EntrySize = 27;
    private const int SnapshotHeader = 13;
    private const int MaxBody = 59900;         // mock datagram cap is 60000 including our 3-byte frame
    private const int MaxEntriesPerPart = (MaxBody - SnapshotHeader) / EntrySize;
    private const double SendInterval = 0.1;   // 10 Hz
    private const double DiscoverInterval = 2.0;
    private const double DeathCheckInterval = 1.0;
    private const byte FlagAlive = 1;
    private const byte FlagHasAnim = 2;
    private const byte FlagMoved = 4;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private enum Kind : byte
    {
        Enemy = 0,
        Npc = 1,
        Interactable = 2
    }

    private sealed class LocalActor
    {
        public ulong Key;
        public int InstanceId;
        public string Label = "";
        public Kind Kind;
        public Component Root = null!;
        public GameObject Go = null!;
        public Transform Xform = null!;
        public NPCController? Npc;
        public Enemy? Enemy;
        public InteractiveObject? Interactive;
        public SpriteRenderer? Sprite;
        public CombatTarget? Target;
        public LogicClippableObject? Cull;
        public Vector3 SpawnPosition;
        public Vector3 LastSamplePosition;
        public bool Dynamic = true;       // interactables become dynamic once they move
        public bool DeadSent;             // local authority already announced its death
        public bool DeathApplied;         // peer already hid this actor
        public bool LoggedRemoteApply;
        public double InactiveSince = -1;
        public double NextPermaCheck;
        public double NextHpApply;
        public double NextAnimCheck;
        public bool DeathWasActive;
        public uint AnimHash;
        public double NextAnimSample;
    }

    private sealed class OwnerEntry
    {
        public byte Owner;
        public uint Epoch;
        public bool Dead;
        public bool DeadFromWire;
        public bool IsMine;
        public string Label = "";
    }

    private struct SampleEntry
    {
        public ulong Key;
        public Vector3 Position;
        public byte Facing;
        public byte Hp;
        public byte Flags;
        public uint AnimHash;
        public byte AnimTime;
        public uint Epoch;
        public byte Owner;
        public float DistSq;
    }

    private struct ViewSample
    {
        public Vector3 Position;
        public uint Epoch;
        public byte Owner;
        public bool Dead;
        public double At;
    }

    private struct PendingDespawn
    {
        public ulong Key;
        public uint Epoch;
        public byte Owner;
        public byte Reason;
    }

    private struct PendingOwnership
    {
        public ulong Key;
        public byte Owner;
        public uint Epoch;
        public bool Alive;
    }

    private static Session? _session;
    private static readonly Dictionary<int, LocalActor> LocalById = new();
    private static readonly Dictionary<ulong, LocalActor> LocalByKey = new();
    private static readonly Dictionary<ulong, OwnerEntry> Owners = new();
    private static readonly Dictionary<ulong, ViewSample> View = new();
    private static readonly List<SampleEntry> Sample = new(MaxActors + 16);
    private static readonly List<ulong> PruneKeys = new();
    private static readonly List<PendingDespawn> PendingDespawns = new();
    private static readonly List<PendingOwnership> PendingOwnerships = new();
    private static readonly uint[] LastRemoteTick = new uint[256];
    private static readonly DistanceComparer DistComparer = new();

    private static string _sceneName = "";
    private static uint _sceneHash;
    private static byte _localIndex;
    private static Vector3 _lastLocalPosition;
    private static byte _discoverRound;
    private static uint _tickSeq;
    private static double _nextSend;
    private static double _nextDiscover;
    private static double _nextDeathCheck;
    private static double _nextStatus;
    private static double _nextPrune;
    private static int _newActorLogs;
    private static int _newRemoteLogs;
    private static int _permaErrorLogged;
    private static int _discoverErrorLogged;
    private static double _nextForceDiscover;
    private static double _nextErrorLog;

    // Counters exposed through SnapshotForLogs (QA reads these).
    private static long _entriesSent;
    private static long _entriesApplied;
    private static long _entriesDropped;
    private static long _messagesSent;
    private static long _bytesSent;
    private static long _despawnsSent;
    private static long _despawnsApplied;
    private static long _handoffs;
    private static long _missed;
    private static long _animMismatch;
    private static int _peerCount;
    // Lab-only death production. No Rewired action can win a battle, so SOSO_DEBUG_ACTOR_KILL
    // deactivates one host-owned actor and lets CheckLocalDeaths emit the real despawn.
    private static readonly string DebugKillTarget = Environment.GetEnvironmentVariable("SOSO_DEBUG_ACTOR_KILL") ?? "";
    private static bool _debugKillDone;
    private static double _attachedAt;

    /// <summary>
    /// Main-thread pump. Call once per frame from GameSync after the pose has been sent.
    /// <paramref name="localPosition"/> is the local leader's position; peers' poses come from the
    /// session and are used for the visibility radius and distance cap.
    /// </summary>
    public static void Tick(Session session, Vector3 localPosition, double now)
    {
        if (session is null || session.Disposed)
        {
            if (_session is not null) Reset();
            return;
        }

        if (!ReferenceEquals(session, _session))
        {
            Reset();
            _session = session;
            _localIndex = LocalIndexOf(session);
            _attachedAt = now;
            Diag.Log($"actorsync: attached role={(IsHost(session) ? "host" : "peer")} localIndex={_localIndex}");
        }

        RefreshScene();
        if (string.IsNullOrEmpty(_sceneName)) return;

        _peerCount = CountConnectedPeers(session);
        _lastLocalPosition = localPosition;
        TryDebugKill(session, now);

        if (now >= _nextDiscover)
        {
            _nextDiscover = now + DiscoverInterval;
            Discover(force: false);
        }

        if (now >= _nextDeathCheck)
        {
            _nextDeathCheck = now + DeathCheckInterval;
            ReclaimOrphanedOwners(session);
            CheckLocalDeaths(session, now);
            EnforceRemoteDeaths();
        }

        SendPending(session);

        if (now >= _nextSend)
        {
            var behind = now - _nextSend;
            _nextSend = now + SendInterval;
            // Do not try to catch up after a long hitch: one snapshot is enough.
            if (behind > 1.0) _nextSend = now + SendInterval;
            SendSnapshot(session, localPosition, now);
        }

        if (now >= _nextPrune)
        {
            _nextPrune = now + 1.0;
            PruneView(now);
        }

        if (now >= _nextStatus)
        {
            _nextStatus = now + 5.0;
            Diag.Log(SnapshotForLogs());
        }
    }

    /// <summary>
    /// Routes a decoded session message. Returns true when the type belongs to this module.
    /// The optional peer id is used only for diagnostics; ownership is carried in the payload so
    /// the two-argument form used by the contract remains sufficient.
    /// </summary>
    public static bool TryHandle(byte type, BinaryReader r) => TryHandle(type, r, 0);

    public static bool TryHandle(byte type, BinaryReader r, ulong fromPeer)
    {
        if (type < MsgSnapshot || type > MsgDespawn) return false;
        try
        {
            switch (type)
            {
                case MsgSnapshot: HandleSnapshot(r); break;
                case MsgOwnership: HandleOwnership(r); break;
                case MsgDespawn: HandleDespawn(r); break;
            }
        }
        catch (EndOfStreamException)
        {
            Diag.Log($"actorsync: truncated type={type} peer={fromPeer}");
        }
        catch (Exception ex)
        {
            Diag.Log($"actorsync: handler type={type} peer={fromPeer} failed: {Diag.Describe(ex)}");
        }

        return true;
    }

    /// <summary>One-line state for the QA status line, including a position sample for the actors
    /// currently in view. Stable <c>key=value</c> fields; no multiline output.</summary>
    public static string SnapshotForLogs()
    {
        var sb = new StringBuilder(320);
        sb.Append("actorsync: role=").Append(IsHost(_session) ? "host" : "peer");
        sb.Append(" scene='").Append(_sceneName).Append('\'');
        sb.Append(" sceneHash=").Append(_sceneHash);
        sb.Append(" local=").Append(LocalById.Count);
        sb.Append(" tracked=").Append(Owners.Count);
        sb.Append(" view=").Append(View.Count);
        sb.Append(" actors=").Append(View.Count);
        sb.Append(" peers=").Append(_peerCount);
        sb.Append(" sent=").Append(_entriesSent);
        sb.Append(" applied=").Append(_entriesApplied);
        sb.Append(" dropped=").Append(_entriesDropped);
        sb.Append(" missed=").Append(_missed);
        sb.Append(" despawnOut=").Append(_despawnsSent);
        sb.Append(" despawnIn=").Append(_despawnsApplied);
        sb.Append(" handoffs=").Append(_handoffs);
        sb.Append(" animMismatch=").Append(_animMismatch);
        sb.Append(" msgs=").Append(_messagesSent);
        sb.Append(" bytes=").Append(_bytesSent);
        sb.Append(" tick=").Append(_tickSeq);

        sb.Append(" sample=[");
        var shown = 0;
        foreach (var pair in View)
        {
            if (shown >= MaxActors) break;
            var v = pair.Value;
            if (shown > 0) sb.Append(';');
            sb.Append(pair.Key.ToString("X16", Invariant)).Append('@')
              .Append(v.Position.x.ToString("F2", Invariant)).Append(',')
              .Append(v.Position.y.ToString("F2", Invariant)).Append(',')
              .Append(v.Position.z.ToString("F2", Invariant))
              .Append(":e").Append(v.Epoch)
              .Append(":o").Append(v.Owner)
              .Append(v.Dead ? ":dead" : "");
            shown++;
        }

        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// Hands <paramref name="key"/> to another player. Host only. Bumps the epoch, so updates from
    /// the previous owner stop applying, and announces the new owner reliably to every peer.
    /// Returns false when this machine is not the lobby owner or there is no session.
    /// </summary>
    public static bool SetOwner(ulong key, byte ownerIndex)
    {
        var session = _session;
        if (session is null || !IsHost(session)) return false;

        var own = GetOrCreateOwner(key);
        if (own.Epoch == 0) own.Epoch = 1;
        var previous = own.Owner;
        own.Epoch = own.Epoch >= uint.MaxValue ? 2 : own.Epoch + 1;
        own.Owner = ownerIndex;
        own.Dead = false;
        own.DeadFromWire = false;
        own.IsMine = ownerIndex == _localIndex;
        PendingOwnerships.Add(new PendingOwnership
        {
            Key = key, Owner = ownerIndex, Epoch = own.Epoch, Alive = true
        });
        _handoffs++;
        Diag.Log($"actorsync: handoff key={key:X16} owner {previous}->{ownerIndex} epoch={own.Epoch} label='{own.Label}'");
        return true;
    }

    /// <summary>Clears all per-scene and per-session state. Call from GameSync.Unbind /
    /// Plugin.StopSession so a later session starts clean.</summary>
    public static void Reset()
    {
        var hadState = _session is not null || LocalById.Count > 0;
        _session = null;
        ClearScene();
        _sceneName = "";
        _sceneHash = 0;
        _localIndex = 0;
        LastRemoteTick.AsSpan().Clear();
        if (hadState) Diag.Log("actorsync: reset");
    }

    // ---------------------------------------------------------------- scene / discovery

    private static void RefreshScene()
    {
        string name;
        uint hash;
        try
        {
            var scene = SceneManager.GetActiveScene();
            name = scene.name ?? "";
            hash = Session.HashScene(name);
        }
        catch (Exception ex)
        {
            Diag.Log("actorsync: scene read failed: " + Diag.Describe(ex));
            return;
        }

        if (hash == _sceneHash && name == _sceneName) return;
        var had = _sceneName;
        _sceneName = name;
        _sceneHash = hash;
        ClearScene();
        _localIndex = _session is null ? (byte)0 : LocalIndexOf(_session);
        Diag.Log($"actorsync: scene '{had}' -> '{name}' (hash={hash}); actor state reset");
    }

    private static void ClearScene()
    {
        LocalById.Clear();
        LocalByKey.Clear();
        Owners.Clear();
        View.Clear();
        Sample.Clear();
        PendingDespawns.Clear();
        PendingOwnerships.Clear();
        LastRemoteTick.AsSpan().Clear();
        _tickSeq = 0;
        _nextSend = 0;
        _nextDiscover = 0;
        _nextDeathCheck = 0;
        _nextStatus = 0;
        _nextPrune = 0;
        _newActorLogs = 0;
        _newRemoteLogs = 0;
        _discoverRound = 0;
        _localIndex = 0;
    }

    private static void Discover(bool force)
    {
        if (string.IsNullOrEmpty(_sceneName)) return;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            DiscoverNpcs();
            // Interactables are numerous and mostly static; scan them every other round and only
            // stream the ones that actually moved away from where they were first seen.
            _discoverRound++;
            if (force || (_discoverRound & 1) == 0) DiscoverInteractables();
        }
        catch (Exception ex)
        {
            if (_discoverErrorLogged++ < 4)
                Diag.Log("actorsync: discovery failed: " + Diag.Describe(ex));
        }
        finally
        {
            watch.Stop();
            if (watch.ElapsedMilliseconds > 100)
                Diag.Log($"actorsync: discovery took {watch.ElapsedMilliseconds}ms actors={LocalById.Count}");
        }
    }

    private static void DiscoverNpcs()
    {
        NPCController[] npcs;
        try
        {
            npcs = UnityEngine.Object.FindObjectsOfType<NPCController>();
        }
        catch (Exception ex)
        {
            if (_discoverErrorLogged++ < 4)
                Diag.Log("actorsync: NPC scan failed: " + Diag.Describe(ex));
            return;
        }

        for (var i = 0; i < npcs.Length; i++)
        {
            var npc = npcs[i];
            if (npc == null) continue;
            try
            {
                Enemy? enemy = null;
                try { enemy = npc.TryCast<Enemy>(); } catch { /* not an enemy */ }
                if (enemy != null && enemy.onlyUsedInCutscene) continue;
                AddActor(npc, enemy, null, enemy != null ? Kind.Enemy : Kind.Npc);
            }
            catch (Exception ex)
            {
                RateLimitedActorError("npc scan", ex);
            }
        }
    }

    private static void DiscoverInteractables()
    {
        InteractiveObject[] objects;
        try
        {
            objects = UnityEngine.Object.FindObjectsOfType<InteractiveObject>();
        }
        catch (Exception ex)
        {
            if (_discoverErrorLogged++ < 4)
                Diag.Log("actorsync: interactable scan failed: " + Diag.Describe(ex));
            return;
        }

        for (var i = 0; i < objects.Length; i++)
        {
            var interactive = objects[i];
            if (interactive == null) continue;
            try
            {
                AddActor(interactive, null, interactive, Kind.Interactable);
            }
            catch (Exception ex)
            {
                RateLimitedActorError("interactable scan", ex);
            }
        }
    }

    private static void AddActor(Component root, Enemy? enemy, InteractiveObject? interactive, Kind kind)
    {
        int instanceId;
        try { instanceId = root.GetInstanceID(); }
        catch { return; }

        if (LocalById.TryGetValue(instanceId, out var existing))
        {
            // Refresh the cached views; the key never changes for the lifetime of the instance.
            try
            {
                if (existing.Root == null)
                {
                    existing.Root = root;
                    existing.Go = root.gameObject;
                    existing.Xform = root.transform;
                }

                if (existing.Kind != Kind.Interactable)
                {
                    existing.Sprite ??= SafeSprite(root);
                    existing.Target ??= SafeTarget(root);
                    existing.Cull ??= SafeCull(root, existing.Npc);
                }

                EnsureOwnership(existing);
            }
            catch { /* destroyed underneath us; the death scan will remove it */ }

            if (kind == Kind.Interactable && !existing.Dynamic)
            {
                try
                {
                    var delta = existing.Xform.position - existing.SpawnPosition;
                    if (delta.x * delta.x + delta.z * delta.z > 0.01f) existing.Dynamic = true;
                }
                catch { }
            }

            return;
        }

        string label;
        ulong key;
        try
        {
            key = ComputeKey(root, kind, enemy, out label);
        }
        catch (Exception ex)
        {
            RateLimitedActorError("key", ex);
            return;
        }

        if (key == 0) key = 1;

        var actor = new LocalActor
        {
            Key = key,
            InstanceId = instanceId,
            Label = label,
            Kind = kind,
            Root = root,
            Enemy = enemy,
            Npc = enemy is not null ? enemy : root.TryCast<NPCController>(),
            Interactive = interactive
        };

        try
        {
            actor.Go = root.gameObject;
            actor.Xform = root.transform;
            actor.SpawnPosition = actor.Xform.position;
            actor.LastSamplePosition = actor.SpawnPosition;
            actor.Dynamic = kind != Kind.Interactable;
            if (kind != Kind.Interactable)
            {
                actor.Sprite = SafeSprite(root);
                actor.Target = SafeTarget(root);
                actor.Cull = SafeCull(root, actor.Npc);
            }
        }
        catch (Exception ex)
        {
            RateLimitedActorError("actor setup", ex);
            return;
        }

        if (LocalByKey.TryGetValue(key, out var collision))
        {
            // A live instance with the same key wins; a destroyed/inactive one is a stale
            // placeholder (respawn or pool reuse) and is replaced. Two *active* instances with the
            // same key keep the first, so the peer never has two candidates.
            var oldAlive = false;
            try { oldAlive = collision.Root != null && collision.Go.activeInHierarchy; }
            catch { }

            if (oldAlive)
            {
                if (_newActorLogs < 20)
                {
                    _newActorLogs++;
                    Diag.Log($"actorsync: key collision key={key:X16} keep='{collision.Label}' drop='{actor.Label}'");
                }

                return;
            }

            LocalById.Remove(collision.InstanceId);
            LocalById[instanceId] = actor;
            LocalByKey[key] = actor;
            Diag.Log($"actorsync: key reused key={key:X16} label='{actor.Label}' (replaced stale instance)");
            EnsureOwnership(actor);
            return;
        }

        LocalById[instanceId] = actor;
        LocalByKey[key] = actor;
        EnsureOwnership(actor);

        if (_newActorLogs < 20)
        {
            _newActorLogs++;
            Diag.Log($"actorsync: actor key={key:X16} kind={kind} label='{label}' pos={Fmt(actor.SpawnPosition)}");
        }
    }

    private static void EnsureOwnership(LocalActor actor)
    {
        var session = _session;
        if (session is null) return;

        if (Owners.TryGetValue(actor.Key, out var own))
        {
            own.Label = actor.Label;

            // The current owner is the only machine allowed to bring an actor back. If the game
            // re-activated its copy (respawn / story), announce it with a new epoch; peers accept
            // that because the epoch is newer than the tombstone.
            if (own.Dead && own.IsMine && !own.DeadFromWire && !actor.DeathWasActive)
            {
                try
                {
                    if (actor.Go != null && actor.Go.activeInHierarchy)
                    {
                        own.Dead = false;
                        own.DeadFromWire = false;
                        own.Epoch = own.Epoch >= uint.MaxValue ? 2 : own.Epoch + 1;
                        actor.DeadSent = false;
                        actor.DeathApplied = false;
                        actor.DeathWasActive = false;
                        PendingOwnerships.Add(new PendingOwnership
                        {
                            Key = actor.Key, Owner = _localIndex, Epoch = own.Epoch, Alive = true
                        });
                        View.Remove(actor.Key);
                        Diag.Log($"actorsync: actor revived key={actor.Key:X16} label='{actor.Label}' epoch={own.Epoch}");
                    }
                }
                catch { }
            }

            return;
        }

        // Initial ownership is assigned by the lobby owner; guests adopt entries from the wire.
        if (!IsHost(session)) return;
        Owners[actor.Key] = new OwnerEntry
        {
            Owner = _localIndex,
            Epoch = 1,
            Label = actor.Label,
            IsMine = true
        };
    }

    private static ulong ComputeKey(Component root, Kind kind, Enemy? enemy, out string label)
    {
        string? unique = null;
        try
        {
            var uid = root.GetComponent<UniqueID>();
            if (uid is null && kind != Kind.Interactable) uid = root.GetComponentInChildren<UniqueID>();
            if (uid is not null && !string.IsNullOrEmpty(uid.guid)) unique = uid.guid;
        }
        catch { }

        if (unique is null && enemy is not null)
        {
            try
            {
                var uid = enemy.uniqueID;
                if (uid is not null && !string.IsNullOrEmpty(uid.guid)) unique = uid.guid;
            }
            catch { }

            if (unique is null)
            {
                try
                {
                    var guid = enemy.GetGUID();
                    if (!string.IsNullOrEmpty(guid)) unique = guid;
                }
                catch { }
            }

            if (unique is null)
            {
                try { if (!string.IsNullOrEmpty(enemy.enemyId)) unique = "enemy:" + enemy.enemyId; }
                catch { }
            }
        }

        string typeName;
        try { typeName = root.GetIl2CppType().Name; }
        catch { typeName = kind.ToString(); }

        string character = "";
        try
        {
            var npc = enemy is not null ? enemy : root.TryCast<NPCController>();
            if (npc is not null) character = npc.characterDefinitionId.characterId ?? "";
        }
        catch { }

        if (!string.IsNullOrEmpty(unique))
        {
            label = unique;
            return Fnv64("u:" + unique);
        }

        // No stable game id: fall back to scene + type/character + a coarse position bucket. The
        // key is cached for the instance's lifetime, so a moving actor keeps it after first sight.
        Vector3 pos;
        try { pos = root.transform.position; }
        catch { pos = Vector3.zero; }
        var bx = (int)MathF.Floor(pos.x / 2f);
        var by = (int)MathF.Floor(pos.y / 2f);
        var bz = (int)MathF.Floor(pos.z / 2f);
        var basis = (typeName ?? "") + "|" + character + "|" + bx + "," + by + "," + bz;
        label = string.IsNullOrEmpty(character) ? typeName : kind + ":" + character;
        return Fnv64("p:" + (_sceneName ?? "") + ":" + basis);
    }

    private static SpriteRenderer? SafeSprite(Component root)
    {
        try
        {
            var sprite = root.GetComponent<SpriteRenderer>();
            return sprite is not null ? sprite : root.GetComponentInChildren<SpriteRenderer>();
        }
        catch { return null; }
    }

    private static CombatTarget? SafeTarget(Component root)
    {
        try
        {
            var target = root.GetComponent<CombatTarget>();
            return target is not null ? target : root.GetComponentInChildren<CombatTarget>();
        }
        catch { return null; }
    }

    private static LogicClippableObject? SafeCull(Component root, NPCController? npc)
    {
        try
        {
            if (npc is not null && npc.logicClippableObject is not null) return npc.logicClippableObject;
            var cull = root.GetComponent<LogicClippableObject>();
            return cull is not null ? cull : root.GetComponentInParent<LogicClippableObject>();
        }
        catch { return null; }
    }

    private static bool IsClipped(LocalActor actor)
    {
        try
        {
            var cull = actor.Cull;
            return cull is not null && cull.IsClipped;
        }
        catch { return false; }
    }

    // ---------------------------------------------------------------- sending

    private static void SendSnapshot(Session session, Vector3 localPosition, double now)
    {
        if (_peerCount == 0) return;

        Sample.Clear();
        foreach (var actor in LocalById.Values)
        {
            try
            {
                if (actor.Root == null || actor.Go == null) continue;
                if (!actor.Dynamic) continue;
                if (!actor.Go.activeInHierarchy) continue;
                if (actor.Enemy is not null && actor.Enemy.onlyUsedInCutscene) continue;
                if (!Owners.TryGetValue(actor.Key, out var own)) continue;
                if (own.Dead || !own.IsMine || own.Epoch == 0) continue;
                if (own.Owner != _localIndex) continue;

                var pos = actor.Xform.position;
                var dist = NearestPlayerDistanceSq(pos, localPosition, session, now);
                if (dist > SampleRadiusSq) continue;

                BuildEntry(actor, own, pos, dist, now);
            }
            catch (Exception ex)
            {
                RateLimitedActorError("sample", ex);
            }
        }

        if (Sample.Count > MaxActors)
        {
            Sample.Sort(DistComparer);
            Sample.RemoveRange(MaxActors, Sample.Count - MaxActors);
        }

        if (Sample.Count == 0) return;

        _tickSeq++;
        var parts = (Sample.Count + MaxEntriesPerPart - 1) / MaxEntriesPerPart;
        if (parts < 1) parts = 1;
        var sender = _localIndex;

        for (var part = 0; part < parts; part++)
        {
            var first = part * MaxEntriesPerPart;
            var count = Math.Min(MaxEntriesPerPart, Sample.Count - first);
            var frame = new byte[3 + SnapshotHeader + count * EntrySize];
            frame[0] = (byte)'S';
            frame[1] = Session.ProtocolVersion;
            frame[2] = MsgSnapshot;

            var o = 3;
            WriteU32(frame, o, _tickSeq); o += 4;
            WriteU32(frame, o, _sceneHash); o += 4;
            frame[o++] = sender;
            frame[o++] = (byte)part;
            frame[o++] = (byte)parts;
            WriteU16(frame, o, (ushort)count); o += 2;

            for (var i = first; i < first + count; i++)
            {
                var e = Sample[i];
                WriteU64(frame, o, e.Key); o += 8;
                WriteI16(frame, o, Quantize(e.Position.x)); o += 2;
                WriteI16(frame, o, Quantize(e.Position.y)); o += 2;
                WriteI16(frame, o, Quantize(e.Position.z)); o += 2;
                frame[o++] = e.Facing;
                frame[o++] = e.Hp;
                frame[o++] = e.Flags;
                WriteU32(frame, o, e.AnimHash); o += 4;
                frame[o++] = e.AnimTime;
                WriteU32(frame, o, e.Epoch); o += 4;
                frame[o++] = e.Owner;

                View[e.Key] = new ViewSample
                {
                    Position = e.Position,
                    Epoch = e.Epoch,
                    Owner = e.Owner,
                    Dead = false,
                    At = now
                };
            }

            SendFrame(session, frame, reliable: false);
            _messagesSent++;
            _bytesSent += frame.Length * Math.Max(1, _peerCount);
            _entriesSent += count;
        }
    }

    private static void BuildEntry(LocalActor actor, OwnerEntry own, Vector3 pos, float distSq, double now)
    {
        byte facing = 0;
        try
        {
            if (actor.Sprite is not null)
            {
                facing = actor.Sprite.flipX ? (byte)128 : (byte)0;
            }
            else
            {
                var yaw = actor.Xform.eulerAngles.y;
                facing = (byte)Math.Clamp(Mathf.RoundToInt(yaw / 360f * 256f), 0, 255);
            }
        }
        catch { }

        byte hp = 255;
        try
        {
            var target = actor.Target;
            if (target is not null)
            {
                var max = target.GetMaxHP();
                if (max > 0)
                {
                    var current = target.GetCurrentHP();
                    hp = (byte)Math.Clamp((int)MathF.Round(current * 255f / max), 0, 255);
                }
            }
        }
        catch { }

        var animHash = actor.AnimHash;
        if (now >= actor.NextAnimSample)
        {
            actor.NextAnimSample = now + 0.5;
            animHash = 0;
            try
            {
                var npc = actor.Npc;
                if (npc is not null)
                {
                    var stateMachine = npc.stateMachine;
                    var state = stateMachine is null ? null : stateMachine.CurrentState;
                    if (state is not null)
                    {
                        animHash = Hash32(state.GetIl2CppType().Name);
                        if (animHash == 0) animHash = 1;
                    }
                }
            }
            catch { }

            actor.AnimHash = animHash;
        }

        byte flags = FlagAlive;
        if (animHash != 0) flags |= FlagHasAnim;

        var delta = pos - actor.LastSamplePosition;
        if (delta.x * delta.x + delta.y * delta.y + delta.z * delta.z > 0.0004f) flags |= FlagMoved;
        actor.LastSamplePosition = pos;

        Sample.Add(new SampleEntry
        {
            Key = actor.Key,
            Position = pos,
            Facing = facing,
            Hp = hp,
            Flags = flags,
            AnimHash = animHash,
            AnimTime = 0,
            Epoch = own.Epoch,
            Owner = own.Owner,
            DistSq = distSq
        });
    }

    private static void SendPending(Session session)
    {
        if (_peerCount == 0) return;

        for (var i = 0; i < PendingOwnerships.Count; i++)
        {
            var msg = PendingOwnerships[i];
            var frame = new byte[3 + 18];
            frame[0] = (byte)'S';
            frame[1] = Session.ProtocolVersion;
            frame[2] = MsgOwnership;
            var o = 3;
            WriteU32(frame, o, _sceneHash); o += 4;
            WriteU64(frame, o, msg.Key); o += 8;
            frame[o++] = msg.Owner;
            WriteU32(frame, o, msg.Epoch); o += 4;
            frame[o++] = msg.Alive ? FlagAlive : (byte)0;
            SendFrame(session, frame, reliable: true);
            _messagesSent++;
            _bytesSent += frame.Length * Math.Max(1, _peerCount);
        }

        PendingOwnerships.Clear();

        for (var i = 0; i < PendingDespawns.Count; i++)
        {
            var msg = PendingDespawns[i];
            var frame = new byte[3 + 18];
            frame[0] = (byte)'S';
            frame[1] = Session.ProtocolVersion;
            frame[2] = MsgDespawn;
            var o = 3;
            WriteU32(frame, o, _sceneHash); o += 4;
            WriteU64(frame, o, msg.Key); o += 8;
            WriteU32(frame, o, msg.Epoch); o += 4;
            frame[o++] = msg.Owner;
            frame[o++] = msg.Reason;
            SendFrame(session, frame, reliable: true);
            _messagesSent++;
            _bytesSent += frame.Length * Math.Max(1, _peerCount);
            _despawnsSent++;
        }

        PendingDespawns.Clear();
    }

    private static void SendFrame(Session session, byte[] frame, bool reliable)
    {
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (!peer.Connected) continue;
            try
            {
                session.Transport.Send(peer.Id, ChannelData, reliable, frame);
            }
            catch (Exception ex)
            {
                Diag.Log($"actorsync: send to {peer.Id} failed: {Diag.Describe(ex)}");
            }
        }
    }

    // ---------------------------------------------------------------- local death detection

    /// <summary>
    /// Lab-only: SOSO_DEBUG_ACTOR_KILL=&lt;16-hex key&gt; (or 1 for the nearest actor) deactivates one
    /// host-owned actor once a peer is connected. CheckLocalDeaths then sees it inactive for 2 s and
    /// sends the ordinary tombstone, so the despawn path under test is the shipping one.
    /// </summary>
    private static void TryDebugKill(Session session, double now)
    {
        if (_debugKillDone || string.IsNullOrEmpty(DebugKillTarget)) return;
        if (!IsHost(session)) return;
        if (_peerCount <= 0) return;
        if (now - _attachedAt < 5.0) return;

        LocalActor? pick = null;
        if (ulong.TryParse(DebugKillTarget, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var wanted))
        {
            foreach (var actor in LocalById.Values)
            {
                if (actor.Key == wanted) { pick = actor; break; }
            }
        }
        else
        {
            var best = float.MaxValue;
            foreach (var actor in LocalById.Values)
            {
                if (actor.Go == null || !actor.Go.activeInHierarchy) continue;
                var distance = (actor.LastSamplePosition - _lastLocalPosition).sqrMagnitude;
                if (distance < best) { best = distance; pick = actor; }
            }
        }

        if (pick is null || pick.Go == null) return;
        _debugKillDone = true;
        Diag.Log($"debug: actor kill key={pick.Key:X16} label='{pick.Label}' target='{DebugKillTarget}' pos={Fmt(pick.LastSamplePosition)}");
        try { pick.Go.SetActive(false); }
        catch (Exception ex) { Diag.Log("debug: actor kill failed: " + Diag.Describe(ex)); }
    }

    private static void CheckLocalDeaths(Session session, double now)
    {
        var encounterRunning = false;
        try
        {
            var combat = Manager<CombatManager>.Instance;
            if (combat is not null) encounterRunning = combat.IsAnEncounterRunning();
        }
        catch { }

        foreach (var actor in LocalById.Values)
        {
            try
            {
                if (actor.DeadSent) continue;
                if (!Owners.TryGetValue(actor.Key, out var own)) continue;
                if (!own.IsMine || own.Dead || own.Epoch == 0) continue;
                if (own.Owner != _localIndex) continue;

                var dead = false;
                byte reason = 0;
                var gone = actor.Root == null || actor.Go == null || !actor.Go.activeInHierarchy;

                if (!gone)
                {
                    actor.InactiveSince = -1;

                    var target = actor.Target;
                    if (target is not null && target.Dead)
                    {
                        dead = true;
                        reason = 1;
                    }

                    if (!dead && actor.Enemy is not null && now >= actor.NextPermaCheck)
                    {
                        actor.NextPermaCheck = now + 5.0;
                        try
                        {
                            if (actor.Enemy.IsPermaDeathEnemyDefeated()) dead = true;
                        }
                        catch (Exception ex)
                        {
                            if (_permaErrorLogged++ < 4)
                                Diag.Log("actorsync: perma-death read failed: " + Diag.Describe(ex));
                        }
                    }
                }
                else
                {
                    // Destruction/inactivation is also how this game culls off-camera actors and
                    // sets up encounters. Only tombstone when the actor is near a player, not
                    // clipped, no encounter is running, and the state has held for a moment.
                    if (encounterRunning || IsClipped(actor))
                    {
                        actor.InactiveSince = -1;
                        continue;
                    }

                    var distance = NearestPlayerDistanceSq(
                        actor.LastSamplePosition, _lastLocalPosition, session, now);
                    if (distance > 45f * 45f)
                    {
                        actor.InactiveSince = -1;
                        continue;
                    }

                    if (actor.InactiveSince < 0) actor.InactiveSince = now;
                    if (now - actor.InactiveSince < 2.0) continue;

                    dead = true;
                    reason = actor.Root == null ? (byte)0 : (byte)1;
                }

                if (!dead) continue;

                own.Epoch = own.Epoch >= uint.MaxValue ? 2 : own.Epoch + 1;
                own.Dead = true;
                own.DeadFromWire = false;
                actor.DeadSent = true;
                actor.DeathWasActive = !gone;
                View.Remove(actor.Key);

                if (_peerCount > 0)
                {
                    PendingDespawns.Add(new PendingDespawn
                    {
                        Key = actor.Key, Epoch = own.Epoch, Owner = _localIndex, Reason = reason
                    });
                }
                else if (PendingDespawns.Count < 256)
                {
                    // No peer yet: keep the tombstone so a peer that is already in the map still
                    // hears about it once the session is up.
                    PendingDespawns.Add(new PendingDespawn
                    {
                        Key = actor.Key, Epoch = own.Epoch, Owner = _localIndex, Reason = reason
                    });
                }

                Diag.Log($"actorsync: actor gone key={actor.Key:X16} label='{actor.Label}' reason={reason} epoch={own.Epoch}");
            }
            catch (Exception ex)
            {
                RateLimitedActorError("death scan", ex);
            }
        }
    }

    private static void ReclaimOrphanedOwners(Session session)
    {
        if (!IsHost(session)) return;

        Span<bool> connected = stackalloc bool[256];
        connected[0] = true;
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (peer.Connected) connected[peer.Index] = true;
        }

        foreach (var pair in Owners)
        {
            var own = pair.Value;
            if (own.Owner == _localIndex) continue;
            if (own.Owner < connected.Length && connected[own.Owner]) continue;

            var previous = own.Owner;
            own.Owner = _localIndex;
            own.IsMine = true;
            own.Epoch = own.Epoch >= uint.MaxValue ? 2 : own.Epoch + 1;
            PendingOwnerships.Add(new PendingOwnership
            {
                Key = pair.Key, Owner = _localIndex, Epoch = own.Epoch, Alive = !own.Dead
            });
            _handoffs++;
            Diag.Log($"actorsync: handoff key={pair.Key:X16} owner {previous}->{_localIndex} epoch={own.Epoch} label='{own.Label}' (owner left)");
        }
    }

    private static void EnforceRemoteDeaths()
    {
        // A peer must not simulate a dead actor back to life: keep the copy hidden. Only applies
        // to deaths that arrived from the wire (the owner's own copy is the authority).
        foreach (var actor in LocalById.Values)
        {
            try
            {
                if (actor.Root == null || actor.Go == null) continue;
                if (!Owners.TryGetValue(actor.Key, out var own)) continue;
                if (!own.Dead || !own.DeadFromWire || own.IsMine) continue;
                if (!actor.Go.activeInHierarchy) continue;
                actor.Go.SetActive(false);
                if (!actor.DeathApplied)
                {
                    actor.DeathApplied = true;
                    Diag.Log($"actorsync: remote actor hidden key={actor.Key:X16} label='{actor.Label}'");
                }
            }
            catch (Exception ex)
            {
                RateLimitedActorError("hide", ex);
            }
        }
    }

    // ---------------------------------------------------------------- receiving

    private static void HandleSnapshot(BinaryReader r)
    {
        if (string.IsNullOrEmpty(_sceneName)) RefreshScene();
        var tick = r.ReadUInt32();
        var scene = r.ReadUInt32();
        var sender = r.ReadByte();
        var part = r.ReadByte();
        var parts = r.ReadByte();
        var count = r.ReadUInt16();

        if (scene != LiveSceneHash())
        {
            _entriesDropped += count;
            return;
        }

        if (parts == 0 || part >= parts)
        {
            _entriesDropped += count;
            return;
        }

        var last = LastRemoteTick[sender];
        if (last != 0 && unchecked((int)(tick - last)) < 0)
        {
            _entriesDropped += count;
            return;
        }

        LastRemoteTick[sender] = tick;

        for (var i = 0; i < count; i++)
        {
            var key = r.ReadUInt64();
            var x = r.ReadInt16() / 20f;
            var y = r.ReadInt16() / 20f;
            var z = r.ReadInt16() / 20f;
            var facing = r.ReadByte();
            var hp = r.ReadByte();
            var flags = r.ReadByte();
            var animHash = r.ReadUInt32();
            var animTime = r.ReadByte();
            var epoch = r.ReadUInt32();
            var owner = r.ReadByte();

            ApplyEntry(key, new Vector3(x, y, z), facing, hp, flags, animHash, animTime, epoch, owner);
        }
    }

    private static void ApplyEntry(
        ulong key, Vector3 target, byte facing, byte hp, byte flags,
        uint animHash, byte animTime, uint epoch, byte owner)
    {
        var own = GetOrCreateOwner(key);

        if (own.Dead)
        {
            _entriesDropped++;
            return;
        }

        if (epoch == 0) epoch = 1;

        if (epoch > own.Epoch)
        {
            if (own.Owner != owner && own.Epoch != 0)
            {
                _handoffs++;
                Diag.Log($"actorsync: handoff key={key:X16} owner {own.Owner}->{owner} epoch {own.Epoch}->{epoch} label='{own.Label}'");
            }

            own.Owner = owner;
            own.Epoch = epoch;
            if (own.IsMine && owner != _localIndex) own.IsMine = false;
        }
        else if (epoch < own.Epoch || owner != own.Owner)
        {
            _entriesDropped++;
            return;
        }

        if ((flags & FlagAlive) == 0)
        {
            ApplyRemoteDeath(key, own, owner, epoch, reason: 2);
            return;
        }

        if (!LocalByKey.TryGetValue(key, out var actor))
        {
            // A late-spawned or first-seen actor: force one discovery so the next snapshot binds.
            var nowForDiscover = Session.Now();
            if (nowForDiscover >= _nextForceDiscover)
            {
                _nextForceDiscover = nowForDiscover + 0.25;
                Discover(force: true);
                LocalByKey.TryGetValue(key, out actor);
            }

            if (actor is null)
            {
                _missed++;
                _entriesDropped++;
                return;
            }
        }

        try
        {
            var applyNow = Session.Now();
            ApplyTransform(actor, target, facing, hp, applyNow);

            // Animation is observed, not replayed: driving the copy's state machine from here
            // would fight the game's own logic. A mismatch is counted for diagnostics.
            if (animHash != 0 && applyNow >= actor.NextAnimCheck)
            {
                actor.NextAnimCheck = applyNow + 2.0;
                var localHash = LocalAnimHash(actor);
                if (localHash != 0 && localHash != animHash) _animMismatch++;
            }

            Vector3 observed = target;
            try { if (actor.Root != null) observed = actor.Xform.position; }
            catch { }

            View[key] = new ViewSample
            {
                Position = observed,
                Epoch = epoch,
                Owner = owner,
                Dead = false,
                At = applyNow
            };
            _entriesApplied++;

            if (!actor.LoggedRemoteApply && _newRemoteLogs < 20)
            {
                _newRemoteLogs++;
                actor.LoggedRemoteApply = true;
                Diag.Log($"actorsync: remote actor key={key:X16} label='{actor.Label}' pos={Fmt(target)} epoch={epoch} owner={owner}");
            }
        }
        catch (Exception ex)
        {
            _entriesDropped++;
            RateLimitedActorError("apply", ex);
        }
    }

    private static void ApplyTransform(LocalActor actor, Vector3 target, byte facing, byte hp, double now)
    {
        if (actor.Root == null || actor.Xform == null) return;
        if (!float.IsFinite(target.x) || !float.IsFinite(target.y) || !float.IsFinite(target.z)) return;

        var position = actor.Xform.position;
        var dx = target.x - position.x;
        var dy = target.y - position.y;
        var dz = target.z - position.z;
        var planar = MathF.Sqrt(dx * dx + dz * dz);

        if (planar > 0.12f)
        {
            // Small drift is eased; a real divergence (the copy's own AI, a respawn, a teleport)
            // is clamped straight to the authority so the two machines cannot stay apart.
            var t = planar > 0.75f ? 1f : 0.5f;
            var y = MathF.Abs(dy) > 0.75f ? position.y + dy * t : position.y;
            actor.Xform.position = new Vector3(position.x + dx * t, y, position.z + dz * t);
        }

        if (actor.Sprite is not null)
        {
            var flip = facing >= 128;
            if (actor.Sprite.flipX != flip) actor.Sprite.flipX = flip;
        }
        else if (facing != 0)
        {
            var yaw = facing * (360f / 256f);
            if (MathF.Abs(Mathf.DeltaAngle(actor.Xform.eulerAngles.y, yaw)) > 20f)
                actor.Xform.rotation = Quaternion.Euler(0f, yaw, 0f);
        }

        var targetComponent = actor.Target;
        if (targetComponent is not null && hp < 255 && now >= actor.NextHpApply)
        {
            // HP is lossy on the wire (1/255); only correct when the difference is meaningful.
            var max = targetComponent.GetMaxHP();
            if (max > 0)
            {
                var wanted = (int)MathF.Round(hp / 255f * max);
                var current = targetComponent.GetCurrentHP();
                if (Math.Abs(wanted - current) > 1)
                {
                    actor.NextHpApply = now + 0.5;
                    targetComponent.SetCurrentHP(wanted);
                }
            }
        }
    }

    private static void HandleDespawn(BinaryReader r)
    {
        var scene = r.ReadUInt32();
        var key = r.ReadUInt64();
        var epoch = r.ReadUInt32();
        var owner = r.ReadByte();
        var reason = r.ReadByte();

        if (scene != LiveSceneHash()) return;
        if (epoch == 0) epoch = 1;

        var own = GetOrCreateOwner(key);
        if (epoch < own.Epoch)
        {
            _entriesDropped++;
            return;
        }

        if (own.Dead && epoch <= own.Epoch) return; // duplicate reliable copy

        ApplyRemoteDeath(key, own, owner, epoch, reason);
    }

    private static void ApplyRemoteDeath(ulong key, OwnerEntry own, byte owner, uint epoch, byte reason)
    {
        var previousOwner = own.Owner;
        own.Epoch = epoch;
        own.Owner = owner;
        own.Dead = true;
        own.DeadFromWire = true;
        own.IsMine = false; // a death from the wire supersedes local ownership
        View.Remove(key);

        if (previousOwner != owner)
        {
            _handoffs++;
            Diag.Log($"actorsync: handoff key={key:X16} owner {previousOwner}->{owner} epoch={epoch} label='{own.Label}' (dead)");
        }

        _despawnsApplied++;
        Diag.Log($"actorsync: remote actor dead key={key:X16} epoch={epoch} owner={owner} reason={reason} label='{own.Label}'");

        if (LocalByKey.TryGetValue(key, out var actor))
        {
            try
            {
                if (actor.Root != null && actor.Go != null && actor.Go.activeInHierarchy)
                {
                    actor.Go.SetActive(false);
                    actor.DeathApplied = true;
                }
            }
            catch (Exception ex)
            {
                RateLimitedActorError("despawn", ex);
            }
        }
    }

    private static void HandleOwnership(BinaryReader r)
    {
        var scene = r.ReadUInt32();
        var key = r.ReadUInt64();
        var owner = r.ReadByte();
        var epoch = r.ReadUInt32();
        var flags = r.ReadByte();

        if (scene != LiveSceneHash()) return;
        if (epoch == 0) epoch = 1;

        var own = GetOrCreateOwner(key);
        var alive = (flags & FlagAlive) != 0;

        if (epoch < own.Epoch) return;
        if (epoch == own.Epoch && owner != own.Owner)
        {
            // Same epoch, different claim: the first one wins. Never let a stale owner take over
            // by resending an ownership message.
            _entriesDropped++;
            return;
        }

        if (!alive)
        {
            if (own.Dead && epoch <= own.Epoch) return; // duplicate
            ApplyRemoteDeath(key, own, owner, epoch, reason: 3);
            return;
        }

        // Revival requires a strictly newer epoch than the tombstone. Replaying an older
        // ownership message after a despawn must not resurrect the actor.
        if (own.Dead && epoch <= own.Epoch)
        {
            _entriesDropped++;
            return;
        }

        if (!own.Dead && epoch == own.Epoch && owner == own.Owner) return; // duplicate

        var previousOwner = own.Owner;
        var previousDead = own.Dead;
        own.Epoch = epoch;
        own.Owner = owner;
        own.Dead = false;
        own.DeadFromWire = false;
        own.IsMine = owner == _localIndex && (owner != 0 || IsHost(_session));

        if (previousOwner != owner)
        {
            _handoffs++;
            Diag.Log($"actorsync: handoff key={key:X16} owner {previousOwner}->{owner} epoch={epoch} label='{own.Label}'");
        }

        if (previousDead && LocalByKey.TryGetValue(key, out var actor))
        {
            try
            {
                if (actor.Root != null && actor.Go != null && !actor.Go.activeInHierarchy)
                {
                    actor.Go.SetActive(true);
                    actor.DeathApplied = false;
                    actor.DeadSent = false;
                    Diag.Log($"actorsync: remote actor revived key={key:X16} label='{actor.Label}' epoch={epoch}");
                }
            }
            catch (Exception ex)
            {
                RateLimitedActorError("revive", ex);
            }
        }
    }

    private static OwnerEntry GetOrCreateOwner(ulong key)
    {
        if (Owners.TryGetValue(key, out var own)) return own;
        own = new OwnerEntry();
        Owners[key] = own;
        if (LocalByKey.TryGetValue(key, out var actor)) own.Label = actor.Label;
        return own;
    }

    // ---------------------------------------------------------------- helpers

    private static bool IsHost(Session? session) => session is not null && session.Transport.IsOwner;

    private static byte LocalIndexOf(Session session)
    {
        if (session.Transport.IsOwner) return 0;
        // A guest that forgot SOSO_PLAYER_INDEX must never look like the host: index 0 is reserved
        // for the lobby owner. Real 3-player runs set 1/2 explicitly.
        var index = session.LocalPlayerIndex;
        return index == 0 ? (byte)1 : index;
    }

    private static int CountConnectedPeers(Session session)
    {
        var count = 0;
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            if (peers[i].Connected) count++;
        }

        return count;
    }

    private static float NearestPlayerDistanceSq(Vector3 position, Vector3 local, Session session, double now)
    {
        var dx = position.x - local.x;
        var dy = position.y - local.y;
        var dz = position.z - local.z;
        var best = dx * dx + dy * dy + dz * dz;

        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (!peer.Connected) continue;
            if (peer.SceneHash != _sceneHash && peer.SceneHash != 0) continue;
            if (now - peer.LastPoseAt > 3.0) continue;

            dx = position.x - peer.Pose.x;
            dy = position.y - peer.Pose.y;
            dz = position.z - peer.Pose.z;
            var d = dx * dx + dy * dy + dz * dz;
            if (d < best) best = d;
        }

        return best;
    }

    private static uint LiveSceneHash()
    {
        try
        {
            var scene = SceneManager.GetActiveScene();
            return Session.HashScene(scene.name ?? "");
        }
        catch
        {
            return _sceneHash;
        }
    }

    private static uint LocalAnimHash(LocalActor actor)
    {
        try
        {
            var npc = actor.Npc;
            if (npc is null) return 0;
            var stateMachine = npc.stateMachine;
            var state = stateMachine is null ? null : stateMachine.CurrentState;
            return state is null ? 0 : Hash32(state.GetIl2CppType().Name);
        }
        catch
        {
            return 0;
        }
    }

    private static void PruneView(double now)
    {
        PruneKeys.Clear();
        foreach (var pair in View)
        {
            if (now - pair.Value.At > 5.0) PruneKeys.Add(pair.Key);
        }

        for (var i = 0; i < PruneKeys.Count; i++) View.Remove(PruneKeys[i]);
        PruneKeys.Clear();
    }

    private static string Fmt(Vector3 v) =>
        "(" + v.x.ToString("F2", Invariant) + "," + v.y.ToString("F2", Invariant) + "," +
        v.z.ToString("F2", Invariant) + ")";

    private static void RateLimitedActorError(string where, Exception ex)
    {
        // Never let one broken interop member spam the log at 10 Hz.
        var now = Session.Now();
        if (now < _nextErrorLog) return;
        _nextErrorLog = now + 2.0;
        Diag.Log($"actorsync: {where} failed: {Diag.Describe(ex)}");
    }

    private static short Quantize(float value)
    {
        var scaled = MathF.Round(value * 20f);
        if (scaled > short.MaxValue) return short.MaxValue;
        if (scaled < short.MinValue) return short.MinValue;
        return (short)scaled;
    }

    private static uint Hash32(string? value)
    {
        unchecked
        {
            uint hash = 2166136261;
            if (value is null) return 0;
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                hash ^= (byte)c;
                hash *= 16777619;
                hash ^= (byte)(c >> 8);
                hash *= 16777619;
            }

            return hash;
        }
    }

    private static ulong Fnv64(string value)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                hash ^= (byte)c;
                hash *= 1099511628211UL;
                hash ^= (byte)(c >> 8);
                hash *= 1099511628211UL;
            }

            return hash == 0 ? 1 : hash;
        }
    }

    private static void WriteU16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteI16(byte[] buffer, int offset, short value) =>
        WriteU16(buffer, offset, unchecked((ushort)value));

    private static void WriteU32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteU64(byte[] buffer, int offset, ulong value)
    {
        WriteU32(buffer, offset, unchecked((uint)value));
        WriteU32(buffer, offset + 4, unchecked((uint)(value >> 32)));
    }

    private sealed class DistanceComparer : IComparer<SampleEntry>
    {
        public int Compare(SampleEntry a, SampleEntry b) => a.DistSq.CompareTo(b.DistSq);
    }
}
