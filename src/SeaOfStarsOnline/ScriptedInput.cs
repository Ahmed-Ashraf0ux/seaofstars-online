using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Rewired;
using SeaOfStarsOnline.Scripted;

namespace SeaOfStarsOnline;

/// <summary>
/// Scenario-driven input for the local player, injected at the Rewired layer (the same layer the
/// remote peer's stream is applied to). A scenario file is an ordered list of timed stick moves and
/// named button holds/taps; this class evaluates it and answers the Rewired getters that
/// <see cref="RewiredInput"/> and <see cref="RewiredPatches"/> intercept. Nothing here sends OS
/// input, moves a window or touches the game's objects beyond reading the local Rewired player id.
///
/// <c>SOSO_SCRIPT_MOVE</c> keeps its own path in <see cref="InputSync"/> and is untouched: when it
/// is set this class refuses to load a scenario, so the 19/19 gate cannot observe a different
/// environment than before.
/// </summary>
internal static class ScriptedInput
{
    private static bool _initialised;
    // Lab (SOSO_SCRIPT_STICKY_CONFIRM=1): UI_Confirm down reads stay true for the whole hold, so a
    // second GetButtonDown consumer in the same frame cannot swallow the edge before the battle
    // selector reads it.
    private static bool _stickyConfirm;
    private static double _nextStickyLog;
    private static bool _logActions;
    private static bool _actionsDumped;
    private static Scenario? _scenario;
    private static ScenarioTimeline? _timeline;
    private static ActionNameMap? _names;
    private static string _source = "";

    private static double _startAt;          // 0 while unscheduled
    private static double _startDelay = Scenario.DefaultStartDelay;
    private static double _waitLogAt;
    private static double _nextActionsProbeAt;
    private static double _lastNow = double.NegativeInfinity;
    private static double _lastElapsed = -1.0;

    private static float _x;
    private static float _y;
    private static uint _held;
    private static uint _pressed;
    private static uint _released;

    private static int _lastStep = -2;
    private static bool _moving;
    private static bool _finished;
    private static bool _lookupWarned;
    private static bool _pinLogged;

    /// <summary>Called from the main-thread tick every frame. Also safe to call from a Rewired
    /// getter: repeated calls at the same clock value (1 ms resolution) do nothing.</summary>
    public static void Tick(double now)
    {
        EnsureInitialised();

        if (_logActions && !_actionsDumped && now >= _nextActionsProbeAt)
        {
            _nextActionsProbeAt = now + 1.0;
            TryDumpActions();
        }

        if (_timeline is null) return;
        if (_startAt == 0)
        {
            TrySchedule(now);
            return;
        }

        Advance(now);
    }

    /// <summary>Waits until the local Rewired player and the action mapping exist, resolves the
    /// scenario's action names against the build, then arms the start delay.</summary>
    private static void TrySchedule(double now)
    {
        var playerId = ResolveLocalPlayer();
        if (playerId < 0)
        {
            if (now >= _waitLogAt)
            {
                _waitLogAt = now + 10.0;
                Diag.Log($"script: '{_scenario!.Name}' waiting for a local player before starting");
            }

            return;
        }

        // A Rewired player exists long before the character is bound and the save has loaded; a
        // scenario that starts there walks during the loading screen and misses its target.
        if (!InputSync.HasLocal)
        {
            if (now >= _waitLogAt)
            {
                _waitLogAt = now + 10.0;
                Diag.Log($"script: '{_scenario!.Name}' waiting for bound local character");
            }

            return;
        }

        if (now < _nextActionsProbeAt) return;
        _nextActionsProbeAt = now + 1.0;
        var available = CollectActions();
        if (available is null || available.Count == 0)
        {
            if (now >= _waitLogAt)
            {
                _waitLogAt = now + 10.0;
                Diag.Log($"script: '{_scenario!.Name}' waiting for Rewired's action mapping before starting");
            }

            return;
        }

        ResolveActionNames(available);
        _startAt = now + _startDelay;
        Diag.Log($"script: '{_scenario!.Name}' scheduled in {_startDelay:F1}s " +
                 $"(file '{_source}', local rewired player {playerId}, {_scenario.Steps.Count} steps, " +
                 $"{_scenario.TotalSeconds:F1}s of input)");
    }

    /// <summary>True while a scenario file is loaded (whether or not it has started).</summary>
    public static bool Active => _timeline is not null;

