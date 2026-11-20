using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SeaOfStarsOnline;

namespace SeaOfStarsOnline.Tests;

/// <summary>
/// Deterministic tests for <see cref="SaveWire"/>. No game, no Unity, no timing-dependent logic.
/// Exit code 0 means every test passed.
/// </summary>
internal static class Program
{
    private static int _passed;
    private static readonly List<string> Failures = new();

    private static int Main(string[] args)
    {
        if (!FixturesPresent())
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("FIXTURES MISSING: this suite proves the memory-only save path and cannot run");
            Console.Error.WriteLine("without the real lab save blobs. A run without them would test nothing.");
            Console.Error.WriteLine();
            Console.Error.WriteLine("Copy them read-only from the lab backup (never commit a player's save):");
            Console.Error.WriteLine("  mkdir -p local/fixtures");
            Console.Error.WriteLine("  cp \"D:/seaofstars-online/local/save-backup-pre-two-client/SOS_SaveSlot0.sos\" local/fixtures/");
            Console.Error.WriteLine("  cp \"D:/seaofstars-online/local/save-backup-pre-two-client/SOS_SaveSlot99.sos\" local/fixtures/");
            Console.Error.WriteLine();
            Console.Error.WriteLine("On PowerShell:");
            Console.Error.WriteLine("  New-Item -ItemType Directory -Force local/fixtures | Out-Null");
            Console.Error.WriteLine("  Copy-Item \"D:\\seaofstars-online\\local\\save-backup-pre-two-client\\SOS_SaveSlot*.sos\" local/fixtures\\");
            return 2;
        }

        Run("wire: handles 56..58 only", Handles);
        Run("chunk: part count boundaries", ChunkParts);
        Run("chunk: header round-trips (28 bytes)", ChunkHeaderRoundTrip);
        Run("request: round-trips", RequestRoundTrip);
        Run("request: bad reason is rejected", RequestBadReason);
        Run("ack: round-trips", AckRoundTrip);
        Run("ack: bad status is rejected", AckBadStatus);
        Run("ack: over-long detail is rejected", AckTooLong);

        Run("blob: varint envelope accepts the lab fixture", FixtureEnvelope);
        Run("blob: varint envelope rejects malformed bytes", EnvelopeRejects);
        Run("blob: saveVersion parsed from the fixture json", FixtureVersion);
        Run("blob: version gate", VersionGate);
        Run("gate: only TitleScreen may apply", TitleGate);

        Run("asm: single part completes", AssemblerSingle);
        Run("asm: multi-part out of order completes", AssemblerMultiPart);
        Run("asm: lab fixture round-trips byte-identically", AssemblerFixture);
        Run("asm: duplicate part is ignored", AssemblerDuplicatePart);
        Run("asm: older seq is a duplicate", AssemblerOldSeq);
        Run("asm: mixed header is rejected", AssemblerMixedHeader);
        Run("asm: wire hash mismatch is rejected", AssemblerBadHash);
        Run("asm: wrong chunk length is rejected", AssemblerBadLength);
        Run("asm: 15 s timeout expires a partial buffer", AssemblerTimeout);
        Run("asm: size bound rejects 0 and > 4 MiB", AssemblerBounds);
        Run("asm: parts count must equal ceil(total/chunk)", AssemblerBadParts);
        Run("asm: bad envelope is rejected after the hash", AssemblerBadEnvelope);

        Console.WriteLine();
        if (Failures.Count == 0)
        {
            Console.WriteLine($"PASS {_passed}/{_passed}");
            return 0;
        }

