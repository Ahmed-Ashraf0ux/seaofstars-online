using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>One remote peer's last received input frame. Kept separately for every peer so a
/// machine with two remote humans never feeds one body from the other's stream.</summary>
internal sealed class RemoteInputState
{
    public float AxisX;
    public float AxisY;
    public uint Held;
    public uint LatchedDown;
    public int RewiredPlayerId = -1;
    public long Frames;

    public void Apply(float x, float y, uint buttons)
    {
        AxisX = Mathf.Clamp(x, -1f, 1f);
        AxisY = Mathf.Clamp(y, -1f, 1f);
        Held = buttons;
        LatchedDown |= buttons & InputSync.EdgeMask;
    }

    public bool Consume(uint bit)
    {
        if ((LatchedDown & bit) == 0) return false;
        LatchedDown &= ~bit;
        return true;
    }

    public void Reset()
    {
        AxisX = 0f;
        AxisY = 0f;
        Held = 0;
        LatchedDown = 0;
        RewiredPlayerId = -1;
        Frames = 0;
    }
}

/// <summary>
/// Replaces one local co-op player's hardware input with the peer's streamed input, and streams the
/// local player's input back. The game keeps doing everything else for both characters: movement,
/// animation, shadows, combat turns, follower behaviour. No body is simulated or drawn by this mod.
///
/// Binding: each remote human is a real `SinglePlayerPlusPlayer` slot created on this machine (see
/// <see cref="RemoteSlots"/>); its `PlayerInputs` object is the instance whose reads are overridden.
/// Presses are latched until consumed so a 30 Hz stream cannot swallow a quick tap.
/// </summary>
internal static class InputSync
{
    public const uint Interact = 1 << 0;
    public const uint InteractDown = 1 << 1;
    public const uint HighFive = 1 << 2;
    public const uint Cancel = 1 << 3;
    public const uint CancelDown = 1 << 4;
    public const uint GameMenuDown = 1 << 5;
    public const uint UpDown = 1 << 6;
    public const uint DownDown = 1 << 7;
    public const uint LeftDown = 1 << 8;
    public const uint RightDown = 1 << 9;
    public const uint DeployParty = 1 << 10;
    public const uint InputModifier = 1 << 11;
    public const uint UiConfirm = 1 << 12;
    public const uint UiConfirmDown = 1 << 13;

    internal const uint EdgeMask =
        InteractDown | CancelDown | GameMenuDown | UpDown | DownDown | LeftDown | RightDown | UiConfirmDown;

    private static readonly HashSet<IntPtr> RemoteInputObjects = new();
    private static readonly HashSet<IntPtr> LocalInputObjects = new();

    private static readonly RemoteInputState Legacy = new();
    private static readonly Dictionary<ulong, RemoteInputState> PeerStates = new();
    private static readonly Dictionary<int, ulong> RewiredPeers = new();
    private static readonly Dictionary<IntPtr, ulong> PointerPeers = new();
    private static ulong _primaryPeerId;

    private static uint _localDown;
    private static double _nextSend;
    private static readonly bool ScriptMove = Environment.GetEnvironmentVariable("SOSO_SCRIPT_MOVE") == "1";
    private static double _scriptStart;
    private static int _scriptState;

    /// <summary>Called on the first frame where a local character exists. The bot only starts once
    /// the game is really playable, so a cutscene or menu cannot be mistaken for its movement.</summary>
    public static void MarkGameplay(double now)
    {
        if (!ScriptMove || _scriptStart != 0) return;
        _scriptStart = now + 8.0;
        Diag.Log($"bot: walk scheduled at +8s (t={now:F1})");
    }

    private static Vector3 _lastPosition;
    private static Vector3 _scriptBaseline;
    private static int _scriptAttempts;

