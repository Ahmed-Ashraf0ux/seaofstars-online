using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SeaOfStarsOnline.Net;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>One remote player as this session knows them.</summary>
internal sealed class PeerInfo
{
    public ulong Id;
    public byte Index;
    public string Name = "";
    public string CharacterId = "";
    public uint SceneHash;
    public string SceneName = "";
    public bool Connected;
    public double LastHeard;
    public double LastPoseAt;
    public Vector3 Pose;
    public long InputFrames;
    public long PoseFrames;
}

/// <summary>
/// Session protocol on top of either transport. Every peer announces its player index, the party
/// character it owns and the map it is on, then streams input and pose; the lobby owner is simply
/// the host and owns player index 0. Multi-peer: a host can carry two remote players (3 humans).
/// </summary>
internal sealed class Session : IDisposable
{
    public const byte ProtocolVersion = 2;

    private const byte MsgHello = 1;
    private const byte MsgBye = 3;
    private const byte MsgInput = 4;
    private const byte MsgPose = 5;
    private const byte ChannelData = 0;
    private const byte ChannelControl = 1;

    private readonly ITransport _transport;
    private readonly string _localName;
    private readonly string _lobbyKey;
    private readonly List<PeerInfo> _peers = new();
    private readonly HashSet<ulong> _seenPeers = new();
    private double _nextHello;
    private double _lastHelloSent;
    private double _nextPose;
    private double _nextDebugLog;
    private bool _saidBye;
    private int _frameLog;

    public Session(ITransport transport, string localName, string lobbyKey)
    {
        _transport = transport;
        _localName = localName;
        _lobbyKey = lobbyKey;
        transport.Received += OnEnvelope;
    }

    public ITransport Transport => _transport;

    /// <summary>Peers in handshake order. GameSync reads this to bind each remote character.</summary>
    public IReadOnlyList<PeerInfo> Peers => _peers;

    /// <summary>Player index of this machine: 0 = host, 1.. = guests. Set by the plugin.</summary>
    public byte LocalPlayerIndex { get; set; }

    /// <summary>The oldest connected peer. Compatibility surface for the single-remote path; the
    /// multi-slot binder iterates <see cref="Peers"/> instead.</summary>
    private PeerInfo? Primary
    {
        get
        {
            PeerInfo? best = null;
            foreach (var peer in _peers)
            {
                if (!peer.Connected) continue;
                if (best is null || peer.Index < best.Index) best = peer;
            }

            return best;
        }
    }

    public bool Connected => Primary is not null;
    public ulong PeerId => Primary?.Id ?? 0;
    public string PeerName => Primary?.Name ?? "";
    public string PeerCharacterId => Primary?.CharacterId ?? "";
    public uint PeerSceneHash => Primary?.SceneHash ?? 0;
    public string PeerSceneName => Primary?.SceneName ?? "";
    public PeerInfo? PrimaryPeer => Primary;

    public Vector3 PeerPosition => Primary?.Pose ?? Vector3.zero;
    public double PeerPositionAt => Primary?.LastPoseAt ?? 0;

    public long PosesReceived { get; private set; }
    public long PosesSent { get; private set; }
    public bool Disposed { get; private set; }

    public event Action? PeerConnected;
    public event Action? PeerLost;

    /// <summary>Local character identity, refreshed by <see cref="GameSync"/> each tick.</summary>
    public string LocalCharacterId { get; set; } = "";
    public uint LocalSceneHash { get; set; }
    public string LocalSceneName { get; set; } = "";

    public void Tick(double now)
    {
        if (Disposed) return;
        _transport.Poll();

        if (Environment.TickCount64 / 1000.0 >= _nextDebugLog)
        {
            _nextDebugLog = Environment.TickCount64 / 1000.0 + 5;
            // Old prefix first (QA contract), new counters appended.
            Diag.Log($"session: connected={Connected} peer={PeerId} members={_transport.Members.Length} " +
                     $"inputIn={InputSync.FramesReceived} inputOut={InputSync.FramesSent} " +
                     $"localChar='{LocalCharacterId}' scene='{LocalSceneName}' " +
                     $"peers={_peers.Count} connectedPeers={CountConnected()}");
        }

        if (now >= _nextHello)
        {
            _nextHello = now + (Connected ? 2.0 : 0.5);
            SendHello();
        }

        for (var i = _peers.Count - 1; i >= 0; i--)
        {
            var peer = _peers[i];
            // 20 s tolerance: IL2CPP level loads and slower WiFi relays can pause traffic >8 s.
            if (!peer.Connected || now - peer.LastHeard <= 20.0) continue;

            peer.Connected = false;
            Diag.Log($"session: peer {peer.Id} timed out at t={now:F2}") ;
            if (peer.Index == 0 || peer == Primary) PeerLost?.Invoke();
        }
    }

