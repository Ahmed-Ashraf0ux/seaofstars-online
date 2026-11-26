using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using SeaOfStarsOnline.Net;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// Host-authoritative encounters. The host observes its own battle start/end, snapshots the
/// participants and turn order, and broadcasts them; peers make their game enter/leave the same
/// encounter through the game's own entry point (<see cref="Encounter.InitiateEncounter"/> /
/// <see cref="Encounter.SetEncounterDone"/>) instead of replaying the trigger script.
///
/// HP is owned by the host: a postfix on the player/enemy target's <c>HitHP</c> sends one event per
/// hit, peers stop mutating HP locally while an authoritative encounter is active and apply the host
/// value. Every event carries (epoch, seq) and is deduplicated per actor.
///
/// Wire: frames are the session frame ('S', <see cref="Session.ProtocolVersion"/>, type, body) so
/// the protocol version does not change. Types 16..19 live on the control channel (16 start,
/// 17 end, 18 HP event are reliable; 19 combat timing is unreliable, fire-and-forget).
/// TryHandle is exposed for the integrator; this class also subscribes to
/// <see cref="ITransport.Received"/> itself, so both paths are safe (start/end are idempotent per
/// epoch, HP events are deduplicated per actor).
/// </summary>
internal static class EncounterSync
{
    // ---- wire -------------------------------------------------------------------------------
    public const byte MsgEncounterStart = 16;
    public const byte MsgEncounterEnd = 17;
    public const byte MsgHpEvent = 18;
    public const byte MsgCombatTiming = 19;
    public const byte MsgEncounterRequest = 20;   // peer asks the host to start a contact encounter
    public const byte MsgTurn = 21;               // host-authoritative turn owner
    public const byte MsgHitFromPeer = 22;        // peer hit intent: epoch, attacker/target keys,
                                                  // damage, guest seq — never HP; the host derives it

    private const byte ChannelControl = 1;
    private const byte FirstPrivateType = 16;

    // ---- session / observation --------------------------------------------------------------
    private static Session? _session;
    private static bool _subscribed;
    private static bool _peerSubscribed;
    // Last host start payload, re-sent when a peer connects or reconnects (a restarted guest
    // otherwise misses MsgEncounterStart and comes up epoch=0/inputIn=0).
    private static byte[]? _hostStartPayload;
    private static double _hostStartAt;
    private static double _lastTick = -1;
    private static double _nextRunningDiag;
    private static double _startDeferUntil;
    private static string _pendingStartName = "";
    private static Vector3 _pendingStartPos;
    private static string _pendingStartInit = "";
    private static double _pendingStartUntil;
    private static double _nextPendingTry;
    private static double _nextDeferDiag;
    private static bool _isHost;
    private static Encounter? _activeEncounter;
    private static bool _observedActive;
    private static uint _localEpoch;
    private static uint _epochCounter;
    private static uint _appliedEpoch;
    private static bool _authorityEnding;
    private static string _appliedName = "";
    private static Vector3 _appliedPosition;
    // Host start cached for local-start: the guest's own encounter can end and restart, and the
    // restarted one must keep the host's epoch or the turn/HP sync is inert (real7: epoch=0).
    private static uint _hostStartEpoch;
    private static string _hostStartName = "";
    private static Vector3 _hostStartPos;
    private static string _hostStartInit = "";
    private static double _nextSnapshot;
    private static double _nextTiming;
    private static long _seq;

    private static readonly Dictionary<string, long> LastHpSeq = new();
    private static readonly Dictionary<string, int> LastHpValue = new();
    private static readonly Dictionary<string, PendingHit> PendingHits = new();
    private static readonly Dictionary<string, TimingSample> TimingByCharacter = new();
    private static readonly Dictionary<string, double> TurnGateLogged = new();
    private static readonly HashSet<uint> AppliedStarts = new();
    private static readonly HashSet<uint> AppliedEnds = new();

    private struct PendingHit
    {
        public string Key;
        public float Damage;
        public double At;
    }

    private struct TimingSample
    {
        public float Advance;
        public float Rewind;
        public double At;
    }

    /// <summary>Message types this file owns; the session dispatcher can use this to route.</summary>
    public static bool Handles(byte type) => type >= FirstPrivateType && type <= MsgHitFromPeer;

    /// <summary>
    /// Main-thread tick. Called by the <see cref="SessionTickPatch"/> postfix; safe to call
    /// explicitly too (the same session timestamp is ignored).
    /// </summary>
    public static void Tick(Session session, double now)
    {
        if (session is null || session.Disposed) return;
        if (_lastTick == now) return;
        _lastTick = now;

        try
        {
            Attach(session);
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: attach failed: " + Diag.Describe(ex));
            return;
        }

        try
        {
            if (session.Transport.IsOwner) TryDebugEncounter(now);
        }
        catch (Exception ex)
        {
            Diag.Log("debug: encounter trigger failed: " + Diag.Describe(ex));
        }

        try
        {
            // Local-start: hold the guest's contact trigger closed until both co-op players are
            // present, then run the game's real trigger path. Must run before ObserveAndDrive so
            // the start-request branch never fires in this mode.
            LocalStartTick(now);
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: local-start tick failed: " + Diag.Describe(ex));
        }

        try
        {
            ObserveAndDrive(session, now);
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: tick failed: " + Diag.Describe(ex));
        }

        try
        {
            HandlerPollTick(now);
        }
        catch (Exception ex)
        {
            Diag.Log("timing: hpoll failed: " + Diag.Describe(ex));
        }

        try
        {
            ForcedPeerHitTick(now);
        }
        catch (Exception ex)
        {
            Diag.Log("combat: forced peer hit tick failed: " + Diag.Describe(ex));
        }

        try
        {
            MenuDumpTick(now);
        }
        catch (Exception ex)
        {
            Diag.Log("menu: tick failed: " + Diag.Describe(ex));
        }

        try
        {
            TurnObsTick(now);
        }
        catch (Exception ex)
        {
            Diag.Log("turnobs: tick failed: " + Diag.Describe(ex));
        }

        try
        {
            SendTurnIfChanged(session);
        }
        catch (Exception ex)
        {
            Diag.Log("turn: send tick failed: " + Diag.Describe(ex));
        }

        try
        {
            ReapplyTurnIfNeeded();
        }
        catch (Exception ex)
        {
            Diag.Log("turn: reapply tick failed: " + Diag.Describe(ex));
        }

        try
        {
            TimingTick(now);
        }
        catch (Exception ex)
        {
            Diag.Log("timing: tick failed: " + Diag.Describe(ex));
        }

        try
        {
            PrunePendingHits(now);
        }
        catch
        {
            // never let bookkeeping break the game tick
        }
    }

    // ---- debug timed-window probe / press (SOSO_DEBUG_TIMED=1) ------------------------------
    // The timed attack/block window is the game's own input phase: AbstractTimedAttackHandler /
    // TimedBlockHandler.IsInputPhaseStarted(). Log its open/close instead of spraying taps, and
    // (with the same flag) answer the confirm/interact reads while it is open.
    private static readonly bool TimedDebug = Environment.GetEnvironmentVariable("SOSO_DEBUG_TIMED") == "1";
    // Hook-only mode: log every plausible handler method call (args + stack) without forcing a
    // press, so a scenario or human press can name the call site that sets inputPressed.
    private static readonly bool TimedHook = Environment.GetEnvironmentVariable("SOSO_DEBUG_TIMED_HOOK") == "1";
    // Hold mode: button down from shortly after the phase opens until it closes (a person can
    // hold; if CanPressInput samples the state, the hold registers at the first true sample).
    private static readonly bool TimedHold = Environment.GetEnvironmentVariable("SOSO_DEBUG_TIMED_HOLD") == "1";
    private static readonly bool TimedNoDrive = Environment.GetEnvironmentVariable("SOSO_DEBUG_TIMED_NODRIVE") == "1";
    /// <summary>Control switch: install no debug hooks at all (timing or combat). Used to decide
    /// whether a crash is ours or the game's.</summary>
    private static readonly bool NoHooks = Environment.GetEnvironmentVariable("SOSO_NO_HOOKS") == "1";
    /// <summary>Bisect rung: a = getters only, b = +setters/turn-drivers, c = +input/result hooks,
    /// d = everything (default). A rung that crashes names the bad detour.</summary>
    private static readonly string HookGroup = (Environment.GetEnvironmentVariable("SOSO_HOOK_GROUP") ?? "d").Trim().ToLowerInvariant();
    /// <summary>p1: keep the 50 ms reflection polling and all logging, install no patch at all.</summary>
    private static readonly bool PollingOnly = HookGroup is "none" or "off" or "p1";
    /// <summary>Polling-only turn observer: reads the encounter and logs one line per transition,
    /// with no Harmony patch anywhere.</summary>
    private static readonly bool TurnObs = Environment.GetEnvironmentVariable("SOSO_TURN_OBS") == "1";
    // Log every read of the QTE-relevant actions (no first-per-key dedup) across the phase.
    private static readonly bool TimedReads = Environment.GetEnvironmentVariable("SOSO_DEBUG_TIMED_READS") == "1";
    /// <summary>State (B) diagnostic: is the attack handler present before any phase opens, and does
    /// the game's own AbstractTimedAttackHandler.BeginInputPhase ever run? The existing handler hook
    /// installs at window open, so it can never explain a phase that never opens. This hook installs
    /// on the first tick and also reports the guard states that used to return silently.</summary>
    private static readonly bool PhasePath = Environment.GetEnvironmentVariable("SOSO_DEBUG_PHASEPATH") == "1";
    /// <summary>Local-start design: the guest holds its own EncounterTrigger closed until
    /// activeCoopPlayers>=2, then runs the game's real trigger path itself. No outbound start
    /// request; the host starts its own encounter independently. Env SOSO_LOCAL_START=1.</summary>
    private static readonly bool LocalStart = Environment.GetEnvironmentVariable("SOSO_LOCAL_START") == "1";
    /// <summary>Experiment: skip the own-trigger contact/wait/walk and use the mod-start path
    /// directly, so the pre-init withhold can be tested.</summary>
    private static readonly bool ForceModStart = Environment.GetEnvironmentVariable("SOSO_LOCAL_START_FORCE_MOD") == "1";
    internal static bool TimedDebugEnabled => TimedDebug;
    internal static bool TimedWindowOpen => TimedDebug && (_timedAttackOpen || _timedBlockOpen);
    internal static bool TimedPressNow => _timedPressNow;
    internal static string TimedKind => _timedKind;

