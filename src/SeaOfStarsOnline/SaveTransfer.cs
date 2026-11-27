using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
#if !SOSO_TESTS
using System.Threading.Tasks;
using HarmonyLib;
using SeaOfStarsOnline.Net;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;
#endif

namespace SeaOfStarsOnline;

/// <summary>
/// Pure half of the S5 save-transfer layer: wire encoding, the chunked blob assembler, the on-disk
/// blob envelope (7-bit length prefix + UTF-8 JsonUtility JSON) and the version/title gates. No Unity,
/// no BepInEx, so <c>tools/SaveTransfer.Tests</c> compiles this same file with <c>SOSO_TESTS</c>.
///
/// Wire contract (docs/slice-s5-transitions.md §4.5-4.7), reliable control channel 1:
///   56 save request  peer -> host
///   57 save chunk    host -> peer, chunked
///   58 save ack      both directions (host answers a request; peer answers a blob)
/// 52..55 belong to LevelTravel.
/// </summary>
internal static class SaveWire
{
    public const byte MsgSaveRequest = 56;
    public const byte MsgSaveChunk = 57;
    public const byte MsgSaveAck = 58;

    /// <summary>Message types this file owns. 52..55 (travel) belong to LevelTravel.</summary>
    public static bool Handles(byte type) => type >= MsgSaveRequest && type <= MsgSaveAck;

    public const int MaxFrameBody = 59900;                        // 60000 datagram cap - 3-byte frame
    // The contract lists seven chunk-header fields (u32 seq, u32 version, u32 reserved, u64 wire,
    // u32 total, u16 part, u16 parts) and calls it "24-byte header", but that field list sums to 28.
    // The field list is what both ends must agree on, so this implementation uses 28 and the chunk
    // payload is 59900 - 28 = 59872. (The doc's 59876 = 59900 - 24 would only be right without the
    // reserved word.)
    public const int ChunkHeaderSize = 28;
    public const int ChunkSize = MaxFrameBody - ChunkHeaderSize;  // 59872
    public const int MaxBlobBytes = 4 * 1024 * 1024;
    public const int MaxParts = 128;                              // 4 MiB / 59872 = 71
    public const int MaxSceneBytes = 240;
    public const int MaxDetailBytes = 240;
    public const double AssemblyTimeoutSeconds = 15.0;

    public const byte StatusApplied = 0;
    public const byte StatusAlready = 1;
    public const byte StatusHashMismatch = 2;
    public const byte StatusTooBig = 3;
    public const byte StatusVersionMismatch = 4;
    public const byte StatusRefused = 5;
    public const byte StatusApplyFailed = 6;

    public const byte ReasonJoin = 0;
    public const byte ReasonResync = 1;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string Hex64(ulong value) => StoryWire.Hex64(value);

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

