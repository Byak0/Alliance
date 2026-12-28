# FakeArmy — fake agents & impostor crowds

`Alliance.Common/Core/FakeArmy` implements lightweight crowd units ("fake agents") and their
LOD system. Engine-level limitations these rely on or work around live in
[docs/native_limitations.md](native_limitations.md) — this file documents the FakeArmy system
itself: architecture, capture pipeline, materials and rendering choices.

## Tiers

A `FakeAgent` renders at one of three tiers (see `FakeAgent.FakeAgentTier`):

| Tier | What it is | Cost |
|---|---|---|
| Lod0 | Native body generator on an animation-bound skeleton: face morphs, skin tone, hair/beard, culture colors | Most expensive; client only, requires a Game (FaceGen); currently disabled by the auto-LOD (FaceGen asserts in live missions) |
| Lod1 | Raw skeleton wearing body/clothing meshes + rigid weapons on hand/holster bones. No morph key | Moderate; budget-capped by the auto-LOD |
| Lod2 | Heading-locked textured billboard (rider + mount) fed by a pre-generated texture atlas | One mesh + one draw call; for distant agents and very large crowds |

Tiering is chosen at creation (`tier:` constructor parameter), switched at runtime through
`FakeAgent.SetTier`, and managed automatically per camera distance for opt-in fakes
(`autoTier: true`) by `FakeAgentTierManager` (Lod0 < 18 m, Lod1 < 30 m, 400 unpinned Lod1
budget — pinned heroes/banner bearers render on top of it, frame-sliced; a just-switched
fake cannot re-switch for 2 s — cooldown on BOTH directions;
the ring follows the camera CONTINUOUSLY under a small per-frame apply budget (2 ms,
nearest-first, ≤64 tier changes queued per scan) so runs don't strand the player amid
billboards and stops don't pop the ring in one burst; switching freezes only as a safety
net for fly-camera speeds > ~12 m/s).
Heroes/banner bearers are pinned to Lod1 inside a 60 m radius; beyond it they demote to
Lod2 once their impostor atlas exists (no atlas -> stay Lod1, never invisible). The frame
is render-bound by skinned skeletons (~5 µs each at crowd scale), so the Lod1 budget is
the main fidelity/FPS knob.

## Files

| File | Role | Visibility |
|---|---|---|
| `FakeAgent.cs` | State, facade API, movement/tick/animation, tier switching, `TickAll` | public — the mod-facing API |
| `FakeAgentHelper.cs` | Shared utilities: clip resolution, holster rigs, weapon frames, team colors, bone resolution | public — mod-facing |
| `FakeAgentVisuals.cs` | Tier visual builders + all dressing (weapons, mounts, banners) | internal |
| `FakeAgentImpostor.cs` | Per-fake Lod2 runtime: quad material/geometry, texture application, view/walk-pose animation, batch membership | internal |
| `FakeAgentTierManager.cs` | Automatic distance-based LOD (scan + frame-budgeted apply) | public |
| `FakeAgentStore.cs` | Tracks fakes owned by persistent staged-extras groups | public |
| `FakeImpostorCache.cs` | Impostor texture generation state machine + registry | public |
| `FakeImpostorCaptureScene.cs` | Dedicated capture scene, camera, framing, calibration | internal |
| `FakeImpostorImage.cs` | Pure pixel processing (PNG decode/encode, atlas composition) | internal |
| `FakeImpostorFiles.cs` | File store/naming, frame-height sidecar, ProgramData staging | internal |
| `FakeImpostorBatch.cs` | Merged meshes for STATIC impostors (one draw call per texture key) | public |
| `FakeImpostorPreflight.cs` | Startup scan: enumerates expected impostor keys, reports missing atlases | public |
| `ImpostorBakeTrigger.cs` | Menu-state detection + host dispatch (kit mission vs MP lobby background bake) | public |
| `Bake/ImpostorBakeController.cs` | Bake-session lifecycle + progress (single owner for both host paths) | public |
| `Bake/ImpostorBakeGameManager.cs` | Kit-path game manager + launcher + minimal mission opener | public |
| `Bake/ImpostorBakeMissionBehavior.cs` | Kit-path glue: enumerate, enqueue, mission end | public |
| `Bake/ImpostorBakeCaptureDebugTextureProvider.cs` | Live agent preview (capture render target) for the bake overlay | public |
| `Bake/ImpostorBakeMissionView.cs` + `ImpostorBakeVM.cs` | Bake overlay (native LoadingWindow look), shared by both paths | public |