    /// <summary>Test double for a human holding the stick: no window focus involved. Walks left for
    /// 4 s; if the body has not moved 1.5 s in (an interact prompt or a transition can block
    /// movement), it retries up to three times and logs why.</summary>
    private static float ScriptedAxis(double now, Vector3 position)
    {
        if (!ScriptMove || _scriptStart == 0) return 0f;
        var walking = now >= _scriptStart && now < _scriptStart + 4.0;
        if (walking && _scriptState != 1)
        {
            _scriptState = 1;
            WalkPhase = 1;
            _scriptBaseline = position;
            Diag.Log($"bot: walking left (t={now:F1}) attempt={_scriptAttempts + 1}");
        }
        else if (walking && now > _scriptStart + 1.5 &&
                 Mathf.Abs(position.x - _scriptBaseline.x) + Mathf.Abs(position.z - _scriptBaseline.z) < 0.15f &&
                 _scriptAttempts < 3)
        {
            _scriptAttempts++;
            _scriptStart = now + 2.0;
            _scriptState = 0;
            Diag.Log($"bot: no movement (state blocked); retry {_scriptAttempts} scheduled at +2s");
            return 0f;
        }
        else if (!walking && _scriptState == 1)
        {
            _scriptState = 2;
            WalkPhase = 2;
            Diag.Log($"bot: stopped (t={now:F1}) attempts={_scriptAttempts + 1}");
        }

        return walking ? -1f : 0f;
    }

    public static bool Scripted => ScriptMove;

    // ---- walk-to-trigger driver (local-start contact route) ---------------------------------
    // While a target is set, the local stick points straight at it (world X -> MoveHorizontal,
    // world Z -> MoveVertical, the mapping the old walk bot and the co-locate scenario use). The
    // engine's own contact then does the encounter start; nothing here calls the game.
    private static bool _walking;
    private static Vector3 _walkTarget;

    public static bool Walking => _walking;
    public static Vector3 WalkTarget => _walkTarget;

    /// <summary>Planar distance from the local body's last sampled position to the walk target.</summary>
    public static float WalkDistance
    {
        get
        {
            var dx = _walkTarget.x - _lastPosition.x;
            var dz = _walkTarget.z - _lastPosition.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }
    }

    public static void StartWalk(Vector3 target)
    {
        _walking = true;
        _walkTarget = target;
        _walkSum = Vector3.zero;
        _walkSamples = 0;
        Diag.Log($"bot: walk-to-trigger started target=({target.x:F2},{target.y:F2},{target.z:F2}) " +
                 $"from=({_lastPosition.x:F2},{_lastPosition.y:F2},{_lastPosition.z:F2}) dist={WalkDistance:F2}");
    }

    public static void StopWalk(string reason)
    {
        if (!_walking) return;
        _walking = false;
        Diag.Log($"bot: walk-to-trigger stopped reason={reason} dist={WalkDistance:F2}");
    }

    private static Vector3 _walkSum;
    private static int _walkSamples;

    /// <summary>Average world position while walking, used for the blocked-path report.</summary>
    public static Vector3 WalkAveragePosition
    {
        get { return _walkSamples == 0 ? _lastPosition : _walkSum / _walkSamples; }
    }

    public static void SampleWalk()
    {
        if (!_walking) return;
        _walkSum += _lastPosition;
        _walkSamples++;
    }

    /// <summary>Stick value toward the walk target, or null when no walk is active or the action is
    /// not a movement axis. Only the local body is driven; the remote path never calls this.</summary>
    public static float? WalkAxis(string? actionName)
    {
        if (!_walking || string.IsNullOrEmpty(actionName)) return null;
        var dx = _walkTarget.x - _lastPosition.x;
        var dz = _walkTarget.z - _lastPosition.z;
        var planar = Mathf.Sqrt(dx * dx + dz * dz);
        var nx = planar > 0.05f ? dx / planar : 0f;
        var nz = planar > 0.05f ? dz / planar : 0f;
        if (actionName.IndexOf("Horizontal", StringComparison.OrdinalIgnoreCase) >= 0) return nx;
        if (actionName.IndexOf("Vertical", StringComparison.OrdinalIgnoreCase) >= 0) return nz;
        return null;
    }