    /// <summary>Stick value for a Rewired axis action, or null to leave the hardware read alone.</summary>
    public static float? Axis(string actionName, int playerId)
    {
        EnsureInitialised();
        if (_timeline is null || _startAt == 0) return null;
        if (RewiredInput.LocalPlayerId < 0) ResolveLocalPlayer();
        if (playerId >= 0 && playerId != RewiredInput.LocalPlayerId) return null;
        var now = Session.Now();
        Tick(now);
        if (now < _startAt) return null;

        if (actionName.IndexOf("Horizontal", StringComparison.OrdinalIgnoreCase) >= 0) return _x;
        if (actionName.IndexOf("Vertical", StringComparison.OrdinalIgnoreCase) >= 0) return _y;
        return null;
    }

    /// <summary>Button state for a Rewired action name; null when the scenario does not address
    /// that action (so the real controller keeps working for everything it does not own).</summary>
    public static bool? Button(string actionName, bool down, bool up, int playerId)
    {
        EnsureInitialised();
        if (_timeline is null || _startAt == 0) return null;
        if (RewiredInput.LocalPlayerId < 0) ResolveLocalPlayer();
        if (playerId >= 0 && playerId != RewiredInput.LocalPlayerId) return null;
        var now = Session.Now();
        Tick(now);
        if (now < _startAt) return null;
        if (_names is null || !_names.TryGetIndex(actionName, out var index)) return null;
        if (index < 0 || index >= Scenario.MaxActions) return null;

        var bit = 1u << index;
        // Crash gate at the source: a press that reaches the game while timedAttackResultsPending
        // is set terminates the process (CoreCLR 0xc0000005, five runs). The scenario taps on a
        // fixed schedule and cannot know, so every scenario press is dropped here and the edge is
        // consumed (never delivered late, once pending clears).
        if (EncounterSync.PendingResults() && !up)
        {
            if (down) _pressed &= ~bit;
            EncounterSync.LogTapSkipped(actionName);
            return false;
        }
        if (down)
        {
            if ((_pressed & bit) != 0)
            {
                _pressed &= ~bit;
                if (_stickyConfirm && ActionHas(actionName, "Confirm") && Session.Now() >= _nextStickyLog)
                {
                    _nextStickyLog = Session.Now() + 0.25;
                    Diag.Log($"script: sticky confirm edge delivered action='{actionName}' t={Session.Now():F2}");
                }
                return true;
            }
            if (_stickyConfirm && ActionHas(actionName, "Confirm") && (_held & bit) != 0) return true;
            return false;
        }

        if (up)
        {
            if ((_released & bit) == 0) return false;
            _released &= ~bit;
            return true;
        }

        return (_held & bit) != 0;
    }

    private static bool ActionHas(string actionName, string needle) =>
        !string.IsNullOrEmpty(actionName) && actionName.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

    private static void EnsureInitialised()
    {
        if (_initialised) return;
        _initialised = true;

        _logActions = Environment.GetEnvironmentVariable("SOSO_LOG_ACTIONS") == "1";
        _stickyConfirm = Environment.GetEnvironmentVariable("SOSO_SCRIPT_STICKY_CONFIRM") == "1";
        var path = Environment.GetEnvironmentVariable("SOSO_SCRIPT_FILE");
        Diag.Log($"script: init logActions={_logActions} scriptFile='{path ?? "<none>"}'");

        if (InputSync.Scripted)
        {
            if (!string.IsNullOrWhiteSpace(path))
                Diag.Log("script: SOSO_SCRIPT_MOVE=1 owns the local input; SOSO_SCRIPT_FILE is ignored");
            return;
        }

        if (string.IsNullOrWhiteSpace(path)) return;
        _source = path.Trim();

        string text;
        try
        {
            text = File.ReadAllText(_source);
        }
        catch (Exception ex)
        {
            Diag.Log($"script: cannot read '{_source}': {Diag.Describe(ex)}");
            return;
        }

        try
        {
            _scenario = ScenarioParser.Parse(text);
            _timeline = new ScenarioTimeline(_scenario);
        }
        catch (ScenarioException ex)
        {
            Diag.Log($"script: '{_source}' rejected: {ex.Message}");
            return;
        }

        _startDelay = _scenario.StartDelay;
        var rawDelay = Environment.GetEnvironmentVariable("SOSO_SCRIPT_START_DELAY");
        if (!string.IsNullOrWhiteSpace(rawDelay))
        {
            if (double.TryParse(rawDelay, NumberStyles.Float, CultureInfo.InvariantCulture, out var delay) &&
                delay >= 0 && delay <= Scenario.MaxSeconds)
            {
                _startDelay = delay;
            }
            else
            {
                Diag.Log($"script: SOSO_SCRIPT_START_DELAY='{rawDelay}' is not a valid delay; using {_startDelay:F1}s");
            }
        }

        Diag.Log($"script: loaded '{_scenario.Name}' from '{_source}' " +
                 $"({_scenario.Steps.Count} steps, {_scenario.Actions.Count} action names, " +
                 $"{_timeline.TotalSeconds:F1}s, startDelay={_startDelay:F1}s)");
        if (!string.IsNullOrEmpty(_scenario.Description)) Diag.Log($"script: {_scenario.Description}");
    }

