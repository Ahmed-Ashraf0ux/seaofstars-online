using System;
using System.Collections.Generic;
using System.Threading;
using SeaOfStarsOnline.Net;

namespace SeaOfStarsOnline.Net;

/// <summary>
/// Steam lobby + relay transport. Uses the IL2CPP-safe pattern from the coop-anything Spacewar
/// playbook: no CCallback registration (the game owns the Steamworks dispatcher), so lobby
/// create/join results are polled through ISteamUtils, membership through ISteamMatchmaking, and
/// peer sessions are accepted by polling <c>AcceptSessionWithUser</c> for lobby members.
/// </summary>
internal sealed class SteamTransport : ITransport
{
    public const uint LobbyCreatedCallback = 513;
    public const uint LobbyEnterCallback = 504;
    private const int LobbyTypeFriendsOnly = 1;
    private const int LobbyTypePublic = 2;
    private const int MaxMembers = 4;
    private const byte ChannelData = 0;
    private const byte ChannelControl = 1;
    private const int ReliableFlag = 8;

    private readonly SteamApi _steam;
    private readonly Queue<PendingSend> _retry = new();
    private readonly HashSet<ulong> _accepted = new();
    private readonly List<ulong> _members = new();

    private ulong _lobby;
    private ulong _pendingCall;
    private PendingCallKind _pendingKind;
    private double _nextMembershipRefresh;
    private double _nextRetry;
    private string _status = "idle";
    private int _acceptOk, _acceptFail, _sessionRequests, _sessionFailedCallbacks;
    private long _sendsOk, _sendsFail;
    private readonly Dictionary<int, long> _sendResults = new();
    private double _nextStats;
    private bool _owner;

    private enum PendingCallKind { None, Create, Join }

    private readonly record struct PendingSend(ulong Peer, byte Channel, byte[] Payload, double DueAt);

    public SteamTransport(SteamApi steam, string lobbyKey)
    {
        _steam = steam;
        LobbyKey = lobbyKey;
    }

    public string Kind => "steam";
    public string LobbyKey { get; }
    public ulong LocalId => _steam.LocalSteamId;
    public bool Ready => _steam.Initialised;
    public string Status => _status;
    public string? LobbyId => _lobby == 0 ? null : _lobby.ToString();
    /// <summary>Lobby members plus peers whose session we accepted. The lobby member list goes
    /// stale on the owner side in this game (GetNumLobbyMembers keeps reporting only us), so the
    /// accepted-session set is what actually authorises and addresses traffic.</summary>
    public ulong[] Members
    {
        get
        {
            var all = new List<ulong>(_members);
            foreach (var peer in _accepted)
            {
                if (!all.Contains(peer)) all.Add(peer);
            }

            return all.ToArray();
        }
    }
    public bool IsOwner => _owner;

    public event Action<Envelope>? Received;

    public bool Host(string lobbyKey)
    {
        if (_lobby != 0 || _pendingCall != 0) return false;
        // Friends-only is the shipping default; a public lobby is only for lab tests where the two
        // accounts are not Steam friends yet.
        var publicLobby = Environment.GetEnvironmentVariable("SOSO_LOBBY_PUBLIC") == "1";
        Diag.Log($"steam: persona state={(int)_steam.PersonaState} (7=invisible)");
        var lobbyType = publicLobby ? LobbyTypePublic : LobbyTypeFriendsOnly;
        Diag.Log($"steam: creating lobby type={(publicLobby ? "public" : "friends-only")}");
        _pendingCall = _steam.CreateLobby(lobbyType, MaxMembers);
        _pendingKind = PendingCallKind.Create;
        _status = $"creating lobby (call {_pendingCall})";
        return _pendingCall != 0;
    }

    public bool Join(string lobbyId)
    {
        if (_lobby != 0 || _pendingCall != 0) return false;
        // Log-only, same fields as Host(): the joining side's persona is otherwise invisible in the
        // lab, and Gate C's QA asserts both sides report it. No behaviour is changed by this line.
        Diag.Log($"steam: persona state={(int)_steam.PersonaState} (7=invisible)");
        if (!ulong.TryParse(lobbyId, out var lobby) || lobby == 0)
        {
            _status = $"not a Steam lobby id: {lobbyId}";
            return false;
        }

        _pendingCall = _steam.JoinLobby(lobby);
        _pendingKind = PendingCallKind.Join;
        _status = $"joining lobby {lobby} (call {_pendingCall})";
        return _pendingCall != 0;
    }

