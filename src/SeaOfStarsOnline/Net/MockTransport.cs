using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SeaOfStarsOnline.Net;

/// <summary>
/// Lab transport: the same contract as <see cref="SteamTransport"/> over localhost UDP with fake
/// SteamIDs (900000000 + slot) and a lobby file both copies share. One Steam account cannot P2P to
/// itself (playbook rule), so every two-client test runs on this path, and the mod's session/sync
/// code above it is identical to the real Steam path.
///
/// Reliability: Steam's reliable send is not emulated here. A message flagged reliable is sent
/// three times and duplicates are dropped by sequence number, which is what the session layer
/// needs (idempotent Hello/Snapshot/Bye).
/// </summary>
internal sealed class MockTransport : ITransport
{
    private const int BasePort = 47600;
    private const int MaxDatagram = 60000;

    private readonly UdpClient _socket;
    private readonly int _slot;
    private readonly string _lobbyDir;
    private readonly List<Member> _members = new();
    private readonly HashSet<(int Slot, byte Channel, uint Seq)> _seen = new();
    private readonly Queue<(ulong Peer, byte Channel, uint Seq, byte[] Payload, int CopiesLeft, double DueAt)> _outbox = new();
    private readonly Queue<(byte[] Data, double DueAt)> _inbox = new();
    private readonly Random _random = new(12345);
    private readonly int _lossPercent;
    private readonly int _delayMs;

    private string? _lobbyId;
    private string? _joinTarget;
    private string? _lobbyFile;
    private uint _seq;
    private double _nextFileRead;
    private string _status = "idle";

    private sealed class Member
    {
        public int Slot;
        public int Port;
        public ulong Id => 900000000UL + (ulong)Slot;
    }

