# TaleWorlds Engine Limitations & Workarounds

This file is the single record of native (TaleWorlds) engine limitations, bugs and
behaviors that Alliance works around or relies on. It exists so that:

- **Why-comments stay short.** Inline comments that justify a workaround point here
  instead of telling the whole story: `// Workaround: <title>, see docs/native_limitations.md#<anchor>`.
- **Claims stay accountable.** Every entry carries a verification status and evidence.
  Unfounded folklore (a workaround paid forever for a bug that no longer exists) is a bug.

FakeArmy-specific documentation (fake agents, impostor capture pipeline, materials,
batching, LOD): [docs/FakeArmy.md](FakeArmy.md).

## Rules

1. Every entry must have an **anchor heading** (the slug is referenced from code comments — never rename an existing slug).
2. Every entry must carry a **Status**:
   - `verified` — confirmed against decompiled source (`Alliance.Common/TW_References/BannerlordSource/`), a repro, or observed engine behavior with steps.
   - `legacy-unverified` — claim inherited from an older pipeline or written from memory; must be re-verified the next time the workaround's code is touched, then either confirmed (`verified`) or removed together with its workaround.
3. Evidence goes in the entry: decompiled source path (`BannerlordSource/TaleWorlds/...`), repro steps, or the commit that observed it.
4. When a workaround is no longer needed, **delete the workaround and the entry**. Dead workarounds cost performance and mislead readers.
5. Verification method: ask the `tw-native-explorer` agent to read the decompiled source and cite the exact file/line before flipping a status to `verified`.

---

## A. Limitations & bugs (we pay a workaround)

### nativeobject-manualinvalidate-releases-reference
`NativeObject.ManualInvalidate()` **releases the managed wrapper's native reference**
(`DecreaseReferenceCount`) - it does not "mark dirty". The native object dies when its
refcount reaches zero.

- **Rule**: only call it when giving up ownership of the wrapper. On a shared wrapper one
  call releases the shared reference - native's `CharacterTableau.OnFinalize` borrow-return
  does exactly this and survives because the manager holds its own reference.
- **Affected**: `AL_CharacterTableauSceneCache.ReturnScene` (native-cached rentals only;
  pooled scenes are never invalidated - sole owner, the scene would die while pooled).
- **Status**: `verified` (decompiled `TaleWorlds/DotNet/NativeObject.cs`).

### tableau-scene-lifetime
Destroying or recreating tableau scenes while list refreshes recreate widgets
in the same frame deadlocks the render thread on the next `CreateNewScene`/read of that scene.

- **Symptom**: render-thread deadlock on scene swap during widget refresh.
- **Workaround**: scenes live for the whole session and are recycled, like the native
  `ThumbnailCacheManager` inventory scene (and its own copies, which native leaks per tableau —
  we pool them instead). `AL_CharacterTableauSceneCache` rentals are returned and re-rented,
  never destroyed.
- **Affected**: `AL_CharacterTableauSceneCache.AcquireInventoryScene/AcquireEmptyScene/ReturnScene`.
- **Status**: `legacy-unverified` — matches native behavior observed in `ThumbnailCacheManager`
  (scene kept alive); no decompiled citation yet.

### tableau-skeleton-advance-per-render
The tableau scene advances its fake skeletons on **every** tableau render. Rendering several
tableaus of the same scene in one frame multiplies their animation speed.

- **Symptom**: characters animate N× faster when N tableaus render simultaneously.
- **Workaround**: give each tableau its own scene (`AL_CharacterTableauSceneCache`), so each scene
  renders at most once per frame. Fakes advance with real elapsed time via `FakeAgent.TickOnce`,
  not with the render rate. A former per-frame round-robin gate (`ShouldRenderThisFrame`) bounded
  this when all tableaus shared one scene; it has been removed.
- **Affected**: `AL_CharacterTableauSceneCache` (one scene per renter), `AL_CharacterTableau`.
- **Status**: `legacy-unverified` — confirm the per-render skeleton advance in decompiled
  `TableauView`/scene update code; with per-instance scenes our previews no longer hit it.

### tableau-requires-postfx
A tableau that does not render with postfx may not render its textures fully.

- **Symptom**: partially rendered / black tableau textures.
- **Workaround**: `tableauView.SetRenderWithPostfx(true)` on every render callback.
- **Affected**: `AL_CharacterTableau.CharacterTableauContinuousRenderFunction()`, `AL_FormationTableau.FormationTableauRenderFunction()`.
- **Status**: `legacy-unverified` — comment claims it is "extremely important"; no repro steps recorded.

