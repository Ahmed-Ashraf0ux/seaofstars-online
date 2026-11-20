# S5 — map transitions and save transfer: implementation contract

Status: **contract / read-only recon**. The game was not launched, `src/` and `tools/` were not
edited, no save under `D:\Games\Sea of Stars` or `%USERPROFILE%\AppData\LocalLow` was opened for
writing, and nothing was committed. The only new file is this document.

Target: Sea of Stars build **2.0.58728** (Unity 2021.3.25f1, IL2CPP), the build the repo is pinned
to. Planned production files: `src/SeaOfStarsOnline/LevelTravel.cs`,
`src/SeaOfStarsOnline/SaveTransfer.cs` (roadmap S5). This document is their contract.

Provenance of every claim below:

| Source | Used for |
|---|---|
| `D:\sos-game\BepInEx\interop\*.dll` (Mono.Cecil) | type/member surface exactly as the plugin sees it |
| `D:\seaofstars-online\local\dump\{dump.cs,script.json,stringliteral.json}` (Il2CppDumper, 204 566 methods) | constants, field offsets, method RVAs |
| `D:\sos-game\GameAssembly.dll` (read-only PE + Capstone) | direct-call graph (E8 rel32 scan) and short method bodies |
| `D:\seaofstars-online\local\save-backup-pre-two-client\*.sos` | on-disk save format, measured |
| repo `src/`, `docs/slice-s4-story.md`, `docs/architecture.md` | integration surface and conventions |

The dump and the binary agree: every method address in `script.json` was resolved inside
`GameAssembly.dll` and disassembled as real code, so `dump.cs` is the dump of this exact build.

Call-graph caveat: the scan follows **direct `call rel32`** edges from every byte of the `.text` and
`il2cpp` executable sections and attributes each edge to the nearest preceding method start. It is
exact about the target address and approximate about the caller (generic code folding and jump tables
produce a few bogus callers). Statements about *semantics* of native bodies remain **[INFERENCE]**:
bodies are readable, but they are unoptimised IL2CPP C++ where a `call` proves "this method calls
that method", not "this is why".

---

## 1. What S5 owns

1. **Map transitions.** The host decides a level change (door, level-loading zone, in-level
   teleport). Every other client lands in the same level, at the same entrance/spawn, and never runs
   a second, independent transition.
2. **Save transfer.** A guest that joins without the host's state receives the host's save slot over
   the wire and reaches the host's state with **no write to the host's files and no write to the
   guest's user slots**.

Not S5: story effects (S4), encounters (S2), actors (S3), inventory *contents* after a change,
cutscene replay, world-map streaming internals, boats/diving (pinned to S5 by S4 §6.3 but out of
scope here — see decision 6), and a second simulation on the guest.

---

## 2. Verified game surface

### 2.1 How the game represents "a level"

| Type | Members S5 uses | Notes |
|---|---|---|
| `LevelReference` (struct) | `levelDefinitionGuid` (string), `None`, `TitleScreen`, `WorldMap2`, `EditModeScenes`, `GetLevelId()` | the **stable identity of a map** across machines; the save stores it as `checkpointData.level` |
| `LevelDefinition : ScriptableObject` | `levelId`, `levelReference`, `sceneList` (`List<string>`), `soundBanksToLoad` | `sceneList` is **scene names**, not a single scene; a level is several scenes loaded additively |
| `LevelEntranceIdReference` (struct) | `guid` (string), `Empty`, `GenericEntranceA..D` | **stable identity of a door/entry point** |
| `LevelEntrance : MonoBehaviour` | `levelEntranceId`, `playerOrientation` | the transform on the object is the spawn; registered in `LevelManager.currentLevelEntrances` |
| `CheckpointData` (struct, 0x20 bytes) | `savepointId` (`ESavepointId`, int-backed), `position` (`Vector3`), `level` (`LevelReference`), `playerOrientation` (int), `isBoat` | what a save remembers about "where the party is" |
| `GameplayLevelInitializerParams : LevelInitializerParams` | `levelEntrance`, `SavepointId`, `initializationAction`, `spawnPositionSet`, `spawnPosition`, `playerOrientation`, `saveOnInitialization`, `isBoat` | **the actual spawn contract** for a gameplay level load |
| `LevelInitializer : MonoBehaviour` | `InitLevel(LevelReference, Scene, List<Scene>, LevelInitializerParams)`, `onLevelInitDone`, `UnloadLevel` | one per level; `GameplayLevelInitializer` is the gameplay one |
| `GameplayLevelInitializer : LevelInitializer` | `LastLevelEntrance` (static), `LastSavepointId` (static), `partyPrefab`, `initializationTree`, `levelStartCutsceneTree`, `additiveLevelLoaders` | called from `LoadParty()` → `PlayerPartyManager.LoadParty`, `SceneManager.MoveGameObjectToScene`, `PlayerPartyManager.GroundParty`, `SinglePlayerPlusManager.SetLevelLoadingSafePosition`, `TeleportFollowerPositioner.PositionFollowersAroundPlayer`; finished in `FinishLevelInitialization()` → `UpdateCheckpointData`, `SaveManager.SaveLoadedSaveSlot`, `SetupSinglePlayerPlus`, `ShowPlayerIdIcons`, level cutscene starter, zone-entry screen |

Consequences for the wire: **do not send a Unity scene name as the transition identity.** Scene names
are per-level implementation detail (`Mooncradle_Art` plus an additive `Mooncradle_Gameplay` in the
lab), and the active scene changes to `Empty` mid-load. Send `levelDefinitionGuid` (+
`LevelEntranceIdReference.guid` when the host used a door) and let each machine resolve its own
scenes.

### 2.2 The transition machinery

Three distinct things are called "teleport" in this build. S5 must handle each separately.

**A. Level change through a door — `LevelLoadingZone : Teleporter`**

| Type | Members that matter |
|---|---|
| `LevelLoadingZone` | `level : LevelReference`, `levelEntrance : LevelEntranceIdReference`, `beforeLoadTreeController`, `Teleport()` (override, slot 10), `TeleportOrLoadLevel()` (private), `OnLevelLoaded()`, `AdditiveLevelLoaderController_OnLevelChangeCompleted()` |
| `WorldMapLevelLoadingZone : LevelLoadingZone` | `showLevelName`, `levelNameObject` — same load path on the world map |

Verified call graph (binary scan):

```
LevelLoadingZone.TeleportOrLoadLevel
  ├─ AdditiveLevelLoaderController.IsLevelLoaded(level)
  ├─ LevelManager.LoadLevel(LevelLoading)          // level not resident → full load
  └─ AdditiveLevelLoaderController.ChangeCurrentLevel(level, levelEntrance, bool)
                                                    // level already resident → additive switch
LevelLoadingZone.TeleportOrLoadLevel → LevelManager.LoadLevel
```

That branch is the single most important fact in this section: **a door is either a full level load
or an additive level switch**, decided at runtime by `AdditiveLevelLoaderController.IsLevelLoaded`.
The lab map is the additive case (`Mooncradle_Art` / `Mooncradle_Gameplay`), so a contract that only
handles `SceneManager.LoadScene` would never fire on the only map the lab can reach.

**B. Full level load — `LevelManager` / `LevelLoader` / `SceneLoader`**