    private int CountConnected()
    {
        var count = 0;
        foreach (var peer in _peers)
        {
            if (peer.Connected) count++;
        }

        return count;
    }

    private void SendHello()
    {
        if (Now() - _lastHelloSent < 0.25) return;
        _lastHelloSent = Now();

        using var ms = new MemoryStream(64);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(ProtocolVersion);
        w.Write(LocalPlayerIndex);
        WriteString(w, _localName);
        WriteString(w, LocalCharacterId);
        w.Write(LocalSceneHash);
        WriteString(w, LocalSceneName);

        var payload = Frame(MsgHello, ms.ToArray());
        foreach (var member in _transport.Members)
        {
            if (member == _transport.LocalId) continue;
            _transport.Send(member, ChannelControl, reliable: true, payload);
        }
    }

    /// <summary>Sends the position of the body this player owns, at 5 Hz, to every peer.</summary>
    public void SendPose(Vector3 position, double now)
    {
        if (Disposed || now < _nextPose) return;
        _nextPose = now + 0.2;
        var payload = new byte[3 + 12];
        payload[0] = (byte)'S';
        payload[1] = ProtocolVersion;
        payload[2] = MsgPose;
        BitConverter.GetBytes(position.x).CopyTo(payload, 3);
        BitConverter.GetBytes(position.y).CopyTo(payload, 7);
        BitConverter.GetBytes(position.z).CopyTo(payload, 11);
        foreach (var peer in _peers)
        {
            if (peer.Connected) _transport.Send(peer.Id, ChannelData, reliable: false, payload);
        }

        PosesSent++;
    }

    /// <summary>Sends one input frame for the character this player owns, to every peer.</summary>
    public void SendInput(float x, float y, uint held, uint down)
    {
        if (Disposed || !Connected) return;
        var payload = new byte[3 + 12];
        payload[0] = (byte)'S';
        payload[1] = ProtocolVersion;
        payload[2] = MsgInput;
        BitConverter.GetBytes(x).CopyTo(payload, 3);
        BitConverter.GetBytes(y).CopyTo(payload, 7);
        BitConverter.GetBytes(held | down).CopyTo(payload, 11);
        foreach (var peer in _peers)
        {
            if (peer.Connected) _transport.Send(peer.Id, ChannelData, reliable: false, payload);
        }
    }

    private void OnEnvelope(Envelope envelope)
    {
        if (Disposed) return;
        if (envelope.Payload.Length < 3) return;
        if (envelope.Payload[0] != (byte)'S' || envelope.Payload[1] != ProtocolVersion)
        {
            Diag.Log($"session: dropped frame proto={envelope.Payload[1]} (want {ProtocolVersion})");
            return;
        }

        var type = envelope.Payload[2];
        if (_frameLog++ < 24) Diag.Log($"frame: type={type} len={envelope.Payload.Length} peer={envelope.Peer}");

        var body = new MemoryStream(envelope.Payload, 3, envelope.Payload.Length - 3, writable: false);
        using var r = new BinaryReader(body, Encoding.UTF8);
        try
        {
            switch (type)
            {
                case MsgHello: HandleHello(envelope.Peer, r); break;
                case MsgInput: HandleInput(envelope.Peer, r); break;
                case MsgPose: HandlePose(envelope.Peer, r); break;
                case MsgBye: HandleBye(envelope.Peer); break;
                default:
                    // Subsystem channels: encounter/combat and world actors own their own types.
                    if (EncounterSync.Handles(type))
                    {
                        EncounterSync.TryHandle(type, r);
                    }
                    else if (StorySync.Handles(type))
                    {
                        StorySync.TryHandle(type, r, envelope.Peer);
                    }
                    else if (LevelTravel.Handles(type))
                    {
                        LevelTravel.TryHandle(type, r, envelope.Peer);
                    }
                    else if (SaveTransfer.Handles(type))
                    {
                        // S5 save transfer owns 56..58; LevelTravel owns 52..55 and dispatches first.
                        SaveTransfer.TryHandle(type, r, envelope.Peer);
                    }
                    else if (WorldCoopSync.Handles(type))
                    {
                        WorldCoopSync.TryHandle(type, r, envelope.Peer);
                    }
                    else if (!ActorSync.TryHandle(type, r, envelope.Peer))
                    {
                        Diag.Log($"session: unknown message type {type} from {envelope.Peer}");
                    }

                    break;
            }
        }
        catch (EndOfStreamException)
        {
            Diag.Log($"session: truncated message type {type} from {envelope.Peer}");
        }
        catch (Exception ex)
        {
            Diag.Log($"session: handler {type} failed: {Diag.Describe(ex)}");
        }
    }

