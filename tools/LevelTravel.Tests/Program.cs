using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SeaOfStarsOnline;

namespace SeaOfStarsOnline.Tests;

/// <summary>
/// Deterministic tests for <see cref="LevelTravelWire"/>. No game, no Unity, no clocks.
/// Exit code 0 means every test passed.
/// </summary>
internal static class Program
{
    private static int _passed;
    private static readonly List<string> Failures = new();

    private static int Main(string[] args)
    {
        Run("wire: handles 52..55 and not 51/56", Handles);
        Run("id: guids are trimmed and lowercased", Normalize);
        Run("id: SameId ignores case and padding", SameIdCase);
        Run("id: empty ids compare equal only to empty", SameIdEmpty);
        Run("kind: names cover load/switch/inlevel", KindNames);

        Run("commit: full load round-trips every field", CommitFullRoundTrip);
        Run("commit: additive switch round-trips", CommitSwitchRoundTrip);
        Run("commit: in-level round-trips", CommitInLevelRoundTrip);
        Run("commit: body stays under the 2 KiB cap", CommitBodySize);
        Run("commit: empty level guid is refused for load/switch", CommitEmptyLevel);
        Run("commit: switch without an entrance is refused", CommitSwitchNeedsEntrance);
        Run("commit: in-level needs a spawn and no level", CommitInLevelRules);
        Run("commit: unknown kind is refused", CommitBadKind);
        Run("commit: over-long guid is refused on write", CommitLongGuidWrite);
        Run("commit: over-long guid is refused on read", CommitLongGuidRead);
        Run("commit: over-long body is refused on read", CommitLongBody);
        Run("commit: guids are normalised on the wire", CommitNormalizes);
        Run("flags: composition and the inverted switch argument", FlagComposition);

        Run("ready: round-trips with a detail string", ReadyRoundTrip);
        Run("ready: detail is truncated on write", ReadyDetailTruncated);
        Run("ready: over-long detail is refused on read", ReadyDetailTooLong);

        Run("request: round-trips", RequestRoundTrip);
        Run("reject: round-trips and names reasons", RejectRoundTrip);

        Run("seq: equal is not newer", SeqEqual);
        Run("seq: ordinary ordering", SeqOrdering);
        Run("seq: uint wrap counts forward", SeqWrap);

        Run("ledger: a first commit applies", LedgerFirst);
        Run("ledger: an equal seq is a duplicate", LedgerDuplicate);
        Run("ledger: an older seq is stale", LedgerStale);
        Run("ledger: reset forgets the applied seq", LedgerReset);

        Run("ready-tracker: await then ready reports dt", TrackerReady);
        Run("ready-tracker: an unawaited peer never matches", TrackerUnawaited);
        Run("ready-tracker: a second ready is not a match", TrackerDoubleReady);
        Run("ready-tracker: 30 s deadline expires one peer only", TrackerExpiry);
        Run("ready-tracker: forget drops exactly one peer", TrackerForget);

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

    // ------------------------------------------------------------------ constants

    private const string Mooncradle = "304315e8f18ddf149a746e9ecb9db201";
    private const string Door = "0fb0a3c24d6c6454a9cdd2b8c597d4db";
    private const string Archivist = "bfe9060167f8f0b42ac1c56a554f16a5";

    // ------------------------------------------------------------------ helpers

    private static LevelTravelWire.TravelCommit ReadCommit(byte[] body)
    {
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        return LevelTravelWire.ReadCommitBody(reader);
    }

    private static LevelTravelWire.TravelReady ReadReady(byte[] body)
    {
        using var stream = new MemoryStream(body, writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        return LevelTravelWire.ReadReadyBody(reader);
    }

    private static LevelTravelWire.TravelCommit FullLoad() => new()
    {
        Seq = 7,
        SceneHash = 1407330037,
        Kind = LevelTravelWire.KindFullLoad,
        Flags = LevelTravelWire.BuildFlags(true, true, false, false, true),
        LevelGuid = Mooncradle,
        EntranceGuid = Door,
        SceneName = "Mooncradle_Art",
        SavepointId = 3,
        X = -58.5f,
        Y = -11.25f,
        Z = 32.75f,
        Orientation = 2
    };

    private static void MutateU16(byte[] body, int offset, ushort value)
    {
        body[offset] = (byte)value;
        body[offset + 1] = (byte)(value >> 8);
    }

    // ------------------------------------------------------------------ tests

    private static void Handles()
    {
        Check(LevelTravelWire.Handles(52), "52");
        Check(LevelTravelWire.Handles(53), "53");
        Check(LevelTravelWire.Handles(54), "54");
        Check(LevelTravelWire.Handles(55), "55");
        Check(!LevelTravelWire.Handles(51), "51 is StorySync loot");
        Check(!LevelTravelWire.Handles(56), "56 is SaveTransfer");
        Check(!LevelTravelWire.Handles(58), "58 is SaveTransfer");
    }

    private static void Normalize()
    {
        Equal(Mooncradle, LevelTravelWire.NormalizeGuid("  " + Mooncradle.ToUpperInvariant() + " "), "guid");
        Equal("", LevelTravelWire.NormalizeGuid(null), "null");
        Equal("", LevelTravelWire.NormalizeGuid("   "), "spaces");
        Equal("editmodescenes", LevelTravelWire.NormalizeGuid("EditModeScenes"), "non-hex id");
    }

    private static void SameIdCase()
    {
        Check(LevelTravelWire.SameId(Mooncradle.ToUpperInvariant(), Mooncradle), "case");
        Check(LevelTravelWire.SameId(" " + Door + " ", Door), "padding");
        Check(!LevelTravelWire.SameId(Mooncradle, Archivist), "different");
    }

    private static void SameIdEmpty()
    {
        Check(LevelTravelWire.SameId("", null), "both empty");
        Check(!LevelTravelWire.SameId("", Door), "one empty");
    }

    private static void KindNames()
    {
        Equal("load", LevelTravelWire.KindName(LevelTravelWire.KindFullLoad), "0");
        Equal("switch", LevelTravelWire.KindName(LevelTravelWire.KindAdditive), "1");
        Equal("inlevel", LevelTravelWire.KindName(LevelTravelWire.KindInLevel), "2");
        Equal("?9", LevelTravelWire.KindName(9), "unknown");
    }

    private static void CommitFullRoundTrip()
    {
        var written = FullLoad();
        var read = ReadCommit(LevelTravelWire.BuildCommitBody(written));

        Equal(written.Seq, read.Seq, "seq");
        Equal(written.SceneHash, read.SceneHash, "scene hash");
        Equal(LevelTravelWire.KindFullLoad, read.Kind, "kind");
        Equal(Mooncradle, read.LevelGuid, "level");
        Equal(Door, read.EntranceGuid, "entrance");
        Equal("Mooncradle_Art", read.SceneName, "scene name");
        Equal(3, read.SavepointId, "savepoint");
        Equal(-58.5f, read.X, "x");
        Equal(-11.25f, read.Y, "y");
        Equal(32.75f, read.Z, "z");
        Equal(2, read.Orientation, "orientation");
        Check(read.HasEntrance, "has entrance");
        Check(read.HasSpawn, "has spawn");
        Check(!read.IsBoat, "not boat");
        Check(!read.WarpParty, "no warp");
        Check(read.SwitchArg, "switch arg defaults to true");
        Check(LevelTravelWire.Validate(read) is null, "valid");
    }

    private static void CommitSwitchRoundTrip()
    {
        var written = new LevelTravelWire.TravelCommit
        {
            Seq = 9,
            SceneHash = 1,
            Kind = LevelTravelWire.KindAdditive,
            Flags = LevelTravelWire.BuildFlags(true, false, false, false, false),
            LevelGuid = Mooncradle,
            EntranceGuid = Door,
            SceneName = "Mooncradle_Gameplay"
        };

        var read = ReadCommit(LevelTravelWire.BuildCommitBody(written));
        Equal(LevelTravelWire.KindAdditive, read.Kind, "kind");
        Equal(Mooncradle, read.LevelGuid, "level");
        Equal(Door, read.EntranceGuid, "entrance");
        Check(read.HasEntrance, "has entrance");
        Check(!read.HasSpawn, "no spawn required for a switch");
        Check(!read.SwitchArg, "captured arg false survives the round trip");
        Check(LevelTravelWire.Validate(read) is null, "valid");
    }

    private static void CommitInLevelRoundTrip()
    {
        var written = new LevelTravelWire.TravelCommit
        {
            Seq = 11,
            Kind = LevelTravelWire.KindInLevel,
            Flags = LevelTravelWire.BuildFlags(false, true, false, false, true),
            LevelGuid = "",
            EntranceGuid = "",
            X = 1f,
            Y = 2f,
            Z = 3f,
            Orientation = 1
        };

        var read = ReadCommit(LevelTravelWire.BuildCommitBody(written));
        Equal(LevelTravelWire.KindInLevel, read.Kind, "kind");
        Equal("", read.LevelGuid, "no level");
        Equal(3f, read.Z, "z");
        Equal(1, read.Orientation, "orientation");
        Check(LevelTravelWire.Validate(read) is null, "valid");
    }

    private static void CommitBodySize()
    {
        var c = FullLoad();
        c.LevelGuid = new string('a', LevelTravelWire.MaxStringBytes);
        c.EntranceGuid = new string('b', LevelTravelWire.MaxStringBytes);
        c.SceneName = new string('c', LevelTravelWire.MaxStringBytes);
        var body = LevelTravelWire.BuildCommitBody(c);
        Check(body.Length < LevelTravelWire.MaxBodyBytes,
            $"body {body.Length} must stay under {LevelTravelWire.MaxBodyBytes}");
    }

    private static void CommitEmptyLevel()
    {
        foreach (var kind in new[] { LevelTravelWire.KindFullLoad, LevelTravelWire.KindAdditive })
        {
            var c = FullLoad();
            c.Kind = kind;
            c.LevelGuid = "";
            Check(LevelTravelWire.Validate(c) == "empty level guid", "kind " + kind);
        }
    }

    private static void CommitSwitchNeedsEntrance()
    {
        var c = FullLoad();
        c.Kind = LevelTravelWire.KindAdditive;
        c.EntranceGuid = "";
        c.Flags = LevelTravelWire.BuildFlags(false, true, false, false, true);
        Equal("switch without entrance", LevelTravelWire.Validate(c), "reason");
        Throws<InvalidDataException>(() => LevelTravelWire.BuildCommitBody(c), "write refuses it");
    }

    private static void CommitInLevelRules()
    {
        var noSpawn = new LevelTravelWire.TravelCommit
        {
            Kind = LevelTravelWire.KindInLevel,
            Flags = LevelTravelWire.BuildFlags(false, false, false, false, true)
        };
        Equal("in-level without spawn", LevelTravelWire.Validate(noSpawn), "spawn");

        var withLevel = noSpawn;
        withLevel.Flags = LevelTravelWire.BuildFlags(false, true, false, false, true);
        withLevel.LevelGuid = Mooncradle;
        Equal("in-level with a level guid", LevelTravelWire.Validate(withLevel), "level");
    }

    private static void CommitBadKind()
    {
        var c = FullLoad();
        c.Kind = 3;
        Equal("bad kind 3", LevelTravelWire.Validate(c), "reason");
    }

    private static void CommitLongGuidWrite()
    {
        var c = FullLoad();
        c.LevelGuid = new string('a', LevelTravelWire.MaxStringBytes + 1);
        Throws<InvalidDataException>(() => LevelTravelWire.BuildCommitBody(c), "too long");
    }

    private static void CommitLongGuidRead()
    {
        var body = LevelTravelWire.BuildCommitBody(FullLoad());
        // seq(4) + scene(4) + kind(1) + flags(1) = 10, then the level guid length prefix.
        MutateU16(body, 10, LevelTravelWire.MaxStringBytes + 1);
        Throws<InvalidDataException>(() => ReadCommit(body), "length over the cap");
    }

    private static void CommitLongBody()
    {
        var body = new byte[LevelTravelWire.MaxBodyBytes + 1];
        body[0] = LevelTravelWire.MsgCommit;
        Throws<InvalidDataException>(() => ReadCommit(body), "body over the cap");
    }

    private static void CommitNormalizes()
    {
        var c = FullLoad();
        c.LevelGuid = "  " + Mooncradle.ToUpperInvariant() + " ";
        c.EntranceGuid = Door.ToUpperInvariant();
        var read = ReadCommit(LevelTravelWire.BuildCommitBody(c));
        Equal(Mooncradle, read.LevelGuid, "level");
        Equal(Door, read.EntranceGuid, "entrance");
    }

    private static void FlagComposition()
    {
        Equal(0, (int)LevelTravelWire.BuildFlags(false, false, false, false, true), "switch arg true only");
        Equal((int)LevelTravelWire.FlagSwitchFalse,
            (int)LevelTravelWire.BuildFlags(false, false, false, false, false), "switch arg false");

        var all = LevelTravelWire.BuildFlags(true, true, true, true, true);
        Equal((int)(LevelTravelWire.FlagHasEntrance | LevelTravelWire.FlagHasSpawn |
                    LevelTravelWire.FlagIsBoat | LevelTravelWire.FlagWarpParty),
            (int)all, "all bits");

        var c = FullLoad();
        c.Flags = all;
        var read = ReadCommit(LevelTravelWire.BuildCommitBody(c));
        Check(read.HasEntrance && read.HasSpawn && read.IsBoat && read.WarpParty && read.SwitchArg, "decoded");
    }

    private static void ReadyRoundTrip()
    {
        var written = new LevelTravelWire.TravelReady
        {
            Seq = 42,
            Status = LevelTravelWire.StatusWrongSpawn,
            SceneHash = 99,
            LevelGuid = Mooncradle,
            X = -1.5f,
            Y = 2.25f,
            Z = 3f,
            Orientation = 3,
            Detail = "spawn d=2.40"
        };

        var read = ReadReady(LevelTravelWire.BuildReadyBody(written));
        Equal(42u, read.Seq, "seq");
        Equal(LevelTravelWire.StatusWrongSpawn, read.Status, "status");
        Equal(99u, read.SceneHash, "scene");
        Equal(Mooncradle, read.LevelGuid, "level");
        Equal(-1.5f, read.X, "x");
        Equal(2.25f, read.Y, "y");
        Equal(3f, read.Z, "z");
        Equal(3, read.Orientation, "orientation");
        Equal("spawn d=2.40", read.Detail, "detail");
    }

    private static void ReadyDetailTruncated()
    {
        var written = new LevelTravelWire.TravelReady
        {
            Seq = 1,
            LevelGuid = Mooncradle,
            Detail = new string('x', LevelTravelWire.MaxDetailBytes * 3)
        };

        var read = ReadReady(LevelTravelWire.BuildReadyBody(written));
        Equal(LevelTravelWire.MaxDetailBytes, read.Detail.Length, "truncated length");
    }

    private static void ReadyDetailTooLong()
    {
        var body = LevelTravelWire.BuildReadyBody(new LevelTravelWire.TravelReady { Seq = 1, Detail = "x" });
        // seq(4) + status(1) + scene(4) + levelLen(2) + level(32) + x/y/z(12) + dir(4) = 59
        var at = body.Length - 3;   // detailLen(2) + 1 byte of text
        MutateU16(body, at, LevelTravelWire.MaxDetailBytes + 1);
        Throws<InvalidDataException>(() => ReadReady(body), "detail over the cap");
    }

    private static void RequestRoundTrip()
    {
        var written = new LevelTravelWire.TravelRequest
        {
            Seq = 5,
            Kind = LevelTravelWire.KindAdditive,
            LevelGuid = Mooncradle.ToUpperInvariant(),
            EntranceGuid = Door,
            SceneHash = 7,
            X = 1f,
            Y = 2f,
            Z = 3f
        };

        using var stream = new MemoryStream(LevelTravelWire.BuildRequestBody(written), writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var read = LevelTravelWire.ReadRequestBody(reader);
        Equal(5u, read.Seq, "seq");
        Equal(LevelTravelWire.KindAdditive, read.Kind, "kind");
        Equal(Mooncradle, read.LevelGuid, "level");
        Equal(Door, read.EntranceGuid, "entrance");
        Equal(7u, read.SceneHash, "scene");
        Equal(3f, read.Z, "z");
    }

    private static void RejectRoundTrip()
    {
        var written = new LevelTravelWire.TravelReject
        {
            Seq = 8,
            Reason = LevelTravelWire.RejectBusy,
            Text = "host is transitioning"
        };

        using var stream = new MemoryStream(LevelTravelWire.BuildRejectBody(written), writable: false);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var read = LevelTravelWire.ReadRejectBody(reader);
        Equal(8u, read.Seq, "seq");
        Equal(LevelTravelWire.RejectBusy, read.Reason, "reason");
        Equal("host is transitioning", read.Text, "text");

        Equal("not-in-scene", LevelTravelWire.RejectName(LevelTravelWire.RejectNotInScene), "0");
        Equal("unknown-level", LevelTravelWire.RejectName(LevelTravelWire.RejectUnknownLevel), "1");
        Equal("busy", LevelTravelWire.RejectName(LevelTravelWire.RejectBusy), "2");
        Equal("not-host", LevelTravelWire.RejectName(LevelTravelWire.RejectNotHost), "3");
    }

    // ------------------------------------------------------------------ ordering

    private static void SeqEqual() => Check(!LevelTravelWire.IsNewer(7, 7), "equal");

    private static void SeqOrdering()
    {
        Check(LevelTravelWire.IsNewer(8, 7), "8>7");
        Check(!LevelTravelWire.IsNewer(7, 8), "7<8");
        Check(LevelTravelWire.IsNewer(1, 0), "1>0");
    }

    private static void SeqWrap()
    {
        Check(LevelTravelWire.IsNewer(0, uint.MaxValue), "0 after wrap");
        Check(LevelTravelWire.IsNewer(1, uint.MaxValue - 1), "1 after wrap");
        Check(!LevelTravelWire.IsNewer(uint.MaxValue, 0), "old value is not newer");
    }

    private static void LedgerFirst()
    {
        var ledger = new LevelTravelWire.CommitLedger();
        Equal(LevelTravelWire.CommitDecision.Apply, ledger.Accept(1), "first");
        ledger.MarkApplied(1);
        Equal(1u, ledger.Applied, "applied");
    }

    private static void LedgerDuplicate()
    {
        var ledger = new LevelTravelWire.CommitLedger();
        ledger.MarkApplied(4);
        Equal(LevelTravelWire.CommitDecision.Duplicate, ledger.Accept(4), "equal seq");
        Equal(4u, ledger.Applied, "unchanged");
    }

    private static void LedgerStale()
    {
        var ledger = new LevelTravelWire.CommitLedger();
        ledger.MarkApplied(4);
        Equal(LevelTravelWire.CommitDecision.Stale, ledger.Accept(3), "older");
        Equal(LevelTravelWire.CommitDecision.Apply, ledger.Accept(5), "newer");
    }

    private static void LedgerReset()
    {
        var ledger = new LevelTravelWire.CommitLedger();
        ledger.MarkApplied(9);
        ledger.Reset();
        Equal(0u, ledger.Applied, "cleared");
        Equal(LevelTravelWire.CommitDecision.Apply, ledger.Accept(1), "a new session starts over");
    }

    // ------------------------------------------------------------------ ready tracker

    private static void TrackerReady()
    {
        var tracker = new LevelTravelWire.ReadyTracker();
        tracker.Await(11, 3, now: 100.0);
        Check(tracker.IsAwaiting(11), "awaiting");
        Equal(1, tracker.Count, "count");

        Check(tracker.Ready(11, 104.5, out var seq, out var dt), "matched");
        Equal(3u, seq, "seq");
        Equal(4.5, dt, "dt");
        Equal(0, tracker.Count, "cleared");
    }

    private static void TrackerUnawaited()
    {
        var tracker = new LevelTravelWire.ReadyTracker();
        Check(!tracker.Ready(12, 1.0, out _, out _), "no entry");
    }

    private static void TrackerDoubleReady()
    {
        var tracker = new LevelTravelWire.ReadyTracker();
        tracker.Await(11, 1, now: 0.0);
        Check(tracker.Ready(11, 1.0, out _, out _), "first");
        Check(!tracker.Ready(11, 2.0, out _, out _), "second");
    }

    private static void TrackerExpiry()
    {
        var tracker = new LevelTravelWire.ReadyTracker();
        tracker.Await(11, 1, now: 0.0);
        tracker.Await(12, 2, now: 10.0);

        Equal(0, tracker.Expired(29.0).Count, "nothing at 29 s");
        var expired = tracker.Expired(30.0);
        Equal(1, expired.Count, "one at 30 s");
        Equal(11UL, expired[0].Peer, "the first peer");
        Equal(1u, expired[0].Seq, "its seq");
        Equal(30.0, expired[0].WaitedAt(30.0), "waited");
        Check(tracker.IsAwaiting(12), "the slow peer is still tracked");

        var next = tracker.Expired(40.0);
        Equal(1, next.Count, "the second peer");
        Equal(12UL, next[0].Peer, "peer");
        Equal(0, tracker.Count, "empty");
    }

    private static void TrackerForget()
    {
        var tracker = new LevelTravelWire.ReadyTracker();
        tracker.Await(11, 1, now: 0.0);
        tracker.Await(12, 2, now: 0.0);
        Check(tracker.Forget(11), "forgot");
        Check(!tracker.IsAwaiting(11), "gone");
        Check(tracker.IsAwaiting(12), "still there");
        Check(!tracker.Forget(11), "second forget is a no-op");
    }
}