### tableau-skybox-toggle-leaks-to-scene
`TableauView.AddTableau` -> `Texture.CreateTableauTexture` internally calls
`tableauView.SetSceneUsesSkybox(false)`. When that tableau renders the **live mission scene**,
the flag is not view-local: the mission sky turns black while the tableau renders and stays
black afterwards (only a scene reload restores it). Dedicated tableau scenes (character
previews) are unaffected — they have their own scene and sky.

- **Symptom**: mission sky turns black during/after a capture that renders the mission scene
  into a tableau.
- **Workaround**: never render the LIVE mission scene into a tableau — use a dedicated capture
  scene (`FakeImpostorCaptureScene`) or a preview's own scene. The impostor capture scene also
  re-asserts the skybox flag on every render callback (see `tableau-view-flags-not-sticky`).
- **Affected**: `FakeImpostorCache.EnsureTableau`, `FakeImpostorCache.OnRender`.
- **Status**: `verified` (in game: mission sky black after a capture, restored on scene reload;
  decompiled `Texture.CreateTableauTexture` shows the hardcoded `SetSceneUsesSkybox(false)`).
  The flag does not even survive from one tableau render to the next — see
  `tableau-view-flags-not-sticky`.

### tableau-view-flags-not-sticky
Tableau view settings are not persistent across tableau renders: the engine re-applies its own
defaults (`SetSceneUsesSkybox(false)` among them) even when the recipe was set once before
rendering started. Native tableaus treat the settings as per-frame state.

- **Symptom**: a tableau capture renders with stale flags — e.g. the sky or the clear color
  shows up instead of the expected background.
- **Workaround**: re-apply the full recipe at the top of every continuous-render callback:
  `SetRenderWithPostfx(true)`, `SetScene(scene)`, `SetClearColor(...)`,
  `SetSceneUsesSkybox(...)`, `SetDeleteAfterRendering(false)`, `SetContinuousRendering(true)` -
  mirroring decompiled
  `Sandbox/View/Map/MapConversationTableau.CharacterTableauContinuousRenderFunction`.
- **Affected**: `FakeImpostorCache.OnRender`.
- **Status**: `verified` (decompiled native callback re-applies the recipe; captures showed the
  background flip between passes).

### scene-entity-moved-after-creation-culled
A top-level `GameEntity` created at the scene origin, then moved with `SetGlobalFrame` to a far
position, is not re-registered in the scene's spatial structure and is frustum-culled at its
new position. Entities that live in an already-rendered hierarchy (e.g. the fakes' shared scene
root) render at their new frame normally.