    public void Poll()
    {
        // Our own Steamworks pipe: dispatch its callbacks so lobby membership and session requests
        // are seen (the game's dispatcher runs on a different pipe and never sees ours).
        _steam.RunCallbacks(HandleCallback, HandleCallResult);
        var now = Now();
        PollPendingCall();
        if (_lobby == 0) return;

        if (now >= _nextMembershipRefresh)
        {
            _nextMembershipRefresh = now + 0.5;
            RefreshMembership();
        }

        Drain(ChannelControl);
        Drain(ChannelData);
        LogStats(now);
        PumpRetries(now);
    }

    private void HandleCallback(int callback, IntPtr param, int size)
    {
        switch (callback)
        {
            case 1251: // SteamNetworkingMessagesSessionRequest_t { SteamNetworkingIdentity }
                _sessionRequests++;
            {
                var peer = _steam.SteamIdFromIdentity(param);
                if (peer != 0 && peer != LocalId)
                {
                    if (_steam.AcceptSession(peer))
                    {
                        _acceptOk++;
                        _accepted.Add(peer);
                        Diag.Log($"steam: session request accepted from {peer}");
                    }
                    else
                    {
                        _acceptFail++;
                        Diag.Log($"steam: session request accept FAILED for {peer}");
                    }
                }

                _nextMembershipRefresh = 0;
                break;
            }
            case 506: // LobbyChatUpdate_t: a member joined/left
                Diag.Log("steam: lobby chat update");
                _nextMembershipRefresh = 0;
                break;
            case 1252: // SteamNetworkingMessagesSessionFailed_t
                _sessionFailedCallbacks++;
                // Clear accepted state so RefreshMembership() re-accepts the peer cleanly after a
                // relay/WiFi drop instead of leaving the session permanently dead.
                _accepted.Clear();
                Diag.Log("steam: session failed (cleared accepted set for re-accept)");
                _nextMembershipRefresh = 0;
                break;
            case 504:
            case 513:
                Diag.Log($"steam: callback {callback}");
                break;
        }
    }

    private void HandleCallResult(ulong call, int callback, IntPtr buffer)
    {
        // Manual dispatch owns call results: LobbyCreated/LobbyEnter arrive here, not through the
        // ISteamUtils polling path.
        if (callback == (int)LobbyCreatedCallback) OnLobbyCreated(buffer);
        else if (callback == (int)LobbyEnterCallback) OnLobbyEnter(buffer);
        else Diag.Log($"steam: call result {call} callback={callback}");
    }

    private void OnLobbyCreated(IntPtr buffer)
    {
        try
        {
            var result = System.Runtime.InteropServices.Marshal.ReadInt32(buffer);
            var lobby = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(buffer, 8);
            if (result != 1 || lobby == 0)
            {
                _status = $"lobby create returned result {result}";
                Diag.Log("steam: " + _status);
                return;
            }

            EnterLobby(lobby, owner: true);
            var tagged = _steam.SetLobbyData(lobby, "soso", LobbyKey);
            Diag.Log($"steam: lobby tag soso={LobbyKey} set={tagged}");
            _steam.SetLobbyData(lobby, "soso_version", Session.ProtocolVersion.ToString());
            _steam.SetLobbyJoinable(lobby, true);
            _steam.SetRichPresence("connect", "+connect_lobby " + lobby);
            _steam.SetRichPresence("status", "Sea of Stars Online (host)");
            if (Environment.GetEnvironmentVariable("SOSO_NO_OVERLAY") == "1")
            {
                Diag.Log("steam: invite overlay suppressed (SOSO_NO_OVERLAY=1)");
            }
            else
            {
                _steam.OpenInviteDialog(lobby);
            }

            Diag.Log($"steam: lobby created {lobby}");
        }
        catch (Exception ex)
        {
            Diag.Log("steam: OnLobbyCreated failed: " + ex.Message);
        }
    }

    private void OnLobbyEnter(IntPtr buffer)
    {
        try
        {
            var lobby = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(buffer, 0);
            var response = System.Runtime.InteropServices.Marshal.ReadInt32(buffer, 16);
            if (response != 1 || lobby == 0)
            {
                _status = $"lobby join failed (response {response})";
                Diag.Log("steam: " + _status);
                return;
            }

            var tag = _steam.GetLobbyData(lobby, "soso");
            if (tag is not null && tag != LobbyKey)
            {
                _status = $"that lobby is not a Sea of Stars Online game ({tag})";
                Diag.Log("steam: " + _status);
                _steam.LeaveLobby(lobby);
                return;
            }

            var owner = _steam.LobbyOwner(lobby);
            EnterLobby(lobby, owner: owner == LocalId);
            Diag.Log($"steam: joined lobby {lobby}, owner {owner}");
        }
        catch (Exception ex)
        {
            Diag.Log("steam: OnLobbyEnter failed: " + ex.Message);
        }
    }

