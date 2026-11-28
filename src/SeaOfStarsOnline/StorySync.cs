using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
#if !SOSO_TESTS
using HarmonyLib;
using SeaOfStarsOnline.Net;
using Sabotage.Blackboard;
using UnityEngine;
using UnityEngine.SceneManagement;
#endif

namespace SeaOfStarsOnline;

/// <summary>
/// Pure half of the S4 story layer: wire encoding, canonical hashing, sequence comparison and the
/// snapshot chunk assembler. No Unity, no BepInEx, no game types, so
/// <c>tools/StorySync.Tests</c> compiles this same file with <c>SOSO_TESTS</c> and exercises it.
///
/// Wire contract (docs/slice-s4-story.md):
///   48 snapshot  host -> peers, reliable control channel, chunked
///   49 dialogue  host -> peers, reliable control channel
///   50 request   peer -> host, reliable control channel
///   51 loot      host -> peers, reliable control channel (added for mirrored chest loot)
/// </summary>
internal static class StoryWire
{
    public const byte MsgSnapshot = 48;
    public const byte MsgDialog = 49;
    public const byte MsgRequest = 50;
    public const byte MsgLoot = 51;
    public const byte MsgLever = 59;

    public const int MaxFrameBody = 59900;                     // 60000 datagram cap - 3-byte frame
    public const int SnapshotHeaderSize = 32;
    public const int ChunkSize = MaxFrameBody - SnapshotHeaderSize; // 59868
    public const int MaxParts = 4096;
    public const int MaxStringBytes = 4096;
    public const int MaxSnapshotBytes = 32 * 1024 * 1024;

    public const byte OpShow = 0;
    public const byte OpLine = 1;
    public const byte OpClose = 2;
    public const byte OpChoice = 3;

    public const byte LootItem = 0;
    public const byte LootCurrency = 1;
    public const byte LootTimeRune = 2;
    public const byte LootCombatMove = 3;
    public const byte LootConch = 4;
    public const byte LootNone = 5;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>Message types this file owns (contract 48..50 plus 51 for loot, 59 for levers).</summary>
    public static bool Handles(byte type) => (type >= MsgSnapshot && type <= MsgLoot) || type == MsgLever;

    // ------------------------------------------------------------------ hashing / sequences

    public static ulong Fnv64(byte[] data)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            for (var i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= 1099511628211UL;
            }

            return hash;
        }
    }

    public static ulong Fnv64(string? value) => Fnv64(Encoding.UTF8.GetBytes(value ?? ""));

    public static string Hex64(ulong value) => value.ToString("x16", Invariant);

    /// <summary>
    /// Serial-number comparison that tolerates a clean uint wrap: true when <paramref name="seq"/>
    /// is strictly newer than <paramref name="applied"/>. Equal seq means already applied.
    /// </summary>
    public static bool IsNewer(uint seq, uint applied)
    {
        if (seq == applied) return false;
        unchecked
        {
            return seq - applied < 0x80000000u;
        }
    }

    public static int PartsFor(int totalBytes)
    {
        if (totalBytes <= 0) return 1;
        return (totalBytes + ChunkSize - 1) / ChunkSize;
    }

    // ------------------------------------------------------------------ primitive helpers

    public static void WriteU16(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
    }

    public static void WriteU32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    public static void WriteU64(byte[] buffer, int offset, ulong value)
    {
        WriteU32(buffer, offset, unchecked((uint)value));
        WriteU32(buffer, offset + 4, unchecked((uint)(value >> 32)));
    }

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

    // ------------------------------------------------------------------ snapshot header

    public struct SnapshotHeader
    {
        public uint Seq;
        public uint SceneHash;
        public ulong Wire;
        public ulong State;
        public int TotalBytes;
        public int Part;
        public int Parts;
    }

    public static void WriteSnapshotHeader(byte[] buffer, int offset, in SnapshotHeader h)
    {
        WriteU32(buffer, offset, h.Seq);          offset += 4;
        WriteU32(buffer, offset, h.SceneHash);    offset += 4;
        WriteU64(buffer, offset, h.Wire);         offset += 8;
        WriteU64(buffer, offset, h.State);        offset += 8;
        WriteU32(buffer, offset, unchecked((uint)h.TotalBytes)); offset += 4;
        WriteU16(buffer, offset, unchecked((ushort)h.Part));     offset += 2;
        WriteU16(buffer, offset, unchecked((ushort)h.Parts));
    }

    public static SnapshotHeader ReadSnapshotHeader(BinaryReader r)
    {
        var seq = r.ReadUInt32();
        var sceneHash = r.ReadUInt32();
        var wire = r.ReadUInt64();
        var state = r.ReadUInt64();
        var total = r.ReadUInt32();
        if (total > int.MaxValue) throw new InvalidDataException($"snapshot size {total} too large");
        return new SnapshotHeader
        {
            Seq = seq,
            SceneHash = sceneHash,
            Wire = wire,
            State = state,
            TotalBytes = (int)total,
            Part = r.ReadUInt16(),
            Parts = r.ReadUInt16()
        };
    }

    // ------------------------------------------------------------------ snapshot payload

    /// <summary>
    /// u32 gpiLen, gpi bytes, u16 blackboardCount, (u16 keyLen, key bytes, i32 value)*.
    /// The blackboard list is sorted by key so the payload is byte-deterministic.
    /// </summary>
    public static byte[] BuildSnapshotPayload(string? gpiSave, IReadOnlyList<KeyValuePair<string, int>>? blackboard)
    {
        var gpiBytes = Encoding.UTF8.GetBytes(gpiSave ?? "");
        var sorted = new List<KeyValuePair<string, int>>();
        if (blackboard is not null)
        {
            sorted.AddRange(blackboard);
            sorted.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        }

        if (sorted.Count > ushort.MaxValue) throw new InvalidDataException("too many blackboard entries");

        using var ms = new MemoryStream(64 + gpiBytes.Length + sorted.Count * 32);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(unchecked((uint)gpiBytes.Length));
        w.Write(gpiBytes);
        w.Write((ushort)sorted.Count);
        foreach (var pair in sorted)
        {
            WriteString(w, pair.Key);
            w.Write(pair.Value);
        }

        return ms.ToArray();
    }

    public static void ReadSnapshotPayload(
        byte[] payload, out string gpiSave, out List<KeyValuePair<string, int>> blackboard)
    {
        using var ms = new MemoryStream(payload, writable: false);
        using var r = new BinaryReader(ms, Encoding.UTF8);
        var gpiLen = r.ReadUInt32();
        if (gpiLen > (uint)MaxSnapshotBytes) throw new InvalidDataException($"gpi length {gpiLen} too large");
        var gpiBytes = r.ReadBytes((int)gpiLen);
        if (gpiBytes.Length != (int)gpiLen) throw new EndOfStreamException();
        gpiSave = Encoding.UTF8.GetString(gpiBytes);

        var count = r.ReadUInt16();
        blackboard = new List<KeyValuePair<string, int>>(count);
        for (var i = 0; i < count; i++)
        {
            var key = ReadString(r);
            var value = r.ReadInt32();
            blackboard.Add(new KeyValuePair<string, int>(key, value));
        }
    }

    // ------------------------------------------------------------------ dialogue

    public sealed class DialogEffect
    {
        public uint Seq;
        public uint SceneHash;
        public byte Op;
        public uint HostBoxId;
        public int ChoiceIndex;
        public string DataId = "";
        public string CharId = "";
        public List<KeyValuePair<string, string>> Tokens = new();

        /// <summary>True when two captured effects describe the same line (used to coalesce).</summary>
        public bool SameAs(DialogEffect? other)
        {
            if (other is null || Op != other.Op || HostBoxId != other.HostBoxId ||
                ChoiceIndex != other.ChoiceIndex || DataId != other.DataId) return false;
            if (Tokens.Count != other.Tokens.Count) return false;
            for (var i = 0; i < Tokens.Count; i++)
            {
                if (Tokens[i].Key != other.Tokens[i].Key || Tokens[i].Value != other.Tokens[i].Value)
                    return false;
            }

            return true;
        }
    }

    public static byte[] BuildDialogBody(DialogEffect e)
    {
        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(e.Seq);
        w.Write(e.SceneHash);
        w.Write(e.Op);
        byte flags = 0;
        if (!string.IsNullOrEmpty(e.DataId)) flags |= 1;
        if (!string.IsNullOrEmpty(e.CharId)) flags |= 2;
        if (e.Tokens.Count > 0) flags |= 4;
        w.Write(flags);
        w.Write(e.HostBoxId);
        w.Write(e.ChoiceIndex);
        WriteString(w, e.DataId);
        WriteString(w, e.CharId);
        if (e.Tokens.Count > ushort.MaxValue) throw new InvalidDataException("too many tokens");
        w.Write((ushort)e.Tokens.Count);
        foreach (var token in e.Tokens)
        {
            WriteString(w, token.Key);
            WriteString(w, token.Value);
        }

        return ms.ToArray();
    }

    public static DialogEffect ReadDialogBody(BinaryReader r)
    {
        var e = new DialogEffect
        {
            Seq = r.ReadUInt32(),
            SceneHash = r.ReadUInt32(),
            Op = r.ReadByte()
        };
        var flags = r.ReadByte();
        e.HostBoxId = r.ReadUInt32();
        e.ChoiceIndex = r.ReadInt32();
        e.DataId = ReadString(r);
        e.CharId = ReadString(r);
        var tokens = r.ReadUInt16();
        if (tokens > 512) throw new InvalidDataException($"token count {tokens} too large");
        e.Tokens = new List<KeyValuePair<string, string>>(tokens);
        for (var i = 0; i < tokens; i++)
            e.Tokens.Add(new KeyValuePair<string, string>(ReadString(r), ReadString(r)));

        if (e.Op > OpChoice) throw new InvalidDataException($"bad dialog op {e.Op}");
        if (e.Op == OpClose) return e;
        if ((flags & 1) != 0 && e.DataId.Length == 0) throw new InvalidDataException("empty data id");
        return e;
    }

    // ------------------------------------------------------------------ request

    public static byte[] BuildRequestBody(uint sceneHash, uint knownSnapshotSeq)
    {
        var body = new byte[8];
        WriteU32(body, 0, sceneHash);
        WriteU32(body, 4, knownSnapshotSeq);
        return body;
    }

    public static void ReadRequestBody(BinaryReader r, out uint sceneHash, out uint knownSnapshotSeq)
    {
        sceneHash = r.ReadUInt32();
        knownSnapshotSeq = r.ReadUInt32();
    }

    public static byte[] BuildLeverBody(uint seq, string leverKey, bool toggledOn)
    {
        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(seq);
        WriteString(w, leverKey ?? "");
        w.Write(toggledOn);
        return ms.ToArray();
    }

    public static void ReadLeverBody(BinaryReader r, out uint seq, out string leverKey, out bool toggledOn)
    {
        seq = r.ReadUInt32();
        leverKey = ReadString(r);
        toggledOn = r.ReadBoolean();
    }

    // ------------------------------------------------------------------ loot

    public struct LootGrant
    {
        public byte Kind;
        public string Id;
        public int Quantity;
    }

    public sealed class LootEffect
    {
        public uint Seq;
        public uint SceneHash;
        public string CharId = "";
        public string ChestKey = "";
        public List<LootGrant> Grants = new();
    }

    public static byte[] BuildLootBody(LootEffect e)
    {
        using var ms = new MemoryStream(128);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(e.Seq);
        w.Write(e.SceneHash);
        WriteString(w, e.CharId);
        WriteString(w, e.ChestKey);
        if (e.Grants.Count > ushort.MaxValue) throw new InvalidDataException("too many grants");
        w.Write((ushort)e.Grants.Count);
        foreach (var g in e.Grants)
        {
            w.Write(g.Kind);
            WriteString(w, g.Id);
            w.Write(g.Quantity);
        }

        return ms.ToArray();
    }

    public static LootEffect ReadLootBody(BinaryReader r)
    {
        var e = new LootEffect
        {
            Seq = r.ReadUInt32(),
            SceneHash = r.ReadUInt32()
        };
        e.CharId = ReadString(r);
        e.ChestKey = ReadString(r);
        var count = r.ReadUInt16();
        if (count > 256) throw new InvalidDataException($"grant count {count} too large");
        e.Grants = new List<LootGrant>(count);
        for (var i = 0; i < count; i++)
        {
            var kind = r.ReadByte();
            var id = ReadString(r);
            var quantity = r.ReadInt32();
            if (kind > LootNone) throw new InvalidDataException($"bad loot kind {kind}");
            e.Grants.Add(new LootGrant { Kind = kind, Id = id, Quantity = quantity });
        }

        return e;
    }

    // ------------------------------------------------------------------ snapshot assembler

    public enum AssembleStatus
    {
        Buffered,
        Complete,
        Duplicate,
        Rejected
    }

    /// <summary>
    /// Reassembles one chunked snapshot. Buffers a single seq at a time, rejects mixed headers for
    /// the same seq, ignores duplicate parts, expires an incomplete buffer after 10 s, and verifies
    /// the FNV-1a 64 wire hash and the exact byte count before handing the payload out.
    /// </summary>
    public sealed class SnapshotAssembler
    {
        private const double TimeoutSeconds = 10.0;

        private uint _seq;
        private uint _sceneHash;
        private ulong _wire;
        private ulong _state;
        private int _totalBytes;
        private int _parts;
        private byte[]?[] _chunks = Array.Empty<byte[]?>();
        private bool[] _have = Array.Empty<bool>();
        private int _haveCount;
        private double _firstAt;

        public bool HasState => _seq != 0 && _chunks.Length > 0;

        public uint Seq => _seq;

        public ulong StateHash => _state;

        public void Reset()
        {
            _seq = 0;
            _sceneHash = 0;
            _wire = 0;
            _state = 0;
            _totalBytes = 0;
            _parts = 0;
            _chunks = Array.Empty<byte[]?>();
            _have = Array.Empty<bool>();
            _haveCount = 0;
            _firstAt = 0;
        }

        public AssembleStatus Accept(
            in SnapshotHeader h, byte[] chunk, double now, out byte[]? payload, out string error)
        {
            payload = null;
            error = "";

            if (h.TotalBytes <= 0 || h.TotalBytes > MaxSnapshotBytes)
            {
                error = $"bad totalBytes={h.TotalBytes}";
                return AssembleStatus.Rejected;
            }

            if (h.Parts <= 0 || h.Parts > MaxParts || h.Part < 0 || h.Part >= h.Parts)
            {
                error = $"bad part {h.Part}/{h.Parts}";
                return AssembleStatus.Rejected;
            }

            if (HasState && now - _firstAt > TimeoutSeconds)
            {
                Reset();
                error = "timeout";
                return AssembleStatus.Rejected;
            }

            if (!HasState || h.Seq != _seq)
            {
                if (HasState && !IsNewer(h.Seq, _seq))
                {
                    error = $"old seq={h.Seq} buffered={_seq}";
                    return AssembleStatus.Duplicate;
                }

                Start(in h, now);
            }
            else if (h.Wire != _wire || h.TotalBytes != _totalBytes || h.Parts != _parts ||
                     h.SceneHash != _sceneHash)
            {
                Reset();
                error = $"mixed header seq={h.Seq}";
                return AssembleStatus.Rejected;
            }

            var expected = Math.Min(ChunkSize, h.TotalBytes - h.Part * ChunkSize);
            if (expected < 0 || chunk.Length != expected)
            {
                Reset();
                error = $"chunk {h.Part} length {chunk.Length}, expected {expected}";
                return AssembleStatus.Rejected;
            }

            if (_have[h.Part])
            {
                error = $"duplicate part {h.Part}";
                return AssembleStatus.Duplicate;
            }

            _chunks[h.Part] = chunk;
            _have[h.Part] = true;
            _haveCount++;
            if (_haveCount < _parts) return AssembleStatus.Buffered;

            payload = new byte[_totalBytes];
            var offset = 0;
            for (var i = 0; i < _parts; i++)
            {
                var part = _chunks[i];
                if (part is null)
                {
                    Reset();
                    error = $"missing part {i}";
                    return AssembleStatus.Rejected;
                }

                Buffer.BlockCopy(part, 0, payload, offset, part.Length);
                offset += part.Length;
            }

            var wire = Fnv64(payload);
            if (wire != _wire)
            {
                payload = null;
                Reset();
                error = $"wire hash {Hex64(wire)} != {Hex64(_wire)}";
                return AssembleStatus.Rejected;
            }

            Reset();
            return AssembleStatus.Complete;
        }

        private void Start(in SnapshotHeader h, double now)
        {
            _seq = h.Seq;
            _sceneHash = h.SceneHash;
            _wire = h.Wire;
            _state = h.State;
            _totalBytes = h.TotalBytes;
            _parts = h.Parts;
            _chunks = new byte[]?[_parts];
            _have = new bool[_parts];
            _haveCount = 0;
            _firstAt = now;
        }
    }
}

