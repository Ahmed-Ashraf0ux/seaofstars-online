using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SeaOfStarsOnline.Net;

namespace SteamPeer;

/// <summary>
/// Minimal Steam peer for the two-account test: creates or joins a Spacewar (AppID 480) lobby and
/// speaks the mod's session frames (Hello / Input / Pose) over ISteamNetworkingMessages. It runs on
/// a second machine or VM with nothing but the Steam client installed, so the game does not have to
/// run there. The game on the other machine logs it as a normal peer.
/// </summary>
internal static class Program
{
    private const byte ProtocolVersion = 1;
    private const byte MsgHello = 1;
    private const byte MsgInput = 4;
    private const byte MsgPose = 5;
    private const byte ChannelData = 0;
    private const byte ChannelControl = 1;

    private static readonly Dictionary<ulong, double> LastHeard = new();
    private static readonly HashSet<ulong> Accepted = new();
    private static readonly List<ulong> Members = new();
    private static ulong _lobby;
    private static ulong _localId;
    private static string _characterId = "VALERE";
    private static string _scene = "Mooncradle_Art";
    private static long _helloSent, _inputSent, _helloRecv, _inputRecv, _poseRecv;
    private static double _nextHello, _nextInput, _nextPose, _nextStatus;
    private static bool _peerSeen;
    private static double _deadline = double.MaxValue;

    private static int Main(string[] args)
    {
        if (args.Length == 0 || (args[0] != "host" && args[0] != "join"))
        {
            Console.WriteLine("usage: SteamPeer host <lobbyKey> [--seconds N] [--name X] [--char ZALE]");
            Console.WriteLine("       SteamPeer join <lobbyId> <lobbyKey> [--seconds N] [--name X] [--char VALERE]");
            return 2;
        }

        var mode = args[0];
        var key = mode == "host" ? Arg(args, 1, "soso1") : Arg(args, 2, "soso1");
        var lobbyId = mode == "join" ? Arg(args, 1, "") : "";
        var seconds = int.TryParse(GetOption(args, "--seconds"), out var s) ? s : 0;
        var name = GetOption(args, "--name") ?? Environment.MachineName;
        _characterId = GetOption(args, "--char") ?? _characterId;

        var dll = GetOption(args, "--dll") ?? Path.Combine(AppContext.BaseDirectory, "steam_api64.dll");
        if (!File.Exists(dll))
        {
            Console.WriteLine($"RESULT: FAIL steam_api64.dll not found: {dll}");
            return 1;
        }

        var steam = SteamApi.TryLoad(dll, out var error);
        if (steam is null)
        {
            Console.WriteLine($"RESULT: FAIL {error}");
            return 1;
        }

        _localId = steam.LocalSteamId;
        Console.WriteLine($"PEER steamid={_localId} dll={dll}");

        if (mode == "host") CreateLobby(steam, key);
        else JoinLobby(steam, lobbyId, key);
        if (_lobby == 0) return 1;

        if (seconds > 0) _deadline = Now() + seconds;
        Console.WriteLine($"PEER lobby={_lobby} mode={mode} running");

        while (Now() < _deadline)
        {
            PumpCallbacks(steam);
            PollMembership(steam);
            Drain(steam, ChannelControl);
            Drain(steam, ChannelData);
            SendFrames(steam);
            Status();
            System.Threading.Thread.Sleep(10);

            if (_peerSeen && seconds > 0 && Now() > _deadline - seconds + 5) break;
        }

        steam.SetRichPresence("connect", "");
        steam.SetRichPresence("status", "");
        steam.LeaveLobby(_lobby);
        steam.Dispose();
        Console.WriteLine($"RESULT: {(_peerSeen ? "PASS" : "FAIL")} peerSeen={_peerSeen} helloRecv={_helloRecv} inputRecv={_inputRecv} poseRecv={_poseRecv}");
        return _peerSeen ? 0 : 1;
    }