    private static void WriteSized(BinaryWriter w, string? value, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? "");
        if (bytes.Length > maxBytes)
            throw new InvalidDataException($"string too long ({bytes.Length} > {maxBytes})");
        if (bytes.Length > ushort.MaxValue)
            throw new InvalidDataException($"string too long ({bytes.Length})");
        w.Write((ushort)bytes.Length);
        w.Write(bytes);
    }

    private static string ReadSized(BinaryReader r, int maxBytes)
    {
        var length = r.ReadUInt16();
        if (length > maxBytes)
            throw new InvalidDataException($"string length {length} exceeds {maxBytes}");
        var bytes = r.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    // ------------------------------------------------------------------ request (56)

    public struct SaveRequest
    {
        public uint KnownSaveSeq;
        public byte Reason;
        public string SceneName;
    }

    public static byte[] BuildRequestBody(uint knownSaveSeq, byte reason, string? sceneName)
    {
        using var ms = new MemoryStream(32);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(knownSaveSeq);
        w.Write(reason);
        WriteSized(w, sceneName, MaxSceneBytes);
        return ms.ToArray();
    }

    public static SaveRequest ReadRequestBody(BinaryReader r)
    {
        var request = new SaveRequest
        {
            KnownSaveSeq = r.ReadUInt32(),
            Reason = r.ReadByte()
        };
        if (request.Reason > ReasonResync)
            throw new InvalidDataException($"bad save request reason {request.Reason}");
        request.SceneName = ReadSized(r, MaxSceneBytes);
        return request;
    }

    // ------------------------------------------------------------------ chunk (57)

    public struct SaveChunkHeader
    {
        public uint Seq;
        public uint SaveVersion;
        public uint Reserved;
        public ulong Wire;
        public int TotalBytes;
        public int Part;
        public int Parts;
    }

    public static void WriteChunkHeader(byte[] buffer, int offset, in SaveChunkHeader h)
    {
        WriteU32(buffer, offset, h.Seq);                            offset += 4;
        WriteU32(buffer, offset, h.SaveVersion);                    offset += 4;
        WriteU32(buffer, offset, h.Reserved);                       offset += 4;
        WriteU64(buffer, offset, h.Wire);                           offset += 8;
        WriteU32(buffer, offset, unchecked((uint)h.TotalBytes));    offset += 4;
        WriteU16(buffer, offset, unchecked((ushort)h.Part));        offset += 2;
        WriteU16(buffer, offset, unchecked((ushort)h.Parts));
    }

    public static SaveChunkHeader ReadChunkHeader(BinaryReader r)
    {
        var seq = r.ReadUInt32();
        var version = r.ReadUInt32();
        var reserved = r.ReadUInt32();
        var wire = r.ReadUInt64();
        var total = r.ReadUInt32();
        if (total > int.MaxValue) throw new InvalidDataException($"save size {total} too large");
        var part = r.ReadUInt16();
        var parts = r.ReadUInt16();
        return new SaveChunkHeader
        {
            Seq = seq,
            SaveVersion = version,
            Reserved = reserved,
            Wire = wire,
            TotalBytes = (int)total,
            Part = part,
            Parts = parts
        };
    }

    // ------------------------------------------------------------------ ack (58)

    public static byte[] BuildAckBody(uint saveSeq, byte status, string? detail)
    {
        if (status > StatusApplyFailed) throw new InvalidDataException($"bad ack status {status}");
        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(saveSeq);
        w.Write(status);
        WriteSized(w, detail, MaxDetailBytes);
        return ms.ToArray();
    }

    public static void ReadAckBody(BinaryReader r, out uint saveSeq, out byte status, out string detail)
    {
        saveSeq = r.ReadUInt32();
        status = r.ReadByte();
        if (status > StatusApplyFailed) throw new InvalidDataException($"bad ack status {status}");
        detail = ReadSized(r, MaxDetailBytes);
    }

    // ------------------------------------------------------------------ blob envelope

    /// <summary>
    /// Validates the on-disk blob format measured from the lab saves: a 7-bit encoded byte count
    /// followed by exactly that many UTF-8 bytes of JsonUtility JSON (which starts with '{').
    /// BinaryWriter.Write(string) produces this and nothing else follows it.
    /// </summary>
    public static bool TryMeasureVarintBlob(byte[]? bytes, out int jsonLength, out string error)
    {
        jsonLength = 0;
        error = "";
        if (bytes is null || bytes.Length < 2)
        {
            error = "blob too short";
            return false;
        }

        uint length = 0;
        var shift = 0;
        var i = 0;
        while (true)
        {
            if (i >= bytes.Length)
            {
                error = "truncated length prefix";
                return false;
            }

            if (shift > 28)
            {
                error = "length prefix too long";
                return false;
            }

            var b = bytes[i++];
            length |= (uint)(b & 0x7f) << shift;
            shift += 7;
            if ((b & 0x80) == 0) break;
        }

        if (length == 0)
        {
            error = "empty json";
            return false;
        }

        if (length > MaxBlobBytes)
        {
            error = $"json {length} exceeds {MaxBlobBytes}";
            return false;
        }

        var actual = bytes.Length - i;
        if (actual != (int)length)
        {
            error = $"json length {length} != {actual}";
            return false;
        }

        if (bytes[i] != (byte)'{')
        {
            error = "json does not start with '{'";
            return false;
        }

        jsonLength = (int)length;
        return true;
    }

    /// <summary>Reads <c>"saveVersion":N</c> out of the blob JSON without a deserializer.</summary>
    public static bool TryReadSaveVersion(string? json, out int version)
    {
        version = 0;
        if (string.IsNullOrEmpty(json)) return false;
        const string key = "\"saveVersion\":";
        var at = json.IndexOf(key, StringComparison.Ordinal);
        if (at < 0) return false;
        var i = at + key.Length;
        while (i < json.Length && json[i] == ' ') i++;
        var start = i;
        while (i < json.Length && json[i] >= '0' && json[i] <= '9') i++;
        if (i == start) return false;
        if (!int.TryParse(json.Substring(start, i - start), NumberStyles.None, Invariant, out version))
            return false;
        return version > 0;
    }

    /// <summary>
    /// The guest refuses a blob whose version is not the build's current version. Pass
    /// <paramref name="currentVersion"/> &lt;= 0 when the constant could not be read: then only the
    /// sanity range applies.
    /// </summary>
    public static bool IsVersionAcceptable(int blobVersion, int currentVersion)
    {
        if (blobVersion < 1 || blobVersion > 1000) return false;
        return currentVersion <= 0 || blobVersion == currentVersion;
    }

    /// <summary>The save is applied only at the title screen; a mid-session load is unsafe.</summary>
    public static bool IsTitleScene(string? sceneName) =>
        string.Equals(sceneName, "TitleScreen", StringComparison.Ordinal);

    // ------------------------------------------------------------------ assembler

    public enum AssembleStatus
    {
        Buffered,
        Complete,
        Duplicate,
        Rejected
    }

    public enum Reject
    {
        None,
        BadBounds,
        BadParts,
        Timeout,
        MixedHeader,
        BadLength,
        BadHash,
        BadEnvelope,
        OldSeq,
        DuplicatePart
    }

    /// <summary>
    /// Reassembles one chunked save blob. Buffers a single seq at a time, rejects mixed headers for
    /// the same seq, ignores duplicate parts, expires an incomplete buffer after 15 s, and verifies
    /// the FNV-1a 64 wire hash, the exact byte count and the on-disk envelope before handing the blob
    /// out. Pure and deterministic so the tests can drive it with a fake clock.
    /// </summary>
    public sealed class SaveAssembler
    {
        private uint _seq;
        private uint _saveVersion;
        private uint _reserved;
        private ulong _wire;
        private int _totalBytes;
        private int _parts;
        private byte[]?[] _chunks = Array.Empty<byte[]?>();
        private bool[] _have = Array.Empty<bool>();
        private int _haveCount;
        private double _firstAt;

        public bool HasState => _seq != 0 && _chunks.Length > 0;

        public uint Seq => _seq;

        public void Reset()
        {
            _seq = 0;
            _saveVersion = 0;
            _reserved = 0;
            _wire = 0;
            _totalBytes = 0;
            _parts = 0;
            _chunks = Array.Empty<byte[]?>();
            _have = Array.Empty<bool>();
            _haveCount = 0;
            _firstAt = 0;
        }

        public AssembleStatus Accept(
            in SaveChunkHeader h, byte[] chunk, double now, out byte[]? blob,
            out Reject reason, out string error)
        {
            blob = null;
            reason = Reject.None;
            error = "";

            if (h.TotalBytes <= 0 || h.TotalBytes > MaxBlobBytes)
            {
                reason = Reject.BadBounds;
                error = $"bad totalBytes={h.TotalBytes}";
                return AssembleStatus.Rejected;
            }

            var expectedParts = PartsFor(h.TotalBytes);
            if (h.Parts <= 0 || h.Parts > MaxParts || h.Part < 0 || h.Part >= h.Parts ||
                h.Parts != expectedParts)
            {
                reason = Reject.BadParts;
                error = $"bad part {h.Part}/{h.Parts}, expected {expectedParts}";
                return AssembleStatus.Rejected;
            }

            if (HasState && now - _firstAt > AssemblyTimeoutSeconds)
            {
                Reset();
                reason = Reject.Timeout;
                error = "timeout";
                return AssembleStatus.Rejected;
            }

            if (!HasState || h.Seq != _seq)
            {
                if (HasState && !StoryWire.IsNewer(h.Seq, _seq))
                {
                    reason = Reject.OldSeq;
                    error = $"old seq={h.Seq} buffered={_seq}";
                    return AssembleStatus.Duplicate;
                }

                Start(in h, now);
            }
            else if (h.Wire != _wire || h.TotalBytes != _totalBytes || h.Parts != _parts ||
                     h.SaveVersion != _saveVersion || h.Reserved != _reserved)
            {
                Reset();
                reason = Reject.MixedHeader;
                error = $"mixed header seq={h.Seq}";
                return AssembleStatus.Rejected;
            }

            var expected = Math.Min(ChunkSize, h.TotalBytes - h.Part * ChunkSize);
            if (expected < 0 || chunk.Length != expected)
            {
                Reset();
                reason = Reject.BadLength;
                error = $"chunk {h.Part} length {chunk.Length}, expected {expected}";
                return AssembleStatus.Rejected;
            }

            if (_have[h.Part])
            {
                reason = Reject.DuplicatePart;
                error = $"duplicate part {h.Part}";
                return AssembleStatus.Duplicate;
            }

            _chunks[h.Part] = chunk;
            _have[h.Part] = true;
            _haveCount++;
            if (_haveCount < _parts) return AssembleStatus.Buffered;

            var payload = new byte[_totalBytes];
            var offset = 0;
            for (var i = 0; i < _parts; i++)
            {
                var part = _chunks[i];
                if (part is null)
                {
                    Reset();
                    reason = Reject.BadLength;
                    error = $"missing part {i}";
                    return AssembleStatus.Rejected;
                }

                Buffer.BlockCopy(part, 0, payload, offset, part.Length);
                offset += part.Length;
            }

            var wire = StoryWire.Fnv64(payload);
            if (wire != _wire)
            {
                Reset();
                reason = Reject.BadHash;
                error = $"wire hash {Hex64(wire)} != {Hex64(_wire)}";
                return AssembleStatus.Rejected;
            }

            if (!TryMeasureVarintBlob(payload, out _, out var envelopeError))
            {
                Reset();
                reason = Reject.BadEnvelope;
                error = envelopeError;
                return AssembleStatus.Rejected;
            }

            blob = payload;
            Reset();
            return AssembleStatus.Complete;
        }

        private void Start(in SaveChunkHeader h, double now)
        {
            _seq = h.Seq;
            _saveVersion = h.SaveVersion;
            _reserved = h.Reserved;
            _wire = h.Wire;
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
/// S5 save transfer: a guest at the title screen asks the host for the host's current save slot; the
/// host serializes its in-memory slot (read-only disk fallback), chunks it over control channel 1, and
/// the guest decodes it with the game's own codec, rewrites its identity to the temp slot (99) and
/// applies it through <c>SaveManager.LoadSaveSlot</c> + <c>TitleSequenceManager.ContinueSaveFile</c>
/// with saving disabled. Memory only: nothing in this file writes a file, and the guest's write paths
/// are gated twice (SaveManager.DisableSave plus prefixes on SaveLoadedSaveSlot/AutoSave).
///
/// Proven from the binary (mapped through script.json, read-only):
///   SaveManager.DisableSave        sets saveDisabled (0x68) and appends to saveDisablers;
///   SaveManager.CanSave            returns !saving &amp;&amp; !saveDisabled;
///   SaveManager.SaveLoadedSaveSlot returns false when saveDisabled is set (before UpdateData/write),
///                                   and GameplayLevelInitializer.FinishLevelInitialization calls it;
///   SaveManager.AutoSave           returns false when saveDisabled is set;
///   SaveManager.LoadSaveSlot(SaveGameSlot) does slot.Load() + GetSaveSlot(index) + onSaveSlotLoaded;
///   SaveGameSlot.Load              calls only manager RestoreSaveData / Clear paths (no file I/O);
///   TitleSequenceManager.ContinueSaveFile = PrepareLoadingSaveFile + LevelManager.LoadLevel.
/// </summary>
internal static class SaveTransfer
{
    private const byte ChannelControl = 1;
    private const string Disabler = "s5-guest";
    private const int TempSlotIndex = 99;                 // SaveManager.TEMP_SLOT_INDEX
    private const string TempSaveId = "SOS_SaveSlot99";   // SaveManager.SAVE_PREFIX + index
    private const double RequestRetrySeconds = 5.0;
    private const double RequestDedupeSeconds = 2.0;
    private const double RejectBackoffSeconds = 30.0;
    private const double StatusInterval = 5.0;
    private const double ErrorLogInterval = 2.0;
    private const double ApplyingTimeoutSeconds = 30.0;

    private static readonly HashSet<ulong> KnownPeers = new();
    private static readonly Dictionary<ulong, double> RequestAt = new();
    private static readonly SaveWire.SaveAssembler Assembler = new();

    private static Session? _session;
    private static bool _isHost;
    private static byte _localIndex;
    private static string _sceneName = "";
    private static bool _envDisabled;
    private static bool _envLogged;

    // host
    private static uint _saveSeq;
    private static ulong _pendingPeer;
    private static double _pendingAt;
    private static long _requests;
    private static long _blobsSent;
    private static long _chunksSent;
    private static long _bytesSent;
    private static long _acksIn;

    // guest
    private static uint _appliedSaveSeq;
    private static bool _requestPending;
    private static double _nextRequestAt;
    private static ulong _hostPeerId;
    private static uint _pendingApplySeq;
    private static byte[]? _pendingBlob;
    private static int _pendingVersion;
    private static ulong _pendingBlobPeer;
    private static bool _applying;
    private static double _applyingUntil;
    private static SaveGameSlot? _appliedSlot;
    private static int _continueRetries;
    private const int MaxContinueRetries = 2;

    // Post-apply load watchdog. The save's ContinueSaveFile can be clobbered by the host's stale
    // title-level travel commit (TitleScreen -> Empty -> TitleScreen bounce). While pending, the
    // guest's own save level is the target; LevelTravel skips a host title load, and this watchdog
    // re-runs the game's own ContinueSaveFile (bounded) until the scene reaches the saved level.
    private static bool _loadPending;
    private static string _loadLevel = "";
    private static int _loadAttempts;
    private static double _loadStartedAt;
    private static double _nextLoadAttempt;
    private static double _loadDeadline;
    private static readonly List<string> _loadTimeline = new();
    private const int MaxLoadAttempts = 3;
    private const double LoadAttemptSeconds = 15.0;
    private const double LoadWatchSeconds = 120.0;

    /// <summary>True from a save apply until the guest's scene is the save's own level.</summary>
    public static bool SaveLoadPending => _loadPending;
    /// <summary>The level guid the applied save must load.</summary>
    public static string SaveLevelGuid => _loadLevel;

    private static bool _guestSaveActive;
    private static long _applied;
    private static long _recvChunks;
    private static long _dropped;
    private static long _rejected;
    private static uint _rejectAckSeq;
    private static double _nextStatus;
    private static double _nextErrorLog;
    private static bool _captureFallbackLogged;

    /// <summary>True while a host blob is loaded into this guest: no local save may run.</summary>
    public static bool BlocksSaving => _guestSaveActive;

    /// <summary>True from just before ContinueSaveFile until the guest has left the title screen.
    /// LevelTravel's guest-side load suppression must allow the save-driven load while this is set.</summary>
    public static bool IsApplyingSave => _applying;

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Main-thread pump. Call from Tick.Run after StorySync.</summary>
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
        // A session swap must not leave the previous guest's SaveManager disabled.
        EnableGuestSave();
        ResetState();
        _session = session;
        _isHost = session.Transport.IsOwner;
        _localIndex = _isHost ? (byte)0
            : session.LocalPlayerIndex == 0 ? (byte)1 : session.LocalPlayerIndex;
        _envDisabled = string.Equals(
            Environment.GetEnvironmentVariable("SOSO_NO_SAVE_TRANSFER"), "1", StringComparison.Ordinal);
        if (_envDisabled && !_envLogged)
        {
            _envLogged = true;
            Diag.Log("save: disabled env=SOSO_NO_SAVE_TRANSFER");
        }

        _requestPending = !_isHost;
        Diag.Log($"save: attached role={(_isHost ? "host" : "peer")} localIndex={_localIndex} " +
                 $"env={(_envDisabled ? "off" : "on")}");
    }

    /// <summary>Clears every per-session field and re-enables guest saving. Called from
    /// GameSync.Unbind / Plugin.StopSession beside StorySync.Reset.</summary>
    public static void Reset()
    {
        var had = _session is not null;
        EnableGuestSave();

        _session = null;
        ResetState();
        if (had) Diag.Log("save: reset");
    }

    private static void EnableGuestSave()
    {
        if (!_guestSaveActive) return;
        _guestSaveActive = false;
        try
        {
            var manager = Manager<SaveManager>.Instance;
            if (manager is not null) manager.EnableSave(Disabler);
        }
        catch (Exception ex)
        {
            Diag.Log("save: enable save failed: " + Diag.Describe(ex));
        }
    }

    private static void ResetState()
    {
        KnownPeers.Clear();
        RequestAt.Clear();
        Assembler.Reset();

        _isHost = false;
        _localIndex = 0;
        _sceneName = "";
        _envDisabled = false;
        _envLogged = false;
        _saveSeq = 0;
        _pendingPeer = 0;
        _pendingAt = 0;
        _requests = 0;
        _blobsSent = 0;
        _chunksSent = 0;
        _bytesSent = 0;
        _acksIn = 0;
        _appliedSaveSeq = 0;
        _requestPending = false;
        _nextRequestAt = 0;
        _hostPeerId = 0;
        _pendingApplySeq = 0;
        _pendingBlob = null;
        _pendingVersion = 0;
        _pendingBlobPeer = 0;
        _applying = false;
        _applyingUntil = 0;
        _appliedSlot = null;
        _continueRetries = 0;
        _loadPending = false;
        _loadLevel = "";
        _loadTimeline.Clear();
        _guestSaveActive = false;
        _applied = 0;
        _recvChunks = 0;
        _dropped = 0;
        _rejected = 0;
        _rejectAckSeq = 0;
        _nextStatus = 0;
        _nextErrorLog = 0;
        _captureFallbackLogged = false;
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

        if (name == _sceneName) return;
        var had = _sceneName;
        _sceneName = name;
        Diag.Log($"save: scene '{had}' -> '{name}'");

        if (_isHost) return;
        if (SaveWire.IsTitleScene(name))
        {
            // One save per session. Re-requesting after an applied save races the level load when
            // the scene bounces TitleScreen -> Empty -> TitleScreen (observed lab loop: apply,
            // request again, apply again, never load).
            if (_appliedSaveSeq == 0) _requestPending = true;
        }
        else if (_applying)
        {
            // Keep _appliedSlot for the load watchdog: an Empty transition is not the load landing,
            // and the watchdog retries ContinueSaveFile if the scene bounces back to the title.
            _applying = false;
            Diag.Log($"save: apply done scene='{name}'");
        }
    }

    // ------------------------------------------------------------------ host

    private static void HostTick(Session session, double now)
    {
        TrackPeers(session);
        if (_pendingPeer == 0) return;

        var peer = _pendingPeer;
        _pendingPeer = 0;
        if (now - _pendingAt > RequestDedupeSeconds)
        {
            Diag.Log($"save: dropped reason=stale-request peer={peer}");
            return;
        }

        if (!IsConnected(session, peer))
        {
            Diag.Log($"save: dropped reason=peer-gone peer={peer}");
            return;
        }

        if (_envDisabled)
        {
            SendAck(session, peer, 0, SaveWire.StatusRefused, "disabled");
            return;
        }

        ServeBlob(session, peer);
    }

    private static void ServeBlob(Session session, ulong peer)
    {
        if (!TryCaptureHostBlob(out var blob, out var version, out var slotId,
                out var level, out var party, out var error))
        {
            _rejected++;
            Diag.Log($"save: rejected reason=nosave peer={peer} detail='{Truncate(error)}'");
            SendAck(session, peer, 0, SaveWire.StatusApplyFailed, error);
            return;
        }

        if (blob.Length > SaveWire.MaxBlobBytes)
        {
            _rejected++;
            Diag.Log($"save: rejected reason=toobig peer={peer} bytes={blob.Length}");
            SendAck(session, peer, 0, SaveWire.StatusTooBig,
                $"blob {blob.Length} > {SaveWire.MaxBlobBytes}");
            return;
        }

        var seq = ++_saveSeq;
        var parts = SaveWire.PartsFor(blob.Length);
        var wire = StoryWire.Fnv64(blob);
        Diag.Log($"save: send seq={seq} bytes={blob.Length} parts={parts} wire={SaveWire.Hex64(wire)} " +
                 $"slot='{slotId}' version={version} level='{level}' party='{party}' peer={peer}");

        for (var part = 0; part < parts; part++)
        {
            var offset = part * SaveWire.ChunkSize;
            var length = Math.Min(SaveWire.ChunkSize, blob.Length - offset);
            var frame = new byte[3 + SaveWire.ChunkHeaderSize + length];
            frame[0] = (byte)'S';
            frame[1] = Session.ProtocolVersion;
            frame[2] = SaveWire.MsgSaveChunk;
            SaveWire.WriteChunkHeader(frame, 3, new SaveWire.SaveChunkHeader
            {
                Seq = seq,
                SaveVersion = unchecked((uint)version),
                Reserved = 0,
                Wire = wire,
                TotalBytes = blob.Length,
                Part = part,
                Parts = parts
            });
            Buffer.BlockCopy(blob, offset, frame, 3 + SaveWire.ChunkHeaderSize, length);

            if (!TrySend(session, peer, frame))
            {
                Diag.Log($"save: dropped reason=send-failed seq={seq} part={part} peer={peer}");
                return;
            }

            _chunksSent++;
        }

        _blobsSent++;
        _bytesSent += blob.Length;
    }

    /// <summary>
    /// Serializes the host's live slot in memory. Primary path: UpdateData collects manager state
    /// into the slot, then JsonUtility.ToJson + SaveManager.JsonToBA produce the exact on-disk bytes.
    /// Fallback: read the host's own save file (read-only; this file never writes).
    /// </summary>
    private static bool TryCaptureHostBlob(
        out byte[] blob, out int version, out string slotId, out string level, out string party,
        out string error)
    {
        blob = Array.Empty<byte>();
        version = 0;
        slotId = "";
        level = "";
        party = "";
        error = "";

        SaveGameSlot? slot = null;
        SaveManager? manager = null;
        try
        {
            manager = Manager<SaveManager>.Instance;
            slot = manager?.LoadedSaveGameSlot;
        }
        catch (Exception ex)
        {
            error = "save manager: " + Diag.Describe(ex);
        }

        if (slot is not null)
        {
            try
            {
                slot.UpdateData(false);
                var json = JsonUtility.ToJson(slot);
                var bytes = SaveManager.JsonToBA(json);
                if (bytes is not null && bytes.Length > 0)
                {
                    if (SaveWire.TryMeasureVarintBlob(bytes, out _, out var envelopeError))
                    {
                        version = SafeSaveVersion(slot);
                        if (version <= 0 && SaveWire.TryReadSaveVersion(json, out var parsed))
                            version = parsed;
                        slotId = SafeSaveId(slot);
                        level = SafeLevelGuid(slot);
                        party = SafeParty(slot);
                        blob = bytes;
                        return true;
                    }

                    error = "in-memory envelope: " + envelopeError;
                    Diag.Log("save: capture in-memory failed: " + envelopeError);
                }
                else
                {
                    error = "empty blob";
                }
            }
            catch (Exception ex)
            {
                error = "in-memory: " + Diag.Describe(ex);
                Diag.Log("save: capture in-memory failed: " + Diag.Describe(ex));
            }
        }
        else
        {
            error = "no loaded slot";
        }

        // Read-only disk fallback: the loaded slot's own file, then the last-selected index, then 0.
        try
        {
            var candidates = new List<string>();
            var dir = Application.persistentDataPath;
            var id = slot is not null ? SafeSaveId(slot) : "";
            if (!string.IsNullOrEmpty(id)) candidates.Add(Path.Combine(dir, id + ".sos"));
            var index = -1;
            try { if (manager is not null) index = manager.lastSelectedSlotIndex; } catch { }
            if (index >= 0) candidates.Add(Path.Combine(dir, "SOS_SaveSlot" + index + ".sos"));
            candidates.Add(Path.Combine(dir, "SOS_SaveSlot0.sos"));

            for (var i = 0; i < candidates.Count; i++)
            {
                var path = candidates[i];
                if (!File.Exists(path)) continue;
                var bytes = File.ReadAllBytes(path);
                if (!SaveWire.TryMeasureVarintBlob(bytes, out _, out var envelopeError))
                {
                    error = $"fallback '{path}': {envelopeError}";
                    continue;
                }

                var json = SaveManager.BAToJson(bytes);
                if (!SaveWire.TryReadSaveVersion(json, out version)) version = 0;
                slotId = Path.GetFileNameWithoutExtension(path);
                // Decode only to report the level/party the agent will compare (no managers touched).
                try
                {
                    var decoded = JsonUtility.FromJson(json, Il2CppType.Of<SaveGameSlot>())
                        ?.TryCast<SaveGameSlot>();
                    level = SafeLevelGuid(decoded);
                    party = SafeParty(decoded);
                }
                catch (Exception ex)
                {
                    Diag.Log("save: fallback metadata failed: " + Diag.Describe(ex));
                }

                blob = bytes;
                if (!_captureFallbackLogged)
                {
                    _captureFallbackLogged = true;
                    Diag.Log($"save: capture fallback file='{path}' bytes={bytes.Length} version={version}");
                }

                return true;
            }

            if (error.Length == 0) error = "no save file";
        }
        catch (Exception ex)
        {
            error = "fallback: " + Diag.Describe(ex);
        }

        return false;
    }

    // ------------------------------------------------------------------ guest

    private static void GuestTick(Session session, double now)
    {
        TrackPeers(session);

        if (_pendingBlob is not null)
        {
            ApplyPendingBlob(session, now);
            return;
        }

        if (_applying && now > _applyingUntil)
        {
            _applying = false;
            Diag.Log($"save: apply done scene='{_sceneName}' (timeout)");
        }

        LoadWatchTick(now);

        if (_envDisabled || !SaveWire.IsTitleScene(_sceneName) || _session is null) return;
        if (!TryFindHostPeer(session, out _hostPeerId)) return;
        if (!_requestPending && _appliedSaveSeq != 0) return;
        if (now < _nextRequestAt) return;

        _nextRequestAt = now + RequestRetrySeconds;
        _requestPending = false;
        SendRequest(session, _hostPeerId);
    }

    private static void SendRequest(Session session, ulong hostPeer)
    {
        try
        {
            var body = SaveWire.BuildRequestBody(_appliedSaveSeq, SaveWire.ReasonJoin, _sceneName);
            var frame = Frame(SaveWire.MsgSaveRequest, body);
            if (!TrySend(session, hostPeer, frame)) return;
            Diag.Log($"save: request seq={_appliedSaveSeq} reason=join scene='{_sceneName}' peer={hostPeer}");
        }
        catch (Exception ex)
        {
            RateLimitedError("request send", ex);
        }
    }

    private static void ApplyPendingBlob(Session session, double now)
    {
        var blob = _pendingBlob!;
        var seq = _pendingApplySeq;
        var version = _pendingVersion;
        var peer = _pendingBlobPeer;
        _pendingBlob = null;
        _pendingApplySeq = 0;
        _pendingVersion = 0;
        _pendingBlobPeer = 0;

        if (_isHost || _session is null) return;
        if (_applying)
        {
            _dropped++;
            Diag.Log($"save: dropped reason=applying seq={seq}");
            return;
        }

        if (!SaveWire.IsTitleScene(_sceneName))
        {
            _rejected++;
            Diag.Log($"save: rejected seq={seq} reason=notitle scene='{_sceneName}'");
            SendAck(session, peer, seq, SaveWire.StatusRefused, "not at title");
            return;
        }

        if (!StoryWire.IsNewer(seq, _appliedSaveSeq))
        {
            SendAck(session, peer, seq, SaveWire.StatusAlready, "already applied");
            return;
        }

        if (!SaveWire.TryMeasureVarintBlob(blob, out _, out var envelopeError))
        {
            _rejected++;
            Diag.Log($"save: rejected seq={seq} reason=envelope detail='{envelopeError}'");
            SendAck(session, peer, seq, SaveWire.StatusApplyFailed, envelopeError);
            return;
        }

        var current = SafeCurrentSaveVersion();
        if (!SaveWire.IsVersionAcceptable(version, current))
        {
            _rejected++;
            Diag.Log($"save: rejected seq={seq} reason=version blob={version} current={current}");
            SendAck(session, peer, seq, SaveWire.StatusVersionMismatch,
                $"blob version {version}, current {current}");
            return;
        }

        SaveGameSlot? slot;
        try
        {
            var json = SaveManager.BAToJson(blob);
            var decoded = JsonUtility.FromJson(json, Il2CppType.Of<SaveGameSlot>());
            slot = decoded?.TryCast<SaveGameSlot>();
            if (slot is null) throw new InvalidOperationException("FromJson returned null");
        }
        catch (Exception ex)
        {
            _rejected++;
            Diag.Log($"save: apply failed seq={seq} reason=decode error={Diag.Describe(ex)}");
            SendAck(session, peer, seq, SaveWire.StatusApplyFailed, "decode: " + Diag.Describe(ex));
            return;
        }

        // Identity rewrite: an accidental persist can only ever name the game's own temp slot, never
        // a user slot and never the host's identity.
        try
        {
            slot.slotIndex = TempSlotIndex;
            slot.saveId = TempSaveId;
            slot.IsAutoSave = false;
        }
        catch (Exception ex)
        {
            Diag.Log($"save: identity rewrite failed seq={seq}: {Diag.Describe(ex)}");
        }

        var manager = Manager<SaveManager>.Instance;
        if (manager is null)
        {
            _rejected++;
            Diag.Log($"save: apply failed seq={seq} reason=no-save-manager");
            SendAck(session, peer, seq, SaveWire.StatusApplyFailed, "SaveManager missing");
            return;
        }

        // Proof path: DisableSave sets saveDisabled, which is the first check in both
        // SaveLoadedSaveSlot (called by FinishLevelInitialization) and AutoSave. The prefixes below
        // are the second, independent gate.
        _guestSaveActive = true;
        try { manager.DisableSave(Disabler); }
        catch (Exception ex) { Diag.Log("save: DisableSave failed: " + Diag.Describe(ex)); }

        try
        {
            manager.LoadSaveSlot(slot);
        }
        catch (Exception ex)
        {
            _rejected++;
            Diag.Log($"save: apply failed seq={seq} reason=load error={Diag.Describe(ex)}");
            SendAck(session, peer, seq, SaveWire.StatusApplyFailed, "load: " + Diag.Describe(ex));
            return;
        }

        var level = SafeLevelGuid(slot);
        var party = SafeParty(slot);

        _appliedSaveSeq = seq;
        _applied++;
        _applying = true;
        _applyingUntil = now + ApplyingTimeoutSeconds;
        _appliedSlot = slot;
        _continueRetries = 0;
        _loadPending = level.Length > 0;
        _loadLevel = level;
        _loadStartedAt = now;
        _loadAttempts = 1; // the ContinueSaveFile below is attempt 1
        _nextLoadAttempt = now + LoadAttemptSeconds;
        _loadDeadline = now + LoadWatchSeconds;
        _loadTimeline.Clear();
        _loadTimeline.Add($"applied scene='{_sceneName}' level='{level}'");
        Diag.Log($"save: load watch start scene='{_sceneName}' want='{level}' attempts=1 window={LoadWatchSeconds:F0}s");
        Diag.Log($"save: applied seq={seq} bytes={blob.Length} wire={SaveWire.Hex64(StoryWire.Fnv64(blob))} " +
                 $"slot={TempSlotIndex} version={version} level='{level}' party='{party}' save=mem-only");

        try
        {
            TitleSequenceManager.ContinueSaveFile(slot);
        }
        catch (Exception ex)
        {
            _applying = false;
            Diag.Log($"save: apply failed seq={seq} reason=enter error={Diag.Describe(ex)}");
            SendAck(session, peer, seq, SaveWire.StatusApplyFailed, "enter: " + Diag.Describe(ex));
            return;
        }

        SendAck(session, peer, seq, SaveWire.StatusApplied, level);
    }

    // ------------------------------------------------------------------ receive

    /// <summary>Message types this module owns. Kept public for Session.OnEnvelope dispatch.</summary>
    public static bool Handles(byte type) => SaveWire.Handles(type);

    public static bool TryHandle(byte type, BinaryReader r, ulong fromPeer)
    {
        if (!Handles(type)) return false;
        if (_session is null)
        {
            _dropped++;
            Diag.Log($"save: dropped reason=no-session type={type}");
            return true;
        }

        try
        {
            switch (type)
            {
                case SaveWire.MsgSaveRequest: HandleRequest(r, fromPeer); break;
                case SaveWire.MsgSaveChunk: HandleChunk(r, fromPeer); break;
                case SaveWire.MsgSaveAck: HandleAck(r, fromPeer); break;
            }
        }
        catch (EndOfStreamException)
        {
            Diag.Log($"save: truncated type={type} peer={fromPeer}");
        }
        catch (InvalidDataException ex)
        {
            _dropped++;
            Diag.Log($"save: bad message type={type} peer={fromPeer}: {ex.Message}");
        }
        catch (Exception ex)
        {
            Diag.Log($"save: handler type={type} peer={fromPeer} failed: {Diag.Describe(ex)}");
        }

        return true;
    }

    private static void HandleRequest(BinaryReader r, ulong fromPeer)
    {
        var request = SaveWire.ReadRequestBody(r);
        if (!_isHost || _session is null || fromPeer == 0) return;

        var now = Session.Now();
        if (RequestAt.TryGetValue(fromPeer, out var at) && now - at < RequestDedupeSeconds) return;
        if (!IsConnected(_session, fromPeer)) return;
        if (FindPeerIndex(fromPeer) == 0)
        {
            _dropped++;
            Diag.Log($"save: dropped reason=nonhost type={SaveWire.MsgSaveRequest} peer={fromPeer}");
            return;
        }

        RequestAt[fromPeer] = now;

        var peerScene = FindPeerScene(fromPeer);
        if (!SaveWire.IsTitleScene(request.SceneName) && !SaveWire.IsTitleScene(peerScene))
        {
            _rejected++;
            Diag.Log($"save: rejected reason=notitle peer={fromPeer} scene='{request.SceneName}' " +
                     $"hello='{peerScene}'");
            SendAck(_session, fromPeer, request.KnownSaveSeq, SaveWire.StatusRefused, "not at title");
            return;
        }

        _requests++;
        _pendingPeer = fromPeer;
        _pendingAt = now;
        Diag.Log($"save: request peer={fromPeer} known={request.KnownSaveSeq} " +
                 $"reason={request.Reason} scene='{request.SceneName}'");
    }

    private static void HandleChunk(BinaryReader r, ulong fromPeer)
    {
        var header = SaveWire.ReadChunkHeader(r);
        if (_isHost)
        {
            _dropped++;
            Diag.Log($"save: dropped reason=nonhost type={SaveWire.MsgSaveChunk} peer={fromPeer}");
            return;
        }

        // A save blob is never guest-to-guest: only the lobby owner's chunks are accepted.
        if (!IsHostPeer(fromPeer))
        {
            _dropped++;
            Diag.Log($"save: dropped reason=nonhost type={SaveWire.MsgSaveChunk} peer={fromPeer}");
            return;
        }

        var chunk = ReadRest(r);
        var status = Assembler.Accept(header, chunk, Session.Now(), out var blob, out var reason,
            out var error);
        switch (status)
        {
            case SaveWire.AssembleStatus.Buffered:
                break;

            case SaveWire.AssembleStatus.Complete:
                _recvChunks++;
                if (_applying)
                {
                    _dropped++;
                    Diag.Log($"save: dropped reason=applying seq={header.Seq}");
                    break;
                }

                if (_pendingBlob is null || StoryWire.IsNewer(header.Seq, _pendingApplySeq))
                {
                    _pendingBlob = blob;
                    _pendingApplySeq = header.Seq;
                    _pendingVersion = unchecked((int)header.SaveVersion);
                    _pendingBlobPeer = fromPeer != 0 ? fromPeer : _hostPeerId;
                }

                _requestPending = false;
                Diag.Log($"save: recv seq={header.Seq} parts={header.Parts} " +
                         $"bytes={header.TotalBytes} wire={SaveWire.Hex64(header.Wire)}");
                break;

            case SaveWire.AssembleStatus.Rejected:
                _rejected++;
                Diag.Log($"save: reject seq={header.Seq} part={header.Part} " +
                         $"reason={reason} detail='{Truncate(error)}'");
                if (_rejectAckSeq != header.Seq)
                {
                    _rejectAckSeq = header.Seq;
                    var peer = fromPeer != 0 ? fromPeer : _hostPeerId;
                    SendAck(_session!, peer, header.Seq, RejectStatus(reason), error);
                    _nextRequestAt = Session.Now() + RejectBackoffSeconds;
                    _requestPending = false;
                }

                break;

            case SaveWire.AssembleStatus.Duplicate:
                break;
        }
    }

    private static void HandleAck(BinaryReader r, ulong fromPeer)
    {
        SaveWire.ReadAckBody(r, out var seq, out var status, out var detail);
        if (!_isHost && !IsHostPeer(fromPeer))
        {
            _dropped++;
            Diag.Log($"save: dropped reason=nonhost type={SaveWire.MsgSaveAck} peer={fromPeer}");
            return;
        }

        _acksIn++;
        Diag.Log($"save: ack seq={seq} status={status} detail='{Truncate(detail)}' peer={fromPeer}");

        if (_isHost) return;

        // A refusal/reject from the host: back off instead of re-requesting immediately.
        if (status != SaveWire.StatusApplied && status != SaveWire.StatusAlready)
        {
            _nextRequestAt = Session.Now() + RejectBackoffSeconds;
            _requestPending = false;
        }
        else if (status == SaveWire.StatusApplied)
        {
            _requestPending = false;
        }
    }

    private static byte RejectStatus(SaveWire.Reject reason) => reason switch
    {
        SaveWire.Reject.BadBounds => SaveWire.StatusTooBig,
        SaveWire.Reject.BadHash => SaveWire.StatusHashMismatch,
        _ => SaveWire.StatusApplyFailed
    };

    // ------------------------------------------------------------------ send helpers

    /// <summary>Bounded post-apply watchdog: wait for the scene to become the save's level; if the
    /// guest is on TitleScreen/Empty, re-run the game's own ContinueSaveFile (up to MaxLoadAttempts)
    /// with each attempt logged; on deadline print CAUSE=B_SURVIVED with the timeline.</summary>
    private static void LoadWatchTick(double now)
    {
        if (!_loadPending) return;
        string current;
        try { current = LevelTravel.CurrentLevelGuid(); } catch { current = ""; }

        if (_loadLevel.Length > 0 && LevelTravelWire.SameId(current, _loadLevel))
        {
            _loadPending = false;
            Diag.Log($"save: load confirmed scene='{_sceneName}' level='{current}' attempts={_loadAttempts} " +
                     $"after={(now - _loadStartedAt):F1}s timeline=[{string.Join(" -> ", _loadTimeline)}]");
            _loadTimeline.Clear();
            return;
        }

        if (now >= _loadDeadline)
        {
            _loadPending = false;
            Diag.Log($"save: load FAILED CAUSE=B_SURVIVED scene='{_sceneName}' currentLevel='{current}' " +
                     $"want='{_loadLevel}' attempts={_loadAttempts} after={(now - _loadStartedAt):F1}s " +
                     $"timeline=[{string.Join(" -> ", _loadTimeline)}]");
            _loadTimeline.Clear();
            return;
        }

        var onTitle = SaveWire.IsTitleScene(_sceneName);
        var onEmpty = string.Equals(_sceneName, "Empty", StringComparison.Ordinal);
        if (now < _nextLoadAttempt) return;
        _nextLoadAttempt = now + LoadAttemptSeconds;

        var isLoading = false;
        try { isLoading = Manager<LevelManager>.Instance?.LoadingLevel == true; } catch { }
        var slot = _appliedSlot;
        if ((onTitle || onEmpty) && !isLoading && _loadAttempts < MaxLoadAttempts && slot is not null)
        {
            _loadAttempts++;
            _loadTimeline.Add($"attempt{_loadAttempts}@{(now - _loadStartedAt):F1}s scene='{_sceneName}' level='{current}'");
            Diag.Log($"save: load attempt {_loadAttempts}/{MaxLoadAttempts} ContinueSaveFile " +
                     $"slot={slot.slotIndex} scene='{_sceneName}' currentLevel='{current}' want='{_loadLevel}' " +
                     $"sinceApply={(now - _loadStartedAt):F1}s");
            try { TitleSequenceManager.ContinueSaveFile(slot); }
            catch (Exception ex) { Diag.Log("save: load attempt failed: " + Diag.Describe(ex)); }
        }
        else
        {
            _loadTimeline.Add($"waiting@{(now - _loadStartedAt):F1}s scene='{_sceneName}' level='{current}'");
            Diag.Log($"save: load waiting scene='{_sceneName}' currentLevel='{current}' want='{_loadLevel}' " +
                     $"attempts={_loadAttempts} sinceApply={(now - _loadStartedAt):F1}s");
        }
    }

    private static void SendAck(Session session, ulong peer, uint seq, byte status, string detail)
    {
        if (peer == 0) return;
        try
        {
            var body = SaveWire.BuildAckBody(seq, status, Truncate(detail));
            var frame = Frame(SaveWire.MsgSaveAck, body);
            if (TrySend(session, peer, frame))
                Diag.Log($"save: ack out seq={seq} status={status} detail='{Truncate(detail)}' peer={peer}");
        }
        catch (Exception ex)
        {
            RateLimitedError("ack send", ex);
        }
    }

    private static bool TrySend(Session session, ulong peer, byte[] frame)
    {
        try
        {
            session.Transport.Send(peer, ChannelControl, reliable: true, frame);
            return true;
        }
        catch (Exception ex)
        {
            RateLimitedError("send", ex);
            return false;
        }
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

    private static byte[] ReadRest(BinaryReader r)
    {
        var stream = r.BaseStream;
        var remaining = stream.Length - stream.Position;
        if (remaining < 0) return Array.Empty<byte>();
        return r.ReadBytes((int)remaining);
    }

    // ------------------------------------------------------------------ peers

    private static void TrackPeers(Session session)
    {
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (peer.Connected && KnownPeers.Add(peer.Id) && !_isHost)
                _requestPending = true;
        }

        if (KnownPeers.Count == 0) return;
        var gone = new List<ulong>();
        foreach (var id in KnownPeers)
        {
            if (!IsConnected(session, id)) gone.Add(id);
        }

        for (var i = 0; i < gone.Count; i++) KnownPeers.Remove(gone[i]);
    }

    private static bool TryFindHostPeer(Session session, out ulong id)
    {
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (peer.Connected && peer.Index == 0)
            {
                id = peer.Id;
                return true;
            }
        }

        id = 0;
        return false;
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

    private static string FindPeerScene(ulong peerId)
    {
        var session = _session;
        if (session is null) return "";
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            if (peers[i].Id == peerId) return peers[i].SceneName ?? "";
        }

        return "";
    }

    private static int FindPeerIndex(ulong peerId)
    {
        var session = _session;
        if (session is null) return -1;
        var peers = session.Peers;
        for (var i = 0; i < peers.Count; i++)
        {
            if (peers[i].Id == peerId) return peers[i].Index;
        }

        return -1;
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

    // ------------------------------------------------------------------ game reads

    private static int SafeSaveVersion(SaveGameSlot slot)
    {
        try { return slot.saveVersion; } catch { return 0; }
    }

    private static string SafeSaveId(SaveGameSlot slot)
    {
        try { return slot.saveId ?? ""; } catch { return ""; }
    }

    private static string SafeLevelGuid(SaveGameSlot? slot)
    {
        if (slot is null) return "";
        try { return slot.checkpointData.level.levelDefinitionGuid ?? ""; } catch { return ""; }
    }

    /// <summary>Comma-separated <c>currentParty</c> ids from the slot, for the acceptance checker.</summary>
    private static string SafeParty(SaveGameSlot? slot)
    {
        if (slot is null) return "";
        try
        {
            var list = slot.currentParty;
            if (list is null) return "";
            var ids = new List<string>(list.Count);
            for (var i = 0; i < list.Count; i++)
            {
                var text = "";
                try { text = list[i].characterId ?? ""; } catch { /* one bad id skips */ }
                if (!string.IsNullOrEmpty(text)) ids.Add(text);
            }

            return string.Join(",", ids);
        }
        catch
        {
            return "";
        }
    }

    private static int SafeCurrentSaveVersion()
    {
        try { return SaveGameSlot.CURRENT_SAVE_VERSION; } catch { return 0; }
    }

    // ------------------------------------------------------------------ status / helpers

    private static string StatusLine()
    {
        return $"save: status role={(_isHost ? "host" : "peer")} seq={_saveSeq}:{_appliedSaveSeq} " +
               $"requests={_requests} sent={_blobsSent} chunks={_chunksSent} bytes={_bytesSent} " +
               $"applied={_applied} recv={_recvChunks} acks={_acksIn} dropped={_dropped} " +
               $"rejected={_rejected} savable={(!_isHost && _guestSaveActive ? "off" : "on")}";
    }

    private static string Truncate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var bytes = Encoding.UTF8.GetBytes(value!);
        if (bytes.Length <= SaveWire.MaxDetailBytes) return value!;
        var text = Encoding.UTF8.GetString(bytes, 0, SaveWire.MaxDetailBytes);
        var cut = text.LastIndexOf(' ');
        return cut > 0 ? text.Substring(0, cut) : text;
    }

    private static void RateLimitedError(string where, Exception ex)
    {
        var now = Session.Now();
        if (now < _nextErrorLog) return;
        _nextErrorLog = now + ErrorLogInterval;
        Diag.Log($"save: {where} failed: " + Diag.Describe(ex));
    }
}

// ---------------------------------------------------------------------- Harmony patches

/// <summary>
/// Second, independent gate for the guest's two automatic save paths. SaveManager.DisableSave already
/// sets saveDisabled, which these methods check first (proven from the binary), but the prefix makes
/// "the guest cannot write its slot" true by construction even if another mod re-enables saving.
/// Both return bool, so returning false is a valid "did not save" result (no Task is involved).
/// </summary>
[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveLoadedSaveSlot))]
internal static class SaveBlockLoadedSavePatch
{
    [HarmonyPrefix]
    private static bool Prefix() => !SaveTransfer.BlocksSaving;
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.AutoSave))]
internal static class SaveBlockAutoSavePatch
{
    [HarmonyPrefix]
    private static bool Prefix() => !SaveTransfer.BlocksSaving;
}

