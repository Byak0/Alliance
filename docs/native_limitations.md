# TaleWorlds Engine Limitations & Workarounds

This file is the single record of native (TaleWorlds) engine limitations, bugs and
behaviors that Alliance works around or relies on. It exists so that:

- **Why-comments stay short.** Inline comments that justify a workaround point here
  instead of telling the whole story: `// Workaround: <title>, see docs/native_limitations.md#<anchor>`.
- **Claims stay accountable.** Every entry carries a verification status and evidence.
  Unfounded folklore (a workaround paid forever for a bug that no longer exists) is a bug.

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

- **Symptom**: mission sky turns black during/after an impostor capture that renders the
  mission scene into a tableau.
- **Workaround**: call `tableauView.SetSceneUsesSkybox(true)` after `AddTableau` (the engine
  default is off) **and re-apply it on every render callback** (see
  `tableau-view-flags-not-sticky`). Use an unlit backdrop quad behind the captured model for
  the matte background instead of the clear color (unlit tableau display material + a small
  solid-color texture, placed just behind the model and sized to the frustum).
- **Affected**: `FakeImpostorCache.EnsureTableau`, `FakeImpostorCache.OnRender` (matte backdrop).
- **Status**: `verified` (in game: mission sky black after a capture, restored on scene reload;
  decompiled `Texture.CreateTableauTexture` shows the hardcoded `SetSceneUsesSkybox(false)`).
  The flag does not even survive from one tableau render to the next — see
  `tableau-view-flags-not-sticky`.

### tableau-view-flags-not-sticky
Tableau view settings are not persistent across tableau renders. After the first render of a
capture, the engine re-applies defaults (`SetSceneUsesSkybox(false)` among them): pass 0 (magenta)
rendered the live mission sky, pass 1 (cyan) rendered the view's clear color, even though the
whole recipe had been set once before the passes started. Native tableaus treat the settings as
per-frame state.

- **Symptom**: a two-pass tableau capture renders different backgrounds per pass (sky then clear
  color), and the difference matte sees that contrast as full agent coverage.
- **Workaround**: re-apply the full recipe at the top of every continuous-render callback:
  `SetRenderWithPostfx(true)`, `SetScene(scene)`, `SetSceneUsesSkybox(true)`,
  `SetDeleteAfterRendering(false)`, `SetContinuousRendering(true)` - mirroring decompiled
  `Sandbox/View/Map/MapConversationTableau.CharacterTableauContinuousRenderFunction`.
- **Affected**: `FakeImpostorCache.OnRender`.
- **Status**: `verified` (decompiled native callback re-applies the recipe; captures showed the
  background flip between passes).

