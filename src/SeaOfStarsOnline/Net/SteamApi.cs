using System;
using System.Runtime.InteropServices;

namespace SeaOfStarsOnline.Net;

/// <summary>
/// Flat Steamworks C API, loaded by absolute path so it never binds to the copy the game itself
/// loaded (this install ships an emulator DLL named steam_api64.dll; ours is the real one from
/// Steamworks.NET standalone 2025.164.1, SHA-256 eb17909a...b75, pinned in the coop-anything
/// Spacewar playbook). No SDK headers, no import library: every entry point is resolved at runtime.
/// </summary>
internal sealed unsafe class SteamApi : IDisposable
{
    private const string DllName = "steam_api64.dll";

    private readonly IntPtr _module;

    private readonly delegate* unmanaged<byte*, int> _initFlat;
    private readonly delegate* unmanaged<void> _shutdown;
    private readonly delegate* unmanaged<int> _isSteamRunning;
    private readonly delegate* unmanaged<IntPtr> _user;
    private readonly delegate* unmanaged<IntPtr, ulong> _getSteamId;
    private readonly delegate* unmanaged<IntPtr> _matchmaking;
    private readonly delegate* unmanaged<IntPtr> _friends;
    private readonly delegate* unmanaged<IntPtr> _messages;
    private readonly delegate* unmanaged<IntPtr> _netUtils;
    private readonly delegate* unmanaged<IntPtr> _utils;

    private readonly delegate* unmanaged<IntPtr, int, int, ulong> _createLobby;
    private readonly delegate* unmanaged<IntPtr, ulong, ulong> _joinLobby;
    private readonly delegate* unmanaged<IntPtr, ulong, void> _leaveLobby;
    private readonly delegate* unmanaged<IntPtr, ulong, byte*, byte*, int> _setLobbyData;
    private readonly delegate* unmanaged<IntPtr, ulong, byte*, IntPtr> _getLobbyData;
    private readonly delegate* unmanaged<IntPtr, ulong, int, ulong> _getLobbyMemberByIndex;
    private readonly delegate* unmanaged<IntPtr, ulong, int> _getNumLobbyMembers;
    private readonly delegate* unmanaged<IntPtr, ulong, ulong> _getLobbyOwner;
    private readonly delegate* unmanaged<IntPtr, ulong, int, int> _setLobbyJoinable;
    private readonly delegate* unmanaged<IntPtr, ulong, ulong, int> _inviteUserToLobby;
    private readonly delegate* unmanaged<IntPtr, int> _getPersonaState;
    private readonly delegate* unmanaged<IntPtr, byte*, byte*, int> _setRichPresence;
    private readonly delegate* unmanaged<IntPtr, ulong, void> _openInviteDialog;

    private readonly delegate* unmanaged<IntPtr, byte*, IntPtr, uint, int, int, int> _sendMessage;
    private readonly delegate* unmanaged<IntPtr, int, IntPtr*, int, int> _receiveMessages;
    private readonly delegate* unmanaged<IntPtr, byte*, int> _acceptSession;
    private readonly delegate* unmanaged<IntPtr, byte*, int> _closeSession;
    private readonly delegate* unmanaged<byte*, ulong, void> _identitySetSteamId;
    private readonly delegate* unmanaged<byte*, ulong> _identityGetSteamId;
    private readonly delegate* unmanaged<IntPtr, void> _releaseMessage;
    private readonly delegate* unmanaged<IntPtr, int, int, int> _setGlobalConfigInt32;

    private readonly delegate* unmanaged<int> _getHSteamPipe;
    private readonly delegate* unmanaged<void> _manualInit;
    private readonly delegate* unmanaged<int, void> _runFrame;
    private readonly delegate* unmanaged<int, byte*, int> _getNextCallback;
    private readonly delegate* unmanaged<int, void> _freeLastCallback;
    private readonly delegate* unmanaged<int, ulong, IntPtr, int, int, int*, int> _manualGetCallResult;
    private readonly delegate* unmanaged<IntPtr, ulong, int*, int> _isCallCompleted;
    private readonly delegate* unmanaged<IntPtr, ulong, IntPtr, int, int, int*, int> _getCallResult;