/// <summary>
/// The explicit file writers the binary scan attributes to a gameplay path: SaveSlotFile and
/// SaveAutoSaveSlotFile from GameOverScreen's sequence, and CopySaveToSlotIndex from the save-copy
/// UI. All three return Task&lt;bool&gt;, so the prefix must hand back a completed task instead of
/// null (a null would throw at the caller's await). This keeps the guest's transferred slot in
/// memory only even if the player dies or opens the transfer screen.
/// </summary>
[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveSlotFile))]
internal static class SaveBlockSlotFilePatch
{
    [HarmonyPrefix]
    private static bool Prefix(ref Il2CppSystem.Threading.Tasks.Task<bool> __result)
    {
        if (!SaveTransfer.BlocksSaving) return true;
        __result = Il2CppSystem.Threading.Tasks.Task.FromResult(false);
        return false;
    }
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SaveAutoSaveSlotFile))]
internal static class SaveBlockAutoSaveSlotFilePatch
{
    [HarmonyPrefix]
    private static bool Prefix(ref Il2CppSystem.Threading.Tasks.Task<bool> __result)
    {
        if (!SaveTransfer.BlocksSaving) return true;
        __result = Il2CppSystem.Threading.Tasks.Task.FromResult(false);
        return false;
    }
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.CopySaveToSlotIndex))]
internal static class SaveBlockCopySavePatch
{
    [HarmonyPrefix]
    private static bool Prefix(ref Il2CppSystem.Threading.Tasks.Task<bool> __result)
    {
        if (!SaveTransfer.BlocksSaving) return true;
        __result = Il2CppSystem.Threading.Tasks.Task.FromResult(false);
        return false;
    }
}
#endif