    public MockTransport(int slot, string root)
    {
        _slot = slot;
        _lobbyDir = root;
        Directory.CreateDirectory(_lobbyDir);
        _socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, BasePort + slot));
        _socket.Client.Blocking = false;
        _lossPercent = int.TryParse(Environment.GetEnvironmentVariable("SOSO_MOCK_LOSS"), out var loss) ? Math.Clamp(loss, 0, 100) : 0;
        _delayMs = int.TryParse(Environment.GetEnvironmentVariable("SOSO_MOCK_DELAY"), out var delay) ? Math.Clamp(delay, 0, 2000) : 0;
        if (_lossPercent > 0 || _delayMs > 0)
        {
            Diag.Log($"mock: lab conditions loss={_lossPercent}% delay={_delayMs}ms");
        }
    }

    public string Kind => "mock";
    public ulong LocalId => 900000000UL + (ulong)_slot;
    public bool Ready => true;
    public string Status => _status;
    public string? LobbyId => _lobbyId;
    public bool IsOwner => _lobbyId is not null && _members.Count > 0 && _members[0].Slot == _slot;
    public ulong[] Members
    {
        get
        {
            var ids = new List<ulong>(_members.Count);
            foreach (var m in _members) ids.Add(m.Id);
            return ids.ToArray();
        }
    }

    public event Action<Envelope>? Received;

    public bool Host(string lobbyKey)
    {
        _lobbyId = $"MOCK{_slot}";
        _lobbyFile = Path.Combine(_lobbyDir, $"lobby-{_lobbyId}.txt");
        _members.Clear();
        _members.Add(new Member { Slot = _slot, Port = BasePort + _slot });
        WriteLobbyFile();
        _status = $"mock hosting {_lobbyId} on port {BasePort + _slot}";
        Diag.Log("mock: " + _status);
        return true;
    }

    public bool Join(string lobbyId)
    {
        lobbyId = lobbyId.Trim();
        var file = Path.Combine(_lobbyDir, $"lobby-{lobbyId}.txt");
        if (!File.Exists(file))
        {
            // The two copies start within a second of each other; the lobby file may not exist yet.
            // Keep waiting instead of failing the session the user asked for.
            _joinTarget = lobbyId;
            _status = $"waiting for mock lobby {lobbyId}";
            Diag.Log("mock: " + _status);
            return true;
        }

        _joinTarget = null;
        _lobbyId = lobbyId;
        _lobbyFile = file;
        ReadLobbyFile(force: true);
        if (_members.Count == 0) return false;
        if (_members.TrueForAll(m => m.Slot != _slot))
        {
            _members.Add(new Member { Slot = _slot, Port = BasePort + _slot });
            WriteLobbyFile();
        }

        _status = $"mock joined {lobbyId} ({_members.Count} members)";
        Diag.Log("mock: " + _status);
        return true;
    }

    public void Poll()
    {
        var now = Environment.TickCount64 / 1000.0;
        if (_joinTarget is not null)
        {
            var file = Path.Combine(_lobbyDir, $"lobby-{_joinTarget}.txt");
            if (File.Exists(file)) Join(_joinTarget);
            return;
        }

        DrainSocket();
        FlushInbox(now);

        if (_lobbyFile is not null && now >= _nextFileRead)
        {
            _nextFileRead = now + 0.5;
            ReadLobbyFile(force: true);
        }

        PumpOutbox(now);
    }

    private void DrainSocket()
    {
        while (true)
        {
            IPEndPoint? from = null;
            byte[] data;
            try
            {
                if (_socket.Available <= 0) break;
                data = _socket.Receive(ref from);
            }
            catch (SocketException)
            {
                break;
            }

            if (data.Length < 9 || data[0] != (byte)'S' || data[1] != (byte)'O' || data[2] != 1) continue;
            if (_lossPercent > 0 && _random.Next(100) < _lossPercent) continue;

            if (_delayMs > 0)
            {
                _inbox.Enqueue((data, Environment.TickCount64 / 1000.0 + _delayMs / 1000.0));
                continue;
            }

            Deliver(data);
        }
    }

    private void FlushInbox(double now)
    {
        while (_inbox.Count > 0)
        {
            var item = _inbox.Peek();
            if (item.DueAt > now) break;
            _inbox.Dequeue();
            Deliver(item.Data);
        }
    }

    private void Deliver(byte[] data)
    {
        var channel = data[3];
        var seq = BitConverter.ToUInt32(data, 5);
        var senderSlot = BitConverter.ToInt32(data, 9);
        if (senderSlot == _slot) return;

        var member = _members.Find(m => m.Slot == senderSlot);
        if (member is null)
        {
            // Like Steam: traffic from someone not in our lobby is dropped.
            return;
        }

        if (!_seen.Add((senderSlot, channel, seq))) return;
        var payload = new byte[data.Length - 13];
        Buffer.BlockCopy(data, 13, payload, 0, payload.Length);
        Received?.Invoke(new Envelope(member.Id, channel, false, payload));
    }

    private void PumpOutbox(double now)
    {
        while (_outbox.Count > 0)
        {
            var item = _outbox.Peek();
            if (item.DueAt > now) break;
            _outbox.Dequeue();
            var member = _members.Find(m => m.Id == item.Peer);
            if (member is not null) SendDatagram(member, item.Channel, item.Seq, item.Payload);
            if (item.CopiesLeft > 1)
            {
                _outbox.Enqueue((item.Peer, item.Channel, item.Seq, item.Payload, item.CopiesLeft - 1, now + 0.015));
            }
        }
    }

    public void Send(ulong peer, byte channel, bool reliable, byte[] payload)
    {
        if (payload.Length > MaxDatagram) throw new ArgumentOutOfRangeException(nameof(payload), $"mock datagram too large: {payload.Length}");
        var member = _members.Find(m => m.Id == peer);
        if (member is null)
        {
            Diag.Log($"mock: drop send to non-member {peer}");
            return;
        }

        // Every copy of one reliable frame must carry the same transport sequence, or the
        // receiver's _seen dedup (Deliver) cannot recognise copies that are sent after another
        // message has advanced _seq. Stamp the sequence once here and reuse it.
        var seq = ++_seq;
        SendDatagram(member, channel, seq, payload);
        if (reliable)
        {
            for (var copy = 0; copy < 2; copy++)
            {
                _outbox.Enqueue((peer, channel, seq, payload, 1, Environment.TickCount64 / 1000.0 + 0.015 * (copy + 1)));
            }
        }
    }

    private void SendDatagram(Member member, byte channel, uint seq, byte[] payload)
    {
        if (_lossPercent > 0 && _random.Next(100) < _lossPercent) return;
        var buffer = new byte[13 + payload.Length];
        buffer[0] = (byte)'S';
        buffer[1] = (byte)'O';
        buffer[2] = 1;
        buffer[3] = channel;
        buffer[4] = 0;
        BitConverter.GetBytes(seq).CopyTo(buffer, 5);
        BitConverter.GetBytes(_slot).CopyTo(buffer, 9);
        Buffer.BlockCopy(payload, 0, buffer, 13, payload.Length);
        try
        {
            _socket.Send(buffer, buffer.Length, new IPEndPoint(IPAddress.Loopback, member.Port));
        }
        catch (SocketException ex)
        {
            Diag.Log($"mock: send to slot {member.Slot} failed: {ex.SocketErrorCode}");
        }
    }

    private void ReadLobbyFile(bool force)
    {
        if (_lobbyFile is null) return;
        if (!force && Environment.TickCount64 / 1000.0 < _nextFileRead) return;
        try
        {
            var lines = File.ReadAllLines(_lobbyFile);
            var members = new List<Member>();
            foreach (var line in lines)
            {
                var parts = line.Split(' ');
                if (parts.Length < 2) continue;
                if (!int.TryParse(parts[0], out var slot) || !int.TryParse(parts[1], out var port)) continue;
                members.Add(new Member { Slot = slot, Port = port });
            }

            if (members.Count > 0) _members.Clear();
            foreach (var m in members)
            {
                if (_members.TrueForAll(x => x.Slot != m.Slot)) _members.Add(m);
            }

            // A host that starts AFTER this peer has joined rewrites the lobby file from Host()
            // with only its own entry, wiping ours (run 34: the guest joined a stale file at
            // 14:17:50.261, the host hosted at 14:17:51.941, and from then on the host dropped
            // every datagram from us as "not a member" — connected=False for the whole run).
            // Re-add the local slot so the host's next 0.5 s read sees both peers again.
            if (_members.TrueForAll(m => m.Slot != _slot))
            {
                _members.Add(new Member { Slot = _slot, Port = BasePort + _slot });
                WriteLobbyFile();
                Diag.Log($"mock: re-added local slot {_slot} to {_lobbyId} after the file lost it");
            }
        }
        catch (IOException)
        {
            // Writer is mid-replace; the next poll reads it again.
        }
    }

    private void WriteLobbyFile()
    {
        if (_lobbyFile is null) return;
        var sb = new StringBuilder();
        foreach (var m in _members) sb.Append(m.Slot).Append(' ').Append(m.Port).Append('\n');
        var tmp = _lobbyFile + ".tmp";
        File.WriteAllText(tmp, sb.ToString());
        File.Move(tmp, _lobbyFile, overwrite: true);
    }

    public void InviteFriends()
    {
        _status = _lobbyId is null ? "not in a lobby" : $"share the lobby id {_lobbyId}";
        Diag.Log("mock: " + _status);
    }

    public void Dispose()
    {
        if (_lobbyFile is not null && IsOwner)
        {
            try { File.Delete(_lobbyFile); } catch { /* best effort */ }
        }

        _socket.Dispose();
    }

    /// <summary>Directory both lab copies share: %TEMP%\seaofstars-online.</summary>
    public static string Root()
    {
        var root = Path.Combine(Path.GetTempPath(), "seaofstars-online");
        Directory.CreateDirectory(root);
        return root;
    }
}