    internal static bool IsTimedAction(string? actionName) =>
        !string.IsNullOrEmpty(actionName) &&
        (actionName.IndexOf("UI_Confirm", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("Interact", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("AdvanceTime", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("RewindTime", StringComparison.OrdinalIgnoreCase) >= 0 ||
         actionName.IndexOf("UIAssignConfirm", StringComparison.OrdinalIgnoreCase) >= 0);
    private static bool _timedAttackOpen;
    private static bool _timedBlockOpen;
    private static long _timedOpens;
    private static bool _timedPropsDumped;
    private static double _timedWindowOpenedAt;
    private static double _nextStateLog;
    private static double _turnWatchUntil;
    private static string _turnWatchActor = "";
    private static string _turnWatchSeen = "";
    private static double _nextFastPoll;
    private static double _nextAxisLog;
    // Operative deadline for the current window: the before- or after-hit timestamp, whichever is
    // real (the other stays float.MinValue). Frozen at window open per phase.
    private static string _timedKind = "none";
    private static double _timedDeadline = double.NaN;
    private static object? _timedHandler;
    private static bool _timedPressNow;
    private static double _nextPressLog;
    private static double _nextPendingLog;
    private static bool _combatHookInstalled;
    private static bool _pollingOnlyLogged;
    private static readonly HashSet<string> CombatHookSeen = new();
    private static readonly Dictionary<string, int> CombatRetCounts = new();
    internal static bool CombatHooksArmed => _combatHookInstalled;

    /// <summary>Capture which deadline is operative at window open: before if only it is real,
    /// after if only it is real, else the later one. The timeline log (pre-fix runs) shows one
    /// attack per kind: before=22.166/after=MinValue and the reverse.</summary>
    internal static void FreezeDeadline(object? handler)
    {
        try
        {
            var before = AsDouble(Prop(handler, "beforeHitWindowEndTime"));
            var after = AsDouble(Prop(handler, "afterHitWindowEndTime"));
            var beforeReal = before > -1e30;
            var afterReal = after > -1e30;
            _timedKind = beforeReal && (!afterReal || before >= after) ? "before" : "after";
            _timedDeadline = beforeReal && afterReal ? Math.Max(before, after) : beforeReal ? before : after;
        }
        catch { _timedKind = "none"; _timedDeadline = double.NaN; }
    }

    /// <summary>True while the game's QTE handler is waiting for a result. Any press delivered in
    /// this state kills the process (CoreCLR 0xc0000005), so every input source must check it.</summary>
    /// <summary>The metric that corresponds to "a row is selected and shown": the EventSystem's
    /// selected object, and only those BattleCommandSelectorItems that actually live under an
    /// active BattleCommandSelector (the 13 objects we counted before were prefab templates).</summary>
    /// <summary>Handler state that governs whether a press can ever be accepted: the updatable
    /// handle (the QTE window opens from IUpdatableUpdate), inputEnabled, the reset-blocker list
    /// and the window/feedback flags.</summary>
    private static string HandlerProbe(object? h)
    {
        if (h is null) return "handler=null";
        string Val(string n)
        {
            try
            {
                var v = Prop(h, n);
                if (v is null) return "null";
                var count = Prop(v, "Count");
                return count is null ? v.ToString() ?? "null" : $"n={AsInt(count)}";
            }
            catch (Exception ex) { return "?" + ex.GetType().Name; }
        }
        return $"handler updatableHandle={Val("updatableHandle")} inputEnabled={Val("inputEnabled")} " +
               $"blockers={Val("inputResetBlockers")} mult={Val("windowDurationMultiplier")} " +
               $"tracking={Val("trackingAfterHit")} feedback={Val("doQTEResultFeedback")}";
    }

    private static string MenuProbe()
    {
        try
        {
            var es = UnityEngine.EventSystems.EventSystem.current;
            var sel = es is null ? null : es.currentSelectedGameObject;
            var selDesc = sel is null ? "none"
                : $"{sel.name} active={sel.activeInHierarchy} path={PathOf(sel)}";
            var selectors = UnityEngine.Object.FindObjectsOfType<BattleCommandSelector>(true);
            var items = UnityEngine.Object.FindObjectsOfType<BattleCommandSelectorItem>(true);
            var live = new List<string>();
            var liveSelected = 0;
            if (items is not null)
            {
                foreach (var it in items)
                {
                    if (it is null) continue;
                    var under = false;
                    var t = it.transform.parent;
                    for (var i = 0; i < 6 && t is not null; i++)
                    {
                        if (t.GetComponent<BattleCommandSelector>() is not null) { under = true; break; }
                        t = t.parent;
                    }
                    if (!under) continue;
                    var isSel = sel is not null && sel == it.gameObject;
                    if (isSel) liveSelected++;
                    live.Add($"{it.name}(self={it.gameObject.activeSelf}{(isSel ? ",SEL" : "")})");
                }
            }
            return $"selected={selDesc} selectors={(selectors is null ? 0 : selectors.Length)} live={live.Count} liveSelected={liveSelected} [{string.Join(";", live)}]";
        }
        catch (Exception ex) { return "probe failed: " + ex.GetType().Name; }
    }

    private static string PathOf(GameObject go)
    {
        try
        {
            var parts = new List<string>();
            var t = go.transform;
            for (var i = 0; i < 5 && t is not null; i++) { parts.Insert(0, t.name); t = t.parent; }
            return string.Join("/", parts);
        }
        catch { return "?"; }
    }

    private static double _nextHandlerPoll;
    private static string _handlerSig = "";

    /// <summary>50 ms poll of the handler's own timestamps on both sides, logged on change: if the
    /// guest's deadlines never advance after phase start while the host's march forward, the
    /// guest's handler is not being ticked.</summary>
    private static void HandlerPollTick(double now)
    {
        if (now < _nextHandlerPoll) return;
        _nextHandlerPoll = now + 0.05;
        var controller = SafeController(_activeEncounter ?? FindEncounter());
        if (controller is null) return;
        var turn = "";
        try { turn = ActorName(controller.CurrentTurnMainActor); } catch { }
        // Always on (guest only): name the player set and fightStarted on every change, so a run
        // states whether the apply gate was met and whether the fight actually started.
        if (!_isHost) FightWatchTick(now, controller, turn);
        // State (B): report the whole guard, including the branches that used to return silently
        // (no turn actor, no local actor, no handler, phaseStarts<1). This is what the 17:20 run
        // could not say: 532 turn samples and not one line about why there was no phase.
        if (PhasePath) PhaseStateTick(now, controller, turn);
        if (string.IsNullOrEmpty(turn)) return;
        // Resolve the actor exactly as the turn setter does; a strict name comparison here was
        // the guard that let no sample through while the guest held the turn for 436 samples.
        object? h = null;
        try
        {
            if (LocalActorFor(turn) is PlayerCombatActor pc) h = pc.timedAttackHandler;
        }
        catch { return; }
        if (h is null) return;
        var starts = AsInt(Prop(h, "inputPhaseStartCount"));
        if (starts < 1) return;
        var before = AsDouble(Prop(h, "beforeHitWindowEndTime"));
        var after = AsDouble(Prop(h, "afterHitWindowEndTime"));
        var pressed = AsBool(Prop(h, "inputPressed"));
        var pending = AsInt(Prop(h, "timedAttackResultsPending"));
        var can = "?";
        try { can = controller.CanDoNextTurn().ToString(); } catch { }
        var sig = $"{starts}|{before:F3}|{after:F3}|{pressed}|{pending}|{can}";
        if (sig == _handlerSig) return;
        _handlerSig = sig;
        Diag.Log($"timing: hpoll role={(_isHost ? "host" : "guest")} starts={starts} before={before:F3} after={after:F3} pressed={pressed} pending={pending} canNext={can} t={now:F2}");
    }

    private static string _fightWatchSig = "";

    /// <summary>Guest: one line per change of the encounter player set / FightStarted / turn.
    /// Cheap (three reflection reads) and always on, so every run records whether the gate was met
    /// and whether the fight started after the apply.</summary>
    private static void FightWatchTick(double now, EncounterController controller, string turn)
    {
        try
        {
            var players = EncounterPlayersCount();
            var active = CoopActiveCount();
            var fight = SafeBool(() => controller.FightStarted);
            var sig = $"{players}|{active}|{fight}|{turn}";
            if (sig == _fightWatchSig) return;
            _fightWatchSig = sig;
            Diag.Log($"encounter: fight state players={players} activeCoopPlayers={active} fightStarted={fight} turn='{turn}' t={now:F2}");
        }
        catch { }
    }

    private static string _phaseStateSig = "";

    /// <summary>One line per change while a turn is held: FightStarted, the handler's existence and
    /// owner, and whether the actor's input objects exist. That separates "no handler at all",
    /// "handler exists but belongs to another actor", "handler created but BeginInputPhase never
    /// called (starts=0)", and "the fight never started, so the turn flow never armed the menu".</summary>
    private static void PhaseStateTick(double now, EncounterController controller, string turn)
    {
        try
        {
            InstallPhasePathHook();
            var fight = "?";
            try { fight = controller.FightStarted.ToString(); } catch { }
            var stack = SafeStackCount(controller).ToString();
            CombatActor? actor = null;
            try { if (!string.IsNullOrEmpty(turn)) actor = LocalActorFor(turn); } catch { }
            object? h = null;
            if (actor is PlayerCombatActor pc) { try { h = pc.timedAttackHandler; } catch { } }
            string state;
            if (h is null)
            {
                state = $"none actorFound={(actor is null ? "no" : "yes")} actor='{ActorName(actor)}'";
            }
            else
            {
                var starts = AsInt(Prop(h, "inputPhaseStartCount"));
                var enabled = Prop(h, "inputEnabled");
                var open = "?";
                try { open = ((TimedInputHandler)h).IsInputPhaseStarted().ToString(); } catch (Exception ex) { open = "?" + ex.GetType().Name; }
                var owner = "";
                try { owner = ActorName(Prop(h, "combatActor") as CombatActor); } catch { }
                var pi = "?"; var ui = "?";
                try { pi = Prop(actor, "playerInputs") is null ? "null" : "yes"; } catch { }
                try { ui = Prop(actor, "uiInputs") is null ? "null" : "yes"; } catch { }
                state = $"yes starts={starts} open={open} enabled={enabled} owner='{owner}' playerInputs={pi} uiInputs={ui}";
            }
            var sig = $"{fight}|{stack}|{turn}|{state}";
            if (sig == _phaseStateSig) return;
            _phaseStateSig = sig;
            Diag.Log($"timing: phasestate role={(_isHost ? "host" : "guest")} fight={fight} stack={stack} turn='{turn}' handler={state} t={now:F2}");
        }
        catch (Exception ex) { Diag.Log("timing: phasestate failed: " + ex.GetType().Name); }
    }

    private static bool _phasePathInstalled;

    /// <summary>Patch the game's own phase entry (AbstractTimedAttackHandler.BeginInputPhase /
    /// EndInputPhase) before any attack exists, so a run names whether the host calls it and proves
    /// its absence on the guest. No EncounterController patch; no reflection reads beyond the
    /// handler's own fields.</summary>
    private static void InstallPhasePathHook()
    {
        if (_phasePathInstalled) return;
        _phasePathInstalled = true;
        try
        {
            var harmony = new Harmony("seaofstars.phasepath");
            var post = new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(PhasePathPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            var patched = new List<string>();
            foreach (var n in new[] { "BeginInputPhase", "EndInputPhase" })
            {
                var m = typeof(AbstractTimedAttackHandler).GetMethod(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (m is null) { Diag.Log($"timing: phasepath missing AbstractTimedAttackHandler.{n}"); continue; }
                try { harmony.Patch(m, postfix: post); patched.Add("AbstractTimedAttackHandler." + n); }
                catch (Exception ex) { Diag.Log($"timing: phasepath patch {n} failed: {Diag.FullError(ex)}"); }
            }
            // Who enables the handler's input, and does the player's attack command even ask for a
            // basic attack? Both are silent on a guest whose turn was set by the field setter only.
            try
            {
                var setEnabled = typeof(TimedInputHandler).GetMethod("SetInputEnabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (setEnabled is not null)
                {
                    harmony.Patch(setEnabled, postfix: new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(SetInputEnabledPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                    patched.Add("TimedInputHandler.SetInputEnabled");
                }
            }
            catch (Exception ex) { Diag.Log("timing: phasepath setinput patch failed: " + Diag.FullError(ex)); }
            try
            {
                var basic = typeof(PlayerCombatActor).GetMethod("GetBasicAttack", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (basic is not null)
                {
                    harmony.Patch(basic, postfix: new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(GetBasicAttackPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                    patched.Add("PlayerCombatActor.GetBasicAttack");
                }
            }
            catch (Exception ex) { Diag.Log("timing: phasepath basicattack patch failed: " + Diag.FullError(ex)); }
            Diag.Log($"timing: phasepath installed methods=[{string.Join(",", patched)}]");
        }
        catch (Exception ex) { Diag.Log("timing: phasepath install failed: " + Diag.Describe(ex)); }
    }

    private static void PhasePathPostfix(AbstractTimedAttackHandler __instance, MethodBase __originalMethod)
    {
        try
        {
            var owner = "";
            try { owner = ActorName(Prop(__instance, "combatActor") as CombatActor); } catch { }
            var open = "?";
            try { open = __instance.IsInputPhaseStarted().ToString(); } catch { }
            Diag.Log($"timing: phasepath role={(_isHost ? "host" : "guest")} call={__originalMethod?.Name} " +
                     $"owner='{owner}' starts={AsInt(Prop(__instance, "inputPhaseStartCount"))} open={open} " +
                     $"pending={AsInt(Prop(__instance, "timedAttackResultsPending"))} t={Session.Now():F2}");
        }
        catch (Exception ex) { Diag.Log("timing: phasepath postfix failed: " + ex.GetType().Name); }
    }

    private static void SetInputEnabledPostfix(TimedInputHandler __instance, bool InputEnabled)
    {
        try
        {
            var owner = "";
            try { owner = ActorName(Prop(__instance, "combatActor") as CombatActor); } catch { }
            Diag.Log($"timing: phasepath setinput role={(_isHost ? "host" : "guest")} value={InputEnabled} " +
                     $"owner='{owner}' starts={AsInt(Prop(__instance, "inputPhaseStartCount"))} " +
                     $"handler={__instance.GetType().Name} t={Session.Now():F2}");
        }
        catch (Exception ex) { Diag.Log("timing: phasepath setinput postfix failed: " + ex.GetType().Name); }
    }

    private static int _basicAttackLogs;

    private static void GetBasicAttackPostfix(PlayerCombatActor __instance)
    {
        if (_basicAttackLogs >= 20) return;
        _basicAttackLogs++;
        try
        {
            Diag.Log($"timing: phasepath basicattack role={(_isHost ? "host" : "guest")} " +
                     $"actor='{ActorName(__instance)}' t={Session.Now():F2}");
        }
        catch (Exception ex) { Diag.Log("timing: phasepath basicattack postfix failed: " + ex.GetType().Name); }
    }

    private static bool _phaseSampled;

    /// <summary>One guaranteed sample per run: the first time the guest holds a turn and its
    /// handler has started an input phase, print the same handler fields the host shows at open,
    /// plus the handler's Pointer, so the comparison no longer waits for a lucky window.</summary>
    private static void PhaseProbeOnce(EncounterController controller, string turnName)
    {
        if (_isHost || _phaseSampled || string.IsNullOrEmpty(turnName)) return;
        try
        {
            var actors = FindEncounter()?.PlayerActors;
            if (actors is null) return;
            for (var i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                if (actor is null) continue;
                if (ActorName(actor) != turnName) continue;
                var h = actor.timedAttackHandler;
                if (h is null) return;
                var starts = AsInt(Prop(h, "inputPhaseStartCount"));
                if (starts < 1) return;
                _phaseSampled = true;
                var ptr = "?";
                try { ptr = Prop(h, "Pointer")?.ToString() ?? "null"; } catch { }
                Diag.Log($"timing: phase probe role=guest phaseStarts={starts} pointer={ptr} {HandlerProbe(h)} t={Session.Now():F2}");
                return;
            }
        }
        catch (Exception ex) { Diag.Log("timing: phase probe failed: " + ex.GetType().Name); }
    }

    private static readonly bool MenuDump = Environment.GetEnvironmentVariable("SOSO_MENU_DUMP") == "1";
    private static double _nextMenuDump;
    private static int _lastDumpStack = -1;

    /// <summary>Once a second while a guest holds a turn: what the command menu actually is. If a
    /// local start gives a real menu this shows it; if not, it names what the menu was waiting for.</summary>
    private static void MenuDumpTick(double now)
    {
        if (!MenuDump) return;
        if (now < _nextMenuDump) return;
        _nextMenuDump = now + 1.0;
        var controller = SafeController(_activeEncounter ?? FindEncounter());
        if (controller is null) return;
        var turn = "";
        try { turn = ActorName(controller.CurrentTurnMainActor); } catch { }
        if (string.IsNullOrEmpty(turn)) return;
        PhaseProbeOnce(controller, turn);
        var stackNow = SafeStackCount(controller);
        var forced = stackNow != _lastDumpStack;
        _lastDumpStack = stackNow;
        if (forced) _nextMenuDump = 0;
        try
        {
            var selector = UnityEngine.Object.FindObjectOfType<BattleCommandSelector>(true);
            var items = UnityEngine.Object.FindObjectsOfType<BattleCommandSelectorItem>(true);
            var active = 0;
            if (items is not null) foreach (var it in items) { if (it is not null && it.gameObject.activeInHierarchy) active++; }
            Diag.Log($"menu: dump role={(_isHost ? "host" : "guest")} {MenuProbe()} selector={(selector is null ? "null" : "yes")} items={(items is null ? 0 : items.Length)} active={active} turn='{turn}' stack={SafeStackCount(controller)} {TurnMachineState(controller)} t={now:F2}");
        }
        catch (Exception ex) { Diag.Log("menu: dump failed: " + Diag.Describe(ex)); }
    }

    internal static bool PendingResults()
    {
        var handler = _timedHandler;
        if (handler is null) return false;
        // The property is an int (0/1), NOT a bool: AsBool returns false for it, which is why the
        // first two gates never engaged while the poll logged pending=1.
        var pending = AsInt(Prop(handler, "timedAttackResultsPending")) != 0;
        if (!pending) _tapSkipLogged = false;
        return pending;
    }

    private static bool _tapSkipLogged;

    /// <summary>One line per pending gap, so a run shows the block engaged and released.</summary>
    internal static void LogTapSkipped(string actionName)
    {
        if (_tapSkipLogged) return;
        _tapSkipLogged = true;
        Diag.Log($"timing: input blocked pending=1 action='{actionName}' t={Session.Now():F2}");
    }

    private static bool _holdActive;
    private static bool _driverLogged;

    /// <summary>One line when the continuous hold begins and one when it releases, with BOTH
    /// deadlines, so a run proves whether the driver was armed and which deadline ended it.</summary>
    private static void LogHold(bool hold, double before, double after, double now)
    {
        if (hold == _holdActive) return;
        _holdActive = hold;
        Diag.Log($"timing: hold {(hold ? "begin" : "release")} before={before:F3} after={after:F3} time={now:F3} t={Session.Now():F2}");
    }

    /// <summary>Effective driver flags, logged once, so a run states what it was actually armed with.</summary>
    private static void LogDriverFlags()
    {
        if (_driverLogged) return;
        _driverLogged = true;
        Diag.Log($"timing: driver hold={TimedHold} reads={TimedReads} nodrive={TimedNoDrive} hook={TimedHook} menuDump={MenuDump} group='{HookGroup}' t={Session.Now():F2}");
    }

    internal static bool IsPressWindowNow()
    {
        // True while the game's own active deadline is within 150 ms. Computed at the moment the
        // game reads the input (not from the 50 ms poll), so a tick that runs after the handler's
        // Update cannot leave the press one frame stale.
        if (!TimedDebug) return false;
        // Observe-only: track the window (so pending is readable) without ever driving a press.
        if (TimedNoDrive) return false;
        var heldHandler = _timedHandler;
        // Crash gate: pressing while timedAttackResultsPending is set terminates the process with
        // a CoreCLR 0xc0000005 (four runs: 16:19, 16:58, 17:30, 17:33). Never press, and never
        // hold, while a result is pending — release until the handler clears it.
        if (heldHandler is not null && AsInt(Prop(heldHandler, "timedAttackResultsPending")) != 0)
        {
            LogPendingSuppress();
            return false;
        }
        if (TimedHold && (_timedAttackOpen || _timedBlockOpen))
        {
            // Hold through the LATER of the two deadlines: the poll's "kind" is a guess and on the
            // guest it picked before=23.535 while the game closed on after=24.626, so a
            // deadline-relative press stopped ~1.1 s early and resolved FailDidNoPress.
            var h = _timedHandler;
            if (h is null) { LogHold(true, 0, 0, 0); return true; }
            var b = AsDouble(Prop(h, "beforeHitWindowEndTime"));
            var a = AsDouble(Prop(h, "afterHitWindowEndTime"));
            var latest = Math.Max(b > -1e30 ? b : double.MinValue, a > -1e30 ? a : double.MinValue);
            var now = Time.time;
            var hold = latest == double.MinValue || now <= latest;
            LogHold(hold, b, a, now);
            return hold;
        }
        var handler = _timedHandler;
        if (handler is null) return false;
        var before = AsDouble(Prop(handler, "beforeHitWindowEndTime"));
        var after = AsDouble(Prop(handler, "afterHitWindowEndTime"));
        var beforeReal = before > -1e30;
        var afterReal = after > -1e30;
        if (!beforeReal && !afterReal) return false;
        var deadline = beforeReal && afterReal ? Math.Max(before, after) : beforeReal ? before : after;
        var time = Time.time;
        return deadline > time && (deadline - time) <= 0.15;
    }

    /// <summary>Rate-limited breadcrumb for the crash gate, so a run proves the gate engaged.</summary>
    private static void LogPendingSuppress()
    {
        var now = Session.Now();
        if (now < _nextPendingLog) return;
        _nextPendingLog = now + 0.25;
        Diag.Log($"timing: press suppressed pending=1 (crash gate) t={now:F2}");
    }

    internal static bool TimedWants(string? actionName)
    {
        if (!TimedDebug || string.IsNullOrEmpty(actionName)) return false;
        if (!_timedAttackOpen && !_timedBlockOpen) return false;
        if (actionName.IndexOf("UI_Confirm", StringComparison.OrdinalIgnoreCase) < 0 &&
            actionName.IndexOf("Interact", StringComparison.OrdinalIgnoreCase) < 0 &&
            actionName.IndexOf("AdvanceTime", StringComparison.OrdinalIgnoreCase) < 0 &&
            actionName.IndexOf("RewindTime", StringComparison.OrdinalIgnoreCase) < 0 &&
            actionName.IndexOf("UIAssignConfirm", StringComparison.OrdinalIgnoreCase) < 0) return false;
        return IsPressWindowNow();
    }

    private static string TimedCharId(PlayerCombatActor actor)
    {
        try { return actor.characterDefinitionId.characterId ?? ""; } catch { return ""; }
    }

    private static void DumpTimedProps(object? handler)
    {
        if (_timedPropsDumped || handler is null) return;
        _timedPropsDumped = true;
        try
        {
            var names = new List<string>();
            foreach (var p in handler.GetType().GetProperties()) names.Add(p.Name);
            Diag.Log($"timing: handler type='{handler.GetType().FullName}' props=[{string.Join(",", names)}]");
            foreach (var name in new[] { "inputPressed", "timedAttackResultsPending", "inputPhaseStartCount", "beforeHitWindowEndTime", "afterHitWindowEndTime", "inputEnabled" })
            {
                try
                {
                    var p = handler.GetType().GetProperty(name);
                    if (p is null) { Diag.Log($"state: handler.{name} MISSING"); continue; }
                    Diag.Log($"state: handler.{name}={p.GetValue(handler)}");
                }
                catch (Exception ex) { Diag.Log($"state: handler.{name} threw {ex.GetType().Name}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Diag.Log("timing: handler dump failed: " + Diag.Describe(ex)); }
    }

    private static bool _hookInstalled;
    private static readonly Dictionary<string, int> HookCounts = new();
    private static readonly HashSet<string> HookReads = new();
    internal static bool HookEnabled => TimedHook;
    internal static bool HookWindowOpen => TimedHook && (_timedAttackOpen || _timedBlockOpen);

    internal static void HookRead(string key)
    {
        if (!TimedHook) return;
        lock (HookReads) { if (!HookReads.Add(key)) return; }
        Diag.Log($"timing: read {key} window={(_timedAttackOpen || _timedBlockOpen)} t={Session.Now():F2}");
    }

    internal static bool TraceAction(string? name) =>
        TimedReads && !string.IsNullOrEmpty(name) &&
        (name.IndexOf("UI_Confirm", StringComparison.OrdinalIgnoreCase) >= 0 ||
         name.IndexOf("Interact", StringComparison.OrdinalIgnoreCase) >= 0 ||
         name.IndexOf("UI_Start", StringComparison.OrdinalIgnoreCase) >= 0 ||
         name.IndexOf("UIMoveVertical", StringComparison.OrdinalIgnoreCase) >= 0 ||
         name.IndexOf("UIMoveHorizontal", StringComparison.OrdinalIgnoreCase) >= 0);

    internal static void HookReadAll(string key)
    {
        if (!TimedReads) return;
        Diag.Log($"timing: read-all {key} t={Session.Now():F2}");
    }

    private static void CanPressPostfix(bool __result)
    {
        Diag.Log($"timing: canpress result={__result} window={(_timedAttackOpen || _timedBlockOpen)} t={Session.Now():F2}");
    }

    /// <summary>Reads the handler's own inputPressed right after OnInputPressed, not at close
    /// (the close reads it after the handler has reset the field).</summary>
    private static void OnInputPressedPostfix(AbstractTimedAttackHandler __instance)
    {
        try
        {
            Diag.Log($"timing: oninputpressed inputPressed={AsBool(Prop(__instance, "inputPressed"))} " +
                     $"pending={AsInt(Prop(__instance, "timedAttackResultsPending"))} " +
                     $"window={(_timedAttackOpen || _timedBlockOpen)} t={Session.Now():F2}");
        }
        catch (Exception ex) { Diag.Log("timing: oninputpressed postfix failed: " + ex.GetType().Name); }
    }

    /// <summary>The team QTE result carries a PooledList&lt;QTEResult&gt;; log its count and the first
    /// entry's fields so a success can be tied to a damage/result value, not just the enum.</summary>
    private static string QteResults(object? result)
    {
        try
        {
            var list = Prop(result, "results");
            var count = AsInt(Prop(list, "Count"));
            if (count <= 0) return "count=0";
            object? first = null;
            try { first = list?.GetType().GetMethod("get_Item")?.Invoke(list, new object[] { 0 }); } catch { }
            if (first is null) return $"count={count} first=null";
            var props = new List<string>();
            foreach (var p in first.GetType().GetProperties())
            {
                try { if (p.GetIndexParameters().Length == 0) props.Add(p.Name + "=" + p.GetValue(first)); } catch { }
            }
            return $"count={count} first=[{string.Join(",", props)}]";
        }
        catch (Exception ex) { return "?" + ex.GetType().Name; }
    }

    /// <summary>Hook-only: patch every plausible method declared on the handler type with a
    /// logging postfix (args + one stack frame), so the call site that sets inputPressed is named
    /// by a scenario or human press instead of guessed.</summary>
    private static void InstallTimedHook(object? handler)
    {
        if (!TimedHook || _hookInstalled || handler is null) return;
        _hookInstalled = true;
        // Bisect rungs: (a) and (b) install no handler hooks at all; (c) installs only the input
        // and result callbacks; (d) installs every declared method (the original behaviour).
        if (HookGroup.StartsWith("a") || HookGroup == "b")
        {
            Diag.Log($"timing: hook skipped group={HookGroup} (handler hooks only from group c)");
            return;
        }
        try
        {
            var type = handler.GetType();
            var names = new List<string>();
            var harmony = new Harmony("seaofstars.timedhook");
            var postfix = new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(TimedHookPostfix), BindingFlags.Static | BindingFlags.NonPublic));
            if (HookGroup == "c")
            {
                foreach (var n in new[] { "OnInputPressed", "OnSelfAttackResultReady", "OnAttackResultReady" })
                {
                    var m = type.GetMethod(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                            ?? type.BaseType?.GetMethod(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (m is null) { Diag.Log($"timing: hook group=c missing {n}"); continue; }
                    try { harmony.Patch(m, postfix: postfix); names.Add(type.Name + "." + n); }
                    catch (Exception ex) { Diag.Log($"timing: hook patch {n} failed: {ex.GetType().Name}"); }
                }
                Diag.Log($"timing: hook group=c type='{type.FullName}' methods=[{string.Join(",", names)}]");
                return;
            }
            foreach (var t in new[] { type, type.BaseType })
            {
                if (t is null || t == typeof(object) || t == typeof(MonoBehaviour)) continue;
                foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (m.IsAbstract || m.IsGenericMethodDefinition) continue;
                    var n = m.Name;
                    if (n.StartsWith("get_") || n.StartsWith("set_") ||
                        n is "Equals" or "GetHashCode" or "ToString" or "Finalize" or "MemberwiseClone") continue;
                    names.Add(t.Name + "." + n + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name)) + ")");
                    try { harmony.Patch(m, postfix: postfix); }
                    catch (Exception ex) { Diag.Log($"timing: hook patch {t.Name}.{n} failed: {ex.GetType().Name}"); }
                }
            }
            try
            {
                var canPress = type.BaseType?.GetMethod("CanPressInput", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (canPress is not null)
                    harmony.Patch(canPress, postfix: new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(CanPressPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                var onInput = type.BaseType?.GetMethod("OnInputPressed", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (onInput is not null)
                    harmony.Patch(onInput, postfix: new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(OnInputPressedPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception ex) { Diag.Log("timing: canpress patch failed: " + ex.GetType().Name); }
            Diag.Log($"timing: hook type='{type.FullName}' methods=[{string.Join(",", names)}]");
        }
        catch (Exception ex) { Diag.Log("timing: hook install failed: " + Diag.Describe(ex)); }
    }

    /// <summary>Hook the damage and turn-handoff path from the live controller instance: patch
    /// DoDamageHit (whatever consumes the QTE TeamQTEResult), the damage-bar hits, and the turn
    /// handoff (EndTurn/EndCurrentTurn/DoNextTurn…/SetCurrentTurnMainActor/TurnOrder-ish).
    /// Name-matched case-insensitively because the interop type names are what the runtime reports.
    /// Logs call, args, return, and one stack frame — the log names the call that never comes.</summary>
    private static void InstallCombatHook()
    {
        try
        {
            var controller = SafeController(FindEncounter());
            if (controller is null) return; // installed once a live controller exists
            if (_combatHookInstalled) return;
            if (PollingOnly)
            {
                // p1: same tick, same reads, same logging - but zero Harmony patches.
                if (!_pollingOnlyLogged) { _pollingOnlyLogged = true; Diag.Log("combat: hook skipped group=none - polling only, no patches"); }
                return;
            }
            var type = controller?.GetType();
            Diag.Log($"combat: hook target type={(type is null ? "null" : type.FullName)}");
            var harmony = new Harmony("seaofstars.combathook");
            var pre = new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(CombatHookLog), BindingFlags.Static | BindingFlags.NonPublic));
            // Two postfixes: a void original has no return value, and a postfix that declares
            // object __result fails IL compilation for it ("Cannot get result from void method").
            // That single mismatch is why every setter and turn-driver failed to attach.
            var postValue = new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(CombatHookRet), BindingFlags.Static | BindingFlags.NonPublic));
            var postVoid = new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(CombatHookRetVoid), BindingFlags.Static | BindingFlags.NonPublic));
            // a0: same patches, a postfix that touches nothing - separates "the detour is unsafe"
            // from "what our postfix reads is unsafe".
            var postSilent = new HarmonyMethod(typeof(EncounterSync).GetMethod(nameof(CombatHookRetSilent), BindingFlags.Static | BindingFlags.NonPublic));
            var silent = HookGroup is "a0" or "a-2";
            var patched = new List<string>();
            if (type is not null)
            {
                foreach (var t in new[] { type, type.BaseType })
                {
                    if (t is null || t == typeof(object)) continue;
                    foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (m.IsAbstract || m.IsGenericMethodDefinition) continue;
                        var mn = m.Name;
                        var low = mn.ToLowerInvariant();
                        if (!(low.StartsWith("dodamagehit") || low.StartsWith("ondamagebarhit") || low.StartsWith("endturn") ||
                              low.StartsWith("endcurrentturn") || low.StartsWith("donextturn") || low.StartsWith("setcurrentturnmainactor") ||
                              low.StartsWith("candonextturn") || low.StartsWith("setturnstoaction") || low.StartsWith("hithp") ||
                              low.Contains("damage") || low.Contains("turn"))) continue;
                        // Bisect rungs: a = all readers, a0 = all readers with a silent postfix,
                        // a1 = current-turn getters only, a2 = queue/flow getters only.
                        if (HookGroup is "a" or "a0" or "a1" or "a2" or "a-2")
                        {
                            var reader = low.StartsWith("get_") || low.StartsWith("candonextturn") ||
                                         low.StartsWith("donextturnwhennextactorisreadycoroutine");
                            if (!reader) continue;
                            if (HookGroup == "a1" && mn is not ("get_CurrentTurnMainActor" or "get_currentTurnMainActor")) continue;
                            if (HookGroup == "a2" && mn is not ("get_combatTurnsQueue" or "get_CombatTurnsQueue" or "get_turnDoneFlow")) continue;
                            // a-2: exactly one hot getter, empty body.
                            if (HookGroup == "a-2" && mn != "get_CurrentTurnMainActor") continue;
                        }
                        var post = silent ? postSilent : (m.ReturnType == typeof(void) ? postVoid : postValue);
                        try { harmony.Patch(m, prefix: silent ? null : pre, postfix: post); patched.Add(t.Name + "." + mn + (m.ReturnType == typeof(void) ? ":void" : "")); }
                        catch (Exception ex) { Diag.Log($"combat: hook patch {t.Name}.{mn} failed: {Diag.FullError(ex)}"); }
                    }
                }
            }
            if (patched.Count > 0)
            {
                _combatHookInstalled = true;
                Diag.Log($"combat: hook installed methods={patched.Count} [{string.Join(",", patched)}]");
            }
            else
            {
                Diag.Log("combat: hook ATTACH-FAILED methods=0 — close logs from this run must not be cited as combat-hook evidence");
            }
        }
        catch (Exception ex) { Diag.Log("combat: hook install failed: " + Diag.Describe(ex)); }
    }

    private static string ArgBrief(object? a)
    {
        if (a is null) return "null";
        try
        {
            var t = a.GetType();
            var s = t.Name;
            if (t == typeof(bool) || t == typeof(int) || t == typeof(float) || t == typeof(double) || t == typeof(string)) return s + "=" + a;
            try
            {
                var p = t.GetProperty("name");
                var v = p?.GetValue(a);
                if (v is string str && !string.IsNullOrEmpty(str)) return s + ":name=" + str;
            }
            catch { }
            return "instanceof:" + s;
        }
        catch { return "?"; }
    }

    private static void CombatHookLog(MethodBase __originalMethod, object[] __args)
    {
        var key = "pre:" + (__originalMethod?.DeclaringType?.Name ?? "?") + "." + (__originalMethod?.Name ?? "?");
        lock (CombatHookSeen)
        {
            if (!CombatHookSeen.Add(key + string.Join(",", (__args ?? Array.Empty<object>()).Select(x => x is null ? "null" : x.GetType().Name)))) return;
        }
        string args = "";
        try { args = __args is null ? "" : string.Join(",", __args.Select(ArgBrief)); } catch { }
        string frame = "";
        try { frame = new System.Diagnostics.StackTrace(1, false).GetFrame(0)?.ToString() ?? ""; } catch { }
        Diag.Log($"combat: call {key}({args}) window={(_timedAttackOpen || _timedBlockOpen)} t={Session.Now():F2} frame={frame}");
    }

    private static void CombatHookRet(MethodBase __originalMethod, object? __result)
    {
        var key = "ret:" + (__originalMethod?.DeclaringType?.Name ?? "?") + "." + (__originalMethod?.Name ?? "?");
        if (!AllowRetLog(key)) return;
        Diag.Log($"combat: ret {key}={(__result is null ? "null" : ArgBrief(__result))} window={(_timedAttackOpen || _timedBlockOpen)} t={Session.Now():F2}");
    }

    /// <summary>Postfix for void originals. It must not declare __result: Harmony's IL emitter
    /// cannot load a return value from a void method, which is exactly the compile error that
    /// blocked every setter and turn-driver.</summary>
    private static void CombatHookRetVoid(MethodBase __originalMethod)
    {
        var key = "ret:" + (__originalMethod?.DeclaringType?.Name ?? "?") + "." + (__originalMethod?.Name ?? "?");
        if (!AllowRetLog(key)) return;
        Diag.Log($"combat: ret {key}=<void> window={(_timedAttackOpen || _timedBlockOpen)} t={Session.Now():F2}");
    }

    /// <summary>Cap return logging per method so a per-frame void hook cannot flood the log;
    /// 200 lines per key is far more than enough to see who calls the turn handoff.</summary>
    private static bool AllowRetLog(string key)
    {
        lock (CombatRetCounts)
        {
            CombatRetCounts.TryGetValue(key, out var seen);
            if (seen >= 200) return false;
            CombatRetCounts[key] = seen + 1;
            return true;
        }
    }

    /// <summary>Postfix that reads nothing at all (bisect rung a0).</summary>
    private static void CombatHookRetSilent() { }

    private static void TimedHookPostfix(MethodBase __originalMethod, object[] __args)
    {
        if (!TimedHook) return;
        var name = __originalMethod?.Name ?? "?";
        lock (HookCounts)
        {
            HookCounts.TryGetValue(name, out var seen);
            if (seen >= 20) return;
            HookCounts[name] = seen + 1;
        }
        var args = "";
        try { args = __args is null ? "" : string.Join(",", __args.Select(a => a?.ToString() ?? "null")); } catch { }
        var frame = "";
        try { frame = new System.Diagnostics.StackTrace(1, false).GetFrame(0)?.ToString() ?? ""; } catch { }
        Diag.Log($"timing: hook call {name}({args}) window={(_timedAttackOpen || _timedBlockOpen)} t={Session.Now():F2} frame={frame}");
        if (name == "OnAttackResultReady" && __args is { Length: > 0 })
        {
            try { Diag.Log($"timing: result acting player id={Prop(__args[0], "id")}"); } catch { }
        }
    }

    private static void TimingTick(double now)
    {
        if (NoHooks) return;
        if (!TimedDebug && !TimedHook) return;
        LogDriverFlags();
        InstallCombatHook();
        var encounter = FindEncounter();
        var actors = encounter?.PlayerActors;
        if (actors is null) return;

        PlayerCombatActor? attack = null;
        PlayerCombatActor? block = null;
        for (var i = 0; i < actors.Count; i++)
        {
            var actor = actors[i];
            if (actor is null) continue;
            try
            {
                if (attack is null && actor.timedAttackHandler is not null && actor.timedAttackHandler.IsInputPhaseStarted())
                    attack = actor;
            }
            catch { }
            try
            {
                if (block is null && actor.timedBlockHandler is not null && actor.timedBlockHandler.IsInputPhaseStarted())
                    block = actor;
            }
            catch { }
        }

        if (attack is not null && !_timedAttackOpen)
        {
            _timedAttackOpen = true;
            _timedOpens++;
            _timedWindowOpenedAt = now;
            HookReads.Clear();
            _timedHandler = attack.timedAttackHandler;
            InstallTimedHook(_timedHandler);
            InstallCombatHook();
            FreezeDeadline(attack.timedAttackHandler);
            Diag.Log($"timing: window open kind=attack actor='{TimedCharId(attack)}' want=UI_Confirm|Interact op={_timedKind} deadline={_timedDeadline:F3} t={now:F2}");
            DumpTimedProps(attack.timedAttackHandler);
            Diag.Log($"timing: open state host={_isHost} pending={AsInt(Prop(attack.timedAttackHandler, "timedAttackResultsPending"))} " +
                     $"qte={QteResults(Prop(attack.timedAttackHandler, "inputResults"))} " +
                     $"phaseStarts={AsInt(Prop(attack.timedAttackHandler, "inputPhaseStartCount"))} " +
                     $"role={(_isHost ? "host" : "guest")} {MenuProbe()} {HandlerProbe(attack.timedAttackHandler)} t={now:F2}");
        }
        else if (attack is null && _timedAttackOpen)
        {
            _timedAttackOpen = false;
            if (_combatHookInstalled || PollingOnly)
            {
                Diag.Log($"timing: window close kind=attack hooksArmed={_combatHookInstalled} pollingOnly={PollingOnly} op={_timedKind} deadline={_timedDeadline:F3} openFor={(now - _timedWindowOpenedAt):F2} " +
                         $"pressed={AsBool(Prop(_timedHandler, "inputPressed"))} " +
                         $"inputResults={DescribeResult(Prop(_timedHandler, "inputResults"))} " +
                         $"qte={QteResults(Prop(_timedHandler, "inputResults"))} " +
                         $"pending={AsInt(Prop(_timedHandler, "timedAttackResultsPending"))} t={now:F2}");
                _turnWatchUntil = now + 12.0;
                _turnWatchActor = "";
                _turnWatchSeen = "";
            }
            else
            {
                // methods=0: this close is not combat-hook evidence, so no qte= payload is written.
                Diag.Log($"timing: window close kind=attack UNARMED combat-hooks-attached=False — no close payload recorded t={now:F2}");
            }
            _timedPressNow = false;
            _timedHandler = null;
            _timedKind = "none";
            _timedDeadline = double.NaN;
        }

        if (block is not null && !_timedBlockOpen)
        {
            _timedBlockOpen = true;
            _timedOpens++;
            _timedWindowOpenedAt = now;
            HookReads.Clear();
            _timedHandler = block.timedBlockHandler;
            InstallTimedHook(_timedHandler);
            InstallCombatHook();
            FreezeDeadline(block.timedBlockHandler);
            Diag.Log($"timing: window open kind=block actor='{TimedCharId(block)}' want=UI_Confirm|Interact op={_timedKind} deadline={_timedDeadline:F3} t={now:F2}");
            DumpTimedProps(block.timedBlockHandler);
        }
        else if (block is null && _timedBlockOpen)
        {
            _timedBlockOpen = false;
            if (_combatHookInstalled || PollingOnly)
            {
                Diag.Log($"timing: window close kind=block hooksArmed={_combatHookInstalled} pollingOnly={PollingOnly} op={_timedKind} deadline={_timedDeadline:F3} openFor={(now - _timedWindowOpenedAt):F2} " +
                         $"pressed={AsBool(Prop(_timedHandler, "inputPressed"))} " +
                         $"inputResults={DescribeResult(Prop(_timedHandler, "inputResults"))} " +
                         $"qte={QteResults(Prop(_timedHandler, "inputResults"))} " +
                         $"pending={AsInt(Prop(_timedHandler, "timedAttackResultsPending"))} t={now:F2}");
                _turnWatchUntil = now + 12.0;
                _turnWatchActor = "";
                _turnWatchSeen = "";
            }
            else
            {
                Diag.Log($"timing: window close kind=block UNARMED combat-hooks-attached=False — no close payload recorded t={now:F2}");
            }
            _timedPressNow = false;
            _timedHandler = null;
            _timedKind = "none";
            _timedDeadline = double.NaN;
        }

        if ((attack is not null || block is not null) && now >= _nextFastPoll)
        {
            _nextFastPoll = now + 0.05;
            object? handler = attack is not null ? attack.timedAttackHandler : block.timedBlockHandler;
            var before = AsDouble(Prop(handler, "beforeHitWindowEndTime"));
            var after = AsDouble(Prop(handler, "afterHitWindowEndTime"));
            var pressed = AsBool(Prop(handler, "inputPressed"));
            var pending = AsInt(Prop(handler, "timedAttackResultsPending"));
            var time = Time.time;
            // Either window can be the active one; recompute each poll because an after-hit
            // deadline may appear after the before window passes.
            var beforeReal = before > -1e30;
            var afterReal = after > -1e30;
            if (beforeReal || afterReal)
            {
                _timedKind = beforeReal && (!afterReal || before >= after) ? "before" : "after";
                _timedDeadline = beforeReal && afterReal ? Math.Max(before, after) : beforeReal ? before : after;
            }
            var delta = !double.IsNaN(_timedDeadline) ? _timedDeadline - time : double.NegativeInfinity;
            // Press when the operative deadline is in the future, with the OnInputPressed postfix
            // catching the registration. The pulse duty below keeps an edge on the line; a constant
            // hold has no GetButtonUp.
            _timedPressNow = pending == 0 && !double.IsNaN(_timedDeadline) && _timedDeadline > time && delta <= 0.15 && ((now % 0.12) < 0.08);
            if (pending != 0) LogPendingSuppress();
            if (_timedPressNow && now >= _nextPressLog)
            {
                _nextPressLog = now + 0.1;
                Diag.Log($"timing: press-window kind={_timedKind} deadline={_timedDeadline:F3} time={time:F3} delta={delta:F3} t={now:F2}");
            }
            Diag.Log($"timing: poll before={before:F3} after={after:F3} time={time:F3} " +
                     $"kind={_timedKind} deadline={_timedDeadline:F3} delta={delta:F3} pressNow={_timedPressNow} " +
                     $"pressed={pressed} pending={pending} t={now:F2}");
        }

        if (now >= _nextStateLog)
        {
            _nextStateLog = now + 0.5;
            LogBattleState(now, attack, block);
        }
    }

    /// <summary>Polling-only turn observer (SOSO_TURN_OBS=1): reads the encounter by reflection
    /// at 20 Hz and logs one line per transition. It installs NO Harmony patch — patching this
    /// type at all is fatal in this build (rung a0, empty postfix, still crashed).</summary>
    private static void TurnObsTick(double now)
    {
        if (!TurnObs) return;
        if (now < _nextTurnObs) return;
        _nextTurnObs = now + 0.05;
        var controller = SafeController(FindEncounter());
        if (controller is null) return;
        var actor = controller.CurrentTurnMainActor;
        var actorName = actor is null ? "null" : ActorName(actor);
        var actorPtr = "0";
        try { actorPtr = actor is null ? "0" : Prop(actor, "Pointer")?.ToString() ?? "0"; } catch { }
        var queue = "?";
        try { queue = AsInt(Prop(controller, "combatTurnsQueue") is null ? null : Prop(Prop(controller, "combatTurnsQueue"), "Count")).ToString(); } catch { }
        var door = "?";
        try { door = Prop(controller, "turnDoneFlow")?.ToString() ?? "null"; } catch { }
        var blocked = "?";
        try { blocked = Prop(controller, "nextTurnBlocked")?.ToString() ?? "null"; } catch { }
        var pending = 0;
        try { if (_timedHandler is not null) pending = AsInt(Prop(_timedHandler, "timedAttackResultsPending")); } catch { }
        var stack = SafeStackCount(controller);
        var key = $"{actorName}|{actorPtr}|{queue}|{door}|{blocked}|{stack}";
        if (key == _turnObsKey) return;
        var was = string.IsNullOrEmpty(_turnObsKey) ? "(start)" : _turnObsActor;
        _turnObsKey = key;
        _turnObsActor = actorName;
        Diag.Log($"turnobs: actor {was} -> '{actorName}' ptr={actorPtr} door={door} queue={queue} blocked={blocked} stack={stack} pending={pending} t={now:F2}");
    }

    private static double _nextTurnObs;
    private static string _turnObsKey = "";
    private static string _turnObsActor = "(start)";

    private static string ActorName(CombatActor? actor)
    {
        try { return actor is null ? "" : (actor.name ?? ""); } catch { return ""; }
    }

    private static object? Prop(object? o, string name)
    {
        try { return o?.GetType().GetProperty(name)?.GetValue(o); } catch { return null; }
    }

    private static bool AsBool(object? v) { try { return v is bool b && b; } catch { return false; } }

    private static string DescribeResult(object? r)
    {
        if (r is null) return "null";
        try
        {
            var text = r.ToString() ?? "";
            var props = new List<string>();
            foreach (var p in r.GetType().GetProperties())
            {
                try { if (p.GetIndexParameters().Length == 0) props.Add(p.Name + "=" + p.GetValue(r)); } catch { }
            }
            return text + " {" + string.Join(",", props) + "}";
        }
        catch { return "?"; }
    }
    private static int AsInt(object? v) { try { return v is null ? 0 : Convert.ToInt32(v); } catch { return 0; } }
    private static double AsDouble(object? v) { try { return v is null ? 0 : Convert.ToDouble(v); } catch { return 0; } }

    private static bool _controllerDumped;

    private static void DumpControllerOnce(object? controller, CombatActor? turn)
    {
        if (_controllerDumped) return;
        _controllerDumped = true;
        try
        {
            Diag.Log($"state: controller type='{controller?.GetType().FullName}' turn type='{turn?.GetType().FullName}' turn name='{ActorName(turn)}'");
            if (controller is not null)
            {
                foreach (var name in new[] { "FightStarted", "EncounterDone", "CurrentTurnMainActor", "CurrentTurnMainCharacter" })
                {
                    try
                    {
                        var p = controller.GetType().GetProperty(name);
                        if (p is null) { Diag.Log($"state: controller.{name} MISSING"); continue; }
                        Diag.Log($"state: controller.{name}={p.GetValue(controller)}");
                    }
                    catch (Exception ex) { Diag.Log($"state: controller.{name} threw {ex.GetType().Name}: {ex.Message}"); }
                }
            }
            if (turn is not null)
            {
                var names = new List<string>();
                foreach (var p in turn.GetType().GetProperties()) names.Add(p.Name);
                Diag.Log("state: turn props=[" + string.Join(",", names) + "]");
                foreach (var name in new[] { "Pointer", "name", "characterDefinitionId" })
                {
                    try
                    {
                        var p = turn.GetType().GetProperty(name);
                        if (p is null) { Diag.Log($"state: turn.{name} MISSING"); continue; }
                        Diag.Log($"state: turn.{name}={p.GetValue(turn)}");
                    }
                    catch (Exception ex) { Diag.Log($"state: turn.{name} threw {ex.GetType().Name}: {ex.Message}"); }
                }
            }
        }
        catch (Exception ex) { Diag.Log("state: controller dump failed: " + Diag.Describe(ex)); }
    }

    private static void LogBattleState(double now, PlayerCombatActor? attack, PlayerCombatActor? block)
    {
        try
        {
            var controller = SafeController(FindEncounter());
            var turn = controller?.CurrentTurnMainActor;
            if (turn is not null) DumpControllerOnce(controller, turn);
            var turnId = ActorName(turn);
            var window = attack is not null ? "attack" : block is not null ? "block" : "none";
            var windowActor = attack is not null ? TimedCharId(attack) : block is not null ? TimedCharId(block) : "";
            var openFor = (attack is not null || block is not null) && _timedWindowOpenedAt > 0 ? now - _timedWindowOpenedAt : 0;

            object? handler = null;
            if (attack is not null) handler = attack.timedAttackHandler;
            else if (block is not null) handler = block.timedBlockHandler;
            var pressed = AsBool(Prop(handler, "inputPressed"));
            var pending = AsInt(Prop(handler, "timedAttackResultsPending"));
            var count = AsInt(Prop(handler, "inputPhaseStartCount"));
            var before = AsDouble(Prop(handler, "beforeHitWindowEndTime"));
            var after = AsDouble(Prop(handler, "afterHitWindowEndTime"));

            var stack = SafeStackCount(controller);
            var main = "null";
            try { main = controller?.CurrentTurnMainActor is null ? "null" : ActorName(controller.CurrentTurnMainActor); } catch { }
            Diag.Log($"battle: state turn='{turnId}' ct='{Prop(controller, "CurrentTurn")}' main='{main}' window={window} actor='{windowActor}' openFor={openFor:F2} op={_timedKind} " +
                     $"count={count} pressed={pressed} pending={pending} before={before:F2} after={after:F2} stack={stack} t={now:F2}");
            // Post-attack handoff watch: from window close, the first change of the acting turn
            // (or an explicit no-handoff after the window) names the turn advance. Only valid
            // with combat hooks armed; an unarmed run must not write turn: lines.
            if (now <= _turnWatchUntil && (_combatHookInstalled || PollingOnly))
            {
                if (string.IsNullOrEmpty(_turnWatchActor)) { _turnWatchActor = turnId; _turnWatchSeen = ""; }
                var summary = turnId + "/" + (Prop(controller, "CurrentTurn")?.ToString() ?? "") + "/" + stack;
                if (!string.IsNullOrEmpty(_turnWatchSeen) && summary != _turnWatchSeen)
                    Diag.Log($"turn: handoff t={now:F2} was='{_turnWatchSeen}' now='{summary}'");
                else if (string.IsNullOrEmpty(_turnWatchSeen))
                {
                    _turnWatchSeen = summary;
                    Diag.Log($"turn: watching owner='{summary}' t={now:F2}");
                }
            }
            else if (!string.IsNullOrEmpty(_turnWatchActor) && !_turnWatchSeen.StartsWith("done") && (_combatHookInstalled || PollingOnly))
            {
                var summary = turnId + "/" + (Prop(controller, "CurrentTurn")?.ToString() ?? "") + "/" + stack;
                if (summary == _turnWatchSeen)
                    Diag.Log($"turn: no-handoff owner='{summary}' t={now:F2}");
                _turnWatchSeen = "done:" + summary;
                _turnWatchActor = "";
            }
        }
        catch (Exception ex)
        {
            Diag.Log("battle: state read failed: " + Diag.Describe(ex));
        }
    }

    /// <summary>One-line state for a press log: what the game was waiting for when the press was
    /// sent, so a missed window reads as 'window=closed' instead of a silent tap.</summary>
    internal static string StateBrief()
    {
        if (!TimedDebug) return "";
        var window = _timedAttackOpen ? "attack" : _timedBlockOpen ? "block" : "none";
        var openFor = (_timedAttackOpen || _timedBlockOpen) && _timedWindowOpenedAt > 0
            ? Session.Now() - _timedWindowOpenedAt : 0;
        string turnId = "";
        try
        {
            var controller = SafeController(FindEncounter());
            turnId = ActorName(controller?.CurrentTurnMainActor);
        }
        catch { }
        return $"turn='{turnId}' window={window} openFor={openFor:F2}";
    }

    private static void Attach(Session session)
    {
        if (ReferenceEquals(_session, session))
        {
            _isHost = session.Transport.IsOwner;
            return;
        }

        if (_session is not null && _subscribed)
        {
            try { _session.Transport.Received -= OnEnvelope; } catch { }
        }

        _session = session;
        _isHost = session.Transport.IsOwner;
        ResetState();
        session.Transport.Received += OnEnvelope;
        _subscribed = true;
        if (_isHost && !_peerSubscribed)
        {
            _peerSubscribed = true;
            session.PeerConnected += OnPeerConnectedRebroadcast;
        }
        Diag.Log($"encounter: attached host={_isHost} kind={session.Transport.Kind}");
    }

    private static void ResetState()
    {
        _activeEncounter = null;
        _observedActive = false;
        _startDeferUntil = 0;
        _localEpoch = 0;
        _epochCounter = 0;
        _appliedEpoch = 0;
        _authorityEnding = false;
        _appliedName = "";
        _appliedPosition = Vector3.zero;
        _hostStartEpoch = 0;
        _hostStartName = "";
        _hostStartPos = Vector3.zero;
        _hostStartInit = "";
        _mapReadyAt = 0;
        _ownTriggerDeadline = 0;
        _triggersSeen = false;
        _triggersSeenAt = 0;
        _localStartPath = "";
        _prematureResets = 0;
        _restoreRemoteAt = 0;
        _remoteWithhold = default;
        _withholdNextPreInit = false;
        _walkStarted = false;
        _walkFailed = false;
        _swapGateLogged = false;
        _armedActorSeen = "";
        _preEncounterHp = null;
        _preEncounterHit = null;
        _walkStartedAt = 0;
        _walkTargetName = "";
        _walkBestDistance = 0;
        _walkProgressAt = 0;
        try { InputSync.StopWalk("state reset"); } catch { }
        _seq = 0;
        _nextSnapshot = 0;
        _nextTiming = 0;
        LastHpSeq.Clear();
        LastHpValue.Clear();
        PendingHits.Clear();
        TimingByCharacter.Clear();
        TurnGateLogged.Clear();
        AppliedStarts.Clear();
        AppliedEnds.Clear();
    }

    // ---- detection --------------------------------------------------------------------------

    // ---- local-start (guest owns its encounter) ------------------------------------------------

    private static string _localStartInit = "";
    private static bool _localStartStarted;
    private static double _localStartStartedAt;
    private static bool _localStartIntroTried;
    private static bool _localStartBeginFightTried;
    private static bool _localStartQueuePrimed;
    // Settle-gated activation: the clear+ActivatePlayerTurn arms the handler only if it lands a
    // beat after FightStarted; in the same frame as the flip it no-ops (real5 vs localstart4).
    private static double _fightStartedAt;
    private static int _activationAttempts;
    private static bool _activationArmedLogged;
    // While activating we own CurrentTurnMainActor: the turn-sync reapply would set the actor
    // straight back (21 ms in real6) and ActivatePlayerTurn no-ops when the actor is already
    // current. Guard the reapply and the turn-message apply from the clear until the attempt
    // finishes, plus a 500 ms grace after release.
    private static bool _activatingTurn;
    private static double _activationReleaseAt;
    // The natural turn arms the handler by itself (real12: 27 s before any forced attempt). The
    // clear/activate attempts are only a fallback after a natural-arm window, and a run armed by
    // them is labelled forced/degraded.
    // Fallback only: the encounter's first player turn can be the other player's actor (ZALE on
    // this machine), whose window runs for several seconds; forcing at +10 s collided with the
    // tail of that turn and pre-empted VALERE's natural arm (natural7). Give the natural local
    // turn ample time before any forced attempt.
    private static readonly double[] ActivationOffsets = { 18.0, 20.0, 22.0 };
    private const int MaxActivationAttempts = 3;
    private const double ActivationReleaseGraceSeconds = 0.5;
    private const double NaturalArmWindowSeconds = 10.0;
    // Own-trigger preference: after the guest is in the map with both co-op players, give its own
    // contact trigger this long to fire naturally before falling back to the mod-started path.
    private const double OwnTriggerWindowSeconds = 6.0;
    private static string _localStartPath = "";
    private static string _armedBy = "";
    private static double _mapReadyAt;
    private static double _ownTriggerDeadline;
    private static bool _triggersReopened;
    private static int _prematureResets;
    private static double _nextOwnWaitLog;
    private static bool _triggersSeen;
    private static double _triggersSeenAt;
    // Walk-in route: after the own-trigger window expires, withhold the peer slot and walk the
    // guest's own body into the trigger, so the engine's own OnTriggerEnter starts the encounter
    // exactly as it did in real12. No TriggerEncounter call, no ApplyStart, no silent fallback.
    private static bool _walkStarted;
    private static bool _walkFailed;
    private static double _walkStartedAt;
    private static Vector3 _walkTarget;
    private static string _walkTargetName = "";
    private static float _walkBestDistance;
    private static float _walkStartDistance;
    private static double _walkProgressAt;
    private static double _nextWalkLog;
    private const double WalkTimeoutSeconds = 25.0;
    private const double WalkProgressSeconds = 4.0;
    private const float WalkReachDistance = 0.5f;
    // Start the walk shortly after trigger discovery: the game's own contact fires ~5-6 s after
    // the triggers appear (walk2: 62 ms after a last-moment withhold), so waiting out the 6 s
    // window means the engine starts the encounter before the body ever moves.
    private const double WalkStartAfterDiscoverySeconds = 1.0;
    private static RemoteSlots.RemoteWithhold _remoteWithhold;
    private static double _restoreRemoteAt;
    private static bool _withholdNextPreInit;
    private const double TriggerDiscoverySeconds = 20.0;
    private static string _localStartLogSig = "";
    private static double _nextLocalStartLog;
    private static double _nextLocalStartCheck;
    private static int _localStartDupReports;

    /// <summary>Guest local-start. The game's own contact trigger runs DoPreInitialization the
    /// moment the guest lands, ~0.5 s before the remote co-op slot joins, and the encounter then
    /// freezes at players=1 and never starts its fight. So: hold every EncounterTrigger closed
    /// until SinglePlayerPlusManager.allActivePlayers has 2 players, then run the game's real
    /// trigger path (TriggerEncounter) with both present. If the trigger still wins the race, the
    /// "already running" line and the duplicate check report it instead of silently adopting.</summary>
    private static void LocalStartTick(double now)
    {
        if (!LocalStart || _isHost) return;
        try
        {
            // Pre-init withhold (attempt 1): put the peer's co-op slot back once the intro has
            // started, so pre-init saw players=1 and the peer is attached for the turn.
            if (_restoreRemoteAt > 0 && now >= _restoreRemoteAt)
            {
                _restoreRemoteAt = 0;
                var held = _remoteWithhold;
                _remoteWithhold = default;
                RemoteSlots.RestoreRemoteSlot(held);
                Diag.Log($"encounter: local-start preinit players=1 → peer attached at intro " +
                         $"(playersNow={EncounterPlayersCount()} activeCoopPlayers={CoopActiveCount()}) t={now:F2}");
            }
            var active = CoopActiveCount();
            var triggers = UnityEngine.Object.FindObjectsOfType<EncounterTrigger>(true);
            var gameplay = IsGameplayScene();
            // Do not hold or close the guest's own contact trigger: the only natural arm we have
            // (real12) came from the trigger firing at map entry with activeCoopPlayers=1. The
            // window below is only for the mod-start fallback, not a gate on the trigger.
            var triggerCount = triggers is null ? 0 : triggers.Length;
            // Discovery race: do not conclude "no own trigger" until the scene actually has trigger
            // objects. Open the map window only in a real gameplay scene, then poll the scan every
            // second for up to 20 s; the 6 s own-trigger window starts when the first trigger is
            // found, not when the level scene appears.
            if (!_localStartStarted && gameplay && _mapReadyAt <= 0)
            {
                _mapReadyAt = now;
                _ownTriggerDeadline = now + TriggerDiscoverySeconds;
                // Delay-join: the peer slot must not join (and the local body must not swap to the
                // peer's character) before the encounter's contact, so DoPreInitialization
                // snapshots players=1 currentPlayer='ZALE' exactly as real12 did. Released at the
                // contact, during the intro.
                RemoteSlots.HoldJoin("local-start: pre-init players=1 (delay join/swap)");
                Diag.Log($"encounter: local-start path=own-trigger window opened scene='{ActiveSceneName()}' " +
                         $"triggers={triggerCount} discoveryWindow={TriggerDiscoverySeconds:F1}s joinHeld=True t={now:F2}");
            }
            if (!_localStartStarted && _mapReadyAt > 0 && !_triggersSeen && triggerCount > 0)
            {
                _triggersSeen = true;
                _triggersSeenAt = now;
                _ownTriggerDeadline = now + OwnTriggerWindowSeconds;
                Diag.Log($"encounter: local-start triggers found={triggerCount} scene='{ActiveSceneName()}'; " +
                         $"own-trigger window {OwnTriggerWindowSeconds:F1}s from discovery, walk starts in {WalkStartAfterDiscoverySeconds:F1}s t={now:F2}");
            }

            if (!_localStartStarted && _mapReadyAt > 0 && !_triggersSeen && triggerCount == 0 &&
                now >= _mapReadyAt + TriggerDiscoverySeconds && now >= _nextLocalStartLog)
            {
                _nextLocalStartLog = now + 1.0;
                Diag.Log($"encounter: local-start no triggers in scene after {TriggerDiscoverySeconds:F0}s " +
                         $"scene='{ActiveSceneName()}' t={now:F2}");
            }
            if (!_localStartStarted && !gameplay && (_mapReadyAt > 0 || _triggersSeen))
            {
                _mapReadyAt = 0;
                _ownTriggerDeadline = 0;
                _triggersSeen = false;
            }
            var sig = $"activeCoopPlayers={active} triggers={triggerCount} triggersSeen={_triggersSeen} " +
                      $"started={_localStartStarted} epoch={_appliedEpoch} path={_localStartPath}";
            if (sig != _localStartLogSig && now >= _nextLocalStartLog)
            {
                _localStartLogSig = sig;
                _nextLocalStartLog = now + 1.0;
                Diag.Log($"encounter: local-start watch {sig} t={now:F2}");
            }

            if (_localStartStarted)
            {
                var live = _activeEncounter ?? FindSceneEncounter(_appliedName, _appliedPosition);
                var liveCtrl = SafeController(live);
                var liveFight = SafeBool(() => liveCtrl is not null && liveCtrl.FightStarted);
                // The game's intro normally calls OnIntroDone, which calls BeginFight. An adopted
                // clone's intro does not always run, so advance it explicitly — logged, so the run
                // says which call flipped FightStarted.
                // The own-trigger path plays the game's real intro; real12's FightStarted took ~12 s,
                // so do not force OnIntroDone/BeginFight early on it. The mod-start path has no
                // working intro and keeps the short fallbacks.
                var ownPath = _localStartPath.StartsWith("own-trigger", StringComparison.Ordinal);
                var introWait = ownPath ? 15.0 : 3.0;
                var beginWait = ownPath ? 18.0 : 6.0;
                if (!liveFight && !_localStartIntroTried && live is not null &&
                    _localStartStartedAt > 0 && now >= _localStartStartedAt + introWait)
                {
                    _localStartIntroTried = true;
                    Diag.Log($"encounter: local-start fight not started at +{now - _localStartStartedAt:F1}s (path={_localStartPath}); calling Encounter.OnIntroDone()");
                    try
                    {
                        live.OnIntroDone();
                        Diag.Log($"encounter: local-start OnIntroDone returned fightStarted={SafeBool(() => SafeController(live)?.FightStarted == true)} players={EncounterPlayersCount()}");
                    }
                    catch (Exception ex) { Diag.Log("encounter: local-start OnIntroDone failed: " + Diag.Describe(ex)); }
                }
                if (!liveFight && _localStartIntroTried && !_localStartBeginFightTried && liveCtrl is not null &&
                    _localStartStartedAt > 0 && now >= _localStartStartedAt + beginWait)
                {
                    _localStartBeginFightTried = true;
                    Diag.Log($"encounter: local-start still not started (path={_localStartPath}); calling EncounterController.BeginFight()");
                    try
                    {
                        liveCtrl.BeginFight();
                        Diag.Log($"encounter: local-start BeginFight returned fightStarted={SafeBool(() => SafeController(live)?.FightStarted == true)} players={EncounterPlayersCount()}");
                    }
                    catch (Exception ex) { Diag.Log("encounter: local-start BeginFight failed: " + Diag.Describe(ex)); }
                }
                // Settle-gated activation. BeginFight flips FightStarted, and the game's own turn
                // flow needs a beat: the clear+ActivatePlayerTurn arms the handler when it lands
                // ~4 s after the flip (armed run) but no-ops when it lands in the same frame
                // (real5). Fire no earlier than 1 s after the flip, never in that frame, and retry
                // up to 3 attempts 1 s apart until inputEnabled/phaseStarts is true.
                if (liveFight && liveCtrl is not null && _localStartStartedAt > 0)
                {
                    // The handler that matters is the one for the actor whose turn it is. The old
                    // fixed read (LocalActorFor(_lastTurnActor)) misses a natural arm for the other
                    // party actor (walk4 armed ZALE while the guest drives VALERE).
                    CombatActor? turnActor = null;
                    try { turnActor = liveCtrl.CurrentTurnMainActor; } catch { }
                    var localActor = LocalActorFor(_lastTurnActor);
                    var held = turnActor ?? localActor;
                    object? hh = null;
                    try { if (held is PlayerCombatActor pc2) hh = pc2.timedAttackHandler; } catch { }
                    var armedChar = SafeCharacterId(held as PlayerCombatActor);
                    var localChar = "";
                    try { localChar = _session?.LocalCharacterId ?? ""; } catch { }
                    var armed = AsBool(Prop(hh, "inputEnabled")) || AsInt(Prop(hh, "inputPhaseStartCount")) > 0;
                    if (_fightStartedAt <= 0)
                    {
                        _fightStartedAt = now;
                        Diag.Log($"encounter: fight started observed; path={_localStartPath} " +
                                 $"activation fallback offsets [{string.Join(",", ActivationOffsets)}]s " +
                                 $"(enabled={Prop(hh, "inputEnabled")} starts={AsInt(Prop(hh, "inputPhaseStartCount"))} " +
                                 $"turn='{ActorName(turnActor)}' owner='{armedChar}' local='{localChar}' " +
                                 $"activeCoopPlayers={active} joined={RemoteSlots.Bound})");
                    }
                    if (armed && armedChar != _armedActorSeen)
                    {
                        _armedActorSeen = armedChar;
                        var localArm = !string.IsNullOrEmpty(armedChar) && armedChar == localChar;
                        var by = _activationAttempts == 0 ? "natural" : "forced";
                        Diag.Log($"encounter: arm detected actor='{armedChar}' local='{localChar}' by={by} " +
                                 $"path={_localStartPath} enabled={Prop(hh, "inputEnabled")} " +
                                 $"starts={AsInt(Prop(hh, "inputPhaseStartCount"))} turn='{ActorName(turnActor)}'" +
                                 (localArm ? "" : " (other player's turn; its window auto-resolves)"));
                        if (localArm)
                        {
                            _activationArmedLogged = true;
                            _armedBy = by;
                            Diag.Log($"encounter: activation armed at +{now - _fightStartedAt:F2}s after FightStarted " +
                                     $"armed-by={_armedBy} path={_localStartPath} " +
                                     $"enabled={Prop(hh, "inputEnabled")} starts={AsInt(Prop(hh, "inputPhaseStartCount"))} " +
                                     $"owner='{armedChar}' local='{localChar}' turn='{ActorName(turnActor)}'");
                        }
                    }
                    // If a run does not arm naturally, this says what the own-trigger start did in
                    // the 10 s after FightStarted: turn/queue/flow/canNext/handler each second.
                    if (_localStartPath.StartsWith("own-trigger", StringComparison.Ordinal) && _fightStartedAt > 0 && !armed &&
                        now <= _fightStartedAt + NaturalArmWindowSeconds && now >= _nextOwnWaitLog)
                    {
                        _nextOwnWaitLog = now + 1.0;
                        var flow = "?";
                        var can = "?";
                        try { flow = Prop(liveCtrl, "turnDoneFlow")?.ToString() ?? "null"; } catch { }
                        try { can = liveCtrl.CanDoNextTurn().ToString(); } catch { }
                        Diag.Log($"encounter: own-trigger wait +{now - _fightStartedAt:F1}s turn='{ActorName(liveCtrl.CurrentTurnMainActor)}' " +
                                 $"queue={QueueCount(liveCtrl)} flow={flow} canNext={can} enabled={Prop(hh, "inputEnabled")} " +
                                 $"starts={AsInt(Prop(hh, "inputPhaseStartCount"))} running={CountRunningEncounters()} " +
                                 $"activeCoopPlayers={active} t={now:F2}");
                    }
                    var dueAt = _fightStartedAt + ActivationOffsets[Math.Min(_activationAttempts, ActivationOffsets.Length - 1)];
                    // Never disturb a fight that has already armed naturally: the handler can read
                    // unarmed between windows (natural10), and a forced clear then breaks the
                    // local actor's own turn. The fallback exists only for runs that never arm.
                    if (!armed && !_activationArmedLogged && _activationAttempts < MaxActivationAttempts && now >= dueAt)
                    {
                        _activationAttempts++;
                        var since = now - _fightStartedAt;
                        // Own the turn field from this attempt until the last attempt + grace: the
                        // reapply (and a turn message) would otherwise re-set the actor 21 ms after
                        // the clear and ActivatePlayerTurn would no-op.
                        _activatingTurn = true;
                        // Suppress the reapply around this attempt only; release briefly before the
                        // next offset so the game's own flow runs with the actor set again.
                        _activationReleaseAt = _activationAttempts < ActivationOffsets.Length
                            ? _fightStartedAt + ActivationOffsets[_activationAttempts] - 0.2
                            : now + ActivationReleaseGraceSeconds;
                        Diag.Log($"encounter: activation attempt {_activationAttempts}/{MaxActivationAttempts} " +
                                 $"at +{since:F2}s after FightStarted (offset +{ActivationOffsets[_activationAttempts - 1]:F1}s, " +
                                 $"reapply guarded until +{_activationReleaseAt - _fightStartedAt:F2}s) " +
                                 $"enabled={Prop(hh, "inputEnabled")} starts={AsInt(Prop(hh, "inputPhaseStartCount"))}");
                        if (!_localStartQueuePrimed)
                        {
                            _localStartQueuePrimed = true;
                            var qn = QueueCount(liveCtrl);
                            if (qn <= 0)
                            {
                                Diag.Log($"encounter: local-start queue empty (n={qn}); calling DoNextActorTurn() at +{since:F2}s");
                                try
                                {
                                    liveCtrl.DoNextActorTurn();
                                    Diag.Log($"encounter: local-start DoNextActorTurn returned {TurnMachineState(liveCtrl)}");
                                }
                                catch (Exception ex) { Diag.Log("encounter: local-start DoNextActorTurn failed: " + Diag.Describe(ex)); }
                            }
                            else
                            {
                                Diag.Log($"encounter: local-start queue already populated (n={qn}); no priming needed");
                            }
                        }
                        _turnActFor = "";
                        if (held is not null)
                        {
                            // The sync setter already made the actor current; ActivatePlayerTurn may
                            // treat "already current" as done and no-op (canNext stays True). Clear
                            // the field first so the real activation runs.
                            try
                            {
                                Diag.Log($"encounter: local-start clearing current turn actor before activation (was '{ActorName(liveCtrl.CurrentTurnMainActor)}') at +{since:F2}s");
                                liveCtrl.SetCurrentTurnMainActor(null!);
                                Diag.Log($"encounter: local-start cleared {TurnMachineState(liveCtrl)}");
                            }
                            catch (Exception ex) { Diag.Log("encounter: local-start clear current actor failed: " + Diag.Describe(ex)); }
                            try
                            {
                                liveCtrl.ActivatePlayerTurn(held);
                                Diag.Log($"encounter: activation attempt {_activationAttempts} ActivatePlayerTurn done " +
                                         $"enabled={Prop(hh, "inputEnabled")} starts={AsInt(Prop(hh, "inputPhaseStartCount"))} {TurnMachineState(liveCtrl)}");
                            }
                            catch (Exception ex) { Diag.Log("encounter: local-start ActivatePlayerTurn after prime failed: " + Diag.Describe(ex)); }
                            if (!AsBool(Prop(hh, "inputEnabled")))
                            {
                                try
                                {
                                    liveCtrl.OnPlayersTurn(held);
                                    Diag.Log($"encounter: activation attempt {_activationAttempts} OnPlayersTurn done " +
                                             $"enabled={Prop(hh, "inputEnabled")} starts={AsInt(Prop(hh, "inputPhaseStartCount"))} {TurnMachineState(liveCtrl)}");
                                }
                                catch (Exception ex) { Diag.Log("encounter: local-start OnPlayersTurn after prime failed: " + Diag.Describe(ex)); }
                            }
                        }
                        var nowArmed = AsBool(Prop(hh, "inputEnabled")) || AsInt(Prop(hh, "inputPhaseStartCount")) > 0;
                        Diag.Log($"encounter: activation attempt {_activationAttempts} result armed={nowArmed} " +
                                 $"enabled={Prop(hh, "inputEnabled")} starts={AsInt(Prop(hh, "inputPhaseStartCount"))} " +
                                 $"at +{now - _fightStartedAt:F2}s");
                        if (nowArmed || _activationAttempts >= MaxActivationAttempts)
                        {
                            // Release after a short grace; ReapplyTurnIfNeeded restores the actor.
                            _activationReleaseAt = now + ActivationReleaseGraceSeconds;
                            Diag.Log($"encounter: activation {(nowArmed ? "armed" : "not armed after " + MaxActivationAttempts + " attempts")}; " +
                                     $"releasing turn reapply in {ActivationReleaseGraceSeconds:F2}s");
                        }
                    }
                }
                if (now >= _nextLocalStartCheck)
                {
                    _nextLocalStartCheck = now + 1.0;
                    var running = CountRunningEncounters();
                    var players = EncounterPlayersCount();
                    var fight = SafeBool(() => SafeController(_activeEncounter ?? FindEncounter()) is { } c && c.FightStarted);
                    if (running > 1 && _localStartDupReports < 5)
                    {
                        _localStartDupReports++;
                        Diag.Log($"encounter: local-start DUPLICATE runningEncounters={running} players={players} fightStarted={fight} t={now:F2}");
                    }
                    Diag.Log($"encounter: local-start check runningEncounters={running} players={players} " +
                             $"activeCoopPlayers={active} fightStarted={fight} t={now:F2}");
                }
                return;
            }

            // Safety: never leave the session without its co-op player forever. If the contact has
            // not come in 25 s, release the hold and say so; the run then fails loudly (no fallback).
            if (RemoteSlots.JoinHeld && _mapReadyAt > 0 && now >= _mapReadyAt + 25.0)
            {
                RemoteSlots.ReleaseJoin($"no contact after 25.0s scene='{ActiveSceneName()}'");
                Diag.Log($"encounter: local-start join hold released WITHOUT contact (scene='{ActiveSceneName()}', " +
                         $"triggers={triggerCount}, triggersSeen={_triggersSeen}) t={now:F2}");
            }
            // Own-trigger contact: if the guest's own trigger started the encounter (by itself, or
            // because the walk driver brought the body into it), take that path and leave the
            // game's own intro/turn alone. Real12's own trigger started with EncounterPlayersManager
            // at players=1 and still ran a natural turn, so do NOT wait for players=2 here.
            var ownEnc = FindSceneEncounter(_appliedName, _appliedPosition) ?? FindEncounter();
            if (!ForceModStart && ownEnc is not null && SafeBool(() => ownEnc.IsRunning))
            {
                // A start with no local party is garbage (save not loaded yet): do not adopt it,
                // do not release the join. The 25 s safety release covers a party that never loads.
                if (LocalPartyCount() <= 0)
                {
                    if (now >= _nextLocalStartLog)
                    {
                        _nextLocalStartLog = now + 1.0;
                        Diag.Log($"encounter: local-start contact deferred: local party empty " +
                                 $"({SafePlayersSummary()}) t={now:F2}");
                    }
                    return;
                }
                // Never tear down or wait on the start player count: real12's natural arm began at
                // activeCoopPlayers=1 and the slot joined during the intro. Record the count only.
                var startPlayers = EncounterPlayersCount();
                var ownCtrl = SafeController(ownEnc);
                var walkContact = _walkStarted;
                if (walkContact)
                {
                    var walked = now - _walkStartedAt;
                    var remaining = InputSync.WalkDistance;
                    InputSync.StopWalk("contact");
                    _walkStarted = false;
                    Diag.Log($"encounter: local-start path=own-trigger (contact) preinit=players{startPlayers} " +
                             $"activeCoopPlayers={active} trigger='{_walkTargetName}' " +
                             $"char=({GameSync.LocalPosition.x:F2},{GameSync.LocalPosition.y:F2},{GameSync.LocalPosition.z:F2}) " +
                             $"target=({_walkTarget.x:F2},{_walkTarget.y:F2},{_walkTarget.z:F2}) " +
                             $"startDist={_walkStartDistance:F2} remaining={remaining:F2} moved={(_walkStartDistance - remaining):F2} " +
                             $"walk={walked:F2}s t={now:F2}");
                }
                _localStartPath = "own-trigger";
                _localStartStarted = true;
                _localStartStartedAt = now;
                _fightStartedAt = 0;
                _activationAttempts = 0;
                _activationArmedLogged = false;
                _armedActorSeen = "";
                _localStartQueuePrimed = false;
                _activatingTurn = false;
                _activationReleaseAt = 0;
                // The contact has run DoPreInitialization. Release the delay-join now so the peer
                // slot joins and the body swap happens during the intro, as in real12.
                var joinWasHeld = RemoteSlots.JoinHeld;
                if (joinWasHeld)
                {
                    RemoteSlots.ReleaseJoin($"contact at +{(now - _mapReadyAt):F1}s after map ready; joining during the intro");
                    // Join immediately, but let the encounter's pre-init/turn build settle before
                    // the local slot changes character (real12: swap +0.53 s after contact; ours
                    // +0.08 s and the first turn went to ZALE instead of VALERE).
                    RemoteSlots.DelaySwap(0.5);
                }
                Diag.Log($"encounter: local-start path=own-trigger startPlayers={startPlayers} activeCoopPlayers={active} " +
                         $"(encounter already running at +{(now - _mapReadyAt):F1}s after map ready) " +
                         $"{SafePlayersSummary()} joinHeldWas={joinWasHeld} " +
                         $"fightStarted={SafeBool(() => ownCtrl is not null && ownCtrl.FightStarted)} scene='{ActiveSceneName()}' t={now:F2}");
                // The walk path withheld an already-joined slot; attach it during the intro, before
                // the turn flow needs it. (The delay-join path has no withheld slot.)
                if (walkContact && _remoteWithhold.Valid && _restoreRemoteAt <= 0)
                {
                    _restoreRemoteAt = now + 1.0;
                    Diag.Log($"encounter: local-start peer restore scheduled in 1.0s (during the intro) t={now:F2}");
                }
                Diag.Log($"encounter: local-start started name='{SafeName(ownEnc)}' ok=True running=True playersAfter={startPlayers} " +
                         $"fightStarted={SafeBool(() => ownCtrl is not null && ownCtrl.FightStarted)} walkContact={walkContact} " +
                         $"{SafePlayersSummary()} t={now:F2}");
                TryReplayPreEncounterHp();
                return;
            }
            // Walk-in route is running: keep driving the body and let the engine's contact fire.
            if (_walkStarted)
            {
                TickWalk(now);
                return;
            }
            // Start the walk as soon as the trigger objects exist (short grace after discovery):
            // the engine's own contact fires ~5-6 s after discovery, so waiting out the whole
            // window means the encounter starts before the body moves (walk2: walk lasted 62 ms).
            // No host start epoch is required to walk: the contact attribution must be observable
            // even on a run where the start message never arrived (walk4: epoch=0).
            if (!ForceModStart && !_walkFailed && _triggersSeen && active >= 2 &&
                now >= _triggersSeenAt + WalkStartAfterDiscoverySeconds)
            {
                var walkEnc = FindSceneEncounter(_appliedName, _appliedPosition) ?? FindEncounter();
                if (walkEnc is not null || (triggers is not null && triggers.Length > 0))
                {
                    StartWalkToTrigger(walkEnc, triggers, now, active);
                    return;
                }
            }
            // Give the own trigger its window before walking the body into it. Until the trigger
            // objects are discovered, keep polling up to TriggerDiscoverySeconds; once they exist,
            // the 6 s own-trigger window runs from discovery.
            var discoveryDeadline = _mapReadyAt + TriggerDiscoverySeconds;
            var stillWaiting = _triggersSeen ? now < _ownTriggerDeadline : now < discoveryDeadline;
            if (!ForceModStart && _mapReadyAt > 0 && stillWaiting)
            {
                if (now >= _nextLocalStartLog)
                {
                    _nextLocalStartLog = now + 1.0;
                    var deadline = _triggersSeen ? _ownTriggerDeadline : discoveryDeadline;
                    Diag.Log($"encounter: local-start path=own-trigger waiting for the contact trigger " +
                             $"({deadline - now:F1}s left, triggers={triggerCount} triggersSeen={_triggersSeen} scene='{ActiveSceneName()}')");
                }
                return;
            }
            if (active < 2 || _appliedEpoch == 0) return;
            var encounter = FindSceneEncounter(_appliedName, _appliedPosition);
            if (encounter is null) return;

            // The own trigger did not fire in its window. Faithful route: withhold the peer slot so
            // pre-init sees players=1, then walk the guest's own body into the trigger and let the
            // engine raise the contact itself. No TriggerEncounter call.
            if (!ForceModStart && !_walkFailed)
            {
                StartWalkToTrigger(encounter, triggers, now, active);
                return;
            }
            if (!ForceModStart)
            {
                // Walk already failed and reported positions; no silent fallback.
                return;
            }

            // Explicit experiment only (SOSO_LOCAL_START_FORCE_MOD): the old mod-start path.
            var initiator = FindInitiator(_localStartInit) ?? SafeLeader();
            if (initiator is null)
            {
                if (now >= _nextLocalStartLog)
                {
                    _nextLocalStartLog = now + 1.0;
                    Diag.Log("encounter: local-start waiting: no local party character to trigger with");
                }
                return;
            }
            var before = EncounterPlayersCount();
            _localStartPath = "mod-start (forced)";
            Diag.Log($"encounter: local-start path=mod-start (forced) " +
                     $"name='{SafeName(encounter)}' activeCoopPlayers={active} playersBefore={before} " +
                     $"initiator='{SafeCharacterId(initiator)}' t={now:F2}");
            _withholdNextPreInit = true;
            var ok = ApplyStart(_appliedName, _appliedPosition, _localStartInit);
            _withholdNextPreInit = false;
            _localStartStarted = ok;
            _localStartStartedAt = ok ? now : 0;
            _fightStartedAt = 0;
            _activationAttempts = 0;
            _activationArmedLogged = false;
            _localStartQueuePrimed = false;
            _activatingTurn = false;
            _activationReleaseAt = 0;
            var afterPlayers = EncounterPlayersCount();
            var afterFight = SafeBool(() => SafeController(encounter)?.FightStarted == true);
            Diag.Log($"encounter: local-start started name='{SafeName(encounter)}' ok={ok} " +
                     $"running={SafeBool(() => encounter.IsRunning)} playersAfter={afterPlayers} " +
                     $"fightStarted={afterFight} playersBefore={before} t={now:F2}");
            if (ok && triggers is not null)
                foreach (var t in triggers) { try { if (t is not null) t.active = true; } catch { } }
        }
        catch (Exception ex) { Diag.Log("encounter: local-start failed: " + Diag.Describe(ex)); }
    }

    /// <summary>Nearest EncounterTrigger to the local body (encounter position when readable,
    /// else the trigger object's own position). Used when no applied encounter is known.</summary>
    private static EncounterTrigger? NearestTrigger(EncounterTrigger[]? triggers)
    {
        if (triggers is null) return null;
        var here = GameSync.LocalPosition;
        EncounterTrigger? best = null;
        var bestD = float.MaxValue;
        foreach (var t in triggers)
        {
            if (t is null) continue;
            try
            {
                var pos = t.transform.position;
                try { var e = t.encounter; if (e is not null) pos = e.transform.position; } catch { }
                var d = (pos - here).sqrMagnitude;
                if (d < bestD) { bestD = d; best = t; }
            }
            catch { }
        }
        return best;
    }

    private static EncounterTrigger? FindTriggerFor(Encounter encounter, EncounterTrigger[]? triggers)
    {
        if (triggers is null) return null;
        foreach (var t in triggers)
        {
            if (t is null) continue;
            try
            {
                var e = t.encounter;
                if (e is not null && e.Pointer == encounter.Pointer) return t;
            }
            catch { }
        }
        return null;
    }

    private static bool _swapGateLogged;
    private static string _armedActorSeen = "";
    // Last HP event that arrived before the local encounter existed (host hits before the guest's
    // contact). Replayed when the encounter starts so the mirror does not lose the first damage.
    private static byte[]? _preEncounterHp;      // latest pre-encounter event (state snapshot)
    private static byte[]? _preEncounterHit;     // latest pre-encounter event carrying damage

    /// <summary>Delay-swap gate (called from GameSync before the body swap): the minimum clock
    /// delay must have passed AND the encounter's pre-init must be done, with a hard timeout.
    /// Real12's swap landed +0.53 s after its contact; ours at +0.08 s put the first turn on ZALE.
    /// Logs which gate fired so the timing is in the record.</summary>
    internal static bool SwapGateAllows(double now)
    {
        try
        {
            if (now < RemoteSlots.SwapNotBefore) return false;
            var enc = FindEncounter() ?? FindSceneEncounter(_appliedName, _appliedPosition);
            var preInit = SafeBool(() => enc is not null && enc.PreInitializationDone);
            var timedOut = now >= RemoteSlots.SwapNotBefore + 1.5;
            if (!preInit && !timedOut) return false;
            if (!_swapGateLogged)
            {
                _swapGateLogged = true;
                Diag.Log($"coop: swap gate opened gate={(preInit ? "preinit-done" : "timeout")} " +
                         $"preInitDone={preInit} t={now:F2}");
            }
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("coop: swap gate failed open: " + Diag.Describe(ex));
            return true;
        }
    }

    /// <summary>Walk-in start: withhold the peer co-op slot (pre-init must see players=1, as in
    /// real12), then point the local stick at the encounter's trigger and let the engine raise the
    /// contact. Never invokes the trigger and never applies the encounter itself.</summary>
    private static void StartWalkToTrigger(Encounter? encounter, EncounterTrigger[]? triggers, double now, int active)
    {
        var forEnc = encounter is not null ? FindTriggerFor(encounter, triggers) : null;
        var picked = "encounter";
        if (forEnc is null)
        {
            // No applied encounter yet (a restarted guest can miss the host start entirely): walk
            // to the scene trigger nearest the local body. The contact itself is the experiment.
            forEnc = NearestTrigger(triggers);
            picked = "nearest";
        }
        if (forEnc is null)
        {
            _walkFailed = true;
            _localStartPath = "walk-failed";
            Diag.Log($"encounter: local-start walk FAILED reason=no-trigger name='{(encounter is null ? "" : SafeName(encounter))}' " +
                     $"triggers={(triggers is null ? 0 : triggers.Length)} scene='{ActiveSceneName()}' t={now:F2}");
            return;
        }

        Vector3 target;
        try { target = forEnc.transform.position; }
        catch (Exception ex)
        {
            _walkFailed = true;
            _localStartPath = "walk-failed";
            Diag.Log("encounter: local-start walk FAILED reason=trigger-position-unreadable: " + Diag.Describe(ex));
            return;
        }

        var here = GameSync.LocalPosition;
        var dx = target.x - here.x;
        var dz = target.z - here.z;
        var dist = Mathf.Sqrt(dx * dx + dz * dz);
        var held = RemoteSlots.WithholdRemoteSlot();
        if (!held.Valid)
        {
            _walkFailed = true;
            _localStartPath = "walk-failed";
            Diag.Log($"encounter: local-start walk FAILED reason=withhold-unavailable activeCoopPlayers={active} " +
                     $"char=({here.x:F2},{here.y:F2},{here.z:F2}) target=({target.x:F2},{target.y:F2},{target.z:F2}) t={now:F2}");
            return;
        }

        _remoteWithhold = held;
        _restoreRemoteAt = 0;
        _walkStarted = true;
        _walkFailed = false;
        _walkStartedAt = now;
        _walkTarget = target;
        _walkTargetName = SafeObjectName(forEnc);
        _walkBestDistance = dist;
        _walkStartDistance = dist;
        _walkProgressAt = now;
        _nextWalkLog = now;
        InputSync.StartWalk(target);
        Diag.Log($"encounter: local-start walk start pick={picked} trigger='{_walkTargetName}' " +
                 $"target=({target.x:F2},{target.y:F2},{target.z:F2}) char=({here.x:F2},{here.y:F2},{here.z:F2}) dist={dist:F2} " +
                 $"players={EncounterPlayersCount()} activeCoopPlayers={CoopActiveCount()} withheldRemote=True " +
                 $"introRestore=on-contact t={now:F2}");
    }

    /// <summary>One walk tick: log progress each second, stop driving at the trigger, and fail loudly
    /// with positions when the body cannot make progress (blocked path, wrong spawn, no input).</summary>
    private static void TickWalk(double now)
    {
        var here = GameSync.LocalPosition;
        var dx = _walkTarget.x - here.x;
        var dz = _walkTarget.z - here.z;
        var dist = Mathf.Sqrt(dx * dx + dz * dz);
        InputSync.SampleWalk();

        if (dist <= WalkReachDistance && InputSync.Walking)
        {
            InputSync.StopWalk("at trigger");
            Diag.Log($"encounter: local-start walk arrived char=({here.x:F2},{here.y:F2},{here.z:F2}) " +
                     $"target=({_walkTarget.x:F2},{_walkTarget.y:F2},{_walkTarget.z:F2}) dist={dist:F2} " +
                     $"walk={(now - _walkStartedAt):F1}s; waiting for the engine's contact t={now:F2}");
        }
        else if (dist < _walkBestDistance - 0.15f)
        {
            _walkBestDistance = dist;
            _walkProgressAt = now;
        }

        if (now >= _nextWalkLog)
        {
            _nextWalkLog = now + 1.0;
            var avg = InputSync.WalkAveragePosition;
            Diag.Log($"encounter: local-start walk dist={dist:F2} best={_walkBestDistance:F2} " +
                     $"char=({here.x:F2},{here.y:F2},{here.z:F2}) target=({_walkTarget.x:F2},{_walkTarget.y:F2},{_walkTarget.z:F2}) " +
                     $"avg=({avg.x:F2},{avg.y:F2},{avg.z:F2}) activeCoopPlayers={CoopActiveCount()} t={now:F2}");
        }

        var stalled = now - _walkProgressAt >= WalkProgressSeconds && dist > WalkReachDistance;
        var timeout = now - _walkStartedAt >= WalkTimeoutSeconds;
        if (!stalled && !timeout) return;

        var reason = timeout ? "timeout" : "no-progress";
        var elapsed = now - _walkStartedAt;
        var avgPos = InputSync.WalkAveragePosition;
        _walkFailed = true;
        _walkStarted = false;
        _localStartPath = "walk-failed";
        InputSync.StopWalk(reason);
        if (_remoteWithhold.Valid)
        {
            var h = _remoteWithhold;
            _remoteWithhold = default;
            _restoreRemoteAt = 0;
            RemoteSlots.RestoreRemoteSlot(h);
        }
        Diag.Log($"encounter: local-start walk FAILED reason={reason} char=({here.x:F2},{here.y:F2},{here.z:F2}) " +
                 $"target=({_walkTarget.x:F2},{_walkTarget.y:F2},{_walkTarget.z:F2}) dist={dist:F2} best={_walkBestDistance:F2} " +
                 $"avg=({avgPos.x:F2},{avgPos.y:F2},{avgPos.z:F2}) elapsed={elapsed:F1}s sinceProgress={(now - _walkProgressAt):F1}s " +
                 $"scene='{ActiveSceneName()}' peerRestored=True t={now:F2}");
    }

    private static int QueueCount(EncounterController controller)
    {
        try
        {
            var q = Prop(controller, "combatTurnsQueue");
            return q is null ? -1 : AsInt(Prop(q, "Count"));
        }
        catch { return -1; }
    }

    private static int CountRunningEncounters()
    {
        try
        {
            var all = UnityEngine.Object.FindObjectsOfType<Encounter>(true);
            var running = 0;
            if (all is not null)
                foreach (var e in all)
                    if (e is not null && SafeBool(() => e.IsRunning)) running++;
            return running;
        }
        catch { return -1; }
    }

    private static void ObserveAndDrive(Session session, double now)
    {
        var encounter = FindEncounter();
        var controller = SafeController(encounter);
        var stackCount = SafeStackCount(controller);

        var active = false;
        if (encounter is not null)
        {
            try
            {
                // Battle start is the game's own transition: the controller has begun the fight and
                // the encounter state stack is live. IsRunning alone is the intro, where participants
                // and the turn order are not built yet. Once started, IsRunning keeps the state
                // stable through rounds where the controller/player manager briefly have no owner.
                var started = (controller is not null && controller.FightStarted) ||
                              stackCount > 0 ||
                              PlayersManagerActive();
                var running = encounter.IsRunning;
                active = !encounter.EncounterDone && (_observedActive ? running || started : started);
            }
            catch (Exception ex)
            {
                Diag.Log("encounter: state read failed: " + Diag.Describe(ex));
            }
        }

        if (!active && encounter is not null && SafeBool(() => encounter.IsRunning) && now >= _nextRunningDiag)
        {
            _nextRunningDiag = now + 2.0;
            Diag.Log($"encounter: running without start ctrl={(controller is null ? "null" : controller.GetIl2CppType().Name)} " +
                     $"fight={SafeBool(() => controller is not null && controller.FightStarted)} stack={stackCount} " +
                     $"pm={SafeBool(PlayersManagerActive)} name='{SafeName(encounter)}'");
        }

        if (_pendingStartUntil != 0 && now >= _nextPendingTry)
        {
            _nextPendingTry = now + 1.0;
            if (now >= _pendingStartUntil)
            {
                _pendingStartUntil = 0;
                Diag.Log($"encounter: apply abandoned name='{_pendingStartName}' (scene never had it)");
            }
            else if (FindSceneEncounter(_pendingStartName, _pendingStartPos) is not null)
            {
                var name = _pendingStartName;
                var pos = _pendingStartPos;
                var init = _pendingStartInit;
                Diag.Log($"encounter: apply retry name='{name}' scene='{ActiveSceneName()}'");
                // Keep the pending item until an attempt actually applies; a half-loaded scene
                // faults inside DoPreInitialization and must not consume the retry budget.
                if (ApplyStart(name, pos, init)) _pendingStartUntil = 0;
                else if (_pendingStartUntil == 0) _pendingStartUntil = now + 60.0;
            }
        }

        if (active && !_observedActive)
        {
            // The intro starts before the battle builds its participant list; a start snapshot taken
            // then is empty and the peer's apply indexes an empty list. Wait for the list, capped.
            if (_startDeferUntil == 0) _startDeferUntil = now + 20.0;
            var built = 0;
            try { built = BuildParticipants(encounter!).Count; } catch { built = 0; }
            if (built == 0 && now < _startDeferUntil)
            {
                if (now >= _nextDeferDiag)
                {
                    _nextDeferDiag = now + 1.0;
                    Diag.Log($"encounter: start deferred: participants not built yet name='{SafeName(encounter!)}'");
                }
            }
            else
            {
                _startDeferUntil = 0;
                if (!_isHost && HostConnected(session))
                {
                    if (LocalStart)
                    {
                        // Local-start: the guest owns its encounter; never ask the host to start it
                        // (that would disturb the host's own fight).
                        if (_suppressedLogged.Add(encounter!.Pointer))
                            Diag.Log($"encounter: local start (local-start mode) name='{SafeName(encounter)}' — outbound start request suppressed");
                        OnLocalStart(session, encounter!, controller, stackCount);
                    }
                    else
                    {
                        if (_suppressedLogged.Add(encounter!.Pointer))
                            Diag.Log($"encounter: local start suppressed (peer waits for host) name='{SafeName(encounter)}'");
                        SendStartRequest(session, encounter!);
                    }
                    _observedActive = true;
                }
                else
                {
                    if (!_isHost) Diag.Log("encounter: local start allowed (no host)");
                    OnLocalStart(session, encounter!, controller, stackCount);
                }
            }
        }
        else if (!active && _observedActive)
        {
            OnLocalEnd(session);
        }

        if (active && encounter is not null)
        {
            _activeEncounter = encounter;
            if (_isHost) HostTick(session, encounter, now);
            else PeerTick();
        }
        else
        {
            // Keep the reference through the intro/outro until the epoch is released; damage
            // postfixes still need to resolve actor keys during that window.
            if (_localEpoch == 0 && _appliedEpoch == 0) _activeEncounter = null;
        }
    }

    /// <summary>The encounter object the local party is currently in. Reads only public members and
    /// tolerates a partially built encounter during the intro.</summary>
    private static Encounter? FindEncounter()
    {
        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            var chars = ppm?.CurrentPartyCharacters;
            if (chars is not null)
            {
                for (var i = 0; i < chars.Count; i++)
                {
                    var character = chars[i];
                    var combatActor = character?.playerCombatActor;
                    var encounter = combatActor?.CurrentEncounter;
                    if (encounter is not null) return encounter;
                }
            }

            var leader = ppm?.Leader;
            var leaderEncounter = leader?.playerCombatActor?.CurrentEncounter;
            if (leaderEncounter is not null) return leaderEncounter;
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: find (party) failed: " + Diag.Describe(ex));
        }

        try
        {
            var epm = Manager<EncounterPlayersManager>.Instance;
            var current = epm?.CurrentPlayer;
            var assigned = current?.AssignedCharacter;
            var character = assigned?.TryCast<PlayerPartyCharacter>();
            var encounter = character?.playerCombatActor?.CurrentEncounter;
            if (encounter is not null) return encounter;
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: find (players manager) failed: " + Diag.Describe(ex));
        }

        // Fallback: the game's own running encounter, when the party actors have no CurrentEncounter
        // yet (the tutorial fight in Mooncradle runs without setting it). Only running, unfinished
        // encounters qualify, so a dormant scene trigger can never be picked up as active.
        try
        {
            var all = UnityEngine.Object.FindObjectsOfType<Encounter>(true);
            if (all is not null)
            {
                for (var i = 0; i < all.Length; i++)
                {
                    var candidate = all[i]?.TryCast<Encounter>();
                    if (candidate is null) continue;
                    if (!SafeBool(() => candidate.IsRunning)) continue;
                    if (SafeBool(() => candidate.EncounterDone)) continue;
                    return candidate;
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: find (running fallback) failed: " + Diag.Describe(ex));
        }

        return null;
    }

    private static bool _debugForced;
    private static bool _forceRefusedLogged;
    private static readonly HashSet<IntPtr> _suppressedLogged = new();
    private static double _nextStartRequest;
    private static double _nextDebugAttempt;

    /// <summary>Lab entry: SOSO_DEBUG_ENCOUNTER=1 on the host forces the nearest live Encounter
    /// through the game's own InitiateEncounter(). It retries until a scene actually has encounters
    /// (the first ticks run in InitialScene/TitleScreen, where there are none). Logged, so a report
    /// can say the battle was reached by the flag rather than by walking.</summary>
    /// <summary>Numbered slot names are not selectable; set by run scripts. Kept out of the way so a
    /// forced run can only start from a route/scenario.</summary>
    private static bool DebugForceAllowed()
    {
        if (BattleEntry.RouteEnabled) return true;
        var script = Environment.GetEnvironmentVariable("SOSO_SCRIPT_FILE");
        return !string.IsNullOrEmpty(script);
    }

    private static void TryDebugEncounter(double now)
    {
        if (_debugForced) return;
        var wanted = Environment.GetEnvironmentVariable("SOSO_DEBUG_FORCE_ENCOUNTER") ?? "";
        var legacy = Environment.GetEnvironmentVariable("SOSO_DEBUG_ENCOUNTER") == "1";
        if (string.IsNullOrEmpty(wanted) && !legacy) return;
        if (now < _nextDebugAttempt) return;
        _nextDebugAttempt = now + 2.0;

        if (!DebugForceAllowed())
        {
            if (!_forceRefusedLogged)
            {
                _forceRefusedLogged = true;
                Diag.Log("debug: encounter forced ignored: no route or scenario run");
            }
            return;
        }

        try
        {
            var encounters = UnityEngine.Object.FindObjectsOfType<Encounter>();
            if (encounters.Length == 0)
            {
                Diag.Log("debug: encounter scan: none in this scene yet");
                return;
            }

            Encounter? best = null;
            var bestSq = float.MaxValue;
            var here = UnityEngine.Vector3.zero;
            try
            {
                var ppm = Manager<PlayerPartyManager>.Instance;
                if (ppm?.Leader is not null) here = ppm.Leader.Transform.position;
            }
            catch { }

            for (var i = 0; i < encounters.Length; i++)
            {
                var encounter = encounters[i];
                if (encounter is null) continue;
                if (!string.IsNullOrEmpty(wanted) &&
                    encounter.name.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                var sq = (encounter.transform.position - here).sqrMagnitude;
                if (sq >= bestSq) continue;
                bestSq = sq;
                best = encounter;
            }

            if (best is null)
            {
                Diag.Log($"debug: encounter forced name='{wanted}' not found (candidates={encounters.Length})");
                return;
            }
            _debugForced = true;
            Diag.Log($"debug: encounter forced name='{best.name}' dist={Mathf.Sqrt(bestSq):F1} " +
                     "entry=forced participants=forced (game InitiateEncounter path)");
            var initiator = SafeLeader();
            try
            {
                if (initiator is not null) best.InitiateEncounter(initiator);
                else best.InitiateEncounter();
                Diag.Log("debug: InitiateEncounter() returned entry=forced participants=forced");
            }
            catch (Exception ex)
            {
                Diag.Log("debug: InitiateEncounter(initiator) failed: " + Diag.Describe(ex));
                try
                {
                    best.InitiateEncounter();
                    Diag.Log("debug: InitiateEncounter() (no initiator) returned entry=forced participants=forced");
                }
                catch (Exception ex2)
                {
                    Diag.Log("debug: force failed both overloads: " + Diag.Describe(ex2));
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("debug: forced encounter failed: " + Diag.Describe(ex));
        }
    }

    private static PlayerPartyCharacter? SafeLeader()
    {
        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            return ppm?.Leader as PlayerPartyCharacter;
        }
        catch
        {
            return null;
        }
    }

    private static EncounterController? SafeController(Encounter? encounter)
    {
        try
        {
            return encounter?.controller;
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: controller read failed: " + Diag.Describe(ex));
            return null;
        }
    }

    private static int SafeStackCount(EncounterController? controller)
    {
        try
        {
            var stack = controller?.EncounterStatesStack;
            return stack is null ? 0 : stack.Count;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>EncounterPlayersManager has a current player: the game considers the party in a
    /// fight. Used together with the controller state so the transition is detected even if the
    /// controller is rebuilt during the intro.</summary>
    private static bool PlayersManagerActive()
    {
        try
        {
            var epm = Manager<EncounterPlayersManager>.Instance;
            return epm is not null && epm.CurrentPlayer is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void OnLocalStart(Session session, Encounter encounter, EncounterController? controller, int stackCount)
    {
        _observedActive = true;
        var participants = BuildParticipants(encounter);
        var turnOrder = BuildTurnOrder(encounter);
        var participantLog = string.Join(",", participants);
        var orderLog = string.Join(",", turnOrder);
        var currentTurn = CurrentTurnKey(controller);
        var epm = SafePlayersSummary();

        if (!_isHost)
        {
            if (_appliedEpoch != 0)
            {
                Diag.Log($"encounter: local start applied epoch={_appliedEpoch} name='{SafeName(encounter)}' " +
                         $"participants=[{participantLog}] turnOrder=[{orderLog}] {epm}");
            }
            else
            {
                Diag.Log($"encounter: local start ignored (not authority) name='{SafeName(encounter)}' " +
                         $"participants=[{participantLog}] turnOrder=[{orderLog}] {epm} stack={stackCount}");
            }

            return;
        }

        _localEpoch = ++_epochCounter;
        if (_localEpoch == 0) _localEpoch = ++_epochCounter;
        _seq = 0;
        LastHpSeq.Clear();
        LastHpValue.Clear();
        AppliedStarts.Clear();
        PeerHitsSeen.Clear();

        var initiator = SafeCharacterId(encounter.Initiator);
        Diag.Log($"encounter: start epoch={_localEpoch} name='{SafeName(encounter)}' " +
                 $"participants=[{participantLog}] turnOrder=[{orderLog}] currentTurn='{currentTurn}' " +
                 $"initiator='{initiator}' {epm} stack={stackCount}");

        try
        {
            using var ms = new MemoryStream(256);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(_localEpoch);
            WriteString(w, SafeName(encounter));
            var position = SafePosition(encounter);
            w.Write(position.x);
            w.Write(position.y);
            w.Write(position.z);
            WriteString(w, initiator);
            WriteStringList(w, participants);
            WriteStringList(w, turnOrder);
            WriteString(w, currentTurn);
            var payload = ms.ToArray();
            _hostStartPayload = payload;
            _hostStartAt = Session.Now();
            Broadcast(session, MsgEncounterStart, payload, reliable: true, ChannelControl);
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: start send failed: " + Diag.Describe(ex));
        }

        _nextSnapshot = 0;
        _nextTiming = 0;
    }

    private static void OnPeerConnectedRebroadcast()
    {
        try
        {
            var session = _session;
            if (session is null || !_isHost) return;
            var payload = _hostStartPayload;
            if (payload is null || _localEpoch == 0) return;
            Broadcast(session, MsgEncounterStart, payload, reliable: true, ChannelControl);
            Diag.Log($"encounter: host start re-broadcast to a connected peer epoch={_localEpoch} " +
                     $"sentAt={_hostStartAt:F2} t={Session.Now():F2}");
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: start re-broadcast failed: " + Diag.Describe(ex));
        }
    }

    private static void OnLocalEnd(Session session)
    {
        _observedActive = false;
        var authority = _appliedEpoch != 0;

        if (_isHost)
        {
            if (_localEpoch != 0)
            {
                Diag.Log($"encounter: end epoch={_localEpoch} reason=done");
                try
                {
                    using var ms = new MemoryStream(16);
                    using var w = new BinaryWriter(ms, Encoding.UTF8);
                    w.Write(_localEpoch);
                    w.Write((byte)0); // done
                    Broadcast(session, MsgEncounterEnd, ms.ToArray(), reliable: true, ChannelControl);
                }
                catch (Exception ex)
                {
                    Diag.Log("encounter: end send failed: " + Diag.Describe(ex));
                }
            }

            _localEpoch = 0;
        }
        else
        {
            if (LocalStart && _hostStartEpoch != 0)
            {
                // The guest's own one-player encounter can end and restart; keep the host's start so
                // the restart is still host-authoritative (real7 ran the restart with epoch=0).
                Diag.Log($"encounter: end observed (authority epoch={_appliedEpoch}); keeping host epoch={_hostStartEpoch} for the local-start restart");
                _appliedEpoch = _hostStartEpoch;
                _appliedName = _hostStartName;
                _appliedPosition = _hostStartPos;
                _localStartInit = _hostStartInit;
            }
            else
            {
                Diag.Log(authority
                    ? $"encounter: end observed (authority epoch={_appliedEpoch})"
                    : "encounter: end observed (local, non-authoritative)");
                _appliedEpoch = 0;
            }
        }

        _authorityEnding = false;
        if (!(LocalStart && !_isHost && _hostStartEpoch != 0)) _appliedName = "";
        _activeEncounter = null;
        PendingHits.Clear();
        LastHpSeq.Clear();
        LastHpValue.Clear();
        TimingByCharacter.Clear();
        PeerHitsSeen.Clear();
    }

    // ---- host: HP mirroring -----------------------------------------------------------------

    private static void HostTick(Session session, Encounter encounter, double now)
    {
        var changed = false;
        var targets = SafeAllTargets(encounter);
        for (var i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            var key = KeyForTarget(encounter, target);
            if (key.Length == 0) continue;
            var hp = SafeHp(target);
            if (!LastHpValue.TryGetValue(key, out var previous) || previous != hp)
            {
                LastHpValue[key] = hp;
                changed = true;
            }
        }

        if (now < _nextSnapshot && !changed) return;
        _nextSnapshot = now + 1.0;

        try
        {
            using var ms = new MemoryStream(512);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(_localEpoch);
            w.Write(++_seq);
            var entries = 0;
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                var key = KeyForTarget(encounter, target);
                if (key.Length == 0) continue;
                var hp = SafeHp(target);
                if (hp < 0) continue;
                entries++;
            }

            w.Write((byte)Math.Min(entries, 64));
            var written = 0;
            for (var i = 0; i < targets.Count && written < 64; i++)
            {
                var target = targets[i];
                var key = KeyForTarget(encounter, target);
                if (key.Length == 0) continue;
                var hp = SafeHp(target);
                if (hp < 0) continue;
                WriteString(w, key);
                w.Write(hp);
                w.Write(SafeMaxHp(target));
                w.Write(0f); // no damage: snapshot
                written++;
            }

            Broadcast(session, MsgHpEvent, ms.ToArray(), reliable: true, ChannelControl);
            if (changed) Diag.Log($"combat: hp snapshot epoch={_localEpoch} actors={written}");
        }
        catch (Exception ex)
        {
            Diag.Log("combat: snapshot failed: " + Diag.Describe(ex));
        }
    }

    /// <summary>Host prefix: remember which actor/key a hit belongs to before the game mutates it
    /// (a killing hit can remove the actor from the encounter before the postfix runs).</summary>
    internal static void BeginHit(CombatTarget target, HitData? hitData)
    {
        try
        {
            if (!_isHost || _localEpoch == 0) return;
            var encounter = _activeEncounter ?? FindEncounter();
            if (encounter is null) return;
            var key = KeyForTarget(encounter, target);
            if (key.Length == 0) return;
            var damage = hitData is null ? 0f : hitData.damage;
            PendingHits[PointerKey(target)] = new PendingHit { Key = key, Damage = damage, At = Session.Now() };
        }
        catch (Exception ex)
        {
            Diag.Log("combat: begin hit failed: " + Diag.Describe(ex));
        }
    }

    /// <summary>Host postfix: broadcast the authoritative HP after the hit.</summary>
    internal static void EndHit(CombatTarget target, HitData? hitData)
    {
        try
        {
            if (!_isHost || _localEpoch == 0) return;
            var pointer = PointerKey(target);
            if (!PendingHits.TryGetValue(pointer, out var pending)) return;
            PendingHits.Remove(pointer);

            var session = _session;
            if (session is null) return;

            var damage = pending.Damage;
            if (hitData is not null) damage = Math.Max(damage, hitData.damage);
            if (float.IsNaN(damage) || float.IsInfinity(damage) || damage < 0f)
            {
                Diag.Log($"combat: rejected damage actor='{pending.Key}' dmg={damage}");
                return;
            }

            var hp = SafeHp(target);
            var maxHp = SafeMaxHp(target);
            if ((hp < 0 || maxHp <= 0) && OwnerDead(target))
            {
                // A killing hit can detach the target before the postfix reads it. Fall back to the
                // last known max so the peer still sees the hp=0 (and mirrors the death).
                maxHp = LastHpValue.TryGetValue(pending.Key, out var known) && known > 0 ? known : 1;
                hp = 0;
            }

            if (hp < 0 || maxHp <= 0 || hp > maxHp)
            {
                Diag.Log($"combat: rejected invalid hp actor='{pending.Key}' hp={hp}/{maxHp}");
                return;
            }

            _seq++;
            LastHpValue[pending.Key] = hp;
            Diag.Log($"combat: hit actor='{pending.Key}' dmg={damage:F0} hp={hp}/{maxHp} seq={_seq} epoch={_localEpoch}");

            using var ms = new MemoryStream(96);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(_localEpoch);
            w.Write(_seq);
            w.Write((byte)1);
            WriteString(w, pending.Key);
            w.Write(hp);
            w.Write(maxHp);
            w.Write(damage);
            Broadcast(session, MsgHpEvent, ms.ToArray(), reliable: true, ChannelControl);
        }
        catch (Exception ex)
        {
            Diag.Log("combat: end hit failed: " + Diag.Describe(ex));
        }
    }

    /// <summary>Peers do not mutate HP while a host-owned encounter is active; the host event is
    /// the only writer. Never suppresses on the host or outside an applied encounter.</summary>
    internal static bool SuppressLocalHp()
    {
        try
        {
            if (_isHost || _session is null || _appliedEpoch == 0) return false;
            return _observedActive || _authorityEnding;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Guest: the local HP write is suppressed, but the hit itself is the proof the guest
    /// attacked. Log it, then send the intent (attacker/target keys + damage + guest seq; never HP)
    /// so the host can apply it. Only player -> enemy hits are sent; enemy hits on the guest's party
    /// stay local (the host is the HP authority for those too).</summary>
    internal static void LogGuestHit(CombatTarget target, HitData? hitData)
    {
        try
        {
            if (_isHost || hitData is null) return;
            var encounter = _activeEncounter ?? FindEncounter();
            var key = encounter is null ? "" : KeyForTarget(encounter, target);
            var damage = hitData.damage;
            if (float.IsNaN(damage) || float.IsInfinity(damage) || damage < 0f || damage > 9999f) return;

            // Only the guest's own attack on an enemy is a peer hit intent.
            var attacker = hitData.attacker as PlayerCombatActor;
            if (attacker is null)
            {
                // Some moves leave HitData.attacker unset; the acting local actor is the attacker.
                try { attacker = LocalActorFor(_lastTurnActor) as PlayerCombatActor; } catch { }
            }
            var targetOwner = target.owner;
            var targetIsEnemy = targetOwner is not null && targetOwner.TryCast<EnemyCombatActor>() is not null;
            var attackerKey = attacker is null ? "" : "P:" + SafeCharacterId(attacker);
            Diag.Log($"combat: guest hit actor='{key}' dmg={damage:F0} epoch={_appliedEpoch}" +
                     (attackerKey.Length == 0 ? " attacker=''" : $" attacker='{attackerKey}'") +
                     $" enemyTarget={targetIsEnemy}");
            if (attackerKey.Length == 0 || !targetIsEnemy || key.Length == 0) return;
            SendPeerHit(attackerKey, key, damage, forced: false);
        }
        catch (Exception ex) { Diag.Log("combat: guest hit log failed: " + Diag.Describe(ex)); }
    }

    private static long _guestHitSeq;

    /// <summary>Guest: send one peer hit intent. No HP on the wire; the host derives it.</summary>
    private static void SendPeerHit(string attackerKey, string targetKey, float damage, bool forced)
    {
        var session = _session;
        if (session is null || _appliedEpoch == 0) { Diag.Log("combat: guest hit send skipped (no session/epoch)"); return; }
        if (attackerKey.Length == 0 || targetKey.Length == 0) { Diag.Log("combat: guest hit send skipped (empty key)"); return; }
        var seq = ++_guestHitSeq;
        try
        {
            using var ms = new MemoryStream(96);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(_appliedEpoch);
            WriteString(w, attackerKey);
            WriteString(w, targetKey);
            w.Write(damage);
            w.Write(seq);
            Broadcast(session, MsgHitFromPeer, ms.ToArray(), reliable: true, ChannelControl);
            Diag.Log($"combat: guest hit sent actor='{targetKey}' from='{attackerKey}' dmg={damage:F0} guestSeq={seq} epoch={_appliedEpoch}" +
                     (forced ? " forced=True" : ""));
        }
        catch (Exception ex) { Diag.Log("combat: guest hit send failed: " + Diag.Describe(ex)); }
    }

    // ---- forced peer hit (lab, first transport test) -----------------------------------------

    private static readonly string ForcedPeerHit = (Environment.GetEnvironmentVariable("SOSO_DEBUG_FORCE_PEER_HIT") ?? "").Trim();
    private static bool _forcedPeerHitSent;
    private static double _nextForcedPeerHit;

    /// <summary>Lab: send one labelled forced peer hit once the guest's fight has started. The
    /// caveat is carried in the RESULT line by qa-battle --forced-peer-hit. Never on by default.</summary>
    private static void ForcedPeerHitTick(double now)
    {
        if (_isHost || ForcedPeerHit.Length == 0 || _forcedPeerHitSent) return;
        if (now < _nextForcedPeerHit) return;
        _nextForcedPeerHit = now + 1.0;
        if (_appliedEpoch == 0) return;
        var controller = SafeController(_activeEncounter ?? FindEncounter());
        if (controller is null || !SafeBool(() => controller.FightStarted)) return;
        var attackerKey = "";
        try
        {
            if (LocalActorFor(_lastTurnActor) is PlayerCombatActor pc) attackerKey = "P:" + SafeCharacterId(pc);
        }
        catch { }
        if (attackerKey.Length == 0) { Diag.Log("combat: forced peer hit waiting: no local attacker key"); return; }
        _forcedPeerHitSent = true;
        Diag.Log($"combat: guest hit forced actor='{ForcedPeerHit}' from='{attackerKey}' dmg=1 forced=True epoch={_appliedEpoch}");
        SendPeerHit(attackerKey, ForcedPeerHit, 1f, forced: true);
    }

    private static void PrunePendingHits(double now)
    {
        if (PendingHits.Count == 0) return;
        List<string>? stale = null;
        foreach (var pair in PendingHits)
        {
            if (now - pair.Value.At > 2.0) (stale ??= new List<string>()).Add(pair.Key);
        }

        if (stale is null) return;
        for (var i = 0; i < stale.Count; i++) PendingHits.Remove(stale[i]);
    }

    // ---- peer: timing -----------------------------------------------------------------------

    private static void PeerTick()
    {
        // Nothing to poll: the encounter was applied and HP arrives as events.
    }

    internal static void SampleAndSendTiming(Session session, PlayerInputs inputs, double now)
    {
        if (session is null || !_observedActive || now < _nextTiming) return;
        _nextTiming = now + (1.0 / 30.0);

        try
        {
            var advance = SafeFloat(() => inputs.GetAdvanceTime());
            var rewind = SafeFloat(() => inputs.GetRewindTime());
            if (float.IsNaN(advance) || float.IsInfinity(advance)) advance = 0;
            if (float.IsNaN(rewind) || float.IsInfinity(rewind)) rewind = 0;
            advance = Mathf.Clamp(advance, 0f, 1f);
            rewind = Mathf.Clamp(rewind, 0f, 1f);

            var characterId = SafeLocalCharacterId();
            using var ms = new MemoryStream(48);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(CurrentEpoch());
            WriteString(w, characterId);
            w.Write(advance);
            w.Write(rewind);
            Broadcast(session, MsgCombatTiming, ms.ToArray(), reliable: false, ChannelControl);
        }
        catch (Exception ex)
        {
            Diag.Log("combat: timing send failed: " + Diag.Describe(ex));
        }
    }

    private static uint CurrentEpoch() => _isHost ? _localEpoch : _appliedEpoch;

    private static float SafeFloat(Func<float> read)
    {
        try { return read(); } catch { return 0f; }
    }

    private static string SafeLocalCharacterId()
    {
        try
        {
            var leader = Manager<PlayerPartyManager>.Instance?.Leader;
            return leader is null ? "" : leader.characterDefinitionId.characterId ?? "";
        }
        catch
        {
            return "";
        }
    }

    // ---- receive ----------------------------------------------------------------------------

    private static void OnEnvelope(Envelope envelope)
    {
        try
        {
            var payload = envelope.Payload;
            if (payload is null || payload.Length < 4) return;
            if (payload[0] != (byte)'S' || payload[1] != Session.ProtocolVersion) return;

            var type = payload[2];
            if (!Handles(type)) return;

            using var body = new MemoryStream(payload, 3, payload.Length - 3, writable: false);
            using var r = new BinaryReader(body, Encoding.UTF8);
            TryHandle(type, r, envelope.Peer);
        }
        catch (EndOfStreamException)
        {
            Diag.Log("encounter: truncated frame");
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: receive failed: " + Diag.Describe(ex));
        }
    }

    private static bool HostConnected(Session session)
    {
        for (var i = 0; i < session.Peers.Count; i++)
        {
            var peer = session.Peers[i];
            if (peer.Connected && peer.Index == 0) return true;
        }
        return false;
    }

    private static void SendStartRequest(Session session, Encounter encounter)
    {
        // Local-start: the guest must never ask the host to start an encounter; the host starts
        // its own independently.
        if (LocalStart)
        {
            if (!_startRequestSuppressed)
            {
                _startRequestSuppressed = true;
                Diag.Log("encounter: start request suppressed mode=local-start");
            }
            return;
        }
        // Experiment switch: let a guest start its own encounter locally without disturbing the
        // host (SOSO_NO_START_REQUEST=1).
        if (Environment.GetEnvironmentVariable("SOSO_NO_START_REQUEST") == "1")
        {
            if (!_startRequestSuppressed)
            {
                _startRequestSuppressed = true;
                Diag.Log("encounter: start request suppressed env=SOSO_NO_START_REQUEST");
            }
            return;
        }
        var now = Session.Now();
        if (now < _nextStartRequest) return;
        _nextStartRequest = now + 1.0;
        try
        {
            using var ms = new MemoryStream(128);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            WriteString(w, SafeName(encounter));
            var pos = SafePosition(encounter);
            w.Write(pos.x); w.Write(pos.y); w.Write(pos.z);
            Broadcast(session, MsgEncounterRequest, ms.ToArray(), reliable: true, ChannelControl);
            Diag.Log($"encounter: start request sent name='{SafeName(encounter)}' pos=({pos.x:F2},{pos.y:F2},{pos.z:F2})");
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: start request failed: " + Diag.Describe(ex));
        }
    }

    private static void HandleStartRequest(BinaryReader r, ulong fromPeer)
    {
        var name = ReadString(r);
        var position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        if (!_isHost)
        {
            Diag.Log("encounter: start request ignored (not host)");
            return;
        }

        var encounter = FindSceneEncounter(name, position);
        if (encounter is null)
        {
            Diag.Log($"encounter: start request: no scene encounter '{name}' at {position}");
            return;
        }

        if (SafeBool(() => encounter.IsRunning))
        {
            Diag.Log($"encounter: start request: '{name}' already running");
            return;
        }

        try
        {
            Diag.Log($"encounter: host starting on request name='{name}' from={fromPeer}");
            var initiator = SafeLeader();
            if (initiator is not null) encounter.InitiateEncounter(initiator);
            else encounter.InitiateEncounter();
            Diag.Log("encounter: host start on request returned");
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: host start on request failed: " + Diag.Describe(ex));
        }
    }

    private static bool IsFromAuthority(ulong peerId)
    {
        var session = _session;
        if (session is null) return false;
        // The host never accepts authoritative encounter traffic.
        if (session.Transport.IsOwner) return false;
        for (var i = 0; i < session.Peers.Count; i++)
        {
            var peer = session.Peers[i];
            if (peer.Id == peerId) return peer.Index == 0;
        }

        return false;
    }

    /// <summary>
    /// Applies one message body (after the 'S', version and type bytes). Exposed so the session
    /// dispatcher can route types 16..19 here; the transport subscription already does. This form
    /// trusts the caller's sender check.
    /// </summary>
    public static bool TryHandle(byte type, BinaryReader r) => TryHandle(type, r, 0);

    /// <summary>Same as <see cref="TryHandle(byte, BinaryReader)"/> but drops authoritative
    /// messages that did not come from player index 0 (the host). Use this from a session
    /// dispatcher that has the envelope's peer id; pass 0 when unknown.</summary>
    public static bool TryHandle(byte type, BinaryReader r, ulong fromPeer)
    {
        try
        {
            if (fromPeer != 0 &&
                (type is MsgEncounterStart or MsgEncounterEnd or MsgHpEvent) &&
                !IsFromAuthority(fromPeer))
            {
                Diag.Log($"encounter: ignored type={type} from non-authority peer={fromPeer}");
                return true;
            }

            switch (type)
            {
                case MsgEncounterStart: HandleStart(r); return true;
                case MsgEncounterEnd: HandleEnd(r); return true;
                case MsgHpEvent: HandleHpEvent(r); return true;
                case MsgCombatTiming: HandleCombatTiming(r); return true;
                case MsgEncounterRequest: HandleStartRequest(r, fromPeer); return true;
                case MsgTurn: HandleTurn(r); return true;
                case MsgHitFromPeer: HandleHitFromPeer(r); return true;
                default: return false;
            }
        }
        catch (EndOfStreamException)
        {
            Diag.Log($"encounter: truncated body type={type}");
        }
        catch (Exception ex)
        {
            Diag.Log($"encounter: handler {type} failed: " + Diag.Describe(ex));
        }

        return false;
    }

    private static void HandleStart(BinaryReader r)
    {
        var epoch = r.ReadUInt32();
        var name = ReadString(r);
        var position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        var initiatorId = ReadString(r);
        var participants = ReadStringList(r, 32);
        var turnOrder = ReadStringList(r, 32);
        var currentTurn = ReadString(r);

        if (_isHost)
        {
            Diag.Log($"encounter: ignored host-authored start epoch={epoch} (we are the authority)");
            return;
        }

        if (epoch == 0)
        {
            Diag.Log("encounter: rejected start with epoch=0");
            return;
        }

        // An intro-time snapshot has no participants and no turn order; applying it indexes an empty
        // list inside the game. Refuse it on arrival, before any game call or epoch bookkeeping.
        if (participants.Count == 0)
        {
            Diag.Log($"encounter: refused empty-participant snapshot epoch={epoch} name='{name}'");
            return;
        }

        if (!AppliedStarts.Add(epoch))
        {
            Diag.Log($"encounter: duplicate start ignored epoch={epoch}");
            return;
        }

        if (_appliedEpoch != 0 && _appliedEpoch != epoch && _observedActive)
        {
            Diag.Log($"encounter: start rejected epoch={epoch} (active epoch={_appliedEpoch})");
            return;
        }

        _appliedEpoch = epoch;
        _authorityEnding = false;
        _appliedName = name;
        _appliedPosition = position;
        LastHpSeq.Clear();
        LastHpValue.Clear();
        TimingByCharacter.Clear();

        Diag.Log($"encounter: start from host epoch={epoch} name='{name}' " +
                 $"participants=[{string.Join(",", participants)}] turnOrder=[{string.Join(",", turnOrder)}] " +
                 $"currentTurn='{currentTurn}' initiator='{initiatorId}' localParty=[{SafePartyIds()}]");

        // Cache the host start for local-start. A local encounter can end and restart on the guest
        // (real7), and the restarted one must keep the host epoch or the turn/HP sync is inert.
        _hostStartEpoch = epoch;
        _hostStartName = name;
        _hostStartPos = position;
        _hostStartInit = initiatorId;

        if (LocalStart)
        {
            // The host's start is bookkeeping only (epoch/name/turn order). The guest starts its
            // own encounter through the game's trigger once both co-op players are present; the
            // old apply path is what froze the fight at players=1.
            _localStartInit = initiatorId;
            Diag.Log($"encounter: local-start: host start epoch={epoch} recorded; guest owns its encounter start " +
                     $"(activeCoopPlayers={CoopActiveCount()} triggersClosed={_localStartStarted})");
            return;
        }

        ApplyStart(name, position, initiatorId);
    }

    // ---- host-authoritative turn ownership ---------------------------------------------------

    private static bool _startRequestSuppressed;
    private static string _lastTurnActor = "";
    private static string _lastTurnSent = "";
    private static double _nextTurnResend;

    /// <summary>Host: tell the peer whose turn it is whenever it changes (and again every 3 s, so a
    /// late joiner converges). Identity is the character id, never a pointer.</summary>
    private static void SendTurnIfChanged(Session session)
    {
        if (!_isHost || _localEpoch == 0) return;
        var controller = SafeController(_activeEncounter ?? FindEncounter());
        if (controller is null) return;
        CombatActor? turn = null;
        try { turn = controller.CurrentTurnMainActor; } catch { }
        var id = turn is null ? "" : ActorName(turn);
        var now = Session.Now();
        if (id == _lastTurnSent && now < _nextTurnResend) return;
        try
        {
            using var ms = new MemoryStream(64);
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(_localEpoch);
            WriteString(w, id);
            Broadcast(session, MsgTurn, ms.ToArray(), reliable: true, ChannelControl);
            _lastTurnSent = id;
            _nextTurnResend = now + 3.0;
            Diag.Log($"turn: send epoch={_localEpoch} actor='{id}'");
        }
        catch (Exception ex) { Diag.Log("turn: send failed: " + Diag.Describe(ex)); }
    }

    /// <summary>Guest: the host's turn can arrive before the controller exists (or the activator can
    /// silently do nothing), so the cached turn is re-applied on the tick whenever the local turn
    /// differs. A setter that only works if the message lands late is a timing trap.</summary>
    private static void ReapplyTurnIfNeeded()
    {
        if (_isHost || string.IsNullOrEmpty(_lastTurnActor)) return;
        if (_activatingTurn)
        {
            var guardNow = Session.Now();
            if (guardNow < _activationReleaseAt) return;
            _activatingTurn = false;
            Diag.Log($"turn: reapply resumed after activation guard (+{guardNow - _activationReleaseAt:F2}s past release)");
        }
        var controller = SafeController(_activeEncounter ?? FindEncounter());
        if (controller is null) return;
        var current = "";
        try { current = ActorName(controller.CurrentTurnMainActor); } catch { return; }
        if (current == _lastTurnActor)
        {
            // The setter can establish the turn before the fight is started. The activation that
            // enables the timed handler and arms the command menu only runs from the real turn
            // flow, so retry it once after FightStarted flips true (state B).
            TryActivateHeldTurn(controller);
            return;
        }
        var actor = LocalActorFor(_lastTurnActor);
        if (actor is null) return;
        try
        {
            Diag.Log($"turn: reapply cached actor='{_lastTurnActor}' (current='{current}')");
            controller.SetCurrentTurnMainActor(actor);
            Diag.Log($"turn: reapply done {TurnMachineState(controller)}");
        }
        catch (Exception ex) { Diag.Log("turn: reapply failed: " + Diag.Describe(ex)); }
    }

    /// <summary>Lab switch for state (B): after the fight starts, replay the real turn activation for
    /// a turn the setter established first. Off unless SOSO_DEBUG_TURNACT=1.</summary>
    private static readonly bool TurnAct = Environment.GetEnvironmentVariable("SOSO_DEBUG_TURNACT") == "1";
    private static string _turnActFor = "";

    private static void TryActivateHeldTurn(EncounterController controller)
    {
        if (!TurnAct || _isHost) return;
        if (string.IsNullOrEmpty(_lastTurnActor)) return;
        if (_turnActFor == _lastTurnActor) return;
        if (!SafeBool(() => controller.FightStarted)) return;
        var actor = LocalActorFor(_lastTurnActor);
        if (actor is null) return;
        _turnActFor = _lastTurnActor;
        object? h = null;
        try { if (actor is PlayerCombatActor pc) h = pc.timedAttackHandler; } catch { }
        Diag.Log($"turn: activate held actor='{_lastTurnActor}' enabledBefore={Prop(h, "inputEnabled")} {TurnMachineState(controller)}");
        try
        {
            controller.ActivatePlayerTurn(actor);
            Diag.Log($"turn: activate held ActivatePlayerTurn done enabledAfter={Prop(h, "inputEnabled")} {TurnMachineState(controller)}");
        }
        catch (Exception ex) { Diag.Log("turn: activate held ActivatePlayerTurn failed: " + Diag.Describe(ex)); }
        if (!AsBool(Prop(h, "inputEnabled")))
        {
            try
            {
                controller.OnPlayersTurn(actor);
                Diag.Log($"turn: activate held OnPlayersTurn done enabledAfter={Prop(h, "inputEnabled")} {TurnMachineState(controller)}");
            }
            catch (Exception ex) { Diag.Log("turn: activate held OnPlayersTurn failed: " + Diag.Describe(ex)); }
        }
    }

    /// <summary>Snapshot of the guest controller's turn machine, for the adoption replay.</summary>
    private static string TurnMachineState(EncounterController? c)
    {
        if (c is null) return "ctrl=null";
        string queue, flow, blocked, can, turn;
        try
        {
            var q = Prop(c, "combatTurnsQueue");
            queue = q is null ? "null" : $"n={AsInt(Prop(q, "Count"))}";
        }
        catch (Exception ex) { queue = "?" + ex.GetType().Name; }
        try { flow = Prop(c, "turnDoneFlow")?.ToString() ?? "null"; } catch (Exception ex) { flow = "?" + ex.GetType().Name; }
        try { blocked = Prop(c, "nextTurnBlocked")?.ToString() ?? "null"; } catch (Exception ex) { blocked = "?" + ex.GetType().Name; }
        try { can = c.CanDoNextTurn().ToString(); } catch (Exception ex) { can = "?" + ex.GetType().Name; }
        try { turn = ActorName(c.CurrentTurnMainActor); } catch (Exception ex) { turn = "?" + ex.GetType().Name; }
        return $"queue={queue} flow={flow} blocked={blocked} canNext={can} turn='{turn}'";
    }

    /// <summary>Guest: apply the host's turn by calling the controller's own transition with the
    /// local combat actor for that character. Reflection is not a detour (p1/a-2), and the game
    /// performs the state change itself.</summary>
    private static void HandleTurn(BinaryReader r)
    {
        if (_isHost) return;
        var epoch = r.ReadUInt32();
        var id = ReadString(r);
        if (!string.IsNullOrEmpty(id)) _lastTurnActor = id;
        if (epoch != 0 && _appliedEpoch != 0 && epoch != _appliedEpoch)
        {
            Diag.Log($"turn: ignored epoch={epoch} (applied={_appliedEpoch})");
            return;
        }
        if (_activatingTurn)
        {
            var guardNow = Session.Now();
            if (guardNow < _activationReleaseAt)
            {
                Diag.Log($"turn: recv actor='{id}' suppressed during activation guard (release in {_activationReleaseAt - guardNow:F2}s)");
                return;
            }
            _activatingTurn = false;
            Diag.Log("turn: recv apply resumed after activation guard");
        }
        var controller = SafeController(_activeEncounter ?? FindEncounter());
        if (controller is null) { Diag.Log($"turn: recv actor='{id}' but no controller yet"); return; }
        var current = "";
        try { current = ActorName(controller.CurrentTurnMainActor); } catch { }
        if (current == id)
        {
            Diag.Log($"turn: recv actor='{id}' already current");
            return;
        }
        var actor = LocalActorFor(id);
        if (actor is null)
        {
            Diag.Log($"turn: recv actor='{id}' but no local combat actor matches");
            return;
        }
        // Call the game's own transition, typed - no detour, no faked state. An adopted encounter
        // may never have run the host's post-init priming, so replay that order first, logging
        // each call's result and continuing past a failure to see which one is refused.
        Diag.Log($"turn: before apply actor='{id}' {TurnMachineState(controller)}");
        try
        {
            Diag.Log("turn: prime ResetFreeTurnModifiers");
            controller.ResetFreeTurnModifiers();
            Diag.Log($"turn: prime ResetFreeTurnModifiers done {TurnMachineState(controller)}");
        }
        catch (Exception ex) { Diag.Log("turn: prime ResetFreeTurnModifiers failed: " + Diag.Describe(ex)); }
        try
        {
            Diag.Log("turn: prime DoNextActorTurn");
            controller.DoNextActorTurn();
            Diag.Log($"turn: prime DoNextActorTurn done {TurnMachineState(controller)}");
        }
        catch (Exception ex) { Diag.Log("turn: prime DoNextActorTurn failed: " + Diag.Describe(ex)); }
        var took = false;
        try
        {
            Diag.Log($"turn: apply ActivatePlayerTurn actor='{id}' local='{ActorName(actor)}'");
            controller.ActivatePlayerTurn(actor);
            took = ActorName(controller.CurrentTurnMainActor) == id;
            Diag.Log($"turn: apply done ActivatePlayerTurn actor='{id}' took={took} {TurnMachineState(controller)}");
        }
        catch (Exception ex)
        {
            Diag.Log("turn: apply ActivatePlayerTurn failed: " + Diag.Describe(ex));
        }
        // ActivatePlayerTurn can return silently without changing the turn (observed
        // 17:44:27.288: it "succeeded" and left turn='' with an empty queue). The setter is what
        // actually sets the field, so apply it whenever the activator did not take.
        if (!took)
        {
            try
            {
                Diag.Log($"turn: fallback SetCurrentTurnMainActor actor='{id}' (activator took={took})");
                controller.SetCurrentTurnMainActor(actor);
                _lastTurnActor = id;
                Diag.Log($"turn: fallback SetCurrentTurnMainActor done {TurnMachineState(controller)}");
            }
            catch (Exception ex2) { Diag.Log("turn: fallback SetCurrentTurnMainActor failed: " + Diag.Describe(ex2)); }
            // The two entry points we have not tried: if either arms the command list (active rows
            // rising, canNext True, flow off EncounterTurnDoneFlow) that is the missing call.
            try
            {
                Diag.Log($"turn: try OnPlayersTurn actor='{id}' before {TurnMachineState(controller)}");
                controller.OnPlayersTurn(actor);
                Diag.Log($"turn: try OnPlayersTurn done after {TurnMachineState(controller)}");
            }
            catch (Exception ex3) { Diag.Log("turn: try OnPlayersTurn failed: " + Diag.Describe(ex3)); }
        }
        else _lastTurnActor = id;
    }

    /// <summary>The local combat actor whose name carries the host's character id (e.g. VALERE ->
    /// PlayableCharacter_Valere(Clone)).</summary>
    private static CombatActor? LocalActorFor(string characterId)
    {
        if (string.IsNullOrEmpty(characterId)) return null;
        try
        {
            var actors = FindEncounter()?.PlayerActors;
            if (actors is null) return null;
            for (var i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                if (actor is null) continue;
                var name = ActorName(actor);
                if (name.IndexOf(characterId, StringComparison.OrdinalIgnoreCase) >= 0) return actor;
            }
        }
        catch (Exception ex) { Diag.Log("turn: actor lookup failed: " + Diag.Describe(ex)); }
        return null;
    }

    private static void HandleEnd(BinaryReader r)    {
        var epoch = r.ReadUInt32();
        var reason = r.ReadByte();

        if (_isHost)
        {
            Diag.Log($"encounter: ignored host-authored end epoch={epoch}");
            return;
        }

        if (_appliedEpoch == 0)
        {
            Diag.Log($"encounter: end ignored epoch={epoch} (no applied encounter; local end already handled)");
            return;
        }

        if (epoch != _appliedEpoch)
        {
            Diag.Log($"encounter: stale end epoch={epoch} (active epoch={_appliedEpoch})");
            return;
        }

        if (!AppliedEnds.Add(epoch))
        {
            Diag.Log($"encounter: duplicate end ignored epoch={epoch}");
            return;
        }

        Diag.Log($"encounter: end from host epoch={epoch} reason={reason}");
        _authorityEnding = true;
        ApplyEnd(_appliedName, _appliedPosition);

        // If this machine never got into the encounter (apply failed), nothing will observe the
        // local end, so release the authority state here.
        if (!_observedActive)
        {
            _appliedEpoch = 0;
            _authorityEnding = false;
            _appliedName = "";
            LastHpSeq.Clear();
            LastHpValue.Clear();
            TimingByCharacter.Clear();
        }
    }

    /// <summary>Replays the last HP event that arrived before the local encounter existed, so a
    /// host hit from the seconds before the guest's contact is not lost to the mirror.</summary>
    private static void TryReplayPreEncounterHp()
    {
        if (_preEncounterHp is null && _preEncounterHit is null) return;
        if (_appliedEpoch == 0) return;
        var enc = _activeEncounter ?? FindEncounter();
        if (enc is null) return;
        Diag.Log("combat: replaying the queued pre-encounter hp event(s) at encounter start");
        ReplayPreEncounterHp();
    }

    /// <summary>The damage event first (so the mirror sees the hit), then the latest state
    /// snapshot. The two are kept separately because the snapshot stream overwrites the damage
    /// event's slot before the encounter starts (natural6: hit seq=22 lost behind snapshot seq=26).</summary>
    private static void ReplayPreEncounterHp()
    {
        var hit = _preEncounterHit;
        var state = _preEncounterHp;
        _preEncounterHit = null;
        _preEncounterHp = null;
        if (hit is not null)
        {
            Diag.Log($"combat: replaying pre-encounter damage event ({hit.Length} bytes)");
            ApplyHpPayload(hit);
        }
        if (state is not null && !ReferenceEquals(state, hit))
        {
            Diag.Log($"combat: replaying pre-encounter state event ({state.Length} bytes)");
            ApplyHpPayload(state);
        }
    }

    private static void ApplyHpPayload(byte[] body)
    {
        try
        {
            using var ms = new MemoryStream(body);
            using var rr = new BinaryReader(ms, Encoding.UTF8);
            HandleHpEvent(rr);
        }
        catch (Exception ex) { Diag.Log("combat: hp replay failed: " + Diag.Describe(ex)); }
    }

    private static bool HpPayloadHasDamage(byte[] body)
    {
        try
        {
            using var ms = new MemoryStream(body);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            r.ReadUInt32();
            r.ReadInt64();
            var count = r.ReadByte();
            if (count == 0 || count > 64) return false;
            for (var i = 0; i < count; i++)
            {
                r.ReadString();
                r.ReadInt32();
                r.ReadInt32();
                if (r.ReadSingle() > 0f) return true;
            }
        }
        catch { }
        return false;
    }

    private static void HandleHpEvent(BinaryReader r)
    {
        var epoch = r.ReadUInt32();
        var seq = r.ReadInt64();
        var count = r.ReadByte();

        if (_isHost)
        {
            Diag.Log($"combat: ignored host-authored hp event epoch={epoch}");
            return;
        }

        if (_appliedEpoch == 0 || epoch != _appliedEpoch)
        {
            Diag.Log($"combat: hp event ignored epoch={epoch} (active epoch={_appliedEpoch})");
            return;
        }

        if (seq <= 0 || count == 0 || count > 64)
        {
            Diag.Log($"combat: rejected hp event epoch={epoch} seq={seq} count={count}");
            return;
        }

        var encounter = _activeEncounter ?? FindEncounter();
        if (encounter is null)
        {
            try
            {
                if (r.BaseStream is MemoryStream ms)
                {
                    var payload = ms.ToArray();
                    _preEncounterHp = payload;
                    if (HpPayloadHasDamage(payload)) _preEncounterHit = payload;
                }
            }
            catch { }
            Diag.Log($"combat: hp event epoch={epoch} seq={seq} without a local encounter (queued for replay)");
            return;
        }

        // A queued pre-encounter event must be mirrored BEFORE the first in-encounter snapshot:
        // snapshots carry dmg=0, and once one applies its seq would make the queued damage stale.
        // (natural5: the host's hit seq=9 arrived before the guest's encounter; the snapshot seq=21
        // applied 18 ms before the old replay hook ran, so the damage line never appeared.)
        if (_preEncounterHp is not null || _preEncounterHit is not null)
        {
            Diag.Log($"combat: replaying queued pre-encounter hp event(s) before seq={seq}");
            ReplayPreEncounterHp();
        }

        for (var i = 0; i < count; i++)
        {
            var key = ReadString(r);
            var hp = r.ReadInt32();
            var maxHp = r.ReadInt32();
            var damage = r.ReadSingle();

            if (key.Length == 0 || maxHp <= 0 || hp < 0 || hp > maxHp)
            {
                Diag.Log($"combat: rejected hp entry actor='{key}' hp={hp}/{maxHp} seq={seq}");
                continue;
            }

            if (float.IsNaN(damage) || float.IsInfinity(damage) || damage < 0f)
            {
                Diag.Log($"combat: rejected damage actor='{key}' dmg={damage} seq={seq}");
                continue;
            }

            if (LastHpSeq.TryGetValue(key, out var lastSeq) && seq <= lastSeq)
            {
                Diag.Log($"combat: duplicate hp ignored actor='{key}' seq={seq} last={lastSeq}");
                continue;
            }

            // A periodic snapshot that only repeats the last value is not a new application: keep
            // the seq fresh but emit nothing, so one host hit produces exactly one mirrored line.
            if (damage == 0f && LastHpValue.TryGetValue(key, out var knownHp) && knownHp == hp)
            {
                LastHpSeq[key] = seq;
                continue;
            }

            if (!TryResolveTarget(encounter, key, out var target) || target is null)
            {
                Diag.Log($"combat: hp for unknown actor='{key}' seq={seq}");
                continue;
            }

            LastHpSeq[key] = seq;
            LastHpValue[key] = hp;

            try
            {
                target.SetCurrentHP(hp);
                try { target.UpdateHPStatus(); } catch { }
                Diag.Log($"combat: hp actor='{key}' hp={hp}/{maxHp} dmg={damage:F0} seq={seq} (authority)");
                if (hp == 0) MirrorDeath(target, key);
            }
            catch (Exception ex)
            {
                Diag.Log($"combat: hp apply failed actor='{key}': " + Diag.Describe(ex));
            }
        }
    }

    // ---- peer -> host damage ----------------------------------------------------------------

    private static readonly HashSet<string> PeerHitsSeen = new();

    /// <summary>Host: a peer hit is an intent, never HP. Validate the epoch and both stable actor
    /// keys, dedupe on (epoch, attackerKey, guestSeq), then apply through the host's own HitHP path
    /// (whose existing patch broadcasts the ordinary HP event) or, if that path is unusable, write
    /// the HP and broadcast the same ordinary event with the host's authoritative seq.</summary>
    private static void HandleHitFromPeer(BinaryReader r)
    {
        var epoch = r.ReadUInt32();
        var attackerKey = ReadString(r);
        var targetKey = ReadString(r);
        var damage = r.ReadSingle();
        var guestSeq = r.ReadInt64();

        if (!_isHost)
        {
            Diag.Log($"combat: peer hit ignored (not host) actor='{targetKey}' guestSeq={guestSeq}");
            return;
        }
        if (_localEpoch == 0 || epoch != _localEpoch)
        {
            Diag.Log($"combat: peer hit dropped stale epoch={epoch} (active={_localEpoch}) actor='{targetKey}' seq={guestSeq}");
            return;
        }
        if (attackerKey.Length == 0 || targetKey.Length == 0 || guestSeq <= 0)
        {
            Diag.Log($"combat: peer hit dropped malformed attacker='{attackerKey}' target='{targetKey}' seq={guestSeq}");
            return;
        }
        if (float.IsNaN(damage) || float.IsInfinity(damage) || damage < 0f || damage > 9999f)
        {
            Diag.Log($"combat: peer hit dropped invalid damage={damage} actor='{targetKey}' seq={guestSeq}");
            return;
        }
        var dedupe = $"{epoch}|{attackerKey}|{guestSeq}";
        if (!PeerHitsSeen.Add(dedupe))
        {
            Diag.Log($"combat: peer hit duplicate ignored attacker='{attackerKey}' seq={guestSeq}");
            return;
        }
        if (PeerHitsSeen.Count > 2048) PeerHitsSeen.Clear(); // bounded; epoch restart clears it too

        var encounter = _activeEncounter ?? FindEncounter();
        if (encounter is null)
        {
            Diag.Log($"combat: peer hit dropped no local encounter actor='{targetKey}' seq={guestSeq}");
            return;
        }
        if (!TryResolveTarget(encounter, attackerKey, out var attackerTarget) || attackerTarget is null)
        {
            Diag.Log($"combat: peer hit dropped unknown attacker='{attackerKey}' seq={guestSeq}");
            return;
        }
        if (!TryResolveTarget(encounter, targetKey, out var target) || target is null)
        {
            Diag.Log($"combat: peer hit dropped unknown target='{targetKey}' seq={guestSeq}");
            return;
        }

        var dmg = (int)Math.Round(damage);
        var beforeHp = SafeHp(target);
        var maxHp = SafeMaxHp(target);
        Diag.Log($"combat: peer hit received actor='{targetKey}' from='{attackerKey}' dmg={damage:F0} guestSeq={guestSeq} hp={beforeHp}/{maxHp} epoch={epoch}");

        // The host's own damage path. A landed host attack calls HitHP; the existing patch on it
        // (BeginHit/EndHit) broadcasts the ordinary HP event with the host's seq, so the guest's
        // apply path is reused unchanged. Calling HitHP through the base interop type can bypass
        // the derived override's patch (observed on the forced hit), so if the seq did not move we
        // broadcast the same ordinary HP event ourselves.
        var seqBefore = _seq;
        var hitApplied = false;
        try
        {
            var hd = new HitData
            {
                damage = dmg,
                target = target,
                attacker = attackerTarget.owner,
                showNumber = true,
                targetCanDie = true,
            };
            target.HitHP(hd);
            hitApplied = true;
        }
        catch (Exception ex) { Diag.Log("combat: peer hit HitHP failed: " + Diag.Describe(ex)); }

        var afterHp = SafeHp(target);
        if (afterHp != beforeHp)
        {
            if (_seq == seqBefore)
            {
                BroadcastHpEvent(targetKey, afterHp, maxHp, dmg, "peer hit self-broadcast");
                Diag.Log($"combat: host-applied peer hit actor='{targetKey}' path=HitHP broadcast=self dmg={dmg} hp={afterHp}/{maxHp} seq={_seq} guestSeq={guestSeq}");
            }
            else
            {
                Diag.Log($"combat: host-applied peer hit actor='{targetKey}' path=HitHP broadcast=patch dmg={dmg} hp={afterHp}/{maxHp} seq={_seq} guestSeq={guestSeq}");
            }
            return;
        }

        // Fallback: write the host-authoritative HP and broadcast the ordinary HP event. HitHP can
        // legitimately leave HP unchanged (shield/block); the design says use the fallback then.
        var newHp = Math.Max(0, Math.Min(maxHp, beforeHp - dmg));
        if (beforeHp < 0 || maxHp <= 0)
        {
            Diag.Log($"combat: peer hit dropped unreadable hp actor='{targetKey}' hp={beforeHp}/{maxHp} seq={guestSeq}");
            return;
        }
        try
        {
            target.SetCurrentHP(newHp);
            try { target.UpdateHPStatus(); } catch { }
            BroadcastHpEvent(targetKey, newHp, maxHp, dmg, "peer hit fallback");
            Diag.Log($"combat: host-applied peer hit (fallback path) actor='{targetKey}' dmg={dmg} hp={newHp}/{maxHp} seq={_seq} guestSeq={guestSeq} hitPath={(hitApplied ? "no-hp-change" : "unusable")}");
        }
        catch (Exception ex)
        {
            Diag.Log("combat: host-applied peer hit failed: " + Diag.Describe(ex));
        }
    }

    /// <summary>Host: advance the authoritative seq and broadcast the ordinary HP event. The
    /// guest's existing HandleHpEvent applies it unchanged.</summary>
    private static void BroadcastHpEvent(string key, int hp, int maxHp, float damage, string why)
    {
        var session = _session;
        if (session is null) { Diag.Log($"combat: hp broadcast skipped ({why}) no session"); return; }
        _seq++;
        LastHpValue[key] = hp;
        using var ms = new MemoryStream(96);
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(_localEpoch);
        w.Write(_seq);
        w.Write((byte)1);
        WriteString(w, key);
        w.Write(hp);
        w.Write(maxHp);
        w.Write(damage);
        Broadcast(session, MsgHpEvent, ms.ToArray(), reliable: true, ChannelControl);
        Diag.Log($"combat: hp broadcast actor='{key}' hp={hp}/{maxHp} dmg={damage:F0} seq={_seq} epoch={_localEpoch} ({why})");
    }

    private static void HandleCombatTiming(BinaryReader r)
    {
        var epoch = r.ReadUInt32();
        var characterId = ReadString(r);
        var advance = r.ReadSingle();
        var rewind = r.ReadSingle();

        if (float.IsNaN(advance) || float.IsInfinity(advance) ||
            float.IsNaN(rewind) || float.IsInfinity(rewind))
        {
            Diag.Log($"combat: rejected non-finite timing from '{characterId}'");
            return;
        }

        if (characterId.Length == 0) return;

        if (_isHost)
        {
            if (_localEpoch == 0 || epoch != _localEpoch) return;
        }
        else if (_appliedEpoch != 0 && epoch != _appliedEpoch)
        {
            return;
        }

        TimingByCharacter[characterId] = new TimingSample
        {
            Advance = Mathf.Clamp(advance, 0f, 1f),
            Rewind = Mathf.Clamp(rewind, 0f, 1f),
            At = Session.Now(),
        };
    }

    private static void MirrorDeath(CombatTarget target, string key)
    {
        try
        {
            var owner = target is null ? null : target.owner;
            if (owner is null || owner.Dead) return;
            // Enemy deaths drive the encounter's end conditions; player deaths have auto-resurrect
            // and countdown flows that the host owns, so only mirror enemy deaths here.
            if (owner.TryCast<EnemyCombatActor>() is null) return;
            owner.Die();
            Diag.Log($"combat: mirrored death actor='{key}'");
        }
        catch (Exception ex)
        {
            Diag.Log($"combat: mirror death failed: " + Diag.Describe(ex));
        }
    }

    // ---- apply on a peer --------------------------------------------------------------------

    private static bool ApplyStart(string name, Vector3 position, string initiatorId)
    {
        try
        {
            var encounter = FindSceneEncounter(name, position);
            if (encounter is null)
            {
                // The peer can receive the start before its own level has finished loading
                // (observed: start at 03.407, guest scene loaded at 04.135). Hold it and retry.
                HoldPendingStart(name, position, initiatorId);
                Diag.Log($"encounter: apply pending: no scene encounter matches name='{name}' at {position} scene='{ActiveSceneName()}'");
                return false;
            }

            // A valid attempt needs the peer's body to exist locally. Before the level finishes
            // loading the party is empty and DoPreInitialization dereferences a null actor.
            string party;
            try { party = SafePartyIds(); } catch { party = ""; }
            Diag.Log($"encounter: apply attempt name='{name}' scene='{ActiveSceneName()}' localParty=[{party}]");
            if (string.IsNullOrWhiteSpace(party))
            {
                HoldPendingStart(name, position, initiatorId);
                Diag.Log("encounter: apply waiting: no local party character yet (will retry)");
                return false;
            }

            if (SafeBool(() => encounter.IsRunning))
            {
                // A local contact started this fight a moment before the host's snapshot arrived.
                // The host epoch wins; adopt the running encounter instead of dropping the start.
                // The one-player apply is the flake that ate two runs: fightStarted never flips,
                // the timed handler is never enabled and the guest cannot attack. Do not adopt it.
                var adoptPlayers = EncounterPlayersCount();
                var adoptActive = CoopActiveCount();
                var adoptFight = SafeBool(() => SafeController(encounter)?.FightStarted == true);
                Diag.Log($"encounter: apply gate (local running) name='{name}' players={adoptPlayers} activeCoopPlayers={adoptActive} fightStarted={adoptFight} (need players>=2 or activeCoop>=2)");
                if (!PlayerSetReady(adoptPlayers, adoptActive))
                {
                    if (_pendingStartUntil == 0) HoldPendingStart(name, position, initiatorId);
                    Diag.Log($"encounter: apply waiting: local encounter players={adoptPlayers} activeCoopPlayers={adoptActive} (<2); not adopting a fight that cannot start");
                    return false;
                }
                _activeEncounter = encounter;
                Diag.Log($"encounter: apply adopted running local encounter name='{name}' players={adoptPlayers} fightStarted={adoptFight}");
                Diag.Log($"encounter: apply done '{name}' adopted=True running=True epoch=_appliedEpoch players={adoptPlayers} fightStarted={adoptFight}");
                return true;
            }

            // The encounter snapshots its player set during DoPreInitialization (AssignPlayersSlots /
            // InitializeUI). Applying while only one co-op player is active freezes players=1, so
            // FightStarted never flips. Wait for the guest's slot to join BEFORE pre-initializing.
            var activeBefore = CoopActiveCount();
            Diag.Log($"encounter: apply gate (pre-init) name='{name}' activeCoopPlayers={activeBefore} (need >=2 before DoPreInitialization)");
            if (activeBefore < 2)
            {
                if (_pendingStartUntil == 0) HoldPendingStart(name, position, initiatorId);
                Diag.Log($"encounter: apply waiting: activeCoopPlayers={activeBefore} (<2; guest slot not joined yet, pre-init would snapshot one player); will retry");
                return false;
            }

            // Attempt 1: withhold the peer's co-op slot across DoPreInitialization so the encounter
            // snapshots players=1 (real12's condition), then re-attach it during the intro.
            RemoteSlots.RemoteWithhold held = default;
            if (_withholdNextPreInit)
            {
                _withholdNextPreInit = false;
                held = RemoteSlots.WithholdRemoteSlot();
                if (held.Valid)
                {
                    _remoteWithhold = held;
                    _restoreRemoteAt = Session.Now() + 1.0;
                }
                Diag.Log($"encounter: local-start preinit players={EncounterPlayersCount()} " +
                         $"activeCoopPlayers={CoopActiveCount()} withheldRemote={held.Valid} restoreIn=1.0s");
            }

            if (!SafeBool(() => encounter.PreInitializationDone))
            {
                Diag.Log("encounter: apply step DoPreInitialization");
                encounter.DoPreInitialization();
                Diag.Log("encounter: apply step DoPreInitialization done");
            }

            try
        {
            Diag.Log($"encounter: apply context name='{name}' localParty=[{SafePartyIds()}] {SafePlayersSummary()}");
        }
        catch (Exception ex) { Diag.Log("encounter: apply context failed: " + Diag.Describe(ex)); }

        // Hard gate: an encounter applied while the player set is still 1 never starts the fight
        // (fightStarted stays False for the whole run, ActivatePlayerTurn NREs, the timed handler
        // stays disabled). Wait for the guest character to join the encounter, then apply.
        var applyPlayers = EncounterPlayersCount();
        var applyActive = CoopActiveCount();
        var applyFight = SafeBool(() => SafeController(encounter)?.FightStarted == true);
        Diag.Log($"encounter: apply gate name='{name}' players={applyPlayers} activeCoopPlayers={applyActive} fightStarted={applyFight} (need players>=2 after pre-init)");
        if (held.Valid)
        {
            // Intentional one-player pre-init for the natural-turn experiment; the peer is restored
            // during the intro. Do not apply the >=2 gate here.
            Diag.Log($"encounter: local-start preinit players={applyPlayers} (intentionally 1; peer restore scheduled during intro)");
        }
        else if (applyPlayers < 2)
        {
            if (_pendingStartUntil == 0) HoldPendingStart(name, position, initiatorId);
            Diag.Log($"encounter: apply waiting: encounter players={applyPlayers} (<2 after pre-init despite activeCoopPlayers={applyActive}); will retry");
            return false;
        }

        var initiator = FindInitiator(initiatorId);
            if (initiator is null)
            {
                HoldPendingStart(name, position, initiatorId);
                Diag.Log("encounter: apply waiting: no local party character to initiate with (will retry)");
                return false;
            }

            Diag.Log($"encounter: applying '{SafeName(encounter)}' initiator='{SafeCharacterId(initiator)}' " +
                     $"startedByHost='{initiatorId}'");
            Diag.Log("encounter: apply step InitiateEncounter");
            encounter.InitiateEncounter(initiator);
            Diag.Log("encounter: apply step InitiateEncounter done");
            _activeEncounter = encounter;
            var donePlayers = EncounterPlayersCount();
            var doneActive = CoopActiveCount();
            var doneFight = SafeBool(() => SafeController(encounter)?.FightStarted == true);
            Diag.Log($"encounter: apply done '{SafeName(encounter)}' running={SafeBool(() => encounter.IsRunning)} " +
                     $"{SafePlayersSummary()} players={donePlayers} activeCoopPlayers={doneActive} fightStarted={doneFight}");
            return true;
        }
        catch (Exception ex)
        {
            // Keep the pending item: a fault during a half-loaded scene is not a decision to drop
            // the start. The tick will try again until the deadline.
            HoldPendingStart(name, position, initiatorId);
            Diag.Log("encounter: apply start failed: " + Diag.Describe(ex) + " (will retry)");
            return false;
        }
    }

    private static void HoldPendingStart(string name, Vector3 position, string initiatorId)
    {
        _pendingStartName = name;
        _pendingStartPos = position;
        _pendingStartInit = initiatorId;
        _pendingStartUntil = Session.Now() + 60.0;
    }

    private static string ActiveSceneName()
    {
        try { return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? ""; }
        catch { return ""; }
    }

    /// <summary>Guest is in a real level (not the title and not the load transition).</summary>
    private static bool IsGameplayScene()
    {
        try
        {
            var n = ActiveSceneName();
            return !string.IsNullOrEmpty(n) && !SaveWire.IsTitleScene(n) &&
                   !string.Equals(n, "Empty", StringComparison.Ordinal) &&
                   !string.Equals(n, "InitialScene", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static void ApplyEnd(string name, Vector3 position)
    {
        try
        {
            var encounter = FindSceneEncounter(name, position);
            if (encounter is null)
            {
                Diag.Log("encounter: apply end: no scene encounter (already cleaned up)");
                return;
            }

            if (SafeBool(() => encounter.EncounterDone))
            {
                Diag.Log("encounter: apply end: already done locally");
                return;
            }

            encounter.SetEncounterDone();
            Diag.Log($"encounter: apply end done '{SafeName(encounter)}'");
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: apply end failed: " + Diag.Describe(ex));
        }
    }

    private static Encounter? FindSceneEncounter(string name, Vector3 position)
    {
        try
        {
            // includeInactive: an encounter trigger can be disabled until its intro is armed.
            var all = UnityEngine.Object.FindObjectsOfType<Encounter>(true);

            Encounter? best = null;
            var bestScore = float.MaxValue;
            for (var i = 0; i < all.Length; i++)
            {
                var candidate = all[i];
                if (candidate is null) continue;
                float distance;
                try { distance = (candidate.transform.position - position).sqrMagnitude; }
                catch { distance = float.MaxValue; }
                var namePenalty = SafeName(candidate) == name ? 0f : 1_000_000f;
                var score = namePenalty + distance;
                if (score >= bestScore) continue;
                bestScore = score;
                best = candidate;
            }

            // Without a name match, only accept something genuinely close: one map can hold many
            // encounters and starting a random one would be worse than doing nothing.
            if (best is not null && bestScore >= 1_000_000f && bestScore - 1_000_000f > 25f) return null;
            return best;
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: scene lookup failed: " + Diag.Describe(ex));
            return null;
        }
    }

    /// <summary>Per-member detail for the apply retry: the party list the plugin reads, each
    /// character and whether it already has a CombatActor. A guest that has just applied a save
    /// has the party list late, so this shows exactly what is missing on each attempt.</summary>
    private static string PartyDetail()
    {
        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            if (ppm is null) return "ppm=null";
            var chars = ppm.CurrentPartyCharacters;
            if (chars is null) return "chars=null";
            var parts = new List<string>();
            for (var i = 0; i < chars.Count; i++)
            {
                var c = chars[i];
                if (c is null) { parts.Add("null"); continue; }
                var id = SafeCharacterId(c);
                var actor = "?";
                try
                {
                    var p = c.GetType().GetProperty("CombatActor") ?? c.GetType().GetProperty("combatActor");
                    actor = p is null ? "noProp" : (p.GetValue(c) is null ? "null" : "yes");
                }
                catch { }
                parts.Add($"{id}(actor={actor})");
            }
            return $"n={chars.Count}[{string.Join(";", parts)}]";
        }
        catch (Exception ex) { return "?" + ex.GetType().Name; }
    }

    private static string SafePartyIds()
    {
        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            var chars = ppm?.CurrentPartyCharacters;
            if (chars is null) return "";
            var ids = new List<string>();
            for (var i = 0; i < chars.Count; i++)
            {
                var c = chars[i];
                if (c is null) continue;
                ids.Add(SafeCharacterId(c));
            }
            return string.Join(",", ids);
        }
        catch (Exception ex) { return "?" + Diag.Describe(ex); }
    }

    private static PlayerPartyCharacter? FindInitiator(string characterId)
    {
        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            var chars = ppm?.CurrentPartyCharacters;
            if (chars is not null)
            {
                for (var i = 0; i < chars.Count; i++)
                {
                    var candidate = chars[i];
                    if (candidate is null) continue;
                    var id = SafeCharacterId(candidate);
                    if (id == characterId) return candidate;
                }
            }

            return ppm?.Leader;
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: initiator lookup failed: " + Diag.Describe(ex));
            return null;
        }
    }

    // ---- turn ownership / timing overrides --------------------------------------------------

    private static PlayerCombatActor? ActorForInputs(PlayerInputs inputs)
    {
        try
        {
            var encounter = FindEncounter();
            var actors = encounter?.PlayerActors;
            if (actors is null) return null;
            for (var i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                if (actor is null) continue;
                var actorInputs = actor.PlayerInputs;
                if (actorInputs is not null && actorInputs.Pointer == inputs.Pointer) return actor;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("combat: actor lookup failed: " + Diag.Describe(ex));
        }

        return null;
    }

    /// <summary>Only the character whose turn it is may feed combat input; an actor's own timed
    /// attack/block input phase always passes (blocks happen on the enemy's turn).</summary>
    internal static bool MayAct(PlayerInputs inputs)
    {
        try
        {
            var actor = ActorForInputs(inputs);
            if (actor is null) return true;

            if (InTimingInputPhase(actor)) return true;

            var controller = SafeController(actor.CurrentEncounter);
            if (controller is null) return true;
            var turn = controller.CurrentTurnMainActor;
            if (turn is null) return true;
            return turn.Pointer == actor.Pointer;
        }
        catch
        {
            return true;
        }
    }

    private static bool InTimingInputPhase(PlayerCombatActor actor)
    {
        try
        {
            if (actor.timedBlockHandler is not null && actor.timedBlockHandler.IsInputPhaseStarted()) return true;
        }
        catch { }

        try
        {
            if (actor.timedAttackHandler is not null && actor.timedAttackHandler.IsInputPhaseStarted()) return true;
        }
        catch { }

        return false;
    }

    private static void LogAxisQuery(string kind)
    {
        if ((!TimedDebug && !TimedHook) || (!_timedAttackOpen && !_timedBlockOpen)) return;
        var now = Session.Now();
        if (now < _nextAxisLog) return;
        _nextAxisLog = now + 0.2;
        Diag.Log($"timing: axis {kind} queried during window t={now:F2}");
    }

    internal static float AdvanceTimeFor(PlayerInputs inputs)
    {
        try
        {
            LogAxisQuery("advance");
            // The timed window's axis input is AdvanceTime; drive it only in the press window.
            if (TimedDebug && (_timedAttackOpen || _timedBlockOpen)) return IsPressWindowNow() ? 1f : 0f;
            if (!MayAct(inputs))
            {
                LogTurnGate(inputs);
                return 0f;
            }

            var characterId = CharacterForInputs(inputs);
            if (characterId.Length != 0 &&
                TimingByCharacter.TryGetValue(characterId, out var sample) &&
                Session.Now() - sample.At < 0.5)
            {
                return Mathf.Clamp(sample.Advance, 0f, 1f);
            }

            return (InputSync.Buttons & InputSync.Interact) != 0 ? 1f : 0f;
        }
        catch
        {
            return 0f;
        }
    }

    internal static float RewindTimeFor(PlayerInputs inputs)
    {
        try
        {
            LogAxisQuery("rewind");
            if (!MayAct(inputs))
            {
                LogTurnGate(inputs);
                return 0f;
            }

            var characterId = CharacterForInputs(inputs);
            if (characterId.Length != 0 &&
                TimingByCharacter.TryGetValue(characterId, out var sample) &&
                Session.Now() - sample.At < 0.5)
            {
                return Mathf.Clamp(sample.Rewind, 0f, 1f);
            }

            return (InputSync.Buttons & InputSync.Cancel) != 0 ? 1f : 0f;
        }
        catch
        {
            return 0f;
        }
    }

    private static string CharacterForInputs(PlayerInputs inputs)
    {
        try
        {
            var actor = ActorForInputs(inputs);
            return actor is null ? "" : actor.characterDefinitionId.characterId ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static void LogTurnGate(PlayerInputs inputs)
    {
        try
        {
            var id = CharacterForInputs(inputs);
            if (id.Length == 0) id = "?";
            var now = Session.Now();
            if (TurnGateLogged.TryGetValue(id, out var last) && now - last < 2.0) return;
            TurnGateLogged[id] = now;
            Diag.Log($"combat: turn gate blocked char='{id}' (not the current turn)");
        }
        catch
        {
            // logging must never break input
        }
    }

    // ---- participant / turn-order helpers ---------------------------------------------------

    private static List<string> BuildParticipants(Encounter encounter)
    {
        var parts = new List<string>();
        try
        {
            var players = encounter.PlayerActors;
            for (var i = 0; i < players.Count; i++)
            {
                var id = SafeCharacterId(players[i]);
                if (id.Length != 0) parts.Add("P:" + id);
            }

            var enemies = encounter.EnemyActors;
            for (var i = 0; i < enemies.Count; i++) parts.Add(EnemyKey(encounter, enemies[i]));
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: participant list failed: " + Diag.Describe(ex));
        }

        return parts;
    }

    private static List<string> BuildTurnOrder(Encounter encounter)
    {
        var order = new List<string>();
        try
        {
            // SortedPlayerActors is the game's own speed sort for the party; enemies keep the
            // encounter's slot order. The host's list is what peers log, so the order is defined.
            var players = encounter.SortedPlayerActors;
            for (var i = 0; i < players.Count; i++)
            {
                var id = SafeCharacterId(players[i]);
                if (id.Length != 0) order.Add("P:" + id);
            }

            var enemies = encounter.EnemyActors;
            for (var i = 0; i < enemies.Count; i++) order.Add(EnemyKey(encounter, enemies[i]));
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: turn order failed: " + Diag.Describe(ex));
        }

        return order;
    }

    private static void WriteStringList(BinaryWriter w, List<string> values)
    {
        var count = Math.Min(values.Count, 32);
        w.Write((byte)count);
        for (var i = 0; i < count; i++) WriteString(w, values[i]);
    }

    private static string CurrentTurnKey(EncounterController? controller)
    {
        try
        {
            var turn = controller?.CurrentTurnMainActor;
            if (turn is null) return "";
            var player = turn.TryCast<PlayerCombatActor>();
            if (player is not null) return "P:" + SafeCharacterId(player);
            var enemy = turn.TryCast<EnemyCombatActor>();
            if (enemy is not null)
            {
                var encounter = turn.CurrentEncounter;
                if (encounter is not null) return EnemyKey(encounter, enemy);
                return "E:?:";
            }
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: current turn read failed: " + Diag.Describe(ex));
        }

        return "";
    }

    // ---- target keys ------------------------------------------------------------------------

    private static string KeyForTarget(Encounter encounter, CombatTarget? target)
    {
        try
        {
            if (target is null) return "";
            var owner = target.owner;
            if (owner is null) return "";
            var player = owner.TryCast<PlayerCombatActor>();
            if (player is not null) return "P:" + SafeCharacterId(player);
            var enemy = owner.TryCast<EnemyCombatActor>();
            if (enemy is not null) return EnemyKey(encounter, enemy);
        }
        catch (Exception ex)
        {
            Diag.Log("combat: target key failed: " + Diag.Describe(ex));
        }

        return "";
    }

    private static string EnemyKey(Encounter encounter, EnemyCombatActor? actor)
    {
        if (actor is null) return "";
        try
        {
            var index = -1;
            var enemies = encounter.EnemyActors;
            if (enemies is not null)
            {
                for (var i = 0; i < enemies.Count; i++)
                {
                    if (enemies[i] is not null && enemies[i].Pointer == actor.Pointer)
                    {
                        index = i;
                        break;
                    }
                }
            }

            return $"E:{index}:{SafeEnemyName(actor)}";
        }
        catch
        {
            return $"E:-1:{SafeObjectName(actor)}";
        }
    }

    private static bool TryResolveTarget(Encounter encounter, string key, out CombatTarget? target)
    {
        target = null;
        try
        {
            if (key.StartsWith("P:", StringComparison.Ordinal))
            {
                var wanted = key.Substring(2);
                var players = encounter.PlayerActors;
                for (var i = 0; i < players.Count; i++)
                {
                    var actor = players[i];
                    if (actor is null) continue;
                    if (SafeCharacterId(actor) != wanted) continue;
                    target = actor.CombatTarget;
                    return target is not null;
                }

                return false;
            }

            if (key.StartsWith("E:", StringComparison.Ordinal))
            {
                var rest = key.Substring(2);
                var split = rest.IndexOf(':');
                var wantedName = split >= 0 ? rest.Substring(split + 1) : rest;
                var index = -1;
                if (split > 0) int.TryParse(rest.Substring(0, split), out index);

                var enemies = encounter.EnemyActors;
                if (enemies is not null)
                {
                    if (index >= 0 && index < enemies.Count && enemies[index] is not null &&
                        (wantedName.Length == 0 || SafeEnemyName(enemies[index]) == wantedName))
                    {
                        target = enemies[index].CombatTarget;
                        return target is not null;
                    }

                    for (var i = 0; i < enemies.Count; i++)
                    {
                        var actor = enemies[i];
                        if (actor is null) continue;
                        if (wantedName.Length != 0 && SafeEnemyName(actor) != wantedName) continue;
                        target = actor.CombatTarget;
                        return target is not null;
                    }
                }

                return false;
            }
        }
        catch (Exception ex)
        {
            Diag.Log($"combat: resolve '{key}' failed: " + Diag.Describe(ex));
        }

        return false;
    }

    private static List<CombatTarget> SafeAllTargets(Encounter encounter)
    {
        var result = new List<CombatTarget>();
        try
        {
            var targets = encounter.AllTargets;
            if (targets is null) return result;
            for (var i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                if (target is not null) result.Add(target);
            }
        }
        catch (Exception ex)
        {
            Diag.Log("combat: target list failed: " + Diag.Describe(ex));
        }

        return result;
    }

    private static int SafeHp(CombatTarget target)
    {
        try
        {
            return target.GetCurrentHP();
        }
        catch
        {
            return -1;
        }
    }

    private static int SafeMaxHp(CombatTarget target)
    {
        try
        {
            return target.GetMaxHP();
        }
        catch
        {
            return 0;
        }
    }

    private static bool OwnerDead(CombatTarget target)
    {
        try
        {
            var owner = target.owner;
            return owner is not null && owner.Dead;
        }
        catch
        {
            return false;
        }
    }

    // ---- small safe helpers -----------------------------------------------------------------

    private static string SafeCharacterId(PlayerCombatActor? actor)
    {
        try
        {
            return actor is null ? "" : actor.characterDefinitionId.characterId ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string SafeCharacterId(PlayerPartyCharacter? character)
    {
        try
        {
            return character is null ? "" : character.characterDefinitionId.characterId ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string SafeEnemyName(EnemyCombatActor? actor)
    {
        try
        {
            var data = actor?.enemyData;
            if (data is not null)
            {
                var loc = data.nameLocalizationId;
                if (!string.IsNullOrEmpty(loc.locId)) return loc.locId!;
            }
        }
        catch { }

        return SafeObjectName(actor);
    }

    private static string SafeObjectName(UnityEngine.Object? obj)
    {
        try
        {
            return obj is null ? "" : obj.name ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string SafeName(Encounter? encounter) => SafeObjectName(encounter);

    private static Vector3 SafePosition(Encounter encounter)
    {
        try
        {
            return encounter.transform.position;
        }
        catch
        {
            return Vector3.zero;
        }
    }

    private static bool SafeBool(Func<bool> read)
    {
        try { return read(); } catch { return false; }
    }

    /// <summary>EncounterPlayersManager.allPlayers.Count (-1 when the manager is not up yet).
    /// This is the player set the fight is built around: 1 means only one local player was in the
    /// encounter and fightStarted will never flip on an adopted encounter.</summary>
    private static int LocalPartyCount()
    {
        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            return ppm?.CurrentPartyCharacters?.Count ?? -1;
        }
        catch { return -1; }
    }

    private static int EncounterPlayersCount()
    {
        try
        {
            var epm = Manager<EncounterPlayersManager>.Instance;
            if (epm is null) return -1;
            return epm.allPlayers?.Count ?? -1;
        }
        catch { return -1; }
    }

    /// <summary>Joined (active) local co-op players (SinglePlayerPlusManager.allActivePlayers).
    /// allPlayers is the party slot list (3 = ZALE/VALERE/GARL), so it is NOT the human count; the
    /// remote slot turns active on Join (`coop: slot joined index=1`). The encounter snapshots this
    /// set during DoPreInitialization, so the apply must wait for >=2 BEFORE pre-initializing.</summary>
    private static int CoopActiveCount()
    {
        try
        {
            var spp = Manager<SinglePlayerPlusManager>.Instance;
            if (spp is null) return -1;
            return spp.allActivePlayers?.Count ?? -1;
        }
        catch { return -1; }
    }

    /// <summary>True when the player set is ready for an adopted fight: either the encounter already
    /// reports 2+ players, or the co-op slot set has 2+ joined players (the encounter will snapshot
    /// them at activation). One joined player is the flake that never starts the fight.</summary>
    private static bool PlayerSetReady(int encounterPlayers, int coopSlots) =>
        encounterPlayers >= 2 || coopSlots >= 2;

    private static string SafePlayersSummary()
    {
        try
        {
            var epm = Manager<EncounterPlayersManager>.Instance;
            if (epm is null) return "players=none";
            var current = epm.CurrentPlayer;
            var currentId = "";
            try
            {
                var character = current?.AssignedCharacter?.TryCast<PlayerPartyCharacter>();
                currentId = SafeCharacterId(character);
            }
            catch { }

            return $"players={epm.allPlayers.Count} currentPlayer='{currentId}'";
        }
        catch
        {
            return "players=?";
        }
    }

    private static string PointerKey(UnityEngine.Object obj)
    {
        try
        {
            return "0x" + obj.Pointer.ToInt64().ToString("X");
        }
        catch
        {
            return "0x0";
        }
    }

    // ---- wire helpers -----------------------------------------------------------------------

    private static void Broadcast(Session session, byte type, byte[] body, bool reliable, byte channel)
    {
        if (session is null || session.Disposed) return;
        var payload = new byte[3 + body.Length];
        payload[0] = (byte)'S';
        payload[1] = Session.ProtocolVersion;
        payload[2] = type;
        Buffer.BlockCopy(body, 0, payload, 3, body.Length);
        for (var i = 0; i < session.Peers.Count; i++)
        {
            var peer = session.Peers[i];
            if (peer.Connected) session.Transport.Send(peer.Id, channel, reliable, payload);
        }
    }

    private static void WriteString(BinaryWriter w, string? value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? "");
        var length = Math.Min(bytes.Length, 120);
        w.Write((byte)length);
        w.Write(bytes, 0, length);
    }

    private static string ReadString(BinaryReader r)
    {
        var length = r.ReadByte();
        if (length == 0) return "";
        var bytes = r.ReadBytes(length);
        return Encoding.UTF8.GetString(bytes);
    }

    private static List<string> ReadStringList(BinaryReader r, int max)
    {
        var count = r.ReadByte();
        if (count > max) count = (byte)max;
        var list = new List<string>(count);
        for (var i = 0; i < count; i++) list.Add(ReadString(r));
        return list;
    }
}

/// <summary>Drives <see cref="EncounterSync"/> after the session has polled its transport. This
/// keeps the feature self-contained; the integrator may also call Tick explicitly (same timestamp
/// is ignored).</summary>
[HarmonyPatch(typeof(Session), nameof(Session.Tick))]
internal static class SessionTickPatch
{
    [HarmonyPostfix]
    private static void Postfix(Session __instance, double now)
    {
        try
        {
            EncounterSync.Tick(__instance, now);
            // Stream this machine's own combat-timing axes (it is inside its own Tick's encounter
            // gate, so this is a no-op outside a battle).
            var leader = Manager<PlayerPartyManager>.Instance?.Leader;
            var inputs = leader?.playerInputs;
            if (inputs is not null) EncounterSync.SampleAndSendTiming(__instance, inputs, now);
        }
        catch (Exception ex)
        {
            Diag.Log("encounter: session tick patch failed: " + Diag.Describe(ex));
        }
    }
}

/// <summary>HP ownership: while a host-authored encounter is active the peer leaves HP untouched;
/// the host's event is the single writer. The postfix broadcasts one event per host hit.</summary>
[HarmonyPatch(typeof(EnemyCombatTarget), "HitHP")]
internal static class EnemyTargetHitHpPatch
{
    [HarmonyPrefix]
    private static bool Prefix(EnemyCombatTarget __instance, HitData? hitData)
    {
        try
        {
            if (EncounterSync.SuppressLocalHp()) { EncounterSync.LogGuestHit(__instance, hitData); return false; }
            EncounterSync.BeginHit(__instance, hitData);
        }
        catch (Exception ex)
        {
            Diag.Log("combat: enemy hit prefix failed: " + Diag.Describe(ex));
        }

        return true;
    }

    [HarmonyPostfix]
    private static void Postfix(EnemyCombatTarget __instance, HitData? hitData)
    {
        try
        {
            EncounterSync.EndHit(__instance, hitData);
        }
        catch (Exception ex)
        {
            Diag.Log("combat: enemy hit postfix failed: " + Diag.Describe(ex));
        }
    }
}

[HarmonyPatch(typeof(PlayerCombatTarget), "HitHP")]
internal static class PlayerTargetHitHpPatch
{
    [HarmonyPrefix]
    private static bool Prefix(PlayerCombatTarget __instance, HitData? hitData)
    {
        try
        {
            if (EncounterSync.SuppressLocalHp()) { EncounterSync.LogGuestHit(__instance, hitData); return false; }
            EncounterSync.BeginHit(__instance, hitData);
        }
        catch (Exception ex)
        {
            Diag.Log("combat: player hit prefix failed: " + Diag.Describe(ex));
        }

        return true;
    }

    [HarmonyPostfix]
    private static void Postfix(PlayerCombatTarget __instance, HitData? hitData)
    {
        try
        {
            EncounterSync.EndHit(__instance, hitData);
        }
        catch (Exception ex)
        {
            Diag.Log("combat: player hit postfix failed: " + Diag.Describe(ex));
        }
    }
}

/// <summary>Combat-timing reads for the remote player's input object. The value comes from the
/// remote combat-timing stream when it is fresh, else from the streamed button mask; input is
/// refused outside the character's turn (except its own timed attack/block window).</summary>
internal static class EncounterTimingPatches
{
    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetAdvanceTime))]
    internal static class AdvanceTime
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref float __result)
        {
            try
            {
                if (!InputSync.IsRemote(__instance) || InputSync.IsLocal(__instance)) return true;
                __result = EncounterSync.AdvanceTimeFor(__instance);
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetRewindTime))]
    internal static class RewindTime
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref float __result)
        {
            try
            {
                if (!InputSync.IsRemote(__instance) || InputSync.IsLocal(__instance)) return true;
                __result = EncounterSync.RewindTimeFor(__instance);
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(PlayerInputs), nameof(PlayerInputs.GetInputModifier))]
    internal static class InputModifier
    {
        [HarmonyPrefix]
        private static bool Prefix(PlayerInputs __instance, ref bool __result)
        {
            try
            {
                if (!InputSync.IsRemote(__instance) || InputSync.IsLocal(__instance)) return true;
                if (!EncounterSync.MayAct(__instance))
                {
                    __result = false;
                    return false;
                }

                __result = (InputSync.Buttons & InputSync.InputModifier) != 0;
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}

/// <summary>Contact attribution for the walk-in route. Read-only prefixes on EncounterTrigger:
/// EncounterController is never patched (five 0xc0000005 crashes on an empty postfix there).
/// These say whether the engine's collider callback fired, who entered, and when the trigger's
/// own start call ran - so "the walk reached it" is distinguishable from "the game timed it".</summary>
[HarmonyPatch(typeof(EncounterTrigger), "OnTriggerEnter", new[] { typeof(Collider) })]
internal static class EncounterTriggerEnterLog
{
    private static void Prefix(EncounterTrigger __instance, Collider collider)
    {
        try
        {
            var trigger = __instance is null ? "null" : __instance.name;
            var col = collider is null ? "null" : collider.gameObject.name;
            var owner = "";
            if (collider is not null)
            {
                try
                {
                    var ch = collider.GetComponentInParent<PlayerPartyCharacter>();
                    if (ch is not null) owner = ch.characterDefinitionId.characterId ?? "";
                }
                catch { }
            }
            var act = "?";
            var enc = "?";
            try { act = __instance is null ? "?" : __instance.active.ToString(); } catch { }
            try { var e = __instance?.encounter; enc = e is null ? "none" : e.name; } catch { }
            Diag.Log($"contact: trigger enter trigger='{trigger}' collider='{col}' char='{owner}' " +
                     $"active={act} encounter='{enc}' t={Session.Now():F2}");
        }
        catch { }
    }
}

[HarmonyPatch(typeof(EncounterTrigger), "TriggerEncounter", new[] { typeof(PlayerPartyCharacter) })]
internal static class EncounterTriggerStartLog
{
    private static void Prefix(EncounterTrigger __instance, PlayerPartyCharacter character)
    {
        try
        {
            var trigger = __instance is null ? "null" : __instance.name;
            var who = "null";
            try { who = character is null ? "null" : character.characterDefinitionId.characterId ?? ""; } catch { }
            Diag.Log($"contact: trigger start called trigger='{trigger}' char='{who}' t={Session.Now():F2}");
        }
        catch { }
    }
}
