# Space Engineers Vulkan Renderer

A native **Vulkan** renderer for Space Engineers 1, delivered as a Pulsar client plugin. It replaces
the stock Direct3D 11 renderer through the game's `IMyRender` / render-message boundary instead of
patching D3D11, with one code path intended for Windows and Linux (Linux is tested first).

The project goal is to match stock visuals first, then exceed them with modern techniques: GPU-driven
rendering, better lighting and shadows, IBL/GI, TAA/FSR, HDR output and scalable graphics options.

## Status

**At a glance (2026-12-17).** Working on Linux/RADV (the only tested platform): main menu, HUD, world load/save,
grids, characters, voxel planets with grass and trees, atmosphere/clouds/weather, all stock particle effects, decals,
glass/OIT, cascaded + spotlight + ray-traced shadows, TAA with temporal upscaling, HDR10 output, ray-traced
AO/reflections and volumetric lighting (ray tracing needs a GPU with Vulkan ray queries). The plugin builds and starts
against Space Engineers build **1.211.019** (2026-12-08 compatibility update). Not implemented: video playback
(main-menu background), non-ray-traced GI (screen-space/probe; ray-traced diffuse GI exists, off by default),
AMD FSR 4 on Linux (FSR 3.1 runs through the MIT FidelityFX provider) and frame generation. Untested: Windows. The live plan, open items and the
list of things to verify in game are in [Docs/Roadmap.md](Docs/Roadmap.md) (*Start here* and *User check list*). The
dated notes below are a changelog, newest first, and may describe options that were later renamed.

