using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
#if !SOSO_TESTS
using HarmonyLib;
using Sabotage.SeaOfStars.Script.AdditiveLevelLoader;
using UnityEngine;
using UnityEngine.SceneManagement;
#endif

namespace SeaOfStarsOnline;

/// <summary>
/// Pure half of S5 map transitions: wire encoding, commit identity, the guest's commit ledger and
/// the host's ready tracker. No Unity, no BepInEx, no game types, so
/// <c>tools/LevelTravel.Tests</c> compiles this same file with <c>SOSO_TESTS</c> and exercises it.
///
/// Wire contract (docs/slice-s5-transitions.md §4), all on control channel 1, reliable:
///   52 commit   host -> peers  the decision: this level, this entrance, this spawn
///   53 ready    peer -> host   applied (or failed) plus the peer's resulting level and position
///   54 request  peer -> host   a player on this client walked into a door
///   55 reject   host -> peer   request refused, with a reason
///   56..58 are SaveTransfer's; this file must not claim them.
///
/// Level identity is LevelReference.levelDefinitionGuid plus LevelEntranceIdReference.guid, never a
/// Unity scene name: a level is several scenes and the active scene is "Empty" mid-load.
/// </summary>
internal static class LevelTravelWire
{
    public const byte MsgCommit = 52;
    public const byte MsgReady = 53;
    public const byte MsgRequest = 54;
    public const byte MsgReject = 55;

    /// <summary>Message types this file owns. 56..58 belong to SaveTransfer.</summary>
    public static bool Handles(byte type) => type >= MsgCommit && type <= MsgReject;

    public const byte KindFullLoad = 0;   // LevelManager.LoadLevel (unloads, loads "Empty", rebuilds)
    public const byte KindAdditive = 1;   // AdditiveLevelLoaderController.ChangeCurrentLevel
    public const byte KindInLevel = 2;    // InLevelTeleporter (deferred in S5; see the contract §10.5)

    public const byte FlagHasEntrance = 1;
    public const byte FlagHasSpawn = 2;
    public const byte FlagIsBoat = 4;
    public const byte FlagWarpParty = 8;
    /// <summary>
    /// The host's captured third argument of <c>ChangeCurrentLevel</c> was <c>false</c>. Absent
    /// means <c>true</c> (show the transition), which is the normal door case. The contract's
    /// §4.1 flag list stops at bit 3 but §6.2 requires the peer to copy the host's argument, and
    /// the wire has no other field for it; this bit is that field, inverted so the default is safe.
    /// </summary>
    public const byte FlagSwitchFalse = 16;

    public const int MaxStringBytes = 512;
    public const int MaxDetailBytes = 240;
    public const int MaxBodyBytes = 2048;

    public const double ReadyTimeoutSeconds = 30.0;
    public const double ApplyTimeoutSeconds = 30.0;
    public const double SpawnToleranceMeters = 1.5;

    public const byte StatusOk = 0;
    public const byte StatusLoadFailed = 1;
    public const byte StatusTimeout = 2;
    public const byte StatusWrongLevel = 3;
    public const byte StatusWrongSpawn = 4;

    public const byte RejectNotInScene = 0;
    public const byte RejectUnknownLevel = 1;
    public const byte RejectBusy = 2;
    public const byte RejectNotHost = 3;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    // ------------------------------------------------------------------ commit

    public struct TravelCommit
    {
        public uint Seq;
        public uint SceneHash;
        public byte Kind;
        public byte Flags;
        public string LevelGuid;
        public string EntranceGuid;
        public string SceneName;
        public int SavepointId;
        public float X;
        public float Y;
        public float Z;
        public int Orientation;

        public bool HasEntrance => (Flags & FlagHasEntrance) != 0;
        public bool HasSpawn => (Flags & FlagHasSpawn) != 0;
        public bool IsBoat => (Flags & FlagIsBoat) != 0;
        public bool WarpParty => (Flags & FlagWarpParty) != 0;
        public bool SwitchArg => (Flags & FlagSwitchFalse) == 0;
    }

    public static string KindName(byte kind) => kind switch
    {
        KindFullLoad => "load",
        KindAdditive => "switch",
        KindInLevel => "inlevel",
        _ => "?" + kind.ToString(Invariant)
    };