## Impostor capture pipeline

One capture at a time, streamed over frames, driven by `FakeImpostorCache.Tick()` from the
host SubModules' `OnApplicationTick` (runs between missions too). Textures are keyed by
character + culture + colors + mounted and persisted as PNGs in the module's own `Impostors`
folder, so later sessions skip generation.

### Scene

The capture scene is a dedicated EMPTY scene (created once, never destroyed — see
`tableau-scene-lifetime` in native_limitations.md) lit by our own atmosphere:

- `SetAtmosphereWithName("al_fake_capture")` — a copy of the native `inventory` atmosphere
  (the one the character tableaus use) deployed with the module. It provides bright neutral
  gray ambient + warm sun + no fog, without the default empty-scene blue ambient.
- `SetShadow(true)` so the model is shadow-lit like a real agent.

### Transparency — single pass, no matte

`SetClearColor(0u)` clears the render target with **alpha 0**; the model renders opaque over
it. The RT preserves that alpha through postfx (verified: dumped alpha is strictly binary
0 background / 255 model) — the same mechanism native character tableaus use for transparent
UI portraits. Each dumped tile IS the transparent texture:

- 136 renders per key (8 views x (16 walk phases + 1 idle)), dumped to disk (render-target readback access-violates,
  so pixels go through disk: `SaveToFile` -> System.Drawing decode -> compose -> re-save).
- The former magenta/cyan two-background difference matte (two passes, backdrop quads,
  least-squares un-mix, fringe cleanup, alpha bleed) is fully deleted — it existed only because
  nobody had tried clear-alpha capture.
- Note: transparent texels are black RGB now (clear color). Mip filtering blends RGB
  independently of alpha, so a distant impostor could show a dark fringe — not observed in
  game so far; if it appears, reinstate an alpha-bleed pass in `FakeImpostorImage`
  (see `cutout-mip-filtering-pulls-transparent-rgb` in native_limitations.md).

### Atlas

The tableau is one tile (128x256); the render loop walks views x poses and dumps one PNG per
tile, then `FakeImpostorImage.ComposeAtlas` pastes them into the final atlas:

- An IDLE COLUMN on the left (one 128x256 tile per view, stacked), then one column per view
  (8 sectors of 45°) holding the 16 evenly spaced walk phases as rows. The walk grid is
  EXACTLY `WalkFrameCount` rows tall so the movers' args Y offset wraps natively over the
  walk cycle (no idle frame inside the loop); statics/individual-idle sample the idle column.
  Changing the layout requires bumping the store `FakeImpostorFiles.Version` (full re-bake).
- Tile UVs are inset by 2 atlas texels (`TileInsetPixels`): sampling exactly on a tile
  boundary blended the quad's top edge with the bottom row of the tile above — a line of
  pixels across the top of every billboard.
- Capture waits for `GameEntity.CheckResources` on the model (heads/armor stream in over a
  dozen frames; dumping earlier baked headless first poses), capped by `MaxSettleFrames`.
- Walk-pose cadence = the captured walk clip's real duration
  (`MBAnimation.GetAnimationDuration`), so the billboard animates at the real gait speed.
- Changing the tile layout requires bumping the format tag in the file names.

### Framing & calibration

The camera frames the model's actual bounds (largest radial extent from the anchor — a mount's
head reaches far in front of the saddle), and every view rotation RE-APPLIES the race scale
from `FakeAgent.BodyScale` (a fresh `Mat3` drops it — giant races rendered human-sized).
A thorax-bone facing calibration corrects models that spawn a quarter turn sideways.
The world height the texture covers is persisted in a `.frame` sidecar and sizes every quad
of that key.

## Preflight & impostor bake mission

Generation is normally lazy: an atlas is only baked when a Lod2 fake actually requests its
key (invisible quad until the texture arrives). To avoid that cold-start stutter mid-game,
missing atlases are baked up front by a dedicated **bake mission** that doubles as a loading
screen:

1. `FakeImpostorPreflight` enumerates the expected keys from the **troop-class multiplayer
   characters** defined in the active modules (`AllianceData.Instance.GetMultiplayerCharacters()`
   filtered to the `Troop` class — heroes/banner bearers are deliberately NOT baked: baking
   them would roughly triple the atlas count and bake time for a category that is scarce in
   real formations; the tier manager's pin-radius demotion therefore stays dormant for them
   — no atlas means they keep their Lod1 skeleton, never invisible), expanded by every
   equipment roster seed (mounted variants come free from mounted rosters, `swapColors` off). Sweeping
   a scenario-referenced subset instead proved pointless: the bake must cover everything the
   mods define. Multiple roster seeds can collapse to the same key (same
   mounted flag) - one atlas covers them, requests are deduped by key. A key is
   "present" by the same test the runtime lazy path uses: complete atlas PNG **and**
   readable `.frame` sidecar.
2. `ImpostorBakeTrigger.Tick()` (called from the Client and Editor SubModules'
   `OnApplicationTick`) waits for a menu state (`GameStateManager.Current.ActiveState is
   InitialState or LobbyState` — MP clients launched with `/multiplayer` go straight to the
   native LobbyState and never see InitialState), then — when atlases are missing — starts
   the bake. **The bake only ever runs in a menu state** (InitialState/LobbyState): it is the
   enforced prebake, the client must never bake during gameplay — un-baked impostors simply
   stay invisible in missions (runtime generation outside a bake session is disabled). Per
   host:
   - **Editor**: never auto-bakes (an automatic run spams asserts over the editor); the
     manual "Bake Impostors" initial-state entry is the only kit path there.
   - **Kit/SP client** (`Alliance.Client` launched without `/multiplayer`): auto-bakes on
     `InitialState` — the initial menu is the only allowed bake moment, before any game
     exists. Requires the CustomBattle module in the launcher's module set (the kit path
     builds on the native `CustomGame`); the trigger probes whether that assembly was loaded
     and skips with a log otherwise (no bake, no crash).
   - **MP client**: fires on `LobbyState` (since `/multiplayer` clients never see
     InitialState) and opens the mission inside the already-running MP game
     (`MissionState.OpenNew`, no game manager — a `StartNewGame` over the live MP game
     freezes the client, tested). The login screen cannot be hijacked: the MP game boots in
     the background during it and pushes its lobby right after any takeover, NRE-ing
     `MPLobbyVM` while the platform is not signed in (tested). The mission occupies the
     screen when it opens, so players cannot join a server until the bake is done.
   Kit auto attempts are bounded to two per session (a broken bake must not loop the host)
   and re-armed after each bake session, so a timed-out bake retries once at the next menu;
   the MP lobby bake runs once per session; a session's timeout scales with the key count
   (`ImpostorBakeController`: 300 s floor + 20 s per expected key — a v3 atlas is 136 renders
   per key, so a fixed cap stranded partial bakes). NOTE: an MP client's menu-time module set
   is whatever the launcher selected (often just Native + Multiplayer + Alliance), so only
   those modules' content is swept there; and the Impostors store is per host module (the kit
   bakes into `Alliance.Editor/Impostors`, a client into `Alliance/Impostors`) - kit bakes do
   NOT propagate to clients unless the folder is distributed with the module.
3. The bake mission is MINIMAL on purpose: no player, no parties, no deployment, no combat -
   `MissionState.OpenNew` prepends the native defaults (`BasicMissionHandler`,
   `CasualtyHandler`, `AgentCommonAILogic`) and the behavior list is just the bake behavior
   + its overlay, on a tiny native scene (`character_menu_new`, ~0.1 MB - instant load, and
   no custom-battle deployment-zone requirement, which is what made MP battle maps assert).
   `ImpostorBakeMissionBehavior` reloads the AllianceData character catalog (the menu-time
   merged XML is module-dependent and can miss content characters), re-enumerates the
   missing keys, queues them via `FakeImpostorCache.TryEnqueueGeneration` (bypasses the
   in-memory `MaxTextures` cap: a bake persists to disk, and `OnMissionEnded` drops the
   session textures when the mission ends), reports progress as statics, and calls
   `Mission.EndMission()` once the queue drains plus a grace window - after completing the
   native initial-spawn bookkeeping (`Mission.OnInitialSpawnCompleted` for both sides, which
   an agent-less mission never triggers and whose absence asserts at end). `End` skips kit
   sessions; MP sessions cannot be skipped (players would join servers on an un-baked cache).