    private void PollPendingCall()
    {
        if (_pendingCall == 0) return;
        if (!_steam.IsCallCompleted(_pendingCall, out var failed)) return;

        var kind = _pendingKind;
        var call = _pendingCall;
        _pendingCall = 0;
        _pendingKind = PendingCallKind.None;

        var expected = kind == PendingCallKind.Create ? (int)LobbyCreatedCallback : (int)LobbyEnterCallback;
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(64);
        try
        {
            if (failed || !_steam.GetCallResult(call, buffer, 64, expected, out var callFailed) || callFailed)
            {
                _status = $"{kind} call failed";
                Diag.Log($"steam: {kind} call {call} failed (failed={failed})");
                return;
            }

            if (kind == PendingCallKind.Create)
            {
                // LobbyCreated_t { int32 result; pad; uint64 lobby }
                var result = System.Runtime.InteropServices.Marshal.ReadInt32(buffer);
                var lobby = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(buffer, 8);
                if (result != 1 || lobby == 0)
                {
                    _status = $"lobby create returned result {result}";
                    Diag.Log("steam: " + _status);
                    return;
                }

                EnterLobby(lobby, owner: true);
                var tagged = _steam.SetLobbyData(lobby, "soso", LobbyKey);
                Diag.Log($"steam: lobby tag soso={LobbyKey} set={tagged}");
                _steam.SetLobbyData(lobby, "soso_version", Session.ProtocolVersion.ToString());
                _steam.SetLobbyJoinable(lobby, true);
                _steam.SetRichPresence("connect", "+connect_lobby " + lobby);
                _steam.SetRichPresence("status", "Sea of Stars Online (host)");
                if (Environment.GetEnvironmentVariable("SOSO_NO_OVERLAY") == "1")
                {
                    Diag.Log("steam: invite overlay suppressed (SOSO_NO_OVERLAY=1)");
                }
                else
                {
                    _steam.OpenInviteDialog(lobby);
                }

                Diag.Log($"steam: lobby created {lobby}");
            }
            else
            {
                // LobbyEnter_t { uint64 lobby; uint32 perms; bool locked; pad; uint32 response }
                var lobby = (ulong)System.Runtime.InteropServices.Marshal.ReadInt64(buffer, 0);
                var response = System.Runtime.InteropServices.Marshal.ReadInt32(buffer, 16);
                if (response != 1 || lobby == 0)
                {
                    _status = $"lobby join failed (response {response})";
                    Diag.Log("steam: " + _status);
                    return;
                }

                var tag = _steam.GetLobbyData(lobby, "soso");
                if (tag is not null && tag != LobbyKey)
                {
                    _status = $"that lobby is not a Sea of Stars Online game ({tag})";
                    Diag.Log("steam: " + _status);
                    _steam.LeaveLobby(lobby);
                    return;
                }

                var owner = _steam.LobbyOwner(lobby);
                EnterLobby(lobby, owner: owner == LocalId);
                Diag.Log($"steam: joined lobby {lobby}, owner {owner}");
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }
    }

    private void EnterLobby(ulong lobby, bool owner)
    {
        _lobby = lobby;
        _owner = owner;
        _status = (owner ? "hosting lobby " : "in lobby ") + lobby;
        _nextMembershipRefresh = 0;
    }

    private void RefreshMembership()
    {
        var count = _steam.LobbyMemberCount(_lobby);
        if (count <= 0) return;

        _members.Clear();
        for (var i = 0; i < count; i++)
        {
            var member = _steam.LobbyMemberByIndex(_lobby, i);
            if (member != 0) _members.Add(member);
        }

        // Accept sessions by polling: with no CCallback in an IL2CPP game the session-request
        // callback never reaches us, so every lobby member is accepted up front.
        foreach (var member in _members)
        {
            if (member == LocalId || _accepted.Contains(member)) continue;
            // Only remember a successful accept: an accept issued before the peer's Steam client is
            // ready fails, and without a retry no session is ever established (sends then return
            // EResult 35 ConnectFailed forever).
            if (_steam.AcceptSession(member))
            {
                _accepted.Add(member);
                Diag.Log($"steam: session accepted with {member}");
            }
        }

        var owner = _steam.LobbyOwner(_lobby);
        _owner = owner == LocalId;
        if (!_owner)
        {
            var tag = _steam.GetLobbyData(_lobby, "soso");
            if (tag is not null && tag != LobbyKey) _status = $"lobby is not a {LobbyKey} game";
        }
    }

    private void Drain(byte channel)
    {
        _steam.Receive(channel, (peer, payload) =>
        {
            if (peer == LocalId) return;
            if (!_members.Contains(peer) && !_accepted.Contains(peer))
            {
                // Membership refresh is at most 0.5 s behind; accept known-but-new members by
                // re-checking once so the first Hello after a join is not dropped.
                RefreshMembership();
                if (!_members.Contains(peer) && !_accepted.Contains(peer)) return;
            }

            Received?.Invoke(new Envelope(peer, channel, false, payload));
        });
    }

    private const int MaxRetryQueue = 256;
    private const double RetryExpirySeconds = 15.0;

    private void PumpRetries(double now)
    {
        if (_retry.Count == 0 || now < _nextRetry) return;
        // Peek first so reliable control packets (save chunks, story snapshots) stay strictly FIFO.
        var pending = _retry.Peek();
        if (now - pending.DueAt > RetryExpirySeconds)
        {
            _retry.Dequeue();
            Diag.Log($"steam: dropped expired reliable frame to {pending.Peer} ({pending.Payload.Length}B)");
            return;
        }
        var result = SendNow(pending.Peer, pending.Channel, pending.Payload, reliable: true);
        if (result == SteamApi.SendResult.LimitExceeded)
        {
            _nextRetry = now + 0.025;
            return;
        }
        _retry.Dequeue();
        _nextRetry = now + 0.005;
        if (result != SteamApi.SendResult.Ok) Diag.Log($"steam: retry to {pending.Peer} -> {result}");
    }

    public void Send(ulong peer, byte channel, bool reliable, byte[] payload)
    {
        if (reliable && _retry.Count > 0)
        {
            // Keep reliable frames in FIFO order behind any queued retries.
            if (_retry.Count < MaxRetryQueue)
                _retry.Enqueue(new PendingSend(peer, channel, payload, Now()));
            return;
        }
        var result = SendNow(peer, channel, payload, reliable);
        CountSend(result);
        if (reliable && result == SteamApi.SendResult.LimitExceeded)
        {
            if (_retry.Count < MaxRetryQueue)
                _retry.Enqueue(new PendingSend(peer, channel, payload, Now()));
            return;
        }

        if (result != SteamApi.SendResult.Ok) Diag.Log($"steam: send {payload.Length}B to {peer} -> {result} ({(int)result})");
    }

    private void CountSend(SteamApi.SendResult result)
    {
        if (result == SteamApi.SendResult.Ok) _sendsOk++;
        else _sendsFail++;
        var key = (int)result;
        _sendResults[key] = _sendResults.TryGetValue(key, out var n) ? n + 1 : 1;
    }

    private void LogStats(double now)
    {
        if (now < _nextStats) return;
        _nextStats = now + 10.0;
        var hist = "";
        foreach (var pair in _sendResults) hist += $"{pair.Key}:{pair.Value} ";
        Diag.Log($"steam: stats acceptOk={_acceptOk} acceptFail={_acceptFail} sessionReq={_sessionRequests} " +
                 $"sessionFailed={_sessionFailedCallbacks} sendsOk={_sendsOk} sendsFail={_sendsFail} " +
                 $"sendResults=[{(hist.Trim().Length == 0 ? "none" : hist.Trim())}]");
    }

    private SteamApi.SendResult SendNow(ulong peer, byte channel, byte[] payload, bool reliable)
    {
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(payload, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            return _steam.Send(peer, channel, reliable, handle.AddrOfPinnedObject(), (uint)payload.Length);
        }
        finally
        {
            handle.Free();
        }
    }

    public void InviteFriends()
    {
        if (_lobby == 0) return;
        if (Environment.GetEnvironmentVariable("SOSO_NO_OVERLAY") == "1") return;
        _steam.OpenInviteDialog(_lobby);
    }

    public void Dispose()
    {
        if (_lobby != 0)
        {
            _steam.SetRichPresence("connect", "");
            _steam.SetRichPresence("status", "");
            _steam.LeaveLobby(_lobby);
            _lobby = 0;
        }

        _steam.Dispose();
    }

    private static double Now() => Environment.TickCount64 / 1000.0;
}