    public static void WriteString(BinaryWriter w, string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? "");
        if (bytes.Length > MaxStringBytes)
            throw new InvalidDataException($"string too long ({bytes.Length} > {MaxStringBytes})");
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    public static string ReadString(BinaryReader r)
    {
        var length = r.ReadUInt16();
        if (length > MaxStringBytes)
            throw new InvalidDataException($"string length {length} exceeds {MaxStringBytes}");
        var bytes = r.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    private static void CheckBody(BinaryReader r)
    {
        if (r.BaseStream.Length > MaxBodyBytes)
            throw new InvalidDataException($"body {r.BaseStream.Length} exceeds {MaxBodyBytes}");
    }

    /// <summary>Lowercase, trimmed. The game's guids are lowercase hex and a comparison between two
    /// machines must not depend on how a caller spelled them.</summary>
    public static string NormalizeGuid(string? value) => (value ?? "").Trim().ToLowerInvariant();

    /// <summary>True when two level/entrance ids name the same thing (the door-match rule).</summary>
    public static bool SameId(string? a, string? b) =>
        string.Equals(NormalizeGuid(a), NormalizeGuid(b), StringComparison.Ordinal);

    public static byte BuildFlags(bool hasEntrance, bool hasSpawn, bool isBoat, bool warpParty, bool switchArg)
    {
        byte flags = 0;
        if (hasEntrance) flags |= FlagHasEntrance;
        if (hasSpawn) flags |= FlagHasSpawn;
        if (isBoat) flags |= FlagIsBoat;
        if (warpParty) flags |= FlagWarpParty;
        if (!switchArg) flags |= FlagSwitchFalse;
        return flags;
    }

    /// <summary>
    /// Contract §4.1 rules. Returns null when the commit is well formed, otherwise the reason the
    /// receiver must log and drop it.
    /// </summary>
    public static string? Validate(in TravelCommit c)
    {
        var level = c.LevelGuid ?? "";
        var entrance = c.EntranceGuid ?? "";
        if (c.Kind > KindInLevel) return $"bad kind {c.Kind}";
        if (level.Length > MaxStringBytes || entrance.Length > MaxStringBytes)
            return "id too long";
        if (c.Kind != KindInLevel && level.Length == 0) return "empty level guid";
        if (c.Kind == KindAdditive && !c.HasEntrance) return "switch without entrance";
        if (c.Kind == KindInLevel && !c.HasSpawn) return "in-level without spawn";
        if (c.Kind == KindInLevel && level.Length != 0) return "in-level with a level guid";
        return null;
    }

    public static byte[] BuildCommitBody(in TravelCommit c)
    {
        if (Validate(c) is { } error) throw new InvalidDataException("bad commit: " + error);
        using var ms = new MemoryStream(160);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(c.Seq);
        w.Write(c.SceneHash);
        w.Write(c.Kind);
        w.Write(c.Flags);
        WriteString(w, NormalizeGuid(c.LevelGuid));
        WriteString(w, NormalizeGuid(c.EntranceGuid));
        WriteString(w, c.SceneName ?? "");
        w.Write(c.SavepointId);
        w.Write(c.X);
        w.Write(c.Y);
        w.Write(c.Z);
        w.Write(c.Orientation);
        return ms.ToArray();
    }

    public static TravelCommit ReadCommitBody(BinaryReader r)
    {
        CheckBody(r);
        var c = new TravelCommit
        {
            Seq = r.ReadUInt32(),
            SceneHash = r.ReadUInt32(),
            Kind = r.ReadByte(),
            Flags = r.ReadByte()
        };
        c.LevelGuid = NormalizeGuid(ReadString(r));
        c.EntranceGuid = NormalizeGuid(ReadString(r));
        c.SceneName = ReadString(r);
        c.SavepointId = r.ReadInt32();
        c.X = r.ReadSingle();
        c.Y = r.ReadSingle();
        c.Z = r.ReadSingle();
        c.Orientation = r.ReadInt32();
        return c;
    }

    // ------------------------------------------------------------------ ready

    public struct TravelReady
    {
        public uint Seq;
        public byte Status;
        public uint SceneHash;
        public string LevelGuid;
        public float X;
        public float Y;
        public float Z;
        public int Orientation;
        public string Detail;
    }

    public static byte[] BuildReadyBody(in TravelReady m)
    {
        using var ms = new MemoryStream(96);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(m.Seq);
        w.Write(m.Status);
        w.Write(m.SceneHash);
        WriteString(w, NormalizeGuid(m.LevelGuid));
        w.Write(m.X);
        w.Write(m.Y);
        w.Write(m.Z);
        w.Write(m.Orientation);
        WriteDetail(w, m.Detail);
        return ms.ToArray();
    }

    public static TravelReady ReadReadyBody(BinaryReader r)
    {
        CheckBody(r);
        var m = new TravelReady
        {
            Seq = r.ReadUInt32(),
            Status = r.ReadByte(),
            SceneHash = r.ReadUInt32()
        };
        m.LevelGuid = NormalizeGuid(ReadString(r));
        m.X = r.ReadSingle();
        m.Y = r.ReadSingle();
        m.Z = r.ReadSingle();
        m.Orientation = r.ReadInt32();
        m.Detail = ReadDetail(r);
        return m;
    }

    /// <summary>Free text for the log; truncated on write so a long message can never become a
    /// rejected frame.</summary>
    private static void WriteDetail(BinaryWriter w, string? detail)
    {
        var bytes = Encoding.UTF8.GetBytes(detail ?? "");
        if (bytes.Length > MaxDetailBytes) bytes = Truncate(bytes, MaxDetailBytes);
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static string ReadDetail(BinaryReader r)
    {
        var length = r.ReadUInt16();
        if (length > MaxDetailBytes) throw new InvalidDataException($"detail length {length} exceeds {MaxDetailBytes}");
        var bytes = r.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    private static byte[] Truncate(byte[] bytes, int limit)
    {
        var length = limit;
        // Do not split a UTF-8 sequence: back off continuation bytes.
        while (length > 0 && (bytes[length] & 0xC0) == 0x80) length--;
        var result = new byte[length];
        Buffer.BlockCopy(bytes, 0, result, 0, length);
        return result;
    }

    // ------------------------------------------------------------------ request

    public struct TravelRequest
    {
        public uint Seq;
        public byte Kind;
        public string LevelGuid;
        public string EntranceGuid;
        public uint SceneHash;
        public float X;
        public float Y;
        public float Z;
    }

    public static byte[] BuildRequestBody(in TravelRequest m)
    {
        using var ms = new MemoryStream(96);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(m.Seq);
        w.Write(m.Kind);
        WriteString(w, NormalizeGuid(m.LevelGuid));
        WriteString(w, NormalizeGuid(m.EntranceGuid));
        w.Write(m.SceneHash);
        w.Write(m.X);
        w.Write(m.Y);
        w.Write(m.Z);
        return ms.ToArray();
    }

    public static TravelRequest ReadRequestBody(BinaryReader r)
    {
        CheckBody(r);
        var m = new TravelRequest
        {
            Seq = r.ReadUInt32(),
            Kind = r.ReadByte()
        };
        m.LevelGuid = NormalizeGuid(ReadString(r));
        m.EntranceGuid = NormalizeGuid(ReadString(r));
        m.SceneHash = r.ReadUInt32();
        m.X = r.ReadSingle();
        m.Y = r.ReadSingle();
        m.Z = r.ReadSingle();
        return m;
    }

    // ------------------------------------------------------------------ reject

    public struct TravelReject
    {
        public uint Seq;
        public byte Reason;
        public string Text;
    }

    public static string RejectName(byte reason) => reason switch
    {
        RejectNotInScene => "not-in-scene",
        RejectUnknownLevel => "unknown-level",
        RejectBusy => "busy",
        RejectNotHost => "not-host",
        _ => "?" + reason.ToString(Invariant)
    };

    public static byte[] BuildRejectBody(in TravelReject m)
    {
        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(m.Seq);
        w.Write(m.Reason);
        WriteDetail(w, m.Text);
        return ms.ToArray();
    }

    public static TravelReject ReadRejectBody(BinaryReader r)
    {
        CheckBody(r);
        var m = new TravelReject
        {
            Seq = r.ReadUInt32(),
            Reason = r.ReadByte()
        };
        m.Text = ReadDetail(r);
        return m;
    }

    // ------------------------------------------------------------------ ordering

    /// <summary>
    /// Serial-number comparison that tolerates a clean uint wrap: true when <paramref name="seq"/>
    /// is strictly newer than <paramref name="applied"/>. Equal means already applied. Kept here
    /// (rather than borrowed from StoryWire) so this file is the only source the test project needs.
    /// </summary>
    public static bool IsNewer(uint seq, uint applied)
    {
        if (seq == applied) return false;
        unchecked
        {
            return seq - applied < 0x80000000u;
        }
    }

    public enum CommitDecision
    {
        Apply,
        Duplicate,
        Stale
    }

    /// <summary>
    /// The peer's idempotence rule (contract §3.3): apply only a commit newer than the last applied
    /// one; an equal seq is a duplicate that is a no-op but still answers Ready; an older seq is
    /// stale and is dropped.
    /// </summary>
    public sealed class CommitLedger
    {
        public uint Applied { get; private set; }

        public CommitDecision Accept(uint seq)
        {
            if (seq == Applied) return CommitDecision.Duplicate;
            if (Applied != 0 && !IsNewer(seq, Applied)) return CommitDecision.Stale;
            return CommitDecision.Apply;
        }

        public void MarkApplied(uint seq)
        {
            if (seq != Applied) Applied = seq;
        }

        public void Reset() => Applied = 0;
    }

    public struct PendingReady
    {
        public ulong Peer;
        public uint Seq;
        public double SentAt;
        public double Deadline;
        public double WaitedAt(double now) => now - SentAt;
    }

    /// <summary>
    /// The host's per-peer "waiting for Ready" set (contract §3.2): busy is per peer, so one slow
    /// guest cannot block the host's next door, and a 30 s deadline logs a timeout instead of
    /// hanging the state machine.
    /// </summary>
    public sealed class ReadyTracker
    {
        private readonly Dictionary<ulong, PendingReady> _pending = new();

        public int Count => _pending.Count;

        public bool IsAwaiting(ulong peer) => _pending.ContainsKey(peer);

        public void Await(ulong peer, uint seq, double now, double timeout = ReadyTimeoutSeconds)
        {
            _pending[peer] = new PendingReady
            {
                Peer = peer,
                Seq = seq,
                SentAt = now,
                Deadline = now + timeout
            };
        }

        public bool Ready(ulong peer, double now, out uint seq, out double dt)
        {
            seq = 0;
            dt = 0;
            if (!_pending.TryGetValue(peer, out var entry)) return false;
            _pending.Remove(peer);
            seq = entry.Seq;
            dt = now - entry.SentAt;
            return true;
        }

        public bool Forget(ulong peer) => _pending.Remove(peer);

        /// <summary>Removes and returns every entry past its deadline.</summary>
        public List<PendingReady> Expired(double now)
        {
            var expired = new List<PendingReady>();
            if (_pending.Count == 0) return expired;
            var gone = new List<ulong>();
            foreach (var pair in _pending)
            {
                if (now < pair.Value.Deadline) continue;
                expired.Add(pair.Value);
                gone.Add(pair.Key);
            }

            for (var i = 0; i < gone.Count; i++) _pending.Remove(gone[i]);
            return expired;
        }

        public void Reset() => _pending.Clear();
    }
}

#if !SOSO_TESTS
/// <summary>
/// S5: host-authoritative map transitions. The host decides the level and the entrance (a door, a
/// save-driven load, or a switch between two resident levels); every guest follows the commit and
/// never runs a second transition of its own. Doors in this build are press-to-use
/// (<c>Teleporter</c>), so a guest's press is both replicated input for the host's copy of its body
/// and, when that body is not near the door, a <c>MsgTravelRequest</c>.
///
/// Nothing is sent from inside a game callback: the Harmony hooks only capture and suppress, and
/// <see cref="Tick"/> emits after the host's own transition has actually completed.
/// </summary>
internal static class LevelTravel
{
    private const byte ChannelControl = 1;
    private const double StatusInterval = 5.0;
    private const double ErrorLogInterval = 2.0;
    private const double SuppressLogInterval = 1.0;
    private const double HostLandingTimeout = 60.0;
    private const double InitGraceSeconds = 5.0;
    private const double SettleSeconds = 2.0;
    private const double RequestMinInterval = 0.5;

    /// <summary>Corrective party placement is opt-in: the game's own initializer is expected to
    /// place the party at the entrance/spawn we pass, and moving a live body fights its state
    /// machine. The host enables it with <c>SOSO_TRAVEL_WARP=1</c>; a guest warps only when the
    /// commit carries <see cref="LevelTravelWire.FlagWarpParty"/>.</summary>
    private static readonly bool WarpEnabled = Environment.GetEnvironmentVariable("SOSO_TRAVEL_WARP") == "1";

    private static readonly LevelTravelWire.CommitLedger Ledger = new();
    private static readonly LevelTravelWire.ReadyTracker Ready = new();
    private static readonly Dictionary<ulong, int> PeerDiff = new();
    private static readonly Dictionary<string, double> SuppressLogAt = new();

    private static Session? _session;
    private static bool _isHost;
    private static string _sceneName = "";
    private static uint _sceneHash;

    // host
    private static LevelTravelWire.TravelCommit? _captured;
    private static LevelTravelWire.TravelCommit? _pending;
    private static double _pendingAt;
    private static bool _sawBusy;
    private static long _pendingInitSerial;
    private static uint _commitSeq;

    // guest
    private static bool _applyingTravel;
    private static bool _applyingRemote;
    private static double _applyingSince;
    private static LevelTravelWire.TravelCommit _applyingCommit;
    private static bool _applyLanded;
    private static double _applyLandedAt;
    private static long _applyingInitSerial;
    private static uint _requestSeq;
    private static LevelTravelWire.TravelRequest? _requestOut;
    private static double _nextRequestAt;

    // both
    private static long _initSerial;
    private static double _nextStatus;
    private static double _nextErrorLog;
    private static long _commitsSent;
    private static long _applies;
    private static long _suppressed;
    private static long _dropped;
    private static bool _hasPendingCommit;
    private static LevelTravelWire.TravelCommit _pendingCommit;
    private static long _requests;
    private static long _readyIn;
    private static long _rejectsIn;
    private static string? _titleGuid;

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Main-thread pump. Call from Tick.Run after StorySync.Tick.</summary>
    public static void Tick(Session? session, double now)
    {
        if (session is null || session.Disposed)
        {
            if (_session is not null) Reset();
            return;
        }

        try
        {
            if (!ReferenceEquals(session, _session)) Attach(session);
            RefreshScene();

            if (_isHost) HostTick(session, now);
            else GuestTick(session, now);

            if (now >= _nextStatus)
            {
                _nextStatus = now + StatusInterval;
                Diag.Log(StatusLine());
            }
        }
        catch (Exception ex)
        {
            RateLimitedError("tick", ex);
        }
    }

    private static void Attach(Session session)
    {
        ResetState();
        _session = session;
        _isHost = session.Transport.IsOwner;
        Diag.Log($"travel: attached role={(_isHost ? "host" : "peer")}");
    }

    /// <summary>Clears every per-session field. Call from Plugin.StopSession beside StorySync.Reset.</summary>
    public static void Reset()
    {
        var had = _session is not null;
        _session = null;
        ResetState();
        if (had) Diag.Log("travel: reset");
    }

    private static void ResetState()
    {
        Ledger.Reset();
        Ready.Reset();
        PeerDiff.Clear();
        SuppressLogAt.Clear();

        _isHost = false;
        _sceneName = "";
        _sceneHash = 0;

        _captured = null;
        _pending = null;
        _pendingAt = 0;
        _sawBusy = false;
        _pendingInitSerial = 0;
        _commitSeq = 0;

        _applyingTravel = false;
        _applyingRemote = false;
        _applyingSince = 0;
        _applyingCommit = default;
        _applyLanded = false;
        _applyLandedAt = 0;
        _applyingInitSerial = 0;
        _requestSeq = 0;
        _requestOut = null;
        _nextRequestAt = 0;

        _initSerial = 0;
        _nextStatus = 0;
        _nextErrorLog = 0;
        _commitsSent = 0;
        _applies = 0;
        _suppressed = 0;
        _dropped = 0;
    _hasPendingCommit = false;
    _pendingCommit = default;
        _requests = 0;
        _readyIn = 0;
        _rejectsIn = 0;
    }

    private static void RefreshScene()
    {
        string name;
        try
        {
            name = SceneManager.GetActiveScene().name ?? "";
        }
        catch (Exception ex)
        {
            RateLimitedError("scene read", ex);
            return;
        }

        var hash = Session.HashScene(name);
        if (hash == _sceneHash && name == _sceneName) return;

        var had = _sceneName;
        _sceneName = name;
        _sceneHash = hash;
        Diag.Log($"travel: scene '{had}' -> '{name}' (hash={hash})");
    }

    // ------------------------------------------------------------------ host

    private static void HostTick(Session session, double now)
    {
        var loading = SafeLoading();
        var switching = SafeSwitching();
        if (loading || switching) _sawBusy = true;

        if (_captured is not null && _pending is null)
        {
            _pending = _captured;
            _captured = null;
            _pendingAt = now;
            _pendingInitSerial = _initSerial;
            _sawBusy = loading || switching;
            var c = _pending.Value;
            Diag.Log($"travel: host transition kind={LevelTravelWire.KindName(c.Kind)} " +
                     $"level={c.LevelGuid} entrance={c.EntranceGuid} scene='{c.SceneName}'");
        }

        if (_pending is not null)
        {
            var landed = _initSerial != _pendingInitSerial || (_sawBusy && !loading && !switching);
            if (landed)
            {
                CompleteHost(session, now);
            }
            else if (now - _pendingAt > HostLandingTimeout)
            {
                Diag.Log($"travel: host load cancelled level={_pending.Value.LevelGuid} " +
                         $"waited={now - _pendingAt:F1}");
                _pending = null;
                _sawBusy = false;
            }
        }

        var expired = Ready.Expired(now);
        for (var i = 0; i < expired.Count; i++)
        {
            var e = expired[i];
            Diag.Log($"travel: ready timeout seq={e.Seq} peer={e.Peer} waited={e.WaitedAt(now):F1}");
        }

        // A peer that is gone can never answer; forget its entry without a timeout line.
        for (var i = 0; i < session.Peers.Count; i++)
        {
            var peer = session.Peers[i];
            if (!peer.Connected) Ready.Forget(peer.Id);
        }
    }

    /// <summary>
    /// The host commits what actually happened (contract §5.2): the level it landed on, the
    /// entrance/spawn it armed, and its own stranded position when no entrance was resolved.
    /// </summary>
    private static void CompleteHost(Session session, double now)
    {
        var c = _pending!.Value;
        _pending = null;
        _sawBusy = false;

        var actual = MeasuredLevelGuid(c.Kind);
        if (actual.Length > 0 && !LevelTravelWire.SameId(actual, c.LevelGuid))
        {
            Diag.Log($"travel: host landed level={actual} want={c.LevelGuid}");
            c.LevelGuid = actual;
        }

        if (!c.HasSpawn)
        {
            ReadLeader(out var x, out var y, out var z);
            c.X = x;
            c.Y = y;
            c.Z = z;
            c.Flags |= LevelTravelWire.FlagHasSpawn;
        }

        if (WarpEnabled && c.HasSpawn) c.Flags |= LevelTravelWire.FlagWarpParty;

        _commitSeq++;
        c.Seq = _commitSeq;
        c.SceneHash = _sceneHash;
        c.SceneName = _sceneName;

        // Log what the host's party actually did; the commit carries the armed spawn, which is the
        // entrance the guest must use.
        ReadLeader(out var px, out var py, out var pz);
        Diag.Log($"travel: landed level={c.LevelGuid} scene='{_sceneName}' " +
                 $"party=({px:F2},{py:F2},{pz:F2}) dir={c.Orientation}");

        var body = LevelTravelWire.BuildCommitBody(c);
        var peers = SendToPeers(session, Frame(LevelTravelWire.MsgCommit, body), onlyPeer: 0);
        _commitsSent++;
        for (var i = 0; i < session.Peers.Count; i++)
        {
            var peer = session.Peers[i];
            if (peer.Connected) Ready.Await(peer.Id, c.Seq, now);
        }

        Diag.Log($"travel: commit seq={c.Seq} kind={LevelTravelWire.KindName(c.Kind)} " +
                 $"level={c.LevelGuid} entrance={c.EntranceGuid} " +
                 $"spawn=({c.X:F2},{c.Y:F2},{c.Z:F2}) dir={c.Orientation} peers={peers} " +
                 $"suppressed={_suppressed}");
    }

    // ------------------------------------------------------------------ guest

    private static void GuestTick(Session session, double now)
    {
        FlushRequest(session, now);

        if (!_applyingTravel && _hasPendingCommit)
        {
            var pending = _pendingCommit;
            _hasPendingCommit = false;
            Diag.Log($"travel: applying deferred seq={pending.Seq}");
            ApplyCommit(pending, now);
        }

        if (!_applyingTravel) return;

        var loading = SafeLoading();
        var switching = SafeSwitching();
        if (loading || switching) _sawBusy = true;

        if (!_applyLanded)
        {
            // Three independent completion signals, because a load can be fast enough to start and
            // finish between two ticks: the game reports the level, the busy flag falls, or the
            // initializer ran.
            var arrived = LevelTravelWire.SameId(
                MeasuredLevelGuid(_applyingCommit.Kind), _applyingCommit.LevelGuid);
            if ((_sawBusy && !loading && !switching) || arrived || _initSerial != _applyingInitSerial)
            {
                _applyLanded = true;
                _applyLandedAt = now;
            }
            else if (now - _applyingSince > LevelTravelWire.ApplyTimeoutSeconds)
            {
                FinishApply(now, LevelTravelWire.StatusTimeout, "apply timeout");
            }

            return;
        }

        // The game positions the party in FinishLevelInitialization, so that is the moment the
        // spawn can be measured; the grace period covers a load path that never calls it. The
        // settle window lets LevelManager publish the new CurrentLevel before a mismatch is called
        // a failure: FinishLevelInitialization can run a frame before the manager catches up.
        var measuredNow = MeasuredLevelGuid(_applyingCommit.Kind);
        var matches = LevelTravelWire.SameId(measuredNow, _applyingCommit.LevelGuid);
        // The boot/transition level is not a landing: the settle window must not fire while the game
        // is between levels, or a valid load is reported as the wrong level.
        var stillEmpty = LevelTravelWire.SameId(measuredNow, "44a416e48c8d7d345b5e4507eb27e4de");
        var settled = matches || (!stillEmpty && now - _applyLandedAt > SettleSeconds);
        if (settled && (_initSerial != _applyingInitSerial || now - _applyLandedAt > InitGraceSeconds))
        {
            FinishApply(now, LevelTravelWire.StatusOk, "");
        }
    }

    private static void ArmRequest(byte kind, string levelGuid, string entranceGuid)
    {
        if (_session is null) return;
        if (_requestOut is { } armed && LevelTravelWire.SameId(armed.LevelGuid, levelGuid) &&
            LevelTravelWire.SameId(armed.EntranceGuid, entranceGuid))
            return;

        ReadLeader(out var x, out var y, out var z);
        _requestOut = new LevelTravelWire.TravelRequest
        {
            Kind = kind,
            LevelGuid = levelGuid,
            EntranceGuid = entranceGuid,
            SceneHash = _sceneHash,
            X = x,
            Y = y,
            Z = z
        };
    }

    private static void FlushRequest(Session session, double now)
    {
        if (_requestOut is null) return;
        if (now < _nextRequestAt) return;
        _nextRequestAt = now + RequestMinInterval;

        var host = HostPeerId(session);
        if (host == 0)
        {
            _requestOut = null;   // no host yet; a later door press re-arms
            return;
        }

        var m = _requestOut.Value;
        _requestOut = null;
        m.Seq = ++_requestSeq;
        var body = LevelTravelWire.BuildRequestBody(m);
        SendToPeers(session, Frame(LevelTravelWire.MsgRequest, body), host);
        _requests++;
        Diag.Log($"travel: request seq={m.Seq} kind={LevelTravelWire.KindName(m.Kind)} " +
                 $"level={m.LevelGuid} entrance={m.EntranceGuid} scene={m.SceneHash}");
    }

    private static void ApplyCommit(LevelTravelWire.TravelCommit c, double now)
    {
        // The host commits its title-level load when it transitions InitialScene -> TitleScreen.
        // If the guest applies that commit after it has applied the host's save, it clobbers the
        // save's own load and the guest bounces TitleScreen -> Empty -> TitleScreen (lab cause B).
        // While a save load is pending, acknowledge the stale title commit without loading it.
        if (!_isHost && SaveTransfer.SaveLoadPending &&
            c.Kind == LevelTravelWire.KindFullLoad &&
            IsTitleLevel(c.LevelGuid) &&
            !LevelTravelWire.SameId(c.LevelGuid, SaveTransfer.SaveLevelGuid))
        {
            _applyingCommit = c;
            _applyingSince = now;
            Diag.Log($"travel: skipped stale title load seq={c.Seq} level={c.LevelGuid} " +
                     $"while save load pending want='{SaveTransfer.SaveLevelGuid}' scene='{_sceneName}'");
            FinishApply(now, LevelTravelWire.StatusOk, "skipped while save load pending");
            return;
        }

        _applyingTravel = true;
        _applyingRemote = true;
        _applyingSince = now;
        _applyingCommit = c;
        _applyLanded = false;
        _applyLandedAt = 0;
        _sawBusy = false;
        _applyingInitSerial = _initSerial;

        Diag.Log($"travel: commit in seq={c.Seq} kind={LevelTravelWire.KindName(c.Kind)} " +
                 $"level={c.LevelGuid} entrance={c.EntranceGuid} " +
                 $"spawn=({c.X:F2},{c.Y:F2},{c.Z:F2}) dir={c.Orientation}");

        try
        {
            switch (c.Kind)
            {
                case LevelTravelWire.KindFullLoad:
                    ApplyFullLoad(c);
                    break;
                case LevelTravelWire.KindAdditive:
                    ApplyAdditive(c);
                    break;
                case LevelTravelWire.KindInLevel:
                    Diag.Log($"travel: deferred kind=inlevel seq={c.Seq} pos=({c.X:F2},{c.Y:F2},{c.Z:F2})");
                    FinishApply(now, LevelTravelWire.StatusLoadFailed, "kind 2 deferred");
                    break;
                default:
                    FinishApply(now, LevelTravelWire.StatusLoadFailed, "bad kind");
                    break;
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"travel: apply failed seq={c.Seq} error={Diag.Describe(ex)}");
            FinishApply(now, LevelTravelWire.StatusLoadFailed, "apply threw");
        }
    }

    /// <summary>
    /// The same struct the game builds for a Continue (TitleSequenceManager.PrepareLoadingSaveFile),
    /// except that the entrance is carried too: a door keeps its entrance, a save does not.
    /// </summary>
    private static void ApplyFullLoad(in LevelTravelWire.TravelCommit c)
    {
        var manager = Manager<LevelManager>.Instance;
        if (manager is null) throw new InvalidOperationException("LevelManager not ready");

        var loading = new LevelLoading
        {
            levelToLoad = new LevelReference(c.LevelGuid),
            showTransition = true,
            removeTransitionWhenDone = true,
            transitionType = Il2CppInterop.Runtime.Il2CppType.Of<LoadingScreen>()
            // transitionScreenParams stays null on purpose: the interop declares
            // LoadingScreenParams as a plain object (it is not typed as IViewParams), so there is no
            // expression of that type this project can write. LoadingScreen's own defaults apply
            // (contract §6.1 asks for LoadingScreenParams(2, 3) — [INFERENCE] the defaults match).
        };

        var parameters = new GameplayLevelInitializerParams();
        if (c.HasEntrance) parameters.levelEntrance = new LevelEntranceIdReference(c.EntranceGuid);
        parameters.spawnPositionSet = c.HasSpawn;
        parameters.spawnPosition = new Vector3(c.X, c.Y, c.Z);
        parameters.playerOrientation = c.Orientation;
        if (c.SavepointId != 0) parameters.SavepointId = (ESavepointId)c.SavepointId;
        parameters.isBoat = c.IsBoat;
        loading.initializerParams = parameters;

        manager.LoadLevel(loading);
    }

    private static void ApplyAdditive(in LevelTravelWire.TravelCommit c)
    {
        var manager = Manager<LevelManager>.Instance;
        var controller = manager?.additiveLevelLoaderController;
        if (controller is null) throw new InvalidOperationException("AdditiveLevelLoaderController not ready");
        controller.ChangeCurrentLevel(
            new LevelReference(c.LevelGuid),
            new LevelEntranceIdReference(c.EntranceGuid),
            c.SwitchArg);
    }

    private static void FinishApply(double now, byte status, string detail)
    {
        var c = _applyingCommit;
        var measured = MeasuredLevelGuid(c.Kind);
        if (measured.Length == 0) measured = c.LevelGuid;

        if (status == LevelTravelWire.StatusOk && !LevelTravelWire.SameId(measured, c.LevelGuid) &&
            c.Kind != LevelTravelWire.KindInLevel)
            status = LevelTravelWire.StatusWrongLevel;

        ReadLeader(out var px, out var py, out var pz);
        if (c.SavepointId != 0)
        {
            try
            {
                Manager<LevelManager>.Instance?.UpdateCheckpointData(
                    (ESavepointId)c.SavepointId, new Vector3(c.X, c.Y, c.Z), c.Orientation);
            }
            catch (Exception ex)
            {
                Diag.Log("travel: checkpoint update failed: " + Diag.Describe(ex));
            }
        }

        if (c.HasSpawn && status == LevelTravelWire.StatusOk && !c.HasEntrance)
        {
            var d = Distance(px, py, pz, c.X, c.Y, c.Z);
            if (d > LevelTravelWire.SpawnToleranceMeters)
            {
                Diag.Log($"travel: spawn mismatch seq={c.Seq} d={d:F2}");
                if (c.WarpParty && WarpEnabled && TryWarp(new Vector3(c.X, c.Y, c.Z)))
                {
                    Diag.Log($"travel: warp seq={c.Seq} from=({px:F2},{py:F2},{pz:F2}) " +
                             $"to=({c.X:F2},{c.Y:F2},{c.Z:F2}) d={d:F2}");
                    ReadLeader(out px, out py, out pz);
                    d = Distance(px, py, pz, c.X, c.Y, c.Z);
                }

                if (d > LevelTravelWire.SpawnToleranceMeters) status = LevelTravelWire.StatusWrongSpawn;
            }
        }

        Ledger.MarkApplied(c.Seq);
        _applies++;
        Diag.Log($"travel: apply seq={c.Seq} kind={LevelTravelWire.KindName(c.Kind)} " +
                 $"level={measured} scene='{_sceneName}' party=({px:F2},{py:F2},{pz:F2}) " +
                 $"dt={now - _applyingSince:F2} status={status} suppressed={_suppressed}");
        Diag.Log($"travel: settle seq={c.Seq} host-level={c.LevelGuid} host-entrance={c.EntranceGuid} " +
                 $"peer-level={measured} sameLevel={LevelTravelWire.SameId(measured, c.LevelGuid)} " +
                 $"spawn=({c.X:F2},{c.Y:F2},{c.Z:F2}) party=({px:F2},{py:F2},{pz:F2}) status={status}");

        // A landed line is the QA claim "this client is now in that level", so it is only printed
        // when the measured level really is the committed one.
        if (LevelTravelWire.SameId(measured, c.LevelGuid) || c.Kind == LevelTravelWire.KindInLevel)
        {
            Diag.Log($"travel: landed level={measured} scene='{_sceneName}' " +
                     $"party=({px:F2},{py:F2},{pz:F2}) dir={c.Orientation}");
        }
        else
        {
            Diag.Log($"travel: landed wrong level={measured} want={c.LevelGuid} scene='{_sceneName}'");
        }

        SendReady(c.Seq, status, measured, px, py, pz, c.Orientation, detail);

        _applyingTravel = false;
        _applyingRemote = false;
        _applyLanded = false;
    }

    private static void SendReady(uint seq, byte status, string level, float x, float y, float z,
        int orientation, string detail)
    {
        var session = _session;
        if (session is null) return;
        var host = HostPeerId(session);
        if (host == 0) return;

        var m = new LevelTravelWire.TravelReady
        {
            Seq = seq,
            Status = status,
            SceneHash = _sceneHash,
            LevelGuid = level,
            X = x,
            Y = y,
            Z = z,
            Orientation = orientation,
            Detail = detail ?? ""
        };
        SendToPeers(session, Frame(LevelTravelWire.MsgReady, LevelTravelWire.BuildReadyBody(m)), host);
    }

    private static bool TryWarp(Vector3 target)
    {
        try
        {
            var leader = Manager<PlayerPartyManager>.Instance?.Leader;
            if (leader is null) return false;
            leader.Transform.position = target;
            try { leader.Ground(false); } catch (Exception ex) { Diag.Log("travel: ground failed: " + Diag.Describe(ex)); }
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("warp", ex);
            return false;
        }
    }

    // ------------------------------------------------------------------ receive

    /// <summary>Message types this module owns. Kept public for Session.OnEnvelope dispatch.</summary>
    public static bool Handles(byte type) => LevelTravelWire.Handles(type);

    public static bool TryHandle(byte type, BinaryReader r, ulong fromPeer)
    {
        if (!Handles(type)) return false;

        // Nothing is meaningful before the first tick has attached this module to the session.
        if (_session is null)
        {
            _dropped++;
            Diag.Log($"travel: dropped reason=not-attached type={type} peer={fromPeer}");
            return true;
        }

        // Commits and rejects are host effects; a peer that is not index 0 cannot send them.
        var hostOnly = type == LevelTravelWire.MsgCommit || type == LevelTravelWire.MsgReject;
        if (hostOnly && !_isHost && fromPeer != 0 && !IsHostPeer(fromPeer))
        {
            _dropped++;
            Diag.Log($"travel: dropped reason=nonhost type={type} peer={fromPeer}");
            return true;
        }

        try
        {
            switch (type)
            {
                case LevelTravelWire.MsgCommit: HandleCommit(r, fromPeer); break;
                case LevelTravelWire.MsgReady: HandleReady(r, fromPeer); break;
                case LevelTravelWire.MsgRequest: HandleRequest(r, fromPeer); break;
                case LevelTravelWire.MsgReject: HandleReject(r, fromPeer); break;
            }
        }
        catch (EndOfStreamException)
        {
            _dropped++;
            Diag.Log($"travel: truncated type={type} peer={fromPeer}");
        }
        catch (InvalidDataException ex)
        {
            _dropped++;
            Diag.Log($"travel: bad message type={type} peer={fromPeer}: {ex.Message}");
        }
        catch (Exception ex)
        {
            Diag.Log($"travel: handler type={type} peer={fromPeer} failed: {Diag.Describe(ex)}");
        }

        return true;
    }

    private static void HandleCommit(BinaryReader r, ulong fromPeer)
    {
        var c = LevelTravelWire.ReadCommitBody(r);
        if (_isHost)
        {
            _dropped++;
            Diag.Log($"travel: dropped reason=nonhost type={LevelTravelWire.MsgCommit} peer={fromPeer}");
            return;
        }

        if (LevelTravelWire.Validate(c) is { } error)
        {
            _dropped++;
            Diag.Log($"travel: dropped reason=invalid seq={c.Seq}: {error}");
            return;
        }

        switch (Ledger.Accept(c.Seq))
        {
            case LevelTravelWire.CommitDecision.Duplicate:
                // A duplicate is a no-op but still answers Ready, so the host can converge a lost
                // reply without a retransmit of the commit itself.
                Diag.Log($"travel: duplicate commit seq={c.Seq}");
                if (!_applyingTravel)
                {
                    var level = MeasuredLevelGuid(c.Kind);
                    ReadLeader(out var x, out var y, out var z);
                    SendReady(c.Seq, LevelTravelWire.StatusOk, level, x, y, z, c.Orientation, "duplicate");
                }

                return;

            case LevelTravelWire.CommitDecision.Stale:
                _dropped++;
                Diag.Log($"travel: dropped reason=stale seq={c.Seq} applied={Ledger.Applied}");
                return;
        }

        if (_applyingTravel)
        {
            if (c.Seq == _applyingCommit.Seq)
            {
                Diag.Log($"travel: duplicate in-flight seq={c.Seq}");
                return;
            }

            if (_hasPendingCommit && _pendingCommit.Seq == c.Seq)
            {
                Diag.Log($"travel: duplicate deferred seq={c.Seq}");
                return;
            }

            // Do not drop a commit that arrives while one is being applied: the newest wins and is
            // applied when the current one lands, then answered with a single final status.
            if (_hasPendingCommit) Diag.Log($"travel: superseded deferred seq={_pendingCommit.Seq} by {c.Seq}");
            _pendingCommit = c;
            _hasPendingCommit = true;
            Diag.Log($"travel: deferred seq={c.Seq} current={_applyingCommit.Seq}");
            return;
        }

        ApplyCommit(c, Session.Now());
    }

    private static void HandleReady(BinaryReader r, ulong fromPeer)
    {
        var m = LevelTravelWire.ReadReadyBody(r);
        if (!_isHost)
        {
            _dropped++;
            Diag.Log($"travel: dropped reason=nonhost type={LevelTravelWire.MsgReady} peer={fromPeer}");
            return;
        }

        var matched = Ready.Ready(fromPeer, Session.Now(), out var seq, out var dt);
        if (!matched)
        {
            seq = m.Seq;
            dt = 0;
        }

        _readyIn++;
        PeerDiff[fromPeer] = m.Status == LevelTravelWire.StatusOk ? 0 : 1;
        Diag.Log($"travel: ready seq={seq} peer={fromPeer} status={m.Status} level={m.LevelGuid} " +
                 $"scene={m.SceneHash} party=({m.X:F2},{m.Y:F2},{m.Z:F2}) dir={m.Orientation} " +
                 $"dt={dt:F2}" + (m.Detail.Length > 0 ? $" detail='{m.Detail}'" : ""));
    }

    private static void HandleRequest(BinaryReader r, ulong fromPeer)
    {
        var m = LevelTravelWire.ReadRequestBody(r);
        if (!_isHost)
        {
            // A guest cannot act on a request; it can only have been misrouted.
            _dropped++;
            Diag.Log($"travel: dropped reason=nonhost type={LevelTravelWire.MsgRequest} peer={fromPeer}");
            return;
        }

        if (fromPeer == 0) return;

        if (m.SceneHash != _sceneHash)
        {
            SendReject(fromPeer, m.Seq, LevelTravelWire.RejectNotInScene,
                $"peer scene {m.SceneHash} != host {_sceneHash}");
            return;
        }

        if (_pending is not null || _captured is not null || SafeLoading() || SafeSwitching())
        {
            if (_pending is { } pending && LevelTravelWire.SameId(pending.LevelGuid, m.LevelGuid) &&
                LevelTravelWire.SameId(pending.EntranceGuid, m.EntranceGuid))
            {
                Diag.Log($"travel: request already running seq={m.Seq} level={m.LevelGuid} peer={fromPeer}");
                return;
            }

            SendReject(fromPeer, m.Seq, LevelTravelWire.RejectBusy, "host is transitioning");
            return;
        }

        var zone = FindZone(m.LevelGuid, m.EntranceGuid);
        if (zone is null)
        {
            SendReject(fromPeer, m.Seq, LevelTravelWire.RejectUnknownLevel,
                $"no local door for level={m.LevelGuid} entrance={m.EntranceGuid}");
            return;
        }

        // The host never forwards a request without acting on it: it runs the same door locally, so
        // its own world really changes and the normal capture produces the commit.
        Diag.Log($"travel: request run seq={m.Seq} level={m.LevelGuid} entrance={m.EntranceGuid} peer={fromPeer}");
        zone.Teleport();
    }

    private static void HandleReject(BinaryReader r, ulong fromPeer)
    {
        var m = LevelTravelWire.ReadRejectBody(r);
        _rejectsIn++;
        Diag.Log($"travel: reject seq={m.Seq} reason={LevelTravelWire.RejectName(m.Reason)} " +
                 $"text='{m.Text}' peer={fromPeer}");
    }

    private static void SendReject(ulong peer, uint seq, byte reason, string text)
    {
        var session = _session;
        if (session is null) return;
        var m = new LevelTravelWire.TravelReject { Seq = seq, Reason = reason, Text = text };
        SendToPeers(session, Frame(LevelTravelWire.MsgReject, LevelTravelWire.BuildRejectBody(m)), peer);
        Diag.Log($"travel: reject out seq={seq} reason={LevelTravelWire.RejectName(reason)} " +
                 $"text='{text}' peer={peer}");
    }

    // ------------------------------------------------------------------ suppression (guest)

    /// <summary>Prefix on LevelLoadingZone.Teleport: false cancels the door on a guest.</summary>
    public static bool ShouldSuppressDoor(LevelLoadingZone? zone)
    {
        try
        {
            if (zone is null || !CanSuppress()) return false;

            var level = SafeGuid(() => zone.level.levelDefinitionGuid);
            var entrance = SafeGuid(() => zone.levelEntrance.guid);
            var kind = SafeIsLevelLoaded(zone) ? LevelTravelWire.KindAdditive : LevelTravelWire.KindFullLoad;
            _suppressed++;
            RateLimitedLog("door:" + level + ":" + entrance, SuppressLogInterval,
                $"travel: suppressed door level={level} entrance={entrance} " +
                $"kind={LevelTravelWire.KindName(kind)} request=queued suppressed=true");
            ArmRequest(kind, level, entrance);
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("suppress door", ex);
            return false;
        }
    }

    /// <summary>Prefix on AdditiveLevelLoaderController.ChangeCurrentLevel.</summary>
    public static bool ShouldSuppressSwitch(LevelReference level, LevelEntranceIdReference entrance)
    {
        try
        {
            if (!CanSuppress()) return false;
            var levelGuid = SafeGuid(() => level.levelDefinitionGuid);
            var entranceGuid = SafeGuid(() => entrance.guid);
            _suppressed++;
            RateLimitedLog("switch:" + levelGuid + ":" + entranceGuid, SuppressLogInterval,
                $"travel: suppressed switch level={levelGuid} entrance={entranceGuid} request=queued suppressed=true");
            ArmRequest(LevelTravelWire.KindAdditive, levelGuid, entranceGuid);
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("suppress switch", ex);
            return false;
        }
    }

    /// <summary>The level scene this layer last landed/tracked. The game loads levels additively,
    /// so SceneManager.GetActiveScene() is not the gameplay scene.</summary>
    public static string CurrentSceneName => _sceneName;

    /// <summary>Current level guid as this layer measures it, for SaveTransfer's post-apply
    /// watchdog (the applied save must end on its own level).</summary>
    public static string CurrentLevelGuid()
    {
        try { return MeasuredLevelGuid(LevelTravelWire.KindFullLoad); }
        catch { return ""; }
    }

    /// <summary>Prefix on LevelManager.LoadLevel. Title-screen loads stay allowed so a guest can
    /// always leave the session (game over, pause menu, disconnect).</summary>
    public static bool ShouldSuppressLoad(LevelLoading loading)
    {
        try
        {
            if (!CanSuppress()) return false;
            var levelGuid = SafeGuid(() => loading.levelToLoad.levelDefinitionGuid);
            if (IsTitleLevel(levelGuid)) return false;

            _suppressed++;
            RateLimitedLog("load:" + levelGuid, SuppressLogInterval,
                $"travel: suppressed load level={levelGuid} origin=gameplay request=queued suppressed=true");
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("suppress load", ex);
            return false;
        }
    }

    /// <summary>Prefix on InLevelTeleporter.Teleport. In-level teleports are deferred (contract
    /// §10.5), so a guest does not run its own; the host already moved its copy of that body.</summary>
    public static bool ShouldSuppressInLevel(InLevelTeleporter? teleporter)
    {
        try
        {
            if (teleporter is null || !CanSuppress()) return false;
            var pos = teleporter.GetTeleportPosition();
            _suppressed++;
            RateLimitedLog("inlevel:" + pos.x.ToString("F1", CultureInfo.InvariantCulture) + ":" +
                           pos.z.ToString("F1", CultureInfo.InvariantCulture), SuppressLogInterval,
                $"travel: suppressed teleport pos=({pos.x:F2},{pos.y:F2},{pos.z:F2}) request=queued suppressed=true");
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("suppress teleport", ex);
            return false;
        }
    }

    private static bool CanSuppress()
    {
        if (_isHost || _applyingTravel) return false;
        var session = _session;
        if (session is null || !session.Connected) return false;

        // Never suppress the transition that puts this client into a map in the first place, and
        // never suppress while the two machines are not looking at the same map: in both cases a
        // local transition cannot be an echo of the host's, and cancelling it would strand the
        // guest (a lab guest joins at the title screen and then presses Continue itself).
        if (!SameSceneAsHost()) return false;
        return InGameplayLevel();
    }

    private static bool InGameplayLevel()
    {
        var title = TitleGuid();
        // Without the title guid a load cannot be classified; fail open rather than trap the guest.
        if (title.Length == 0) return false;
        var guid = MeasuredLevelGuid(LevelTravelWire.KindFullLoad);
        return guid.Length > 0 && !LevelTravelWire.SameId(guid, title);
    }

    private static bool SameSceneAsHost()
    {
        var session = _session;
        if (session is null) return false;
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (!peer.Connected || peer.Index != 0) continue;
            return peer.SceneHash != 0 && peer.SceneHash == _sceneHash;
        }

        return false;
    }

    private static bool IsTitleLevel(string levelGuid)
    {
        var title = TitleGuid();
        return title.Length > 0 && LevelTravelWire.SameId(levelGuid, title);
    }

    /// <summary>The title level's guid, cached once per process. Empty means "could not read it",
    /// which every caller treats as "do not suppress".</summary>
    private static string TitleGuid()
    {
        if (_titleGuid is not null) return _titleGuid;
        try
        {
            _titleGuid = LevelTravelWire.NormalizeGuid(LevelReference.TitleScreen.levelDefinitionGuid);
        }
        catch (Exception ex)
        {
            _titleGuid = "";
            Diag.Log("travel: title level unreadable: " + Diag.Describe(ex));
        }

        return _titleGuid;
    }

    // ------------------------------------------------------------------ capture (host)

    /// <summary>Host capture from a door. Called from a prefix: nothing is sent here.</summary>
    public static void CaptureDoor(LevelLoadingZone? zone)
    {
        try
        {
            if (zone is null || !_isHost || _applyingRemote || _session is null) return;
            if (_captured is not null || _pending is not null) return;

            var level = SafeGuid(() => zone.level.levelDefinitionGuid);
            var entrance = SafeGuid(() => zone.levelEntrance.guid);
            if (level.Length == 0) return;

            var kind = SafeIsLevelLoaded(zone) ? LevelTravelWire.KindAdditive : LevelTravelWire.KindFullLoad;
            // A switch needs the entrance to place the party; without one it can only be a load.
            if (kind == LevelTravelWire.KindAdditive && entrance.Length == 0)
                kind = LevelTravelWire.KindFullLoad;

            var c = new LevelTravelWire.TravelCommit
            {
                Kind = kind,
                LevelGuid = level,
                EntranceGuid = entrance,
                SceneName = _sceneName,
                Flags = LevelTravelWire.BuildFlags(entrance.Length > 0, false, false, false, true)
            };

            // The entrance transform is the spawn when the door carries one; otherwise the party's
            // position at the moment of the door is the only spawn there is.
            float x = 0, y = 0, z = 0;
            var orientation = 0;
            if (entrance.Length > 0 &&
                TryEntranceSpawn(zone.levelEntrance, out x, out y, out z, out orientation))
            {
                c.X = x;
                c.Y = y;
                c.Z = z;
                c.Orientation = orientation;
            }
            else
            {
                ReadLeader(out x, out y, out z);
                c.X = x;
                c.Y = y;
                c.Z = z;
            }

            // A door places the party at the entrance's own landing, so the host must not ship the
            // zone position as a spawn: the peer would compare a wrong point (173 m off on the world map).
            if (!c.HasEntrance) c.Flags |= LevelTravelWire.FlagHasSpawn;

            _captured = c;
        }
        catch (Exception ex)
        {
            RateLimitedError("capture door", ex);
        }
    }

    /// <summary>Host capture from an additive switch the mod did not arm itself. The spawn is not
    /// known yet: it is measured after the host lands (§5.2 commits what happened).</summary>
    public static void CaptureSwitch(LevelReference level, LevelEntranceIdReference entrance, bool arg)
    {
        try
        {
            if (!_isHost || _applyingRemote || _session is null) return;
            if (_captured is not null || _pending is not null) return;

            var levelGuid = SafeGuid(() => level.levelDefinitionGuid);
            var entranceGuid = SafeGuid(() => entrance.guid);
            if (levelGuid.Length == 0) return;

            _captured = new LevelTravelWire.TravelCommit
            {
                Kind = LevelTravelWire.KindAdditive,
                LevelGuid = levelGuid,
                EntranceGuid = entranceGuid,
                SceneName = _sceneName,
                Flags = LevelTravelWire.BuildFlags(entranceGuid.Length > 0, false, false, false, arg)
            };
        }
        catch (Exception ex)
        {
            RateLimitedError("capture switch", ex);
        }
    }

    /// <summary>Host capture from a full level load (save-driven, cutscene, or a door that armed
    /// nothing). The door capture wins when both fire for one transition.</summary>
    public static void CaptureLoad(LevelLoading loading)
    {
        try
        {
            if (!_isHost || _applyingRemote || _session is null) return;
            if (_captured is not null || _pending is not null) return;

            var levelGuid = SafeGuid(() => loading.levelToLoad.levelDefinitionGuid);
            if (levelGuid.Length == 0) return;

            var c = new LevelTravelWire.TravelCommit
            {
                Kind = LevelTravelWire.KindFullLoad,
                LevelGuid = levelGuid,
                SceneName = _sceneName
            };

            var entrance = "";
            var hasSpawn = false;
            var x = 0f;
            var y = 0f;
            var z = 0f;
            var orientation = 0;
            var savepoint = 0;

            try
            {
                var parameters = loading.initializerParams?.TryCast<GameplayLevelInitializerParams>();
                if (parameters is not null)
                {
                    entrance = SafeGuid(() => parameters.levelEntrance.guid);
                    hasSpawn = parameters.spawnPositionSet;
                    if (hasSpawn)
                    {
                        var spawn = parameters.spawnPosition;
                        x = spawn.x;
                        y = spawn.y;
                        z = spawn.z;
                    }

                    orientation = parameters.playerOrientation;
                    savepoint = (int)parameters.SavepointId;
                }
            }
            catch (Exception ex)
            {
                Diag.Log("travel: capture params failed: " + Diag.Describe(ex));
            }

            if (!hasSpawn)
            {
                ReadLeader(out x, out y, out z);
                hasSpawn = true;
            }

            c.EntranceGuid = entrance;
            c.SavepointId = savepoint;
            c.X = x;
            c.Y = y;
            c.Z = z;
            c.Orientation = orientation;
            c.Flags = LevelTravelWire.BuildFlags(entrance.Length > 0, hasSpawn, false, false, true);
            _captured = c;
        }
        catch (Exception ex)
        {
            RateLimitedError("capture load", ex);
        }
    }

    /// <summary>FinishLevelInitialization postfix: the moment the party has actually been placed.</summary>
    public static void OnLevelInitialized() => _initSerial++;

    // ------------------------------------------------------------------ game reads

    private static bool SafeLoading()
    {
        try { return Manager<LevelManager>.Instance?.LoadingLevel ?? false; }
        catch { return false; }
    }

    private static bool SafeSwitching()
    {
        try { return Manager<LevelManager>.Instance?.additiveLevelLoaderController?.isChangingLevel ?? false; }
        catch { return false; }
    }

    private static bool SafeIsLevelLoaded(LevelLoadingZone zone)
    {
        try
        {
            var controller = Manager<LevelManager>.Instance?.additiveLevelLoaderController;
            return controller is not null && controller.IsLevelLoaded(zone.level);
        }
        catch
        {
            return false;
        }
    }

    private static string MeasuredLevelGuid(byte kind)
    {
        try
        {
            var manager = Manager<LevelManager>.Instance;
            if (manager is null) return "";
            if (kind == LevelTravelWire.KindAdditive)
            {
                var controller = manager.additiveLevelLoaderController;
                if (controller is not null)
                {
                    var current = controller.CurrentLevel;
                    var guid = SafeGuid(() => current.levelDefinitionGuid);
                    if (guid.Length > 0) return guid;
                }
            }

            var level = manager.CurrentLevel;
            return SafeGuid(() => level.levelDefinitionGuid);
        }
        catch (Exception ex)
        {
            RateLimitedError("level read", ex);
            return "";
        }
    }

    private static bool TryEntranceSpawn(LevelEntranceIdReference id, out float x, out float y, out float z,
        out int orientation)
    {
        x = y = z = 0;
        orientation = 0;
        try
        {
            var entrance = Manager<LevelManager>.Instance?.GetLevelEntrance(id);
            if (entrance is null) return false;
            var position = entrance.transform.position;
            x = position.x;
            y = position.y;
            z = position.z;
            orientation = entrance.playerOrientation;
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("entrance", ex);
            return false;
        }
    }

    private static LevelLoadingZone? FindZone(string levelGuid, string entranceGuid)
    {
        try
        {
            var all = UnityEngine.Object.FindObjectsOfType(
                Il2CppInterop.Runtime.Il2CppType.Of<LevelLoadingZone>(), true);
            LevelLoadingZone? fallback = null;
            for (var i = 0; i < all.Length; i++)
            {
                var zone = all[i]?.TryCast<LevelLoadingZone>();
                if (zone is null) continue;
                var level = SafeGuid(() => zone.level.levelDefinitionGuid);
                if (!LevelTravelWire.SameId(level, levelGuid)) continue;
                var entrance = SafeGuid(() => zone.levelEntrance.guid);
                if (LevelTravelWire.SameId(entrance, entranceGuid)) return zone;
                fallback ??= zone;
            }

            return fallback;
        }
        catch (Exception ex)
        {
            RateLimitedError("find zone", ex);
            return null;
        }
    }

    private static void ReadLeader(out float x, out float y, out float z)
    {
        x = y = z = 0;
        try
        {
            var leader = Manager<PlayerPartyManager>.Instance?.Leader;
            if (leader is null) return;
            var position = leader.Transform.position;
            x = position.x;
            y = position.y;
            z = position.z;
        }
        catch (Exception ex)
        {
            RateLimitedError("leader read", ex);
        }
    }

    private static string SafeGuid(Func<string?> read)
    {
        try { return LevelTravelWire.NormalizeGuid(read()); }
        catch { return ""; }
    }

    private static float Distance(float ax, float ay, float az, float bx, float by, float bz)
    {
        var dx = ax - bx;
        var dy = ay - by;
        var dz = az - bz;
        return Mathf.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    // ------------------------------------------------------------------ peers / transport

    private static ulong HostPeerId(Session session)
    {
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            if (peers[i].Connected && peers[i].Index == 0) return peers[i].Id;
        }

        return 0;
    }

    private static bool IsHostPeer(ulong peerId)
    {
        var session = _session;
        if (session is null) return false;
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            if (peers[i].Id == peerId) return peers[i].Index == 0;
        }

        return false;
    }

    private static int SendToPeers(Session session, byte[] frame, ulong onlyPeer)
    {
        var sent = 0;
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (!peer.Connected) continue;
            if (onlyPeer != 0 && peer.Id != onlyPeer) continue;
            try
            {
                session.Transport.Send(peer.Id, ChannelControl, reliable: true, frame);
                sent++;
            }
            catch (Exception ex)
            {
                RateLimitedError("send", ex);
            }
        }

        return sent;
    }