        Console.WriteLine($"FAIL {Failures.Count}/{_passed + Failures.Count}");
        foreach (var failure in Failures) Console.WriteLine("  " + failure);
        return 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine("ok   " + name);
        }
        catch (Exception ex)
        {
            Failures.Add(name + ": " + ex.Message);
            Console.WriteLine("FAIL " + name + ": " + ex.Message);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: expected {expected}, got {actual}");
    }

    // ------------------------------------------------------------------ wire

    private static void Handles()
    {
        Check(!SaveWire.Handles(52), "52 is travel");
        Check(!SaveWire.Handles(55), "55 is travel");
        Check(SaveWire.Handles(56), "56");
        Check(SaveWire.Handles(57), "57");
        Check(SaveWire.Handles(58), "58");
        Check(!SaveWire.Handles(59), "59");
    }

    private static void ChunkParts()
    {
        Equal(1, SaveWire.PartsFor(0), "empty");
        Equal(1, SaveWire.PartsFor(1), "1 byte");
        Equal(1, SaveWire.PartsFor(SaveWire.ChunkSize), "exact chunk");
        Equal(2, SaveWire.PartsFor(SaveWire.ChunkSize + 1), "one over");
        Equal(3, SaveWire.PartsFor(SaveWire.ChunkSize * 2 + 5), "two over");
        Equal(59872, SaveWire.ChunkSize, "chunk size");
        Equal(28, SaveWire.ChunkHeaderSize, "header size");
        Equal(59900, SaveWire.ChunkSize + SaveWire.ChunkHeaderSize, "frame body");
        var maxParts = SaveWire.PartsFor(SaveWire.MaxBlobBytes);
        Equal(71, maxParts, "4 MiB parts");
        Check(maxParts <= SaveWire.MaxParts, "4 MiB fits the part bound");
    }

    private static void ChunkHeaderRoundTrip()
    {
        var frame = new byte[SaveWire.ChunkHeaderSize];
        var header = new SaveWire.SaveChunkHeader
        {
            Seq = 0x11223344,
            SaveVersion = 4,
            Reserved = 0,
            Wire = 0x0102030405060708,
            TotalBytes = 123456,
            Part = 3,
            Parts = 7
        };
        SaveWire.WriteChunkHeader(frame, 0, header);
        using var stream = new MemoryStream(frame, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var read = SaveWire.ReadChunkHeader(reader);
        Equal(header.Seq, read.Seq, "seq");
        Equal(header.SaveVersion, read.SaveVersion, "version");
        Equal(header.Reserved, read.Reserved, "reserved");
        Equal(header.Wire, read.Wire, "wire");
        Equal(header.TotalBytes, read.TotalBytes, "total");
        Equal(header.Part, read.Part, "part");
        Equal(header.Parts, read.Parts, "parts");
        Equal(28, frame.Length, "header size");
    }

    private static void RequestRoundTrip()
    {
        var body = SaveWire.BuildRequestBody(77, SaveWire.ReasonJoin, "TitleScreen");
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var read = SaveWire.ReadRequestBody(reader);
        Equal(77u, read.KnownSaveSeq, "seq");
        Equal(SaveWire.ReasonJoin, read.Reason, "reason");
        Equal("TitleScreen", read.SceneName, "scene");
    }

    private static void RequestBadReason()
    {
        var body = SaveWire.BuildRequestBody(1, SaveWire.ReasonJoin, "TitleScreen");
        body[4] = 9;
        Throws<InvalidDataException>(() => ReadRequest(body), "bad reason");
    }

    private static void AckRoundTrip()
    {
        var body = SaveWire.BuildAckBody(42, SaveWire.StatusVersionMismatch, "blob version 5");
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        SaveWire.ReadAckBody(reader, out var seq, out var status, out var detail);
        Equal(42u, seq, "seq");
        Equal(SaveWire.StatusVersionMismatch, status, "status");
        Equal("blob version 5", detail, "detail");
    }

    private static void AckBadStatus()
    {
        Throws<InvalidDataException>(
            () => SaveWire.BuildAckBody(1, 9, ""), "build bad status");
        var body = SaveWire.BuildAckBody(1, SaveWire.StatusApplied, "");
        body[4] = 9;
        Throws<InvalidDataException>(() => ReadAck(body), "read bad status");
    }

    private static void AckTooLong()
    {
        Throws<InvalidDataException>(
            () => SaveWire.BuildAckBody(1, SaveWire.StatusApplied, new string('x', SaveWire.MaxDetailBytes + 1)),
            "too long");
    }

    // ------------------------------------------------------------------ envelope / version

    private static void FixtureEnvelope()
    {
        var bytes = ReadFixture("SOS_SaveSlot0.sos");
        Check(SaveWire.TryMeasureVarintBlob(bytes, out var jsonLength, out var error), "measure: " + error);
        Equal(13999, jsonLength, "json length");
        Equal(14001, bytes.Length, "file length");
        Equal((byte)'{', bytes[bytes.Length - jsonLength], "json starts with {");

        var slot99 = ReadFixture("SOS_SaveSlot99.sos");
        Check(SaveWire.TryMeasureVarintBlob(slot99, out var json99, out var error99), "slot99: " + error99);
        Equal(13476, json99, "slot99 json length");
    }

    private static void EnvelopeRejects()
    {
        Check(!SaveWire.TryMeasureVarintBlob(null, out _, out _), "null");
        Check(!SaveWire.TryMeasureVarintBlob(Array.Empty<byte>(), out _, out _), "empty");
        Check(!SaveWire.TryMeasureVarintBlob(new byte[] { 5, (byte)'{' }, out _, out var shortError),
            "truncated");
        Check(shortError.Contains("length"), "truncated detail: " + shortError);

        var fixture = ReadFixture("SOS_SaveSlot0.sos");
        var truncated = new byte[fixture.Length - 1];
        Buffer.BlockCopy(fixture, 0, truncated, 0, truncated.Length);
        Check(!SaveWire.TryMeasureVarintBlob(truncated, out _, out var lengthError), "wrong length");
        Check(lengthError.Contains("!= "), "length detail: " + lengthError);

        var notJson = new byte[] { 3, (byte)'a', (byte)'b', (byte)'c' };
        Check(!SaveWire.TryMeasureVarintBlob(notJson, out _, out var jsonError), "not json");
        Check(jsonError.Contains("'{'"), "json detail: " + jsonError);
    }

    private static void FixtureVersion()
    {
        var bytes = ReadFixture("SOS_SaveSlot0.sos");
        Check(SaveWire.TryMeasureVarintBlob(bytes, out var jsonLength, out _), "envelope");
        var json = Encoding.UTF8.GetString(bytes, bytes.Length - jsonLength, jsonLength);
        Check(SaveWire.TryReadSaveVersion(json, out var version), "parse");
        Equal(4, version, "saveVersion");

        Check(!SaveWire.TryReadSaveVersion("{}", out _), "missing key");
        Check(!SaveWire.TryReadSaveVersion(null, out _), "null json");
    }

    private static void VersionGate()
    {
        Check(SaveWire.IsVersionAcceptable(4, 4), "same version");
        Check(SaveWire.IsVersionAcceptable(4, 0), "unknown current");
        Check(SaveWire.IsVersionAcceptable(1, 0), "old but sane");
        Check(!SaveWire.IsVersionAcceptable(5, 4), "newer blob");
        Check(!SaveWire.IsVersionAcceptable(3, 4), "older blob");
        Check(!SaveWire.IsVersionAcceptable(0, 0), "zero");
        Check(!SaveWire.IsVersionAcceptable(-1, 0), "negative");
        Check(!SaveWire.IsVersionAcceptable(1001, 0), "absurd");
    }

    private static void TitleGate()
    {
        Check(SaveWire.IsTitleScene("TitleScreen"), "title");
        Check(!SaveWire.IsTitleScene("Mooncradle_Art"), "gameplay");
        Check(!SaveWire.IsTitleScene(""), "empty");
        Check(!SaveWire.IsTitleScene(null), "null");
    }

    // ------------------------------------------------------------------ assembler

    private static void AssemblerSingle()
    {
        var blob = MakeBlob(256);
        var header = Header(1, blob.Length, 0, 1, StoryWire.Fnv64(blob));
        var assembler = new SaveWire.SaveAssembler();
        var status = assembler.Accept(header, blob, 0, out var result, out var reason, out var error);
        Equal(SaveWire.AssembleStatus.Complete, status, "status " + error);
        Equal(SaveWire.Reject.None, reason, "reason");
        Check(result is not null && result.AsSpan().SequenceEqual(blob), "blob");
    }

    private static void AssemblerMultiPart()
    {
        var blob = MakeBlob(SaveWire.ChunkSize * 2 + 100);
        var wire = StoryWire.Fnv64(blob);
        var parts = SaveWire.PartsFor(blob.Length);
        Equal(3, parts, "parts");
        var assembler = new SaveWire.SaveAssembler();

        var last = Slice(blob, SaveWire.ChunkSize * 2, blob.Length - SaveWire.ChunkSize * 2);
        var first = Slice(blob, 0, SaveWire.ChunkSize);
        var middle = Slice(blob, SaveWire.ChunkSize, SaveWire.ChunkSize);
        Equal(SaveWire.AssembleStatus.Buffered,
            assembler.Accept(Header(5, blob.Length, 2, parts, wire), last, 0, out _, out _, out _), "part 2");
        Equal(SaveWire.AssembleStatus.Buffered,
            assembler.Accept(Header(5, blob.Length, 0, parts, wire), first, 0, out _, out _, out _), "part 0");
        var status = assembler.Accept(
            Header(5, blob.Length, 1, parts, wire), middle, 0, out var result, out _, out var error);
        Equal(SaveWire.AssembleStatus.Complete, status, "status " + error);
        Check(result is not null && result.AsSpan().SequenceEqual(blob), "blob");
    }

    private static void AssemblerFixture()
    {
        var blob = ReadFixture("SOS_SaveSlot0.sos");
        var wire = StoryWire.Fnv64(blob);
        var parts = SaveWire.PartsFor(blob.Length);
        Equal(1, parts, "fixture parts");
        var assembler = new SaveWire.SaveAssembler();
        var status = assembler.Accept(
            Header(9, blob.Length, 0, parts, wire), blob, 0, out var result, out _, out var error);
        Equal(SaveWire.AssembleStatus.Complete, status, "status " + error);
        Check(result is not null && result.AsSpan().SequenceEqual(blob), "byte-identical fixture");
    }

    private static void AssemblerDuplicatePart()
    {
        var blob = MakeBlob(SaveWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(blob);
        var assembler = new SaveWire.SaveAssembler();
        var first = Slice(blob, 0, SaveWire.ChunkSize);
        var header = Header(6, blob.Length, 0, 2, wire);
        Equal(SaveWire.AssembleStatus.Buffered,
            assembler.Accept(header, first, 0, out _, out _, out _), "first");
        Equal(SaveWire.AssembleStatus.Duplicate,
            assembler.Accept(header, first, 0, out _, out var reason, out _), "repeat");
        Equal(SaveWire.Reject.DuplicatePart, reason, "reason");
        var second = Slice(blob, SaveWire.ChunkSize, blob.Length - SaveWire.ChunkSize);
        Equal(SaveWire.AssembleStatus.Complete,
            assembler.Accept(Header(6, blob.Length, 1, 2, wire), second, 0, out _, out _, out _), "second");
    }

    private static void AssemblerOldSeq()
    {
        var blob = MakeBlob(SaveWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(blob);
        var assembler = new SaveWire.SaveAssembler();
        assembler.Accept(Header(20, blob.Length, 0, 2, wire),
            Slice(blob, 0, SaveWire.ChunkSize), 0, out _, out _, out _);
        var status = assembler.Accept(Header(19, blob.Length, 1, 2, wire),
            Slice(blob, SaveWire.ChunkSize, 100), 0, out _, out var reason, out var error);
        Equal(SaveWire.AssembleStatus.Duplicate, status, "status");
        Equal(SaveWire.Reject.OldSeq, reason, "reason");
        Check(error.Contains("old seq"), "error was " + error);
    }

    private static void AssemblerMixedHeader()
    {
        var blob = MakeBlob(SaveWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(blob);
        var assembler = new SaveWire.SaveAssembler();
        assembler.Accept(Header(7, blob.Length, 0, 2, wire),
            Slice(blob, 0, SaveWire.ChunkSize), 0, out _, out _, out _);
        var status = assembler.Accept(Header(7, blob.Length, 1, 2, wire ^ 1),
            Slice(blob, SaveWire.ChunkSize, 100), 0, out _, out var reason, out var error);
        Equal(SaveWire.AssembleStatus.Rejected, status, "status");
        Equal(SaveWire.Reject.MixedHeader, reason, "reason");
        Check(error.Contains("mixed"), "error was " + error);
    }

    private static void AssemblerBadHash()
    {
        var blob = MakeBlob(64);
        var assembler = new SaveWire.SaveAssembler();
        var status = assembler.Accept(Header(8, blob.Length, 0, 1, 1234), blob, 0,
            out _, out var reason, out var error);
        Equal(SaveWire.AssembleStatus.Rejected, status, "status");
        Equal(SaveWire.Reject.BadHash, reason, "reason");
        Check(error.Contains("wire hash"), "error was " + error);
    }

    private static void AssemblerBadLength()
    {
        var blob = MakeBlob(64);
        var assembler = new SaveWire.SaveAssembler();
        var status = assembler.Accept(
            Header(9, blob.Length, 0, 1, StoryWire.Fnv64(blob)), MakeBlob(63), 0,
            out _, out var reason, out var error);
        Equal(SaveWire.AssembleStatus.Rejected, status, "status");
        Equal(SaveWire.Reject.BadLength, reason, "reason");
        Check(error.Contains("length"), "error was " + error);
    }

    private static void AssemblerTimeout()
    {
        var blob = MakeBlob(SaveWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(blob);
        var assembler = new SaveWire.SaveAssembler();
        assembler.Accept(Header(10, blob.Length, 0, 2, wire),
            Slice(blob, 0, SaveWire.ChunkSize), 0, out _, out _, out _);
        var second = Slice(blob, SaveWire.ChunkSize, 100);
        var status = assembler.Accept(Header(10, blob.Length, 1, 2, wire), second, 15.5,
            out _, out var reason, out var error);
        Equal(SaveWire.AssembleStatus.Rejected, status, "status");
        Equal(SaveWire.Reject.Timeout, reason, "reason");
        Check(error.Contains("timeout"), "error was " + error);
    }

    private static void AssemblerBounds()
    {
        var assembler = new SaveWire.SaveAssembler();
        Equal(SaveWire.AssembleStatus.Rejected,
            assembler.Accept(Header(1, 0, 0, 1, 0), Array.Empty<byte>(), 0,
                out _, out var zero, out _), "zero");
        Equal(SaveWire.Reject.BadBounds, zero, "zero reason");

        var oversize = SaveWire.MaxBlobBytes + 1;
        var parts = SaveWire.PartsFor(oversize);
        Equal(SaveWire.AssembleStatus.Rejected,
            assembler.Accept(Header(2, oversize, 0, parts, 0), new byte[SaveWire.ChunkSize], 0,
                out _, out var big, out _), "over 4 MiB");
        Equal(SaveWire.Reject.BadBounds, big, "big reason");

        // A declared size the peer cannot afford: 128 parts is the hard ceiling.
        Equal(SaveWire.AssembleStatus.Rejected,
            assembler.Accept(Header(3, SaveWire.ChunkSize, 0, SaveWire.MaxParts + 1, 0),
                new byte[SaveWire.ChunkSize], 0, out _, out var partsReason, out _), "too many parts");
        Equal(SaveWire.Reject.BadParts, partsReason, "parts reason");
    }

    private static void AssemblerBadParts()
    {
        var blob = MakeBlob(SaveWire.ChunkSize + 100);
        var assembler = new SaveWire.SaveAssembler();
        var status = assembler.Accept(Header(4, blob.Length, 0, 3, StoryWire.Fnv64(blob)),
            Slice(blob, 0, SaveWire.ChunkSize), 0, out _, out var reason, out var error);
        Equal(SaveWire.AssembleStatus.Rejected, status, "status");
        Equal(SaveWire.Reject.BadParts, reason, "reason");
        Check(error.Contains("expected 2"), "error was " + error);
    }

    private static void AssemblerBadEnvelope()
    {
        // Valid hash and length, but not a 7-bit-prefixed JsonUtility blob.
        var payload = Encoding.UTF8.GetBytes("plain text, not a save");
        var assembler = new SaveWire.SaveAssembler();
        var status = assembler.Accept(
            Header(11, payload.Length, 0, 1, StoryWire.Fnv64(payload)), payload, 0,
            out var blob, out var reason, out var error);
        Equal(SaveWire.AssembleStatus.Rejected, status, "status");
        Equal(SaveWire.Reject.BadEnvelope, reason, "reason");
        Check(blob is null, "no blob handed out");
        Check(error.Length > 0, "error text");
    }

    // ------------------------------------------------------------------ helpers

    private static SaveWire.SaveChunkHeader Header(uint seq, int total, int part, int parts, ulong wire) => new()
    {
        Seq = seq,
        SaveVersion = 4,
        Reserved = 0,
        Wire = wire,
        TotalBytes = total,
        Part = part,
        Parts = parts
    };

    /// <summary>A valid on-disk blob: 7-bit length prefix + exactly that many UTF-8 JSON bytes.</summary>
    private static byte[] MakeBlob(int jsonLength)
    {
        Check(jsonLength >= 3, "json too small");
        var json = new StringBuilder(jsonLength);
        json.Append('{').Append("\"x\":\"");
        while (json.Length < jsonLength - 2) json.Append('a');
        json.Append("\"}");
        var bytes = Encoding.UTF8.GetBytes(json.ToString());
        Equal(jsonLength, bytes.Length, "json length");

        var prefix = new List<byte>();
        var n = (uint)jsonLength;
        while (n >= 0x80)
        {
            prefix.Add((byte)(n | 0x80));
            n >>= 7;
        }

        prefix.Add((byte)n);
        var blob = new byte[prefix.Count + bytes.Length];
        prefix.CopyTo(blob, 0);
        Buffer.BlockCopy(bytes, 0, blob, prefix.Count, bytes.Length);
        return blob;
    }

    private static byte[] Slice(byte[] source, int offset, int length)
    {
        var slice = new byte[length];
        Buffer.BlockCopy(source, offset, slice, 0, length);
        return slice;
    }

    private static byte[] ReadFixture(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "local", "fixtures", name);
            if (File.Exists(candidate)) return File.ReadAllBytes(candidate);
        }

        throw new FileNotFoundException(
            $"fixture {name} not found under local/fixtures. Copy the read-only lab blobs first: " +
            $"mkdir -p local/fixtures && " +
            $"cp \"D:/seaofstars-online/local/save-backup-pre-two-client/{name}\" local/fixtures/");
    }

    /// <summary>The fixture tests are the memory-safety proof; a missing blob is a hard error, never
    /// a skip. Both files are checked before any test runs, so the exit code is 2 and the reason is
    /// the last thing on screen.</summary>
    private static bool FixturesPresent()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var folder = Path.Combine(dir.FullName, "local", "fixtures");
            if (File.Exists(Path.Combine(folder, "SOS_SaveSlot0.sos")) &&
                File.Exists(Path.Combine(folder, "SOS_SaveSlot99.sos")))
                return true;
        }

        return false;
    }

    private static SaveWire.SaveRequest ReadRequest(byte[] body)
    {
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        return SaveWire.ReadRequestBody(reader);
    }

    private static void ReadAck(byte[] body)
    {
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        SaveWire.ReadAckBody(reader, out _, out _, out _);
    }

    private static void Throws<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }

        throw new Exception(what + ": expected " + typeof(T).Name);
    }
}