    private static int ResolveLocalPlayer()
    {
        // Escape hatch for a copy whose co-op manager is not the one this build expects.
        var pinned = Environment.GetEnvironmentVariable("SOSO_SCRIPT_PLAYER");
        if (!string.IsNullOrWhiteSpace(pinned) &&
            int.TryParse(pinned, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pinnedId) &&
            pinnedId >= 0)
        {
            if (RewiredInput.LocalPlayerId != pinnedId)
            {
                RewiredInput.LocalPlayerId = pinnedId;
                if (!_pinLogged)
                {
                    _pinLogged = true;
                    Diag.Log($"script: local Rewired player pinned to {pinnedId} by SOSO_SCRIPT_PLAYER");
                }
            }

            return pinnedId;
        }

        if (RewiredInput.LocalPlayerId >= 0) return RewiredInput.LocalPlayerId;

        try
        {
            var spp = Manager<SinglePlayerPlusManager>.Instance;
            var me = spp is null ? null : spp.allActivePlayers.Count > 0 ? spp.allActivePlayers[0] : null;
            if (me?.Player is not null)
            {
                RewiredInput.LocalPlayerId = me.Player.id;
                Diag.Log($"script: local Rewired player id={me.Player.id}");
            }
        }
        catch (Exception ex)
        {
            if (!_lookupWarned)
            {
                _lookupWarned = true;
                Diag.Log("script: local player lookup failed: " + Diag.Describe(ex));
            }
        }

        return RewiredInput.LocalPlayerId;
    }

    private static void ResolveActionNames(List<ActionEntry> available)
    {
        var names = new List<string>(available.Count);
        foreach (var entry in available) names.Add(entry.Name);
        _names = ActionNames.Resolve(_scenario!.Actions, names);

        Diag.Log($"script: resolved {_names.ResolvedCount}/{_scenario.Actions.Count} action names against " +
                 $"{names.Count} Rewired actions");
        foreach (var unknown in _names.Unknown)
            Diag.Log($"script: WARNING unknown action '{unknown}' is not a Rewired action on this build; " +
                     "that step will do nothing (run with SOSO_LOG_ACTIONS=1 for the list)");
    }

    private static void Advance(double now)
    {
        if (_startAt == 0 || now < _startAt) return;
        if (now <= _lastNow) return;
        _lastNow = now;

        var elapsed = now - _startAt;
        _timeline!.EdgesBetween(_lastElapsed, elapsed, out var pressed, out var released);
        _pressed |= pressed;
        _released |= released;
        _lastElapsed = elapsed;

        var sample = _timeline.Sample(elapsed);
        _x = sample.X;
        _y = sample.Y;
        _held = sample.Held;

        LogPresses(pressed);

        if (sample.StepIndex != _lastStep)
        {
            LeaveStep(_lastStep, sample.StepIndex);
            _lastStep = sample.StepIndex;
            if (sample.StepIndex >= 0) LogStep(sample.StepIndex, elapsed);
        }

        UpdateMoveMarker(sample);

        if (sample.Finished && !_finished)
        {
            _finished = true;
            Diag.Log($"script: '{_scenario!.Name}' finished after {_timeline.TotalSeconds:F1}s; local input stays neutral");
        }
    }

    private static void LogStep(int index, double elapsed)
    {
        var step = _scenario!.Steps[index];
        var at = _startAt + elapsed;
        switch (step.Kind)
        {
            case ScenarioStepKind.Move:
                Diag.Log($"script: step {step.SourceIndex}/{_scenario.Steps.Count} move " +
                         $"x={step.X:F2} y={step.Y:F2} for {step.Seconds:F2}s (t={at:F1})");
                break;
            case ScenarioStepKind.Hold:
            case ScenarioStepKind.Tap:
                Diag.Log($"script: step {step.SourceIndex}/{_scenario.Steps.Count} {step.Kind.ToString().ToLowerInvariant()} " +
                         $"[{NamesFor(step)}] for {step.Seconds:F2}s (t={at:F1})");
                break;
            default:
                Diag.Log($"script: step {step.SourceIndex}/{_scenario.Steps.Count} wait {step.Seconds:F2}s (t={at:F1})");
                break;
        }
    }