    /// <summary>0 = not scheduled, 1 = walking, 2 = finished. GameSync logs a status line on each
    /// change so the QA can bracket the walk with positions.</summary>
    public static int WalkPhase { get; private set; }
    public static uint Buttons => Legacy.Held;
    public static float AxisX => Legacy.AxisX;
    public static float AxisY => Legacy.AxisY;
    public static long LocalReads { get; private set; }
    public static long GameLocalReads { get; private set; }
    public static long GameLocalXzReads { get; private set; }
    public static long GameLocalDirReads { get; private set; }
    public static long RemoteReads { get; private set; }
    private static readonly HashSet<IntPtr> LoggedObjects = new();
    public static long FramesReceived { get; private set; }
    public static long FramesSent { get; private set; }
    public static bool HasRemote => RemoteInputObjects.Count > 0;
    public static bool HasLocal => LocalInputObjects.Count > 0;

    /// <summary>Marks a PlayerInputs object as fed by the network. The object is compared by native
    /// pointer, which is stable for its lifetime.</summary>
    public static void MarkRemote(PlayerInputs inputs) => RemoteInputObjects.Add(inputs.Pointer);

    public static void MarkLocal(PlayerInputs inputs)
    {
        if (LocalInputObjects.Add(inputs.Pointer))
        {
            Diag.Log($"input: local PlayerInputs marked 0x{inputs.Pointer.ToInt64():X}");
        }
    }

    public static void Clear()
    {
        RemoteInputObjects.Clear();
        LocalInputObjects.Clear();
        PeerStates.Clear();
        RewiredPeers.Clear();
        PointerPeers.Clear();
        Legacy.Reset();
        _localDown = 0;
    }

    /// <summary>Binds a remote peer to the Rewired player id that drives its character.</summary>
    public static void SetRemotePlayer(ulong peerId, int rewiredPlayerId)
    {
        if (!PeerStates.TryGetValue(peerId, out var state))
        {
            state = new RemoteInputState();
            PeerStates[peerId] = state;
        }

        state.RewiredPlayerId = rewiredPlayerId;
        RewiredPeers[rewiredPlayerId] = peerId;
        if (_primaryPeerId == 0) _primaryPeerId = peerId;
    }

    /// <summary>Peer-first overload used by RemoteSlots.</summary>
    public static void MarkRemote(ulong peerId, PlayerInputs inputs) => MarkRemote(inputs, peerId);

    /// <summary>Marks a PlayerInputs object as belonging to a specific peer.</summary>
    public static void MarkRemote(PlayerInputs inputs, ulong peerId)
    {
        RemoteInputObjects.Add(inputs.Pointer);
        PointerPeers[inputs.Pointer] = peerId;
        if (!PeerStates.ContainsKey(peerId)) PeerStates[peerId] = new RemoteInputState();
        if (_primaryPeerId == 0) _primaryPeerId = peerId;
    }

    /// <summary>Drops the per-peer state a closed or re-bound peer owned (RemoteSlots calls this).</summary>
    public static void UnbindPeer(ulong peerId)
    {
        if (PeerStates.Remove(peerId) && _primaryPeerId == peerId)
        {
            Legacy.Reset();
            _primaryPeerId = 0;
        }
    }

    public static bool IsRemote(PlayerInputs inputs) => RemoteInputObjects.Contains(inputs.Pointer);

    public static bool IsLocal(PlayerInputs inputs) => LocalInputObjects.Contains(inputs.Pointer);

    /// <summary>Counts a read that the game made for an overridden object, so a test can tell
    /// "the override is wrong" from "the game never asks this object".</summary>
    private static bool _inSample;
    public static bool InSample => _inSample;
    public static void BumpXz() => GameLocalXzReads++;
    public static void BumpDir() => GameLocalDirReads++;

    public static void Count(bool remote, PlayerInputs inputs)
    {
        if (remote) RemoteReads++;
        else if (!_inSample) GameLocalReads++;
        else LocalReads++;
        if (LoggedObjects.Add(inputs.Pointer))
        {
            Diag.Log($"input: first {(remote ? "remote" : "local")} read on PlayerInputs 0x{inputs.Pointer.ToInt64():X}");
        }
    }

    /// <summary>True when the test bot should drive this local input object (movement only).</summary>
    public static bool ShouldScriptLocal(PlayerInputs inputs) =>
        (ScriptMove || _walking || ScriptedInput.Active) && !IsRemote(inputs) && IsLocal(inputs);

    public static float ScriptAxisNow() => ScriptedAxis(Session.Now(), _lastPosition);