    private static byte[] Frame(byte type, byte[] body)
    {
        var frame = new byte[3 + body.Length];
        frame[0] = (byte)'S';
        frame[1] = Session.ProtocolVersion;
        frame[2] = type;
        Buffer.BlockCopy(body, 0, frame, 3, body.Length);
        return frame;
    }

    // ------------------------------------------------------------------ status / errors

    private static string StatusLine()
    {
        var diff = 0;
        foreach (var pair in PeerDiff)
        {
            if (pair.Value != 0) diff++;
        }

        return $"travel: status role={(_isHost ? "host" : "peer")} seq={_commitSeq}:{Ledger.Applied} " +
               $"commits={_commitsSent} applies={_applies} requests={_requests} ready={_readyIn} " +
               $"rejects={_rejectsIn} suppressed={_suppressed} dropped={_dropped} " +
               $"applying={Bool(_applyingTravel)} pending={Bool(_pending is not null)} diff={diff} " +
               $"scene='{_sceneName}'";
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static void RateLimitedError(string where, Exception ex)
    {
        var now = Session.Now();
        if (now < _nextErrorLog) return;
        _nextErrorLog = now + ErrorLogInterval;
        Diag.Log($"travel: {where} failed: {Diag.Describe(ex)}");
    }

    private static void RateLimitedLog(string key, double interval, string message)
    {
        var now = Session.Now();
        if (SuppressLogAt.TryGetValue(key, out var at) && now - at < interval) return;
        SuppressLogAt[key] = now;
        Diag.Log(message);
    }
}

// ---------------------------------------------------------------------- Harmony patches

[HarmonyPatch(typeof(LevelLoadingZone), nameof(LevelLoadingZone.Teleport))]
internal static class TravelDoorPatch
{
    [HarmonyPrefix]
    private static bool Prefix(LevelLoadingZone __instance)
    {
        try
        {
            if (LevelTravel.ShouldSuppressDoor(__instance)) return false;
            LevelTravel.CaptureDoor(__instance);
        }
        catch (Exception ex)
        {
            Diag.Log("travel: door patch failed: " + Diag.Describe(ex));
        }

        return true;
    }
}

[HarmonyPatch(typeof(AdditiveLevelLoaderController), nameof(AdditiveLevelLoaderController.ChangeCurrentLevel))]
internal static class TravelSwitchPatch
{
    /// <summary>
    /// <c>__2</c> is the original third argument (the contract could not name it; §2.2 D). It is
    /// copied into the commit so a guest passes the host's own value to its own switch.
    /// </summary>
    [HarmonyPrefix]
    private static bool Prefix(LevelReference __0, LevelEntranceIdReference __1, bool __2)
    {
        try
        {
            if (LevelTravel.ShouldSuppressSwitch(__0, __1)) return false;
        }
        catch (Exception ex)
        {
            Diag.Log("travel: switch suppress failed: " + Diag.Describe(ex));
            return true;
        }

        try { LevelTravel.CaptureSwitch(__0, __1, __2); }
        catch (Exception ex) { Diag.Log("travel: switch capture failed: " + Diag.Describe(ex)); }

        return true;
    }
}

[HarmonyPatch(typeof(LevelManager), nameof(LevelManager.LoadLevel))]
internal static class TravelLoadPatch
{
    [HarmonyPrefix]
    private static bool Prefix(LevelLoading __0)
    {
        try
        {
            if (LevelTravel.ShouldSuppressLoad(__0)) return false;
        }
        catch (Exception ex)
        {
            Diag.Log("travel: load suppress failed: " + Diag.Describe(ex));
            return true;
        }

        try { LevelTravel.CaptureLoad(__0); }
        catch (Exception ex) { Diag.Log("travel: load capture failed: " + Diag.Describe(ex)); }

        return true;
    }
}

[HarmonyPatch(typeof(InLevelTeleporter), nameof(InLevelTeleporter.Teleport))]
internal static class TravelInLevelPatch
{
    [HarmonyPrefix]
    private static bool Prefix(InLevelTeleporter __instance)
    {
        try { return !LevelTravel.ShouldSuppressInLevel(__instance); }
        catch (Exception ex)
        {
            Diag.Log("travel: in-level patch failed: " + Diag.Describe(ex));
            return true;
        }
    }
}

[HarmonyPatch(typeof(GameplayLevelInitializer), nameof(GameplayLevelInitializer.FinishLevelInitialization))]
internal static class TravelLevelInitializedPatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        try { LevelTravel.OnLevelInitialized(); }
        catch (Exception ex) { Diag.Log("travel: init patch failed: " + Diag.Describe(ex)); }
    }
}
#endif