- **Workaround**: parent runtime-moved entities to a rendered hierarchy (the fakes' scene root)
  and/or set `SetMobility(GameEntity.Mobility.Dynamic)` (native pattern for runtime-moved
  entities); set the frame BEFORE `AddMultiMesh`, then `RecomputeBoundingBox()` and
  `SetReadyToRender(true)`. (The impostor capture no longer moves far entities — its empty
  capture scene is local — but this applies to any future far-moved entity.)
- **Affected**: the fake scene roots (`FakeAgentVisuals.GetOrCreateRoot`), impostor bodies.
- **Status**: `verified` (in game: backdrop quads placed far behind the capture model were
  culled until parented; confirmed before the backdrop was removed with the matte pipeline).

### tableau-postfx-aa-blends-capture-background
Postfx anti-aliasing (FXAA/SMAA/temporal) and sharpening run after the scene compositing, so
they mix the capture background into the model's silhouette pixels of a tableau render.

- **Symptom**: colored rim or specks on captured silhouettes, mostly on thin pikes, plumes and
  banners.
- **Workaround**: clear the AA/sharpen bits in `SceneView.SetPostfxConfigParams` for capture
  tableaus (keep tonemapping: `0xFFFBF83F`), and freeze the capture model's skeleton **and**
  cloth (`SetClothComponentKeepStateOfAllMeshes(true)`) so every tile renders the same
  silhouette.
- **Affected**: `FakeImpostorCache.EnsureTableau/OnRender`.
- **Status**: `verified` (temporal filter alone was not enough).

### cutout-mip-filtering-pulls-transparent-rgb
Texture sampling (bilinear filtering and mip levels) averages RGB independently of alpha. An
alpha-tested cutout therefore blends the RGB of fully transparent texels into the visible edge
when the texture is minified.

- **Symptom**: a colored fringe/halo around distant LOD2 impostors, strongest when the quad is
  small; the full-resolution alpha PNG looks clean at the silhouette. During the matte era the
  fringe was magenta/cyan (the backdrop color filled every transparent texel).
- **State**: the alpha-bleed workaround (fill transparent RGB from the nearest opaque texel
  before saving) was deleted with the difference matte. With clear-color-0 capture the
  transparent texels are BLACK, so the potential fringe is now a dark outline instead — not yet
  observed in game. If it shows up, reinstate an image-space bleed pass in
  `FakeImpostorImage` before saving the atlas.
- **Affected**: `FakeImpostorImage` (composition step).
- **Status**: limitation `verified` (matte era: a plain downscale reproduced the halo and the
  bled texture removed it); current workaround ABSENT — open item.

### kit-resource-queue-not-pumped
The modding kit never pumps the deferred resource queue, so a `CheckResources` gate on
preview visuals never passes there.

- **Symptom**: previews stay invisible forever in the kit editor when dressed visuals wait on `CheckResources`.
- **Workaround**: acquire/dress fakes with synchronous mesh loading (meshes pop in; face textures appear as they finish),
  and skip the `CheckResources` gate for tableau previews.
- **Affected**: `FakeAgent` resource pipeline, `AL_CharacterTableau.RebuildFake()`.
- **Status**: `legacy-unverified`.

### banner-drop-physics
Dropped banners fly above the ground instead of falling (native `SpawnedItemEntity.OnTickParallel2`
banner branch lacks the ground checks the generic branch has). As of game version 1.3 a client-side
patch is additionally required to make dropped banners focusable/pickable.

- **Symptom**: banners hovering in mid-air after being dropped; not pickable on clients.
- **Workaround**: Harmony patch reimplementing `OnTickParallel2` with ground detection + frame
  synchronization to clients (`Patch_SpawnedItemEntity`), plus the client-side focusability patch.
- **Affected**: `Alliance.Server/Patch/HarmonyPatch/Patch_SpawnedItemEntity.cs`.
- **Status**: `verified` (behavior reproduced in game; the hovering banner is observable).

### native-compression-limits
Native network compression ranges are sized for native game modes and crash or corrupt
sync beyond them (agents per mission > 255, mission objects > ~2k, health/gold/time ranges).

- **Constraint**: `CompressionInfo` values are serialized on the wire — **client and server must
  set identical values** or the stream desyncs. Both `Alliance.Client/SubModule.cs` and
  `Alliance.Server/SubModule.cs` call `DirtyCommonPatcher.IncreaseNativeLimits()`.
- **Workaround**: override the static compression infos (`AgentOffsetCompressionInfo`,
  `MissionObjectIDCompressionInfo`, health/missile-speed/formation/gold/time limits) — see
  `Alliance.Common/Patch/DirtyCommonPatcher.cs` for the exact table.
- **Open question**: which overrides are still necessary after the 1.2 optimizations (TODO in code).
  Any change must ship to client **and** server simultaneously.
- **Status**: `verified` (deliberate design; ranges chosen by us, mirrored on both sides).

### native-intermission-vote-append-only
Native intermission vote messages are append-only: `MultiplayerIntermissionMapItemAdded` etc.
only add items, and vote counts are later updated by index. Items cannot be removed or reordered.

- **Symptom**: stale vote items from the previous mission survive into the next intermission.
- **Workaround**: on mission end, broadcast the native `CountingForMission` state (clears `MPIntermissionVM`
  displayed lists) plus a custom clear message (clears `MultiplayerIntermissionVotingManager` items on the client),
  then re-add all candidates.
- **Affected**: `Alliance.Server/Extensions/NativeIntermissionVote/NetworkMessages/NativeIntermissionVoteMsg.cs`,
  `Alliance.Client/Extensions/NativeIntermissionVote/Handlers/NativeIntermissionVoteHandler.cs`.
- **Status**: `legacy-unverified` — behavior inferred from native VM code; cite `MultiplayerIntermissionVotingManager` to verify.

### create-mission-object-callbacks
`GameEntity.CreateMissionObject` only calls `OnInit` on the created script — never `AfterMissionStart`.

- **Symptom**: scripts added at runtime never receive their start-phase callbacks.
- **Workaround**: invoke the start callback manually after creation (`BuildBehavior.InvokeAfterMissionStart`).
- **Affected**: `Alliance.Common/Extensions/BuildSystem/Behaviors/BuildBehavior.cs`.
- **Status**: `legacy-unverified` — easy to confirm in decompiled `MissionObject`/`GameEntity` creation code.

### native-sounds-in-editor
Native sound events do not play in the modding kit editor. `MBSoundEvent.PlaySound` and
`SoundEvent.Play()` both appear to work only for a few rare sounds there.

- **Symptom**: cinematics/gameplay sounds are silent in editor.
- **Workaround**: 2D fallback `SoundEvent.PlaySound2D(soundIndex)` when `MBEditor.IsEditModeOn`
  (works for some sounds only — no full solution found yet).
- **Affected**: `Alliance.Common/Extensions/Audio/NativeAudioPlayer.cs`.
- **Status**: `legacy-unverified` — root cause (editor audio device/scene routing) unknown.

### sound-event-volume-parameter
Setting the `volume` parameter on a `SoundEvent` (`eventRef.SetParameter("volume", ...)`)
has no audible effect.

- **Symptom**: per-event volume control is ignored.
- **Workaround**: none currently (volume is controlled at source/atom level elsewhere in the audio system).
- **Affected**: `Alliance.Common/Extensions/Audio/NativeAudioPlayer.cs`.
- **Status**: `legacy-unverified` — single observation; confirm against decompiled FMOD binding.

### managed-xml-loading
How native managed-XML loading works, and the three pitfalls around it.

**Mechanism** (decompiled `MBObjectManager` — `LoadXml` / `GetMergedXmlForManaged`):

1. Each module declares its files in `SubModule.xml`: `<XmlName id="BasicCultures" path="Cultures/..."/>`.
2. `ObjectManager.LoadXML("BasicCultures")` merges the files declared under that id by all
   **active** modules into one document (the root element comes from the files).
3. `LoadXml(doc)` routes the document to the record whose **list name matches the document root**
   and deserializes its children as that record's element name. Child element names play no part
   in the routing.

**Pitfall 1 — undeclared id = native assert popup.** `CreateMergedXmlFile` asserts
("toMergedLists must not be empty") when no **active** module declares the id.
Workaround: `AllianceData.IsManagedXmlAvailable(id)` + `AllianceData.GetMergedXmlForManagedSafe`
(return null instead of asserting).

**Pitfall 2 — parallel records = presumed null objects.** `RegisterType<T>` never merges with an
existing record: every XML reference resolves against the **first** record whose element name
matches — even if the object lives in a second record — creating *presumed* (uninitialized)
objects there, later culled by `UnregisterNonReadyObjects` with the RGL warning "Null Object
References Found in ListName: …".
Workaround: never register a parallel record for an already-registered type — load into the
existing record instead.

**Pitfall 3 — kit games load SP roots only.** `EditorGame` (scene editor) and `CustomGame`
(kit custom battle) register cultures as `"Culture"`/`"SPCultures"` and characters as
`"NPCCharacter"`/`"NPCCharacters"`, and only load `Items`, `EquipmentRosters`, `NPCCharacters`,
`SPCultures` — MP-format content (`BasicCultures`/`MPCharacters`, cf. `Alliance.SP`'s
SubModule.xml) matches no record and loads silently nothing (see Mechanism).
Workaround: `Patch_CustomGameXmls` postfixes `LoadCustomGameXmls` on both game types and loads
the MP lists re-rooted to the SP records via `AllianceData.LoadMergedXmlAs` (rename root +
`LoadXml`).

Rejected alternatives: a parallel `BasicCultures` record (Pitfall 2); duplicate SP-rooted XML
copies per content module (duplicated content).

- **Affected**: `AllianceData.LoadMergedXmlAs/IsManagedXmlAvailable/GetMergedXmlForManagedSafe`,
  `Factions.RefreshAvailablecultures`, `ExtendedXMLLoader.LoadXML`,
  `Alliance.Editor/Patch/HarmonyPatch/Patch_CustomGameXmls.cs`.
- **Status**: `verified` (decompiled `MBObjectManager`, `EditorGame`, CustomBattle `CustomGame`;
  popups observed in the kit CB launch).

### kit-mission-assert-popups
The kit build pops a batch of **non-crashing, editor-only** asserts in benchmark/custom-battle
missions. Some of these have been patched out, but some comes directly from the C++ engine.

- **Observed asserts**: `animation_clip_` (Agent_anim_system.cpp) - a raw clip ends with no
  clip to continue to; `is_any_quats_sampled()` / `is_quat_sampled(i)` /
  `is_quat_sampled(bone_index)` / `out_quats[...].is_unit()` (rglAnimation_clip.h,
  rglSkeleton_anim.cpp) - clip sampling at the first tick of a fake's idle in a mission
  context; `Face cache should have been created at this point` (Face_mesh.cpp) - faceless
  player troop (the MP template `mp_character` has no regular troop class; use the native CB
  commander `commander_1` as the player).
- **Workaround**: [`Tools/AssertAutoIgnore.exe`](https://github.com/poheniks/AssertAutoIgnore) closes the popups automatically; the automated
  benchmark pipeline runs it before the host launch.
- **Affected**: `Alliance.Editor/Benchmarking/` (benchmark missions), kit previews.
- **Status**: `verified` (observed repeatedly in benchmark launches; root causes are various, not
  investigated further by decision - only in the modding kit, players unaffected).

---

## B. Native behaviors we rely on (documented, no workaround)

### mat3-euler-convention
`Mat3.ApplyEulerAngles` interprets components as x → side (pitch), y → forward (yaw), z → up (roll), in radians.

- **Used by**: `FakeAgentHelper.WeaponFrameOf` (item rotation from XML degrees).
- **Status**: `verified` (decompiled `Mat3.ApplyEulerAngles`).

### monster-usage-paces
`monster_usage` movement data paces: 1 = stand, 2 = walk, 3 = trot, 4 = canter, 5 = gallop.
The fake's run speed (2× walk) corresponds to a trot.

- **Used by**: `FakeAgent` mounted movement clip resolution.
- **Status**: `legacy-unverified` — cite the native movement-data code/serialization to verify.

### team-color-flag-gating
Native only applies team colors to items flagged `use_team_color` (else the tableau flag decides).
A crafted weapon keeps its authored materials otherwise (`AgentVisuals.AddSkinArmorWeaponMultiMeshesToEntity`).

- **Used by**: `FakeAgent` weapon dressing (mirrors the native check instead of always recoloring).
- **Status**: `legacy-unverified` — cite `AgentVisuals.AddSkinArmorWeaponMultiMeshesToEntity` to verify.

### native-sound-catalog-location
Native declares its sounds in `sound_event_data.xml`; the Native module's `module_sound.xml` is empty.
Our sound catalog therefore reads `sound_event_data.xml` from native module paths.

- **Used by**: `AllianceData.LoadSounds()`.
- **Status**: `verified` (readable in the Native module's own XML files).

### native-audio-loop-semantics
Native sound events: loops are state (they persist until stopped), one-shots are events
(a past fire never replays). Custom files we know the duration of can be treated as
state + offset (`elapsed % duration`).

- **Used by**: `CinematicAudioLanes` sounding-window computation.
- **Status**: `legacy-unverified` — matches observed FMOD behavior; cite to verify.

---

## C. Candidates for extraction / verification

Claims still living as inline comments or stale TODOs that should either become entries
above (with status) or be deleted. Work through them when touching the related code.

| Location | Claim to settle |
|---|---|
| `DirtyCommonPatcher.cs` (commented-out block) | Does `BigRangeLowResLocalPositionCompressionInfo` widening still help arrow-heavy scenarios after 1.2? |
| `Patch_MultiplayerOptions*.cs`, `Patch_MissionPeer.cs`, `Patch_ActionSetCode.cs`, `Patch_AgentStatCalculateModel.cs`, `Patch_GameNetworkMessage.cs`, `Patch_AddTeam.cs`, `Patch_KeyBinder.cs` | Each patch's "why a clean override wasn't possible" should be stated in its header comment and, when it is a native bug, become an entry in section A. |
| `FakeAgent.cs` | Split (2026-12) into FakeAgent + FakeAgentVisuals/Impostor/Helper/TierManager under `Core/FakeArmy` — see docs/FakeArmy.md; remaining claims (synchronous mesh loading, facial animation quirks, holster conventions) still to extract here. |
| `PvCFlagDominationSpawningBehavior.cs` | "Copied from native, unusable" — is native's spawning behavior replaceable by `PvCSpawnBehavior` now? |
| `TeamSelectView.cs` | Team-switch agent/controller ownership bug — our bug or native? Investigate, then document or delete the note. |
| `SceneList.cs` | Full scene preload takes tens of seconds every mission load — engine cost or our scan cost? Measure before optimizing. |