**2026-12-17 (FSR fixed, shadows, fireworks, thrusters):** AMD FSR's softness and shimmer were integration bugs, not
FSR: wrong surface-format numbers made FSR read our motion vectors, depth, exposure and reactive mask as garbage, its
textures sat in uncached GPU memory, and its Lanczos look-up table blurred the history every frame on Linux. Fixed
(validation-clean); FSR native now costs 1.4 ms at 4K (was 2.8), is sharper and 4x more stable than TAA at rest and on
par with TAA while the camera moves. Glass no longer resets FSR's history (transparency mask). Ray-traced shadow edges
no longer wobble (the shadow mask was point-sampled and looked up without the previous frame's jitter). Firework lights
no longer flood the reflection probe (which is every surface's ambient). New procedural thruster flames (tapering
volumetric jets with a hot core) replace the stretched sprites. Optimisation: a depth pre-pass for the opaque models
(shaded fragments 12.6M -> 2.1M), a tighter occlusion test (interior blocks behind hulls are culled: 17.7M -> 11.4M
triangles), checkerboard RT GI tracing, cheaper GI rays, cached spot-light shadow maps, per-light volumetric lamp
integration and a per-frame (not per-pixel) tonemap calibration: GPU frame 23.3 -> 17.0 ms in the heavy 4K ship view
at native resolution, 12.5 -> 10.4 ms with TAAU Quality. Details: [Docs/Roadmap.md](Docs/Roadmap.md).

**2026-12-12 (FSR grids):** AMD FSR now follows AMD's FSR 3.1 sample contract and no longer shimmers on grid block
seams: one context is reused across upscaling presets with dynamic render sizes, the motion buffer is the sample's
UV motion, and a 0.25 px motion deadzone removes sub-pixel reprojection noise. Static remote-camera grid
measurement: TAA 0.5/255, FSR native 3.7 before -> 0.8 after; FSR Quality 0.7. TAAU's history weighting is also
less history-bound at reduced ratios. Details and test hooks: [Docs/Roadmap.md](Docs/Roadmap.md).

**2026-12-08 (game update):** Space Engineers build **1.211.019** changed the `MyRenderDeviceSettings` constructor;
`VulkanRender.DefaultSettings` now uses the new parameter order (`settingsMandatory`, then `DRSSettingsPresets`;
`useStereoRendering` is no longer a constructor parameter). Linux/RADV start verified (device created, RT + HDR
active); no rendering behaviour changed. Details: [Docs/Roadmap.md](Docs/Roadmap.md).

**2026-11-04 (jagged edges):** the Medium ray-traced GI tier was traced at quarter resolution and showed 4 px stair-steps / dashed lines along bevels and grooves at 4K; Medium is now half resolution (re-measure the cost), the GI upsample is plane-aware and the ray-traced lamp-shadow bits are filtered.

**2026-11-04 (blocky curved blocks):** lamp lighting used the flat triangle normal for N.L (every triangle of the suit, tanks and rails got its own brightness); it now uses the smooth normal like stock. Automated test runs (`VULKAN_AUTOLOAD`) no longer save the world on exit (they had left the debug camera in the user's save).

**2026-11-04 (point-light shadows):** lamp shadows are ray-traced for every shadow-casting light (point and spot) per pixel through a per-light 64-bit mask, so they no longer flip with the camera-distance ranking (the drastic lighting jumps when moving a few tenths of a metre); a terminator bias keeps curved blocks (tanks, rails) smooth. `VULKAN_TEST_POSE_AWAY` places the debug camera at the character's eyes without the head mesh.

**2026-11-04 (lighting):** fixed a regression where block lamps were not uploaded (the light list was unsorted) and stopped the camera-centred scene probe from lighting rough surfaces (grey fill, red/blue floor washes, position-dependent changes); rough surfaces use the static environment like vanilla.

**2026-11-04:** ray-traced reflections of LCD / cockpit screens now show the screen content (per-actor texture swaps reach the ray-tracing hit shading); painted-armour speckle (per-texel gloss grain steering the probe reflection in the composite) is fixed: gloss is filtered on rough surfaces (a geometric-normal variant facetted curved blocks and was removed).

**2026-11-03 (later) - denoiser:** ray-traced GI and AO now use a variance-guided spatiotemporal denoiser (temporal accumulation with
history length and variance, firefly clamp, 4-5 a-trous iterations): grain matches the ray-tracing-off image in lit and dark areas, also
while turning. Also: TLAS range 250 m, probe faces skip tiny objects, persistent GPU actor array with delta uploads, occlusion-fed
update throttle for far moving actors (turrets), static shadow layers re-bake far less. Test hooks: `VULKAN_TEST_POSE` for identical
captures, `VULKAN_NO_GOVERNOR=1` to measure raw pass costs.

**2026-11-03 - ray-tracing performance and noise:** in a dense ship interior the ray-traced effects cost 100+ ms (7 fps) because ray cost
grows steeply with the number of block instances near the camera and reflections traced every semi-glossy pixel. Fixed: ray-traced
reflections only on near-mirror surfaces (dull panels no longer look like mirrors), a 1500 m TLAS instance range
(`VULKAN_RT_RANGE=<m>`, 0 = unlimited), GI and AO accumulated over frames (no more speckle), and an **Adaptive ray tracing** option
(default on) that lowers the costliest ray-traced/volumetric effect when the frame misses 60 fps and restores it later (every change is
logged and shown on the diagnostics overlay). The diagnostics counters now show the main pass only (probe face on its own row).
.NET Framework is no longer supported: the plugin is .NET 10 / C# 14 only. Details and the remaining optimisation list: `Docs/Roadmap.md`.

**2026-11-01 (unattended, long session) - fidelity fixes found by isolated stock comparisons** (identical camera in both
renderers, `VULKAN_TEST_POSE`): the **skybox orientation** was wrong (starfield/nebula pointed the wrong way; now matches stock
at correlation 0.996); **space/sky washout** (volumetric lighting scattered sun light through vacuum and double counted the
atmosphere on sky pixels; volumetric lighting is now opt-in and only acts on geometry); the **atmosphere** now uses stock's
density lookup table (no twilight glow at night), the sun glow is stock-sized (Mie phase clamp), planets are bent toward their
sphere with distance like stock (**spherize**, smooth limb from orbit); **ray-traced AO no longer blacks out mid-distance terrain**;
new beyond-stock **ray-traced global illumination** (Quality tab, off by default, emissive bounce) and **contact shadows**.
Also fixed: **tree canopies were see-through** (single-quad leaf cards were back-face culled; stock draws them two-sided). Open items
found: grass is ~2.8x too bright seen from above, shaded surfaces are 20-25 % brighter/bluer than stock, a stray blue body in some
orbit views (needs RT sun shadows or reflections), stock's sun lens streak is missing. Details: `Docs/Roadmap.md` (session log) and `Docs/Review-TODO.md`.

**2026-11-01 (unattended, second session):** new **Contact shadows** option (screen-space, all GPUs; darkens grass
blades and small detail the shadow maps lose; `VULKAN_CONTACT=<0..1>`, debug view 45) and the test hook
`VULKAN_TEST_POSE=log|x,y,z,tx,ty,tz,upx,upy,upz` that puts stock DX11 and Vulkan on an identical camera for
calibration captures (see the roadmap session log for the recipe and the first valid numbers).

**2026-10-31 session (unattended):** completeness against the stock renderer. Newly rendered: **all particle
effects** (welding/grinding sparks, explosions, smoke, dust, impact and damage effects - before, only weather was
drawn; finished effects are now also reported back to the game, which otherwise kept them alive) with particle
lights; **bullet holes and impact decals**; **ore/stone floating objects and voxel debris**; the **interaction
outline** (yellow/red contour on the block you aim at); **projector holograms** and the see-through build preview;
the build-mode **rotation-hint cube**; mod **triangle billboards**; **spotlight shadows** (nearest 4 shadow-casting
spotlights, new *Spotlight shadows* option). New options: **Upscaling** (temporal upscaling, Quality / Balanced /
Performance) and **Sharpening** (CAS). The game's **screenshots** (F4, world-save and blueprint thumbnails) work,
and a persistent **pipeline cache** speeds up later starts. Night scenes are no longer lit by a constant ambient
floor (ambient now follows the environment probe, and the planet blocks a set sun), matching stock much more
closely. Items for the user to check are in the roadmap's **User check list**.

**Weather particle orientation (2026-10-29):** the particle shaders were projected through the transposed
view-projection matrix, which warped particle positions and streak directions as the camera turned. This is fixed
and verified by the user. See the session handoff at the top of `Docs/Roadmap.md`.

**2026-10-30 session (unattended):** performance in a large-grid world went from 16 to ~48 fps (GPU 62 -> ~21 ms;
stock DX11 ~76 fps) through cascade-culled/interleaved shadows, indexed GPU-driven draws, per-draw light masks and
a rate-limited sky-occlusion map. Visual fixes against stock captures: normals were transformed with the inverse
grid rotation (wrong lighting on every non-axis-aligned grid), the atmosphere was ~17x too dim (missing planet
intensity multiplier), the reflection probe now contains the atmosphere, reflections use stock's roughness-to-mip
curve, sun specular uses stock's specular factor/colour, distant terrain gets aerial perspective, characters and
off-screen blocks cast shadows, rain wetness is in, and screen-space ambient occlusion (`VULKAN_NO_SSAO=1`
disables) is added. See the roadmap session log for measurements.

**2026-10-30 evening session:** matching vanilla (stock bloom bright pass and strength, stock sky haze, Exposure and
Bloom 1.0 = vanilla, soft spotlight cones from the stock reflector masks, a **Suit lamps** brightness slider, a **Light emitters** choice (vanilla light positions, or the lamp's own glowing part as a shaped emitter with soft ray-traced shadows), all
stock billboard blend types incl. build-mode hints, glass without screen-space artefacts), fewer pop-ins (skin and
environment textures preloaded), less work (per-tree occlusion, GPU-driven glass, stock LODs for the sky map, far
shadow cascades and the reflection probe: GPU 9.4 -> 8.4 ms and render-thread CPU 3.9 -> 2.5 ms at the test view),
and **moving grids no longer vibrate** (GPU records are relative to a double-precision render origin instead of
absolute floats). Open items for the user are in the roadmap's **User check list**.

Implemented and verified in game:

- Main menu, HUD, text, Vulkan settings dialog, world load/save/reload.
- Camera, environment, MWM models, cube-grid instancing, static groups and generic instance buffers
  (environment/tree sectors; per-instance matrices are decoded in the model and shadow shaders).
- Pure alpha-masked and transparent materials, weighted OIT, GPU skinning.
- Stock material/color pipeline with colorization: block paints and skins work (`ColorMaskHSV` is a
  paint delta plus the stock `ColorizeHSV` conversion, using the shipped sRGB/HSV `ColorizeGray` path);
  per-vertex tangent normal mapping (derivative fallback), face-normal lighting on beveled panels (the
  normal map supplies gloss only, and shadow offset/bias use the face normal), a dynamic reflection probe, an
  ambient floor, and Toksvig gloss are in place.
- **Voxel/planet rendering is always enabled**: the game clipmap supplies cells, meshes upload to device-local
  buffers, and the stock triplanar material path is ported (multi-material blending across biome edges,
  distance-tiered tiling with far texture sets, anti-tiling, triplanar normal maps, per-vertex colour shift).
  Terrain is lit like models (shadows, specular, point lights), casts sun shadows, and a long-range terrain shadow map
  lets mountains shadow valleys at low sun. GPU-generated grass (stock density/placement/wind) grows on grass materials;
  each cell stores only the blades that survive the stock distance thinning at its nearest point (regenerated
  as the camera comes closer), quantized to 12 bytes per blade: a 5 km grass distance at high density uses ~160 MB
  instead of more than 1 GB. Cells are generated nearest first within a VRAM-scaled budget (VRAM/16, 128 MB-1 GB;
  a nearer cell evicts the farthest; the log says how far grass reaches if the budget is hit) and cross-fade per
  blade when terrain cells switch LOD. Voxel safety limits: 65,536 draw cap (the old 8,192 cap truncated
  distant cells and made terrain disappear while moving), distance culling, `VULKAN_NO_VOXEL`
  diagnostic mode, device-fault logging and a crash-loop marker. The former tree-camera GPUVM page fault at address 0
  is fixed: the skinned-actor visibility refresh could re-enable actors whose instance buffer was missing, so an
  instanced material draw fetched the instance buffer at null. The GPU culling now validates draw pointers and
  material slots and skips invalid parts, and the model vertex/shadow/fragment shaders reject null draw data. A
  shadow-fragment guard must not read frame constants (the shadow pass does not supply them); alphamask slots are
  validated in culling instead. Rock/pebble foliage is not implemented yet; atmosphere and clouds are implemented.
- Cube and generic instance buffers (grids and environment/tree sectors), per-actor LOD selection,
  frustum/view-distance culling with instance-derived bounds for tree sectors, and per-instance
  generic-instance culling that compacts visible trees/bushes into a transient buffer each frame
  (model-bounds-centered spheres; instance rows are the stock matrix columns).
- GPU-driven opaque rendering: persistent part/material/LOD ranges, GPU LOD selection with stock
  hysteresis, indirect cull/no-cull buckets, including instanced cubes and static groups.
- Static skybox IBL, dynamic point/spot lights, offscreen LCD/cockpit screens. Lights honor per-light
  color/intensity, range, falloff, gloss/diffuse factors and spot aperture; block-local light transforms are
  applied through their parent cull object and the nearest 64 are uploaded each frame.
- Stock eye adaptation, white point, grading and bloom (bright pass, BloomMult) from the world's postprocess
  settings, Hable tonemapping, and live lighting/exposure/bloom sliders (including **Emissive strength**) that are
  multipliers on the vanilla look: Exposure 1.0 and Bloom 1.0 match the vanilla game. **Suit lamps** sets the
  brightness of character helmet lamps separately (0 turns them off). Spotlights use the stock reflector masks. Weather sky haze follows
  stock (fog on the skybox, atmosphere attenuated on top). Slider values are GPU-resident and updated only when
  changed. LOD selection does not follow the vanilla video settings.
- Deferred G-buffer reflections: skybox IBL, a camera-centred dynamic scene probe at configurable
  128²/256²/512² (**Reflection probe**), including skinned characters and thruster/glow billboards. The probe
  captures **one face per frame** into a target cube and blends current/target over a live 0.05–1 s window; a
  completed cube is used directly between cycles. Live **Reflection close/far distance**, **far blur** and
  **minimum blur** sliders select a smooth receiver-distance mip tier, so near surfaces keep detail while distant
  ships/planets contribute colour and broad shapes from the same live scene cube. Probe captures are single-sample
  and skip shadow sampling. Opaque IBL now applies to all opaque materials (stock AmbientSpecular), so grounded
  ships pick up green/white ground colour; screen-space reflections are **off by default** and remain an optional
  metal/high-gloss sharpening pass (Low/Medium/High).
- **TAA** (temporal anti-aliasing, default on, restart required) accumulates sub-pixel-jittered frames: smooth
  geometry edges, thin lines, alpha-tested foliage and less specular shimmer at about 0.5 ms (4K). The scene
  resolves into **linear HDR** first (IBL/SSR, SSAO, contact shadows, fog, volumetric, OIT); TAA runs there before
  bloom/exposure/tonemapping, with HDR luminance weighting and an OIT reactive mask so bright highlights and
  glass/particles do not smear. Models write
  per-object motion vectors (moving ships and rotors), everything else is reprojected from depth. While TAA is on
  MSAA is ignored. **FXAA** still runs after it (optional) with a **Low / Medium / High / Very high** quality slider
  (Medium matches stock). With TAA off, optional **MSAA** 2x/4x/8x smooths block silhouettes (restart required);
  **Supersampling** (1.0-2.0) remains available for stronger GPUs.
- Advanced **Light distance** (150-1000 m), **Shadow distance** (50-1000 m, default 250 m), **Model detail**, MSAA and Supersampling quality controls.
- Thruster/particle billboards: the stock thruster flame animator is reproduced from the game's render-component
  messages, and standard particle billboards are drawn through OIT. Idle thrusters keep their point glow; firing
  adds the line plume (hydrogen and ion).
- **Planet atmosphere and cloud layers**: stock scattering/cloud shaders, configured from the game's atmosphere
  and cloud messages; verified by capture.
- **GPU weather particles**: `WM_*` effects (rain, snow, hailstorm) are driven by the game's own particle
  definitions (`FillDataComplete`/`FillData`), a stock-style GPU dead list/alive-list pool, stock
  gravity/acceleration and the stock particle atlas, with billboard/streak rendering and depth-tested soft particles.
  Orientation is fixed (above); a sky-occlusion map (voxels + grids) keeps weather out of caves and from under roofs.
  OIT compositing, particle lights and lightning verification remain; stock rain is sparse near the camera (30
  emitters within 500 m), which the planned procedural shader weather addresses. Test hooks:
  `VULKAN_TEST_WEATHER=RainLight|SnowLight|ThunderstormHeavy`, `VULKAN_NO_PARTICLES=1`,
  `VULKAN_DEBUG_WEATHER=1`; particles are depth-tested soft particles (`VULKAN_SOFT_PARTICLES=0` disables).
- Opt-in cascaded sun shadows: four 4096² reverse-Z maps fitted to the view frustum every frame, with a
  **Shadow distance** slider (50-1000 m, default 250 m), 16-tap Poisson PCF with bilinear depth, face-normal
  offset/bias, alpha-tested casters and back-face culling. Shadow casters
  come from a separate **LOD0 bucket**, so a ship switching to LOD1+ does not lose its shadows. Two-sided
  lighting flips the camera-oriented face normal; the normal map supplies gloss only, so normal-map detail cannot
  flicker the front/back boundary at grazing angles. Enable with **Graphics > Vulkan Renderer > Shadows** (restart required) or
  `VULKAN_SHADOWS=1` (`VULKAN_SHADOWS=0` forces it off for tests). Validated on a test platform and the user's
  close-up view; contact shadows/SSAO, LOD1+ visual verification and RT shadows
  remain.
- GPU text layout for HUD, chat, notifications and diagnostics; a 60 s diagnostics overlay with
  frame-generation time, GPU counts, GPU memory and a rolling graph, including fixed-column tree,
  grass-draw-distance and voxel counters; frame limits (30/60/120/240/unlimited).
- Asynchronous asset uploads on a dedicated transfer queue (timeline semaphore), worker-side model GPU
  building/staging, budgeted texture uploads and coalesced instance-buffer updates, so large grids load
  without stalling the render thread.

- **Particle effects** (all stock effects, GPU simulated from the game's own effect data) with particle lights;
  **screen-space decals** (bullet holes, impact marks, tracks); **voxel debris / ore floating objects** (voxel
  material, triplanar); **object highlights** (interaction outline); **dithering and holograms** (projections,
  build preview); triangle and custom-projection billboards (rotation hints).
- **Spotlight shadows** for the nearest shadow-casting spot lights (**Spotlight shadows** 0-8, default 4 = vanilla
  High).
- **Upscaling** (Quality 67 % / Balanced 59 % / Performance 50 % per axis) with an **Upscaler** choice:
  built-in TAAU or **AMD FSR**, plus **Sharpening** (AMD CAS) in the Quality tab. On Linux AMD FSR uses the MIT
  FidelityFX SDK 3.1.6 Vulkan provider (native AA, Quality, Balanced, Performance); on Windows the same bridge can
  load AMD's unified FSR 2.4 loader, which selects FSR 4.1 on supported GPUs or falls back to FSR 3.1.6. The native
  library ships in `ClientPlugin/Native/linux-x64` (build: `Tools/Fsr3Vk/build.sh`). The built-in TAAU reconstructs
  with a 4×4 Catmull-Rom filter and snaps sub-pixel motion to zero; FSR follows AMD's sample contract (UV motion at
  render resolution, reverse-Z infinite depth, one context reused across upscaling presets with dynamic render
  sizes). A 0.25 px motion deadzone keeps block seams from shimmering. FSR's own AA/RCAS replaces FXAA on its
  output; **Sharpening** (AMD CAS) still applies to TAA/TAAU.
- Game screenshots (F4, world-save and blueprint thumbnails) and a persistent Vulkan pipeline cache.

Known rendering gaps (see the roadmap): sunlit grass ~15-20 % brighter than stock, night ambient/probe reflection a
little brighter than stock, reflection calibration on large close surfaces. Still open: rock/pebble foliage, LOD1+
shadow verification, skinned/transparent shadow casters, GTAO, non-ray-traced GI (SSGI/probe grid) and GI on
grass/decals, frame generation (AMD FSR upscaling now runs on Linux; FSR 4 waits for an AMD Linux loader),
video playback (needs a decoder decision), Windows test pass.

**Fireworks (2026-10-31 evening):** particle effects no longer drop their first frame (emitter slot fix, a likely
cause of the reported fireworks crash), rainbow fireworks show stock per-particle hue variation, and a particle-pass
synchronization hazard is fixed. Firework bursts (all explosions) need the world to allow Damage, as in vanilla. Particles now composite with glass in the OIT targets like stock, missile/firework trails are continuous
(better than vanilla's dotted trails; `VULKAN_STOCK_TRAILS=1` for the stock rate, `VULKAN_PARTICLE_BLEND=1` for the
old blend), and a new **Environment** settings tab holds the weather options, including **Particle weather density**
and **Particle weather range** for a heavier stock-particle storm. Particles with stock collision (shell casings, debris, sparks, drill dust) now bounce off hulls and terrain
(`VULKAN_NO_PARTICLE_COLLISION=1` disables). Bullet holes on glass (cracks) are drawn on the glass surface, and all transparent effects (glass,
billboards, particles, glass decals) now share the stock OIT weighting, so effects behind or in front of glass are
no longer hidden by it. Test hooks: `VULKAN_TEST_GLASS_DECALS=1`, `VULKAN_TEST_PARTICLE=<effect>,<period>,<metres>`,
`VULKAN_DEBUG_PITCH=<deg>`. **Ray tracing (Phase 6 started):** on GPUs with Vulkan ray tracing, **Ray-traced shadows** (Off / Low / Medium
/ High, Quality tab) add hardware ray-traced sun shadows for grids, blocks and models - also beyond the shadow
distance - using per-model acceleration structures (compacted) and a per-frame scene structure built on the GPU;
Ray-traced shadows also cover the four nearest shadow-casting lamps and alpha-tested parts (leaves, grates), and
**HDR output** (HDR10, restart; paper white and peak brightness sliders) when the display/compositor offers it.
**Tonemapper** (Stock / ACES / AgX; the alternatives keep stock mid-grey so only contrast and highlight roll-off change).
**Chromatic aberration** (stock lens fringing, on like vanilla; untick for a clean image).
**Volumetric lighting** (Off / Low / Medium / High, plus a strength slider) scatters sun light in the air with
shadows (light shafts; debug view 44). **Ray-traced ambient occlusion** (Off / Low / Medium / High) adds contact occlusion from real geometry (debug view
43 shows the AO), and **Ray-traced reflections** (Off / Low / Medium / High) replace the environment probe on glossy
surfaces and glass
(terrain, grids and trees reflect, also off screen).
`VULKAN_RT=0/1`, `VULKAN_RT_SHADOWS=<0..3>`, `VULKAN_RT_REFLECTIONS=<0..3>`, `VULKAN_RTAO=<0..3>`, `VULKAN_DEBUG_RT=1`, debug views 30-36
(34/35 glass reflection weight/raw, 36 primary rays through the reflection hit shading, 41 the same as a split
screen against the normal image).
Experimental A2/TLAS tests (default off): `VULKAN_RT_MERGED=1` merges each block actor into one BLAS (measured
slower, 15.0 vs 12.0 ms in the cruiser view; `VULKAN_RT_MERGED_MAX` / `VULKAN_RT_MERGED_STABLE` tune it), and
`VULKAN_RT_CULL=1` culls TLAS instances after a block has been hidden for `VULKAN_RT_CULL_AGE` frames (default 30;
visibility-age hysteresis; 80.6k -> 45.7k blocks, ~0.2 ms, stable in an 8-frame RT series). Both are awaiting the
user's in-game check; merged is slower. On-demand BLAS streaming is on by default: `VULKAN_RT_BLAS_AGE=<frames>`
(default 240) and `VULKAN_RT_BLAS_PREFETCH=<x>` (default 1.5) bound model BLAS VRAM to the RT neighbourhood
(cruiser view: 918 -> 385 BLAS, 648 -> 331 MB; teleport test: 5 model BLAS / 76 MB). See `Docs/Roadmap.md`.
More test switches (2026-10-31): `VULKAN_HDR=0/1`, `VULKAN_TONEMAPPER=0/1/2`, `VULKAN_VOLUMETRIC=<0..3>`,
`VULKAN_VOLUMETRIC_STRENGTH=<x>`, `VULKAN_AO_POWER=<x>`, `VULKAN_AO_SUNLIT=<x>`, `VULKAN_NO_PROBE_PREFILTER=1`,
`VULKAN_AMBIENT_FORWARD=1`, `VULKAN_PROBE_NO_SUN=1`, `VULKAN_PROBE_NO_AMBIENT=1`, `VULKAN_DEBUG_MODEL=<name part>`
(logs a model's parts), debug views 43 (AO) and 44 (volumetric in-scattering).
`VULKAN_DEBUG_LIGHT_MARKERS=1` marks where the nearest lights really shine from (a light block's "Offset" moves its
light out of the lamp; green = ray-traced shadow channel).

## Requirements

- Space Engineers 1 (Steam) and [Pulsar](https://github.com/SpaceGT/Pulsar) 2.4.3 or newer.
- .NET 10 SDK to build the plugin.
- A Vulkan 1.3-capable GPU and driver. The renderer's API target is 1.3; the Vortice.Vulkan 3.3.0 binding is
  generated from Vulkan 1.4.363 headers, but no 1.4-only feature is required. Software rasterizers are rejected.
- On Linux, Pulsar's LinuxCompat plugin supplies the SDL3 window.

## Build

```bash
dotnet build Vulkan.sln -c Debug
```

Compile Slang shaders after editing `Shaders/` and commit the generated bytecode:

```bash
dotnet run --project Tools/ShaderCompiler
# verify generated shader code is current:
dotnet run --project Tools/ShaderCompiler -- --check
```

## Run

Start Pulsar in development mode with the repository loaded as a source folder:

```bash
cd ~/.local/share/PulsarRelease
./Interim.bin -sources
```

The plugin configuration is in `~/.config/SpaceEngineers/Storage/Vulkan.cfg` (renderer choice,
validation, frame limit, VSync, diagnostics overlay, sun shadows and shadow distance, MSAA, reflection quality,
reflection probe resolution and live reflection blend/distance, SSR, supersampling, model detail and
lighting/exposure/bloom tuning). The in-game **Graphics > Vulkan Renderer** screen edits the
same settings; VSync/MSAA need a restart. The screen has General / Quality / Lighting / Environment / Testing / Info tabs, a
details panel that explains the option under the mouse, **Auto configure** (quality preset from the detected GPU
type and VRAM), and **Save** / **Cancel** (changes preview live; Cancel, Escape or closing restores them). Only monitor/output and resolution are shared with the vanilla renderer.

Performance: `VULKAN_GPU_PROFILE=1` logs per-pass GPU milliseconds every 5 s, `VULKAN_CPU_PROFILE=1` the render-thread CPU milliseconds per section; shadow caching (`VULKAN_SHADOW_CACHE=0` disables, `VULKAN_SHADOW_STATS=1` logs re-renders) and two-phase occlusion culling (`VULKAN_NO_OCCLUSION=1` disables) are on by default. TAA: `VULKAN_NO_TAA=1` disables it for a run, `VULKAN_TAA_DEBUG=1` shows motion vectors (red: model motion, green: depth reprojection, full brightness = 64 px/frame), `VULKAN_TAA_WEIGHT=<0.01..0.5>` overrides the 0.1 history blend, `VULKAN_UPSCALER=taau|fsr` selects the upscaler, and `VULKAN_TEST_PAN=<deg/s>[,<seconds>[,<sway degrees>]]` pans or sways a fixed test camera (lifted 1 m, local character moved 2 km away) for motion/upscaler captures. `VULKAN_TEST_UPSCALERS=1 VULKAN_TEST_STEP=<seconds>` cycles TAA native, TAAU Quality/Balanced/Performance and AMD FSR Native/Quality/Balanced/Performance with an on-screen banner showing measured fps/frame/GPU ms (the diagnostic panel is hidden while the test runs). `VULKAN_FSR_DEBUG=1` shows FSR's internal motion/disocclusion/reactive debug view, `VULKAN_FSR_DEBUG_CHECK=1` enables the SDK's dispatch-contract checks, and `VULKAN_FSR_MOTION_DEADZONE=<px>` tunes the 0.25 px sub-pixel motion deadzone (0 = off). Terrain is drawn GPU-driven (shared geometry arena, compute culling, one indirect draw per block); `VULKAN_VOXEL_CPU_DRAW=1` uses the old per-cell CPU draws. `VULKAN_TEST_THIRD_PERSON=1` switches the loaded character to third person (visibility checks). `VULKAN_TEST_SETTINGS=<tab>` opens the settings screen on a tab after loading. Exposure follows the world's postprocess settings with stock histogram eye adaptation; `VULKAN_DEBUG_EXPOSURE=1` logs it, `VULKAN_NO_BLOOM=1` / `VULKAN_NO_FOG=1` remove bloom / fog for comparisons. `VULKAN_DEBUG_CLOUDS=1` logs cloud layers (`=2` draws them solid red). Grid blocks hidden behind other geometry are culled per block on the GPU (`VULKAN_NO_CUBE_CULL=1` disables). Trees and bushes hidden behind geometry are culled per tree (`VULKAN_NO_TREE_OCCLUSION=1` disables). `VULKAN_DEBUG_TEXTURE_LOADS=1` logs every first texture request with its time (finds late loads / pop-in). Transparent model parts (glass) are culled and drawn on the GPU like the opaque ones (`VULKAN_CPU_TRANSPARENT=1` uses the old CPU path). GPU-driven records are relative to a render origin near the camera (re-centred every 8 km; `VULKAN_ABSOLUTE_RECORDS=1` uses absolute positions for comparison). `VULKAN_NO_SHADOW_LOD_SHIFT=1` / `VULKAN_PROBE_FULL_LOD=1` disable the stock per-pass LODs of the far shadow cascades / reflection probe; `VULKAN_GPU_PROFILE=1` also lists periodic spikes. `VULKAN_DEBUG_BILLBOARDS=1` logs billboard counts per stock blend bucket; `VULKAN_TEST_LIGHT=1` switches the helmet lamp on. Dynamic lights are clustered (screen tiles x depth slices; `VULKAN_NO_LIGHT_CLUSTERS=1` disables). Pulsar's `DebugBuild` profile option compiles the plugin without JIT optimisation (CPU ~1.5x slower); use it only for debugging; `VULKAN_LOG_FPS=1` logs the game's
own FPS counter (works with the stock renderer too, for comparisons); `VULKAN_DEBUG_VIEW=20/21/22` render flat
fragments / skip dynamic lights / skip shadow sampling to measure their cost.

For GPU debugging, the plugin supports `VULKAN_VALIDATION=1` and
`VULKAN_VALIDATION_GPU=1` (GPU-assisted validation). If the Khronos layer is not installed system-wide,
download the `vulkan-validationlayers` package, extract it, and point
`VK_LAYER_PATH`/`LD_LIBRARY_PATH` at its `explicit_layer.d`/library directories. RADV fault reports can be
combined with `AMD_DEBUG=hang` and `RADV_DEBUG=hang,zerovram` (the hang dump names the faulting pipeline).
The GPU culling also validates draw pointers and bindless material slots every frame and skips invalid parts;
it logs a rate-limited `GPU draw validation: ...` warning and dumps its host-visible draw buckets on a device
loss. `VULKAN_NO_PROBE=1` disables the reflection probe pass for isolation.

For automated visual checks, the renderer supports `VULKAN_AUTOLOAD=<seconds>`,
`VULKAN_SCREENSHOT=/path.png`, `VULKAN_SCREENSHOT_DELAY=<seconds>` (plus `VULKAN_SCREENSHOT_COUNT=<n>` /
`VULKAN_SCREENSHOT_INTERVAL=<seconds>` for a series named `<name>_N.png`), and a long-duration test
notification via `VULKAN_NOTIFICATION=<text>` with optional `VULKAN_NOTIFICATION_MS` (default 60000).
Weather checks: `VULKAN_TEST_WEATHER=RainLight|SnowLight|ThunderstormHeavy`, `VULKAN_DEBUG_WEATHER=1`
(emitter orientation/gravity log and per-capture camera orientation), `VULKAN_DEBUG_TURN=<yaw deg/s>,<pitch
amplitude deg>[,<eye height m>]` (renderer camera turns around planet up), `VULKAN_NO_PARTICLES=1` (disable the pass) and
`VULKAN_SOFT_PARTICLES=0` (disables the default depth-tested soft particles). Rain wets exposed blocks and terrain (darker, glossier; sheltered surfaces stay dry; `VULKAN_DEBUG_WETNESS=<0..1>`
forces the amount). Unmodified stock rain/snow/hail is drawn by the plugin's shader weather (**Weather rendering**: Shader / Stock
particles; **Weather density** slider; `VULKAN_NO_SHADER_WEATHER=1` disables it); modded weather keeps its particles.
`VULKAN_NO_SKY_OCCLUSION=1` disables the weather sky-occlusion
map (no rain/snow under overhangs, in caves or under grid roofs) and `VULKAN_DEBUG_SKY_OCCLUSION=<png>` saves one map. `VULKAN_TEST_TELEPORT=<grid display name>` moves the character on top of
a named grid before `VULKAN_TEST_WEATHER` starts (e.g. "Cave Test Battery", "GridRoof Battery"). Occlusion tests need
dense rain near the camera: `VULKAN_DEBUG_WEATHER_RADIUS=<m>` shrinks the stock 500 m emitter scatter and
`VULKAN_DEBUG_WEATHER_DENSITY=<x>` multiplies emission; `VULKAN_DEBUG_TURN` takes an optional 4th value (eye offset
in metres along the local east tangent). The **Weather fog** slider (default
0 = off) scales the game's weather fog.
Shadows: `VULKAN_SHADOWS=1` (`0` forces off for tests); debug views: `VULKAN_DEBUG_VIEW=6` (shadow factor), `7` (dynamic-light contribution), `8` (light count), `9` (raw cascade 0), `12` (raw probe cube as background), `13` (probe with the old z correction), `14` (2x2 probe orientation comparison) or `24` (instancing mode: red generic, green cube, blue none); `VULKAN_DEBUG_TREE_MARKERS=1` rings environment instance origins;
camera: `VULKAN_DEBUG_LOOKAT=<model|*>`, `VULKAN_DEBUG_VOXEL=1`, `VULKAN_DEBUG_DARK=1`, `VULKAN_DEBUG_TOP=1`,
`VULKAN_DEBUG_DISTANCE=<m>`; voxels are always on; diagnostics: `VULKAN_NO_VOXEL=1` safe mode,
`VULKAN_VOXEL_NO_DRAW=1` uploads without drawing, `VULKAN_VOXEL_PROBE=1` includes voxels in the probe; stock reference
capture: `VULKAN_STOCK_SCREENSHOT=/path.png`. GPU validation: `VULKAN_VALIDATION=1` and `VULKAN_VALIDATION_GPU=1`
(with `VK_LAYER_PATH`/`LD_LIBRARY_PATH` pointing at a locally extracted validation-layer package).
2026-10-31 test hooks and switches: `VULKAN_STOCK_SCREENSHOT_THUMB=1` (thumbnail variant of the screenshot hook),
`VULKAN_TEST_TRIANGLE=1` (triangle billboards), `VULKAN_TEST_BUILD=1` (block builder + rotation hints),
`VULKAN_TEST_HIGHLIGHT=1` / `VULKAN_TEST_HOLOGRAM=<value>` (outline / hologram on the terminal block in view),
`VULKAN_TEST_DECALS=<n>` + `VULKAN_TEST_DECALS_PITCH=<deg>` + `VULKAN_DEBUG_DECAL_CAMERA=<m>` (rifle hits and a camera
on the newest decal), `VULKAN_DEBUG_DECALS=1/2/3`, `VULKAN_NO_DECALS=1`, `VULKAN_TEST_PARTICLE=<effect>[,<s>]`
(spawn a stock effect ahead; logs the game-side effect count), `VULKAN_TEST_ORE=1` (drop ore),
`VULKAN_TEST_DAYTIME=<fraction>` (shift the session clock for day/night comparisons, restored after ~40 s),
`VULKAN_UPSCALING=<0..3>`, `VULKAN_SHARPENING=<0..1>`, `VULKAN_SPOT_SHADOWS=<n>`, `VULKAN_DEBUG_SPOT_MAP=1`,
`VULKAN_DEBUG_SPOT_CAMERA=<m>`, `VULKAN_TEST_FIREWORKS=<period s>[,<distance m>]` (launch stock firework missiles
ahead of the camera; test explosions are made harmless), `VULKAN_DEBUG_EXPLOSIONS=1` (log the game's explosion chain),
`VULKAN_NO_PIPELINE_CACHE=1`, `VULKAN_DEBUG_DITHERING=1`, `VULKAN_FLAT_AMBIENT=1`
(old constant ambient floor), `VULKAN_NO_AERIAL=1`, `VULKAN_NO_ATMOSPHERE=1`, `VULKAN_SKYBOX_SCALE=<x>`.
See the roadmap.

## Documentation

- [Docs/Roadmap.md](Docs/Roadmap.md) — current state, decisions, architecture, GPU layouts, build/test
  instructions and the session log. **Read this before changing renderer behavior.**
- The renderer consumes the stable render-message boundary; the decompiled game source and shipped
  shaders are reference material only and are not redistributed.

## License

See [LICENSE](LICENSE).
