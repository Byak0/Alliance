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
| Lod1 | Raw skeleton wearing body/clothing meshes + rigid weapons on hand/holster bones. No morph key | Moderate; unlimited |
| Lod2 | Heading-locked textured billboard (rider + mount) fed by a pre-generated texture atlas | One mesh + one draw call; for distant agents and very large crowds |

Tiering is chosen at creation (`tier:` constructor parameter), switched at runtime through
`FakeAgent.SetTier`, and managed automatically per camera distance for opt-in fakes
(`autoTier: true`) by `FakeAgentTierManager` (Lod0 < 18 m, Lod1 < 55 m, budgeted, frame-sliced).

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

- 36 renders per key (4 views x 9 poses), dumped to disk (render-target readback access-violates,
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

- 4 columns = views (front/right/back/left of the fake's heading), 9 rows = poses
  (row 0 = idle for the standing/batched crowd, rows 1..8 = evenly spaced walk phases).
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
- MOVING fakes stay individual (they leave the batch and rejoin on arrival) and build one
  quad per pose in their own `MetaMesh` component: pose animation is a visibility toggle
  between components. Per-submesh `Mesh.SetVisibilityMask` is NOT honored through a
  `MetaMesh` — all pose quads would render at once; `MetaMesh` masks are honored.

## Batching

`FakeImpostorBatch` merges every STATIC impostor of a texture key into ONE world-space mesh:
one entity + one draw call per key (10k impostors / ~25 keys, instead of 10k draw calls —
draw-call submission was the crowd bottleneck). Rebuilds are double-buffered (a rebuild writes
the hidden slot, publishes it, and hides the previous slot one tick later — hiding in the same
tick blinked the whole batch) and budgeted (2 regular + 8 urgent per frame, urgent = a member
left and its ghost would cover the new visual). Re-aim: merged quads cannot billboard
individually, so views are recomputed once the camera moved > 8 m from the bake position.
Kill switch: `FakeAgent.ImpostorBatching`.