    private static void LeaveStep(int previousIndex, int nextIndex)
    {
        if (previousIndex < 0 || previousIndex >= _scenario!.Steps.Count) return;
        if (_scenario.Steps[previousIndex].Kind != ScenarioStepKind.Move) return;
        // Two move steps back to back are one continuous walk; no stop marker in between.
        if (nextIndex >= 0 && nextIndex < _scenario.Steps.Count &&
            _scenario.Steps[nextIndex].Kind == ScenarioStepKind.Move) return;
        _moving = false;
        Diag.Log($"bot: stopped (t={Session.Now():F1})");
    }

    private static void UpdateMoveMarker(TimelineSample sample)
    {
        var moving = sample.StepIndex >= 0 && _scenario!.Steps[sample.StepIndex].Kind == ScenarioStepKind.Move;
        if (moving && !_moving)
        {
            _moving = true;
            var step = _scenario!.Steps[sample.StepIndex];
            // "bot: walking left" keeps the existing QA walk-window regex working for a left walk.
            Diag.Log($"bot: walking {DirectionWord(step.X, step.Y)} (t={Session.Now():F1})");
        }
        else if (!moving && _moving)
        {
            _moving = false;
            Diag.Log($"bot: stopped (t={Session.Now():F1})");
        }
    }

    private static void LogPresses(uint pressed)
    {
        if (pressed == 0) return;
        for (var i = 0; i < _scenario!.Actions.Count && i < Scenario.MaxActions; i++)
        {
            if ((pressed & (1u << i)) == 0) continue;
            // The trio QA already greps for this marker; scenario runs therefore satisfy it too.
            Diag.Log($"bot: action {_scenario.Actions[i]} (t={Session.Now():F1})");
        }
    }

    private static string NamesFor(ScenarioStep step)
    {
        var names = new List<string>(step.ActionIndices.Count);
        foreach (var index in step.ActionIndices) names.Add(_scenario!.Actions[index]);
        return string.Join(", ", names);
    }

    private static string DirectionWord(float x, float y)
    {
        if (x < -0.1f && Math.Abs(y) <= 0.1f) return "left";
        if (x > 0.1f && Math.Abs(y) <= 0.1f) return "right";
        if (Math.Abs(x) <= 0.1f && y > 0.1f) return "forward";
        if (Math.Abs(x) <= 0.1f && y < -0.1f) return "back";
        return "diagonally";
    }

    private readonly struct ActionEntry
    {
        public ActionEntry(int id, string name, string type)
        {
            Id = id;
            Name = name;
            Type = type;
        }

        public int Id { get; }
        public string Name { get; }
        public string Type { get; }
    }

    /// <summary>Reads ReInput's action table by id (the only enumeration the plugin already relies
    /// on). Action ids are assigned sequentially, so a run of misses means the end of the table.</summary>
    private static List<ActionEntry>? CollectActions()
    {
        try
        {
            var entries = new List<ActionEntry>();
            var misses = 0;
            for (var id = 0; id < 4096 && misses < 32; id++)
            {
                InputAction? action;
                try
                {
                    action = ReInput.mapping.GetAction(id);
                }
                catch
                {
                    action = null;
                }

                if (action is null)
                {
                    misses++;
                    continue;
                }

                misses = 0;
                string name;
                try
                {
                    name = action.name ?? "";
                }
                catch
                {
                    name = "";
                }

                if (name.Length == 0) continue;

                string type;
                try
                {
                    type = action.type.ToString();
                }
                catch
                {
                    type = "?";
                }

                entries.Add(new ActionEntry(id, name, type));
            }

            return entries;
        }
        catch (Exception ex)
        {
            if (!_lookupWarned)
            {
                _lookupWarned = true;
                Diag.Log("script: Rewired action mapping unavailable: " + Diag.Describe(ex));
            }

            return null;
        }
    }

    private static void TryDumpActions()
    {
        var available = CollectActions();
        if (available is null || available.Count == 0) return;

        _actionsDumped = true;
        var playerId = ResolveLocalPlayer();
        var playerLabel = "not resolved yet";
        if (playerId >= 0)
        {
            try
            {
                var player = ReInput.players.GetPlayer(playerId);
                playerLabel = player is null ? $"id={playerId}" : $"id={player.id} name='{player.name}'";
            }
            catch
            {
                playerLabel = $"id={playerId}";
            }
        }

        Diag.Log($"actions: local rewired player {playerLabel}; {available.Count} actions in ReInput.mapping");
        foreach (var entry in available)
            Diag.Log($"actions: id={entry.Id} name={entry.Name} type={entry.Type}");
        Diag.Log("actions: end (use these names verbatim in a scenario's hold/tap lists)");
    }
}