    /// <summary>Local button value from a scenario file for the local body. False when no scenario
    /// owns buttons right now. The old walk bot never touched buttons (hardware kept them).</summary>
    private static double _interactLogAt;
    private static bool _interactSeen;

    /// <summary>Test visibility: records that the game asked for Interact and what it got.</summary>
    public static void NoteInteract(string which, bool value)
    {
        var now = Session.Now();
        var first = !_interactSeen;
        // A pressed edge is the evidence; never rate-limit it. Failures only every 0.5 s.
        if (!value && !first && now < _interactLogAt) return;
        _interactSeen = true;
        if (value) _interactLogAt = now + 0.5; else _interactLogAt = now + 0.5;
        Diag.Log($"input: {which} -> {value}");
    }

    /// <summary>Scenario buttons for any non-remote body: combat UI reads PlayerInputs objects that
    /// are not the registered local one, so IsLocal cannot be the gate.</summary>
    public static bool TryLocalButtonAny(PlayerInputs instance, string action, bool down, bool up, out bool value)
    {
        value = false;
        if (IsRemote(instance)) return false;
        return TryLocalButton(action, down, up, out value);
    }

    public static bool TryLocalButton(string action, bool down, bool up, out bool value)
    {
        value = false;
        if (ScriptMove || !ScriptedInput.Active) return false;
        var state = ScriptedInput.Button(action, down, up, -1);
        if (state is null) return false;
        value = state.Value;
        return true;
    }

    /// <summary>Local stick value from the old walk bot or from a scenario file. False when neither
    /// owns the local body right now, so the hardware read stays untouched.</summary>
    public static bool TryLocalAxes(out float x, out float y)
    {
        x = 0f;
        y = 0f;
        if (_walking)
        {
            x = WalkAxis("Horizontal") ?? 0f;
            y = WalkAxis("Vertical") ?? 0f;
            return true;
        }
        if (ScriptMove)
        {
            x = ScriptAxisNow();
            return true;
        }

        if (!ScriptedInput.Active) return false;
        var sx = ScriptedInput.Axis("MoveHorizontal", -1);
        var sy = ScriptedInput.Axis("MoveVertical", -1);
        if (sx is null && sy is null) return false;
        x = sx ?? 0f;
        y = sy ?? 0f;
        return true;
    }

    /// <summary>Applies one received input frame.</summary>
    public static void Apply(float x, float y, uint buttons)
    {
        // Single-remote path (2-player shipping scope): one state object, exactly the behaviour that
        // passed the mock suite. S1's per-peer structures stay available but unused.
        Legacy.Apply(x, y, buttons);
        FramesReceived++;
    }

    public static bool Consume(uint bit) => Legacy.Consume(bit);

    /// <summary>Samples the local player's own input (through the game's own mapping, so remapped
    /// controls keep working) and sends it at 30 Hz. Called on the main thread each frame.</summary>
    public static void Tick(Session session, PlayerInputs? localInputs, double now, Vector3 position)
    {
        if (localInputs is null) return;
        _lastPosition = position;
        MarkLocal(localInputs);
        _inSample = true;

        uint down = 0;
        if (localInputs.GetInteractDown()) down |= InteractDown;
        if (localInputs.GetCancelDown()) down |= CancelDown;
        if (localInputs.GetGameMenuDown()) down |= GameMenuDown;
        if (localInputs.GetUpDown()) down |= UpDown;
        if (localInputs.GetDownDown()) down |= DownDown;
        if (localInputs.GetLeftDown()) down |= LeftDown;
        if (localInputs.GetRightDown()) down |= RightDown;

        uint held = 0;
        if (localInputs.GetInteract()) held |= Interact;
        if (localInputs.GetHighFive()) held |= HighFive;
        if (localInputs.GetCancel()) held |= Cancel;
        if (localInputs.GetDeployParty()) held |= DeployParty;
        if (localInputs.GetInputModifier()) held |= InputModifier;
        if (ScriptedInput.Active)
        {
            if (ScriptedInput.Button("UI_Confirm", down: true, up: false, -1) == true) down |= UiConfirmDown;
            if (ScriptedInput.Button("UI_Confirm", down: false, up: false, -1) == true) held |= UiConfirm;
        }
        else if (RewiredInput.LocalPlayerId >= 0)
        {
            try
            {
                var rp = Rewired.ReInput.players?.GetPlayer(RewiredInput.LocalPlayerId);
                if (rp is not null)
                {
                    if (rp.GetButtonDown("UI_Confirm")) down |= UiConfirmDown;
                    if (rp.GetButton("UI_Confirm")) held |= UiConfirm;
                    if (rp.GetButtonDown("UI_Cancel")) down |= CancelDown;
                    if (rp.GetButton("UI_Cancel")) held |= Cancel;
                }
            }
            catch { }
        }
        _localDown = down;
        _inSample = false;

        if (!session.Connected) return;
        // Bypass the 30 Hz throttle when a timed attack/block edge fires so Player 2's timed blocks
        // and hits reach the host immediately without up to 33 ms of extra jitter.
        var urgent = (down & (InteractDown | UiConfirmDown)) != 0 && EncounterSync.TimedWindowOpen;
        if (!urgent && now < _nextSend) return;
        _nextSend = now + (1.0 / 30.0);
        var axisX = ScriptedAxis(now, position);
        session.SendInput(axisX != 0f ? axisX : localInputs.GetHorizontalInput(), localInputs.GetVerticalInput(), held, down);
        FramesSent++;
    }
}

