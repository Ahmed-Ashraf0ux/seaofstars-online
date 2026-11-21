using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Rewired;
using UnityEngine;

namespace SeaOfStarsOnline;

/// <summary>
/// Read-only battle-entry reconnaissance and the scripted walk that reaches the nearest encounter
/// trigger. Two independent env gates:
///
///   SOSO_DUMP_TRIGGERS=1  logs every loaded EncounterTrigger (including inactive ones, which
///                         FindObjectsOfType misses) and every loaded Encounter, once per period.
///   SOSO_BATTLE_ROUTE=1   walks the local body to the nearest trigger using the same Rewired axis
///                         the character controller already reads, logs its position every second,
///                         then presses Interact until an encounter starts.
///
/// The dump is reflection only: no game method is patched to observe state. The route needs one
/// input seam, so it postfixes the already-patched Rewired getters; it is active only while the
/// route env flag is set and only for the local Rewired player.
/// </summary>
internal static class BattleEntry
{
    // Mooncradle save slot 0: spawn (-74.50, -11.00, 31.70), the cave save point.
    // Nearest EncounterTrigger (Mooncradle_Gameplay): (-66.08, -11.00, 30.78),
    // BoxCollider +/- (0.91, 1.41, 0.50) around (-66.08, -9.40, 30.78).
    private const float Waypoint1X = -67.30f;
    private const float FinalX = -66.55f;
    private const float FinalZ = 31.05f;

    internal static readonly bool DumpEnabled = Env("SOSO_DUMP_TRIGGERS") == "1";
    internal static readonly bool RouteEnabled = Env("SOSO_BATTLE_ROUTE") == "1";
    internal static readonly bool ActivateEnabled = Env("SOSO_DEBUG_ACTIVATE_TRIGGERS") == "1";
    internal static readonly bool DoorsEnabled = Env("SOSO_DUMP_DOORS") == "1";
    private static bool _doorsTried;
    private static double _doorsDeadline;
    private static bool _activateTried;
    private static bool _activateDone;
    private static bool _activateRefused;
    private static double _activateNext;
    private static double _activateDeadline;

    private static string Env(string name)
    {
        try { return Environment.GetEnvironmentVariable(name) ?? ""; }
        catch { return ""; }
    }

    private static readonly double DumpPeriod =
        double.TryParse(Env("SOSO_DUMP_TRIGGERS_EVERY"), out var period) && period >= 1.0 ? period : 5.0;
    private static readonly double RouteDelay =
        double.TryParse(Env("SOSO_BATTLE_ROUTE_DELAY"), out var delay) && delay >= 0.0 ? delay : 8.0;

    private static double _nextDump;
    private static string _lastDumpScene = "";
    private static bool _dumpAnnounced;

    // ---- tick ---------------------------------------------------------------------------------

    /// <summary>Called from the Ticker.Update postfix on the main thread, with or without a session.</summary>
    public static void Tick()
    {
        var now = Session.Now();
        var position = LocalPosition(out var scene, out var playable, out var state);

        if (ActivateEnabled && !_activateDone)
        {
            _activateTried = true;
            try { ActivateDebug(now); }
            catch (Exception ex) { Diag.Log("debug: activation failed: " + Diag.Describe(ex)); }
        }

        if (DoorsEnabled && !_doorsTried)
        {
            try { DumpDoors(now, position, scene); }
            catch (Exception ex) { Diag.Log("doors: dump failed: " + Diag.Describe(ex)); }
        }

        if (DumpEnabled && now >= _nextDump)
        {
            _nextDump = now + DumpPeriod;
            try { Dump(now, position, scene, state); }
            catch (Exception ex) { Diag.Log("probe: dump failed: " + Diag.Describe(ex)); }
        }

        if (RouteEnabled)
        {
            try
            {
                if (now >= _nextLocalPlayerTry)
                {
                    _nextLocalPlayerTry = now + 1.0;
                    EnsureLocalPlayer();
                }

                Route(now, position, scene, playable, state);
            }
            catch (Exception ex) { Diag.Log("route: failed: " + Diag.Describe(ex)); }
        }
    }