4. The Gauntlet overlay (`ImpostorBakeMissionView` + `ImpostorBakeVM` +
   `GUI/Prefabs/FakeArmy/ImpostorBakeOverlay.xml`) is an OPAQUE full-screen loading screen:
   title, status, progress bar, `done / total` and the key currently being captured. The
   scene itself is never visible. Added explicitly to the mission's behavior list — NOT
   `[DefaultView]`, so regular missions are never touched.

After one successful bake the atlases are on disk and every later launch serves them from
disk instantly (`TryServeFromPersistedAlpha`), so the mission only appears when something is
actually missing. The capture pipeline itself is pumped by the host SubModule's
`OnApplicationTick` exactly as in normal missions.

## Capture material

`FakeAgentImpostor.CreateImpostorMaterial` builds the material from `Material.GetDefaultMaterial()`
instead of referencing the native `ze_gold_pile_tileable_transparent_noborder` asset:

- shader `pbr_metallic`, shader flags `4718736` (the flag table is what actually drives the
  pbr alpha path — `Material.Flags` alone does NOT; this magic number encodes the
  gold-pile-equivalent flags), alpha test 0.196,
- default normal/specular textures,
- dynamic shadow receiver, TwoSided off (quads are real shadow receivers AND casters).

Gotcha: material shader flags are per shader, not global — a hand-built material with the
wrong bits keeps `diffuse_alpha = 1.0` and the alpha test has nothing to clip (opaque quads).
The atlas is loaded through `Texture.CreateTextureFromPath` — the only engine loader that
preserves alpha; it requires a path relative to a `PlatformFileType` root, and there is no
"module" root type, so the atlas is copied once per load into the host's ProgramData staging
folder (`PlatformFileType.Application`, `<ModuleName>/Impostors`).

### MP client readback: R/B-swapped channels (workaround)

The tableau readback (`Texture.SaveToFile`) yields the pixel channels **R and B swapped on
MP client hosts** — verified by identical captures of the same character in both hosts
differing by an exact R↔B swap (G identical per pixel). The swap happens in the engine's
native RT→PNG dump (C++ side, `ITexture.SaveToFile`): the tableau render target's channel
format apparently differs per host context (kit = RGBA, MP client = BGRA-like), and the
dumper writes raw channels. Display output is unaffected (the on-screen render is correct),
only the dumped PNG is swapped.

Workaround: the trigger flags MP client hosts (`FakeImpostorCache.SwapRedBlueCaptures`,
set when the host reaches the MP `LobbyState`), and the atlas composition counter-swaps
R/B per pixel before writing (`FakeImpostorImage.ComposeAtlas`). The `TINT` diagnostic in
the silhouette log prints the corrected colors and is the regression check: kit and MP
values must match. If the native cause is ever identified (RT format selection), the
counter-swap can be dropped.

## Quad rendering

- Heading-locked XZ quads, no billboard mode: world yaw = `heading - view * 90 deg`, so the
  quad shows the atlas side the viewer actually sees, pivoting only at 90 deg view changes
  (all native billboard mechanisms were tested and rejected — continuous pivoting conflicts
  with a heading atlas, and `ClearMeshes()` resets MetaMesh billboard state).
- Vertex normal = 50/50 blend of the quad's face direction and world-up
  (`FakeAgentImpostor.GetQuadNormal`): the displayed tile was captured from that side, so
  baked shading and the in-game sun response agree per body side, while the world-up half
  dampens the brightness swing across crowd headings.
- Published with visibility mask `DefaultStatic` (0x31) so the shadow passes receive them.
- MOVING fakes STAY in their batch: the merged mesh bakes their current position/heading and
  walk-pose row at a DISTANCE-ADAPTIVE re-bake rate (`FakeImpostorBatch.FarMoverInterval`:
  the batch's nearest mover x 0.0008 s under a ~3 ms/frame time budget - used by the legacy
  path and by the shader path's recenters). The former near-camera individual band (45 m
  fallback / 60 m rejoin) is REMOVED: it existed to hide the merged re-bake stepping, and the
  rigid-formation shader removes re-bakes entirely - every LOD2 stays batched at any camera
  distance. This is what removed
  the movement bottleneck: 10k walkers used to render as ~10k individual draw submissions,
  they now render inside a couple of dozen batch draw calls (two per texture key).
  Kill switch: `FakeAgentImpostor.ImpostorBatching`.