| Type | Members |
|---|---|
| `LevelManager : Manager<LevelManager>` | `LoadLevel(LevelLoading)`, `LoadEmptyScene()`, `DoLevelLoading()`, `ShowTransitionScreen(ref LevelLoading)`, `OnTransitionInDone(View)`, `OnLevelLoaded(LevelReference, List<Scene>)`, `CurrentLevel`, `MainLevel`, `LoadingLevel`, `CurrentLevelInfo`, `checkpointData`, `UpdateCheckpointData(ESavepointId, Vector3, int)`, `UpdateCheckpointData(CheckpointData)`, `currentLevelEntrances`, `GetLevelEntrance(LevelEntranceIdReference)`, `onLevelLoaded` / `onBeginLevelLoading` / `onLevelLoadingRequested` |
| `LevelLoading` (struct) | `levelToLoad`, `customScenesToLoad`, `showTransition`, `transitionType` (`Type`), `transitionScreen` (`View`), `removeTransitionWhenDone`, `transitionScreenParams` (`IViewParams`), `initializerParams`, `currentlyLoading` |
| `LevelLoader` | `LoadLevel(LevelReference, LevelInitializerParams)`, `LoadLevel(LevelReference, List<string>, LevelInitializerParams)`, `StartLoadingScenes()`, `OnSceneReadyForActivation`, `ActivateScenes()`, `OnSceneLoaded`, `InitializeCurrentLevel()`, `UnloadLevel`, `scenesToLoad`, `loadedScenes`, `mainSceneName`, `levelIsLoadedAdditive` |
| `SceneLoader` | `LoadScene(string sceneName, bool allowSceneActivation)`, `UnloadScene(Scene)`, `onSceneLoaded`, `IsLoaded`, `SceneToLoad` |
| `SceneAsyncOperation` (struct) | wraps either an `AsyncOperation` **or an Addressables `AsyncOperationHandle<SceneInstance>`** |
| `LoadingScreen : View` + `LoadingScreenParams` | the fade/loading view; `LoadingScreenParams(inDuration, outDuration)`; `IsFadeInCompleted()`, `FadeOutAndPool()`; `SaveManager_OnSaveSlotLoaded` |
| `ColorFadeTransitionScreen`, `LogoTransitionScreen`, `SkipCutsceneTransitionScreen` | other `View` transitions used by teleports/cutscenes |

Verified call graph for a full load:

```
LevelManager.LoadLevel(LevelLoading)
  ├─ GetLevelDefinition(levelToLoad)
  ├─ StopLevelMusic()
  ├─ LoadEmptyScene()            // SceneLoader.LoadScene(...) — active scene becomes "Empty"
  ├─ ShowTransitionScreen(ref LevelLoading)   // LoadingScreen (or transitionType)
  └─ onTransitionInDone → DoLevelLoading() → LevelLoader.LoadLevel(...)
LevelLoader.StartLoadingScenes() → SceneLoader.LoadScene(sceneName, allowSceneActivation)
SceneLoader.LoadScene → (Addressables scene provider) → SceneManager.LoadSceneAsync
```

The only callers of `UnityEngine.SceneManagement.SceneManager.LoadSceneAsync` found in the binary are
inside Unity's Addressables provider (`SceneProvider.SceneOp.InternalLoadScene`). Every game method
reaches scenes through `SceneLoader.LoadScene`; the direct `SceneLoader.LoadScene` callers are
`LevelLoader.StartLoadingScenes`, `LevelManager.LoadEmptyScene`, and four cutscene/minigame loaders
(`LevelUpSequence`, `CircusLevelUpSequence`, `UltimateMoveCutscenePlayer`, `WheelsManager`).
**[INFERENCE]** level scenes are Addressable addresses equal to the names in
`LevelDefinition.sceneList`.

`LevelManager.LoadLevel` callers in the binary (all of them): `TitleSequenceManager.BootNewGame`,
`TitleSequenceManager.ContinueSaveFile`, `SaveSelectionScreen.LoadSaveFile`, `LevelLoadingZone.
TeleportOrLoadLevel`, `LevelManager.OnTransitionScreenLoaded`, `LevelLoader.WaitBeforeLoading`
coroutine, `GameOverScreen.OnBackToTitle` and its `OnContinue`, `PauseMenu.OnReturnToTitlePopup
Answered`, `LoadLevelNode`, `ReturnToTitleScreenNode`, `SaveEndGameNode.LoadSave`, `DemoReturnToTitle`
`ScreenNode`, `DemoDRMInitializer.LoadTitleScreen`, `RuntimeInitializer.LoadTitleScreen`, `DemoChroma`
`ticApparitionDeath.ReturnToTitleCoroutine`, `YeetTransitionLoadLevelState.LoadLevel`.
That list is the allowlist/denylist S5's suppression has to reason about (§6.3).

**C. In-level teleport (same level, no scene change) — `InLevelTeleporter : Teleporter`**

| Type | Members |
|---|---|
| `Teleporter` (base) | `Teleport()`, `CallOnTeleport()`, `Update()`, `OnTriggerEnter/Exit`, `playersInTrigger`, `playersTeleporting`, `ongoingTeleports`, `teleporting`, `IsTeleporting`, `requireInput`, `allowAdditionalPlayers`, `playerBehaviour` (`ETeleportPlayerBehaviour`: `doNothing`, `enterCinematicState`, `moveTowardsPoint`), `moveTowardsPoint`, `onTeleport`, `onTeleportPlayerDone`, `onTeleportTransitionInDone`, `ValidateTriggerEnter`, `AddCharacterToTeleport`, `AreAllCharactersReadyForTeleport` |
| `InLevelTeleporter` | `teleportPosition : Transform`, `teleportLookDirection`, `lookDirectionSetting`, `beforeTeleportWait`, `showTransition`, `removeTransition`, `teleportCamera`, `teleportLeader`, `teleportFollowers`, `transitionScreen` (`ColorFadeTransitionScreen`), `currentTeleportDestination`, `beforeTeleportTreeController`, `afterTeleportTreeController`, `afterTeleportFunctionSequence`, `onTeleportPlayer(Complete)`, `onTeleportCompleted`, `Teleport()`, `TeleportCharacter(PlayerController, bool)`, `TeleportFollowers()`, `GetTeleportPosition()`, `GetTeleportLookDirection()` |
| `WorldMapInLevelTeleporter : Teleporter` | `Teleport()`, `StartTeleport()`, `TeleportParty()` coroutine |
| `LostWoodsInLevelTeleport : InLevelTeleporter` | `successTeleportDestination` / `failTeleportDestination`, `teleportId` (minigame-specific) |
| `TeleportIndividualCharacterTrigger : PlayerCollisionTrigger` | `teleport : InLevelTeleporter`, `cameraBlendDuration`, FX prefabs |
| `TeleportDestination` | `teleportState` (`ETeleportState`: Dynamic, Grounded, Swimming, Falling, Cutscene, Climbing, PreviousState), `GetPlayerStateAtDestination`, `cutsceneFollowerPosition` |

`InLevelTeleporter` carries **no stable id** — only a `Transform teleportPosition`. Its identity over
the wire can only be the destination position (or scene-local ordering), which is why decision 5 asks
whether in-level teleports are in scope for S5 v1.

**D. The additive level switch — `AdditiveLevelLoaderController`**