    public bool Initialised { get; private set; }
    public string InitMessage { get; private set; } = "not initialised";
    public ulong LocalSteamId { get; private set; }

    public IntPtr User => _user();
    public IntPtr Matchmaking => _matchmaking();
    public IntPtr Messages => _messages();
    public IntPtr Friends => _friends();
    public IntPtr Utils => _utils();

    private SteamApi(IntPtr module)
    {
        _module = module;
        _initFlat = (delegate* unmanaged<byte*, int>)Export("SteamAPI_InitFlat");
        _shutdown = (delegate* unmanaged<void>)Export("SteamAPI_Shutdown");
        _isSteamRunning = (delegate* unmanaged<int>)Export("SteamAPI_IsSteamRunning");
        _user = (delegate* unmanaged<IntPtr>)Export("SteamAPI_SteamUser_v023");
        _getSteamId = (delegate* unmanaged<IntPtr, ulong>)Export("SteamAPI_ISteamUser_GetSteamID");
        _matchmaking = (delegate* unmanaged<IntPtr>)Export("SteamAPI_SteamMatchmaking_v009");
        _friends = (delegate* unmanaged<IntPtr>)Export("SteamAPI_SteamFriends_v018");
        _messages = (delegate* unmanaged<IntPtr>)Export("SteamAPI_SteamNetworkingMessages_SteamAPI_v002");
        _netUtils = (delegate* unmanaged<IntPtr>)Export("SteamAPI_SteamNetworkingUtils_SteamAPI_v004");
        _utils = (delegate* unmanaged<IntPtr>)Export("SteamAPI_SteamUtils_v010");

        _createLobby = (delegate* unmanaged<IntPtr, int, int, ulong>)Export("SteamAPI_ISteamMatchmaking_CreateLobby");
        _joinLobby = (delegate* unmanaged<IntPtr, ulong, ulong>)Export("SteamAPI_ISteamMatchmaking_JoinLobby");
        _leaveLobby = (delegate* unmanaged<IntPtr, ulong, void>)Export("SteamAPI_ISteamMatchmaking_LeaveLobby");
        _setLobbyData = (delegate* unmanaged<IntPtr, ulong, byte*, byte*, int>)Export("SteamAPI_ISteamMatchmaking_SetLobbyData");
        _getLobbyData = (delegate* unmanaged<IntPtr, ulong, byte*, IntPtr>)Export("SteamAPI_ISteamMatchmaking_GetLobbyData");
        _getLobbyMemberByIndex = (delegate* unmanaged<IntPtr, ulong, int, ulong>)Export("SteamAPI_ISteamMatchmaking_GetLobbyMemberByIndex");
        _getNumLobbyMembers = (delegate* unmanaged<IntPtr, ulong, int>)Export("SteamAPI_ISteamMatchmaking_GetNumLobbyMembers");
        _getLobbyOwner = (delegate* unmanaged<IntPtr, ulong, ulong>)Export("SteamAPI_ISteamMatchmaking_GetLobbyOwner");
        _setLobbyJoinable = (delegate* unmanaged<IntPtr, ulong, int, int>)Export("SteamAPI_ISteamMatchmaking_SetLobbyJoinable");
        _inviteUserToLobby = (delegate* unmanaged<IntPtr, ulong, ulong, int>)Export("SteamAPI_ISteamMatchmaking_InviteUserToLobby");
        _getPersonaState = (delegate* unmanaged<IntPtr, int>)Export("SteamAPI_ISteamFriends_GetPersonaState");
        _setRichPresence = (delegate* unmanaged<IntPtr, byte*, byte*, int>)Export("SteamAPI_ISteamFriends_SetRichPresence");
        _openInviteDialog = (delegate* unmanaged<IntPtr, ulong, void>)Export("SteamAPI_ISteamFriends_ActivateGameOverlayInviteDialog");

        _sendMessage = (delegate* unmanaged<IntPtr, byte*, IntPtr, uint, int, int, int>)Export("SteamAPI_ISteamNetworkingMessages_SendMessageToUser");
        _receiveMessages = (delegate* unmanaged<IntPtr, int, IntPtr*, int, int>)Export("SteamAPI_ISteamNetworkingMessages_ReceiveMessagesOnChannel");
        _acceptSession = (delegate* unmanaged<IntPtr, byte*, int>)Export("SteamAPI_ISteamNetworkingMessages_AcceptSessionWithUser");
        _closeSession = (delegate* unmanaged<IntPtr, byte*, int>)Export("SteamAPI_ISteamNetworkingMessages_CloseSessionWithUser");
        _identitySetSteamId = (delegate* unmanaged<byte*, ulong, void>)Export("SteamAPI_SteamNetworkingIdentity_SetSteamID64");
        _identityGetSteamId = (delegate* unmanaged<byte*, ulong>)Export("SteamAPI_SteamNetworkingIdentity_GetSteamID64");
        _releaseMessage = (delegate* unmanaged<IntPtr, void>)Export("SteamAPI_SteamNetworkingMessage_t_Release");
        _setGlobalConfigInt32 = (delegate* unmanaged<IntPtr, int, int, int>)Export("SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValueInt32");

        _getHSteamPipe = (delegate* unmanaged<int>)Export("SteamAPI_GetHSteamPipe");
        _manualInit = (delegate* unmanaged<void>)Export("SteamAPI_ManualDispatch_Init");
        _runFrame = (delegate* unmanaged<int, void>)Export("SteamAPI_ManualDispatch_RunFrame");
        _getNextCallback = (delegate* unmanaged<int, byte*, int>)Export("SteamAPI_ManualDispatch_GetNextCallback");
        _freeLastCallback = (delegate* unmanaged<int, void>)Export("SteamAPI_ManualDispatch_FreeLastCallback");
        _manualGetCallResult = (delegate* unmanaged<int, ulong, IntPtr, int, int, int*, int>)Export("SteamAPI_ManualDispatch_GetAPICallResult");
        _isCallCompleted = (delegate* unmanaged<IntPtr, ulong, int*, int>)Export("SteamAPI_ISteamUtils_IsAPICallCompleted");
        _getCallResult = (delegate* unmanaged<IntPtr, ulong, IntPtr, int, int, int*, int>)Export("SteamAPI_ISteamUtils_GetAPICallResult");
    }