#if !SOSO_TESTS
/// <summary>
/// S4: host-authoritative story state and presentation. The host is the only writer of GPI state
/// and blackboard flags and the only machine that runs story interactions; peers apply state
/// snapshots and mirrored dialogue/loot effects. Guests never replay a graph.
///
/// This class also subscribes to ITransport.Received itself (the same fallback EncounterSync uses)
/// so the layer works before the integrator adds the one dispatch line to Session.OnEnvelope; every
/// message is idempotent, so double delivery is harmless.
/// </summary>
internal static class StorySync
{
    private const byte ChannelControl = 1;
    private const double SnapshotHeartbeat = 5.0;
    private const double SnapshotMinInterval = 0.2;   // at most 5 Hz
    private const double StatusInterval = 5.0;
    private const double RequestMinInterval = 1.0;
    private const double ErrorLogInterval = 2.0;
    private const double InteractionDoneDedupe = 0.5;
    private const uint MirrorIdBase = 0x40000000u;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly HashSet<ulong> KnownPeers = new();
    private static readonly Dictionary<string, double> GpiLogAt = new();
    private static readonly Dictionary<string, double> SuppressLogAt = new();
    private static readonly Dictionary<string, double> InteractionLogAt = new();
    private static readonly HashSet<string> IgnoredSystemDialogs = new();
    private static readonly List<StoryWire.DialogEffect> DialogOut = new();
    private static readonly List<StoryWire.LootEffect> LootOut = new();
    private static readonly Dictionary<string, int> MirrorByData = new();
    private static readonly Dictionary<uint, int> MirrorByHost = new();
    private static readonly Dictionary<int, double> ClosedBoxes = new();
    // Host box id -> when it was first seen. The game never calls CloseDialogBox/CloseDialog on
    // this dialogue path, so the host detects a box disappearing and emits OpClose itself.
    private static readonly Dictionary<int, double> HostBoxSeen = new();
    private static readonly HashSet<int> HostBoxConfirmed = new();
    private static readonly Dictionary<uint, uint> LastDialogSeq = new();
    private static readonly Dictionary<ulong, double> RequestAt = new();
    private static readonly StoryWire.SnapshotAssembler Assembler = new();

    private static Session? _session;
    private static bool _subscribed;
    private static bool _isHost;
    private static byte _localIndex;
    private static string _sceneName = "";
    private static uint _sceneHash;

    private static bool _gpiDirty;
    private static bool _bbDirty;
    private static bool _forceSnapshot;
    private static uint _snapshotSeq;
    private static uint _effectSeq;
    private static uint _lootSeq;
    private static ulong _lastStateHash;
    private static double _nextSnapshotAt;
    private static double _nextHeartbeat;
    private static double _nextStatus;
    private static double _nextRequestAt;
    private static double _nextErrorLog;
    private static bool _requestPending;
    private static bool _fallbackLogged;
    private static bool _suppressionOffLogged;
    private static bool _inShowDialog;
    private static double _inShowDialogUntil;
    private static bool _applyingRemote;
    private static int _diff;
    private static int _unsupported;
    private static int _lootUnsupported;

    private static uint _appliedSnapshotSeq;
    private static ulong _appliedWire;
    private static uint _lastLootSeq;

    private static GPIState[]? _gpiStateCache;
    private static Dictionary<string, DialogBoxData>? _dialogDataCache;
    private static PlayerCombatMoveDefinition[]? _combatMoveCache;
    private static ConchId[]? _conchCache;

    private static long _snapshotsSent;
    private static long _effectsSent;
    private static long _lootSent;
    private static long _lootApplied;
    private static long _appliedSnapshots;
    private static long _dropped;
    private static long _suppressed;
    private static long _misses;

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Main-thread pump. Call from Tick.Run after ActorSync.</summary>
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
            var sceneChanged = RefreshScene();
            if (sceneChanged) LogChestsAndLevers();
            if (!sceneChanged) return;

            if (_isHost) { HostTick(session, now); DetectClosedHostBoxes(now); SyncLeversHost(session, now); BreadthTick(now); }
            else PeerTick(session, now);

            FlushDialogs(session);
            FlushLoot(session);