| Member | Why it matters |
|---|---|
| `ChangeCurrentLevel(LevelReference, LevelEntranceIdReference, bool)` | the additive door path; enables one level's content, disables the other |
| `IsLevelLoaded(LevelReference)`, `RegisterLevelLoaded(...)`, `GetLevelByScene(Scene)` | decides load vs switch |
| `MainLevel`, `CurrentLevel`, `SetMainLevel`, `RefreshMainLevel` | which level is "current" |
| `ShowTransition()`, `OnTransitionInDone(View)`, `DoChangeLevel()`, `OnEnablingLevelCompleted()` | the fade + content swap |
| `TeleportPlayerAndCamera()`, `GetTeleportPosition()`, `GetTeleportLookDirection()`, `TeleportLeader()`, `TeleportFollowers()`, `InitPlayerState`, `CompleteTeleport()`, `_CompleteTeleport()` | the party placement after the switch — **this is where spawn equality comes from** |
| `onLevelChangeCompleted`, `isChangingLevel`, `transitionScreen` (`LoadingScreen`), `nextLevelInfo` | completion signal and re-entrancy guard |
| `AdditiveLevelLoader` | per-level loader: `levelReference`, `LoadLevel()`, `UnloadLevel()`, `isLevelLoaded`, `loadedScenes` |

Whether the third `ChangeCurrentLevel` argument is "show transition" or "is teleport" is
**[INFERENCE]** — the call site sets it from a branch in `TeleportOrLoadLevel`. The implementer must
read it once in a debug run and log it; it does not change the contract, only the visual.

### 2.3 The co-op teleport path (why a host transition can stall)

Verified call graph:

```
Teleporter.Update
  ├─ OnTriggerEnter(collider)                       // party members register as they enter
  ├─ PlayerInputs.GetInteractDown / requireInput     // press-to-use doors
  ├─ AddCharacterToTeleport(character)
  │     └─ ApplyPlayerTeleportBehaviour(character)
  └─ AreAllCharactersReadyForTeleport() → Teleport()
SinglePlayerPlusManager.StopCharacterTeleport
  └─ SinglePlayerPlusTeleportHandler.{IsInTeleport, StopTeleporting, ReturnToSafePosition, SetSafeState}
SinglePlayerPlusTeleportHandler
  ├─ Init(PlayerPartyCharacter), OnEnterTeleporter(Teleporter), ForceTeleport()
  ├─ ReturnToSafePosition(), ReturnToSafePositionWorldMap(), SetSafeState()
  ├─ safePositions, currentTeleporter, spawnOutDelay, SpawnOutPlayerCoroutine()
  └─ IsInTeleport()
SinglePlayerPlusWaitingForTeleportState : PlayerState
  ├─ leaderTeleportDelay, timeUntilTeleport, teleportStarted, CanFillTeleportMeter()
  ├─ StateEnter → SinglePlayerPlusTeleportHandler.ShowTeleportIcon(), ID icon hide, Follower.SnapOnFollowTarget
  └─ StateExecute → CanFillTeleportMeter(), IsAnyCharacterInCinematicState(), Teleporter.IsTeleporting
```