    private IntPtr Export(string name)
    {
        var p = NativeMethods.GetProcAddress(_module, name);
        if (p == IntPtr.Zero) throw new MissingMethodException($"{DllName} does not export {name}");
        return p;
    }

    /// <summary>Loads <paramref name="dllPath"/> and initialises Steam. Never throws for the normal
    /// "Steam not running" case: it reports it through <see cref="InitMessage"/>.</summary>
    public static SteamApi? TryLoad(string dllPath, out string error)
    {
        SteamApi? api = null;
        try
        {
            var module = NativeMethods.LoadLibraryW(dllPath);
            if (module == IntPtr.Zero)
            {
                error = $"LoadLibrary failed ({Marshal.GetLastWin32Error()}) for {dllPath}";
                return null;
            }

            api = new SteamApi(module);
        }
        catch (Exception ex)
        {
            error = "binding failed: " + ex.Message;
            return null;
        }

        if (api._isSteamRunning() == 0)
        {
            error = "Steam client is not running";
            api.Dispose();
            return null;
        }

        var err = Marshal.AllocHGlobal(1024);
        try
        {
            // 0 = success per SteamAPI_InitFlat; the buffer receives a human readable message.
            var rc = api._initFlat((byte*)err);
            if (rc != 0)
            {
                var text = Marshal.PtrToStringUTF8(err) ?? "";
                error = rc switch
                {
                    2 => "Steam client is not running",
                    3 => "steam_api64.dll version mismatch with the Steam client",
                    _ => $"SteamAPI_InitFlat failed ({rc}) {text}".Trim()
                };
                api.Dispose();
                return null;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(err);
        }

        api.Initialised = true;
        api.LocalSteamId = api._getSteamId(api.User);
        api.InitMessage = "ok";
        api.ConfigureBuffers();
        api.ManualDispatchInit();
        error = "";
        return api;
    }

    /// <summary>Save snapshots and story transfers need more than the default 512 KB window.</summary>
    private void ConfigureBuffers()
    {
        var utils = _netUtils();
        // k_ESteamNetworkingConfig_SendBufferSize = 9, RecvBufferSize = 10, RecvMaxMessageSize = 11
        _setGlobalConfigInt32(utils, 9, 32 * 1024 * 1024);
        _setGlobalConfigInt32(utils, 10, 32 * 1024 * 1024);
        _setGlobalConfigInt32(utils, 11, 32 * 1024 * 1024);
        // k_ESteamNetworkingConfig_SendRateMin = 6, SendRateMax = 7
        _setGlobalConfigInt32(utils, 6, 1024 * 1024);
        _setGlobalConfigInt32(utils, 7, 8 * 1024 * 1024);
    }

    public ulong CreateLobby(int lobbyType, int maxMembers) => _createLobby(Matchmaking, lobbyType, maxMembers);
    public ulong JoinLobby(ulong lobby) => _joinLobby(Matchmaking, lobby);
    public void LeaveLobby(ulong lobby) => _leaveLobby(Matchmaking, lobby);

    public bool SetLobbyData(ulong lobby, string key, string value)
    {
        fixed (byte* k = Utf8.Z(key))
        fixed (byte* v = Utf8.Z(value))
        {
            return _setLobbyData(Matchmaking, lobby, k, v) != 0;
        }
    }

    public string? GetLobbyData(ulong lobby, string key)
    {
        fixed (byte* k = Utf8.Z(key))
        {
            var p = _getLobbyData(Matchmaking, lobby, k);
            return p == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(p);
        }
    }

    public int LobbyMemberCount(ulong lobby) => _getNumLobbyMembers(Matchmaking, lobby);
    public ulong LobbyMemberByIndex(ulong lobby, int index) => _getLobbyMemberByIndex(Matchmaking, lobby, index);
    public ulong LobbyOwner(ulong lobby) => _getLobbyOwner(Matchmaking, lobby);
    public bool SetLobbyJoinable(ulong lobby, bool joinable) => _setLobbyJoinable(Matchmaking, lobby, joinable ? 1 : 0) != 0;
    public bool InviteUserToLobby(ulong lobby, ulong user) => _inviteUserToLobby(Matchmaking, lobby, user) != 0;

    /// <summary>Steam persona state: 0 offline, 1 online, 2 busy, 3 away, 4 snooze, 5 trade, 6 play, 7 invisible.</summary>
    public int PersonaState => _getPersonaState(Friends);

    public bool SetRichPresence(string key, string value)
    {
        fixed (byte* k = Utf8.Z(key))
        fixed (byte* v = Utf8.Z(value))
        {
            return _setRichPresence(Friends, k, v) != 0;
        }
    }

    public void OpenInviteDialog(ulong lobby) => _openInviteDialog(Friends, lobby);

    public enum SendResult { Ok = 1, Fail = 2, NoConnection = 3, LimitExceeded = 25 }

    /// <summary>Sends one message. <paramref name="buffer"/> is copied by Steam; it is released on
    /// return, so the caller owns the managed array.</summary>
    public SendResult Send(ulong peer, byte channel, bool reliable, IntPtr data, uint length)
    {
        var identity = stackalloc byte[136];
        _identitySetSteamId(identity, peer);
        const int noNagle = 1;
        const int reliableFlag = 8;
        var flags = noNagle | (reliable ? reliableFlag : 0);
        return (SendResult)_sendMessage(Messages, identity, data, length, flags, channel);
    }

    public ulong SteamIdFromIdentity(IntPtr identity) => _identityGetSteamId((byte*)identity);

    public bool AcceptSession(ulong peer)
    {
        var identity = stackalloc byte[136];
        _identitySetSteamId(identity, peer);
        return _acceptSession(Messages, identity) != 0;
    }

    public void CloseSession(ulong peer)
    {
        var identity = stackalloc byte[136];
        _identitySetSteamId(identity, peer);
        _closeSession(Messages, identity);
    }

    /// <summary>Drains one channel. Messages are released before returning; payloads are copied
    /// because the native block is freed right after.</summary>
    public int Receive(int channel, Action<ulong, byte[]> onMessage, int maxPerPoll = 32)
    {
        var buffer = stackalloc IntPtr[maxPerPoll];
        var count = _receiveMessages(Messages, channel, buffer, maxPerPoll);
        for (var i = 0; i < count; i++)
        {
            var msg = buffer[i];
            try
            {
                // steam_api64.dll x64: data at 0 (pointer), size at 8, sender identity at 16.
                var data = *(IntPtr*)msg;
                var size = *(int*)(msg + 8);
                if (data == IntPtr.Zero || size <= 0) continue;
                var sender = 0UL;
                try { sender = _identityGetSteamId((byte*)(msg + 16)); }
                catch { sender = 0; }
                if (sender == 0) continue;
                var payload = new byte[size];
                Marshal.Copy(data, payload, 0, size);
                onMessage(sender, payload);
            }
            finally
            {
                _releaseMessage(msg);
            }
        }

        return count;
    }

    /// <summary>Starts manual callback dispatch on this DLL instance's own pipe. The game runs its
    /// own Steamworks on a different pipe, so pumping ours does not steal its events.</summary>
    public int ManualDispatchPipe { get; private set; }

    public void ManualDispatchInit()
    {
        _manualInit();
        ManualDispatchPipe = _getHSteamPipe();
    }

    /// <summary>Drains our callback queue. CallbackMsg_t: int32 hSteamUser, int32 callback,
    /// pointer param, int32 param_size (x64, 8-byte packing).</summary>
    public void RunCallbacks(Action<int, IntPtr, int> onCallback, Action<ulong, int, IntPtr> onCallResult)
    {
        var pipe = _getHSteamPipe();
        _runFrame(pipe);
        var msg = stackalloc byte[24];
        while (_getNextCallback(pipe, msg) != 0)
        {
            var callback = *(int*)(msg + 4);
            var param = *(IntPtr*)(msg + 8);
            var size = *(int*)(msg + 16);

            if (callback == 703)
            {
                // SteamAPICallCompleted_t { uint64 call; int32 callback; uint32 param_size }
                var call = *(ulong*)param;
                var completed = *(int*)(param + 8);
                var resultSize = *(uint*)(param + 12);
                var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal((int)resultSize);
                try
                {
                    var failed = 0;
                    if (_manualGetCallResult(pipe, call, buffer, (int)resultSize, completed, &failed) != 0 && failed == 0)
                    {
                        onCallResult(call, completed, buffer);
                    }
                }
                finally
                {
                    System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
                }
            }
            else
            {
                onCallback(callback, param, size);
            }

            _freeLastCallback(pipe);
        }
    }

    public bool IsCallCompleted(ulong call, out bool failed)
    {
        var f = 0;
        var done = _isCallCompleted(Utils, call, &f) != 0;
        failed = f != 0;
        return done;
    }

    public bool GetCallResult(ulong call, IntPtr buffer, int size, int expectedCallback, out bool failed)
    {
        var f = 0;
        var ok = _getCallResult(Utils, call, buffer, size, expectedCallback, &f) != 0;
        failed = f != 0;
        return ok;
    }

    public void Dispose()
    {
        if (Initialised)
        {
            try { _shutdown(); } catch { /* process is exiting */ }
            Initialised = false;
        }
    }
}

/// <summary>Zero-terminated UTF-8 helper for the pointer-taking flat API.</summary>
internal static class Utf8
{
    public static byte[] Z(string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value);
        var z = new byte[bytes.Length + 1];
        Buffer.BlockCopy(bytes, 0, z, 0, bytes.Length);
        return z;
    }
}

internal static class NativeMethods
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr LoadLibraryW(string path);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi, SetLastError = true)]
    public static extern IntPtr GetProcAddress(IntPtr module, string name);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool FreeLibrary(IntPtr module);
}