### scene-entity-moved-after-creation-culled
A top-level `GameEntity` created at the scene origin, then moved with `SetGlobalFrame` to a far
anchor (z = 1000 m for the in-mission impostor capture), is not re-registered in the scene's
spatial structure and is frustum-culled at its new position. Entities that live in an
already-rendered hierarchy (e.g. the fakes' scene root) render at their new frame normally.

- **Symptom**: the matte backdrop quad placed 1.2 m behind the capture model never appeared;
  captures showed the mission sky / the view clear color instead of magenta/cyan, while the model
  at the same anchor rendered.
- **Workaround**: mark the quad `SetMobility(GameEntity.Mobility.Dynamic)` (native pattern for
  runtime-moved entities), parent it to the fakes' scene root (`FakeAgent.Root.Parent`), set the
  frame BEFORE `AddMultiMesh`, then `RecomputeBoundingBox()` and `SetReadyToRender(true)`.
- **Affected**: `FakeImpostorCache.CreateBackdropEntity`.
- **Status**: `verified` (in game: successful captures show magenta/cyan backdrop corners in
  both passes, for foot, mounted and big-monster keys. The very first capture of a session can
  fail once - corners show the sky - and succeed on the automatic in-mission retry, so a
  one-time warm-up retry remains normal).

### billboard-quad-orientation
Bannerlord exposes three independent billboard mechanisms with different geometry contracts.
`MaterialFlags.Billboard_3d` replaces the mesh basis with the camera's screen right/up axes
(the quad must be authored in the local **XY** plane). `MaterialFlags.Billboard_2d` yaws a
standing **XZ** quad around Z, but rotates the authored +Y face away from the camera
(invisible from the player's side with back-face culling). `MetaMesh.SetBillboarding(BillboardType.Up)`
with no material flag yaws a standing XZ quad toward the camera and keeps it upright, and
`ClearMeshes()` resets the MetaMesh billboard property.

None of these fit a heading atlas: the quad must pivot only in 90 deg steps when the view
changes, never continuously. Impostor quads therefore use **no billboard at all** - a
heading-locked XZ quad whose world yaw is `heading - view * 90 deg`, keeping its front within
45 deg of the camera, rebuilt only when the atlas view changes (not per frame).

- **Workaround**: `FakeAgent.BuildImpostorQuad` bakes the per-view yaw; `FakeImpostorBatch`
  builds its own world-space XZ quads with the same baked yaw and atlas view per member.
- **Affected**: `FakeAgent.BuildImpostorQuad`, `FakeAgent.RefreshImpostorView`,
  `FakeImpostorBatch.AddQuad`.
- **Status**: `verified` (all billboard modes were tested in game and removed; the
  heading-locked quad is the surviving path).

### impostor-material
The impostor quad material is a per-quad **copy of the reference transparent material**
`ze_gold_pile_tileable_transparent_noborder`: `pbr_metallic`, `alpha_test` (0.20),
`GbufferAlphaBlend`, `TwoSided`. `FakeAgentImpostor.CreateImpostorMaterial()` returns the copy and
`FakeAgentImpostor.OnImpostorTextureReady` binds the keyed atlas to `DiffuseMap`. Individual quads and merged
batches use the same helper, so they cannot diverge.

- **Why a copy of a shipped material**: material shader flags are **per shader**, not global.
  Hand-building a pbr material from a tableau copy wrote the wrong bits (`use_tableau_blending`
  keeps `diffuse_alpha = 1.0` under `calculate_alpha_standart`, so the alpha test had nothing to
  clip and the quad rendered opaque). Starting from the real transparent resource avoids the
  whole flag table.
- **Texture loader is part of the recipe**: `Texture.CreateFromMemory` / `CreateFromByteArray`
  produce a texture whose alpha the pbr sampler ignores. The keyed PNG must be loaded with
  `Texture.CreateTextureFromPath`, which takes a path **relative to a `PlatformFileType`
  root** - an absolute directory returns `null`, which silently falls back to
  `Texture.LoadTextureFromPath` (the no-alpha loader), and there is no "module" root type
  (`PlatformFileType` = User / Application / Temporary only). The atlas therefore lives in
  the module folder (the store) and is copied once per load into the host's
  **ProgramData** staging folder (`PlatformFileType.Application`, `<ModuleName>/Impostors`)
  for the engine to load.
  The chosen loader is logged once per session; anything other than `CreateTextureFromPath`
  means the alpha cutout is degraded, and a bounded per-frame retry re-asks the native loader.
- **Visibility mask**: `VisibilityMaskFlags.Final` is only `0x1`; the shadow passes are
  `ShadowStatic = 0x10` and `ShadowDynamic = 0x20`. Impostor MetaMeshes (individual and batch
  slots) are published with `DefaultStatic` (`0x31`); hidden double-buffer slots use `0`.
- **Lighting orientation**: the atlas carries baked mission lighting, so `pbr_metallic` would
  light the quad a second time. With a per-face normal, brightness swung with the quad heading
  (harsh lit/dark bands across a crowd). Impostor quads therefore use a **world-up vertex
  normal**: N.L becomes constant for every heading, while the shadow map still darkens quads
  standing in shadow. The flat quads can still let the background show between overlapping
  silhouettes at grazing angles - that is geometry, not alpha.
- **Files written at runtime**: the atlas is persisted per host at
  `Modules/<host module>/Impostors/<key>_alpha_<tag>.png` and reused across sessions while the
  mission time of day stays within 0.75 h. A copy is staged in
  `Documents/Mount and Blade II Bannerlord/Alliance/Impostors/` for the engine loader; both are
  auto-created caches and safe to delete. Per-view raw dumps (`*_<tag>_v<view>_f<frame>_p<pass>.png`)
  are transient and removed after a successful matte.
- **Affected**: `FakeAgentImpostor.CreateImpostorMaterial`, `FakeAgentImpostor.ImpostorShadowVisibilityMask`,
  `FakeAgentImpostor.OnImpostorTextureReady`, `FakeImpostorCache.LoadKeyedTexture`,
  `FakeImpostorBatch.Rebuild`.
- **Status**: `verified` (in-game alpha cutout with the gold-pile material loaded through
  `CreateTextureFromPath`; the world-up normal gives stable brightness across headings with
  correct shadow darkening; the atlas alpha is effectively binary (0/255), so the alpha-test
  threshold is not what makes the background show through between silhouettes).

### impostor-multiview-atlas
A single front-view billboard is deceptive as soon as the camera sees a fake from the side or
behind: a formation facing away from the player still shows faces, and flanking columns look
mirrored. The impostor texture carries four captures (front, right, back, left) in an atlas
sampled by the quad's UVs instead of the full 0..1 range.

- **Capture**: rotate the frozen capture model in 90 deg steps around its calibrated front yaw
  (`_captureFrontYaw`), keeping the camera, sun and backdrop fixed so each side is lit by the
  mission atmosphere. Frame the camera on the largest radial extent from the capture anchor
  (not the AABB span): every view rotates around the anchor, and a mount's head reaches far in
  front of the saddle, so span-based framing clipped the horse's head at the atlas edge. Every
  rotation MUST re-apply the race scale baked into the entity frame (`FakeAgent.BodyScale`): a
  fresh `Mat3` has unit basis vectors, and dropping the scale rendered giant races at
  skeleton-native size inside a frame sized for their scaled bounds (human-sized impostors on a
  giant quad). The matte step measures the alpha silhouette against the frame and warns when a
  scaled race comes out implausibly short.
- **Atlas**: one PNG per view/pose/pass; compose the magenta (and cyan) views for every pose
  into a 4-column x 9-row atlas (512x2304 at 128x256 per tile, `ViewCount` columns,
  `FrameCount = IdleFrame + WalkFrameCount` rows) in managed memory, then run the difference
  matte/bleed on the whole atlas. The quad maps its 0..1 UV rectangle into one tile
  (`FakeImpostorCache.GetTileUv`), so the atlas costs one texture and one draw call per batch -
  no steady-state FPS cost, only capture time and texture memory. Tile UVs are inset by two
  atlas texels (`TileInsetPixels`): sampling exactly on the tile boundary blended the top edge
  of every quad with the bottom row of the tile above (the previous pose's feet/shadow),
  drawing a line of pixels across the top of each billboard.
- **Capture start**: the capture waits until `GameEntity.CheckResources(addToQueue, checkFaceResources)`
  reports the body and mount meshes/textures as loaded (`FakeAgent.AreVisualResourcesReady`), on
  top of `ModelSettleFrames` (armor/head resources stream in over a dozen frames; dumping earlier
  baked headless/gearless first poses). The wait is capped by `MaxSettleFrames` so an unpumped
  queue can never stall generation.
- **Poses**: row 0 is the captured idle pose (standing/batched crowd); rows 1..8 are evenly
  spaced walk poses, sampled per view by setting the body/mount/rider clip at
  `phase = (row - 1) / WalkFrameCount` (idle at phase 0) and force-ticking the frozen skeleton
  (`FakeAgent.SetCapturePose`). Batches are stationary by construction, so their merged mesh
  always samples the idle row and needs no animation at all. MOVING fakes stay individual and
  build one quad per pose for their current view, each quad in its OWN `MetaMesh` component
  (`RebuildImpostorPoseMeshes`); animation then only toggles component visibility
  (`ShowImpostorPose`). Per-submesh `Mesh.SetVisibilityMask` is NOT honored through a
  `MetaMesh` (all pose quads render at once); `MetaMesh` masks are. The pose cadence comes
  from `MBAnimation.GetAnimationDuration` of the captured walk clip
  (`FakeImpostorCache.SetWalkCycleSeconds`), so one full atlas cycle takes the clip's real
  duration; view rebuilds share the per-frame budget (`MaxViewRebuildsPerFrame`), so a mass
  move costs visibility flips, not mesh rebuilds. Changing `WalkFrameCount` or the atlas
  layout requires bumping `AtlasTag` so persisted atlases of the old layout are ignored.
- **View choice**: `GetViewIndex(heading, origin, camera)` picks the sector from the fake's
  actual heading relative to the camera (0 front, +90 right, 180 back, -90 left), matching the
  capture rotation order. Merged batches bake per-member atlas UVs and heading-locked quad yaw
  during their camera-drift rebuilds; individual/moving quads rebuild their pose set when the
  sector changes (budgeted). Because the quad rotates with the fake instead of tracking the
  camera, moving impostors stay visible from side and rear.
- **Affected**: `FakeImpostorCache` (`ViewCount`, `WalkFrameCount`, `IdleFrame`, `GetTileUv`,
  `GetViewIndex`, `CurrentWalkFrame`, `SetWalkCycleSeconds`, `ComposeViewAtlas`,
  `ApplyCaptureView`, `ApplyCapturePose`), `FakeImpostorBatch.AddQuad`, `FakeAgent`
  (`RefreshImpostorView`, `RebuildImpostorPoseMeshes`, `EnsureImpostorPoseComponents`,
  `ShowImpostorPose`, `BuildImpostorQuad`, `SetCapturePose`, `GetCaptureWalkCycleSeconds`,
  `AreVisualResourcesReady`).
- **Status**: `implemented` (four heading-locked views x (idle + 8 walk poses) at 128x256 per
  tile; standing crowd is static, moving quads walk on a budgeted rebuild; atlas sizes and
  view correctness verified in game, walk animation still awaiting an in-game check).


### tableau-postfx-aa-blends-capture-background
Postfx anti-aliasing (FXAA/SMAA/temporal) and sharpening run after the scene compositing, so
they mix the capture background into the model's silhouette pixels. A two-background difference
matte cannot separate that mix exactly and bakes a colored fringe (vivid green/magenta specks
on thin geometry); cloth simulation advancing between the two passes adds a geometry shift on
top.

- **Symptom**: magenta/green rim or specks on impostor silhouettes, mostly on thin pikes,
  plumes and banners.
- **Workaround**: for the two matte passes clear the AA/sharpen bits in
  `SceneView.SetPostfxConfigParams` (keep tonemapping/bloom: `0xFFFBF83F`), freeze the capture
  model's skeleton **and** cloth (`SetClothComponentKeepStateOfAllMeshes(true)`), then bleed
  fringe color from the nearest trusted pixel and drop fringe-only islands that still carry a
  strong background hue.
- **Affected**: `FakeImpostorCache` (capture pipeline + `CleanFringe`).
- **Status**: `verified` (temporal filter alone was not enough).

### cutout-mip-filtering-pulls-transparent-rgb
Texture sampling (bilinear filtering and mip levels) averages RGB independently of alpha. An
alpha-tested impostor cutout therefore blends the RGB of fully transparent texels into the visible
edge. The difference matte left the magenta/cyan backdrop color in every transparent texel
(alpha 0), so minified billboards showed a purple outline even though the visible texels
themselves were clean.

- **Symptom**: magenta (or cyan) fringe/halo around distant LOD2 impostors, strongest when the
  quad is small; the full-resolution alpha PNG looks clean at the silhouette.
- **Workaround**: alpha-bleed the texture before the engine builds mips: an 8-connected
  multi-source BFS from every opaque texel fills the RGB of all other texels with the nearest
  silhouette color (alpha untouched). Applied before saving the alpha PNG and to persisted PNGs
  on load.
- **Affected**: `FakeImpostorCache.BleedBackgroundColor`, `TryMatteFromDumps`,
  `TryServeFromPersistedAlpha`.
- **Status**: `verified` (every transparent texel carried the matte color; a plain downscale
  reproduced the halo and the bled texture removed it).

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

- **Used by**: `FakeAgent.WeaponFrameOf` (item rotation from XML degrees).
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
| `FakeAgent.cs` | 1400+ lines carrying multiple pipeline claims (synchronous mesh loading, facial animation quirks, holster conventions). Split and extract its claims here. |
| `PvCFlagDominationSpawningBehavior.cs` | "Copied from native, unusable" — is native's spawning behavior replaceable by `PvCSpawnBehavior` now? |
| `TeamSelectView.cs` | Team-switch agent/controller ownership bug — our bug or native? Investigate, then document or delete the note. |
| `SceneList.cs` | Full scene preload takes tens of seconds every mission load — engine cost or our scan cost? Measure before optimizing. |