## Batching

`FakeImpostorBatch` merges every impostor of a texture key into ONE entity holding TWO
double-buffered mesh pairs: a STATICS pair and a MOVERS pair — two draw calls per key instead
of 10k draw calls (draw-call submission was the crowd bottleneck). Rebuilds are double-buffered
(a rebuild writes the hidden slot, publishes it, and hides the previous slot one tick later —
hiding in the same tick blinked the whole batch). Budgets per frame: 8 urgent (static ghost
removal), 8 mover re-bakes under a 3 ms budget (dedicated lane), 2 regular (drift / membership). Re-aim: merged
quads cannot billboard individually, so views are recomputed once the camera moved > 8 m from
the bake position — but only after a cheap managed pre-pass (<c>AnyViewChanged</c>: one atan2
per member) confirms at least one member's atlas view actually changes; a drift that stays
inside every member's current 45° sector just rebases the drift anchor and skips the mesh
rebuild entirely (the rebuilt geometry would be identical). Batches containing MOVING members
re-bake the movers pair at a DISTANCE-ADAPTIVE rate (the batch's nearest mover's distance x
0.0008 s: 45 m → 40 ms, 100 m → 80 ms, 200 m → 160 ms — a mover at D meters only needs
re-baking every D x 0.0008 s to stay within ~1.5 px of its true position; the fixed interval
starved far bakes into 15-20 cm steps and multi-second gaps). The statics pair is never
touched during a march, so the standing crowd is rock stable — splitting the pairs is what
fixed the far-crowd glitter). The walk cycle is NOT baked uniformly: every
mover quad is baked at ITS OWN walk phase row (its random phase offset) of its view column, and
the movers MetaMeshes' per-MetaMesh vector args slide the whole mesh down the rows per frame
(the same mechanism individual impostors use for tile selection) — smooth pose animation at
zero rebuild cost, per-member views AND phases preserved. The wrap is seamless: the walk grid
is exactly the cycle's row count (idle lives in its own column, never sampled while moving).
Arrivals SETTLE: the member keeps animating until its displayed phase hits a blend-friendly
pose (the legs-together passing poses) AND after the ground-Z glide lands, then switches to
the statics pair — no mid-stride
walk-to-idle cut; the ground Z also glides past arrival instead of snapping. Dead-member
pruning is a safety net (Despawn/Leave remove membership on the real paths) and runs one
batch every 10 ticks. Kill switch: `FakeAgentImpostor.ImpostorBatching`.


### Rigid-formation mover offsets (shader, working - benchmark F7 / AL_AUTO_BENCH)

A custom shader family, `al_impostor_batch`, lets a formation march without mover
re-bakes: the movers mesh is baked once, the C# translates it per frame, and the
shader aligns every vertex to the engine terrain heightmap.

Division of labor (validated in game):
- XY translation - C# side. Each tick the batch pushes the moving members'
  centroid delta since the last bake into the per-Mesh vector argument
  (SetVectorArgument(offsetX, offsetY, 0, 1) on both slots; w = enable), and
  applies it as the movers slots' Frame (validated: the rendered crowd moves).
  The same offset rides the args: the shader uses it to sample the terrain at
  the CURRENT visual position (the slot frame does not reach g_world as seen by
  the input modifier).
- Z alignment - shader side. The vertex shader input modifier (gated on
  args.w > 0.5, armed only on the movers pair) overwrites each vertex z with
  terrain_height_at(baked xy + args offset) + height_above_terrain, the latter
  carried in the vertex color (r = 0 bottom / 255 top, g = quad height in
  1/50 m units). It is stateless: no re-bake can snap it, and CPU/GPU height
  sampling differences never show. Baked z (CPU-sampled terrain) only feeds the
  culling bounds.
- The terrain heightmap is a global SRV the engine binds per draw; it IS
  reachable from our custom family (validated: the crowd follows the relief
  while marching). Do not "simplify" the family away.