    private static void CreateLobby(SteamApi steam, string key)
    {
        var call = steam.CreateLobby(1, 4);
        var deadline = Now() + 10;
        while (Now() < deadline)
        {
            if (steam.IsCallCompleted(call, out var failed)) break;
            System.Threading.Thread.Sleep(50);
        }

        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(64);
        try
        {
            if (!steam.GetCallResult(call, buffer, 64, 513, out var callFailed) || callFailed)
            {
                Console.WriteLine("RESULT: FAIL CreateLobby call result");
                return;
            }

            var result = System.Runtime.InteropServices.Marshal.ReadInt32(buffer);
            _lobby = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(buffer, 8);
            if (result != 1 || _lobby == 0)
            {
                Console.WriteLine($"RESULT: FAIL CreateLobby result={result}");
                return;
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }

        Console.WriteLine($"PEER lobby tag set={steam.SetLobbyData(_lobby, "soso", key)}");
        steam.SetLobbyJoinable(_lobby, true);
        steam.SetRichPresence("connect", "+connect_lobby " + _lobby);
        steam.SetRichPresence("status", "Sea of Stars Online (peer)");
        Console.WriteLine($"PEER LOBBY_ID={_lobby}");
    }

    private static void JoinLobby(SteamApi steam, string lobbyId, string key)
    {
        if (!ulong.TryParse(lobbyId, out var lobby))
        {
            Console.WriteLine($"RESULT: FAIL bad lobby id '{lobbyId}'");
            return;
        }

        var call = steam.JoinLobby(lobby);
        var deadline = Now() + 10;
        while (Now() < deadline)
        {
            if (steam.IsCallCompleted(call, out _)) break;
            System.Threading.Thread.Sleep(50);
        }

        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(64);
        try
        {
            if (!steam.GetCallResult(call, buffer, 64, 504, out var callFailed) || callFailed)
            {
                Console.WriteLine("RESULT: FAIL JoinLobby call result");
                return;
            }

            var joined = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(buffer, 0);
            var response = System.Runtime.InteropServices.Marshal.ReadInt32(buffer, 16);
            if (response != 1 || joined == 0)
            {
                Console.WriteLine($"RESULT: FAIL JoinLobby response={response}");
                return;
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }

        _lobby = lobby;
        var tag = steam.GetLobbyData(lobby, "soso");
        Console.WriteLine($"PEER joined={_lobby} tag={tag ?? "<none>"} expected={key}");
    }

    private static void PumpCallbacks(SteamApi steam)
    {
        steam.RunCallbacks(
            (callback, param, size) =>
            {
                if (callback == 1251)
                {
                    var peer = steam.SteamIdFromIdentity(param);
                    if (peer != 0 && peer != _localId && steam.AcceptSession(peer))
                    {
                        Accepted.Add(peer);
                        Console.WriteLine($"PEER accepted session from {peer}");
                    }
                }
                else if (callback == 1252)
                {
                    Console.WriteLine("PEER session failed callback");
                }
            },
            (call, callback, buffer) => { });
    }

    private static void PollMembership(SteamApi steam)
    {
        var count = steam.LobbyMemberCount(_lobby);
        Members.Clear();
        for (var i = 0; i < count; i++) Members.Add(steam.LobbyMemberByIndex(_lobby, i));

        foreach (var member in Members)
        {
            if (member == _localId || Accepted.Contains(member)) continue;
            if (steam.AcceptSession(member))
            {
                Accepted.Add(member);
                Console.WriteLine($"PEER accepted session from {member}");
            }
        }
    }

    private static void Drain(SteamApi steam, byte channel)
    {
        steam.Receive(channel, (peer, payload) =>
        {
            if (peer == _localId) return;
            if (!Members.Contains(peer)) return;
            if (payload.Length < 3 || payload[0] != (byte)'S') return;
            LastHeard[peer] = Now();

            var type = payload[2];
            if (type == MsgHello)
            {
                _helloRecv++;
                _peerSeen = true;
                Console.WriteLine($"PEER hello from {peer} ({payload.Length}B)");
            }
            else if (type == MsgInput)
            {
                _inputRecv++;
            }
            else if (type == MsgPose)
            {
                _poseRecv++;
            }
        });
    }

    private static void SendFrames(SteamApi steam)
    {
        var now = Now();
        if (now >= _nextHello)
        {
            _nextHello = now + 1.0;
            using var ms = new MemoryStream(64);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(ProtocolVersion);
            WriteString(w, Environment.MachineName);
            WriteString(w, _characterId);
            w.Write(HashScene(_scene));
            WriteString(w, _scene);
            var frame = Frame(MsgHello, ms.ToArray());
            SendToAll(steam, ChannelControl, reliable: true, frame);

            _helloSent++;
        }

        if (now >= _nextInput && Members.Count > 1)
        {
            _nextInput = now + 1.0 / 30.0;
            var frame = new byte[3 + 12];
            frame[0] = (byte)'S';
            frame[1] = ProtocolVersion;
            frame[2] = MsgInput;
            BitConverter.GetBytes(0f).CopyTo(frame, 3);
            BitConverter.GetBytes(0f).CopyTo(frame, 7);
            BitConverter.GetBytes(0u).CopyTo(frame, 11);
            SendToAll(steam, ChannelData, reliable: false, frame);
            _inputSent++;
        }

        if (now >= _nextPose && Members.Count > 1)
        {
            _nextPose = now + 0.2;
            var frame = new byte[3 + 12];
            frame[0] = (byte)'S';
            frame[1] = ProtocolVersion;
            frame[2] = MsgPose;
            BitConverter.GetBytes(0f).CopyTo(frame, 3);
            BitConverter.GetBytes(0f).CopyTo(frame, 7);
            BitConverter.GetBytes(0f).CopyTo(frame, 11);
            SendToAll(steam, ChannelData, reliable: false, frame);
        }
    }

    private static void SendToAll(SteamApi steam, byte channel, bool reliable, byte[] frame)
    {
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(frame, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            var pointer = handle.AddrOfPinnedObject();
            foreach (var member in Members)
            {
                if (member != _localId) { var r = steam.Send(member, channel, reliable, pointer, (uint)frame.Length); if (r != SteamApi.SendResult.Ok && Environment.GetEnvironmentVariable("PEER_VERBOSE") == "1") Console.WriteLine($"PEER send {channel} -> {(int)r}"); }
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private static void Status()
    {
        var now = Now();
        if (now < _nextStatus) return;
        _nextStatus = now + 10;
        Console.WriteLine($"PEER t={now:F0} members={Members.Count} helloOut={_helloSent} inputOut={_inputSent} helloIn={_helloRecv} inputIn={_inputRecv} poseIn={_poseRecv}");
    }

    private static byte[] Frame(byte type, byte[] body)
    {
        var frame = new byte[3 + body.Length];
        frame[0] = (byte)'S';
        frame[1] = ProtocolVersion;
        frame[2] = type;
        Buffer.BlockCopy(body, 0, frame, 3, body.Length);
        return frame;
    }

    private static void WriteString(BinaryWriter w, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? "");
        var length = Math.Min(bytes.Length, 200);
        w.Write((byte)length);
        w.Write(bytes, 0, length);
    }

    private static uint HashScene(string name)
    {
        unchecked
        {
            uint hash = 2166136261;
            foreach (var c in name)
            {
                hash ^= c;
                hash *= 16777619;
            }

            return hash;
        }
    }

    private static string Arg(string[] args, int index, string fallback) =>
        args.Length > index && !args[index].StartsWith("--") ? args[index] : fallback;

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == name) return args[i + 1];
        }

        return null;
    }

    private static double Now() => Environment.TickCount64 / 1000.0;
}