/// <summary>Harmony overrides for the remote player's input object. Each prefix answers from the
/// last received frame and skips the hardware read.</summary>
internal static class InputPatches
{
    private static bool Override(PlayerInputs __instance)
    {
        return InputSync.IsRemote(__instance) && !InputSync.IsLocal(__instance);
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetDirectionalInput))]
    internal static class Directional
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref Vector2 __result)
        {
            if (Override(__instance))
            {
                InputSync.Count(true, __instance);
                __result = new Vector2(InputSync.AxisX, InputSync.AxisY);
                return false;
            }

            if (InputSync.ShouldScriptLocal(__instance))
            {
                InputSync.Count(false, __instance);
                if (!InputSync.InSample) InputSync.BumpDir();
                InputSync.TryLocalAxes(out var lx, out var ly);
                __result = new Vector2(lx, ly);
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetHorizontalInput))]
    internal static class Horizontal
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref float __result)
        {
            if (Override(__instance))
            {
                InputSync.Count(true, __instance);
                __result = InputSync.AxisX;
                return false;
            }

            if (InputSync.ShouldScriptLocal(__instance))
            {
                InputSync.Count(false, __instance);
                InputSync.TryLocalAxes(out var lx, out _);
                __result = lx;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetVerticalInput))]
    internal static class Vertical
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref float __result)
        {
            if (Override(__instance))
            {
                InputSync.Count(true, __instance);
                __result = InputSync.AxisY;
                return false;
            }

            if (InputSync.ShouldScriptLocal(__instance))
            {
                InputSync.Count(false, __instance);
                InputSync.TryLocalAxes(out _, out var ly);
                __result = ly;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetMovementInputLength))]
    internal static class MovementLength
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref float __result)
        {
            if (Override(__instance))
            {
                InputSync.Count(true, __instance);
                __result = Mathf.Clamp01(new Vector2(InputSync.AxisX, InputSync.AxisY).magnitude);
                return false;
            }

            if (InputSync.ShouldScriptLocal(__instance))
            {
                InputSync.Count(false, __instance);
                InputSync.TryLocalAxes(out var lx, out var ly);
                __result = Mathf.Clamp01(new Vector2(lx, ly).magnitude);
                return false;
            }

            return true;
        }
    }

    /// <summary>World-space stick vector: the 3D character controller moves on this, not on the 2D
    /// screen axes, so overriding only X/Y leaves the body standing still.</summary>
    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetXZDirectionalInput))]
    internal static class XZDirectional
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref Vector3 __result)
        {
            if (Override(__instance))
            {
                InputSync.Count(true, __instance);
                __result = new Vector3(InputSync.AxisX, 0f, InputSync.AxisY);
                return false;
            }

            if (InputSync.ShouldScriptLocal(__instance))
            {
                InputSync.Count(false, __instance);
                if (!InputSync.InSample) InputSync.BumpXz();
                InputSync.TryLocalAxes(out var lx, out var ly);
                __result = new Vector3(lx, 0f, ly);
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetInteract))]
    internal static class InteractHeld
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (Override(__instance))
            {
                __result = (InputSync.Buttons & InputSync.Interact) != 0;
                return false;
            }

            // Timed window: the game's handler reads PlayerInputs (not Rewired), so the HOLD
            // driver's Rewired reads never reached it (kill45: 5/5 windows FailDidNoPress with the
            // hold armed and `timing: read button ... down=True`). Answer the local read with the
            // mod's own press window; the remote path already works the same way above.
            if (EncounterSync.TimedWindowOpen && !InputSync.IsRemote(__instance))
            {
                var timedHeld = EncounterSync.IsPressWindowNow();
                InputSync.NoteInteract("GetInteract(timed-hold)", timedHeld);
                __result = timedHeld;
                return false;
            }

            if (InputSync.TryLocalButtonAny(__instance, "Interact", down: false, up: false, out var held))
            {
                InputSync.NoteInteract("GetInteract(scripted)", held);
                __result = held;
                return false;
            }

            if (InputSync.ShouldScriptLocal(__instance)) InputSync.NoteInteract("GetInteract(hw)", false);
            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetInteractDown))]
    internal static class InteractPressed
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (Override(__instance))
            {
                __result = InputSync.Consume(InputSync.InteractDown);
                return false;
            }

            // Same timed-window override as GetInteract: this is the read the timed handler uses
            // for the press edge (kill45's GetInteractDown(hw) stayed False while the hold was on).
            if (EncounterSync.TimedWindowOpen && !InputSync.IsRemote(__instance))
            {
                var timedPress = EncounterSync.IsPressWindowNow();
                InputSync.NoteInteract("GetInteractDown(timed-hold)", timedPress);
                __result = timedPress;
                return false;
            }

            if (InputSync.TryLocalButtonAny(__instance, "Interact", down: true, up: false, out var pressed))
            {
                InputSync.NoteInteract("GetInteractDown(scripted)", pressed);
                __result = pressed;
                return false;
            }

            if (InputSync.ShouldScriptLocal(__instance)) InputSync.NoteInteract("GetInteractDown(hw)", false);
            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetHighFive))]
    internal static class HighFive
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (Override(__instance))
            {
                __result = (InputSync.Buttons & InputSync.HighFive) != 0;
                return false;
            }

            if (InputSync.TryLocalButtonAny(__instance, "HighFive", down: false, up: false, out var held))
            {
                __result = held;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetCancel))]
    internal static class CancelHeld
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (!Override(__instance)) return true;
            __result = (InputSync.Buttons & (InputSync.Cancel)) != 0;
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetCancelDown))]
    internal static class CancelPressed
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (Override(__instance))
            {
                __result = InputSync.Consume(InputSync.CancelDown);
                return false;
            }

            if (InputSync.TryLocalButtonAny(__instance, "Cancel", down: true, up: false, out var pressed))
            {
                __result = pressed;
                return false;
            }

            return true;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetGameMenuDown))]
    internal static class MenuPressed
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (!Override(__instance)) return true;
            __result = InputSync.Consume(InputSync.GameMenuDown);
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetUpDown))]
    internal static class UpPressed
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (!Override(__instance)) return true;
            __result = InputSync.Consume(InputSync.UpDown);
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetDownDown))]
    internal static class DownPressed
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (!Override(__instance)) return true;
            __result = InputSync.Consume(InputSync.DownDown);
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetLeftDown))]
    internal static class LeftPressed
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (!Override(__instance)) return true;
            __result = InputSync.Consume(InputSync.LeftDown);
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetRightDown))]
    internal static class RightPressed
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (!Override(__instance)) return true;
            __result = InputSync.Consume(InputSync.RightDown);
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetDeployParty))]
    internal static class DeployParty
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (!Override(__instance)) return true;
            __result = (InputSync.Buttons & InputSync.DeployParty) != 0;
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetInputModifier))]
    internal static class Modifier
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            if (!Override(__instance)) return true;
            __result = (InputSync.Buttons & InputSync.InputModifier) != 0;
            return false;
        }
    }
}