So on the **host** machine, which runs both bodies (its own and the remote slot's), a door waits for
the characters the game considers "players" to be ready. `SinglePlayerPlusWaitingForTeleportState`
exists precisely so a second local player lags the leader by `leaderTeleportDelay` and is pulled
along; `ReturnToSafePosition` is the game's own recovery when a second player is left behind.
This is native behaviour the mod inherits for free — and the reason S5 does **not** need to move the
peer's body to the door by hand, as long as the peer's body is the game's own co-op slot (it is).

What S5 must not do: let that same native machinery run a **second** transition on the guest machine
whenever the replicated host body happens to walk into the same trigger there. Both machines run both
bodies, so the guest's local `Teleporter` sees the host's body enter at the same moment the host does.

### 2.4 The save surface

**`SaveManager : Manager<SaveManager>`** — constants read from `dump.cs`:

```
MAX_SAVE_SLOT     = 9          // user slots 0..8  [INFERENCE: index range]
TEMP_SLOT_INDEX   = 99         // the game's own temp slot (present in the lab index file)
INDEX_FILENAME    = "SOS_SaveDataIndex"
OPTIONS_FILENAME  = "SOS_Options"
SAVE_PREFIX       = "SOS_SaveSlot"
AUTO_SAVE_PREFIX  = "Autosave_"
INVALID_SLOT_INDEX= -1
```

Methods that matter:

| Member | Behaviour (verified where noted) |
|---|---|
| `SaveData` (`SaveData.saveSlots`, `autoSaveSlots`, `saveDataIndex`, `optionsSaveData`) | the in-memory table |
| `LoadedSaveGameSlot`, `LoadSaveSlot(int)`, `LoadSaveSlot(SaveGameSlot)`, `LoadSaveSlotAndSetLastIndex(SaveGameSlot)` | `LoadSaveSlot(int)` is a 0x30-byte thunk: `GetSaveSlot(i)` then tail-call to `LoadSaveSlot(slot)`; the `SaveGameSlot` overload calls **`SaveGameSlot.Load()`**, then a virtual invoke **[INFERENCE: sets `LoadedSaveGameSlot` and fires `onSaveSlotLoaded`]** |
| `SaveGameSlot.Load()` | **applies a save to the live managers**: `PlayerPartyManager.ClearFollowers` + `ChangeLineup(PartyLineup)`, `ProgressionManager`, `InventoryManager`, `CurrencyManager`, `RelicManager`, `CharacterStatsManager`, `Sabotage.Blackboard.BlackboardManager.SetBlackboard`, `GPIStateManager.SetGPIStateSaveDatas`, `LootManager`, `GatheringManager`, `AchievementManager`, `ActivityManager`, `CodexStatsManager`, `CodexManager`, `QuizMiniGameManager`, `PirateMusicManager`, `TODManager`, `VideoPlayerManager`, `SpeedrunManager`, `ThroesOfTheWatchmakerManager`, `CryptSaveManager` — then the `Fix*` migrations |
| `SaveGameSlot.UpdateData(bool incrementSaveCount)` | the inverse: collects live manager state into the slot (`GetSaveData()` calls on the same managers) |
| `CreateNewSaveSlot(int)`, `CreateTemporarySaveSlot()`, `CreateNewAutoSaveSlot(int)` | `saveId = SAVE_PREFIX + index`, new slot, `SetDefaultValues()` |
| `SetSaveSlotAtIndex(int, SaveGameSlot)`, `SetAutoSaveSlotAtIndex(int, SaveGameSlot)`, `GetSaveSlot(int)`, `GetAutoSaveSlot(int)`, `SaveSlotExists(int)`, `GetCreatedSlotCount(bool)` | in-memory table access; `SetSaveSlotAtIndex` bounds-checks the existing list |
| `SaveLoadedSaveSlot()`, `SaveSlotFile(SaveGameSlot)`, `SaveAutoSaveSlotFile(SaveGameSlot)`, `CopySaveToSlotIndex(SaveGameSlot, int, bool)`, `SaveDataIndex()`, `SaveOptions()`, `AutoSave()`, `DoActualSaving()` | persistence; `SaveLoadedSaveSlot` = `UpdateData()` then a background `SaveLoadedSaveToSlotIndex` write |
| `LoadSaveData()`, `UnloadSaveSlotData()`, `GetSavedDataFromBA<T>(byte[])`, `BAToJson(byte[])`, `JsonToBA(string)` | the codec (below) |
| `CanSave()`, `CanUseContinue()`, `DisableSave(string)`, `EnableSave(string)`, `ForceEnableSave()`, `saveDisabled`, `saveDisablers` | the **save gate** — the supported way to stop any write on a guest |
| `GetMostRecentOrLastSelectedSaveSlot(bool)`, `GetMostRecentSaveSlot(bool)`, `lastSelectedSlotIndex` | title-screen "Continue" selection |
| `Clone(SaveGameSlot)` | deep copy, used by the copy-slot path |

**`SaveGameSlot`** (position in memory from `dump.cs`): `saveId` (0x10), `slotIndex` (0x18),
`saveVersion` (0x1C), `saveIterations` (0x20), `deathCount` (0x24), `timestamp` (0x28), `empty`
(0x30), `lastUsedEntranceId` (0x38), `partyProgressData` (0x40), `circusProgressData` (0x48),
`characterData` (0x50), **`checkpointData` (0x58, 0x20 bytes)**, `disableGameMenuSaveData`,
`progressionSaveData`, `blackboardDictionary`, **`gpiStateSaveDatas` (string)**, `gatheringManager
SaveData`, `lootManagerSaveData`, `boatManagerSaveData`, `achievementSaveData`, `activitySaveData`,
`codexStatsManagerSaveData`, `codexManagerSaveData`, `inventorySaveData`, `currencySaveData`,
`relicSaveData`, `throesOfTheWatchmakerSaveData`, `quizSaveData`, `pirateMusicSaveData`,
`characterStatsSaveData`, `todSaveData`, `playerPartyManagerSaveData`, `mainCharacter`, `leader`,
`currentParty`, `shelvedParty`, `combatParty`, `cargoParty`, `guestPartyMembers`,
`cryptSaveManagerSaveData`, `videoPlayerManagerSaveData`, `speedrunManagerSaveData`, `isAutoSave`.
Methods: `SetDefaultValues()`, `Create()`, `Load()`, `UpdateData(bool)`, `Clear()`, `IsEmpty()`,
`IsFromNewerVersion()`, `GetTimestamp()`, `GetCurrentParty()`, `RunSaveSlotUpdateScripts()`.
`saveVersion` in the lab file is **4**.

**On-disk format (measured, not inferred).** The three files in
`local/save-backup-pre-two-client/` decode as:

```
SOS_SaveSlot0.sos     14 001 B  AF 6D 7B 22 …   0xAF,0x6D = 7-bit varint 13 999 = JSON length
SOS_SaveSlot99.sos    13 478 B  A4 69 7B 22 …   0xA4,0x69 = 13 476
SOS_SaveDataIndex.sos     76 B  4B 7B 22 …      0x4B    = 75
```

i.e. **`BinaryWriter.Write(string)` (7-bit encoded byte count, then UTF-8 JSON)** and nothing else.
The payload is `JsonUtility` JSON, so the field names equal the `SaveGameSlot` field names
(`{"saveId":"SOS_SaveSlot0","slotIndex":0,"saveVersion":4,…}`). Index content:
`{"saveSlotFiles":["SOS_SaveSlot99","SOS_SaveSlot0"],"autoSaveSlotFiles":[]}` — file names **without**
the `.sos` extension.

There is **no checksum, no encryption, no compression** in this format: `"checksum"`, `"crc"` and
`"backup"` do not occur in 16 032 string literals, and no hash field exists on `SaveGameSlot`. (The
`md5*` literals are BCL/HTTP, not save.) Integrity is whatever the transport gives us; S5 must add a
wire hash of its own (§4).

Verified write/read pipeline (call edges):

```
save:  SaveManager.SaveSlotFile / DoActualSaving / SaveDataIndex state machine
         └─ UnityEngine.JsonUtility.ToJson(slot) → SaveManager.JsonToBA(json) → SaveLoad.SaveFile(bytes, name)
              └─ SaveLoadStandalone.SaveFile: File.WriteAllBytes(string.Concat(dir, name), bytes)
load:  SaveManager.LoadSaveData state machine
         └─ SaveLoad.LoadFile(name) → SaveLoadStandalone.LoadFile: File.Exists + File.ReadAllBytes
         └─ SaveManager.GetSavedDataFromBA<T>(bytes) → BAToJson(bytes) → UnityEngine.JsonUtility.FromJson<T>
```

`SaveLoadStandalone.SAVESLOT_FILENAME = ".sos"`; the directory is composed in `SaveManager.Initialize`
with `System.IO.Path.Combine` (the standalone root is `Application.persistentDataPath`, i.e.
`%USERPROFILE%\AppData\LocalLow\Sabotage Studio\Sea of Stars` — **[INFERENCE]**, from the lab's own
save location and the `Path.Combine` in `Initialize`). **`saveDataMaxSize` is a runtime field filled
from `SaveLoadInit.maxSaveDataSize`**; its value was not read, so §4 caps the blob conservatively.

The intended title-time load, verified end to end:

```
TitleScreen.WaitAndContinueGame (coroutine)
  ├─ SaveManager.GetMostRecentOrLastSelectedSaveSlot(...)
  ├─ SaveManager.LoadSaveSlot(slot)                    // applies the slot to the managers
  └─ TitleSequenceManager.ContinueSaveFile(slot)       // public static
        └─ PrepareLoadingSaveFile(slot) → LevelLoading
        └─ LevelManager.LoadLevel(LevelLoading)
```

`TitleSequenceManager.PrepareLoadingSaveFile(SaveGameSlot)` (body read):

- `LevelLoading.levelToLoad` ← `saveSlot.checkpointData.level` (`LevelReference`)
- `showTransition = true`, `removeTransitionWhenDone = true`
- `transitionType` ← `LoadingScreen`, `transitionScreenParams` ← `LoadingScreenParams(in: 2 s, out: 3 s)`
  (`0x40000000`, `0x40400000`)
- `initializerParams` ← `GameplayLevelInitializerParams` with `SavepointId` ←
  `checkpointData.savepointId`, `spawnPosition` ← `checkpointData.position`,
  `spawnPositionSet = true`, `playerOrientation` ← `checkpointData.playerOrientation`.
  **`levelEntrance` is not set** — a save restore spawns at the checkpoint position, not at a door.

`SaveSelectionScreen.LoadSaveFile` does the same pair (`SaveManager.LoadSaveSlot` then
`LevelManager.LoadLevel`), and `TitleScreen.OnContinue()` — the entry point the mod already uses for
`SOSO_LOAD_SLOT` (`src/SeaOfStarsOnline/Plugin.cs:98-116`) — selects the slot via
`GetMostRecentOrLastSelectedSaveSlot`, i.e. **the most recent save, not a chosen one**. That matters
for the guest: `OnContinue` can silently pick the guest's own newer slot.

### 2.5 What is not readable from files

- The **value** of `SaveManager.saveDataMaxSize` (runtime), and `SaveGameSlot.CURRENT_SAVE_VERSION`
  (static readonly, set in `.cctor`). Both are observable at runtime in one line of log.
- The semantics of the third `AdditiveLevelLoaderController.ChangeCurrentLevel` argument.
- Whether `SaveManager.DisableSave("…")` also suppresses `SaveLoadedSaveSlot()` (it gates `CanSave()`;
  `FinishLevelInitialization` calls `SaveLoadedSaveSlot` unconditionally). **[INFERENCE]** that the
  save thread checks the gate — this must be proven in the acceptance run (assertion E5).
- The scene contents of any level: there is still **no asset dump** (see `docs/lab-map.md` §1). S5
  never needs scene contents, only guids and transforms.
- Whether `LevelManager.GetLevelEntrance(id)` resolves for every door in every level; the lab map has
  no cross-level door within reach, so the first acceptance run needs a door the bot can reach
  (decision 4).

---

## 3. Authority model

### 3.1 One authority

- The lobby owner (`session.Transport.IsOwner`, `LocalPlayerIndex == 0`) is the **travel authority**
  and the only **save owner**.
- A guest never decides a level change. It may *ask* (`MsgTravelRequest`) when the player it controls
  walks into a door; the host answers with a commit or a reject.
- A commit from a peer whose `PeerInfo.Index != 0` is dropped and logged
  `travel: dropped reason=nonhost type=… peer=…`. A save blob is never sent guest-to-guest.
- The host applies nothing from a peer's save. Save transfer is strictly host → guest, only after the
  guest asks, only while the guest is at the title screen.

### 3.2 State machine (per client)

```
idle ──(host: local door/zone fires)──▶ committing ──(send commit)──▶ awaiting_ready
  ▲                                        │                              │
  │◀──────────── ready / 30 s timeout ─────┴──────────────────────────────┘
guest: idle ──(commit received)──▶ applying(load|switch) ──▶ ready ──▶ idle
guest: idle ──(local door fires)──▶ requesting ──(commit | reject)──▶ applying | idle
```

While `committing`/`applying` the host suppresses nothing and the guest suppresses all local
transitions (§6.3). `busy` is per peer, not global, so one slow guest cannot block the host's next
door forever — after 30 s the host proceeds and logs `travel: ready timeout seq=… peer=…`.

### 3.3 Ordering and idempotence

- The host owns one monotonic `commitSeq` (`uint`) for travel and one `saveSeq` (`uint`) for saves.
- A peer applies a commit only if `commitSeq > appliedCommitSeq`; a duplicate is a no-op that still
  answers `MsgTravelReady` with the current state, so the host can converge a lost reply.
- A save blob is applied only if `saveSeq > appliedSaveSeq` **and** the reassembled payload matches
  `wireHash`. A duplicate answers `MsgSaveAck status=already`.
- Everything below is on the reliable control channel (1), so ordering is the transport's; the seq
  numbers exist for idempotence and late joiners, not for reordering.

---

## 4. Wire contract

Frames stay `'S'`, `Session.ProtocolVersion` (2), `type`, body. **Do not bump `ProtocolVersion`** —
unknown types are already ignored by older builds (`Session.cs:236-250`). All S5 messages use the
existing **control channel 1, reliable**. `Session.Frame` is private; `LevelTravel`/`SaveTransfer`
build the 3-byte header exactly as `StorySync` does.

> **Id collision to resolve first.** `docs/slice-s4-story.md` §4 says "51–55 reserved" but the
> integrated `StorySync.cs` uses **51** for `MsgLoot` and its `Handles` range is 48..51
> (`StorySync.cs:29-32,56`). S5 therefore starts at **52** and claims 52–58; S4's doc needs a
> one-line correction (decision 8). Nothing else in the tree uses 52+.

| Type | Name | Direction | Purpose |
|---|---|---|---|
| 52 | `MsgTravelCommit` | host → peers | the decision: go to this level/entrance/spawn |
| 53 | `MsgTravelReady` | peer → host | applied (or failed) + peer's resulting level and party position |
| 54 | `MsgTravelRequest` | peer → host | a player on this client walked into a door |
| 55 | `MsgTravelReject` | host → peer | request refused, with reason |
| 56 | `MsgSaveRequest` | peer → host | ask for the current save blob |
| 57 | `MsgSaveChunk` | host → peer | one chunk of the save blob |
| 58 | `MsgSaveAck` | peer → host | blob applied / rejected, with reason |

Dispatcher: `LevelTravel.Handles(type) => type >= 52 && type <= 55`,
`SaveTransfer.Handles(type) => type >= 56 && type <= 58`; `Session.OnEnvelope` calls them from the
same `default:` arm as `EncounterSync`/`StorySync`/`ActorSync`, **before** `ActorSync.TryHandle`
(which returns false for unknown types anyway).

Chunking constants are copied from `StorySync` (`StorySync.cs:34-36`): `MaxFrameBody = 59900`,
save chunk = `59900 - 24 = 59876`.

### 4.1 `MsgTravelCommit` (52)

```
u32 commitSeq              // monotonic per host session
u32 hostSceneHash          // Session.HashScene(active scene) at commit; often "Empty" — debug only
u8  kind                   // 0 full level load, 1 additive level switch, 2 in-level teleport
u8  flags                  // bit0 hasEntrance, bit1 hasSpawn, bit2 isBoat, bit3 warpParty
u16 levelGuidLen;  bytes levelGuid       // LevelReference.levelDefinitionGuid, UTF-8
u16 entranceLen;   bytes entranceGuid    // LevelEntranceIdReference.guid, "" when hasEntrance=0
u16 sceneNameLen;  bytes sceneName       // human-readable, for logs only
i32 savepointId            // ESavepointId (int-backed); 0 = NONE
f32 sx, sy, sz             // spawn position (hasSpawn)
i32 orientation            // 0..3 look direction, as LevelEntrance.playerOrientation
```

Rules: `kind=0`/`1` require `levelGuidLen > 0`; `kind=1` additionally requires `hasEntrance` (the
additive switch takes the entrance, not a position); `kind=2` requires `hasSpawn` and an empty level
guid. Reject a message whose strings exceed 512 bytes or whose `levelGuid` is empty for kind 0/1.
Body ≤ 2 KiB.

### 4.2 `MsgTravelReady` (53)

```
u32 commitSeq
u8  status                 // 0 ok, 1 load failed, 2 timeout, 3 wrong level, 4 wrong spawn
u32 peerSceneHash          // after apply
u16 levelGuidLen; bytes levelGuid        // the peer's LevelManager.CurrentLevel after apply
f32 x, y, z                // leader position after spawn
i32 orientation
u16 detailLen; bytes detail              // free text for the log; ≤ 240 bytes
```

The host logs it and, if `status != 0`, keeps the `diff=1` flag for that peer until the next good
ready (mirroring S4's `verify fail` behaviour).

### 4.3 `MsgTravelRequest` (54)

```
u32 requestSeq             // per peer
u8  kind                   // as in 52
u16 levelGuidLen; bytes levelGuid
u16 entranceLen;  bytes entranceGuid
u32 peerSceneHash
f32 x, y, z                // where the requesting player stood
```

The host accepts only when `peerSceneHash == HostSceneHash()` and the host resolves the same
level/entrance in its own scene; otherwise it answers `MsgTravelReject` with reason 0/1.

### 4.4 `MsgTravelReject` (55)

```
u32 requestSeq
u8  reason                 // 0 host not in that scene, 1 unknown level/entrance, 2 busy, 3 not host
u16 textLen; bytes text
```

### 4.5 `MsgSaveRequest` (56)

```
u32 knownSaveSeq           // 0 for a fresh guest
u8  reason                 // 0 join/title, 1 explicit resync
u16 sceneLen; bytes sceneName
```

The host answers only to a guest whose last `Hello` scene was `TitleScreen` (or that reports
`TitleScreen` here); a mid-session request is refused with `MsgSaveAck status=5
detail="not at title"`. See §7.3 for why.

### 4.6 `MsgSaveChunk` (57)

24-byte header + chunk:

```
u32 saveSeq
u32 saveVersion            // SaveGameSlot.saveVersion in the blob (guest refuses a mismatch)
u32 reserved               // 0 — keeps the header 8-byte aligned for future flags
u64 wireHash               // FNV-1a 64 over the complete payload
u32 totalBytes
u16 part                   // 0-based
u16 parts                  // 1-based
bytes chunk                // ≤ 59876
```

Payload = the **exact host slot bytes** in the on-disk format (`JsonToBA` output: varint length +
UTF-8 JSON). The blob is opaque to the transport layer: the guest never parses it field by field, it
hands it to the game's own decoder (`BAToJson` / `GetSavedDataFromBA`). Bounds:

- `totalBytes` ≤ **4 MiB** (lab slot is 14 KB; a maxed save is inventory + codex + GPI JSON and is
  expected well under 1 MiB — `saveDataMaxSize` was not read, so 4 MiB is the safe rejection ceiling);
- `parts ≤ 128` and `parts == ceil(totalBytes / 59876)`; any other value is rejected;
- reassembly is per `saveSeq`, rejects mixed `totalBytes`/`wireHash`, and fails after **15 s**;
- `wireHash` is FNV-1a 64 over the payload only, printed as 16 hex chars (same convention as S4).

### 4.7 `MsgSaveAck` (58)

```
u32 saveSeq
u8  status                 // 0 applied, 1 already applied, 2 hash mismatch, 3 too big,
                           // 4 version mismatch, 5 refused (not at title / not guest),
                           // 6 apply failed
u16 detailLen; bytes detail
```

### 4.8 Scene agreement outside travel

`Session.Hello` already carries `sceneHash` + `sceneName` (`Session.cs:154-174`). S5 does not add a
scene message: a peer's scene is known from Hello, refreshed every 2 s. Two consequences:

- During any load the active scene is **`Empty`** (`LevelManager.LoadEmptyScene`), so Hello will
  report `Empty` for both machines for a frame or two. Scene-mismatch logic (`GameSync.cs:105-119`,
  `StorySync` suppression) must treat `Empty`/`TitleScreen` as "in transit", not as a mismatch.
- A guest whose `Hello` scene never equals the host's committed level within 30 s is reported as
  `travel: scene diverged peer=… scene='…' level=…`.

---

## 5. Host capture and commit rules

All Harmony patches live in `LevelTravel.cs` / `SaveTransfer.cs` as nested patch classes; every
callback is wrapped in `try/catch` and rate-limited, because a travel failure must not break the tick.

### 5.1 Capture (host only, `!_applyingRemote`)

| Patch | When | Action |
|---|---|---|
| `LevelLoadingZone.Teleport` prefix/postfix | a door fires | postfix: if `_isHost && !IsLoaded`, enqueue a commit `kind = IsLevelLoaded(zone.level) ? 1 : 0` with `zone.level`, `zone.levelEntrance`, spawn from `LevelManager.GetLevelEntrance(zone.levelEntrance)` (**[INFERENCE]**: the entrance transform is the spawn when present), else the leader's position |
| `AdditiveLevelLoaderController.ChangeCurrentLevel` prefix | additive switch | if `_isHost`, capture `(level, entrance, arg)`; if a guest, suppress (§6.3) |
| `LevelManager.LoadLevel` prefix | any load | host: if it originated from S5's own apply, mark `_applyingRemote`; otherwise capture `(kind 0, levelToLoad, params)` from a `GameplayLevelInitializerParams` if present. guest: suppress unless `_applyingTravel` |
| `InLevelTeleporter.Teleport` postfix | same-level teleport | if `_isHost && kind 2 in scope`, commit `GetTeleportPosition()` / `GetTeleportLookDirection()` |
| `LevelManager.onLevelLoaded`, `AdditiveLevelLoaderController.onLevelChangeCompleted` | load finished | host: log `travel: host landed level=<guid> scene='…'`; guest: used by `MsgTravelReady` |
| `SaveManager.onSaveSlotLoaded` | a slot was loaded | host: `_saveDirty = true` (new slot version to offer) |

Spawn selection order for a commit: `LevelEntrance` transform for `entranceGuid` →
`GameplayLevelInitializerParams.spawnPosition` if the load was save-driven → the leader's current
position. Always send the position even when an entrance is present, so a machine that cannot resolve
the entrance still lands in the right place.

### 5.2 Commit emission

Emitting from inside the game callback is forbidden (the load is mid-flight). `LevelTravel.Tick`:

1. Dequeue at most one pending transition per tick, **after** the host's own transition has completed
   (`onLevelLoaded`/`onLevelChangeCompleted` fired) — the host commits what actually happened, not
   what it asked for. If the host's load fails or is cancelled, drop the pending commit and log
   `travel: host load cancelled level=…`.
2. `commitSeq++`, send `MsgTravelCommit` to every connected peer on channel 1.
3. Mark every peer `awaiting_ready` with a 30 s deadline; `travel: commit seq=… kind=… level=… entrance=… spawn=… peers=…`.
4. On `MsgTravelReady` log `travel: ready seq=… peer=… status=… level=… scene=… party=… dt=…`.

Guest-originated requests: on `MsgTravelRequest`, the host validates the door against its own scene
(§4.3), then performs the transition **itself** — call the same zone's `Teleport()`/`TeleportOrLoad
Level()` on the host (so the host's world really changes) and let the normal capture produce the
commit. The host never forwards a request without acting on it; otherwise the requester would move
alone.

### 5.3 Save blob emission (host)

On `MsgSaveRequest` from a guest at `TitleScreen`:

1. Force the live state into the slot the host is playing: `SaveManager.SaveLoadedSaveSlot()` (this is
   the game's own save; it writes the host's file, which is the host's normal behaviour, not an S5
   side effect) **or** build the JSON in memory:
   `JsonUtility.ToJson(SaveManager.Instance.LoadedSaveGameSlot)` → `SaveManager.Instance.JsonToBA(json)`
   (**[INFERENCE]** that these are the exact two calls the save state machine makes — verified at
   `SaveManager.<SaveSlotFile>d__53.MoveNext` and `<DoActualSaving>d__67.MoveNext`).
2. `saveSeq++`, chunk, send with `part`/`parts`, `wireHash`, `saveVersion = slot.saveVersion`.
3. Log `save: send seq=… bytes=… parts=… wire=… slot=… version=… peer=…`.

Prefer the in-memory path (decision 2): it avoids a disk write on the host and works while the host
is mid-level. Read the file only if `JsonToBA` cannot be reached from the interop (the call exists
and is public — see §2.4).

---

## 6. Peer apply and suppression

### 6.1 Applying a travel commit (`kind = 0`, full load)

1. Deduplicate by `commitSeq` (§3.3).
2. Set `_applyingRemote = true` and a `_applyingTravel` flag that the suppression prefixes read.
3. Build `LevelLoading` exactly as `PrepareLoadingSaveFile` does: `levelToLoad = new LevelReference
   (levelGuid)`, `showTransition = true`, `removeTransitionWhenDone = true`,
   `transitionType = typeof(LoadingScreen)`, `transitionScreenParams = new LoadingScreenParams(2, 3)`,
   `initializerParams = new GameplayLevelInitializerParams { levelEntrance = new
   LevelEntranceIdReference(entranceGuid), spawnPosition = (sx,sy,sz), spawnPositionSet = hasSpawn,
   playerOrientation = orientation }`. All of these are public interop members; this is the same
   struct the game builds for a Continue.
4. `Manager<LevelManager>.Instance.LoadLevel(levelLoading)`.
5. Wait for `LevelManager.onLevelLoaded` (or 30 s). Then, still under `_applyingRemote`:
   - if `hasSpawn` and the leader is more than 1.5 m from the target, place the party via
     `PlayerPartyManager.Leader.Transform.position` + `GroundParty()` (**[INFERENCE]**: the load path
     normally positions the party through the initializer; this is only the corrective nudge);
   - call `LevelManager.UpdateCheckpointData(savepointId, spawn, orientation)` only when the host's
     commit carried a savepoint id — otherwise leave the guest's checkpoint to the game's own
     `FinishLevelInitialization`.
6. Send `MsgTravelReady`, log
   `travel: apply seq=… kind=load level=… scene='…' party=… dt=…`.
7. Clear `_applyingRemote` **after** `GameplayLevelInitializer.FinishLevelInitialization` has run
   (that is where `SetupSinglePlayerPlus` re-creates the co-op slots — the mod's `RemoteSlots` must
   re-bind afterwards; it already re-binds on the next tick, and the scene gate must not release the
   slot while `Empty` is active).

### 6.2 Applying `kind = 1` (additive switch) and `kind = 2` (in-level)

- `kind = 1`: `AdditiveLevelLoaderController.ChangeCurrentLevel(new LevelReference(levelGuid), new
  LevelEntranceIdReference(entranceGuid), arg)` with `arg` copied from the host's captured value
  (that is why §5.1 captures it). No `LevelManager.LoadLevel`, no `Empty` scene. Completion signal:
  `onLevelChangeCompleted`.
- `kind = 2`: find the local `InLevelTeleporter` whose `GetTeleportPosition()` is within **0.75 m** of
  the committed spawn (**[INFERENCE]**: no stable id exists on this type); if none, fall back to
  moving the leader to the committed position. Never call `Teleport()` on the found object from the
  peer — its `beforeTeleportTreeController` would replay a cutscene. Move the party, then send Ready.
  (Decision 5 asks whether kind 2 ships at all in v1.)

### 6.3 Suppression (guest only, while connected)

| Patch | Suppress when | Log |
|---|---|---|
| `LevelLoadingZone.Teleport` (prefix → false) | `!_isHost && session.Connected && !_applyingTravel` | `travel: suppressed door level=… entrance=…` |
| `AdditiveLevelLoaderController.ChangeCurrentLevel` (prefix → false) | same | `travel: suppressed switch level=…` |
| `LevelManager.LoadLevel` (prefix → false) | same, **except** loads to `TitleScreen` and loads initiated by `GameOverScreen`/`PauseMenu` return-to-title (allowlist by `LevelReference`), so the guest can always leave the session | `travel: suppressed load level=… origin=…` |
| `InLevelTeleporter.Teleport` (prefix → false) | same, kind 2 in scope | `travel: suppressed teleport pos=…` |
| `Teleporter.Update` (skip only the *trigger* path) | not needed if the three above hold; add only if acceptance sees a second transition | — |

Do **not** suppress: `Savepoint` interaction (it is a UI action; decision 7 covers saving), cooking,
fishing, boats, and anything the host is not authoritative for. Do not suppress `LevelManager.
LoadEmptyScene` — it only ever runs from a `LoadLevel` that was already allowed.

The guest's own `Hello` scene will flap to `Empty` during its apply, exactly like the host's; peers
must not conclude a divergence before `MsgTravelReady` (§4.8).

### 6.4 Reset and session edges

- `LevelTravel.Reset()` / `SaveTransfer.Reset()`: clear seq counters, pending commits, per-peer
  state, reassembly buffers, `_applyingRemote`, `_applyingTravel`; called from `GameSync.Unbind()`
  and `Plugin.StopSession()` beside `ActorSync.Reset()`/`StorySync.Reset()`.
- Peer lost: forget that peer's `awaiting_ready` entry only.
- Host leaves mid-transition: the guest's apply completes (it is a local load) and then logs
  `travel: host gone after apply seq=…`; no rollback. Rolling back a half-applied map is worse than
  standing in it alone.

---

## 7. Save transfer

### 7.1 What a fresh guest actually lacks

The guest starts from its own save (in the lab: slot 0, Mooncradle). S4 already streams GPI state and
blackboard flags, but **not** inventory, currency, relics, party lineup/levels, codex, chest loot, or
the level itself. So "reach the host's state" means: **the same `SaveGameSlot`**, applied by the
game's own loader, followed by the game's own level load. Nothing is re-implemented field by field.

The blob is the host's whole slot (14 KB in the lab). A guest applying it gets party, progression,
inventory, currency, relics, codex, GPI, blackboard and checkpoint in one native call —
`SaveGameSlot.Load()` (§2.4).

### 7.2 Safe form: guest-only, in memory, saving disabled

Recommended (decision 1) — **three properties: no host write, no guest user-slot write, no host
data at rest on the guest**:

1. Guest receives `MsgSaveChunk`(s), verifies `wireHash`, `totalBytes`, `saveVersion`.
2. `var slot = SaveManager.Instance.GetSavedDataFromBA<SaveGameSlot>(bytes)` — the game's own decoder
   (falls back to `BAToJson` + `JsonUtility.FromJson<SaveGameSlot>`). If the generic instantiation is
   not reachable from interop, fallback F1 below.
3. Rewrite identity so an accidental persist can never hit a user slot:
   `slot.slotIndex = SaveManager.TEMP_SLOT_INDEX (99)`, `slot.saveId = "SOS_SaveSlot99"`,
   `slot.isAutoSave = false`. Do **not** call `SetSaveSlotAtIndex` (bounds-checked against the guest's
   index file).
4. `SaveManager.Instance.DisableSave("s5-guest")` **before** step 5, so `SaveLoadedSaveSlot()` (which
   `GameplayLevelInitializer.FinishLevelInitialization` calls on every level init) cannot write.
   **[INFERENCE]** that this gate covers that path — assertion E5 proves it.
5. `SaveManager.Instance.LoadSaveSlot(slot)` → applies to the managers, sets `LoadedSaveGameSlot`.
6. `TitleSequenceManager.ContinueSaveFile(slot)` → `PrepareLoadingSaveFile` → `LevelManager.LoadLevel`.
   This is the same pair `TitleScreen.WaitAndContinueGame` performs, minus the "most recent slot"
   selection that would pick the guest's own save.
7. Send `MsgSaveAck status=0`; log
   `save: applied seq=… bytes=… wire=… slot=… version=… level=… party=… state=<gpi>:<bb>`.

Fallback **F1 (disk, still guest-only)**: write the blob to a file the game already indexes
(`SOS_SaveSlot99.sos` is present in the lab index), i.e. `File.WriteAllBytes(persistentDataPath +
"SOS_SaveSlot99.sos", bytes)`, refresh the index if the name is absent, then `SaveManager.LoadSave
Slot(99)`. Never slot 0..8 unless the guest's own index shows them empty, and never the host's files.

Fallback **F2 (game copy API)**: `SaveManager.CopySaveToSlotIndex(slot, targetIndex, false)` — the
game's own "copy save" primitive behind `SaveDataTransferScreen`. It writes disk and index, so it
inherits F1's constraints.

### 7.3 Mid-session vs title — what breaks, exactly

| | At the title screen (supported) | Mid-session (not supported) |
|---|---|---|
| What runs | `SaveGameSlot.Load()` then `LevelManager.LoadLevel` → `LoadEmptyScene` → unload → `LevelLoader` → `SceneLoader` → `GameplayLevelInitializer.InitLevel` → `LoadParty` → `PositionFollowers` → `FinishLevelInitialization`/`SetupSinglePlayerPlus` | only `SaveGameSlot.Load()`: managers are rewritten **under live objects** |
| Party | `PlayerPartyManager.LoadParty` builds bodies that match the save; `SetupSinglePlayerPlus` then re-creates the co-op slots | `ClearFollowers()` + `ChangeLineup()` invalidate `SinglePlayerPlusPlayer.AssignedCharacter`; the remote slot points at a destroyed/replaced body; the mod's binding (and `EnterPlayableState`) is stale until a manual rebind |
| World | unloaded and rebuilt from the save's `checkpointData.level` | current scene stays; the save's level is never loaded, so a save from another map leaves the party in the wrong world |
| GPI objects | instantiated by the level initializer and then filled by `GPIStateManager`/`SaveLoadedSaveSlot` | live chests/levers keep the old state (nothing calls `GPIState.LoadGPIState`); S4's next snapshot only fixes the ones that exist in the current scene |
| Followers / camera | `PositionFollowers`, `GroundParty`, `RPGCamera.SnapCamera` | no re-position; followers keep old paths (`FollowerLeaderPath.InitNewPath` not re-run) |
| Autosave | runs naturally on the new slot | may fire against a slot object that no manager agrees with |
| Determinism | every client that does this lands identically | failure modes are ordering-dependent (which manager wins, whether a slot body survived) |

**Conclusion:** S5 supports save transfer only at the title screen. A guest already in gameplay cannot
be given the host's save without a reload; the contract's answer is: return to title, request, apply,
re-enter. This is a product decision the human should confirm (decision 3), and it is the single
biggest UX cost of S5.

---

## 8. Acceptance assertions (two-client run, printable)

A scripted run (host + guest, mock or Steam) must produce, per transition:

**A. Same level within N seconds.**
`travel: commit seq=… level=<guid>` on the host → both logs contain
`travel: landed level=<guid> scene='…'` with the same `<guid>` within **20 s** (full load) or **8 s**
(additive switch). Failure lines: `travel: ready timeout seq=… peer=… waited=…`, or mismatch
`travel: scene diverged peer=… level=… want=…`.

**B. Same spawn within tolerance.**
The first `sync:`/`bot: checkpoint` line after landing on both clients reports leader positions
within **1.5 m** on every axis, and equal `orientation`
(`travel: landed … party=x,y,z dir=n` on both). Failure: `travel: spawn mismatch seq=… d=…`.

**C. No double load.**
The guest logs exactly **one** `travel: apply seq=…` per `commitSeq`; every local door trigger on the
guest logs `travel: suppressed door` (≥ 1 for the door the bot walked through) and the guest never
logs two `coop: entered map` lines within 5 s of one commit. Failure:
`travel: duplicate apply seq=…` (counted, must be 0) or a second `travel: landed` with a different
`seq` inside the 5 s window.

**D. Fresh guest reaches the host's save.**
Guest at title sends `MsgSaveRequest`; host `save: send …`; guest `save: applied seq=… bytes=…`;
within **10 s** the guest is in gameplay in the host's level and its `story: status … state=<gpi>:<bb>`
equals the host's (S4's line, reused as the state fingerprint). Party ids (`currentParty`) and the
checkpoint `savepointId` also match. Failure: `save: rejected reason=…`,
`save: apply failed error=…`, or `verify fail` on the state comparison.

**E. The owner's saves are untouched.**
Before the run, hash every file in the host's save directory; after the run, assert the hash of every
pre-existing file is unchanged except the host's own gameplay saves (which the game writes anyway),
and assert **no new file** appeared on the guest other than the guest's own pre-existing slots — in
the recommended design, assertion E5 also checks the guest's save directory is byte-identical to its
pre-run hash (proving `DisableSave` covered `SaveLoadedSaveSlot`). Failure:
`save: guest wrote slot=<n>` — impossible by construction in §7.2, so any occurrence is a bug in the
gate.

**F. Loss/delay.**
Repeat A–D with 10 % loss + 80 ms. Reliable control traffic makes this a timing test; the seq/
idempotence rules mean a duplicate commit must not produce a second load (same assertion C).

---

## 9. Integration (integrator-owned lines, not S5)

```csharp
// Session.OnEnvelope default arm, beside StorySync:
else if (LevelTravel.Handles(type))  LevelTravel.TryHandle(type, r, envelope.Peer);
else if (SaveTransfer.Handles(type)) SaveTransfer.TryHandle(type, r, envelope.Peer);

// Tick.Run, after StorySync.Tick:
LevelTravel.Tick(session, now);
SaveTransfer.Tick(session, now);

// GameSync.Unbind / Plugin.StopSession, beside ActorSync.Reset/StorySync.Reset:
LevelTravel.Reset();
SaveTransfer.Reset();
```

No `ProtocolVersion` change, no new transport, no `Tick` patch.

---

## 10. Decisions a human must confirm

1. **Where the guest's copy of the host save lives.** Proposed: memory only — `LoadSaveSlot(slot)` +
   `ContinueSaveFile(slot)` with `SaveManager.DisableSave("s5-guest")`, slot identity rewritten to
   `TEMP_SLOT_INDEX (99)` so nothing can persist to a user slot; disk fallback to `SOS_SaveSlot99.sos`
   only if the game's decoder cannot be reached from interop. Confirm that a guest cannot save
   progress at all in this design (the host owns the save).
2. **Save blob source on the host.** Proposed: build it in memory
   (`JsonUtility.ToJson(LoadedSaveGameSlot)` → `SaveManager.JsonToBA`) so transfer needs no disk
   write; fall back to `SaveLoadedSaveSlot()` + read `SOS_SaveSlot<n>.sos` if the in-memory path
   proves unreliable. Confirm the host may write its own save when a guest asks (it is the game's
   normal autosave path, but it does add a write).
3. **Mid-session load.** Proposed: **not supported** — save transfer requires the guest to be at the
   title screen, so a guest who joins from inside gameplay keeps its own save (S4 still syncs GPI and
   flags). The alternative (apply live) is the failure table in §7.3; a third option is "return to
   title → transfer → rejoin", which is supported but manual. Confirm the title-screen precondition.
4. **Test door.** The lab save (slot 0, `Mooncradle_Art`) has no known door reachable by the bot, and
   `docs/lab-map.md` already established that no chest/lever is proven either. Pick a save with a
   door near the spawn, or approve a debug entry that calls a named `LevelLoadingZone`'s
   `Teleport()` (logged as `travel: debug door …`, off by default, reported as debug-driven the same
   way `SOSO_DEBUG_ENCOUNTER` was). Without this, assertions A–C cannot be proven.
5. **In-level teleports (kind 2).** Proposed: **defer** — `InLevelTeleporter` has no stable id, so a
   peer can only match by destination position; the cost/benefit is poor compared with level changes.
   If deferred, the peer suppresses them and logs `travel: suppressed teleport` (so a player who
   steps on a teleporter is not moved until S5b). Confirm.
6. **Special paths out of scope for S5.** Proposed out of scope, and each must be *suppressed* on
   guests rather than half-synced: world-map streaming (`WorldMapSectionLoadingZone`,
   `StreamingWorldMapManager`), `YeetTransitionController`, `LostWoodsInLevelTeleport`,
   `CryptTeleporter`/crypt elevators, boat/dive (`BoatDock`, `DivingZone` — handed to S5 by S4 §6.3
   but not part of this contract). Confirm, especially boats/diving, which S4 parked here by name.
7. **Door wait policy.** Native co-op waits for the other local player (`SinglePlayerPlusWaitingFor
   TeleportState`, `leaderTeleportDelay`) and can pull a left-behind body with
   `SinglePlayerPlusTeleporterHandler.ReturnToSafePosition`. Proposed: keep native behaviour on the
   host and never move the peer's body from the mod. Confirm that a host may be blocked at a door by
   a guest who is not there (the alternative is host-side warping of the remote body, which fights
   the game's safe-position logic).
8. **Message-id reservation.** S5 uses **52–58**; `docs/slice-s4-story.md` §4 currently says 51–55
   reserved, but `StorySync` actually uses 48–51. Confirm 52–58 and approve the one-line correction
   to the S4 doc (or reassign if S4 still plans to grow into 52+).
9. **Transfer trigger and consent.** Proposed: the guest asks automatically on first connect while at
   the title screen (`MsgSaveRequest reason=join`), and the host answers automatically; no player
   prompt, because the guest's own progress is not destroyed (memory-only, saving disabled). If a
   human wants an explicit "accept host save?" prompt, that is UI work S5 does not otherwise need.
   Confirm.