    /// <summary>Test-only: enables exactly the Garl training-dummy encounter trigger so contact can
    /// start the tutorial fight. Never runs without a route or scenario; every activation is logged.
    /// Retries because the first tick can happen before the gameplay scene has loaded.</summary>
    private static void ActivateDebug(double now)
    {
        var hasRun = RouteEnabled || !string.IsNullOrEmpty(Env("SOSO_SCRIPT_FILE"));
        if (!hasRun)
        {
            if (!_activateRefused)
            {
                _activateRefused = true;
                Diag.Log("debug: SOSO_DEBUG_ACTIVATE_TRIGGERS=1 ignored: no route or scenario run");
            }

            return;
        }

        if (_activateDone) return;
        if (_activateDeadline == 0) _activateDeadline = now + 120.0;
        if (now >= _activateNext) _activateNext = now + 1.0; else return;

        var activated = 0;
        void Scan(Il2CppSystem.Type type)
        {
            var all = Resources.FindObjectsOfTypeAll(type);
            if (all is null) return;
            for (var i = 0; i < all.Length; i++)
            {
                var trigger = all[i]?.TryCast<EncounterTrigger>();
                if (trigger is null) continue;
                if (!InLoadedScene(trigger.gameObject)) continue;
                var path = Path(trigger.transform);
                if (path.IndexOf("GarlTrainingDummy", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (ActiveInHierarchy(trigger.gameObject)) continue;

                Diag.Log($"debug: activated {path} (forced entry: combat sync only, not contact behaviour)");
                trigger.gameObject.SetActive(true);
                try { trigger.enabled = true; } catch (Exception ex) { Diag.Log("debug: component enable failed: " + Diag.Describe(ex)); }
                try { trigger.active = true; } catch (Exception ex) { Diag.Log("debug: active flag failed: " + Diag.Describe(ex)); }
                try
                {
                    var box = trigger.gameObject.GetComponent<BoxCollider>();
                    if (box is not null) { box.enabled = true; box.isTrigger = true; }
                }
                catch (Exception ex) { Diag.Log("debug: collider enable failed: " + Diag.Describe(ex)); }
                activated++;
            }
        }

        Scan(Il2CppType.Of<EncounterTrigger>());
        Scan(Il2CppType.Of<EnemyEncounterTrigger>());
        if (activated > 0)
        {
            _activateDone = true;
            Diag.Log($"debug: activation done t={now:F1} activated={activated} (forced entry: proves combat sync, not trigger/contact behaviour)");
        }
        else if (now >= _activateDeadline)
        {
            _activateDone = true;
            Diag.Log($"debug: activation gave up t={now:F1}: no GarlTrainingDummy trigger in a loaded scene");
        }
    }

    /// <summary>Read-only door probe: every Teleporter in the loaded scene with the fields a route
    /// needs. Logs once it has seen a gameplay scene; retries until then (30 s cap).</summary>
    private static void DumpDoors(double now, Vector3 player, string scene)
    {
        // Wait for a real level: the first ticks run in InitialScene/TitleScreen, where the only
        // Teleporter is the co-op SafeTeleporter and latching would report "no doors" for the map.
        if (string.IsNullOrEmpty(scene) || scene.StartsWith("InitialScene") ||
            scene.StartsWith("TitleScreen") || scene.StartsWith("Empty") ||
            (player.x == 0f && player.y == 0f && player.z == 0f))
        {
            return;
        }

        if (_doorsDeadline == 0) _doorsDeadline = now + 30.0;

        var rows = new List<string>();
        var seen = new HashSet<IntPtr>();
        void Scan(Il2CppSystem.Type type)
        {
            var all = UnityEngine.Object.FindObjectsOfType(type, true);
            if (all is null) return;
            for (var i = 0; i < all.Length; i++)
            {
                var t = all[i]?.TryCast<Teleporter>();
                if (t is null) continue;
                if (!seen.Add(t.Pointer)) continue;
                if (!InLoadedScene(t.gameObject)) continue;

                var pos = SafePosition(t.transform);
                var kind = t.GetIl2CppType().Name;
                var input = SafeBool(() => t.requireInput);
                var entry = "";
                var loaded = "";
                var zone = t.TryCast<LevelLoadingZone>();
                if (zone is not null)
                {
                    var level = Safe(() => zone.level);
                    var entrance = Safe(() => zone.levelEntrance);
                    var guid = "";
                    try { guid = entrance.guid ?? ""; } catch { }
                    var levelName = "";
                    try { levelName = level?.ToString() ?? ""; } catch { }
                    entry = $" level='{levelName}' entrance='{guid}'";
                    // IsLevelLoaded lives on AdditiveLevelLoaderController, which this interop
                    // assembly does not expose; the route only needs the door's identity.
                    loaded = " levelLoaded=unknown";
                }

                rows.Add($"doors: [{rows.Count}] type={kind} path='{Path(t.transform)}' " +
                         $"pos=({pos.x:F2},{pos.y:F2},{pos.z:F2}) active={ActiveInHierarchy(t.gameObject)} " +
                         $"requireInput={input}{entry}{loaded}");
            }
        }

        Scan(Il2CppType.Of<Teleporter>());
        Scan(Il2CppType.Of<LevelLoadingZone>());

        if (rows.Count == 0 && now < _doorsDeadline) return;
        _doorsTried = true;
        Diag.Log($"doors: dump t={now:F1} scene='{scene}' count={rows.Count}");
        foreach (var row in rows) Diag.Log(row);
    }

    private static Vector3 LocalPosition(out string scene, out bool playable, out string state)
    {
        scene = "";
        playable = false;
        state = "none";
        try
        {
            scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        }
        catch { }

        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            var leader = ppm?.Leader;
            if (leader is null) return Vector3.zero;

            var machine = leader.stateMachine;
            var current = machine?.CurrentState;
            if (current is not null)
            {
                var playerState = current.TryCast<PlayerState>();
                var enumValue = playerState is null ? "?" : playerState.GetEnumValue().ToString();
                state = current.GetIl2CppType().Name + "/" + enumValue;
                playable = current.GetIl2CppType().Name.StartsWith("PlayerDefaultState", StringComparison.Ordinal);
            }

            return leader.Transform.position;
        }
        catch
        {
            return GameSync.LocalPosition;
        }
    }

    // ---- trigger / encounter dump -------------------------------------------------------------

    private sealed class ProbeRow
    {
        public float Distance;
        public string Text = "";
    }

    private static void Dump(double now, Vector3 player, string scene, string state)
    {
        if (!_dumpAnnounced)
        {
            _dumpAnnounced = true;
            Diag.Log("probe: armed (SOSO_DUMP_TRIGGERS=1) — inactive triggers included");
        }

        if (scene != _lastDumpScene)
        {
            _lastDumpScene = scene;
            Diag.Log($"probe: scene='{scene}' player=({player.x:F2},{player.y:F2},{player.z:F2}) state={state}");
        }

        var triggers = new List<ProbeRow>();
        var seenTriggers = new HashSet<IntPtr>();
        var triggerTotal = 0;
        var triggerActive = 0;
        try
        {
            void Scan(Il2CppSystem.Type type)
            {
                var all = Resources.FindObjectsOfTypeAll(type);
                if (all is null) return;
                triggerTotal += all.Length;
                for (var i = 0; i < all.Length; i++)
                {
                    var trigger = all[i]?.TryCast<EncounterTrigger>();
                    if (trigger is null) continue;
                    if (!seenTriggers.Add(trigger.Pointer)) continue;
                    if (!InLoadedScene(trigger.gameObject)) continue;

                    var pos = SafePosition(trigger.transform);
                    var distance = Distance(pos, player);
                    if (ActiveInHierarchy(trigger.gameObject)) triggerActive++;

                    var encounter = Safe(() => trigger.encounter);
                    var encounterName = encounter is null ? "-" : SafeObjectName(encounter);
                    var manual = SafeBool(() => encounter is not null && encounter.manualTrigger);
                    triggers.Add(new ProbeRow
                    {
                        Distance = distance,
                        Text = $"probe: trigger path='{Path(trigger.transform)}' scene='{SceneName(trigger.gameObject)}' " +
                               $"pos=({pos.x:F2},{pos.y:F2},{pos.z:F2}) dist={distance:F2} " +
                               $"compEnabled={SafeBool(() => trigger.enabled)} goActive={SafeActiveSelf(trigger.gameObject)} " +
                               $"hierActive={ActiveInHierarchy(trigger.gameObject)} activeFlag={SafeBool(() => trigger.active)} " +
                               $"collider={ColliderText(trigger.gameObject)} encounter='{encounterName}' manual={manual}"
                    });
                }
            }

            // The scene's triggers are EnemyEncounterTrigger (the derived type); ask for both so a
            // runtime that does not return derived objects for the base type still finds them.
            Scan(Il2CppType.Of<EncounterTrigger>());
            Scan(Il2CppType.Of<EnemyEncounterTrigger>());
        }
        catch (Exception ex)
        {
            Diag.Log("probe: trigger scan failed: " + Diag.Describe(ex));
        }

        triggers.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        Diag.Log($"probe: triggers loaded={seenTriggers.Count} inScene={triggers.Count} activeInHierarchy={triggerActive} " +
                 $"raw={triggerTotal} player=({player.x:F2},{player.y:F2},{player.z:F2}) t={now:F1}");
        for (var i = 0; i < triggers.Count && i < 40; i++) Diag.Log($"probe: [{i}] {triggers[i].Text}");

        var encounters = new List<ProbeRow>();
        var encounterTotal = 0;
        var encounterRunning = 0;
        try
        {
            var all = Resources.FindObjectsOfTypeAll(Il2CppType.Of<Encounter>());
            encounterTotal = all is null ? 0 : all.Length;
            for (var i = 0; i < encounterTotal; i++)
            {
                var encounter = all[i]?.TryCast<Encounter>();
                if (encounter is null) continue;
                if (!InLoadedScene(encounter.gameObject)) continue;

                var pos = SafePosition(encounter.transform);
                var distance = Distance(pos, player);
                var running = SafeBool(() => encounter.IsRunning);
                if (running) encounterRunning++;

                var players = SafeCount(() => encounter.PlayerActors);
                var enemies = SafeCount(() => encounter.EnemyActors);
                encounters.Add(new ProbeRow
                {
                    Distance = distance,
                    Text = $"probe: encounter path='{Path(encounter.transform)}' scene='{SceneName(encounter.gameObject)}' " +
                           $"pos=({pos.x:F2},{pos.y:F2},{pos.z:F2}) dist={distance:F2} " +
                           $"goActive={SafeActiveSelf(encounter.gameObject)} hierActive={ActiveInHierarchy(encounter.gameObject)} " +
                           $"running={running} done={SafeBool(() => encounter.EncounterDone)} " +
                           $"manual={SafeBool(() => encounter.manualTrigger)} players={players} enemies={enemies}"
                });
            }
        }
        catch (Exception ex)
        {
            Diag.Log("probe: encounter scan failed: " + Diag.Describe(ex));
        }

        encounters.Sort((a, b) => a.Distance.CompareTo(b.Distance));
        Diag.Log($"probe: encounters loaded={encounterTotal} inScene={encounters.Count} running={encounterRunning}");
        for (var i = 0; i < encounters.Count && i < 20; i++) Diag.Log($"probe: [{i}] {encounters[i].Text}");

        try
        {
            var ppm = Manager<PlayerPartyManager>.Instance;
            var leader = ppm?.Leader;
            var combat = Safe(() => leader?.playerCombatActor);
            var current = Safe(() => combat?.CurrentEncounter);
            Diag.Log($"probe: party leader='{SafeObjectName(leader)}' state={state} " +
                     $"currentEncounter='{(current is null ? "-" : SafeObjectName(current))}'");
        }
        catch (Exception ex)
        {
            Diag.Log("probe: party read failed: " + Diag.Describe(ex));
        }
    }

    // ---- scripted route -----------------------------------------------------------------------

    private const int PhaseWait = 0;
    private const int PhaseWalk = 1;
    private const int PhaseTriggerWait = 2;
    private const int PhaseInteract = 3;
    private const int PhaseBattle = 4;
    private const int PhaseDone = 5;

    private static int _phase;
    private static double _phaseAt;
    private static double _firstPlayableAt;
    private static Vector3 _lastPosition;
    private static double _lastMovedAt;
    private static int _waypoint;
    private static int _interactPress;
    private static int _battlePress;
    private static double _nextSample;
    private static double _nextPress;
    private static int _stalls;
    private static int _localPlayerSet;
    private static double _nextLocalPlayerTry;
    private static float _spawnZ;

    internal static float RouteAxisX { get; private set; }
    internal static float RouteAxisY { get; private set; }

    private static double _pulseUntil;
    private static int _downFrame = -1;

    private static void Route(double now, Vector3 position, string scene, bool playable, string state)
    {
        if (_phase == PhaseDone) return;

        if (_phase == PhaseWait)
        {
            if (position == Vector3.zero || !playable || !scene.StartsWith("Mooncradle", StringComparison.Ordinal)) return;
            if (_firstPlayableAt == 0) _firstPlayableAt = now;
            if (now - _firstPlayableAt < RouteDelay) return;

            _phase = PhaseWalk;
            _phaseAt = now;
            _lastPosition = position;
            _lastMovedAt = now;
            _spawnZ = position.z;
            _stalls = 0;
            _waypoint = 0;
            _nextSample = now;
            Diag.Log($"route: armed t={now:F1} scene='{scene}' pos=({position.x:F2},{position.y:F2},{position.z:F2}) " +
                     $"state={state} waypoints=({Waypoint1X:F2},{_spawnZ:F2}) ({FinalX:F2},{FinalZ:F2})");
            return;
        }

        if (_phase == PhaseWalk)
        {
            if (BattleActive())
            {
                BeginBattle(now, "encounter observed while walking", position);
                return;
            }

            var target = _waypoint == 0 ? new Vector3(Waypoint1X, position.y, _spawnZ) : new Vector3(FinalX, position.y, FinalZ);
            var dx = target.x - position.x;
            var dz = target.z - position.z;
            var distance = Mathf.Sqrt(dx * dx + dz * dz);

            if (distance <= 0.35f)
            {
                _waypoint++;
                if (_waypoint >= 2)
                {
                    RouteAxisX = 0;
                    RouteAxisY = 0;
                    _phase = PhaseTriggerWait;
                    _phaseAt = now;
                    _nextPress = now + 1.0;
                    Diag.Log($"route: at trigger t={now:F1} pos=({position.x:F2},{position.y:F2},{position.z:F2}) " +
                             $"dist={distance:F2} waiting for contact");
                    return;
                }

                Diag.Log($"route: waypoint {_waypoint} reached t={now:F1} pos=({position.x:F2},{position.y:F2},{position.z:F2})");
                return;
            }

            // Full stick on the dominant direction; the character controller caps speed. Both axes
            // are set so the second leg can be diagonal.
            var scale = Mathf.Min(1f, distance / 0.35f);
            var length = Mathf.Max(distance, 0.0001f);
            RouteAxisX = dx / length * scale;
            RouteAxisY = dz / length * scale;

            if (Mathf.Abs(position.x - _lastPosition.x) + Mathf.Abs(position.z - _lastPosition.z) > 0.03f)
            {
                _lastPosition = position;
                _lastMovedAt = now;
                _stalls = 0;
            }
            else if (now - _lastMovedAt > 2.5)
            {
                _stalls++;
                _lastMovedAt = now;
                Diag.Log($"route: stalled t={now:F1} pos=({position.x:F2},{position.y:F2},{position.z:F2}) " +
                         $"target=({target.x:F2},{target.z:F2}) stall={_stalls}");
                if (_stalls >= 3)
                {
                    GiveUp(now, "stalled three times", position);
                    return;
                }
            }

            if (now >= _nextSample)
            {
                _nextSample = now + 1.0;
                Diag.Log($"route: t={now:F1} phase=walk wp={_waypoint} pos=({position.x:F2},{position.y:F2},{position.z:F2}) " +
                         $"target=({target.x:F2},{target.z:F2}) dist={distance:F2} axis=({RouteAxisX:F2},{RouteAxisY:F2})");
            }

            if (now - _phaseAt > 25.0)
            {
                GiveUp(now, "walk timeout", position);
            }
            return;
        }

        if (_phase == PhaseTriggerWait)
        {
            RouteAxisX = 0;
            RouteAxisY = 0;
            if (BattleActive())
            {
                BeginBattle(now, "encounter observed at trigger", position);
                return;
            }

            if (now - _phaseAt > 4.0)
            {
                _phase = PhaseInteract;
                _phaseAt = now;
                _nextPress = now;
                _interactPress = 0;
                Diag.Log($"route: no contact after {4.0:F0}s; trying Interact at " +
                         $"({position.x:F2},{position.y:F2},{position.z:F2})");
            }
            return;
        }

        if (_phase == PhaseInteract)
        {
            RouteAxisX = 0;
            RouteAxisY = 0;
            if (BattleActive())
            {
                BeginBattle(now, "encounter observed after Interact", position);
                return;
            }

            if (now >= _nextPress && _interactPress < 8)
            {
                _interactPress++;
                _nextPress = now + 2.0;
                PulseInteract(now);
                Diag.Log($"route: interact press {_interactPress} t={now:F1} state={state}");
            }

            if (_interactPress >= 8 && now - _nextPress > 3.0)
            {
                GiveUp(now, "no encounter after 8 Interact presses", position);
            }
            return;
        }

        if (_phase == PhaseBattle)
        {
            RouteAxisX = 0;
            RouteAxisY = 0;
            if (!BattleActive())
            {
                _phase = PhaseDone;
                Diag.Log($"route: battle ended t={now:F1} presses={_battlePress}");
                return;
            }

            if (now >= _nextPress && _battlePress < 20)
            {
                _battlePress++;
                _nextPress = now + 1.2;
                PulseInteract(now);
                Diag.Log($"route: battle press {_battlePress} t={now:F1} state={state}");
            }

            if (_battlePress >= 20 && now - _nextPress > 2.0)
            {
                _phase = PhaseDone;
                Diag.Log($"route: battle input done t={now:F1} presses={_battlePress} (waiting for QA)");
            }
        }
    }

    private static void BeginBattle(double now, string reason, Vector3 position)
    {
        RouteAxisX = 0;
        RouteAxisY = 0;
        _phase = PhaseBattle;
        _phaseAt = now;
        _nextPress = now + 2.0;
        _battlePress = 0;
        Diag.Log($"route: battle started t={now:F1} reason='{reason}' " +
                 $"pos=({position.x:F2},{position.y:F2},{position.z:F2})");
    }

    private static void GiveUp(double now, string reason, Vector3 position)
    {
        RouteAxisX = 0;
        RouteAxisY = 0;
        _phase = PhaseDone;
        Diag.Log($"route: route done t={now:F1} reason='{reason}' " +
                 $"pos=({position.x:F2},{position.y:F2},{position.z:F2})");
    }

    private static void PulseInteract(double now)
    {
        _pulseUntil = now + 0.20;
        _downFrame = -1;
        EnsureLocalPlayer();
    }

    private static void EnsureLocalPlayer()
    {
        if (RewiredInput.LocalPlayerId >= 0 || _localPlayerSet > 120) return;
        _localPlayerSet++;
        try
        {
            var spp = Manager<SinglePlayerPlusManager>.Instance;
            var players = spp?.allActivePlayers;
            var me = players is not null && players.Count > 0 ? players[0] : null;
            if (me?.Player is not null)
            {
                RewiredInput.LocalPlayerId = me.Player.id;
                Diag.Log($"route: local Rewired player={RewiredInput.LocalPlayerId}");
            }
        }
        catch (Exception ex)
        {
            Diag.Log("route: local player lookup failed: " + Diag.Describe(ex));
        }
    }

    private static bool BattleActive()
    {
        try
        {
            var epm = Manager<EncounterPlayersManager>.Instance;
            if (epm?.CurrentPlayer is not null) return true;

            var ppm = Manager<PlayerPartyManager>.Instance;
            var encounter = ppm?.Leader?.playerCombatActor?.CurrentEncounter;
            return encounter is not null && (encounter.IsRunning || encounter.PreInitializationDone);
        }
        catch
        {
            return false;
        }
    }

    // ---- Rewired input seam -------------------------------------------------------------------

    /// <summary>Axis override for the local player while the route is walking.</summary>
    internal static float? Axis(string? actionName, int playerId)
    {
        if (!RouteEnabled || playerId != RewiredInput.LocalPlayerId || string.IsNullOrEmpty(actionName)) return null;
        if (actionName.IndexOf("Horizontal", StringComparison.OrdinalIgnoreCase) >= 0) return RouteAxisX;
        if (actionName.IndexOf("Vertical", StringComparison.OrdinalIgnoreCase) >= 0) return RouteAxisY;
        return null;
    }

    /// <summary>Interact pulse for the local player; null means "leave the real input alone".</summary>
    internal static bool? Button(string? actionName, bool down, bool up, int playerId)
    {
        if (!RouteEnabled || playerId != RewiredInput.LocalPlayerId || string.IsNullOrEmpty(actionName)) return null;
        if (actionName.IndexOf("Interact", StringComparison.OrdinalIgnoreCase) < 0) return null;

        var now = Session.Now();
        if (now >= _pulseUntil) return down || up ? (bool?)false : null;

        if (up) return false;
        if (!down) return true;
        if (_downFrame == Time.frameCount) return false;
        _downFrame = Time.frameCount;
        return true;
    }

    // ---- safe readers -------------------------------------------------------------------------

    private static bool InLoadedScene(GameObject? obj)
    {
        try
        {
            if (obj is null) return false;
            var scene = obj.scene;
            return scene.IsValid() && scene.isLoaded;
        }
        catch
        {
            return false;
        }
    }

    private static string SceneName(GameObject? obj)
    {
        try { return obj is null ? "?" : obj.scene.name ?? "?"; }
        catch { return "?"; }
    }

    private static bool ActiveInHierarchy(GameObject? obj)
    {
        try { return obj is not null && obj.activeInHierarchy; }
        catch { return false; }
    }

    private static bool SafeActiveSelf(GameObject? obj)
    {
        try { return obj is not null && obj.activeSelf; }
        catch { return false; }
    }

    private static Vector3 SafePosition(Transform? transform)
    {
        try { return transform is null ? Vector3.zero : transform.position; }
        catch { return Vector3.zero; }
    }

    private static float Distance(Vector3 a, Vector3 b)
    {
        var dx = a.x - b.x;
        var dz = a.z - b.z;
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>Collider fields are read through the proxy object because this project does not
    /// reference UnityEngine.PhysicsModule; adding that reference just for a log line is noise.
    /// GetComponents&lt;Component&gt; is CoreModule and returns the live proxy instances.</summary>
    private static string ColliderText(GameObject? obj)
    {
        try
        {
            if (obj is null) return "none";
            var components = obj.GetComponents<Component>();
            for (var i = 0; i < components.Length; i++)
            {
                var collider = components[i];
                if (collider is null) continue;
                var kind = collider.GetIl2CppType().Name;
                if (kind.IndexOf("Collider", StringComparison.Ordinal) < 0) continue;

                var bounds = ReadBounds(collider);
                var radius = kind.IndexOf("SphereCollider", StringComparison.Ordinal) >= 0
                    ? $" radius={ReadFloat(collider, "radius"):F2}"
                    : "";
                return $"{kind} center=({bounds.center.x:F2},{bounds.center.y:F2},{bounds.center.z:F2}) " +
                       $"extents=({bounds.extents.x:F2},{bounds.extents.y:F2},{bounds.extents.z:F2}) " +
                       $"isTrigger={ReadBool(collider, "isTrigger")} enabled={ReadBool(collider, "enabled")}{radius}";
            }

            return "none";
        }
        catch (Exception ex)
        {
            return "err:" + ex.GetType().Name;
        }
    }

    private static Bounds ReadBounds(object component)
    {
        try
        {
            var value = component.GetType().GetProperty("bounds")?.GetValue(component);
            return value is Bounds bounds ? bounds : default;
        }
        catch
        {
            return default;
        }
    }

    private static bool ReadBool(object component, string name)
    {
        try
        {
            var value = component.GetType().GetProperty(name)?.GetValue(component);
            return value is bool flag && flag;
        }
        catch
        {
            return false;
        }
    }

    private static float ReadFloat(object component, string name)
    {
        try
        {
            var value = component.GetType().GetProperty(name)?.GetValue(component);
            return value is float number ? number : -1f;
        }
        catch
        {
            return -1f;
        }
    }

    private static string Path(Transform? transform)
    {
        try
        {
            var builder = new StringBuilder(96);
            var current = transform;
            var depth = 0;
            while (current is not null && depth++ < 24 && builder.Length < 160)
            {
                if (builder.Length > 0) builder.Insert(0, '/');
                builder.Insert(0, current.name);
                current = current.parent;
            }

            return builder.ToString();
        }
        catch
        {
            return "?";
        }
    }

    private static string SafeObjectName(UnityEngine.Object? obj)
    {
        try { return obj is null ? "" : obj.name ?? ""; }
        catch { return ""; }
    }

    private static bool SafeBool(Func<bool> read)
    {
        try { return read(); }
        catch { return false; }
    }

    private static T? Safe<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch { return null; }
    }

    private static int SafeCount<T>(Func<Il2CppSystem.Collections.Generic.List<T>?> read)
    {
        try
        {
            var list = read();
            return list is null ? -1 : list.Count;
        }
        catch
        {
            return -1;
        }
    }
}

/// <summary>Tick driver: runs after the plugin's own Update so GameSync has refreshed the body.</summary>
[HarmonyPatch(typeof(Ticker), "Update")]
internal static class BattleEntryTickPatch
{
    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void Postfix() => BattleEntry.Tick();
}

internal static class BattleEntryAxisPatches
{
    [HarmonyPatch(typeof(Player), nameof(Player.GetAxis), new[] { typeof(int) })]
    internal static class GetAxisId
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, int actionId, ref float __result)
        {
            var value = BattleEntry.Axis(RewiredInput.ActionName(actionId), __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetAxisRaw), new[] { typeof(int) })]
    internal static class GetAxisRawId
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, int actionId, ref float __result)
        {
            var value = BattleEntry.Axis(RewiredInput.ActionName(actionId), __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetAxis), new[] { typeof(string) })]
    internal static class GetAxisName
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, string actionName, ref float __result)
        {
            var value = BattleEntry.Axis(actionName, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButton), new[] { typeof(int) })]
    internal static class GetButtonId
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, int actionId, ref bool __result)
        {
            var value = BattleEntry.Button(RewiredInput.ActionName(actionId), down: false, up: false, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButtonDown), new[] { typeof(int) })]
    internal static class GetButtonDownId
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, int actionId, ref bool __result)
        {
            var value = BattleEntry.Button(RewiredInput.ActionName(actionId), down: true, up: false, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButtonUp), new[] { typeof(int) })]
    internal static class GetButtonUpId
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, int actionId, ref bool __result)
        {
            var value = BattleEntry.Button(RewiredInput.ActionName(actionId), down: false, up: true, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButton), new[] { typeof(string) })]
    internal static class GetButtonName
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, string actionName, ref bool __result)
        {
            var value = BattleEntry.Button(actionName, down: false, up: false, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButtonDown), new[] { typeof(string) })]
    internal static class GetButtonDownName
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, string actionName, ref bool __result)
        {
            var value = BattleEntry.Button(actionName, down: true, up: false, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.GetButtonUp), new[] { typeof(string) })]
    internal static class GetButtonUpName
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Player __instance, string actionName, ref bool __result)
        {
            var value = BattleEntry.Button(actionName, down: false, up: true, __instance.id);
            if (value is not null) __result = value.Value;
        }
    }
}