Material: the impostor batch material uses the `al_impostor_batch` family
(FakeAgentImpostor.BatchShader). A native `outer_mesh` material clone was tried
as a shortcut and abandoned - the clone's compiled shaders do not include our
functions file, so nothing of ours ran while it was bound (a whole debugging
session was lost to that). The OUTER_MESH_RENDERING define in the family's
Custom Defines is inert for us (the native vertex-color blend block is gated
off by our alpha = 255) and can be removed in the inspector at will.

Authoring goes through the Modding Kit editor's Shader Inspector (Resource
Browser -> Create Override -> Shader -> pbr_metallic, renamed
`al_impostor_batch`): the inspector generates the 6 pass-variant .rs sources
and registers the family (Save + Generate Shader). The only file we author is
the functions include `_Module\Shaders\Sources\al_impostor_batch_functions.rsh`,
published to the game root Shaders\Sources at SubModule load by
ShaderSourceDeployer (see below). GOTCHA: in the gbuffer pass the
mesh_vector_argument macro expands to
`g_meshf1_buffer[g_meshf1_offset + In.instanceID]` - any function touching it
MUST name its RGL_VS_INPUT parameter `In` (the engine's own deformers follow
this convention). Shader compile validation without launching the game:
`_Module\Shaders\Compile-all.ps1` (wraps D3DCompile with the engine's pass
defines).

Cache note: the engine keeps a per-user JIT shader cache in
`C:\ProgramData\Mount and Blade II Bannerlord\Shaders\CoreShaders` - keyed on
the shader name, NOT on include content: after any functions-file edit, delete
the folder (it rebuilds).

Shader sources publication: the sources ship inside the module
(`_Module\Shaders\Sources`, deployed to `Modules\<id>\Shaders\Sources` by the
build) and are copied to the game root `Shaders\Sources` at SubModule load by
`Alliance.Common\Utils\ShaderSourceDeployer` (only missing/differing files are
copied; runs before any mission, hence before the JIT compile). The csproj no
longer writes outside the module folder, so releases stay engine-agnostic.

Formation integrity (C#):
- The offset population is the still-marching members only; members that
  arrived (destination consumed, settle pending) are future statics - counting
  them froze the centroid and faked drift bursts after every march.
- Members joining mid-march (e.g. an impostor texture arriving) get
  RigidBakedPos initialized at OnMemberStartMove - otherwise their whole
  position counts as drift.
- Every membership change (join/leave/prune/start/stop) rebases the baked
  centroid onto the current marching set while preserving the applied offset -
  the mesh must not move.
- A member still diverging > 0.5 m from the shared translation drops the batch
  back to normal re-bakes (logged DRIFT-FALLBACK, Debug); an offset > 12 m
  triggers a recentering bake (seamless with the stateless z).
- The double-buffered publish re-arms the args/frame on the NEW slot only; the
  old slot still renders one tick with its own state - resetting it there
  ghost-jumps the crowd for a frame (the visible "double batch" flicker).
  While PendingDisplay, the per-tick offset writes are skipped.
- The mesh gets padded external bounds (SetExternalBoundingBox, 30 m): the
  engine culls the mesh by the CPU-side box, and GPU-displaced vertices
  outside it make the whole crowd vanish - the historic "LOD2 disappear during
  the march".

Unattended runs: setting AL_AUTO_BENCH=1 on the editor host (launchSettings
profile "Alliance Benchmark (auto)") auto-starts the benchmark from the main
menu, spawns a pure-impostor crowd (officers skipped, tiers frozen), runs the
static measure + a scripted 20 m march with screenshots/CSV/diagnostics, and
goes idle after logging "AUTO-RUN complete" - the external runner stops the
process (ExitProcess hard-freezes the engine).
The assert popups the engine raises are dismissed automatically by
[AssertAutoIgnore](https://github.com/poheniks/AssertAutoIgnore) (by poheniks)
- the exe ships in `Alliance.Editor/Tools/`.

Known next step: the atlas view selection (yaw rotation + texture swap) still
re-bakes a batch when the camera drifts (ReyawDistance). It could move into
the shader: bake the member heading into the free vertex-color channel (b),
compute the view index from the camera angle per vertex, and offset the UV
onto the atlas grid - removing the re-yaw re-bakes for both pairs.
