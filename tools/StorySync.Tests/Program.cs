using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SeaOfStarsOnline;

namespace SeaOfStarsOnline.Tests;

/// <summary>
/// Deterministic tests for <see cref="StoryWire"/>. No game, no Unity, no timing-dependent logic.
/// Exit code 0 means every test passed.
/// </summary>
internal static class Program
{
    private static int _passed;
    private static readonly List<string> Failures = new();

    private static int Main(string[] args)
    {
        Run("wire: handles the four story types only", Handles);
        Run("hash: FNV-1a 64 known vectors", HashVectors);
        Run("hash: hex is 16 lowercase chars", HashHex);
        Run("seq: equal is not newer", SeqEqual);
        Run("seq: ordinary ordering", SeqOrdering);
        Run("seq: uint wrap counts forward", SeqWrap);
        Run("chunk: part count boundaries", ChunkParts);
        Run("snapshot: payload round-trips", SnapshotPayloadRoundTrip);
        Run("snapshot: blackboard is sorted and deterministic", SnapshotPayloadSorted);
        Run("snapshot: UTF-8 ids survive", SnapshotPayloadUtf8);
        Run("snapshot: header round-trips", SnapshotHeaderRoundTrip);
        Run("snapshot: empty state is valid", SnapshotPayloadEmpty);

        Run("asm: single part completes", AssemblerSingle);
        Run("asm: 3 parts out of order completes", AssemblerMultiPart);
        Run("asm: duplicate part is ignored", AssemblerDuplicatePart);
        Run("asm: mixed header is rejected", AssemblerMixedHeader);
        Run("asm: wire hash mismatch is rejected", AssemblerBadHash);
        Run("asm: wrong chunk length is rejected", AssemblerBadLength);
        Run("asm: 10 s timeout expires a partial buffer", AssemblerTimeout);
        Run("asm: older seq is a duplicate", AssemblerOldSeq);

        Run("dialog: show round-trips with tokens", DialogRoundTrip);
        Run("dialog: close ignores tokens", DialogClose);
        Run("dialog: choice index round-trips", DialogChoice);
        Run("dialog: over-long string is rejected", DialogTooLong);
        Run("dialog: bad op is rejected", DialogBadOp);

        Run("loot: item/currency/time-rune/combat-move/conch round-trip", LootRoundTrip);
        Run("loot: bad kind is rejected", LootBadKind);

        Run("request: round-trips", RequestRoundTrip);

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

    // ------------------------------------------------------------------ tests

    private static void Handles()
    {
        Check(StoryWire.Handles(48), "48");
        Check(StoryWire.Handles(49), "49");
        Check(StoryWire.Handles(50), "50");
        Check(StoryWire.Handles(51), "51");
        Check(!StoryWire.Handles(47), "47");
        Check(!StoryWire.Handles(52), "52");
    }

    private static void HashVectors()
    {
        Equal(0xcbf29ce484222325UL, StoryWire.Fnv64(""), "empty");
        Equal(0xaf63dc4c8601ec8cUL, StoryWire.Fnv64("a"), "a");
        Equal(0x85944171f73967e8UL, StoryWire.Fnv64("foobar"), "foobar");
    }

    private static void HashHex()
    {
        var hex = StoryWire.Hex64(0x0A0B0C0D0E0F0102UL);
        Equal(16, hex.Length, "length");
        Equal("0a0b0c0d0e0f0102", hex, "value");
    }

    private static void SeqEqual() => Check(!StoryWire.IsNewer(7, 7), "equal");

    private static void SeqOrdering()
    {
        Check(StoryWire.IsNewer(8, 7), "8>7");
        Check(!StoryWire.IsNewer(7, 8), "7<8");
        Check(StoryWire.IsNewer(1, 0), "1>0");
    }

    private static void SeqWrap()
    {
        Check(StoryWire.IsNewer(0, uint.MaxValue), "0 after wrap");
        Check(StoryWire.IsNewer(1, uint.MaxValue - 1), "1 after wrap");
        Check(!StoryWire.IsNewer(uint.MaxValue, 0), "old value is not newer");
    }

    private static void ChunkParts()
    {
        Equal(1, StoryWire.PartsFor(0), "empty");
        Equal(1, StoryWire.PartsFor(1), "1 byte");
        Equal(1, StoryWire.PartsFor(StoryWire.ChunkSize), "exact chunk");
        Equal(2, StoryWire.PartsFor(StoryWire.ChunkSize + 1), "one over");
        Equal(3, StoryWire.PartsFor(StoryWire.ChunkSize * 2 + 5), "two over");
        Equal(59868, StoryWire.ChunkSize, "chunk size");
        Equal(32, StoryWire.SnapshotHeaderSize, "header");
    }

    private static void SnapshotPayloadRoundTrip()
    {
        var bb = new List<KeyValuePair<string, int>>
        {
            new("garlIsDead", 1),
            new("tower", 0)
        };
        var payload = StoryWire.BuildSnapshotPayload("QUJD", bb);
        StoryWire.ReadSnapshotPayload(payload, out var gpi, out var read);
        Equal("QUJD", gpi, "gpi");
        Equal(2, read.Count, "count");
        Equal("garlIsDead", read[0].Key, "key0");
        Equal(1, read[0].Value, "value0");
        Equal("tower", read[1].Key, "key1");
    }

    private static void SnapshotPayloadSorted()
    {
        var a = StoryWire.BuildSnapshotPayload("x", new List<KeyValuePair<string, int>>
        {
            new("z", 1), new("a", 2), new("m", 3)
        });
        var b = StoryWire.BuildSnapshotPayload("x", new List<KeyValuePair<string, int>>
        {
            new("a", 2), new("m", 3), new("z", 1)
        });
        Check(a.AsSpan().SequenceEqual(b), "same bytes for any input order");
        StoryWire.ReadSnapshotPayload(a, out _, out var read);
        Equal("a", read[0].Key, "sorted first");
        Equal("z", read[2].Key, "sorted last");
    }

    private static void SnapshotPayloadUtf8()
    {
        var payload = StoryWire.BuildSnapshotPayload("é", new List<KeyValuePair<string, int>>
        {
            new("clé", -3)
        });
        StoryWire.ReadSnapshotPayload(payload, out var gpi, out var read);
        Equal("é", gpi, "gpi utf8");
        Equal("clé", read[0].Key, "key utf8");
        Equal(-3, read[0].Value, "negative value");
    }

    private static void SnapshotHeaderRoundTrip()
    {
        var frame = new byte[StoryWire.SnapshotHeaderSize];
        var header = new StoryWire.SnapshotHeader
        {
            Seq = 0x11223344,
            SceneHash = 0xAABBCCDD,
            Wire = 0x0102030405060708,
            State = 0x1112131415161718,
            TotalBytes = 123456,
            Part = 3,
            Parts = 7
        };
        StoryWire.WriteSnapshotHeader(frame, 0, header);
        using var stream = new MemoryStream(frame, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var read = StoryWire.ReadSnapshotHeader(reader);
        Equal(header.Seq, read.Seq, "seq");
        Equal(header.SceneHash, read.SceneHash, "scene");
        Equal(header.Wire, read.Wire, "wire");
        Equal(header.State, read.State, "state");
        Equal(header.TotalBytes, read.TotalBytes, "total");
        Equal(header.Part, read.Part, "part");
        Equal(header.Parts, read.Parts, "parts");
        Equal(32, frame.Length, "header size");
    }

    private static void SnapshotPayloadEmpty()
    {
        var payload = StoryWire.BuildSnapshotPayload(null, null);
        StoryWire.ReadSnapshotPayload(payload, out var gpi, out var bb);
        Equal("", gpi, "gpi");
        Equal(0, bb.Count, "bb");
    }

    private static void AssemblerSingle()
    {
        var payload = Encoding.UTF8.GetBytes("hello snapshot");
        var header = Header(1, payload.Length, 0, 1, StoryWire.Fnv64(payload));
        var assembler = new StoryWire.SnapshotAssembler();
        var status = assembler.Accept(header, payload, 0, out var result, out var error);
        Equal(StoryWire.AssembleStatus.Complete, status, "status " + error);
        Check(result is not null && result.AsSpan().SequenceEqual(payload), "payload");
    }

    private static void AssemblerMultiPart()
    {
        var payload = Payload(StoryWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(payload);
        var parts = StoryWire.PartsFor(payload.Length);
        Equal(2, parts, "parts");
        var assembler = new StoryWire.SnapshotAssembler();

        var second = Slice(payload, StoryWire.ChunkSize, payload.Length - StoryWire.ChunkSize);
        var first = Slice(payload, 0, StoryWire.ChunkSize);
        Equal(StoryWire.AssembleStatus.Buffered,
            assembler.Accept(Header(5, payload.Length, 1, parts, wire), second, 0, out _, out _), "part 1");
        var status = assembler.Accept(
            Header(5, payload.Length, 0, parts, wire), first, 0, out var result, out var error);
        Equal(StoryWire.AssembleStatus.Complete, status, "status " + error);
        Check(result is not null && result.AsSpan().SequenceEqual(payload), "payload");
    }

    private static void AssemblerDuplicatePart()
    {
        var payload = Payload(StoryWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(payload);
        var assembler = new StoryWire.SnapshotAssembler();
        var first = Slice(payload, 0, StoryWire.ChunkSize);
        var header = Header(6, payload.Length, 0, 2, wire);
        Equal(StoryWire.AssembleStatus.Buffered, assembler.Accept(header, first, 0, out _, out _), "first");
        Equal(StoryWire.AssembleStatus.Duplicate, assembler.Accept(header, first, 0, out _, out _), "repeat");
        var second = Slice(payload, StoryWire.ChunkSize, payload.Length - StoryWire.ChunkSize);
        Equal(StoryWire.AssembleStatus.Complete,
            assembler.Accept(Header(6, payload.Length, 1, 2, wire), second, 0, out _, out _), "second");
    }

    private static void AssemblerMixedHeader()
    {
        var payload = Payload(StoryWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(payload);
        var assembler = new StoryWire.SnapshotAssembler();
        assembler.Accept(Header(7, payload.Length, 0, 2, wire),
            Slice(payload, 0, StoryWire.ChunkSize), 0, out _, out _);
        var status = assembler.Accept(Header(7, payload.Length, 1, 2, wire ^ 1),
            Slice(payload, StoryWire.ChunkSize, 100), 0, out _, out var error);
        Equal(StoryWire.AssembleStatus.Rejected, status, "status");
        Check(error.Contains("mixed"), "error was " + error);
    }

    private static void AssemblerBadHash()
    {
        var payload = Payload(64);
        var assembler = new StoryWire.SnapshotAssembler();
        var status = assembler.Accept(Header(8, payload.Length, 0, 1, 1234), payload, 0, out _, out var error);
        Equal(StoryWire.AssembleStatus.Rejected, status, "status");
        Check(error.Contains("wire hash"), "error was " + error);
    }

    private static void AssemblerBadLength()
    {
        var payload = Payload(64);
        var assembler = new StoryWire.SnapshotAssembler();
        var status = assembler.Accept(
            Header(9, payload.Length, 0, 1, StoryWire.Fnv64(payload)), Payload(63), 0, out _, out var error);
        Equal(StoryWire.AssembleStatus.Rejected, status, "status");
        Check(error.Contains("length"), "error was " + error);
    }

    private static void AssemblerTimeout()
    {
        var payload = Payload(StoryWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(payload);
        var assembler = new StoryWire.SnapshotAssembler();
        assembler.Accept(Header(10, payload.Length, 0, 2, wire),
            Slice(payload, 0, StoryWire.ChunkSize), 0, out _, out _);
        var second = Slice(payload, StoryWire.ChunkSize, 100);
        var status = assembler.Accept(Header(10, payload.Length, 1, 2, wire), second, 10.5, out _, out var error);
        Equal(StoryWire.AssembleStatus.Rejected, status, "status");
        Check(error.Contains("timeout"), "error was " + error);
    }

    private static void AssemblerOldSeq()
    {
        var payload = Payload(StoryWire.ChunkSize + 100);
        var wire = StoryWire.Fnv64(payload);
        var assembler = new StoryWire.SnapshotAssembler();
        assembler.Accept(Header(20, payload.Length, 0, 2, wire),
            Slice(payload, 0, StoryWire.ChunkSize), 0, out _, out _);
        var status = assembler.Accept(Header(19, payload.Length, 1, 2, wire),
            Slice(payload, StoryWire.ChunkSize, 100), 0, out _, out var error);
        Equal(StoryWire.AssembleStatus.Duplicate, status, "status");
        Check(error.Contains("old seq"), "error was " + error);
    }

    private static StoryWire.SnapshotHeader Header(uint seq, int total, int part, int parts, ulong wire) => new()
    {
        Seq = seq,
        SceneHash = 0xABCD,
        Wire = wire,
        State = 0x1234,
        TotalBytes = total,
        Part = part,
        Parts = parts
    };

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++) bytes[i] = (byte)(i * 31 + 7);
        return bytes;
    }

    private static byte[] Slice(byte[] source, int offset, int length)
    {
        var slice = new byte[length];
        Buffer.BlockCopy(source, offset, slice, 0, length);
        return slice;
    }

    private static void DialogRoundTrip()
    {
        var effect = new StoryWire.DialogEffect
        {
            Seq = 42,
            SceneHash = 0xDEADBEEF,
            Op = StoryWire.OpShow,
            HostBoxId = 7,
            DataId = "dlg_unique",
            CharId = "ZALE",
            Tokens = new List<KeyValuePair<string, string>>
            {
                new("{0}", "Zale"),
                new("{1}", "é")
            }
        };
        var read = ReadDialog(StoryWire.BuildDialogBody(effect));
        Equal(42u, read.Seq, "seq");
        Equal(0xDEADBEEFu, read.SceneHash, "scene");
        Equal(StoryWire.OpShow, read.Op, "op");
        Equal(7u, read.HostBoxId, "box");
        Equal("dlg_unique", read.DataId, "data");
        Equal("ZALE", read.CharId, "char");
        Equal(2, read.Tokens.Count, "tokens");
        Equal("{1}", read.Tokens[1].Key, "token key");
        Equal("é", read.Tokens[1].Value, "token value");
    }

    private static void DialogClose()
    {
        var effect = new StoryWire.DialogEffect
        {
            Seq = 2,
            Op = StoryWire.OpClose,
            HostBoxId = 9,
            DataId = "ignored",
            Tokens = new List<KeyValuePair<string, string>> { new("a", "b") }
        };
        var read = ReadDialog(StoryWire.BuildDialogBody(effect));
        Equal(StoryWire.OpClose, read.Op, "op");
        Equal(9u, read.HostBoxId, "box");
    }

    private static void DialogChoice()
    {
        var read = ReadDialog(StoryWire.BuildDialogBody(new StoryWire.DialogEffect
        {
            Seq = 3, Op = StoryWire.OpChoice, HostBoxId = 4, ChoiceIndex = 2
        }));
        Equal(2, read.ChoiceIndex, "index");
    }

    private static void DialogTooLong()
    {
        var effect = new StoryWire.DialogEffect
        {
            Seq = 1, Op = StoryWire.OpLine, HostBoxId = 1,
            DataId = new string('x', StoryWire.MaxStringBytes + 1)
        };
        Throws<InvalidDataException>(() => StoryWire.BuildDialogBody(effect), "too long");
    }

    private static void DialogBadOp()
    {
        var body = StoryWire.BuildDialogBody(new StoryWire.DialogEffect
        {
            Seq = 1, Op = StoryWire.OpShow, HostBoxId = 1, DataId = "d"
        });
        body[8] = 9;
        Throws<InvalidDataException>(() => ReadDialog(body), "bad op");
    }

    private static void LootRoundTrip()
    {
        var effect = new StoryWire.LootEffect
        {
            Seq = 11,
            SceneHash = 3,
            CharId = "VALERE",
            ChestKey = "chest-guid",
            Grants = new List<StoryWire.LootGrant>
            {
                new() { Kind = StoryWire.LootItem, Id = "item-guid", Quantity = 2 },
                new() { Kind = StoryWire.LootCurrency, Id = "gold", Quantity = 150 },
                new() { Kind = StoryWire.LootTimeRune, Id = "rune-guid", Quantity = 1 },
                new() { Kind = StoryWire.LootCombatMove, Id = "move-id", Quantity = 0 },
                new() { Kind = StoryWire.LootConch, Id = "conch-guid", Quantity = 0 },
                new() { Kind = StoryWire.LootNone, Id = "", Quantity = 0 }
            }
        };
        var read = ReadLoot(StoryWire.BuildLootBody(effect));
        Equal(11u, read.Seq, "seq");
        Equal("VALERE", read.CharId, "char");
        Equal("chest-guid", read.ChestKey, "chest");
        Equal(6, read.Grants.Count, "grants");
        Equal(StoryWire.LootCurrency, read.Grants[1].Kind, "kind1");
        Equal("gold", read.Grants[1].Id, "id1");
        Equal(150, read.Grants[1].Quantity, "qty1");
        Equal(StoryWire.LootConch, read.Grants[4].Kind, "kind4");
    }

    private static void LootBadKind()
    {
        var body = StoryWire.BuildLootBody(new StoryWire.LootEffect
        {
            Seq = 1,
            ChestKey = "c",
            Grants = new List<StoryWire.LootGrant> { new() { Kind = StoryWire.LootItem, Id = "i", Quantity = 1 } }
        });
        // kind byte sits after seq(4) + scene(4) + charLen(2) + chestLen(2) + chest + count(2)
        var offset = 4 + 4 + 2 + 2 + 1 + 2;
        body[offset] = 99;
        Throws<InvalidDataException>(() => ReadLoot(body), "bad kind");
    }

    private static void RequestRoundTrip()
    {
        var body = StoryWire.BuildRequestBody(0x11223344, 77);
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        StoryWire.ReadRequestBody(reader, out var scene, out var seq);
        Equal(0x11223344u, scene, "scene");
        Equal(77u, seq, "seq");
    }

    private static StoryWire.DialogEffect ReadDialog(byte[] body)
    {
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        return StoryWire.ReadDialogBody(reader);
    }

    private static StoryWire.LootEffect ReadLoot(byte[] body)
    {
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        return StoryWire.ReadLootBody(reader);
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