    private void HandleHello(ulong peerId, BinaryReader r)
    {
        var protocol = r.ReadByte();
        var index = r.ReadByte();
        var name = ReadString(r);
        var characterId = ReadString(r);
        var sceneHash = r.ReadUInt32();
        var sceneName = ReadString(r);
        if (protocol != ProtocolVersion) return;

        var peer = Find(peerId);
        var isNew = peer is null;
        if (peer is null)
        {
            peer = new PeerInfo { Id = peerId };
            _peers.Add(peer);
            _peers.Sort((a, b) => a.Index.CompareTo(b.Index));
            _seenPeers.Add(peerId);
        }

        peer.Index = index;
        peer.Name = name;
        var charChanged = peer.CharacterId != characterId;
        peer.CharacterId = characterId;
        peer.SceneHash = sceneHash;
        peer.SceneName = sceneName;
        peer.Connected = true;
        peer.LastHeard = Now();

        if (charChanged && !isNew)
            Diag.Log($"session: peer {peerId} char='{characterId}' (announced)");
        var wasDisconnected = !peer.Connected && !isNew;
        if (isNew || wasDisconnected)
        {
            Diag.Log($"session: peer {peerId} {(isNew ? "seen" : "back")} index={index} '{name}' char='{characterId}' " +
                     $"scene='{sceneName}' at t={Now():F2} local={_transport.LocalId}");
            if (isNew) PeerConnected?.Invoke();
        }
    }

    private void HandleInput(ulong peerId, BinaryReader r)
    {
        var x = r.ReadSingle();
        var y = r.ReadSingle();
        var buttons = r.ReadUInt32();
        var peer = Find(peerId);
        if (peer is null) return;
        peer.LastHeard = Now();
        peer.InputFrames++;

        // Single-remote input path: the primary peer's stream drives the bound character. The
        // multi-slot binder routes per player once it lands.
        if (peer == Primary) InputSync.Apply(x, y, buttons);
    }

    private void HandlePose(ulong peerId, BinaryReader r)
    {
        var x = r.ReadSingle();
        var y = r.ReadSingle();
        var z = r.ReadSingle();
        var peer = Find(peerId);
        if (peer is null) return;
        peer.Pose = new Vector3(x, y, z);
        peer.LastPoseAt = Now();
        peer.LastHeard = peer.LastPoseAt;
        peer.PoseFrames++;
        PosesReceived++;
    }

    private void HandleBye(ulong peerId)
    {
        var peer = Find(peerId);
        if (peer is null) return;
        Diag.Log($"session: peer {peerId} said goodbye");
        peer.Connected = false;
        PeerLost?.Invoke();
    }

    private PeerInfo? Find(ulong peerId)
    {
        foreach (var peer in _peers)
        {
            if (peer.Id == peerId) return peer;
        }

        return null;
    }

    public void SayGoodbye()
    {
        if (_saidBye) return;
        _saidBye = true;
        var payload = Frame(MsgBye, Array.Empty<byte>());
        foreach (var peer in _peers)
        {
            if (peer.Connected) _transport.Send(peer.Id, ChannelControl, reliable: true, payload);
        }
    }

    public void Dispose()
    {
        if (Disposed) return;
        SayGoodbye();
        Disposed = true;
        _transport.Received -= OnEnvelope;
        _transport.Dispose();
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

    private static string ReadString(BinaryReader r)
    {
        var length = r.ReadByte();
        return Encoding.UTF8.GetString(r.ReadBytes(length));
    }

    public static double Now() => Environment.TickCount64 / 1000.0;

    public static uint HashScene(string name)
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
}