            if (now >= _nextStatus)
            {
                _nextStatus = now + StatusInterval;
                Diag.Log(StatusLine());
                // Both roles scan on the same interval: a peer must see the level's chests before it
                // can mirror loot, and the post-apply scan alone misses a level that loads later.
                LogChestsAndLevers();
            }
        }
        catch (Exception ex)
        {
            RateLimitedError("tick", ex);
        }
    }

    private static void Attach(Session session)
    {
        if (_session is not null && _subscribed)
        {
            try { _session.Transport.Received -= OnEnvelope; } catch { /* transport gone */ }
        }

        ResetState();
        _session = session;
        _isHost = session.Transport.IsOwner;
        // Index 0 is reserved for the lobby owner, the same rule ActorSync uses.
        _localIndex = _isHost ? (byte)0
            : session.LocalPlayerIndex == 0 ? (byte)1 : session.LocalPlayerIndex;

        // One dispatch path only: Session.OnEnvelope forwards every story type to TryHandle.
        // Subscribing Transport.Received here as well handled every message twice (seen in the
        // field: duplicate 'snapshot recv' and double applies).
        _subscribed = false;

        Diag.Log($"story: attached role={(_isHost ? "host" : "peer")} localIndex={_localIndex}");
    }

    /// <summary>Clears every per-session field. Call from Plugin.StopSession beside ActorSync.Reset.</summary>
    public static void Reset()
    {
        var had = _session is not null;
        if (_session is not null && _subscribed)
        {
            try { _session.Transport.Received -= OnEnvelope; } catch { /* transport gone */ }
        }

        _session = null;
        _subscribed = false;
        ResetState();
        if (had) Diag.Log("story: reset");
    }

    private static void ResetState()
    {
        // Close mirrored boxes while the host-box -> peer-box map still exists.
        try { CloseMirrors(); } catch { /* best effort */ }

        KnownPeers.Clear();
        GpiLogAt.Clear();
        SuppressLogAt.Clear();
        InteractionLogAt.Clear();
        IgnoredSystemDialogs.Clear();
        DialogOut.Clear();
        LootOut.Clear();
        MirrorByData.Clear();
        MirrorByHost.Clear();
        ClosedBoxes.Clear();
        HostBoxSeen.Clear();
        HostBoxConfirmed.Clear();
        LastDialogSeq.Clear();
        RequestAt.Clear();
        Assembler.Reset();

        _isHost = false;
        _localIndex = 0;
        _sceneName = "";
        _sceneHash = 0;
        _gpiDirty = false;
        _bbDirty = false;
        _forceSnapshot = false;
        _snapshotSeq = 0;
        _effectSeq = 0;
        _lootSeq = 0;
        _lastStateHash = 0;
        _nextSnapshotAt = 0;
        _nextHeartbeat = 0;
        _nextStatus = 0;
        _nextRequestAt = 0;
        _nextErrorLog = 0;
        _requestPending = false;
        _fallbackLogged = false;
        _suppressionOffLogged = false;
        _inShowDialog = false;
        _inShowDialogUntil = 0;
        _applyingRemote = false;
        _diff = 0;
        _unsupported = 0;
        _lootUnsupported = 0;
        _appliedSnapshotSeq = 0;
        _appliedWire = 0;
        _lastLootSeq = 0;
        _gpiStateCache = null;
        _dialogDataCache = null;
        _combatMoveCache = null;
        _conchCache = null;
        _snapshotsSent = 0;
        _effectsSent = 0;
        _lootSent = 0;
        _lootApplied = 0;
        _appliedSnapshots = 0;
        _dropped = 0;
        _suppressed = 0;
        _misses = 0;
    }

    private static bool RefreshScene()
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
            RateLimitedError("scene read", ex);
            return false;
        }

        if (hash == _sceneHash && name == _sceneName) return true;

        var had = _sceneName;
        _sceneName = name;
        _sceneHash = hash;
        OnSceneChanged(had, name, hash);
        return true;
    }

    private static void OnSceneChanged(string had, string name, uint hash)
    {
        _gpiStateCache = null;
        _dialogDataCache = null;
        _combatMoveCache = null;
        _conchCache = null;
        SuppressLogAt.Clear();
        InteractionLogAt.Clear();
        GpiLogAt.Clear();
        CloseMirrors();
        MirrorByData.Clear();
        MirrorByHost.Clear();
        ClosedBoxes.Clear();
        HostBoxSeen.Clear();
        HostBoxConfirmed.Clear();
        LastDialogSeq.Clear();
        // GPI/blackboard state is save-global, so keep the applied sequence across maps.
        if (!_isHost) _requestPending = true;
        Diag.Log($"story: scene '{had}' -> '{name}' (hash={hash})");
    }

    private static void CloseMirrors()
    {
        if (MirrorByHost.Count == 0) return;
        _applyingRemote = true;
        try
        {
            var manager = Manager<NewDialogManager>.Instance;
            if (manager is null) return;
            var closed = new HashSet<int>();
            foreach (var peerBox in MirrorByHost.Values)
            {
                if (!closed.Add(peerBox)) continue;
                try { manager.CloseDialog(peerBox); } catch { /* pooled box */ }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("story: close mirrors failed: " + Diag.Describe(ex));
        }
        finally
        {
            _applyingRemote = false;
        }
    }

    // ------------------------------------------------------------------ host / peer tick

    private static void HostTick(Session session, double now)
    {
        TrackPeers(session);

        var heartbeat = now >= _nextHeartbeat;
        if (!_gpiDirty && !_bbDirty && !_forceSnapshot && !heartbeat) return;
        if (!heartbeat && !_forceSnapshot && now < _nextSnapshotAt) return;

        SendSnapshot(session, onlyPeer: 0, now, heartbeat);
    }

    private const double CloseDetectGraceSeconds = 0.75;

    /// <summary>
    /// This build opens a new NewDialogBox per line and never calls CloseDialogBox/CloseDialog, so
    /// the close hook cannot fire. Instead, track the host boxes that were shown and emit OpClose
    /// when one is no longer open. Logged as 'dialog close detected' so the artifact shows the
    /// signal, and the guest's mirror then goes away through ApplyClose.
    /// </summary>
    private static void DetectClosedHostBoxes(double now)
    {
        if (!_isHost || _session is null || HostBoxSeen.Count == 0) return;
        var manager = Manager<NewDialogManager>.Instance;
        if (manager is null) return;

        List<int>? gone = null;
        foreach (var pair in HostBoxSeen)
        {
            if (IsBoxOpen(manager, pair.Key))
            {
                HostBoxConfirmed.Add(pair.Key);
                continue;
            }
            // Only a box we actually saw open can be reported as closed; a box the manager never
            // reports open (box id 0 has been seen) is not evidence of a close.
            if (!HostBoxConfirmed.Contains(pair.Key)) continue;
            if (now - pair.Value < CloseDetectGraceSeconds) continue;
            (gone ??= new List<int>()).Add(pair.Key);
        }

        if (gone is null) return;
        for (var i = 0; i < gone.Count; i++)
        {
            HostBoxSeen.Remove(gone[i]);
            HostBoxConfirmed.Remove(gone[i]);
            Diag.Log($"story: dialog close detected box={gone[i]}");
            CaptureClose(gone[i], allowZero: true);
        }
    }

    private static void PeerTick(Session session, double now)
    {
        var hostSeen = false;
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (peer.Connected && peer.Index == 0)
            {
                hostSeen = true;
                break;
            }
        }

        if (hostSeen && !KnownPeers.Contains(0))
        {
            KnownPeers.Add(0);
            _requestPending = true;
        }
        else if (!hostSeen)
        {
            // Host dropped: a later reconnect must ask for a fresh snapshot again.
            KnownPeers.Remove(0);
        }

        if (!_requestPending || now < _nextRequestAt) return;
        _nextRequestAt = now + RequestMinInterval;
        _requestPending = false;
        SendRequest(session);
    }

    private static void TrackPeers(Session session)
    {
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (peer.Connected && KnownPeers.Add(peer.Id)) _forceSnapshot = true;
        }

        if (KnownPeers.Count == 0) return;
        var gone = new List<ulong>();
        foreach (var id in KnownPeers)
        {
            if (!IsConnected(session, id)) gone.Add(id);
        }

        for (var i = 0; i < gone.Count; i++) KnownPeers.Remove(gone[i]);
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

    private static bool HasConnectedPeer(Session session)
    {
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            if (peers[i].Connected) return true;
        }

        return false;
    }

    private static bool IsConnected(Session session, ulong id)
    {
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            if (peers[i].Id == id) return peers[i].Connected;
        }

        return false;
    }

    private static void SendRequest(Session session)
    {
        var frame = Frame(StoryWire.MsgRequest, StoryWire.BuildRequestBody(_sceneHash, _appliedSnapshotSeq));
        SendToPeers(session, frame, onlyPeer: 0);
        Diag.Log($"story: request scene={_sceneHash} known={_appliedSnapshotSeq}");
    }

    // ------------------------------------------------------------------ snapshot send

    private static void SendSnapshot(Session session, ulong onlyPeer, double now, bool heartbeat)
    {
        // Nothing to send before anyone is connected; a peer that joins forces one immediately.
        if (onlyPeer == 0 && !HasConnectedPeer(session))
        {
            _nextHeartbeat = now + SnapshotHeartbeat;
            _gpiDirty = false;
            _bbDirty = false;
            return;
        }

        byte[] payload;
        CanonicalState canon;
        string gpiSave;
        try
        {
            gpiSave = SafeGpiSave();
            payload = StoryWire.BuildSnapshotPayload(gpiSave, ReadBlackboard());
            canon = ComputeCanonical();
        }
        catch (Exception ex)
        {
            RateLimitedError("snapshot build", ex);
            return;
        }

        var wire = StoryWire.Fnv64(payload);
        var sameState = canon.Combined == _lastStateHash;
        var resend = heartbeat && sameState && !_gpiDirty && !_bbDirty && !_forceSnapshot;
        var seq = ++_snapshotSeq;
        var parts = StoryWire.PartsFor(payload.Length);
        var peers = 0;

        for (var part = 0; part < parts; part++)
        {
            var offset = part * StoryWire.ChunkSize;
            var length = Math.Min(StoryWire.ChunkSize, payload.Length - offset);
            var frame = new byte[3 + StoryWire.SnapshotHeaderSize + length];
            frame[0] = (byte)'S';
            frame[1] = Session.ProtocolVersion;
            frame[2] = StoryWire.MsgSnapshot;
            var header = new StoryWire.SnapshotHeader
            {
                Seq = seq,
                SceneHash = _sceneHash,
                Wire = wire,
                State = canon.Combined,
                TotalBytes = payload.Length,
                Part = part,
                Parts = parts
            };
            StoryWire.WriteSnapshotHeader(frame, 3, header);
            Buffer.BlockCopy(payload, offset, frame, 3 + StoryWire.SnapshotHeaderSize, length);
            peers = SendToPeers(session, frame, onlyPeer);
        }

        _snapshotsSent++;
        _lastStateHash = canon.Combined;
        _unsupported = canon.Unsupported;
        _gpiDirty = false;
        _bbDirty = false;
        _forceSnapshot = false;
        _nextHeartbeat = now + SnapshotHeartbeat;
        _nextSnapshotAt = now + SnapshotMinInterval;

        var state = $"{StoryWire.Hex64(canon.Gpi)}:{StoryWire.Hex64(canon.Bb)}";
        if (resend)
            Diag.Log($"story: snapshot resend seq={seq} wire={StoryWire.Hex64(wire)} state={state}");
        else
            Diag.Log($"story: snapshot send seq={seq} bytes={payload.Length} gpiBytes={gpiSave.Length} " +
                     $"wire={StoryWire.Hex64(wire)} state={state} peers={peers}");

        LogChestsAndLevers();
    }

    private static string SafeGpiSave()
    {
        try
        {
            var manager = Manager<GPIStateManager>.Instance;
            return manager is null ? "" : manager.GetGPIStateSaveDatas() ?? "";
        }
        catch (Exception ex)
        {
            RateLimitedError("gpi blob", ex);
            return "";
        }
    }

    private static List<KeyValuePair<string, int>> ReadBlackboard()
    {
        var result = new List<KeyValuePair<string, int>>();
        try
        {
            var manager = BlackboardManager.Instance;
            var values = manager?.blackboardValues;
            if (values is null) return result;
            foreach (var pair in values) result.Add(new KeyValuePair<string, int>(pair.Key, pair.Value));
        }
        catch (Exception ex)
        {
            RateLimitedError("blackboard read", ex);
        }

        return result;
    }

    // ------------------------------------------------------------------ canonical hash

    private struct CanonicalState
    {
        public ulong Gpi;
        public ulong Bb;
        public ulong Combined;
        public int GpiCount;
        public int BbCount;
        public int Unsupported;
    }

    /// <summary>
    /// Canonical text for GPI and blackboard state: keys sorted, values tagged by type and formatted
    /// invariant. The combined hash travels in the snapshot header; the two halves are what the QA
    /// status line prints (state=&lt;gpi&gt;:&lt;bb&gt;).
    /// </summary>
    private static CanonicalState ComputeCanonical()
    {
        var unsupported = 0;
        var gpi = new StringBuilder(512);
        var bb = new StringBuilder(128);
        var gpiCount = 0;
        var bbCount = 0;

        try
        {
            var manager = Manager<GPIStateManager>.Instance;
            var map = manager?.gpiStateSaveDatas;
            if (map is not null)
            {
                var ids = new List<string>(map.Count);
                foreach (var pair in map) ids.Add(pair.Key);
                ids.Sort(StringComparer.Ordinal);
                foreach (var id in ids)
                {
                    gpi.Append(id).Append('\0');
                    var save = map[id];
                    var state = save?.gpiState;
                    if (state is not null)
                    {
                        var keys = new List<string>(state.Count);
                        foreach (var pair in state) keys.Add(pair.Key);
                        keys.Sort(StringComparer.Ordinal);
                        foreach (var key in keys)
                        {
                            gpi.Append(key).Append('\0');
                            AppendValue(gpi, state[key], ref unsupported);
                            gpi.Append('\0');
                        }
                    }

                    gpi.Append('\n');
                    gpiCount++;
                }
            }
        }
        catch (Exception ex)
        {
            RateLimitedError("canonical gpi", ex);
        }

        try
        {
            var manager = BlackboardManager.Instance;
            var values = manager?.blackboardValues;
            if (values is not null)
            {
                var keys = new List<string>(values.Count);
                foreach (var pair in values) keys.Add(pair.Key);
                keys.Sort(StringComparer.Ordinal);
                foreach (var key in keys)
                {
                    bb.Append(key).Append('=').Append(values[key].ToString(Invariant)).Append('\n');
                    bbCount++;
                }
            }
        }
        catch (Exception ex)
        {
            RateLimitedError("canonical bb", ex);
        }

        var gpiText = gpi.ToString();
        var bbText = bb.ToString();
        return new CanonicalState
        {
            Gpi = StoryWire.Fnv64(gpiText),
            Bb = StoryWire.Fnv64(bbText),
            Combined = StoryWire.Fnv64(gpiText + "\0bb\0" + bbText),
            GpiCount = gpiCount,
            BbCount = bbCount,
            Unsupported = unsupported
        };
    }

    private static void AppendValue(StringBuilder sb, Il2CppSystem.Object? value, ref int unsupported)
    {
        if (value is null)
        {
            sb.Append("?null");
            unsupported++;
            return;
        }

        string name;
        try
        {
            name = value.GetIl2CppType()?.Name ?? "";
            var dot = name.LastIndexOf('.');
            if (dot >= 0) name = name.Substring(dot + 1);
        }
        catch
        {
            name = "";
        }

        try
        {
            switch (name)
            {
                case "Boolean":
                    sb.Append('b').Append(value.Unbox<bool>() ? '1' : '0');
                    return;
                case "Int32":
                    sb.Append('i').Append(value.Unbox<int>().ToString(Invariant));
                    return;
                case "Int64":
                    sb.Append('l').Append(value.Unbox<long>().ToString(Invariant));
                    return;
                case "Single":
                    sb.Append('f').Append(value.Unbox<float>().ToString("R", Invariant));
                    return;
                case "Double":
                    sb.Append('d').Append(value.Unbox<double>().ToString("R", Invariant));
                    return;
                case "String":
                    var text = value.TryCast<Il2CppSystem.String>();
                    sb.Append('s').Append(text is null ? value.ToString() : (string)text);
                    return;
            }
        }
        catch
        {
            // fall through to the unsupported form
        }

        sb.Append('?').Append(name.Length == 0 ? "unknown" : name);
        unsupported++;
    }

    // ------------------------------------------------------------------ snapshot apply (peer)

    private static void ApplySnapshot(in StoryWire.SnapshotHeader h, byte[] payload)
    {
        if (!StoryWire.IsNewer(h.Seq, _appliedSnapshotSeq))
        {
            Diag.Log($"story: snapshot skip seq={h.Seq} wire={StoryWire.Hex64(h.Wire)} state={StoryWire.Hex64(h.State)}");
            return;
        }

        string gpiSave;
        List<KeyValuePair<string, int>> blackboard;
        try
        {
            StoryWire.ReadSnapshotPayload(payload, out gpiSave, out blackboard);
        }
        catch (Exception ex)
        {
            _dropped++;
            Diag.Log("story: snapshot payload failed: " + Diag.Describe(ex));
            return;
        }

        var before = ComputeCanonical();
        if (h.Wire == _appliedWire && before.Combined == h.State)
        {
            Diag.Log($"story: snapshot skip seq={h.Seq} wire={StoryWire.Hex64(h.Wire)} state={StoryWire.Hex64(h.State)}");
            _appliedSnapshotSeq = h.Seq;
            return;
        }

        _applyingRemote = true;
        var changed = 0;
        try
        {
            var manager = Manager<GPIStateManager>.Instance;
            if (manager is null)
            {
                _dropped++;
                Diag.Log($"story: snapshot reject seq={h.Seq} part=0: GPIStateManager not ready");
                return;
            }

            manager.SetGPIStateSaveDatas(gpiSave);
            LoadGpiStates();

            var blackboardManager = BlackboardManager.Instance;
            if (blackboardManager is not null)
            {
                foreach (var pair in blackboard)
                {
                    try
                    {
                        blackboardManager.SetBlackboardValue(pair.Key, pair.Value);
                        changed++;
                    }
                    catch (Exception ex)
                    {
                        RateLimitedError("blackboard apply", ex);
                    }
                }
            }

            var after = ComputeCanonical();
            if (after.Combined != h.State)
            {
                if (!_fallbackLogged)
                {
                    _fallbackLogged = true;
                    Diag.Log("story: snapshot fallback");
                }

                var map = manager.gpiStateSaveDatas;
                if (map is not null)
                {
                    var keys = new List<string>(map.Count);
                    foreach (var pair in map) keys.Add(pair.Key);
                    foreach (var id in keys)
                    {
                        try { manager.UpdateState(id, manager.GetState(id)); }
                        catch (Exception ex) { RateLimitedError("gpi fallback", ex); }
                    }
                }

                LoadGpiStates();
                after = ComputeCanonical();
            }

            if (after.Combined != h.State)
            {
                _diff = 1;
                Diag.Log($"story: verify fail seq={h.Seq} want={StoryWire.Hex64(h.State)} got={StoryWire.Hex64(after.Combined)}");
            }
            else
            {
                _diff = 0;
            }

            _unsupported = after.Unsupported;
            if (before.Gpi != after.Gpi) changed++;
            Diag.Log($"story: snapshot apply seq={h.Seq} gpi={after.GpiCount} bb={after.BbCount} " +
                     $"changed={changed} wire={StoryWire.Hex64(h.Wire)} " +
                     $"state={StoryWire.Hex64(after.Gpi)}:{StoryWire.Hex64(after.Bb)}");
            _appliedSnapshotSeq = h.Seq;
            _appliedWire = h.Wire;
            _appliedSnapshots++;
        }
        catch (Exception ex)
        {
            _dropped++;
            Diag.Log("story: snapshot apply failed: " + Diag.Describe(ex));
        }
        finally
        {
            _applyingRemote = false;
        }

        LogChestsAndLevers();
    }

    private static void LoadGpiStates()
    {
        try
        {
            _gpiStateCache ??= UnityEngine.Object.FindObjectsOfType<GPIState>();
            var states = _gpiStateCache;
            for (var i = 0; i < states.Length; i++)
            {
                var state = states[i];
                if (state is null) continue;
                try { state.LoadGPIState(false); }
                catch (Exception ex) { RateLimitedError("gpi load", ex); }
            }
        }
        catch (Exception ex)
        {
            RateLimitedError("gpi scan", ex);
        }
    }

    private static readonly Dictionary<string, string> LoggedObjectStates = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, bool> HostLeverStates = new(StringComparer.Ordinal);
    private static double _nextLeverPoll;
    private static uint _leverSeq;
    private static uint _lastLeverSeq;

    private static void SyncLeversHost(Session session, double now)
    {
        if (!_isHost || now < _nextLeverPoll) return;
        _nextLeverPoll = now + 0.5;
        try
        {
            var levers = UnityEngine.Object.FindObjectsOfType<Lever>();
            for (var i = 0; i < levers.Length; i++)
            {
                var lv = levers[i];
                if (lv is null) continue;
                var key = ObjectKey(lv);
                if (string.IsNullOrEmpty(key) || key == "?") continue;
                var on = false;
                try { on = lv.toggledOn; } catch { continue; }
                if (!HostLeverStates.TryGetValue(key, out var prev))
                {
                    HostLeverStates[key] = on;
                    continue;
                }
                if (prev == on) continue;
                HostLeverStates[key] = on;
                var seq = ++_leverSeq;
                var frame = Frame(StoryWire.MsgLever, StoryWire.BuildLeverBody(seq, key, on));
                SendToPeers(session, frame, onlyPeer: 0);
                Diag.Log($"story: lever out seq={seq} id={key} on={Bool(on)}");
            }
        }
        catch (Exception ex) { RateLimitedError("lever sync", ex); }
    }

    private static void LogChestsAndLevers()
    {
        try
        {
            var lootTriggers = UnityEngine.Object.FindObjectsOfType<LootTrigger>();
            for (var i = 0; i < lootTriggers.Length; i++)
            {
                var loot = lootTriggers[i];
                if (loot is null) continue;
                var looted = false;
                try { looted = loot.isLooted; } catch { }
                var key = ObjectKey(loot);
                var sig = $"c:{_sceneName}:{key}:{Bool(looted)}";
                if (LoggedObjectStates.TryGetValue("c:" + key, out var prev) && prev == sig) continue;
                LoggedObjectStates["c:" + key] = sig;
                var posStr = "";
                try { var p = loot.transform.position; posStr = $" pos=({p.x:F2},{p.y:F2},{p.z:F2})"; } catch { }
                Diag.Log($"story: chest id={key} looted={Bool(looted)}{posStr}");
            }
        }
        catch (Exception ex)
        {
            RateLimitedError("chest scan", ex);
        }

        try
        {
            var levers = UnityEngine.Object.FindObjectsOfType<Lever>();
            for (var i = 0; i < levers.Length; i++)
            {
                var lever = levers[i];
                if (lever is null) continue;
                var on = false;
                var lockState = "?";
                try { on = lever.toggledOn; } catch { }
                try { lockState = lever.lockState.ToString(); } catch { }
                var key = ObjectKey(lever);
                var sig = $"l:{_sceneName}:{key}:{Bool(on)}:{lockState}";
                if (LoggedObjectStates.TryGetValue("l:" + key, out var prev) && prev == sig) continue;
                LoggedObjectStates["l:" + key] = sig;
                var posStr = "";
                try { var p = lever.transform.position; posStr = $" pos=({p.x:F2},{p.y:F2},{p.z:F2})"; } catch { }
                Diag.Log($"story: lever id={key} on={Bool(on)} lock={lockState}{posStr}");
            }
        }
        catch (Exception ex)
        {
            RateLimitedError("lever scan", ex);
        }
    }

    private static readonly bool BreadthDebug = Environment.GetEnvironmentVariable("SOSO_DEBUG_BREADTH") == "1";
    private static int _breadthStage;
    private static double _breadthNextAt;

    /// <summary>Lab-only (SOSO_DEBUG_BREADTH=1): on the host, interact with up to 2 unlooted chests
    /// and 2 unlocked levers through the game's own LootTrigger/Lever methods so real loot + GPI
    /// replication can be verified on the peer.</summary>
    private static void BreadthTick(double now)
    {
        if (!BreadthDebug || !_isHost || _breadthStage >= 4) return;
        if (string.IsNullOrEmpty(_sceneName) || _sceneName == "TitleScreen" || _sceneName == "InitialScene" || _sceneName == "Empty")
            return;
        if (_breadthNextAt == 0) { _breadthNextAt = now + 8.0; return; }
        if (now < _breadthNextAt) return;
        _breadthNextAt = now + 6.0;

        try
        {
            var leader = Manager<PlayerPartyManager>.Instance?.Leader;
            if (leader is null) return;
            var user = leader.GetComponent<InteractiveObjectUser>()
                       ?? leader.GetComponentInChildren<InteractiveObjectUser>()
                       ?? UnityEngine.Object.FindObjectOfType<InteractiveObjectUser>();

            if (_breadthStage < 2)
            {
                var chests = UnityEngine.Object.FindObjectsOfType<LootTrigger>();
                for (var i = 0; i < chests.Length; i++)
                {
                    var c = chests[i];
                    if (c is null || c.isLooted) continue;
                    var p = c.transform.position;
                    leader.Transform.position = new Vector3(p.x, p.y, p.z - 0.8f);
                    Diag.Log($"story: breadth chest #{_breadthStage + 1} id={ObjectKey(c)} user={(user is not null)} pos=({p.x:F2},{p.y:F2},{p.z:F2})");
                    if (user is not null) c.OnInteract(user);
                    try { c.OnLootSuccess(null); } catch (Exception lex) { Diag.Log("story: breadth OnLootSuccess failed: " + Diag.Describe(lex)); }
                    _breadthStage++;
                    return;
                }
                _breadthStage = 2;
            }

            if (_breadthStage >= 2 && _breadthStage < 4)
            {
                var levers = UnityEngine.Object.FindObjectsOfType<Lever>();
                for (var i = 0; i < levers.Length; i++)
                {
                    var lv = levers[i];
                    if (lv is null || lv.toggledOn || lv.lockState != Lever.LockState.Unlocked) continue;
                    var p = lv.transform.position;
                    leader.Transform.position = new Vector3(p.x, p.y, p.z - 0.8f);
                    Diag.Log($"story: breadth lever #{_breadthStage - 1} id={ObjectKey(lv)} user={(user is not null)} pos=({p.x:F2},{p.y:F2},{p.z:F2})");
                    lv.UseLever();
                    lv.OnInteractionDone();
                    _breadthStage++;
                    return;
                }
                _breadthStage = 4;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("story: breadth tick failed: " + Diag.Describe(ex));
            _breadthStage++;
        }
    }

    // ------------------------------------------------------------------ receive

    /// <summary>Message types this module owns. Kept public for Session.OnEnvelope dispatch.</summary>
    public static bool Handles(byte type) => StoryWire.Handles(type);

    public static bool TryHandle(byte type, BinaryReader r) => TryHandle(type, r, 0);

    public static bool TryHandle(byte type, BinaryReader r, ulong fromPeer)
    {
        if (!Handles(type)) return false;

        // Effects are host-only. A message from a peer that is not player index 0 is dropped
        // (peer id 0 means "unknown sender": the transport fallback always supplies the real id).
        if (!_isHost && type != StoryWire.MsgRequest && fromPeer != 0 && !IsHostPeer(fromPeer))
        {
            _dropped++;
            Diag.Log($"story: dropped reason=nonhost type={type} peer={fromPeer}");
            return true;
        }

        try
        {
            switch (type)
            {
                case StoryWire.MsgSnapshot: HandleSnapshot(r); break;
                case StoryWire.MsgDialog: HandleDialog(r); break;
                case StoryWire.MsgRequest: HandleRequest(r, fromPeer); break;
                case StoryWire.MsgLoot: HandleLoot(r); break;
                case StoryWire.MsgLever: HandleLever(r); break;
            }
        }
        catch (EndOfStreamException)
        {
            Diag.Log($"story: truncated type={type} peer={fromPeer}");
        }
        catch (InvalidDataException ex)
        {
            _dropped++;
            Diag.Log($"story: bad message type={type} peer={fromPeer}: {ex.Message}");
        }
        catch (Exception ex)
        {
            Diag.Log($"story: handler type={type} peer={fromPeer} failed: {Diag.Describe(ex)}");
        }

        return true;
    }

    private static void OnEnvelope(Envelope envelope)
    {
        try
        {
            var payload = envelope.Payload;
            if (payload is null || payload.Length < 4) return;
            if (payload[0] != (byte)'S' || payload[1] != Session.ProtocolVersion) return;
            var type = payload[2];
            if (!Handles(type)) return;

            using var body = new MemoryStream(payload, 3, payload.Length - 3, writable: false);
            using var r = new BinaryReader(body, Encoding.UTF8);
            TryHandle(type, r, envelope.Peer);
        }
        catch (Exception ex)
        {
            RateLimitedError("receive", ex);
        }
    }

    private static void HandleSnapshot(BinaryReader r)
    {
        var header = StoryWire.ReadSnapshotHeader(r);
        if (_isHost)
        {
            _dropped++;
            Diag.Log($"story: dropped reason=nonhost type={StoryWire.MsgSnapshot} peer=0");
            return;
        }

        var chunk = ReadRest(r);
        var status = Assembler.Accept(header, chunk, Session.Now(), out var payload, out var error);
        switch (status)
        {
            case StoryWire.AssembleStatus.Complete:
                Diag.Log($"story: snapshot recv seq={header.Seq} parts={header.Parts} " +
                         $"bytes={header.TotalBytes} wire={StoryWire.Hex64(header.Wire)}");
                ApplySnapshot(header, payload!);
                break;
            case StoryWire.AssembleStatus.Rejected:
                _dropped++;
                Diag.Log($"story: snapshot reject seq={header.Seq} part={header.Part}: {error}");
                break;
            case StoryWire.AssembleStatus.Duplicate:
                break;
        }
    }

    private static void HandleDialog(BinaryReader r)
    {
        var effect = StoryWire.ReadDialogBody(r);
        if (_isHost)
        {
            _dropped++;
            Diag.Log($"story: dropped reason=nonhost type={StoryWire.MsgDialog} peer=0");
            return;
        }

        ApplyDialog(effect);
    }

    private static void HandleLoot(BinaryReader r)
    {
        var effect = StoryWire.ReadLootBody(r);
        if (_isHost)
        {
            _dropped++;
            Diag.Log($"story: dropped reason=nonhost type={StoryWire.MsgLoot} peer=0");
            return;
        }

        ApplyLoot(effect);
    }

    private static void HandleLever(BinaryReader r)
    {
        StoryWire.ReadLeverBody(r, out var seq, out var leverKey, out var toggledOn);
        if (_isHost)
        {
            _dropped++;
            Diag.Log($"story: dropped reason=nonhost type={StoryWire.MsgLever} peer=0");
            return;
        }
        if (!StoryWire.IsNewer(seq, _lastLeverSeq)) return;
        _lastLeverSeq = seq;

        var applied = false;
        try
        {
            var levers = UnityEngine.Object.FindObjectsOfType<Lever>();
            for (var i = 0; i < levers.Length; i++)
            {
                var lv = levers[i];
                if (lv is null) continue;
                if (!string.Equals(ObjectKey(lv), leverKey, StringComparison.Ordinal)) continue;
                _applyingRemote = true;
                try { lv.ForceState(toggledOn); applied = true; }
                finally { _applyingRemote = false; }
                break;
            }
        }
        catch (Exception ex) { RateLimitedError("apply lever", ex); }

        Diag.Log($"story: lever in seq={seq} id={leverKey} on={Bool(toggledOn)} applied={applied}");
        if (applied) LogChestsAndLevers();
    }

    private static void HandleRequest(BinaryReader r, ulong fromPeer)
    {
        StoryWire.ReadRequestBody(r, out _, out _);
        if (!_isHost || _session is null || fromPeer == 0) return;

        // Answer every request, but ignore a duplicate delivery of the same frame (the session
        // dispatcher and the transport fallback can both hand us the same envelope).
        var now = Session.Now();
        if (RequestAt.TryGetValue(fromPeer, out var at) && now - at < 0.25) return;
        RequestAt[fromPeer] = now;
        SendSnapshot(_session, fromPeer, now, heartbeat: false);
    }

    private static byte[] ReadRest(BinaryReader r)
    {
        var stream = r.BaseStream;
        var remaining = stream.Length - stream.Position;
        if (remaining < 0) return Array.Empty<byte>();
        var bytes = r.ReadBytes((int)remaining);
        return bytes;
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

    // ------------------------------------------------------------------ dialogue capture

    public static void BeginShowDialog()
    {
        _inShowDialog = true;
        _inShowDialogUntil = Session.Now() + 0.5;
    }

    public static void EndShowDialog()
    {
        _inShowDialog = false;
    }

    private static bool InFirstShowLine => _inShowDialog && Session.Now() <= _inShowDialogUntil;

    private static bool CanCapture => _isHost && !_applyingRemote && _session is not null;

    public static void CaptureShow(NewDialogBox? box, Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData>? tokens)
    {
        try
        {
            if (!CanCapture || box is null) return;
            var data = box.DialogBoxData;
            var dataId = data?.uniqueId ?? "";
            if (string.IsNullOrEmpty(dataId))
            {
                LogIgnoredSystem(dataId);
                return;
            }

            var effect = new StoryWire.DialogEffect
            {
                Op = StoryWire.OpShow,
                SceneHash = _sceneHash,
                HostBoxId = unchecked((uint)box.DialogBoxId),
                DataId = dataId,
                CharId = SafeCharacterId(box.CurrentCharacterDefinitionId)
            };
            CopyTokens(tokens, effect.Tokens);
            ClosedBoxes.Remove(box.DialogBoxId);
            HostBoxSeen[box.DialogBoxId] = Session.Now();
            HostBoxConfirmed.Remove(box.DialogBoxId);
            EnqueueDialog(effect);
        }
        catch (Exception ex)
        {
            RateLimitedError("capture show", ex);
        }
    }

    public static void CaptureLine(
        NewDialogBox? box, DialogBoxData? data,
        Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData>? tokens)
    {
        try
        {
            if (!CanCapture || box is null || InFirstShowLine) return;
            var dataId = data?.uniqueId ?? "";
            if (string.IsNullOrEmpty(dataId))
            {
                LogIgnoredSystem(dataId);
                return;
            }

            var effect = new StoryWire.DialogEffect
            {
                Op = StoryWire.OpLine,
                SceneHash = _sceneHash,
                HostBoxId = unchecked((uint)box.DialogBoxId),
                DataId = dataId,
                CharId = SafeCharacterId(box.CurrentCharacterDefinitionId)
            };
            CopyTokens(tokens, effect.Tokens);
            EnqueueDialog(effect);
        }
        catch (Exception ex)
        {
            RateLimitedError("capture line", ex);
        }
    }

    public static void CaptureClose(int dialogBoxId, bool allowZero = false)
    {
        try
        {
            if (!CanCapture) return;
            if (dialogBoxId == 0 && !allowZero) return;
            var now = Session.Now();
            if (ClosedBoxes.TryGetValue(dialogBoxId, out var at) && now - at < 1.0) return;
            ClosedBoxes[dialogBoxId] = now;
            EnqueueDialog(new StoryWire.DialogEffect
            {
                Op = StoryWire.OpClose,
                SceneHash = _sceneHash,
                HostBoxId = unchecked((uint)dialogBoxId)
            });
        }
        catch (Exception ex)
        {
            RateLimitedError("capture close", ex);
        }
    }

    public static void CaptureChoice(int dialogBoxId, int index)
    {
        try
        {
            if (!CanCapture || dialogBoxId == 0) return;
            EnqueueDialog(new StoryWire.DialogEffect
            {
                Op = StoryWire.OpChoice,
                SceneHash = _sceneHash,
                HostBoxId = unchecked((uint)dialogBoxId),
                ChoiceIndex = index
            });
        }
        catch (Exception ex)
        {
            RateLimitedError("capture choice", ex);
        }
    }

    private static void EnqueueDialog(StoryWire.DialogEffect effect)
    {
        if (DialogOut.Count > 0 && DialogOut[^1].SameAs(effect)) return;
        DialogOut.Add(effect);
    }

    private static void LogIgnoredSystem(string dataId)
    {
        var key = dataId ?? "";
        if (!IgnoredSystemDialogs.Add(key)) return;
        Diag.Log($"story: dialog ignored system data='{key}'");
    }

    private static string SafeCharacterId(CharacterDefinitionId id)
    {
        try { return id.characterId ?? ""; } catch { return ""; }
    }

    private static void CopyTokens(
        Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData>? source,
        List<KeyValuePair<string, string>> target)
    {
        if (source is null) return;
        for (var i = 0; i < source.Count; i++)
        {
            var token = source[i];
            target.Add(new KeyValuePair<string, string>(token.token ?? "", token.newString ?? ""));
        }
    }

    // ------------------------------------------------------------------ dialogue flush (host)

    private static void FlushDialogs(Session session)
    {
        if (!_isHost || DialogOut.Count == 0) return;
        var effect = DialogOut[0];
        DialogOut.RemoveAt(0);
        effect.Seq = ++_effectSeq;
        try
        {
            var frame = Frame(StoryWire.MsgDialog, StoryWire.BuildDialogBody(effect));
            SendToPeers(session, frame, onlyPeer: 0);
            _effectsSent++;
            var extra = effect.Op == StoryWire.OpChoice
                ? $"index={effect.ChoiceIndex}"
                : $"data='{effect.DataId}' char='{effect.CharId}' tokens={effect.Tokens.Count}";
            Diag.Log($"story: dialog out seq={effect.Seq} op={OpName(effect.Op)} box={effect.HostBoxId} {extra}");
        }
        catch (Exception ex)
        {
            RateLimitedError("dialog send", ex);
        }
    }

    private static string OpName(byte op) => op switch
    {
        StoryWire.OpShow => "show",
        StoryWire.OpLine => "line",
        StoryWire.OpClose => "close",
        StoryWire.OpChoice => "choice",
        _ => "?"
    };

    // ------------------------------------------------------------------ dialogue apply (peer)

    private static void ApplyDialog(StoryWire.DialogEffect effect)
    {
        if (LastDialogSeq.TryGetValue(effect.HostBoxId, out var last) && !StoryWire.IsNewer(effect.Seq, last))
            return;

        if (effect.Op != StoryWire.OpClose && effect.SceneHash != 0 && effect.SceneHash != _sceneHash)
        {
            Diag.Log($"story: dialog stale scene seq={effect.Seq} scene={effect.SceneHash}");
            _dropped++;
            return;
        }

        LastDialogSeq[effect.HostBoxId] = effect.Seq;
        switch (effect.Op)
        {
            case StoryWire.OpShow: ApplyShow(effect); break;
            case StoryWire.OpLine: ApplyLine(effect); break;
            case StoryWire.OpClose: ApplyClose(effect); break;
            case StoryWire.OpChoice: ApplyChoice(effect); break;
        }
    }

    private static void ApplyShow(StoryWire.DialogEffect effect)
    {
        if (!TryResolveDialogData(effect.DataId, out var data)) return;
        var manager = Manager<NewDialogManager>.Instance;
        if (manager is null) return;

        if (MirrorByData.TryGetValue(effect.DataId, out var existing) && IsBoxOpen(manager, existing))
        {
            MirrorByHost[effect.HostBoxId] = existing;
            Diag.Log($"story: dialog coalesced op=show box={effect.HostBoxId} data='{effect.DataId}'");
            return;
        }

        var peerBox = PickBoxId(manager, effect.HostBoxId);
        _applyingRemote = true;
        try
        {
            var box = manager.ShowDialog(peerBox, data, DialogBoxSettings.Default, null,
                ToIl2CppTokens(effect.Tokens));
            if (box is null)
            {
                Diag.Log($"story: dialog apply failed op=show data='{effect.DataId}' error=null result");
                return;
            }

            MirrorByData[effect.DataId] = peerBox;
            MirrorByHost[effect.HostBoxId] = peerBox;
            ClosedBoxes.Remove(peerBox);
            Diag.Log($"story: dialog in seq={effect.Seq} op=show box={effect.HostBoxId} " +
                     $"peerBox={peerBox} data='{effect.DataId}'");
        }
        catch (Exception ex)
        {
            _misses++;
            Diag.Log($"story: dialog apply failed op=show data='{effect.DataId}' error={Diag.Describe(ex)}");
        }
        finally
        {
            _applyingRemote = false;
        }
    }

    private static void ApplyLine(StoryWire.DialogEffect effect)
    {
        var manager = Manager<NewDialogManager>.Instance;
        if (manager is null) return;
        if (!MirrorByHost.TryGetValue(effect.HostBoxId, out var peerBox))
        {
            ApplyShow(effect);
            return;
        }

        var box = manager.GetDialogBoxById(peerBox);
        if (box is null)
        {
            MirrorByHost.Remove(effect.HostBoxId);
            RemoveMirrorData(peerBox);
            ApplyShow(effect);
            return;
        }

        if (!TryResolveDialogData(effect.DataId, out var data)) return;
        _applyingRemote = true;
        try
        {
            box.PlayDialog(data, null, DialogBoxSettings.Default, ToIl2CppTokens(effect.Tokens));
            Diag.Log($"story: dialog in seq={effect.Seq} op=line box={effect.HostBoxId} " +
                     $"peerBox={peerBox} data='{effect.DataId}'");
        }
        catch (Exception ex)
        {
            Diag.Log($"story: dialog apply failed op=line data='{effect.DataId}' error={Diag.Describe(ex)}");
        }
        finally
        {
            _applyingRemote = false;
        }
    }

    private static void ApplyClose(StoryWire.DialogEffect effect)
    {
        if (!MirrorByHost.TryGetValue(effect.HostBoxId, out var peerBox)) return;
        _applyingRemote = true;
        try
        {
            Manager<NewDialogManager>.Instance?.CloseDialog(peerBox);
            Diag.Log($"story: dialog in seq={effect.Seq} op=close box={effect.HostBoxId} peerBox={peerBox}");
        }
        catch (Exception ex)
        {
            Diag.Log($"story: dialog apply failed op=close error={Diag.Describe(ex)}");
        }
        finally
        {
            _applyingRemote = false;
        }

        MirrorByHost.Remove(effect.HostBoxId);
        RemoveMirrorData(peerBox);
        LastDialogSeq.Remove(effect.HostBoxId);
    }

    private static void ApplyChoice(StoryWire.DialogEffect effect)
    {
        var manager = Manager<NewDialogManager>.Instance;
        if (manager is null) return;
        if (!MirrorByHost.TryGetValue(effect.HostBoxId, out var peerBox)) return;
        var box = manager.GetDialogBoxById(peerBox);
        if (box is null) return;

        _applyingRemote = true;
        try
        {
            if (!box.HasChoice)
            {
                Diag.Log($"story: dialog choice miss seq={effect.Seq} box={effect.HostBoxId} index={effect.ChoiceIndex}");
                manager.CloseDialog(peerBox);
                MirrorByHost.Remove(effect.HostBoxId);
                RemoveMirrorData(peerBox);
                return;
            }

            box.SelectChoice(effect.ChoiceIndex);
            Diag.Log($"story: dialog in seq={effect.Seq} op=choice box={effect.HostBoxId} " +
                     $"peerBox={peerBox} index={effect.ChoiceIndex}");
        }
        catch (Exception ex)
        {
            Diag.Log($"story: dialog apply failed op=choice error={Diag.Describe(ex)}");
        }
        finally
        {
            _applyingRemote = false;
        }
    }

    private static void RemoveMirrorData(int peerBox)
    {
        var remove = new List<string>();
        foreach (var pair in MirrorByData)
        {
            if (pair.Value == peerBox) remove.Add(pair.Key);
        }

        for (var i = 0; i < remove.Count; i++) MirrorByData.Remove(remove[i]);
    }

    private static bool IsBoxOpen(NewDialogManager manager, int boxId)
    {
        try { return manager.IsDialogBoxOpened(boxId); }
        catch { return false; }
    }

    private static int PickBoxId(NewDialogManager manager, uint hostBoxId)
    {
        var host = unchecked((int)hostBoxId);
        if (host > 0 && !IsBoxOpen(manager, host)) return host;

        var baseId = (int)(MirrorIdBase | (hostBoxId & 0x3FFFFFFFu));
        for (var i = 0; i < 64; i++)
        {
            var candidate = baseId + i;
            if (candidate <= 0) continue;
            if (IsBoxOpen(manager, candidate)) continue;
            Diag.Log($"story: dialog remap host={host} peer={candidate}");
            return candidate;
        }

        return host > 0 ? host : 1;
    }

    private static Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData> ToIl2CppTokens(
        List<KeyValuePair<string, string>> tokens)
    {
        var list = new Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData>();
        for (var i = 0; i < tokens.Count; i++)
            list.Add(new DialogTokenReplaceData(tokens[i].Key, tokens[i].Value));
        return list;
    }

    private static bool TryResolveDialogData(string uniqueId, out DialogBoxData? data)
    {
        data = null;
        if (string.IsNullOrEmpty(uniqueId)) return false;
        try
        {
            if (_dialogDataCache is null) RebuildDialogData();
            if (_dialogDataCache is not null && _dialogDataCache.TryGetValue(uniqueId, out var found))
            {
                data = found;
                return true;
            }

            // A late-loaded addressable is the common miss: rebuild once before giving up.
            RebuildDialogData();
            if (_dialogDataCache is not null && _dialogDataCache.TryGetValue(uniqueId, out found))
            {
                data = found;
                return true;
            }
        }
        catch (Exception ex)
        {
            RateLimitedError("dialog asset", ex);
        }

        _misses++;
        Diag.Log($"story: dialog miss data='{uniqueId}'");
        return false;
    }

    private static void RebuildDialogData()
    {
        // The interop build exposes only the non-generic Resources.FindObjectsOfTypeAll.
        var assets = Resources.FindObjectsOfTypeAll(
            Il2CppInterop.Runtime.Il2CppType.Of<DialogBoxData>());
        var map = new Dictionary<string, DialogBoxData>(assets.Length, StringComparer.Ordinal);
        for (var i = 0; i < assets.Length; i++)
        {
            var asset = assets[i]?.TryCast<DialogBoxData>();
            if (asset is null) continue;
            var id = asset.uniqueId;
            if (string.IsNullOrEmpty(id) || map.ContainsKey(id)) continue;
            map.Add(id, asset);
        }

        _dialogDataCache = map;
    }

    // ------------------------------------------------------------------ chest loot

    /// <summary>
    /// Host capture: after LootTrigger.OnLootSuccess granted the concrete list, mirror exactly that
    /// list to peers. The list is the authority's roll, not a re-roll on the peer.
    /// </summary>
    public static void CaptureLoot(LootTrigger? trigger)
    {
        try
        {
            if (!CanCapture || trigger is null) return;
            var loots = trigger.lootsToGive;
            if (loots is null || loots.Count == 0) return;

            var effect = new StoryWire.LootEffect
            {
                SceneHash = _sceneHash,
                ChestKey = ObjectKey(trigger),
                CharId = SafeUserCharacter(trigger)
            };

            for (var i = 0; i < loots.Count; i++)
            {
                var grant = DescribeLoot(loots[i]);
                if (grant.HasValue) effect.Grants.Add(grant.Value);
            }

            if (effect.Grants.Count == 0) return;
            LootOut.Add(effect);
        }
        catch (Exception ex)
        {
            RateLimitedError("capture loot", ex);
        }
    }

    private static StoryWire.LootGrant? DescribeLoot(Loot? loot)
    {
        if (loot is null) return null;
        try
        {
            var timeRune = loot.TryCast<TimeRuneLoot>();
            if (timeRune is not null)
                return Grant(StoryWire.LootTimeRune, timeRune.inventoryItemReference.itemGuid, timeRune.quantity);

            var item = loot.TryCast<InventoryItemLoot>();
            if (item is not null)
                return Grant(StoryWire.LootItem, item.inventoryItemReference.itemGuid, item.quantity);

            var currency = loot.TryCast<CurrencyLoot>();
            if (currency is not null)
                return Grant(StoryWire.LootCurrency, currency.currency.guid, currency.quantity);

            var move = loot.TryCast<CombatMoveLoot>();
            if (move?.combatMove is not null)
                return Grant(StoryWire.LootCombatMove, move.combatMove.combatMoveId, 0);

            var conch = loot.TryCast<ConchLoot>();
            if (conch?.conchId is not null)
                return Grant(StoryWire.LootConch, conch.conchId.guid, 0);

            if (loot.TryCast<NoLoot>() is not null)
                return Grant(StoryWire.LootNone, "", 0);
        }
        catch (Exception ex)
        {
            RateLimitedError("describe loot", ex);
        }

        _lootUnsupported++;
        return null;
    }

    private static StoryWire.LootGrant Grant(byte kind, string? id, int quantity) => new()
    {
        Kind = kind,
        Id = id ?? "",
        Quantity = quantity
    };

    private static string SafeUserCharacter(InteractiveObject obj)
    {
        try { return obj.currentUser?.characterDefinitionId.characterId ?? ""; }
        catch { return ""; }
    }

    private static void FlushLoot(Session session)
    {
        if (!_isHost || LootOut.Count == 0) return;
        while (LootOut.Count > 0)
        {
            var effect = LootOut[0];
            LootOut.RemoveAt(0);
            effect.Seq = ++_lootSeq;
            try
            {
                var frame = Frame(StoryWire.MsgLoot, StoryWire.BuildLootBody(effect));
                SendToPeers(session, frame, onlyPeer: 0);
                _lootSent += effect.Grants.Count;
                Diag.Log($"story: loot out seq={effect.Seq} chest='{effect.ChestKey}' grants={effect.Grants.Count}");
            }
            catch (Exception ex)
            {
                RateLimitedError("loot send", ex);
            }
        }
    }

    private static void ApplyLoot(StoryWire.LootEffect effect)
    {
        if (!StoryWire.IsNewer(effect.Seq, _lastLootSeq)) return;
        _lastLootSeq = effect.Seq;

        var character = new CharacterDefinitionId(effect.CharId ?? "");
        var applied = 0;
        for (var i = 0; i < effect.Grants.Count; i++)
        {
            if (ApplyGrant(effect.Grants[i], character)) applied++;
        }

        _lootApplied += applied;
        // Mark the matching chest in the peer's scene as looted so chest state stays in sync.
        try
        {
            var chests = UnityEngine.Object.FindObjectsOfType<LootTrigger>();
            for (var i = 0; i < chests.Length; i++)
            {
                var c = chests[i];
                if (c is null) continue;
                if (!string.Equals(ObjectKey(c), effect.ChestKey, StringComparison.Ordinal)) continue;
                c.isLooted = true;
                break;
            }
        }
        catch { }
        Diag.Log($"story: loot in seq={effect.Seq} chest='{effect.ChestKey}' grants={effect.Grants.Count} applied={applied}");
        LogChestsAndLevers();
    }

    /// <summary>
    /// Peers reconstruct the authority's concrete Loot object and call the game's own
    /// Loot.GiveLoot(character, showNotification:false). That is the grant path; it never calls the
    /// chest's OnLootSuccess, so the host interaction cannot run twice.
    /// </summary>
    private static bool ApplyGrant(StoryWire.LootGrant grant, CharacterDefinitionId character)
    {
        try
        {
            switch (grant.Kind)
            {
                case StoryWire.LootItem:
                    var item = new InventoryItemLoot
                    {
                        inventoryItemReference = new InventoryItemReference(grant.Id),
                        quantity = grant.Quantity
                    };
                    item.GiveLoot(character, false);
                    return true;

                case StoryWire.LootTimeRune:
                    var rune = new TimeRuneLoot
                    {
                        inventoryItemReference = new InventoryItemReference(grant.Id),
                        quantity = grant.Quantity
                    };
                    rune.GiveLoot(character, false);
                    return true;

                case StoryWire.LootCurrency:
                    var currency = new CurrencyLoot
                    {
                        currency = new CurrencyReference(grant.Id),
                        quantity = grant.Quantity
                    };
                    currency.GiveLoot(character, false);
                    return true;

                case StoryWire.LootCombatMove:
                    var move = FindCombatMove(grant.Id);
                    if (move is null) break;
                    var moveLoot = new CombatMoveLoot { combatMove = move };
                    moveLoot.GiveLoot(character, false);
                    return true;

                case StoryWire.LootConch:
                    var conch = FindConch(grant.Id);
                    if (conch is null) break;
                    var conchLoot = new ConchLoot { conchId = conch };
                    conchLoot.GiveLoot(character, false);
                    return true;

                case StoryWire.LootNone:
                    return true;
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"story: loot apply failed kind={grant.Kind} id='{grant.Id}': {Diag.Describe(ex)}");
            return false;
        }

        _lootUnsupported++;
        Diag.Log($"story: loot unsupported kind={grant.Kind} id='{grant.Id}'");
        return false;
    }

    private static PlayerCombatMoveDefinition? FindCombatMove(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (_combatMoveCache is null)
        {
            var found = Resources.FindObjectsOfTypeAll(
                Il2CppInterop.Runtime.Il2CppType.Of<PlayerCombatMoveDefinition>());
            var list = new List<PlayerCombatMoveDefinition>(found.Length);
            for (var i = 0; i < found.Length; i++)
            {
                var move = found[i]?.TryCast<PlayerCombatMoveDefinition>();
                if (move is not null) list.Add(move);
            }

            _combatMoveCache = list.ToArray();
        }

        var all = _combatMoveCache;
        for (var i = 0; i < all.Length; i++)
        {
            try { if (all[i] is not null && all[i].combatMoveId == id) return all[i]; } catch { }
        }

        return null;
    }

    private static ConchId? FindConch(string guid)
    {
        if (string.IsNullOrEmpty(guid)) return null;
        if (_conchCache is null)
        {
            var found = Resources.FindObjectsOfTypeAll(
                Il2CppInterop.Runtime.Il2CppType.Of<ConchId>());
            var list = new List<ConchId>(found.Length);
            for (var i = 0; i < found.Length; i++)
            {
                var conch = found[i]?.TryCast<ConchId>();
                if (conch is not null) list.Add(conch);
            }

            _conchCache = list.ToArray();
        }

        var all = _conchCache;
        for (var i = 0; i < all.Length; i++)
        {
            try { if (all[i] is not null && all[i].guid == guid) return all[i]; } catch { }
        }

        return null;
    }

    // ------------------------------------------------------------------ capture hooks

    public static void OnGpiChanged(string gpiId)
    {
        if (_applyingRemote) return;
        _gpiDirty = true;
        if (_isHost) RateLimitedLog(GpiLogAt, gpiId ?? "", 2.0, $"story: gpi changed id='{gpiId}'");
    }

    public static void OnGpiSaved()
    {
        if (_applyingRemote) return;
        _gpiDirty = true;
    }

    public static void OnBlackboardChanged(string guid)
    {
        if (_applyingRemote) return;
        _bbDirty = true;
        if (_isHost) RateLimitedLog(GpiLogAt, "bb:" + (guid ?? ""), 2.0, $"story: bb changed id='{guid}'");
    }

    public static void OnInteractionDone(InteractiveObject? obj)
    {
        if (obj is null) return;
        try
        {
            var key = ObjectKey(obj);
            var now = Session.Now();
            if (InteractionLogAt.TryGetValue(key, out var at) && now - at < InteractionDoneDedupe) return;
            InteractionLogAt[key] = now;

            if (!_isHost || _applyingRemote || _session is null) return;

            // Force the owner's state into the manager now instead of waiting for a savepoint.
            var gpiState = obj.GetComponent<GPIState>();
            if (gpiState is not null)
            {
                var owner = gpiState.gpiStateOwner;
                if (owner is null) owner = obj.TryCast<IGPIStateOwner>();
                if (owner is not null) GPIStateExtensions.SaveGPIState(owner);
            }
            else
            {
                var self = obj.TryCast<IGPIStateOwner>();
                if (self is not null) GPIStateExtensions.SaveGPIState(self);
            }

            _gpiDirty = true;
            var type = SafeTypeName(obj);
            Diag.Log($"story: interaction done obj={type}:{key} user='{SafeUserCharacter(obj)}'");
        }
        catch (Exception ex)
        {
            RateLimitedError("interaction done", ex);
        }
    }

    // ------------------------------------------------------------------ suppression

    public static bool ShouldSuppress(InteractiveObject? obj)
    {
        try
        {
            if (obj is null || _isHost || _applyingRemote || _session is null) return false;
            if (!SameSceneAsHost()) return false;
            if (!IsStoryObject(obj)) return false;
            LogSuppressed(obj);
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("suppress", ex);
            return false;
        }
    }

    public static bool ShouldSuppressCoop(CoopInteractionHandler? handler)
    {
        try
        {
            if (handler is null || _isHost || _applyingRemote || _session is null) return false;
            if (!SameSceneAsHost()) return false;
            var go = handler.gameObject;
            if (go.GetComponent<GPIState>() is null && go.GetComponent<PressurePlate>() is null &&
                go.GetComponent<Lever>() is null && go.GetComponent<LootTrigger>() is null)
                return false;
            LogSuppressed(go.name);
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("suppress coop", ex);
            return false;
        }
    }

    public static bool ShouldSuppressPlate(PressurePlate? plate)
    {
        try
        {
            if (plate is null || _isHost || _applyingRemote || _session is null) return false;
            if (!SameSceneAsHost()) return false;
            LogSuppressed(plate.name);
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("suppress plate", ex);
            return false;
        }
    }

    private static bool IsStoryObject(InteractiveObject obj)
    {
        return obj.TryCast<LootTrigger>() is not null ||
               obj.TryCast<Lever>() is not null ||
               obj.TryCast<PlayerInteractionTrigger>() is not null ||
               obj.TryCast<MultiKeyLock>() is not null ||
               obj.TryCast<PressurePlate>() is not null ||
               obj.GetComponent<GPIState>() is not null;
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
            var same = peer.SceneHash != 0 && peer.SceneHash == _sceneHash;
            if (!same && !_suppressionOffLogged)
            {
                _suppressionOffLogged = true;
                Diag.Log("story: suppression off scene mismatch");
            }
            else if (same)
            {
                _suppressionOffLogged = false;
            }

            return same;
        }

        return false;
    }

    private static void LogSuppressed(InteractiveObject obj)
    {
        _suppressed++;
        var key = ObjectKey(obj);
        RateLimitedLog(SuppressLogAt, key, 2.0,
            $"story: suppressed interact obj={SafeTypeName(obj)}:{key} user='{SafeUserCharacter(obj)}'");
    }

    private static void LogSuppressed(string label)
    {
        _suppressed++;
        RateLimitedLog(SuppressLogAt, "coop:" + label, 2.0, $"story: suppressed interact obj=Coop:{label} user=''");
    }

    // ------------------------------------------------------------------ status / helpers

    private static string StatusLine()
    {
        var canon = ComputeCanonical();
        return $"story: status role={(_isHost ? "host" : "peer")} seq={_snapshotSeq}:{_effectSeq} " +
               $"snapshots={_snapshotsSent} effects={_effectsSent} applied={_appliedSnapshots} " +
               $"dropped={_dropped} suppressed={_suppressed} misses={_misses} " +
               $"unsupported={canon.Unsupported} diff={_diff} " +
               $"state={StoryWire.Hex64(canon.Gpi)}:{StoryWire.Hex64(canon.Bb)} " +
               $"lootOut={_lootSent} lootIn={_lootApplied} lootUnsupported={_lootUnsupported}";
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string SafeTypeName(Component component)
    {
        try
        {
            var name = component.GetIl2CppType()?.Name ?? component.GetType().Name;
            var dot = name.LastIndexOf('.');
            return dot >= 0 ? name.Substring(dot + 1) : name;
        }
        catch
        {
            return component.GetType().Name;
        }
    }

    private static string ObjectKey(Component component)
    {
        try
        {
            var unique = component.GetComponent<UniqueID>();
            if (unique is not null && !string.IsNullOrEmpty(unique.guid)) return unique.guid;
        }
        catch { }

        try
        {
            var chest = component.TryCast<Chest>();
            if (chest?.uniqueID is not null && !string.IsNullOrEmpty(chest.uniqueID.guid))
                return chest.uniqueID.guid;
        }
        catch { }

        try
        {
            var gpi = component.GetComponent<GPIState>();
            if (gpi?.uniqueId is not null && !string.IsNullOrEmpty(gpi.uniqueId.guid))
                return gpi.uniqueId.guid;
        }
        catch { }

        try { return component.GetInstanceID().ToString(Invariant); }
        catch { return "?"; }
    }

    private static void RateLimitedError(string where, Exception ex)
    {
        var now = Session.Now();
        if (now < _nextErrorLog) return;
        _nextErrorLog = now + ErrorLogInterval;
        Diag.Log($"story: {where} failed: {Diag.Describe(ex)}");
    }

    private static void RateLimitedLog(Dictionary<string, double> map, string key, double interval, string message)
    {
        var now = Session.Now();
        if (map.TryGetValue(key, out var at) && now - at < interval) return;
        map[key] = now;
        Diag.Log(message);
    }
}

// ---------------------------------------------------------------------- Harmony patches

[HarmonyPatch(typeof(GPIStateManager), nameof(GPIStateManager.UpdateState))]
internal static class StoryGpiUpdatePatch
{
    [HarmonyPostfix]
    private static void Postfix(string gpiId)
    {
        try { StorySync.OnGpiChanged(gpiId); }
        catch (Exception ex) { Diag.Log("story: gpi patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(GPIState), nameof(GPIState.SaveGPIState))]
internal static class StoryGpiSavePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        try { StorySync.OnGpiSaved(); }
        catch (Exception ex) { Diag.Log("story: gpi save patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(BlackboardManager), nameof(BlackboardManager.SetBlackboardValue), new[] { typeof(string), typeof(int) })]
internal static class StoryBlackboardPatch
{
    [HarmonyPostfix]
    private static void Postfix(string guid)
    {
        try { StorySync.OnBlackboardChanged(guid); }
        catch (Exception ex) { Diag.Log("story: blackboard patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(InteractiveObject), nameof(InteractiveObject.OnInteractionDone))]
internal static class StoryInteractionDonePatch
{
    [HarmonyPostfix]
    private static void Postfix(InteractiveObject __instance)
    {
        try { StorySync.OnInteractionDone(__instance); }
        catch (Exception ex) { Diag.Log("story: interaction patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(LootTrigger), nameof(LootTrigger.OnInteractionDone))]
internal static class StoryLootInteractionDonePatch
{
    [HarmonyPostfix]
    private static void Postfix(LootTrigger __instance)
    {
        try { StorySync.OnInteractionDone(__instance); }
        catch (Exception ex) { Diag.Log("story: loot interaction patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(Lever), nameof(Lever.OnInteractionDone))]
internal static class StoryLeverInteractionDonePatch
{
    [HarmonyPostfix]
    private static void Postfix(Lever __instance)
    {
        try { StorySync.OnInteractionDone(__instance); }
        catch (Exception ex) { Diag.Log("story: lever interaction patch failed: " + Diag.Describe(ex)); }
    }
}

/// <summary>
/// Loot grant capture. Chest overrides OnLootSuccess, so patch both slots; the base postfix skips
/// Chest instances so a Chest -> base call cannot enqueue the same grant twice.
/// </summary>
[HarmonyPatch(typeof(LootTrigger), nameof(LootTrigger.OnLootSuccess), new[] { typeof(Rewired.Player) })]
internal static class StoryLootSuccessPatch
{
    [HarmonyPostfix]
    private static void Postfix(LootTrigger __instance)
    {
        try
        {
            if (__instance.TryCast<Chest>() is not null) return;
            StorySync.CaptureLoot(__instance);
        }
        catch (Exception ex) { Diag.Log("story: loot patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(Chest), nameof(Chest.OnLootSuccess), new[] { typeof(Rewired.Player) })]
internal static class StoryChestLootSuccessPatch
{
    [HarmonyPostfix]
    private static void Postfix(Chest __instance)
    {
        try { StorySync.CaptureLoot(__instance); }
        catch (Exception ex) { Diag.Log("story: chest loot patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(NewDialogManager), nameof(NewDialogManager.ShowDialog), new[]
{
    typeof(int), typeof(DialogBoxData), typeof(DialogBoxSettings), typeof(IDialogCharacter),
    typeof(Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData>)
})]
internal static class StoryDialogShowPatch
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        try { StorySync.BeginShowDialog(); }
        catch (Exception ex) { Diag.Log("story: show prefix failed: " + Diag.Describe(ex)); }
    }

    [HarmonyPostfix]
    private static void Postfix(
        NewDialogBox __result,
        Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData> dialogTokenReplaceDatas)
    {
        try { StorySync.CaptureShow(__result, dialogTokenReplaceDatas); }
        catch (Exception ex) { Diag.Log("story: show patch failed: " + Diag.Describe(ex)); }
        finally { StorySync.EndShowDialog(); }
    }
}

[HarmonyPatch(typeof(NewDialogManager), nameof(NewDialogManager.ShowDialog), new[]
{
    typeof(int), typeof(NewDialogBox), typeof(DialogBoxData), typeof(DialogBoxSettings),
    typeof(IDialogCharacter), typeof(Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData>)
})]
internal static class StoryDialogShowInstancePatch
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        try { StorySync.BeginShowDialog(); }
        catch (Exception ex) { Diag.Log("story: show prefix failed: " + Diag.Describe(ex)); }
    }

    [HarmonyPostfix]
    private static void Postfix(
        NewDialogBox __result,
        Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData> dialogTokenReplaceDatas)
    {
        try { StorySync.CaptureShow(__result, dialogTokenReplaceDatas); }
        catch (Exception ex) { Diag.Log("story: show patch failed: " + Diag.Describe(ex)); }
        finally { StorySync.EndShowDialog(); }
    }
}

[HarmonyPatch(typeof(NewDialogBox), nameof(NewDialogBox.PlayDialog), new[]
{
    typeof(DialogBoxData), typeof(IDialogCharacter), typeof(DialogBoxSettings),
    typeof(Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData>)
})]
internal static class StoryDialogPlayPatch
{
    [HarmonyPostfix]
    private static void Postfix(
        NewDialogBox __instance, DialogBoxData dialogBoxData, IDialogCharacter linkedCharacter,
        DialogBoxSettings dialogBoxSettings,
        Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData> dialogTokenReplaceDatas)
    {
        try { StorySync.CaptureLine(__instance, dialogBoxData, dialogTokenReplaceDatas); }
        catch (Exception ex) { Diag.Log("story: play patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(NewDialogBox), nameof(NewDialogBox.PlayDialog), new[]
{
    typeof(DialogBoxData), typeof(IDialogCharacter), typeof(DialogBoxSettings),
    typeof(Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData>)
})]
internal static class StoryDialogPlaySimplePatch
{
    [HarmonyPostfix]
    private static void Postfix(
        NewDialogBox __instance, DialogBoxData dialogBoxData, IDialogCharacter linkedCharacter,
        DialogBoxSettings dialogBoxSettings,
        Il2CppSystem.Collections.Generic.List<DialogTokenReplaceData> dialogTokenReplaceDatas)
    {
        try { StorySync.CaptureLine(__instance, dialogBoxData, dialogTokenReplaceDatas); }
        catch (Exception ex) { Diag.Log("story: play patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(NewDialogBox), nameof(NewDialogBox.CloseDialogBox))]
internal static class StoryDialogBoxClosePatch
{
    [HarmonyPrefix]
    private static void Prefix(NewDialogBox __instance)
    {
        try
        {
            var id = 0;
            try { id = __instance.DialogBoxId; } catch { }
            StorySync.CaptureClose(id);
        }
        catch (Exception ex) { Diag.Log("story: close patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(NewDialogManager), nameof(NewDialogManager.CloseDialog), new[] { typeof(int) })]
internal static class StoryDialogClosePatch
{
    [HarmonyPrefix]
    private static void Prefix(int dialogBoxId)
    {
        try { StorySync.CaptureClose(dialogBoxId); }
        catch (Exception ex) { Diag.Log("story: close patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(NewDialogBox), nameof(NewDialogBox.SelectChoice), new[] { typeof(int) })]
internal static class StoryDialogChoicePatch
{
    [HarmonyPostfix]
    private static void Postfix(NewDialogBox __instance, int index)
    {
        try
        {
            var id = 0;
            try { id = __instance.DialogBoxId; } catch { }
            StorySync.CaptureChoice(id, index);
        }
        catch (Exception ex) { Diag.Log("story: choice patch failed: " + Diag.Describe(ex)); }
    }
}

[HarmonyPatch(typeof(InteractiveObject), nameof(InteractiveObject.TriggerInteraction))]
internal static class StorySuppressInteractionPatch
{
    [HarmonyPrefix]
    private static bool Prefix(InteractiveObject __instance)
    {
        try { return !StorySync.ShouldSuppress(__instance); }
        catch (Exception ex)
        {
            Diag.Log("story: suppress patch failed: " + Diag.Describe(ex));
            return true;
        }
    }
}

[HarmonyPatch(typeof(CoopInteractionHandler), nameof(CoopInteractionHandler.OnUserInteraction))]
internal static class StorySuppressCoopPatch
{
    [HarmonyPrefix]
    private static bool Prefix(CoopInteractionHandler __instance)
    {
        try { return !StorySync.ShouldSuppressCoop(__instance); }
        catch (Exception ex)
        {
            Diag.Log("story: suppress coop patch failed: " + Diag.Describe(ex));
            return true;
        }
    }
}

[HarmonyPatch(typeof(PressurePlate), nameof(PressurePlate.TriggerMultiplayerInteraction))]
internal static class StorySuppressPlatePatch
{
    [HarmonyPrefix]
    private static bool Prefix(PressurePlate __instance)
    {
        try { return !StorySync.ShouldSuppressPlate(__instance); }
        catch (Exception ex)
        {
            Diag.Log("story: suppress plate patch failed: " + Diag.Describe(ex));
            return true;
        }
    }
}
#endif
