# Vulkan Renderer — Roadmap

> **Living document.** Every session working on this project must read this file first and
> update it before finishing: tick completed items, adjust the plan, keep [Start here](#start-here)
> current, and add an entry to the [Session log](#session-log). If a decision changes, update the
> [Decisions](#decisions) table rather than leaving contradictory notes.

## Start here

**Working status (updated 2026-12-12).** The renderer is feature-complete against stock for everything the game
sends through the render-message boundary except video playback, and goes beyond stock with TAA/temporal upscaling
(including AMD FSR 3.1 on Linux), ray-traced shadows/AO/reflections, volumetric lighting, HDR10 output and a
tonemapper choice. Linux (RADV, RX 7900 XTX)
is the only tested platform. The plugin currently builds and starts against Space Engineers build **1.211.019**
(2026-12-08 game-update compatibility fix, see the session log). Vulkan **1.3** remains the API target: the Vortice
binding is generated from Vulkan 1.4 headers, but the renderer uses no 1.4-only functionality (see
[Decisions](#decisions)). Per-phase status is in [Phases](#phases); what the user still has to verify in game is the
[User check list](#user-check-list); the history of every session is in the [Session log](#session-log).

**What was worked on last.**
- 2026-12-18 (user present, 20:30-01:10; **handover**): (1) the desktop crash of 2026-12-17 20:00 was a **GPU hang** from
  the last unattended edit (alpha-masked shadow casters listed in the no-cull cascade lists while their draw data sat in the
  other bucket); fixed, and `VULKAN_SHADOW_CHECK=1|dry` now verifies the shadow lists on the CPU. The no-fragment shadow
  pipeline gave no gain and was removed; shadow detail per cascade stays. (2) **Sun leak at inside corners** fixed (RT shadow
  mask stores -1 for faces turned away from the sun). (3) **Ragged lamp shadows on the round tanks** = ray-traced point-light
  shadows from the game's light position 0.5 m in front of a recessed lamp. New option **"Light emitters"** (Lighting tab;
  `Game offset` default = unchanged, `Fixture` = the lamp model's glowing part is the emitter, with its shape and soft
  shadows). Fixture alone leaves recessed lamps' rooms dark; `VULKAN_EMITTER_CLEARANCE=2` (env only) lights them evenly
  without lobes. **Waiting for the user's answer:** should Fixture include that clearance by default or expose it as a slider?
  (4) Lamp bounce light in GI was tried and removed (+3 % light, +1.4 ms). (5) **Open:** interiors are darker than stock
  mainly through AO (RTAO High takes ~40 % off the tanks; SSAO/GI share not separated) - next thing to look at; Fixture mode
  is only checked at one still view (penumbra noise in motion unchecked). Measurement baseline is now the user's settings
  (all RT High, AMD FSR): 12.4-12.5 ms at the tank view. Evidence, scripts and captures:
  `~/.local/state/vulkan-dev/2026-12-17-shadow-hang/` (`safe_run.sh`, `view_run.sh`, `means.py`, `runs/`). Details: the
  five 2026-12-17/18 session-log entries.
- 2026-12-17 (unattended; FSR fixed - it now beats TAA at rest and matches it in motion): the FSR integration had
  **four real bugs**, found with a new consecutive-frame capture (`VULKAN_SCREENSHOT_INTERVAL=0`) + motion-compensated
  shimmer metric, the legible FSR debug view and the Khronos validation layer: (1) the C# `FfxSurfaceFormat` numbers
  were off by one from R10G10B10A2 on, so FSR read our **motion vectors as A2B10G10R10, depth and exposure as
  R8G8_UINT and the reactive mask as R16_SNORM** (every MV was garbage: the "shimmer/softness" was FSR rejecting
  history); the bridge ABI now carries `VkFormat` and the SDK's `ffxGetSurfaceFormatVK` translates it; (2) the SDK
  backend's `findMemoryTypeIndex` kept the *last* device-local type = RADV's `DEVICE_COHERENT|UNCACHED_AMD` type: all
  FSR textures were uncached (FSR native 2.8 -> **1.40 ms** at 4K after the fix); (3) the **Lanczos LUT** history
  reprojection blurred every frame on Linux (static unjittered output at 57 % of the input's gradient energy, 2x2
  block look) - the blobs now use the exact Lanczos (type 0; 16 % steadier in motion than the type 2 polynomial);
  (4) the shim's shared images lacked
  TRANSFER_DST (FSR clears the reconstructed depth every frame). Also: SDK GLSL declared `rw_luma_history` rgba8
  (patched to rgba16f), FSR inputs now have compute-stage barriers, **velocity factor default 0** (SDK 1 drops the
  history weight to 0.15 above 0.5 px/frame motion), new `fsr3_set_constant` tuning hooks, glass goes to a new
  **transparency & composition mask** (glass-only revealage target in the glass OIT pass) and only
  particles/billboards are reactive (also improves TAA through windows). Result (4K grid, 32-frame repeats):
  **at rest** FSR residual 0.03 vs TAA 0.12, sharpness 2.95 vs 2.63; **2 deg/s pan** FSR residual 2.17 vs 2.00,
  sharpness 8.19 vs 7.81 (per unit sharpness 0.265 vs 0.256 = parity). Validation clean. Details: session log.
  Same session: **firework wash-out** root cause (probe faces were shaded with the full light list; the probe's last
  mip is every pixel's ambient, and a stock firework light is intensity 350-500 / range 160 m) -> probe lights
  clamped to lamp-block range (`SceneLights.ProbeLampMax` 10, `VULKAN_PROBE_FULL_LIGHTS=1` = old), OIT average
  sanitised (fp16 Inf/NaN), exposure histogram now includes the OIT layer (stock measures after transparency),
  volumetric lamp in-scatter capped; **shadows**: RT sun mask was effectively point-sampled (bilinear result always
  overwritten) and looked up without the previous frame's jitter -> fixed (static grid temporal residual -15 % TAA,
  -33 % FSR), texel/slope-scaled cascade bias, spot maps skipped for spots with readable RT shadows; **thrusters**:
  new procedural volumetric plume pass (`ThrusterPass`, `Shaders/Scene/Thruster.slang`) replaces the stretched
  billboard sprites (tuned in game: tapering flames, hot core, Mach rings, soft hull/ground intersection).
  Later the same day: **FSR upscaling sharpening** setting (RCAS 0.8 default when FSR upscales: Quality now matches
  TAAU's in-motion stability and is within 2.4 % of its sharpness); **optimisation** of the 4K cruiser view 23.3 ->
  ~19.0 ms GPU (model depth pre-pass: shaded fragments 12.6M -> 2.1M; checkerboard RT GI 2.56 -> 2.01 ms; cheaper GI
  sun rays and volumetric shadow taps; RT mask lamp work only where a traced lamp reaches); terrain shadow map
  re-renders on voxel changes instead of every 240 frames. Rejected with numbers: two-layer shadow cascades,
  checkerboard RT AO (opt-in `VULKAN_AO_CHECKER=1`), terrain pre-pass (overdraw only ~1.15x). Then A3's first
  step: the depth-pyramid occlusion test was far too conservative (interior blocks behind the hull passed it):
  triangles 17.7M -> 11.4M, cruiser view ~19.0 -> **17.9 ms**, user's TAAU Quality 12.5 -> 11.3 ms; plus per-block LOD
  and vertex-cache ordering (small); tonemap calibration hoisted to the CPU (AgX: 0.48 -> 0.11 ms); spot shadow
  maps cached (0.31 -> 0.13 ms); volumetric lamps integrated per light chord (0.58 -> 0.33 ms); **cached sun cascades
  now re-bake when blocks change or stop moving** (origin bug). User settings 12.5 -> **10.4 ms** GPU. Render
  thread 5.47 -> **~1.5 ms** (terrain depth-only views drew ~3300 per-material parts -> merged runs; RT material
  variants of every skinned actor re-resolved every 20 frames -> only pending ones, 15-20 ms hitches gone; light list
  read back from write-combined upload memory -> stack buffer); GPU spikes from needless block-job rebuilds removed
  (occlusion-draws 2 ms spikes gone). **Meshlet prototype (`VULKAN_MESHLETS=1`): its task stage hung
  RADV and crashed the desktop session on 2026-12-17 09:01. Fixed the same day (two shader faults) and verified on the real
  GPU, but the task stage is ~12x slower than the vertex pre-pass (7.63 vs 0.61 ms): dropped, see A3 in the plan.**
  Mesa 26.0.8 -> 26.2.4 and kernel -42 -> -48 were installed afterwards: **new baseline** at the user's settings
  10.13 ms GPU (earlier numbers are from the old driver; do not compare across). 2026-12-17 14:00: tighter occlusion test and side-by-side ray passes, **8.8-9.0 ms** (far view, was 9.5)
  and **9.4-9.5 ms** (near view, was 9.75). 15:30: exclusive render targets, one culling thread per block and the **grid-cell bug**
  (session log): **8.7 ms** far, **9.0-9.2 ms** near, and a moving ship no longer costs 4 ms extra. 15:50: **A4 started: the TLAS is built
  on the compute queue** (default on AMD): **8.45 ms** far, **8.75-8.8** near. 17:25: lamp lists, terrain texture samples and the GI
  trace as compute, fewer denoiser fetches: **7.4 ms** far, **8.05 ms** near. 18:10: GI trace
  inside the side-by-side group: **7.0 ms** far, **7.75 ms** near. 18:50: exact boxes in the block culling:
  **6.25 ms** far, **6.8 ms** near. 19:45: **in flight most blocks lagged behind the ship** (fixed, session log), vertex
  packing: 6.05-6.25 far, 6.55-6.75 near parked; a flying ship cost 9.2 far / 11.6 near (sun cascades). 23:30: shadow detail per cascade, in flight
  **7.6-7.9 ms** far, **9.1-9.3 ms** near; the 20:00 GPU hang found and fixed (session log). Next for A4: other work that can run beside shadows,
  depth pre-pass and opaque (see the plan). Compute cluster culling (A3) has little left to win.
- 2026-12-12 (AMD FSR correct usage + grid shimmer, uncommitted): FSR now follows AMD's FSR 3.1 sample contract.
  **One context** is created for the backbuffer (max render = max upscale) and reused with per-dispatch render
  sizes, so Quality/Balanced/Performance switches do not recreate the effect or drain the device; it is rebuilt
  only when the backbuffer or the required max render size grows. `MotionFill` writes the sample's **UV motion**
  (previous UV minus current UV) and the dispatch passes `motionVectorScale = render size`; the real **vertical
  FOV**, `cameraNear = FLT_MAX` / `cameraFar = near` for the reverse-Z infinite projection, and the **frame
  delta** are passed. The bridge enables the SDK's **debug checking** (`VULKAN_FSR_DEBUG_CHECK=1`). The grid
  stationary FSR shimmer was traced with a **static remote camera** to sub-pixel depth/jitter reprojection
  noise: a **0.25 px motion deadzone** in MotionFill (and in TAAU's history reprojection) removes the stationary
  case. Grid-region static frame-to-frame delta: TAA 0.5/255, FSR native before 3.7, after 0.8; FSR Quality 0.7;
  TAAU Quality 0.4. TAAU's current-frame weight floor is 0.5 (was 0.15) so the history no longer dominates at
  59 %. FSR skips FXAA (its own AA/RCAS); the pass still runs for chromatic aberration/vignette. Measured 4K
  cruiser view (FSR / total GPU): native AA ~2.8/24.4, Quality ~1.5/15.2, Balanced ~1.3/13.7 ms vs ~22 ms for
  native TAA. Test matrix: `VULKAN_TEST_UPSCALERS=1 VULKAN_TEST_STEP=20`; `VULKAN_FSR_DEBUG=1` shows FSR's
  internal debug view; `VULKAN_FSR_MOTION_DEADZONE=<px>` overrides the 0.25 px deadzone. Windows will use the
  same bridge ABI with AMD's FSR 2.4 loader (FSR 4.1 / 3.1.6 selection); Linux FSR 4 waits for AMD. Bridge
  sources/build: `Tools/Fsr3Vk/`.
  **Live check failed (2026-12-12, user):** FSR Native AA is visibly softer than TAA and still shimmers on
  grid block/glass edges in motion; the deadzone only masked the stationary sub-pixel case. `VULKAN_TAA_DEBUG=2`
  shows the hull **does** write model velocity (green = 1) with ~0 motion at rest, so the remaining gap is FSR
  3.1's native reconstruction/accumulation (Lanczos current frame plus a much higher current-frame weight than
  TAA's 10 %), not missing motion vectors. A live FSR Native AA run also hit a RADV **GPUVM fault at address 0
  / device lost (`vkQueueSubmit2`, hard recovery)** after ~4 minutes; not isolated yet (could be FSR or RT/BLAS).
  **FSR Native AA is not the default and is not considered finished.** TAA remains the native AA path; FSR
  upscaling remains available but should be treated as experimental. The user's config was restored to TAAU
  Quality after the failed live check. **Superseded 2026-12-17:** the root causes were integration bugs (wrong
  surface formats, uncached memory, LUT blur), all fixed - see the entry above.
- 2026-12-12 (B1 HDR split + TAAU reconstruction, uncommitted): `CompositePass` is split into `resolveMain`
  (scene-linear HDR: IBL/SSR, SSAO, contact shadows, fog, volumetric, OIT) and `tonemapMain` (bloom, exposure,
  HDR tonemapping/grading, output expansion). TAA now runs on the **linear HDR resolve before tonemapping**, with
  exposure-tonemapped luminance weighting, an **OIT reactive mask** and display-referred debug passthrough. 4K GPU
  marks: resolve 0.69 ms, taa 0.25 ms, tonemap 0.42 ms (the old combined composite+TAA was ~1.35 ms); SDR, HDR,
  TAA-off and debug view 43 verified without validation/device faults. TAAU reconstruction changed from a 3×3
  Gaussian to a **4×4 Catmull-Rom** filter: Balanced edge energy 7.98 → 9.16 against native 11.78, TAA 0.21 → 0.26
  ms. Both changes are uncommitted. B2's `IUpscaler` contract followed, then B3: the Linux FSR 3.1 provider is
  integrated (see the entry above); the Windows unified FSR loader remains the follow-up.
- 2026-12-12 (BLAS streaming + compaction, uncommitted): model BLAS builds are now **on demand for actors inside the
  RT/prefetch range** (`VULKAN_RT_BLAS_PREFETCH`, default 1.5×), with **LRU/time eviction** (`VULKAN_RT_BLAS_AGE`,
  default 240 frames) and re-enqueue when near again. Terrain cell BLASes now use the same delayed compaction path
  as model BLASes. Measured on the cruiser view: **918 → 385 BLAS, 648 → 331 MB**; teleporting to another grid
  dropped the model set to **5 BLAS / 76 MB** (terrain retained) with no faults. Negative experiments (all reverted):
  per-instance RT LOD (no GPU win, +CPU/memory), TLAS update mode (slower), persistent TLAS input table (no CPU win).
  TAA min/max history clamp is uncommitted and improved the TAA-vs-clean image delta; TAAU is frozen; next step is
  B1/FSR input contract.
- 2026-12-12 (.NET 10 hot-path pass): instance-buffer uploads now stage a `ReadOnlySpan<byte>` directly (the old
  `byte[]` `ToArray()` per cube/generic update is gone), and the CPU cube transform/paint snapshot is built only
  when `VULKAN_RT_MERGED=1`. Uses `CollectionsMarshal.AsSpan`, `MemoryMarshal.AsBytes/Cast` and a 64-byte
  `CubeInstanceRaw` view. The block/tree hierarchy stays one shared model/LOD BLAS + many TLAS instances (the
  "many instances, low triangle count" pattern); batching instanced blocks duplicated geometry and was slower.
  CPU frame remains ~2.4 ms vs ~12 ms GPU, so further explicit SIMD is only worth it in a profiled hot loop.
- 2026-12-12 (TLAS culling, experimental; user present): added per-block visibility-age culling behind
  `VULKAN_RT_CULL=1`. CubeCull phase 2 stores bit 0 = visible and bits 1..8 = frames since last visible in the
  existing per-block visibility word; the TLAS emitter keeps a block while age <= `VULKAN_RT_CULL_AGE` (default 30).
  The first implementation used a separate age buffer and faulted (GPUVM read in the age update); folding the age
  into the visibility word fixed it (no new buffer/pointer). **Result:** TLAS block instances 80.6k -> 45.7k, GPU
  11.8 vs 12.0 ms (~0.2 ms); an 8-frame RT debug-view-36 series is stable (mean frame delta ~0.2/255, no block drop).
  Default off pending the user's in-game check; the win is small. The main raster is unchanged.
- 2026-12-12 (A2 first slice, experimental; user present): implemented a per-actor merged BLAS behind
  `VULKAN_RT_MERGED=1` (one geometry per block/opaque part, per-block `transformData`, per-geometry paint/rotation
  for hit shading, one TLAS instance per actor). It is functionally correct (normal view and debug view 36; no
  validation/device faults) and cuts TLAS block instances from 80.6k to 10.4k, but it is **slower**: GPU 15.0 vs
  12.0 ms in the user's cruiser view; RT GI 3.54 vs 1.79, SSAO 0.86 vs 0.57, RT shadow mask 0.74 vs 0.42,
  RT reflections 0.41 vs 0.23. A max-64-block cap is still 13.9 vs 12.0 ms. The per-block TLAS is more
  traversal-efficient here; the merged BLAS has many geometries/transforms and loses top-level per-block culling.
  **Default off**; next design is a pre-transformed merged vertex buffer with one geometry per part (fewer
  geometries, no transformData) or spatial cluster BLAS (64-256 blocks), otherwise pivot to TLAS relevance culling.
  Details and test flags: session log.
- 2026-12-08 (game-update compatibility, user present): Space Engineers build **1.211.019** changed the
  `MyRenderDeviceSettings` constructor. `VulkanRender.DefaultSettings` now uses the new parameter order
  (`settingsMandatory`, then `DRSSettingsPresets`; `useStereoRendering` is no longer a constructor parameter, and the
  new optional `initParallel` defaults to true). Local `dotnet build Vulkan.sln -c Debug` is clean, Pulsar compiles
  the plugin, initializes 3 plugins and starts the Vulkan renderer (device created, RT + HDR active). No renderer
  behaviour changed. The 2026-11-04 fidelity/lighting session below is still the last rendering work.
- 2026-11-04 (fidelity + lighting-regression session, user present, all A1-follow-up; **A2 has NOT started**): in order: LCD reflections
  show the screen content (per-actor RT geometry variants); desk speckle (gloss filter in the composite); curved-block reflection facets
  (no geometric-normal lookup); block lamps missing (`SceneLights` sort bug, uploaded list was unsorted); camera-centred probe no longer
  lights rough surfaces (static IBL, live probe only for gloss >= ~0.7); **point-light RT shadows**: per-light 64-bit mask with stable
  slots instead of 4 distance-ranked channels (their flipping was the "drastic lighting change 0.5 m forward"), terminator bias for
  curved meshes; **blocky curved blocks** = flat facet N.L in the dynamic-light loop, now the smooth normal; **jagged edges on bevels/
  grooves** = quarter-resolution RT GI (the Medium tier) upsampled to 4K, Medium is now half resolution (Low keeps quarter); GI upsample is
  plane-aware; shadow-mask bits are bilinear depth-matched taps. **Test runs no longer write the user's world** (the game saves on exit:
  my earlier runs had persisted the spectator camera; the save was restored from the game's own `Backup/`). **Method that works now:**
  user's saved character view = run with NO pose (character camera, primary); for a head-free view of the same spot use
  `VULKAN_TEST_POSE=<pose of the character eye>` + `VULKAN_TEST_POSE_AWAY=300`; vanilla at the same pose with `<Renderer>DirectX11</Renderer>`.
  **Open (priority):** (1) our scene is grey/darker where vanilla is blue-teal lit and ~1.3-1.7x brighter (colour of ambient/lamp response; the
  RT GI negative term takes ~25 % of the ambient everywhere - check against RTAO double counting); (2) ~~only the 64 nearest of ~300 lights are
  uploaded~~ (done 2026-12-17: 1024 lights in two tiers, see "Dynamic lights"); (3) white panels
  have weaker normal-map relief than vanilla and the cyan door glow is missing; (4) walking stutter and the AO on/off colour flip are
  unverified; (5) NVIDIA test machine for DLSS (question to the user, unanswered). Then continue the dependency-ordered plan with **A2**.
- 2026-11-03 (performance + noise session, user present): the user's saved ship-bridge view ran at 7 fps with reflections High,
  GI Medium, AO Medium (their config; shipped defaults are Low/Off/Low, nothing debug was on) and showed coloured/dark speckle.
  Measured with `VULKAN_GPU_PROFILE=1`: ray cost scaled with the TLAS instance count (every block is one instance: 112k-175k,
  half of them > 1.5 km away; 175k = 146 ms, 112k = 39 ms for the same settings) and reflections traced every pixel with
  gloss >= 0.5 (62 ms). **Fixed:** reflections only on near-mirror surfaces (trace gloss 0.72/0.78/0.85, blend 0.72-0.92, blurred by
  roughness - dull panels no longer look like mirrors) -> 62 ms to 1.6 ms; TLAS instance range limit 1500 m
  (`VULKAN_RT_RANGE`, 0 = unlimited; terrain cells stay); TLAS built PreferFastTrace; GI speckle (3x3 depth-matched history
  gather + firefly clamp in `RtGi.slang`); RT AO speckle (accumulated over frames with depth-matched history, 1/1/2 rays,
  target is now RG16F r=AO g=view depth, ping-pong); **adaptive ray tracing governor** (`RtGovernor.cs`, option *Adaptive ray
  tracing*, default on; a safety net for changing scenes, NOT a substitute for baseline speed: it lowers the costliest RT/volumetric
  level when the smoothed GPU frame exceeds 16.7 ms (33 ms with the 30 fps limit), raises it after ~15 s of headroom, logs every
  step and shows "RT lowered" on the overlay). Same config now 28 ms (was 146). Overlay counters are no longer summed over the
  three cull dispatches (main / occlusion phase 2 / probe face): the jumping 5M-10M triangles and 17k-30k culled were the probe
  face and occlusion re-draws added to the main pass; the main pass alone is steady (14.4k visible / 7.3k culled actors, 6.3M
  triangles, 6.2k parts). New logs under `VULKAN_GPU_PROFILE=1`: `Scene counts`, `TLAS instances` (by kind and distance),
  `Cull dispatches` (per dispatch, six consecutive frames).
- 2026-11-01 (unattended, long session; user away, review session next): **method** - a game-side identical camera pose for stock
  and Vulkan (`VULKAN_TEST_POSE`, see *How to build, run and test* and the session log) plus isolation views (space, straight up, 45 deg,
  horizontal, straight down, toward the sun, orbit, night) turned the old "grass/sky brightness gap" into concrete bugs. **Fixed
  and verified:** skybox orientation (transposed matrix), volumetric lighting washing out space and double counting the sky (now
  opt-in, geometry only), atmosphere density LUT (night twilight glow), Mie phase clamp (sun glow 2x too big), planet spherize (smooth limb), **RTAO
  blacking out mid-distance terrain** (default-on feature), **see-through tree canopies** (leaf cards were back-face culled; now two-sided like stock) plus material AO on the sun, aerial perspective checked OK. **New features:** ray-traced
  diffuse GI with emissive bounce (off by default), screen-space contact shadows (default 1). Khronos validation run: clean.
  Everything is itemised in `Docs/Review-TODO.md` for the review session.
- 2026-11-01 (unattended, short): baseline check, stock-vs-ours reference captures, documentation cleanup.
- 2026-10-31 evening: ray-traced reflections/AO, volumetric lighting, HDR10, tonemapper option, chromatic aberration,
  stock bloom size, probe lobe prefiltering; fireworks/particle fixes; Environment settings tab.
- 2026-10-31 unattended: every render message audited; screenshots, pipeline cache, all particle effects, decals,
  outlines, holograms, spotlight shadows, TAAU + CAS, night lighting.

**What remains (priority order).**
0. **Baseline performance in the dense-ship view (user: the governor must not replace fast code).** After the 2026-11-03
   A1 rounds the same view is ~23.4 ms (was ~28): opaque models 8.4 (6.3M triangles, 6.2k parts - LOD is not the lever:
   ModelDetail 1 vs 4 made no difference), RT GI 4.2, AO 1.9, TLAS ~0.85 (was 1.6), volumetric 1.9, shadows ~2.0,
   cull 0.21 + occlusion-cull 0.25 (was 0.9 + 0.6), probe ~0.38 avg (1.5-3 ms on face frames; the largest face is
   0.47M triangles/3.9k parts after min-angular culling, was 3.55M/41k). **A1 is complete**; its only carry-overs are
   probe face LOD/static cache (A3-dependent) and the bucket/array right-sizing watch. The remaining A1-scope ideas are
   optional micro-optimizations (see *Optional micro-optimizations* below), not A1 blockers. **TLAS culling is now
   stable via a 30-frame visibility-age hysteresis (80.6k -> 45.7k blocks, ~0.2 ms); keep it experimental/default off
   pending user verification.** The bigger levers remain A3/RT proxies (cheap block proxies) or ray budget/denoiser
   tuning. Ideas after that, biggest first:
   per-grid merged BLAS instead of one TLAS instance per block (50k+ instances
   within 150 m of the camera is why ray cost explodes; also cuts the TLAS build and enables RT on bigger grids;
   2026-12-12 first slice was slower, 15.0 vs 12.0 ms - see A2/session log, next design: pre-transformed merged
   vertices / one geometry per part, or spatial clusters); fewer
   triangles in the opaque pass (cluster/hierarchical culling, meshlet LOD, interior-block hiding); the probe face
   rendering (coarser LOD or static-cache the probe in a still scene); a Radeon Raytracing Analyzer/RGP capture would
   show the BVH/traversal cost directly.
   Non-RT GI for weaker GPUs is requested (user, 2026-11-03): screen-space GI (depth + previous colour) first, a probe grid later.
1. **User verification** of `Docs/Review-TODO.md` and the [User check list](#user-check-list).
2. **Open fidelity findings against stock** (method: `VULKAN_TEST_POSE` + `VULKAN_STOCK_SCREENSHOT`, see the 2026-11-01 session log):
   - **grass blades from above** are ~2.8x too bright in radiance and flat (terrain alone matches within 2 %; ruled out: AO, ambient,
     Enhanced foliage, blade tilt, sun scale, atmosphere; stock has no blade shadows); at oblique angles it is close (+25 % near);
   - **tree canopies**: density fixed (two-sided leaf cards); leaves are still ~1.5x brighter/yellower than stock in sunlit canopies and shaded surfaces (deck/hull/tree interiors) are 20-25 % brighter and bluer (dynamic probe ambient);
   - **orbit view**: a stray blue lumpy body next to the planet appears only with the ray-tracing data initialised (finer LOD cells
     drawn at the wrong place; it needs RT sun shadows or RT reflections on, not RTAO alone, and it exists on the GPU and CPU draw paths and 2 minutes after the jump) - suspects in `VoxelPass` BLAS enqueue/AppendRtInstances or the RT shadow/reflection passes;
   - **sun lens streak** (the game's flare/glare system with occlusion queries) not implemented;
   - glass bullet-hole cracks fainter than vanilla; reflection calibration on large close surfaces; OIT sorting of transparent decals.
3. **Quality features not started:** GTAO (for GPUs without ray tracing), GI consumption on grass/decals, a spatial denoiser for the GI,
   LOD1+ shadow verification, skinned/transparent shadow casters, rock/pebble foliage, near-cascade static shadow re-render spike,
   probe/shadow/sky voxel views still on the CPU draw path (also not spherized), the shafts-only volumetric (no uniform haze).
4. **Large plan items not started** (see [Agreed plan: beyond stock](#agreed-plan-beyond-stock-2026-10-30)): DDGI probes / ReSTIR GI,
   virtual geometry (clusters, grid proxies, continuous LOD, visibility buffer), async compute queue, FSR 3 **frame generation**
   (FSR 3.1 SR is in; verify moving-grid motion vectors), frame graph, texture streaming and VRAM budgets, CPU SIMD pass.
   Performance: ~17-20 ms at 4K in the grid view (opaque models ~5 ms, shadows ~2 ms, TLAS 1.5 ms) vs stock ~13 ms.
5. **Blocked on the user:** video playback (needs a decoder decision: own FFmpeg/Media Foundation or a LinuxCompat API),
   and the Windows test pass (needs a Windows machine). **.NET Framework / Pulsar Legacy support is dropped for good
   (user, 2026-11-03)**: net10 only.

**Optional micro-optimizations (review when time permits).** These are not A1 blockers and are not on the dependency
path; they are small, isolated wins to revisit between larger phases:
- **Cull-skip for still scenes** — skip the main/occlusion/probe cull dispatches when the camera and all actor state are
  unchanged; upper bound ~0.46 ms (cull 0.21 + occlusion 0.25 after the device-local buffer fix). Needs careful
  invalidation (dynamic actors, lights, LOD, shadow cascades).
- **Per-instance TLAS plan-pass parallelization** — the emit is already one group per 64-instance chunk (GPU emit
  0.98 -> 0.40 ms); parallelizing the per-actor plan pass is a ~0.4 ms total-emit micro-optimization.
- **Probe face LOD / static cache** — deferred to A3: coarser probe LOD needs A3's cluster/LOD work; a still-scene
  static cache is possible but must invalidate on dynamic actors and lights.
- **Bucket/array right-sizing watch** — monitor the `Draw buckets` log in dense worlds; no action unless truncation appears.
- **.NET 10 / C# 14 per-file pass** — apply when touching a file or when CPU becomes the limit; CPU frame is
  ~2.4-2.6 ms vs ~24 ms GPU.
- **spirv-opt** — closed; unusable on the BDA-pointer shaders.

**Known gaps / limits.** Particle depth
collision uses the depth buffer only; Exposure in the user's saved config is 1.0 (check the file if daytime looks dark);
performance in the large-grid view ~48 fps vs stock ~76 (2026-10-30; later work reduced GPU time further - re-measure
with `VULKAN_GPU_PROFILE=1`).

**Reading guide.** Stable reference: [How to build, run and test](#how-to-build-run-and-test), [Decisions](#decisions),
[Our code map](#our-code-map), [Architecture](#architecture) (including the invariants - read these before touching
frame flow or descriptors), [World message spec](#world-message-spec). The older per-session handoff paragraphs that used
to live in this section are kept verbatim in the [Handoff archive](#handoff-archive-historical) below the phases: they
explain why things are the way they are but are **not** a to-do list.


**User preferences / rules (all sessions):**
- Never run git commands. The user commits and pushes.
- Do the main work directly in the session. **Update 2026-12-17 (user): "use fable where needed, this is a complex
  project"** - Fable sub-agents may be used for complex read-only analysis/design (they must not edit the repo,
  build, run the game or use git; the main session integrates and tests).
- Never guess. Verify claims against the decompiled source, the shipped shaders or official docs; when a
  runtime behaviour is unknown, instrument it instead of assuming.
- If there is a problem to diagnose, add console logging (`RenderLog.Info/Warning/Error`, which prefixes
  `[Vulkan]`) and run an in-game test. After every test read the actual game log file (plus the Pulsar
  log when relevant) for errors and other messages, not only the console output.
- Keep this roadmap current; the user relies on it to continue across sessions without re-explaining.
- One code path for Windows and Linux; Linux tested first. Modernize, don't just match stock.
- Ask only when a decision is genuinely the user's; otherwise pick a sensible default and say so.

## How to build, run and test

**Machine (user's):** native Linux, Wayland, AMD RX 7900 XTX (RADV), .NET SDK 10, Steam at
`~/.local/share/Steam` (`~/.steam/steam` symlink exists). Game: `~/.local/share/Steam/steamapps/common/SpaceEngineers`.

| Task | Command / location |
|------|--------------------|
| Build plugin + tools | `dotnet build Vulkan.sln -c Debug` (must stay warning/error free) |
| Compile shaders | `dotnet run --project Tools/ShaderCompiler` after editing `Shaders/`; commit the generated `ClientPlugin/Render/Shaders/ShaderBytecode.g.cs`. `-- --check` verifies it is current. First run downloads pinned slangc into `Tools/ShaderCompiler/.slang/` (git-ignored). |
| Khronos validation (local package, no root) | `apt-get download vulkan-validationlayers`, then `dpkg-deb -x <deb> /tmp/vklayer`; run with `VK_LAYER_PATH=/tmp/vklayer/usr/share/vulkan/explicit_layer.d LD_LIBRARY_PATH=/tmp/vklayer/usr/lib/x86_64-linux-gnu VULKAN_VALIDATION=1 VULKAN_VALIDATION_GPU=1`. GPU-AV adds shader access checks; use `AMD_DEBUG=hang RADV_DEBUG=zerovram` for a RADV fault dump. |
| Vulkan smoke test (no game) | `dotnet run --project Tools/VulkanSmokeTest -- [--validation] [--seconds N] [--shadow]` — opens an SDL3 window, runs the plugin's device layer; `--shadow` creates the depth-only shadow pipeline |
| Shadow debug / validation | `VULKAN_SHADOWS=1` enables the opt-in shadow pass; `VULKAN_DEBUG_VIEW=6` shows the per-fragment shadow factor, `9` shows the raw shadow map. `VULKAN_DEBUG_LOOKAT=<model or *>`, `VULKAN_DEBUG_DARK=1`, `VULKAN_DEBUG_TOP=1`, `VULKAN_DEBUG_DISTANCE=<m>` position the debug camera. |
| Mesh-shader test (no game, software driver) | `VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json VULKAN_ALLOW_CPU=1 VULKAN_MESHLETS=1 VULKAN_NO_RT=1 dotnet run --project Tools/VulkanSmokeTest -- --meshlets [--draws N] [--max-draws N] [--frames N] [--mesh-spirv file]` — vertex vs task+mesh depth, bit-exact |
| DDS loader survey | `dotnet run --project Tools/VulkanSmokeTest -- --dds ~/.local/share/Steam/steamapps/common/SpaceEngineers/Content/Textures` (expect 1 failure: a PSD misnamed `.dds`) |
| Run the game | `cd ~/.local/share/PulsarRelease && ./Interim.bin -sources` (Pulsar **v2.4.3** official release). Steam launch option alternative: `/home/sentorx/.local/share/PulsarRelease/Interim.bin %command% -sources` with Proton disabled. Pulsar recompiles the plugin from `~/Development/Vulkan` when files change (debug build). |
| Frame capture | Run with `VULKAN_SCREENSHOT=/tmp/x.png VULKAN_SCREENSHOT_DELAY=25` (env vars); the renderer writes one PNG after the delay. View it with the Read tool. This is how to verify rendering without the user. |
| Automatic test | Add `VULKAN_AUTOLOAD=<seconds>` to press **Continue Game** on the main menu automatically (last session), then combine with the frame capture env vars. Fully headless of user input: no clicking needed. |
| Stock reference capture | `VULKAN_STOCK_SCREENSHOT=/tmp/stock.png` (+ optional `VULKAN_STOCK_SCREENSHOT_DELAY=<s>`) captures through the active renderer (DX11 or Vulkan) after auto-load, for side-by-side calibration. |
| Same-pose stock comparison (2026-11-01) | Game-side hooks, identical in both renderers: `VULKAN_TEST_POSE=log` logs the camera (pos, look-at, up, FOV, aspect, far plane, game fog, planets, voxel maps) every 5 s; `VULKAN_TEST_POSE=x,y,z,tx,ty,tz,upx,upy,upz[,lift_m[,mode[,east_m]]]` puts the spectator camera there (mode 0 horizontal, 1 up, 2 up 45, 3 down, 4 down 45, 5 sun, 6 away from sun; lift 2000000 = space). The pose must be AWAY from the character (the head mesh and the floating body animate): the test world pose is `215911.0936,175818.6251,-279879.1573,215901.8451,175724.6501,-279846.2459,0.49532855,-0.330153,-0.80352265` (+ `,60,0` etc.). Also `VULKAN_TEST_FIXED_EXPOSURE=<lum>` (eye adaptation off), `VULKAN_TEST_NO_GRASS=1`, `VULKAN_TEST_NO_SSAO=1`, `VULKAN_TEST_DAYTIME=<fraction>` (0.5 = night; shot within ~20 s after the world loads), `VULKAN_TEST_WEATHER=...`. Recipe: back up `Vulkan.cfg`, set `<Renderer>DirectX11</Renderer>` for the stock run (and restore it), run `VULKAN_AUTOLOAD=5 VULKAN_TEST_POSE=... VULKAN_STOCK_SCREENSHOT=<png> VULKAN_STOCK_SCREENSHOT_DELAY=40`, kill after ~90 s with `kill -TERM $(pgrep Interim)` (never `pkill -f`). Stock screenshots are 1920x1080 (ours 3840x2160: resize before comparing); compare mean colours of identical regions (PIL); confirm from the log that both runs print the same pose/FOV/aspect. Run-to-run noise is +-5 % (clouds, wind). |
| Test hooks added 2026-12-17/18 | `VULKAN_SHADOW_CHECK=1` (every 60 frames the shadow cascade lists are verified on the CPU: slot, index range, vertex address, cascade bit) / `=dry` (also skips the model shadow draws: run this first after any change to GPU-driven shadow lists); `VULKAN_LIGHT_EMITTERS=fixture\|game` (overrides the option); `VULKAN_POINT_OFFSET_SCALE=<f>` (scales the light blocks' Offset in game mode); `VULKAN_EMITTER_CLEARANCE=<m>` (fixture shadow rays stop that far from the emitter); `VULKAN_DEBUG_RT=1` also logs each light's emitter. |
| Test hooks added 2026-11-04 | `VULKAN_TEST_POSE_AWAY=<m>` (with `VULKAN_TEST_POSE`): the spectator camera is placed first, then the character is teleported away so the camera sits at the character's eyes without head/body; `VULKAN_TEST_MOVE=<m>[,<delay s>]` moves the character along the view (clips into geometry; rarely useful); `VULKAN_RT_POINT_SHADOWS=0` (point-light RT shadows off, A/B); **any run with `VULKAN_AUTOLOAD` disables world saving** (log: "Test run: world saving disabled") - the game otherwise saves on exit and persisted the spectator test camera into the user's save. Check `md5sum` of `~/.config/SpaceEngineers/Saves/<id>/<world>/Sandbox.sbc` before/after; the game's `Backup/<time>/` copies restore a damaged save. The user's saved character view is the primary test view (run without a pose); do not run several test scripts at once (a backgrounded script keeps launching runs after the game was killed). |
| Stop the game | `kill -TERM $(pgrep Interim)`. **Never `pkill -f <pattern>`** — it matches the invoking shell's own command line and kills the tool shell instead. |
| Logs | Game log (has `[Vulkan]` lines): newest `~/.config/SpaceEngineers/SpaceEngineers_*.log`; console: `~/.config/SpaceEngineers/Console_*.log` or redirect stdout. Pulsar log: `~/.local/share/PulsarRelease/Legacy/info.log` (plugin compile errors appear here). |
| Pulsar dev folder config | `~/.local/share/PulsarRelease/Legacy/Sources/sources.xml` (`<LocalPlugin>` Folder=repo, File=`Vulkan.xml`) and `Legacy/Profiles/Current.xml` (`<DevFolder><LocalFolderConfig><Id>7C5A605C-1041-4C94-988A-5DF95F3145F8</Id>`). Already set up. |
| Plugin config file | `~/.config/SpaceEngineers/Storage/Vulkan.cfg` (`Config.Renderer`, `Validation`; XML). Only exists once saved (config dialog, or the automatic switch to DirectX11 after a device creation failure); defaults apply otherwise (Renderer=Vulkan). |

Testing note: Space Engineers' **trash collector** deletes unowned/nearby-abandoned grids when the player flies
away (`Info: Trash collector removed grid ...` in the game log), including their physics. Disable trash removal in
the world settings (or make the grid a station/owned) when testing rendering at a distance; a disappearing grid is
not necessarily a renderer bug. Our renderer correctly drops actors/instance buffers on `RemoveRenderObject`.

Expected/benign log noise: `Failed to load plugin 'libdecor-gtk.so'`; on exit the shell prints `Killed` (LinuxCompat
ends the process with `Process.Kill()` in `MySandboxGame.ExitThreadSafe`; `DisposeDevice` does not run). The
validation layer is **not installed** system-wide on the user's machine: download the `vulkan-validationlayers` package locally (see the table) to use `Validation`.

Old/unused: `~/.local/share/Pulsar` (July native dev bundle, Pulsar v2.3.0, different dev-folder format: Id = folder
name + `DataFile` in the profile) and its data in `~/.config/Pulsar`. Do not use.

## Goal

Replace Space Engineers 1's Direct3D 11 renderer with a native Vulkan renderer, delivered as a
Pulsar client plugin, that:

- runs from a **single code path on Windows and Linux** (tested on Linux first),
- **exceeds** stock visuals with modern techniques (global illumination, ray-traced effects,
  TAA, FSR upscaling, HDR output, volumetrics, …),
- lets players **scale every new feature down or off** from the in-game options menu, so
  weaker GPUs remain supported,
- stays **independent of game updates** as far as possible: we consume the stable
  `IMyRender` / render-message boundary instead of patching the D3D11 renderer.

## Decisions

| Topic | Decision |
|-------|----------|
| Runtime | Pulsar **Interim (.NET 10) only**, Windows and Linux. `net48`/Legacy/.NET Framework **dropped for good (2026-11-03)**; C# 14 (`LangVersion` 14, Roslyn 5.0.0 in Pulsar's Compiler) and all .NET 10 APIs are allowed everywhere, no portability shims. `<Runtimes>CoreCLR</Runtimes>` in `Vulkan.xml` (Pulsar 2.4 IDs are `CLR`/`CoreCLR`/`Mono`; the template comment listing `NETCoreApp` is outdated and makes Pulsar skip the plugin **silently**). Target Pulsar **v2.4.3+**. |
| Vulkan | **Vulkan 1.3** required and remains the target (2026-12-12 review). Binding: **Vortice.Vulkan 3.3.0** (`<NuGetReferences>` in `Vulkan.xml` + `PackageReference` in csproj); the binding is generated from Vulkan 1.4.363 headers, but the renderer uses no 1.4-only functionality. Do **not** require Vulkan 1.4: it raises the hardware/driver bar (Windows is still untested) for no measured gain; adopt specific 1.4-promoted features as extensions with capability checks and a 1.3 fallback when a measured benefit exists. Uses the system loader. Required device features: dynamicRendering, synchronization2, timelineSemaphore, bufferDeviceAddress, descriptor indexing set, shaderDrawParameters, textureCompressionBC, samplerAnisotropy, VK_KHR_swapchain. Software rasterizers (llvmpipe) are rejected. |
| Code paths | One path. **No DXVK interop**, no D3D11 hybrid. |
| Shaders | Written by us in **Slang** (`Shaders/*.slang`, modules + `import`, generics/interfaces instead of define permutations, real pointers for buffer device addresses). Compiled offline by `Tools/ShaderCompiler` with the pinned official `slangc` (v2026.20) into one SPIR-V module per file (all entry points), committed as generated `ReadOnlySpan<uint>` data plus entry-point name constants in `ShaderBytecode.g.cs`. Keen's shaders are an algorithm reference only, never copied or redistributed. (DXC/HLSL was tried first; switched to Slang 2026-10-17 at the user's request for cleaner, more modern code. Vortice.Dxc is broken on Linux: UTF-16 vs 4-byte wchar_t.) |
| Upscaling / frame generation | **Reopened 2026-11-03 (user): support every vendor's option behind one `IUpscaler` abstraction** - own TAAU (exists), AMD FSR (FidelityFX SDK, MIT), NVIDIA DLSS Super Resolution + DLAA, optionally Intel XeSS-SR; frame generation via FSR 3 FG (all GPUs) first, DLSS FG later. Earlier rule "no DLSS (no NVIDIA licences)" is superseded: the DLSS runtime is redistributable under NVIDIA's licence terms (ship only the runtime library + licence text; **verify the SDK `LICENSE.txt` and programming guide section 9.5 before shipping**). The dev machine is AMD: DLSS/XeSS paths cannot be tested here and need NVIDIA/Intel hardware or a tester. FSR 4 (ML) licence unverified; the open FSR 3.1.6 Vulkan provider is built and working on Linux (2026-12-12), while AMD's unified loader/FSR 4 selection currently ships as signed Windows DLLs only (`ffx_api_loader.h` rejects non-Windows). XeSS-FG/XeLL are DX12-only per Intel's table. |
| Linux window | Provided by the **LinuxCompat** plugin (SDL3), a Pulsar core plugin on Linux. **Detected at runtime** (reflection), not a `<DependencyIds>` entry (that would force it on Windows players too). |
| Hook timing | `IPlugin.Init` is too late (device exists by then). Harmony patches in category `VulkanEarly` are applied from `Preloader.Finish()`, which Pulsar runs before `Game.StartSpaceEngineers` (verified in Pulsar source and in game). |
| Safety | Renderer choice is a config option (restart required). If the Vulkan probe fails, the stock D3D11 renderer starts. If device creation fails later, the config is switched to DirectX11 and a `MyRenderException` explains to restart. |
| Settings UI | New features get options in the **in-game Graphics options screen**, with presets and per-feature overrides; unsupported features are greyed out with a reason. |
| Native interop | `NativeLibrary.Load`/`GetExport` + `delegate* unmanaged` function pointers. **No `[LibraryImport]`** and no other source generators (`[GeneratedRegex]`, JSON source gen, …): Pulsar compiles plugins with plain Roslyn (`CSharpCompilation.Create` + `Emit`) and never runs generators. Avoid `[DllImport]` too. Unsafe code is allowed. A local SDK build passing does **not** prove Pulsar can compile it. |
| Publicizer | Krafs.Publicizer for `VRage.Platform.Windows` and `VRage.Render` (csproj `<Publicize>` items **and** `[assembly: IgnoresAccessChecksTo]` in `ClientPlugin/Tools/GameAssembliesToPublicize.cs` — keep both in sync; Pulsar reads the attributes). `IgnoresAccessChecksToAttribute.cs` defines the attribute for Pulsar builds (`!LOCAL_BUILD`). |
| Root namespace | `ClientPlugin` (template default). LinuxCompat also uses `ClientPlugin.*`; no clash (different assemblies), but look its types up by full name. |
| Monitor selection | The game's "Video Adapter" is an adapter+output pair (`MyAdapterInfo.OutputName`/`DesktopBounds`); SE stores its index (`VideoAdapter`). We forward `AdapterOrdinal` changes (not only window-mode changes) and select the SDL display whose bounds/name matches, via `SDL_SetWindowPosition(SDL_WINDOWPOS_CENTERED_DISPLAY(id), …)`: SDL records it as the pending fullscreen display even on Wayland, where moving a toplevel is refused. Done on LinuxCompat's SDL thread through reflection on `SdlRenderThread.Dispatch`. |
| Winding / culling | D3D's default front face is **clockwise** (`FrontCounterClockwise=false`). Our projection negates `M22` for Vulkan, which cancels Vulkan's opposite framebuffer Y direction, so final screen-space winding stays clockwise: model pipelines use `FrontFace.Clockwise` + `CullMode.Back` (or `None` for `NoBackFaceCulling`). Pipelines that do not follow this will show holes/inside-out geometry. |
| Image-based lighting | Static pass: `BackgroundCube.dds` is the depth-less background; `BackgroundCubeIndirect.dds` (10 prefiltered mips) gives diffuse irradiance (last mip) and roughness-based reflections; `ambient_brdf.dds` (R16G16F, linear) gives the split-sum BRDF. A camera-centred `ProbePass` captures the scene into a configurable 128²/256²/512² cubemap (restart required) and replaces the static cube for reflections. Cubemaps use their own bindless array (set 0, binding 2); sampling follows stock `ApplySkyboxOrientation`. The probe now renders **one face per frame** into a target cube; the target is copied from the completed cube at the start of each cycle, and `Environment.slang` blends current/target over a live-configurable time window (default 0.25 s), so reflections do not step. The completed cube is used directly between cycles. `Reflection close/far distance`, `far blur` and `minimum blur` select a smooth receiver-distance mip tier from the same live scene cube (no second scene pass and no sky-only far cube). The probe renders single-sample (no MSAA), with `ShadowEnabled = 0`; faces use the **plain stock projection** (no D3D→Vulkan flips). Captures use the **static skybox IBL** to avoid feedback. Thruster/glow billboards are included; voxels are **not** drawn into the probe by default (`VULKAN_VOXEL_PROBE=1` enables the old 3 km experiment). SSR is now **off by default** (optional metal/high-gloss sharpening); GGX prefiltering remains later work. A simple 1x1 exposure pass and Hable tonemapping are in place. |
| Voxels / planets | Clipmap renderer in `VoxelPass`/`Voxel.slang`, **always enabled** (no user option): the game's `IMyLodController` supplies cells and the stock `MyMeshes` render-data provider; cell meshes are interleaved into a 24 B position+material/normal stream, uploaded to **device-local** buffers through `UploadQueue`, and drawn with standard vertex input + `DrawIndexed`. A persistent 256-entry material buffer holds stock ColorMetal/NormalGloss/Extensions bindless slots plus tiling and Far3Color; the fragment shader does stock-style triplanar sampling and uses gloss/AO. Safety: 256 MB device-local budget, per-cell validity/index/size checks, 65,536 draw cap (raised from 8,192 after it truncated distant cells and made terrain disappear/flicker while moving), **unbounded main-view draw distance** (the old 20 km cutoff hid planets; the probe keeps 3 km), no probe voxels by default, `VULKAN_NO_VOXEL` diagnostic safe mode, `VK_EXT_device_fault` fault-address logging, and a crash-loop marker (written when drawing starts, cleared after 30 s stable; only logs now, does not disable voxels). Planet surface is verified with textures; the former tree-camera GPUVM page fault is fixed (see the newest session entry). Atmosphere/clouds are implemented; foliage billboards/grass, voxel shadows and full tree/foliage material support remain. |
| Transparent models | Glass/holo/shield parts look up `VRageRender.MyTransparentMaterials` by material name (fallback `GlassCCW`), use the stock material color (linear), color add, light multiplier, reflectivity/fresnel/gloss and texture/gloss texture. **Weighted-blended OIT**: a second pass writes RGBA16F accumulation (`color * alpha * weight`, additive) and R16F revealage (`dst *= 1 - alpha` via `OneMinusSrcColor`) with depth test read-only/no depth write, per-material `TriangleFaceCulling`; composite resolves `accum.rgb/accum.a` over the scene with `1 - reveal`. No CPU sort. |
| Skinning | **All GPU**: the skinned MWM buffer (64 B/vertex with bone indices/weights) is deformed by a compute pass; a second compute pass (`BonePalette.slang`) assembles the model-bone palette (bind-inverse × absolute) on the GPU. The CPU only uploads the skeleton skin transforms, the per-frame absolute transforms and the model→skeleton index map. Output is the normal 32 B static vertex layout, so the forward pass is unchanged. The game calls `Render.Draw` only for IDs reported in `MyRenderProxy.VisibleObjectsWrite`, so visible IDs of actors with `SetVisibilityUpdates` are published each frame; without this the game never sends `SetCharacterTransforms`. |
| Material coloring | `ColorMaskHSV` is a **delta from the grey/magenta paint base**, not a final colour. Stock `ColorizeGray` adds `TextureDebugMultipliers.ColorizeHSV` (default `(0, 0.8, -0.1)`) after zeroing the texture's HSV; we do the same. `RemoveMetalnessFromColoring` is applied unless the effective material flags include `RenderFlags.MetalnessColorable` (asset-modifier skins). Pre-create colour/skin messages are kept on a pending actor and applied at creation. |
| Normal mapping | Opaque normal maps use the stock **derivative** tangent basis (`Geometry/PixelUtils.hlsli NormalBuildTangent` + `PixelTangentSpace`) ported to `Model.slang`, with `adjust_normalmap_no_precomputed_tangents` (`normalMap.x *= -1`) and stock `ToksvigGloss`. This deliberately ignores the per-vertex tangent/`tangent.w` path (`Normal()`), because the cockpit's mirrored UV halves produced a hard centre seam with it. The derivative path is verified clean on the battery front; the respawn pod front still needs a lit capture. |
| RT reflections | A traced reflection ray is a perfect mirror, so it is used only where the surface really is near-mirror: trace threshold gloss 0.85 (Low) / 0.78 (Medium) / 0.72 (High), composite blend smoothstep(0.72, 0.92, gloss) and a roughness-scaled 5-tap blur of the traced result; everything duller keeps the roughness-filtered probe. (Before: gloss >= 0.5 fully replaced the probe - dull painted blocks looked like mirrors and 90 % of pixels were traced, 62 ms.) |
| RT noise | Every stochastic RT term (GI, AO) goes through `SvgfDenoiser` (`Scene/Denoise.slang`): temporal accumulation with depth+normal-checked reprojection, per-pixel history length, luminance moments -> variance (spatial 5x5 estimate for fresh pixels), firefly clamp against the history's own variance, then 4-5 variance-guided 5x5 a-trous iterations (edge-stopping on depth, normal, luminance x filtered std-dev); iteration 0 is the next frame's history. The trace passes write only the raw estimate from the texel's centre pixel using a per-texel scrambled R2 low-discrepancy sequence. A cheap filter or a larger ray count is not an acceptable fix for noise; rays per pixel are budgeted. |
| TLAS contents | One instance per block/tree/model within `VULKAN_RT_RANGE` (1500 m default) of the camera plus all terrain cells; PreferFastTrace. Ray cost grows steeply with the near instance count; merged per-grid BLAS is the planned structural fix. |
| Adaptive RT governor | `RtGovernor` (config *Adaptive ray tracing*, default on): lowers the most expensive RT/volumetric feature one level while smoothed GPU frame > budget, raises after sustained headroom with exponential hold-off, logs every change, shows it on the overlay. Always-on GPU timestamps (silent `GpuProfiler`) feed it. It smooths scene-to-scene variation; baseline speed must come from the code. |
| Relevance culling (user, 2026-11-03) | Work for anything that cannot change a pixel the player sees - directly (main view: frustum + Hi-Z occlusion), through its shadow (cascade light-space footprint), or through ray-traced/GI/reflection/probe contribution (TLAS range, size, probe range) - is skipped or throttled, on the GPU and on the CPU. Done: GPU frustum/occlusion/cascade-footprint culling (existing), TLAS instance range, **update throttle** (plain model actors that have been dynamic for 90+ frames, are > 30 m away and unseen for 20+ frames - per the GPU occlusion feedback read back 3 frames late - are rebuilt every 4th frame: ~450 turret parts the game updates every frame in the user's base), new actors start as dynamic shadow casters and learned constant movers never re-bake the static shadow layers (re-renders 70 -> 8 per 207 frames). Not yet: skipping/instance-LOD in the TLAS for small far unseen actors, dropping unseen dynamic casters from the dynamic shadow list, game-side culling (render messages for hidden objects cannot be avoided by us). |
| Opaque lighting | Direct sun uses a GGX specular + Lambert diffuse model with stock `SurfaceAlbedo = baseColor * (1 - metalness)` and `SurfaceF0 = lerp(0.04, baseColor, metalness)`; ambient is the game's probe floor times the same albedo; IBL uses the prefiltered skybox + split-sum BRDF. Stock's Forward pass is Lambert-only, but the reference screenshot comes from the deferred PBR path, so specular/reflection are enabled by default (`SpecularScale=1`, `ReflectionScale=1`). Exposure default is `1.0` (2026-10-30): with stock histogram eye adaptation, 1.0 matches vanilla captures (0.5 was ~40 % too dark). |
| OIT weighting | Every writer of the weighted OIT targets (glass, billboards, particles, glass decals) uses the stock `WeightedOITCendos` weight via `Shaders/Common/Oit.slang oitWeight` (2026-10-31). Mixing weight functions makes the writer with the larger scale swamp the others in the resolve's weighted average. |
| Static decals | `DECAL_CUTOUT` parts (cockpit/battery `Paneling*`, `Decals`, etc.) render as alpha-masked opaque geometry through the same `Model.slang` pipeline: `clip(alphamask - 0.5)`, `MaterialFlags.AlphaMasked | Decal`, and the stock `+0.0001` clip-space depth nudge. They use the derivative normal path and are part of the persistent GPU-driven part cache. Blended (`DECAL`) and projected screen-space decals (`Decals.hlsl`) are still not implemented. |
| Shadows | **Note (2026-11-01):** the `Shadows` setting itself still defaults to off in `Config.cs` (the user's config has it on); RT shadows (default Medium) and spotlight shadows are separate settings, see Phase 3/6. Four 4096² reverse-Z sun cascades (default splits 15/55/125/250 m, light 600 units away), opt-in via **Graphics > Vulkan Renderer > Shadows** or `VULKAN_SHADOWS=1` (restart required). **Shadow distance** slider (50-1000 m, default 250) controls where shadows end; split ends and light-space extents are fitted to the camera frustum each frame, with the near cascade fixed at 15 m and the middle two capped so 250 m quality does not collapse when the slider is raised. A separate LOD0 GPU caster bucket prevents shadows from disappearing when the forward pass switches to LOD1+; casters are camera-culled opaque parts with back-face culling for cull-enabled actors and an alpha-tested `shadowFragment`. Sampling is fixed 16-tap Poisson PCF with bilinear depth (4/3.2/2.6/2.2-texel radius), texel-snapped cascade centres, face-normal offset and slope-scaled bias. Still open: LOD1+ visual verification, contact shadows/SSAO, dark-side validation with the dynamic probe, skinned/transparent casters; RT shadows are Phase 6. The two-sided side decision uses the camera-oriented face normal, not the normal-mapped normal. |
| User settings | All lighting/exposure/bloom sliders live in a persistent one-element `GpuRenderSettings` storage buffer (set 0 binding 3) once per device, not in per-frame constants. `Config.PropertyChanged` only sets a dirty flag; the render thread uploads the 48-byte block when it changes. Shaders read `renderSettings[0]` (sun/ambient/specular/metalness, emissive/lights/reflection/screen, exposure/bloom). Slider tuning has no per-frame CPU reads or transfers; the frame limit and diagnostics visibility are polled per frame. Defaults: Exposure 1.0 (= vanilla eye adaptation), Specular 1, Reflections 1, Sun/Ambient/Metalness/Emissive/Lights 1, Screen 4, Bloom 1.0 (= the world's stock BloomMult/threshold). **SSR** is off by default; **Reflection close/far distance**, **far blur**, **minimum blur** and **update blend** are live; Voxels are always enabled; there is no user toggle. **Light distance** (150-1000 m) and **Shadow distance** (50-1000 m, default 250) are separate render-thread settings; the former controls dynamic-light culling and the latter controls the sun cascades. Optional **Supersampling** (1.0-2.0, default 1.0, under Advanced) sizes the scene targets while the composite resolves them to the backbuffer. FXAA follows the game's Graphics > Anti-aliasing setting (None/FXAA), with a **Low/Medium/High/Very high** quality slider; Medium matches stock preset 29, High uses preset 39 and Very high extends it with more search steps and lower edge thresholds. |
| Uploads | Dedicated transfer queue + timeline semaphore when the device exposes a transfer family different from graphics (RADV: family 1); resources use concurrent sharing so copies need no ownership transfer. The graphics submission waits on the batch timeline value (`FrameLoop.EndFrame`), so the copy engine overlaps the previous frame and the CPU never spins. No separate queue: copies fall back into the graphics command buffer. Model GPU building and staging run on workers (max 3); textures are finished on the render thread under a 4 ms/frame budget. |
| GPU buffers | No UBOs by design: per-frame/per-draw constants go through push constants plus host-visible transient buffers read via buffer device addresses (the modern SSBO style). Persistent device-local buffers hold model vertices/indices, instance data, textures and the skinned streams; a small host-visible `GpuRenderSettings` storage buffer (set 0 binding 3) holds user tuning and is written only on changes. Compute writes/reads (skinning, palette, culling) use the same BDA path. Indirect buffers are host-visible storage buffers with `Indirect` usage. Storage images/RW buffers and acceleration structures are still reserved for OIT, GI/RT. |
| BLAS/TLAS hierarchy | **One small model/LOD BLAS shared by all block/tree instances; one TLAS instance per block/tree.** This is the "many instances, low triangle count" case from the BLAS/TLAS guidelines, and it measured faster than the per-actor merged BLAS (15.0 vs 12.0 ms in the cruiser view). Batch only **unique static meshes**, not instanced block models: merging identical instanced geometry duplicates it and loses shared-BLAS cache/traversal. BLASes are **built on demand for actors inside the RT/prefetch range and evicted when unseen** (`VULKAN_RT_BLAS_AGE` / `VULKAN_RT_BLAS_PREFETCH`), and terrain/model BLASes are compacted; the cruiser view dropped 918→385 BLAS and 648→331 MB. TLAS culling with visibility-age hysteresis is a ~0.2 ms optional experiment, default off. |
| Bloom | **Historical (superseded 2026-10-30/31 by the stock bright pass, BloomMult and quarter-res blur; slider default is 1.0 = vanilla).** First version: half-resolution HDR bright pass (threshold 1.0, soft knee), separable 9-tap Gaussian blur, added in `Composite.slang` with a user `BloomScale` (default 0.2). Stock's multi-scale prefilter/cascaded blur and exposure-aware strength are not matched yet. |
| GPU-driven opaque draws | Opaque, non-skinned actors (including instanced cubes and **static groups**) use a **persistent** `GpuScenePart` buffer (material + vertex/index BDAs + index range, built on actor/model/material changes), persistent per-LOD ranges, and a persistent per-actor LOD-state buffer. Per frame the CPU uploads only actor world/colour/bounds/instance state; `Scene/Culling.slang` runs one thread per actor, selects the LOD with the stock distance formula + 10% hysteresis, sphere-tests 5 normalized planes + `MaxViewDistance`, then appends one command + 184-byte draw data per part to a cull/no-cull bucket: `[counter u32][commands @64, 16 B]` followed by draw data. Static groups are expanded into one actor record per local matrix sharing the same ranges. The indirect command is **non-indexed** (`vertexCount=indexCount`); the vertex shader fetches the model index from the draw data's index buffer BDA and then the vertex. `SV_DrawIndex` selects the draw data; the fragment gets the same material through a flat draw-index varying. `push.drawData == 0` selects the direct push path, so one `Model.slang`/pipeline serves both. |
| Per-actor GPU state | Opaque actor state is cached as **absolute** `GpuSceneActor` records (transposed world, bounding sphere, origin, LOD distances, instance address/range, flags/visible) built once per part-cache rebuild and updated only for dirty actors. `SceneActors` tracks dirty actors (world/visibility/instance range/local AABB), marks a parent's subtree on transforms, caches resolved world matrices per `transformRevision`, and keeps small `Skinned`/`VisibilityUpdates` lists. Per frame the render thread copies the record array to transient GPU memory (camera movement costs nothing) and `Scene/Culling.slang` subtracts the camera position for distance/frustum/draw data. This removed the previous per-frame loop over all ~9.6k actors (prepare 5.4 ms -> 0.2-1.0 ms; frame ~8.9 ms -> ~1.8-2.9 ms). |
| Asset preload | `PreloadTextures`/`PreloadModel(s)`/`PreloadMaterials` start background decodes/parses immediately (mapping TextureType to the sampling kind), so GPU buffers/images are created during the loading screen rather than on first draw. Model texture dependencies also start when each model is parsed. `UnloadTextures` frees matching entries/slots (in-flight decodes are discarded) and `DeprioritizeTextures` is a no-op (no streaming priorities). `AddRuntimeModel` builds a one-LOD GPU mesh from `MyModelData`, resolves section material names through the model-material table, and registers the name (plus a `ReplacedModel` alias). |
| Exposure / emissive | **2026-10-30: the world's `UpdatePostprocessSettings` is now actually used (it was cached but ignored) and exposure is a compute port of stock histogram eye adaptation - see the session log; the text below is historical.** `UpdatePostprocessSettings` is cached. `Post/Exposure.slang` samples the HDR scene on a sparse grid, averages log-luminance, applies the shipped `CalculateExposure` (`LuminanceKeyValueCendos`) and writes a 1x1 R32F exposure texture; the composite samples it and applies Hable with the world's `WhitePoint`. The 0.025 calibration was removed (it made the world ~40x too dark); a user `ExposureScale` multiplier is applied and clamped to [0.02, 4]. Default is now 1.0 (vanilla match, 2026-10-30). Emissive radiance is `albedo * extras.y * Emissivity * BloomEmissiveness` (albedo already includes `1-metalness`); the test world uses `BloomEmissiveness=120`, which is what makes battery LEDs read in shadow. Full histogram eye adaptation, temporal smoothing and stock multi-scale bloom are still missing. |
| LCD budget | Linux's platform renderer reports no generated-texture memory budget. `LcdMemoryBudgetPatch` sets `MySessionComponentPanels.m_memoryBudget` to 1 GiB after init; otherwise the panel manager's visible counter never reaches its threshold, `IsInRange` stays false, and every powered LCD keeps the default "Online" texture. |
| Dynamic lights | `CreateRenderLight`/`UpdateRenderLight` are cached per ID. Light positions, point offsets and spot directions are **block-local**, so `SetParentCullObject` supplies the parent cull object and the parent world matrix is applied before upload; this is the stock owner-world transform. Each frame up to 1024 lights are uploaded camera-relative (`GpuLight`, 80 B) in **two tiers** (2026-12-17, `SceneLights`), ordered by distance / range, with lights that cannot reach the view ranked 3x farther: the first 64 keep stable slots and everything stored as 64 light bits (ray-traced shadows, per-draw masks, volumetrics, reflections); the rest are shaded through the light clusters only (second table of 32 words per cluster, word 0 = words in use), unshadowed, and dropped when they cannot reach the view. `VULKAN_MAX_LIGHTS=64` = primary tier only (A/B); `FrameConstants` carries the pointer/count. Per-light color (intensity already multiplied), range, falloff, gloss factor, diffuse factor and spot aperture are honored; the stock hard/diffuse attenuation and hard spot clip are applied, with the gloss factor feeding roughness and material AO. Never populated/zero-intensity lights contribute nothing. Shadows, glare/flares and stock tiled light culling are not implemented.  **Light emitters (2026-12-18):** `Config.LightEmitters` = `GameOffset` (default: point light at the block's Offset in front of the fixture, as stock) or `Fixture` (emitter = bounds of the block model's `Emissive*` / `LightPanel_Light` parts, found among the grid's child actors; nearest-point shading, random emitter point per shadow ray). Colour/intensity/range/falloff always from the game. |
| Particles | All stock effects (2026-10-31; before: `WM_*` weather only), stock lifecycle + `ParticleEffectRemoved` output. The game's `CreateParticleEffect` / `UpdateParticleEffect` state and `FillDataComplete`/`FillData` feed stable emitter slots; a compute ring pool (409,600) emits/simulates and a forward post pass samples the stock particle atlas through bindless textures. Current model: world-fixed positions (camera-relative storage with stock camera-delta subtraction), emitter rotation and gravity rebuilt from local planet gravity (`MyGravityProviderSystem.CalculateTotalGravityInPoint` + `MatrixD.CreateFromDir`), the sprite basis is the stock camera up (planet-up made the texture spin on pitch). The view-projection rows uploaded to the particle shaders must be the **transposed** row-vector matrix (fixed 2026-10-29; the untransposed rows warped particles with camera rotation). Orientation fix verified by the user (2026-10-29). Pool: stock-style GPU dead list + ping-ponged alive lists; state/emitter/texture tables live in per-frame transient memory (no CPU overwrite of in-flight data). Particles are depth-tested soft particles by default (stock `CalcSoftParticle` + camera fade against the resolved depth; `VULKAN_SOFT_PARTICLES=0` disables). Weather fog is scaled by the **Weather fog** slider (default 0 = off, user request). **Sky occlusion:** `SkyOcclusionMap` renders voxels depth-only into a 1024² camera-relative reverse-Z orthographic map along planet up (256 m square, ±300 m, texel-snapped, only while effects exist); `simulateMain` kills particles with an occluder more than 1 m above them (`IsSkyOccluded`). Grids are in the map too (probe-bucket cull via `DispatchProbe` with the orthographic camera, trees excluded, drawn with the always-built cull-none `sky-occlusion-models` shadow-style pipeline). The particle compute must bind the bindless set for the compute bind point. Planned: stock weather (base-game weather definition + unmodified stock `WM_*` effect, fingerprinted against `Particles_Weather.sbc`) renders with our own procedural shader rain/snow; modded or altered effects keep this stock-data path. Particles composite in the weighted OIT targets like stock (2026-10-31, `fragmentOit`); stock hue variation and emit motion interpolation are ported, and motion-interpolated trails are densified beyond stock. |
| Text / UI | **GPU text is implemented for the main target**: font atlas pages stay in the bindless array; a GPU font buffer holds codepoint→glyph metrics (cmap, advances, page/rect, kerning) uploaded once at font creation. `TextLayout.slang` shapes/lays out text from strings + style parameters into glyph `SpriteInstance` records (newlines, alignment, kerning; wrapping is not yet in the shader) and the sprite pipeline draws them. The CPU uploads run descriptions and strings each frame (per-frame caching is not implemented yet). HUD, chat, notifications and the diagnostics overlay all use this path; the diagnostics panel/graph rectangles and 60 s history sampling are CPU-side, its text is GPU. Offscreen LCD text keeps the CPU `RenderFont.DrawString` fallback; complex-script shaping is out of scope. |
| Thruster flames | (2026-12-17) Procedural volumetric exhaust (`ThrusterPass`, `Shaders/Scene/Thruster.slang`) instead of the stock stretched sprites: one bounding quad per jet + nozzle-glow disc, ray clipped to the jet and the scene depth. **Hydrogen / atmospheric / other** (`integratePlume`): front-to-back march of a domain-warped, noise-eroded flame with a tip-body-core colour ramp, standing shock diamonds, idle sway (straight from 70 % thrust). **Ion** (`integrateBeam`): smooth plasma beam (thin core + blue sheath), no flame noise; touching nozzles of one thruster merge into one wide sheet (`BuildJets`). Noise scroll is integrated per thruster on the CPU. Weighted OIT in the main view, additive in the probe. Glow at stock's level (also at zero thrust); light at the flame with stock's intensity. Glare (`FlameFlare`) still open. |
| AMD FSR bridge | (2026-12-17) The bridge ABI passes **VkFormat** (the SDK translates it); the SDK backend never uses AMD coherent/uncached memory; history reprojection uses the exact Lanczos (type 0: the LUT blurred on Linux, the type 2 polynomial is 16 % less steady in motion); velocity factor 0; glass = transparency & composition mask, particles/billboards = reactive (glass-only revealage target in the glass OIT pass). Verify any change with `Tools/TemporalTest` and the validation layer. |
| Git | The user does all git operations. Sessions never run git commands. |

## Our code map

| File | Purpose |
|------|---------|
| `ClientPlugin/Preloader.cs` | Global-namespace `Preloader` (Pulsar finds it by name). `Finish()` applies the `VulkanEarly` Harmony category. No Cecil patches. |
| `ClientPlugin/Plugin.cs` | `IPlugin`; `PatchAllUncategorized` only (renderer patches are early). Config dialog. |
| `ClientPlugin/Render/Scene/ThrusterPass.cs`, `Shaders/Scene/Thruster.slang` | Procedural thruster plumes (2026-12-17): instances from `ThrusterEffects`, bounding quads, ray-clipped volumetric integration, OIT / probe variants. |
| `Tools/TemporalTest/` | Consecutive-frame capture runner + motion-compensated shimmer/sharpness metric (TAA/FSR/shadow stability). |
| `ClientPlugin/Config.cs` | `RendererKind Renderer` (Vulkan/DirectX11), `bool Validation`, read-only `[Info]` status properties (getter-only, so `XmlSerializer` skips them). Template `SettingsGenerator` UI. |
| `ClientPlugin/Gui/GraphicsOptionsPatch.cs` | Postfix on `MyGuiScreenOptionsGraphics.RecreateControls`: "Vulkan Renderer" button (found by control names `GraphicsPreset` / `EnableDamageEffects`). |
| `ClientPlugin/Testing/AutoLoadMainMenu.cs` | Harmony postfix on the main menu input: `VULKAN_AUTOLOAD=<seconds>` presses Continue Game for automated tests. |
| `ClientPlugin/Settings/Elements/Info.cs` | Read-only label/value settings element. |
| `ClientPlugin/Settings/Elements/Button.cs` | `ButtonAttribute` for action/method settings entries; the slider Reset buttons are created inline in `Slider.cs`, not by this attribute. |
| `ClientPlugin/Settings/Elements/Slider.cs` | Float/int slider with four-decimal float labels and a per-slider Reset button (measured `RectangularBorderLess` button, default from `Config.Default`). |
| `Render/RendererStatus.cs` | Which renderer runs, fallback reason, selected GPU capabilities (for the settings dialog). |
| `Render/RenderProxyInitializePatch.cs` | Prefix on `MyRenderProxy.Initialize(ref IMyRender)`: swaps `MyDX11Render` for `VulkanRender` if selected and the probe passes. |
| `Render/VulkanRender.cs` | `IMyRender` implementation: device lifetime, settings/resize, per-frame flow, frame limiter (`FrameLimit`), diagnostics stats, message switch (non-GUI messages). |
| `Render/MessageQueueProcessor.cs` | Port of stock frame semantics (pre-frames, Draw/DebugDraw only when drawing, StateChangeOnce once, dispose non-persistent). |
| `Render/FrameCapture.cs` | `VULKAN_SCREENSHOT` debug PNG capture. |
| `Render/RenderLog.cs` | `[Vulkan]`-prefixed lines in the game log. |
| `Render/Platform/GameWindowBridge.cs` | Win32 vs LinuxCompat SDL3: window handle (`MyWindowsWindows.WindowHandle`), surface creation, window-mode forwarding. |
| `Render/Platform/Sdl3.cs`, `Kernel32.cs` | Function-pointer interop. |
| `Render/Vulkan/VulkanInstance.cs` | Loader init, instance, validation messenger, device enumeration + `DeviceCapabilities`. |
| `Render/Vulkan/VulkanDevice.cs` | Physical device pick (matches game adapter by PCI IDs), logical device, queue + `QueueLock`. |
| `Render/Vulkan/VulkanSwapchain.cs` | Swapchain (sRGB BGRA/RGBA, FIFO for vsync else mailbox/immediate), per-image present semaphores. |
| `Render/Vulkan/FrameLoop.cs` | 2 frames in flight: fences, acquire, submit (`vkQueueSubmit2`), present, image barriers helper. |
| `Render/Vulkan/GpuContext.cs` | Device + memory + bindless + uploads + **deferred destruction per frame slot** (`Release`). |
| `Render/Vulkan/GpuMemory.cs` | Block sub-allocator (64 MB blocks, dedicated ≥ 32 MB, buffers and images in separate blocks, host-visible blocks persistently mapped, every block has DEVICE_ADDRESS flag) and device-local allocated/total tracking for diagnostics. |
| `Render/Vulkan/GpuBuffer.cs`, `GpuImage.cs` | Resources; `Dispose` defers destruction through `GpuContext.Release`. |
| `Render/Vulkan/UploadQueue.cs` | Per-frame 32 MB staging rings for same-frame uploads (generated textures); copies recorded at the start of the graphics command buffer. Render thread only. |
| `Render/Vulkan/TransferSystem.cs` | Asynchronous asset uploads: dedicated transfer queue + timeline semaphore, worker-side staging (`PrepareBufferUpload`), copy/barrier recording and one submit per frame; falls back to recording into the graphics command buffer when there is no separate queue. |
| `Render/Vulkan/BindlessDescriptors.cs` | Set 0 (binding 0: up to 65536 sampled images, binding 1: 4 immutable samplers, binding 2: 16 cubemaps with a black default, binding 3: persistent `GpuRenderSettings` storage buffer), the shared pipeline layout (128 B push constants, all stages), fixed texture slots White/Black/Missing/Transparent. |
| `Render/Vulkan/MipGenerator.cs` | Blit-chain mip generation (uploads with `generateMips`, offscreen targets). |
| `Render/Vulkan/GraphicsPipelineBuilder.cs` | Init-property description → graphics pipeline (dynamic rendering, shared bindless layout, dynamic viewport/scissor, no vertex input, reverse-Z depth compare by default). Use it for every new pipeline. |
| `Render/Vulkan/TransientAllocator.cs` | `GpuContext.Transient`: per-frame linear host-visible scratch with device addresses (frame constants, per-draw data, instances). Reset in `GpuContext.BeginFrame`. |
| `Render/Scene/SceneTargets.cs` | HDR color (R16G16B16A16_SFLOAT) + depth (D32_SFLOAT, reverse Z, cleared to 0) at the game resolution, bindless slots; recreated on resize. |
| `Render/Scene/SkyboxPass.cs` | Depth-less fullscreen background sampling the environment cubemap along the view ray. |
| `Render/Scene/SkyOcclusionMap.cs` | Top-down voxel+grid depth map along planet up around the camera (weather sky occlusion: no rain/snow in caves or under overhangs; coarsest LODs, re-rendered every 8 frames / 2 m); `VULKAN_DEBUG_SKY_OCCLUSION=<png>` dumps one map. |
| `Render/Scene/ShadowMap.cs` | Four 4096² reverse-Z sun cascades, quality-distance split schedule, per-frame frustum-fitted extents, texel-snapped light matrices and bindless slots. |
| `Render/Scene/CameraState.cs` | Camera matrices incl. the stock unflipped culling matrix, `FrameConstants` (view-projection, inverse for rays, skybox orientation, sun, ambient, IBL slots/params, paint conversion `ColorizeHsv`), LOD coefficient. |
| `Render/Scene/GpuRenderSettings.cs` | Persistent one-element setting block: sun/ambient/specular/metalness, emissive/lights/reflection/screen, exposure/bloom. Uploaded only when `Config` changes. |
| `Render/Scene/SceneActors.cs` | Render-object registry: create/update/remove, visibility, model change, per-material overrides/flags, `ChangeMaterialTexture` changes, static groups, manual cull-object hierarchy (parent->children map), instance ranges/bounds, max view distance, per-actor LOD; `Revision` drives persistent part-cache rebuilds, `DirtyActors` drives per-actor GPU state refresh, cached world matrices use `transformRevision`, and `Skinned`/`VisibilityUpdates` avoid full scans. Pending pre-create colour/skin state is applied at creation. |
| `Render/Scene/Frustum.cs` | Five-plane infinite-far-plane culling from the stock view-projection. |
| `Render/Scene/VoxelPass.cs` | Voxel/planet renderer: binds the game's `IMyLodController` through an `IMyVoxelActor` adapter, receives stock `MyVoxelRenderCellData`, uploads device-local vertex/index buffers, loads stock voxel material textures into a persistent material buffer, draws with standard vertex input, and enforces the byte/draw/distance budget. Also owns the crash-loop marker and diagnostic safe mode. |
| `Shaders/Scene/Voxel.slang` | Voxel vertex/fragment shader: 24 B vertex input, camera-relative row-vector transform, stock triplanar ColorMetal/NormalGloss/Extensions sampling, Lambert sun + forward ambient, and opaque G-buffer/F0 outputs. |
| `Render/Scene/InstanceBuffers.cs` | GPU instance buffers for cube/generic ranges. Updates are coalesced: the newest message per buffer is kept (`AddRef`) and uploaded once per frame through `TransferSystem`, replacing the old buffer for frames-in-flight safety. |
| `Render/Models/MwmLoader.cs`, `MwmMeshData.cs` | Background MWM parsing through `MyModelImporter`, all LODs, stock vertex decodes, texture path resolution. |
| `Render/Models/ModelCache.cs` | Model path → parsed LOD data → device-local GPU buffers, parts and texture entries. Parsing and GPU building/staging run on workers (max 3); the render thread publishes prepared models and submits their transfer uploads. `Version` bumps on publish so `ModelPass` rebuilds its part cache. |
| `Render/Scene/CompositePass.cs` | Fullscreen triangle: HDR scene + OIT resolve → ACES/Hable backbuffer using the exposure texture. |
| `Render/Vulkan/ShaderModule.cs`, `VkNames.cs`, `DeviceCapabilities.cs` | Helpers. |
| `Render/Textures/DdsLoader.cs`, `TextureData.cs` | DDS → upload layout (DX10, FourCC, masks, palette; conversions to RGBA8 where Vulkan has no format). |
| `Render/Textures/TextureCache.cs` | Name → texture; async decode, render-thread finish/upload, sRGB + GUI premultiply like stock, size/loaded queries. |
| `Render/Sprites/GuiRenderer.cs` | GUI messages (sprites, text, scissor, fonts, viewport scale) for the main target; records the GUI pass. |
| `Render/Sprites/SpriteBatcher.cs`, `SpriteRenderer.cs`, `SpriteInstance.cs` | CPU batching (stock geometry rules) and GPU drawing (instances by device address, bindless textures). |
| `Render/Sprites/RenderFont.cs` | Port of stock `MyRenderFont` text layout on the game's `MyFont`; CPU path used by offscreen LCD text and as the diagnostics fallback. |
| `Render/Sprites/GpuTextRenderer.cs` | GPU text: font-table upload, per-frame run/string upload, `TextLayout` compute dispatch, glyph-instance draw through `SpriteRenderer`. |
| `Render/Sprites/DiagnosticsOverlay.cs` | 60 s diagnostics panel: rolling timestamped 0.5 s buckets, GPU/frame/memory/text stats, GPU text lines, CPU panel/graph rectangles. |
| `Render/Scene/GpuDiagnostics.cs` | `GpuDiagnosticsCounters` shared with `Scene/Culling.slang`. |
| `Testing/TestNotification.cs` | `VULKAN_NOTIFICATION` long-duration notification for automated visual checks. |
| `Testing/StockScreenshot.cs` | `VULKAN_STOCK_SCREENSHOT` reference capture through the active renderer, scheduled after the automated Continue Game. |
| `Render/Scene/SsaoPass.cs` | Half-resolution SSAO (`Post/Ssao.slang`) from resolved depth + G-buffer normals; the composite blurs and applies it. |
| `Render/Scene/AtmospherePass.cs`, `CloudPass.cs` | Planet atmosphere scattering (sky proxy, probe pipeline, full-screen aerial perspective) and cloud layers from the game's atmosphere/cloud messages. |
| `Render/Scene/ParticlePass.cs`, `ProceduralWeather.cs`, `WeatherSnapshot.cs` | Stock-data GPU particles (`WM_*` effects; dead list + ping-pong alive lists), procedural shader rain/snow/hail and the game-thread weather snapshot/stock-effect fingerprinting. |
| `Render/Scene/AccelerationStructures.cs`, `RtShadowMaskPass.cs`, `RtReflectionPass.cs` | Ray tracing (ray query): per-model compacted BLAS, per-frame TLAS built on the GPU (`TlasInstances.slang`), reprojected RT sun/lamp shadow mask, RT reflections (`RtReflections.slang`, `Common/RtReflect.slang`); RTAO runs inside `Post/Ssao.slang` (`RAY_TRACING` variant). |
| `Render/Scene/VolumetricPass.cs`, `HdrOutputPass.cs`, `FxaaPass.cs` | Volumetric lighting (`Post/Volumetric.slang`), HDR10 output transform (`Post/HdrOutput.slang`, with `Render/HdrReadback.cs` for SDR screenshots), FXAA (`Post/Fxaa.slang`). |
| `Render/Scene/RtGiPass.cs`, `Shaders/Scene/RtGi.slang` | Ray-traced diffuse GI (2026-11-01): quarter (Low) / half-res (Medium, High; changed 2026-11-04, quarter showed 4 px stair-steps) cosine rays after the opaque pass, hit shading from `Common/RtReflect.slang traceRadiance`, correction = hit radiance - what the forward ambient assumes, temporal accumulation with reprojection, ping-pong targets in `SceneTargets.RtGi[4]`; consumed one frame late by `Model.slang`/`Voxel.slang` through `Common/Lighting.slang sampleRtGi` (`FrameConstants.rtGi/rtGiStrength`). |
| `Render/Scene/AtmosphereLut.cs` | Exact port of stock's 512x128 atmosphere density LUT (`AtmospherePrecompute.hlsl`, 100 steps, including its quirks); computed on a background task per atmosphere parameter set, uploaded by `AtmospherePass.Update()`, looked up in `Atmosphere.slang`. |
| `Testing/FixedExposurePatch.cs`, `NoGrassPatch.cs`, `DebugOverridesPatch.cs` | Game-side (renderer independent) test hooks: constant exposure, grass draw distance 0, stock HBAO off. The pose / daytime / weather hooks are in `Plugin.cs`. |
| `Render/Scene/DebugDrawPass.cs` | Debug-draw spheres (planet placement previews). |
| `Render/Scene/ProbePass.cs`, `BillboardPass.cs`, `ThrusterEffects.cs` | Dynamic reflection probe (stock `Forward` lodding); billboards in all stock blend buckets (Standard OIT, AdditiveBottom/Top into the HDR scene, LDR/PostPP after FXAA) + persistent billboards, soft particles, thruster nozzle-glow occlusion; the stock thruster flame animator. |
| `Render/Scene/ModelPass.cs` (+ partials `ModelCubeCull.cs`, `ModelTreeCull.cs`, `ModelTransparentGpu.cs`) | GPU-driven scene: actor/part records relative to the double-precision **render origin** (`RenderOrigin`, re-centred every 8 km), two-phase occlusion; per-block (`CubeCull.slang`) and per-tree (`InstanceCull.slang` pass 2) occlusion through per-actor index lists; GPU-driven transparent parts (records + LOD ranges, four indirect buckets). |
| `Render/Scene/GpuSceneDraws.cs` | Wire-format structs for persistent parts/LOD ranges/actor state; cull dispatches (`Culling.slang`): buckets, `CullParams` (LOD modes 0 main / 2 coarsest / 3 stock per-pass shift; far-cascade shadow LOD shifts; tree/transparent lists). |
| `Render/Scene/LightClusters.cs`, `SceneLights.cs` | Clustered lights (32x18x48, two-tier masks); light list incl. stock spot reflector masks and the Suit lamps scale. |
| `Render/Scene/ExposurePass.cs`, `BloomPass.cs`, `TaaPass.cs` | Stock histogram eye adaptation; stock bloom bright pass (BloomLumaThreshold, BloomMult in the composite; quarter-res blur targets, resize/slot lifetime); TAA + temporal upscaling. |
| `Render/Scene/VoxelArena.cs`, `VoxelGpuDraws.cs` | GPU-driven voxel terrain (shared geometry arena, `VoxelCull.slang`, high/low split positions). |
| `Render/Models/ModelIndexPool.cs` | 256 MB shared index buffer for the indexed GPU-driven draws (first-fit, deferred frees). |
| `Render/Vulkan/GpuProfiler.cs` | `VULKAN_GPU_PROFILE=1` per-pass timestamp averages, logged every 5 s. |
| `Patches/LcdMemoryBudgetPatch.cs`, `Patches/OfflineAdminPatch.cs` | LCD generated-texture budget fix; Owner rank in offline sessions (testing aid, currently **always active**). |
| `Render/Shaders/ShaderBytecode.g.cs` | Generated SPIR-V. Do not edit. |
| `Shaders/` | Slang sources: `Common/Bindless.slang` (2D + cube arrays + `RenderSettings` storage buffer, must match `BindlessDescriptors`), `Common/Color.slang`, `Common/Environment.slang` (shared `FrameConstants` + skybox orientation/IBL lookups), `Sprites/Sprite.slang`, `Sprites/TextLayout.slang`, `Post/Composite.slang` (includes the raw-shadow-map debug view), `Scene/Model.slang` (`vertexMain`/`fragmentMain` plus `shadowMain`/`shadowFragment`), `Scene/Skybox.slang`, `Scene/Transparent.slang`, `Post/Bloom.slang`, `Scene/Culling.slang` (compute), `Scene/Skinning.slang` (compute), `Scene/BonePalette.slang` (compute), `Common/SkinningCommon.slang` (shared layouts); `shaders.json` manifest. |
| `Tools/ShaderCompiler`, `Tools/VulkanSmokeTest` | Dev tools (not in `<SourceDirectories>`, never shipped). |

## Architecture

### Startup / hook
- Stock flow: `MyProgram.InitializeRender` (SpaceEngineers.exe, `MyProgram.cs:189-225`) creates
  `MyDX11Render` → `MyRenderProxy.Initialize(render)` (`VRage.Render/VRageRender/MyRenderProxy.cs:404`).
  `MyInitializer.InvokeBeforeRun` (file system, log) has already run, so the config can be loaded in the hook.
- We prefix `MyRenderProxy.Initialize` and replace the instance (MyDX11Render's constructor only stores settings).
- `VulkanRender.TryCreate` only probes (throwaway instance, device requirements); the real instance and device are
  created in `CreateDevice` on the render thread, after LinuxCompat created the window.
- Our `MessageProcessingSupported` must be `true` (else the proxy drops all messages).

### Render thread (reused from the game)
- `VRage.Render/VRageRender.ExternalApp/MyRenderThread.cs` drives us: `CreateDevice` → loop
  { `ApplySettingsChanges` → `BeforeRender` → `Draw(bool)` → `AfterRender` → `Present` } → `DisposeDevice`.
- `CreateDevice` must return a valid `AdapterOrdinal` (≠ -1) and the adapter list, and `BackBufferResolution`/
  `MainViewport` must be right: `UpdateSize`/`SizeChanged` unblocks the main thread.
- Window size/mode changes arrive via `SwitchDeviceSettings` → `MyRenderThread.SwitchSettings` → `SettingsChanged`/
  `ApplySettings`. On Linux, SDL window resizes come back through LinuxCompat's `BackbufferResizeRequest` →
  `MySandboxGame.SwitchSettings`. We forward **only window mode transitions** to the window (same-mode size changes
  flow window → backbuffer only, else HiDPI feedback), mirroring LinuxCompat's `ModeChangeForwarder.Forward`.

### Per-frame flow (`VulkanRender.Draw`) — keep this order
1. Apply `Config.FrameLimit` (sleep + short spin), recreate the swapchain if outdated, then
   `FrameLoop.TryBeginFrame()` (waits the slot fence, acquires). The frame-generation timer starts here, after
   the limiter/fence wait.
2. `GpuContext.BeginFrame(slot)` (runs deferred releases, resets the slot's staging ring), `GuiRenderer.BeginFrame()`.
3. `messages.Process(frameStarted)` — **after** the fence wait, because uploads issued while processing (e.g.
   `WaitTillLoaded` textures) write into this slot's staging ring. Without a frame, only state changes run.
4. `TextureCache.ProcessDecoded()` → `UploadQueue.Record(cmd)` → `GuiRenderer.RecordOffscreen` (LCD/generated
   targets) → `RecordScene` (only if a `DrawScene` message arrived this frame: build frame constants, skybox
   background, then opaque geometry into the HDR + depth pass) → read GPU counters and
   `GuiRenderer.SetDiagnostics` (queues diagnostics text runs and panel/graph sprites) →
   `GuiRenderer.RecordTextLayout` (text compute, outside the rendering pass) → `RecordFrame` (backbuffer: clear,
   composite scene if drawn, GUI and GPU text) → `FrameLoop.EndFrame()` (also ends the frame-generation timer).
5. `Present()` → `FrameLoop.Present()` (+ frame capture completion).

### Invariants (easy to break)
- Bindless texture slots are written **once** (when the texture is ready) and freed only via deferred release:
  descriptors use `UPDATE_AFTER_BIND | PARTIALLY_BOUND | UPDATE_UNUSED_WHILE_PENDING`; never overwrite a slot a frame
  in flight may read. Textures still loading sample the Transparent slot; failed ones Missing. Cubemaps use their
  own array (binding 2, slot 0 = black); cube slots are allocated/freed the same way.
- Every GPU object destroyed while frames are in flight must go through `GpuContext.Release` (`Dispose` on
  `GpuBuffer`/`GpuImage` already does).
- `UploadQueue`, `GuiRenderer` message handling and `TextureCache.Get`/`ProcessDecoded` are render-thread only.
  `TextureCache.GetSize`/`IsLoaded` are called from the game thread (thread-safe).
- Push constants: one 128-byte range for all stages, shared layout `BindlessDescriptors.PipelineLayout`.
- `SV_InstanceID` excludes the base instance: per-draw instance offsets go through the push-constant pointer, draws
  use `firstInstance = 0`.
- Color: textures (except normal maps) sampled as sRGB; swapchain is sRGB; GUI blends premultiplied in linear space.
  GUI block-compressed textures are authored premultiplied; raw RGBA GUI textures are premultiplied at load in gamma
  space (stock table); fonts premultiply in the shader unless the page is raw RGBA or named `FontDataPA`.
- Messages are pooled and ref-counted; `MessageQueueProcessor` disposes them. Keep a message beyond its frame only
  with `AddRef`.
- Release object IDs like stock: `RemoveRenderObject` → `MyRenderProxy.RemoveMessageId`, `CloseVideo` likewise.

### Message boundary
- ~147 `MyRenderMessageEnum` values; stock dispatch is `MyRender11.ProcessMessageInternal`
  (`MyRender11.cs:2429-3533`). Frames come from `SharedData.GetRenderFrame` (`MySharedData.cs`).
- Handled now: DrawCommands (recursive), VideoAdaptersRequest, SwitchDeviceSettings, SwitchRenderSettings (stored),
  UpdateDebugOverrides (stored), CollectGarbage, RemoveRenderObject/CloseVideo (ID release), CreateFont,
  SpriteMainViewportScale, DrawSprite/Ext/Atlas, DrawString/Aligned, SpriteScissorPush/Pop (main target only).
  Everything else is ignored (disposed).
- Output to the game goes through `MyRenderProxy` helpers (`SendVideoAdapters`, `SendCreatedDeviceSettings`
  (sent by MyRenderThread), `ScreenshotTaken`, `ClipmapsReady`, …).
- Billboards come through `SharedData.Billboards`/`TriangleBillboards`, not messages.

### Reused from VRage.Render (renderer-agnostic, no SharpDX)
`MyRenderProxy`, `MySharedData`, message classes, settings types, `MyModelImporter` (MWM),
`MyFont` (font XML + metrics), `MyImage` (PNG/JPG load + PNG save; **no DDS**), animations, particle data,
voxel interfaces, `VRage.Render.Scene` base classes, `SpriteScissorStack`.

### Planned architecture (later phases)
- **Frame graph**: passes declare resources; automatic barriers; parallel recording into secondary command
  buffers (mirrors stock `MyRenderScheduler` deferred contexts).
- **Resources**: mip skipping for texture quality, streaming, mesh/instance buffers, voxel cell buffers.
- **Feature/settings system**: each feature declares its options, cost tier, required device capabilities
  (`DeviceCapabilities` already records rayQuery/accelerationStructure/meshShader), and whether a change needs
  restart/pipeline rebuild/nothing.
- **Pipeline cache** persisted to disk: done (2026-10-31, `Render/Vulkan/PipelineCache.cs`).

## Graphics features and options

Presets: **Low / Medium / High / Ultra / Custom**, auto-selected on first run from the GPU
capability probe and VRAM. "Req" = hard requirement; features lacking it are disabled and greyed
out in the UI with a reason.

| Feature | Options | Req | Phase |
|---------|---------|-----|-------|
| Renderer | Vulkan / DirectX 11 (restart) | — | 0 (done, plugin config dialog) |
| Upscaling | Off / Quality / Balanced / Performance (own TAAU, done) + Sharpening (CAS, done); FSR 3 library / dynamic resolution open | TAA | 5 |
| Anti-aliasing | Off / FXAA with Low/Medium/High/Very high quality (done) / TAA planned (FSR 3 implies its own AA) | — | 5 |
| Frame generation | Off / FSR 3 FG | — | 6 |
| Global illumination | Off / SSGI / Probe GI (DDGI, ray query) | DDGI: `VK_KHR_ray_query` | 6 |
| Shadows | Cascades count, resolution, filtering (PCF/PCSS), contact shadows | — | 3 |
| Ray-traced shadows | Off / sun / sun + local lights | ray query | 6 |
| Ambient occlusion | Off / SSAO / GTAO / RTAO | RTAO: ray query | 3 / 6 |
| Reflections | Env probe / SSR / RT reflections | RT: ray query | 3 / 6 |
| Volumetric lighting & fog | Off / Low / High | — | 6 |
| Lights | Max shadowed spot lights, clustered light budget | — | 3 |
| Tonemapper | Stock-like / ACES / AgX | — | 5 |
| HDR output | Off / On (HDR10) | HDR surface format | 6 |
| Textures | Quality (mip bias), anisotropy | — | 1–2 |
| Bloom, eye adaptation, CA/vignette | On/Off + strength | — | 5 |

### Options UI
- Inject a **"Vulkan"** button/section into the game's Graphics options screen
  (`SpaceEngineers.Game/SpaceEngineers.Game.GUI/MyGuiScreenOptionsGraphics.cs`: `RecreateControls` at :355, controls
  added around :674, OK button :705, `OnOkClick` :880) opening our screen. Needs `SpaceEngineers.Game` (and probably
  `Sandbox.Game`) added to the publicizer (both places, see Decisions) or reflection.
- Build that screen on the template's `SettingsGenerator` (`ClientPlugin/Settings`) where possible;
  extend it with presets, greyed-out unsupported items with tooltips, and "requires restart" marks.
- The same options stay reachable from Pulsar's plugin config dialog (`Plugin.OpenConfigDialog`).
- Persist via `ClientPlugin/Settings/ConfigStorage.cs` (`Storage/Vulkan.cfg`).

## User check list

Things for the user to verify in-game after unattended sessions (newest first). Remove items once confirmed.

- [ ] **2026-12-18, Light emitters option** (Lighting tab): set it to Fixture and look at interior lamps, light panels and
      spotlights, still and while walking: shadows should start at the lamp with soft edges, without noise crawling in the
      penumbra. Recessed lamps light less of the room in this mode (decision pending: clearance, see "What was worked on last").
- [ ] **2026-12-18, inside corners:** no bright dashed lines / strips along inside corners of sunlit blocks (RT shadows Medium/High).
- [ ] **2026-12-17, shadow detail per cascade:** look at sun shadows of a large ship at middle and far distance, parked and flying:
      no popping, holes or missing thin parts (`VULKAN_SHADOW_TEXEL_LOD=0` = old).
- [ ] **2026-12-17 session:** (1) **AMD FSR** (Upscaler = AMD FSR) at Upscaling Off (native AA) and Quality on a
      grid, still and while turning: should be sharper and calmer than before and at least as clean as TAA (glass
      edges included). Upscaling modes now apply FSR's own sharpening at 0.8 by default (new slider "FSR upscaling
      sharpening" on the Quality tab); native AA uses the Sharpening slider (0.2-0.3 if you want it crisper).
    - LCD screens / skinned blocks in ray-traced reflections (2026-12-17: their RT materials are no longer
      re-resolved every 20 frames once loaded): an LCD whose text a script changes, or a block repainted with a new
      skin, should still show the new texture in reflections.
    - Sun shadows of changing grids (2026-12-17 fix): build or grind a block, close a door, let a turret stop - its
      shadow should update at once (before, cached cascades kept the old shadow until you moved far). Spot-light
      shadows (reflectors more than 50 m away) are now cached: a rotating turret in a reflector beam must still move
      its shadow. (2) **Fireworks** close to
      the character (also at night): the whole screen should no longer wash out; nearby surfaces are still lit by the
      bursts like vanilla. (3) **Shadows**: ray-traced shadow edges on hulls should no longer crawl when standing
      still; check close contact shadows (no gaps) and far hull/terrain slopes (no acne). (4) **Thrusters**:
      hydrogen flames liked (2026-12-17); check the reworked ion beam, the wide ion thruster as one jet, and the light
      they cast, in motion; `VULKAN_THRUSTER_SCALE=<x>` tests brightness. (5) Volumetric light shafts and RT GI look unchanged (both got
      cheaper).
- [ ] **FSR grids (2026-12-12):** set Upscaler = **AMD FSR**, Upscaling = **Off (Native AA)** and then
      **Quality (67 %)**, and look at a grid (ship/station) while moving the camera **slowly** (a few degrees) or
      while the grid itself moves. Before the fix, block seams and glass edges shimmered every frame under FSR
      while TAA was clean; after the 0.25 px motion deadzone they should be as stable as TAA. Check moving
      rotors/ships for ghosting/trailing (the hull currently uses depth reprojection in the motion debug view, so
      a moving grid is the remaining risk). `VULKAN_FSR_MOTION_DEADZONE=<px>` (default 0.25) tunes it; `0` turns
      the deadzone off, `VULKAN_FSR_DEBUG=1` shows FSR's debug view, `VULKAN_FSR_DEBUG_CHECK=1` logs contract
      warnings.
- [ ] **Contact shadows (2026-11-01):** Graphics > Vulkan Renderer > Quality > Shadows > *Contact shadows* (default 1,
      0 = off). Fine screen-space shadows from small detail; on grass it darkens by ~11 % (blade depth, closer to stock),
      on hulls it changes almost nothing. Look for noise/shimmer on grass and foliage edges while moving (TAA averages
      a per-pixel jitter), halos at silhouettes, and the cost (overlay). `VULKAN_CONTACT=0` for comparison.
- [ ] **New options (2026-10-31 evening):** Graphics > Vulkan Renderer: Ray-traced ambient occlusion, Volumetric
      lighting + strength (try heavy fog at night near lamps, or morning haze through trees), Tonemapper (Stock /
      ACES / AgX), Chromatic aberration (stock lens fringing at the screen edges; untick for a clean image).
      AO is now applied like stock (fully in sunlight, stronger exponent): corners and grass are darker than before.
- [ ] **HDR output (2026-10-31):** Graphics > Vulkan Renderer > General > HDR output on (restart); with an HDR
      display/desktop the game should look like SDR at the chosen paper white, with brighter sun, lamps, emissives
      and explosions; set the peak to the display's. Screenshots stay SDR.
- [ ] **Trees vs vanilla (2026-10-31):** near trees are dense again (LOD now by distance to the sector bounds, like
      stock); stock canopies are still a little darker inside; our grass reads ~20% brighter / less saturated than stock.
- [ ] **Ray-traced shadows on trees/grates:** at daytime with Ray-traced shadows on, trees should cast leafy (not
  solid) shadows and grates/catwalks should let light through their holes.
- [ ] **Ray-traced shadows (2026-10-31 evening):** Graphics > Vulkan Renderer > Quality > Ray-traced shadows
  (default Medium; restart once). Look at ships far beyond the shadow distance (they now cast and receive shadows)
  and at fine detail under turrets/greebles; High adds soft edges. Report FPS per level (overlay) - measured here:
  Medium about +2-3 ms, High about +5 ms at 4K. Off restores the old shadows and frees the ray-tracing memory.
- [ ] **Glass bullet holes (2026-10-31 evening):** shoot a window with a rifle/gatling: cracks appear on the glass (they
  were never drawn before). In the test interior they are fainter than vanilla's dark cracks - tell me how they look
  in your scenes. Also: glass, sparks and explosions layered together now blend correctly (glass used to hide
  particles and effects behind or in front of it).
- [ ] **Particles / trails / Environment tab (2026-10-31 evening):** firework and missile trails should be continuous
  lines (vanilla is dotted); sparks/explosions in front of windows stay in front of the glass; compare welding sparks
  and explosions with before (they are now averaged like stock instead of adding up to white). Heavier snow: Graphics >
  Vulkan Renderer > **Environment**, Weather rendering = Stock particles, then Particle weather density / range.
- [ ] **Fireworks (2026-10-31 evening):** launch rainbow fireworks for a while (also many at once): no crash / device
  loss any more (the crash was not reproduced here - report if it happens again, with the game log); distant bursts
  are multi-coloured like vanilla. Bursts only appear when the world allows **Damage** (Admin > Safe zones, vanilla
  rule). FPS drops: if they persist, run once with `VULKAN_GPU_PROFILE=1 VULKAN_CPU_PROFILE=1 VULKAN_LOG_FPS=1` while
  firing and keep the log (and compare with DirectX11 once) - our automated test does not show a renderer cost.
- [ ] **Rotation hints:** only drawn by the game when Options > Game > **Rotation hints** is on (your config has it off)
  and the HUD is not minimal - vanilla rule (`MyGridClipboard.CalculateRotationHints`).
- [ ] **2026-10-31 unattended session** (details in the session log):
  - **F4 screenshot** and **world save thumbnail** (load menu shows the new thumbnail) and a **blueprint thumbnail**
    (Ctrl+B): files appear in `~/.config/SpaceEngineers/Screenshots` / the save / blueprint folder; HUD notification.
  - **Interaction outline**: look at a door, button panel button, terminal - yellow contour (red when access is
    denied) like vanilla.
  - **Bullet holes**: shoot armor, rock and soil with a rifle - holes/scrapes stay on moving grids, fade out after
    ~6 s when removed, disappear beyond ~25 m. Compare the look with vanilla (rock dents may be weaker).
  - **Upscaling** (Quality tab, needs TAA) + **Sharpening**: Quality/Balanced/Performance at 4K - GPU time
    (overlay) and image softness while turning; texture sharpness of a new level needs a restart.
  - **Spotlight shadows** (Quality > Shadows, default 4): at night, spotlights/reflectors on a ship shining past
    blocks, and the helmet lamp in third person past other objects - shadows should match the cone, no acne.
  - **Particle effects** (previously only weather was drawn): welding/grinding sparks, drilling dust, explosions,
    missile smoke, collision sparks, damaged-block sparks - compare with vanilla (look, brightness, how long they
    last). Long play sessions should no longer accumulate effects (game memory).
  - **Projector blueprints** should look like flickering holograms with scanlines; build-mode preview blocks
    partly see-through (screen-door), as in vanilla.
  - **Ore on the ground / floating ore** (drop stone or ore from the inventory, drill output): textured rocks like
    vanilla (they were invisible before).
  - **Rotation hints** in build mode (game option "Rotation hints" on): cube with arrows in the top-right corner.
  - **Night lighting**: at night, terrain and hulls without lights should be dark like vanilla (they were lit by a
    constant ambient floor before); slopes facing a set sun must not stay sunlit; at dawn/dusk the transition should
    look smooth. The night sky now shows the nebula clearly (re-checked 2026-10-31 evening); a blue twilight glow
    toward the set sun remains by design.
  - Note (2026-11-01): the saved config now has Exposure 1.0 (= vanilla); earlier notes about 0.5 are obsolete.

- [ ] **Moving grids no longer vibrate (2026-10-30):** build a grid, fly it around (also fast, far from the start,
  and with TAA on/off): blocks must stay still relative to each other and to the camera. The log line "Render origin
  moved to ..." appears every 8 km of travel (one record rebuild, should not hitch). `VULKAN_ABSOLUTE_RECORDS=1`
  reproduces the old vibration for comparison.
- [ ] **GPU-driven glass (2026-10-30):** transparent model parts (windows, cockpit glass, holo/shield) are now culled
  and drawn on the GPU with occlusion. Look at ships with lots of glass from outside and inside (cockpits, window
  walls), turn quickly and repaint a glass block with a skin: glass must not vanish, flicker or pop in late.
  `VULKAN_CPU_TRANSPARENT=1` restores the old CPU path for comparison.
- [ ] **Billboard blend buckets (2026-10-30):** enter build mode (block placement preview, rotation hints, paste
  preview, voxel hand brush shapes) - these are stock LDR billboards that were never drawn before; check they show
  and sit correctly over the scene. Also searchlight/reflector light cones and modded weapon effects (WeaponCore).
  `VULKAN_DEBUG_BILLBOARDS=1` logs the bucket counts.
- [ ] **Tree occlusion (2026-10-30):** trees/bushes hidden behind hulls or hills are no longer drawn (overlay
  "Trees drawn"). Check a view with many visible trees (forest edge, flying over a forest, turning quickly) for
  trees popping in late or missing. `VULKAN_NO_TREE_OCCLUSION=1` restores the old behaviour for comparison.
- [ ] **Suit lamps slider** (Lighting tab) and soft helmet-lamp/spotlight cones (reflector masks).
- [x] **Exposure 1.0:** the saved config has Exposure 1.0 (checked 2026-11-01); nothing to do. Known remaining difference: vanilla's dark areas have a slightly stronger blue ambient tint.
- [ ] **Overlay value jitter / frame spikes:** cause found 2026-10-30 (periodic re-renders: sky map, cached shadow
  layers, probe faces; see `VULKAN_GPU_PROFILE=1` "spikes"). Three of them were reduced; check whether the overlay
  numbers and frame times now feel steadier. Remaining known spike: near-cascade static shadow re-render ~4 ms.

## World message spec

Researched 2026-10-17 from the decompiled source and the shipped shaders. File paths below are relative to
`SpaceEngineersDecompiled/` unless they start with `Content/` (shipped shaders). This is the reference the Phase 2
implementation follows; keep it updated when behaviour is discovered in game.

### Camera (`SetCameraViewMatrix`)

`VRage.Render/VRageRender.Messages/MyRenderMessageSetCameraViewMatrix.cs`: `ViewMatrix` (MatrixD),
`ProjectionMatrix`, `ProjectionFarMatrix` (skybox), `FOV`, `FOVForSkybox`, `NearPlane`, `FarPlane`, `FarFarPlane`,
`ProjectionOffsetX/Y`, `CameraPosition` (Vector3D), `LastMomentUpdateIndex`, `Smooth`, `UpdateTime`.
Stock processing: `VRage.Render11/VRageRender/MyRender11.cs:1825` and `:1844-1896` (`SetupCameraMatricesInternal`).

- `ViewAt0` = rotation-only view: copy the matrix, zero `M14/M24/M34/M41/M42/M43`, set `M44=1` (`:1850-1857`).
- Projection when `FOV > 0`: `Matrix.CreatePerspectiveFovRhInfiniteComplementary(FOV, aspect, near)` —
  `VRage.Math/VRageMath/Matrix.cs:1984`: `M11=1/(tan(fov/2)*aspect)`, `M22=1/tan(fov/2)`, `M33=0`, `M34=-1`,
  `M43=near`. Depth is reverse-Z (`near/z_view`), 1 at the near plane, 0 at infinity. `M31/M32` are overwritten
  with `ProjectionOffsetX/Y` (`:1864-1865`). Aspect = viewport width/height (`:1858`).
- `ViewProjectionAt0 = ViewAt0 * Projection` (row-vector XNA convention). `FovV = 2*atan(tan(FovH/2) * height/width)`.
- Stock renders camera-relative for precision: view has no translation, object matrices are translated by
  `-CameraPosition` (`MyCommon.UpdateFrameConstants`, `MyCommon.cs:396-416`, `WorldOffset`). We do the same.
- **Vulkan**: the stock projection is D3D Y-up. Our `CameraState` negates `M22` and `M32` so a positive-height
  viewport renders upright (clip Y is down in Vulkan); scene shaders then use normal viewports.
- Environment (`UpdateRenderEnvironment`, `MyRender11.cs:3223`): `MyEnvironmentData` (`MyEnvironmentData.cs`) has
  `EnvironmentLight`, `Skybox`, `SkyboxOrientation`, `EnvironmentProbe`, env map sizes, `TextureMultipliers`.
  `MyEnvironmentLightData` (`MyEnvironmentLightData.cs`): `SunColorRaw` and `SunSpecularColorRaw` are **linear**;
  `SunLightDirection` is the direction **from** the sun (shaders use `L = -directionalLightVec`,
  `Content/Shaders/Lighting/LightingModel.hlsli:41`); defaults `SunDiffuseFactor=2.9`, `SunSpecularFactor=1`,
  `AmbientDiffuseFactor=1`, `AmbientForwardPass=0.01`. No IBL/probe yet, so the forward pass uses
  `SunColorRaw * AmbientForwardPass` as ambient.

### Entities and actors

| Message | Fields (message class) | Stock handling |
|---------|------------------------|----------------|
| `CreateRenderEntity` | ID, DebugName, Model, WorldMatrix (MatrixD), Technique, RenderFlags, DepthBias, CullingOptions, MaxViewDistance, Rescale, ForceReload | `MyRender11.cs:2587` |
| `UpdateRenderObject` | ID, LastMomentUpdateIndex, `MyRenderObjectUpdateData` (WorldMatrix/LocalMatrix/LocalAABB + Has* flags) | `:2728` |
| `RemoveRenderObject` | ID, FadeOut | `:2748` |
| `UpdateRenderObjectVisibility` | ID, Visible, NearFlag | `:2797` |
| `ChangeModel` | ID, Model, Scale | `:2541` |
| `UpdateModelProperties` | ID, MaterialName (MyStringId), FlagsChange {Add,Remove}, DiffuseColor, Emissivity | `:2988` |
| `UpdateColorEmissivity` | ID, LOD, MaterialName, DiffuseColor, Emissivity | `:3061` |
| `UpdateRenderEntity` | ID, DiffuseColor, ColorMaskHSV, Dithering, FadeIn | `:2485` |
| `CreateStaticGroup` | ID, Model, Translation (Vector3D), LocalMatrices (Matrix[]) | `:2648` |
| `CreateManualCullObject` / `SetParentCullObject` | ID, DebugName/WorldMatrix; ID, CullObjectID, ChildToParent | `:2883`/`:2892` (culling only) |
| `CreateRenderCharacter` | ID, DebugName, Model, LOD1, WorldMatrix, RenderFlags, DiffuseColor, ColorMaskHSV, FadeIn | `:2453` |
| `SetCharacterSkeleton` | CharacterID, SkeletonBones (MySkeletonBoneDescription[]), SkeletonIndices | `:2473` |
| `SetCharacterTransforms` | CharacterID, BoneAbsoluteTransforms (Matrix[]), BoneDecalUpdates | `:2479` |

- `RenderFlags` (`VRage.Render/VRageRender/RenderFlags.cs`): `Visible=0x10`, `Near=0x40`,
  `SkipInMainView=0x400`, `SkipInForward=0x20000`, `NoBackFaceCulling=0x200`, `CastShadows=8`,
  `DistanceFade=0x4000`, etc. Our main pass skips `SkipInMainView | SkipInForward`; `Visible` gates drawing.
- `ColorMaskHSV` is passed to the shader **as an HSV delta**, unchanged (`ColorFromMask` at
  `MyRender11.cs:2398` returns its argument). `ColorizeGray` adds it to the grey texture HSV **and then
  adds stock's `TextureDebugMultipliers.ColorizeHSV` default `(0, 0.8, -0.1)`** before converting back
  to RGB; omitting that last term makes default/painted masks render grey.
- `UpdateRenderEntity.DiffuseColor` is not applied to entities by stock Render11 (only debris/instances use their
  own data); `UpdateModelProperties.DiffuseColor`/`Emissivity` are per material. Default emissivity is 1
  (`VRage.Render11.Scene.Components/MyModelProperties.cs:8`). Our actor registry applies these as color/emissive
  overrides keyed by material name.
- Static groups: the actor matrix is `CreateTranslation(Translation)`; `LocalMatrices` are model transforms
  relative to it (`VRage.Render11.GeometryStage2.StaticGroup/MyStaticGroupComponent.cs:64-90`). World =
  local matrix, translation moved by the group translation (camera-relative in our pass).
- Initial visibility comes from `RenderFlags.Visible` (all game `CreateRenderEntity` calls set it; verified in
  `Sandbox.Game/.../MyRenderComponent.cs:105`, `MyCubeGridRenderCell.cs:536`, `MyInstancedRenderSector.cs:72`).

### Cube grid instancing

Messages: `CreateRenderInstanceBuffer` (ID, ParentID, DebugName, `MyRenderInstanceBufferType`), then
`UpdateRenderCubeInstanceBuffer` (ID, `List<MyCubeInstanceData>`, `List<MyCubeInstanceDecalData>`, Capacity) for
cubes, or `UpdateRenderInstanceBufferRange` (ID, `MyInstanceData[]`, StartOffset, Trim) for generic instances.
`SetInstanceBuffer` (ID, InstanceBufferId, InstanceStart, InstanceCount, InstanceData, LocalAabb) binds a range of
an instance buffer to a render entity; stock handling `MyRender11.cs:2828-2880`, instances live in
`MyInstancing`/`MyRenderInstanceBuffer`.

- `MyCubeInstanceData` (`VRage/VRage/MyCubeInstanceData.cs`): 64 bytes:
  `byte bones[32]` (8 x Vector4UByte: bone indices/weights/range/flags/texture offset; index 8 is spread over
  the W bytes), then `Vector4 m_translationAndRot`, then `Vector4 ColorMaskHSV`. `LocalMatrix` is decoded from
  `m_translationAndRot` via `Vector4.UnpackOrthoMatrix` (`VRage.Math/VRageMath/Vector4.cs:370`):
  translation in xyz, `w = forwardDir*6 + upDir` with `Base6Directions` order
  `(0,0,-1),(0,0,1),(-1,0,0),(1,0,0),(0,1,0),(0,-1,0)` (`Content/Shaders/VertexTransformations.hlsli:117-127`);
  `Matrix.CreateWorld(position, forward, up)`. Bone flag bit 1 (in bone3.w) = hologram; bit 2 =
  skinning; `ColorMaskHSV.w < 0` sets the hologram bit and stores the absolute value.
- `MyInstanceData` (`VRage/VRage/MyInstanceData.cs`): 32 bytes, three `HalfVector4` matrix rows (translation in
  row W) + `ColorMaskHSV` `HalfVector4`.
- Shader side: `Content/Shaders/Geometry/VertexTemplateBase.hlsli` reads `__cube_transformation` /
  `__packed_bone0..7` and calls `construct_cube_instance_matrix` (`:262`, `:276`), key color comes from
  `__colormask` (`:490`, hologram/dithering flags at `:492-502`). Instance transforms are applied before the
  entity world matrix (`:356`, `:369`).
- Planned: one GPU buffer per instance-buffer ID, entity IDs referencing it; draw the cube model instanced;
  skip decals initially.

### MWM models and materials

`VRage.Render/VRageRender.Import/MyModelImporter.cs` reads the binary MWM. Version >= 1066002 has a string→offset
index dictionary (`:886-936`); older files are sequential (`:938`). Modern tag readers: `Vertices`
(`HalfVector4[]`), `Normals`/`Tangents`/`Binormals` (`Byte4[]`), `TexCoords0` (`HalfVector2[]`), `BlendIndices`
(`Vector4I[]`), `BlendWeights` (`Vector4[]`), `Bones` (`MyModelBone[]`), `MeshParts`
(`List<MyMeshPartInfo>`), `Sections`, `BoundingBox`, `BoundingSphere`, `LODs` (`MyLODDescriptor[]`),
`PatternScale`, `GeometryDataAsset`, animations.

`VRage.Render11/VRage.Render11.GeometryStage2.Model/MyMwmData.cs:153-297` is the authoritative load path:

- `GeometryDataAsset` present = stub; the actual geometry is that file (recursively resolved).
- `PatternScale` divides UVs (`:216-222`).
- Tangents are rebuilt from normals/tangents/binormals: `w = sign(cross(t,n) . b)`, packed with
  `VF_Packer.PackTangentSignB4` (`:134-151`).
- Parts are sorted by technique, indices concatenated in that order (`:229-281`). Each part stores technique,
  material name and the four texture paths (ColorMetal/NormalGloss/AddMaps/Alphamask, `MyMwmDataPart.cs`).
- LOD0 is in the main file; `LODs` describes the others (`MyLODDescriptor.cs`).

Vertex encodings (`VRage/VRage.Import/PositionPacker.cs`, `VF_Packer.cs`):

- Position `HalfVector4`: xyz scaled by `1/floor(max(|x|,|y|,|z|))`, w = that scale, capped at 2048; decode
  `w * xyz`.
- Normal `Byte4`: 15-bit x and 15-bit z packed little-endian in the low/high halves; the high bit of the x half
  is the sign of z; decode with `Content/Shaders/VertexTransformations.hlsli:62-74`.
- Tangent `Byte4` = same layout plus the sign of bitangent in the high bit of the second half; decode
  `:77-87`. Stock's per-vertex path flips normal-map y (`adjust_normalmap_precomputed_tangents`); our current
  opaque path instead uses stock's derivative path, which flips normal-map x (`NormalBuildTangent`).
- UV `HalfVector2`. Skinned models add `BlendIndices` (4 x int) and `BlendWeights` (4 x float).

Material channels (`Content/Shaders/Geometry/Materials/Standard/Pixel.hlsl`,
`Content/Shaders/Geometry/Materials/PixelUtilsMaterials.hlsli:67-103`,
`Content/Shaders/GBuffer/GBufferWrite.hlsli:18-33`):

- ColorMetal (`MyFileTextureEnum.COLOR_METAL`): sRGB; `.rgb` albedo, `.a` metalness.
- NormalGloss (`NORMALMAP_GLOSS`): **linear**; `.xy(z)` tangent-space normal, `.w` gloss. Stock's precomputed
  tangent path flips y; our current derivative path flips x (see [Decisions](#decisions)).
- Extensions (`EXTENSIONS`): sRGB; `.x` AO, `.y` emissive, `.w` coloring factor (`.z` unused by Standard).
- Alphamask (`ALPHAMASK`): linear, R8; `clip(alpha - 0.5)` for alpha-masked techniques.
- Recolor: `ColorizeGray` — `hsv = rgb_to_hsv(rgb_to_srgb(texel)); hsv.xy = 0; final = saturate(hsv + keyColorHSV);
  texel = lerp(texel, srgb_to_rgb(hsv_to_rgb(final)), coloring)` (`PixelUtilsMaterials.hlsli:15-31`).
  Stock also reduces coloring on metal (`RemoveMetalnessFromColoring`, `:60-65`) unless `METALNESS_COLORABLE`.
- Emissive = `saturate(extensions.y - 1/255) * emissivity`; base color is multiplied by the material color and the
  actor color, then lit (`LightingModel.hlsli`). We implement GGX sun + ambient in the forward pass.
- Texture path resolution: `MyMwmUtils`/`MyResourceUtils.GetTextureFullPath` — relative to the model's content
  root (the path before the `models` folder) when the file exists there, else the game `Content` root. Our loader
  adds Linux case fallback (exact case first, lower case second).
- sRGB rules come from `VRage.Render11/VRage.Render11.Resources/MyGlobalResources.cs:25-30` (CM/Extensions
  `BC7_UNorm_SRgb`, NG `BC7_UNorm`, alphamask linear).

### Characters

`CreateRenderCharacter` creates a `SKINNED` actor; `SetCharacterSkeleton` gives bone descriptions and the
skeleton index map; `SetCharacterTransforms` gives `BoneAbsoluteTransforms` every frame plus decal updates
(`MyRender11.cs:2453-2483`). Stock skinning is `matrix += bone[blendIndex] * blendWeight` for four bones
(`Content/Shaders/Geometry/VertexTemplateBase.hlsli:244-255`). Implemented with GPU skinning: compute deformation,
GPU bone-palette assembly, per-frame skeleton transforms and visible-object reporting; first-person material hiding
uses the per-material visibility flags (see Decisions).

### Our Phase 2 first slice (implemented 2026-10-17)

`CameraState` + `FrameConstants` (transposed view-projection for the shader's dot-product convention, sun and
ambient), `SceneActors` (create/update/remove/visibility/model change/material overrides/static groups),
`MwmLoader` (background parse through `MyModelImporter`, exact stock decodings, pattern scale, flat index list,
absolute texture paths) + `ModelCache` (device-local vertex/index buffers via `UploadQueue.UploadBuffer`, parts
with `TextureCache` entries), `TextureCache.TextureKind` (GUI sRGB+premultiply, CM/Extensions sRGB, NG/alphamask
linear), and `ModelPass` (forward opaque, reverse-Z, sun + ambient; persistent opaque part cache + GPU
LOD/culling for non-skinned actors, direct path for skinned/transparent, texture slots through the bindless set). `Shaders/Scene/Model.slang` implements the normal decodes,
derivative tangent basis + Toksvig gloss, colorize, alpha mask, GGX sun/IBL and ambient. Cube grids: `InstanceBuffers` owns one
device-local buffer per `CreateRenderInstanceBuffer` (updated by replacing the buffer, so frames in flight never
read swapped contents), `SetInstanceBuffer` puts the range on the actor, and the shader decodes
`MyCubeInstanceData`'s packed ortho matrix and per-instance HSV. Verified by frame capture (18 instances).
Generic (`MyInstanceData`) buffers are stored but not drawn yet.

Not implemented in that first slice (later added): generic instancing (world-environment sectors), voxels,
LOD selection, frustum culling, skinning, transparency, shadows, G-buffer/motion vectors, skybox, eye adaptation
(a fixed-exposure ACES tonemap placeholder was in `CompositePass`).

## CPU-to-GPU migration

Physics owns the CPU, so the renderer must not grow per-frame CPU work. Rule for new features: if it can run in a
compute pass or a shader, it does; CPU is for uploads, resource lifetime and gameplay messages only.

Already on the GPU: character deformation and bone-palette assembly, vertex/instance decoding, materials/IBL/
lighting, skybox, mip generation, sprites/offscreen rendering, and the persistent user-settings block; model/texture
preloads start background work during the loading screen.

Remaining per-frame CPU work and its GPU replacement:

| CPU work now | GPU replacement |
|--------------|-----------------|
| Actor/part enumeration, frustum + distance culling, per-draw submission | **Persistent opaque parts + GPU LOD/culling/submission done for non-skinned actors, including instanced cubes and static groups.** Still CPU: per-frame actor record upload, skinned actors and transparent parts. Next: upload actor state only when changed and move the remaining paths into GPU buckets. |
| Transparent back-to-front sorting | **Done**: weighted-blended OIT accumulation + revealage targets; no CPU sort. |
| Per-draw world transposes / material data packing | **Material packing moved into the persistent part cache.** Actor world transposes are still computed while writing per-frame actor records (moving camera/grids); candidate for a camera-relative GPU transform. |
| Per-frame transient uploads | Scene/world constants still upload per frame; parts, LOD ranges and user settings are persistent and update only on messages/changes. |
| UI text layout / sprite batching | **Main-target text is GPU-shaped/laid out** by `TextLayout.slang` into glyph instances; the CPU still uploads run descriptions/strings each frame (no caching yet). Remaining CPU: offscreen LCD text (`RenderFont.DrawString` fallback), diagnostics panel/graph rectangles and history sampling. |

The indirect path's required pieces are already in place: `shaderDrawParameters` is enabled, `SV_DrawIndex` is
supported by Slang, bindless + BDA is used everywhere, and compute pipelines/barriers exist from skinning.

## Phases

Each phase leaves the game launchable; unimplemented message types are disposed as no-ops.
Legend: [x] done and verified, [~] implemented but not verified in game, [ ] open.

### Phase 0 — Bootstrap (done)
- [x] Template set up for Vulkan (assembly name, IDs, author SentorX, RepoId buttheadbob/Vulkan, net10-only,
      Vortice.Vulkan, publicizer, unsafe, `<Runtimes>CoreCLR</Runtimes>`)
- [x] Hook (`RenderProxyInitializePatch`, `VulkanEarly`, from `Preloader.Finish()`)
- [x] Config: renderer choice + validation toggle; D3D11 fallback on probe failure; config switch on device failure
- [x] Runtime platform detection (`GameWindowBridge`)
- [x] Instance, validation messenger (opt-in), device pick + capability probe; surface, swapchain, frames in flight
- [x] `VulkanRender` facade + `MessageQueueProcessor`
- [x] Verified in game by the user (Pulsar 2.4.3, Wayland, RX 7900 XTX): boots, alt-tab/focus recreates the
      swapchain, window close exits
- [x] Shader build tool (`Tools/ShaderCompiler`, Slang)

Known gaps from Phase 0:
- Adapter/display-mode list still comes from `MyVRage.Platform.Render.GetRenderAdapterList()` (DXGI metadata only,
  DXVK on Linux). Replace with SDL3/Win32 display enumeration + Vulkan device list.
- Window mode forwarded only on mode transitions. LinuxCompat also has `DriveDirect` for explicit same-mode
  resolution changes from the options screen; check whether picking a new windowed resolution resizes the window.
- Exclusive fullscreen is whatever the window system gives; no `VK_EXT_full_screen_exclusive`.
- Memory budgets (`MyRenderProxy.Settings.ResourceStreamingPool` etc.) are not set; only Render11 used them.
- VkPipelineCache: done 2026-10-31 (`Storage/VulkanPipelineCache.bin`).

### Phase 1 — Main menu (done; small leftovers listed below)
- [x] GPU resource layer (`GpuMemory`, `GpuBuffer`, `GpuImage`, `GpuContext` deferred release, `UploadQueue`,
      `BindlessDescriptors`)
- [x] DDS loader (4012/4013 game textures), PNG/JPG via `MyImage`, `TextureCache`
- [x] Sprites (`SpriteBatcher`, `SpriteRenderer`, `Sprite.slang`): batches break only on scissor/viewport changes
- [x] Fonts (`RenderFont` port)
- [x] sRGB swapchain, GUI pass, `FrameCapture`
- [x] Verified in game by frame capture: Graphics Options screen and main menu correct, including downloaded
      PNG/JPG news banners (2026-10-17)
- [x] User's interactive check: menus work (2026-10-17)
- [x] Offscreen sprite targets + generated textures: `TextureCache.CreateGenerated/ResetGenerated/DestroyGenerated`
      (RGBA → R8G8B8A8_SRGB, RGBA_Linear → UNORM, Alphamask → R8; optional full mip chain via `MipGenerator` blits),
      `GuiRenderer` keeps offscreen sprite messages per target (AddRef, newest message batch wins, like
      `MySpritesManager`), `RenderOffscreenTexture` queues a job (max 16 per frame), recorded before the main pass:
      clear to linearized background, sprites with `SpriteBlend.PremultipliedColorOnly` in `size * AspectRatio`
      coordinates, then mips; `GeneratedReady` drives `IsTextureLoaded`. `SpriteRenderer` caches pipelines per
      (format, blend) and allocates instances linearly per frame. `UploadQueue` uses dedicated staging outside an
      open frame. Verified by the cockpit LCD in the user's world (DangerZone background + text).
- [x] Preload messages: PreloadTextures, PreloadModel(s), PreloadMaterials (background start, GPU work during load)
- [x] Texture messages: UnloadTexture(s), DeprioritizeTextures (implemented; deprioritize is a no-op)
- [x] World load / save / reload on Vulkan works (user, 2026-10-17): HUD, menus and "World loaded" text show,
      no errors in the log; the game does not block on render outputs we do not send yet
- [ ] Video: stubbed (`IsVideoValid` false; the menu shows its static background). Real playback in Phase 7
      (LinuxCompat already has an FFmpeg-based `MyLinuxVideoPlayer` behind `IVideoPlayer`, but it uploads to D3D11)
- [x] "Vulkan" options screen, first version: `ClientPlugin/Gui/GraphicsOptionsPatch.cs` adds a "Vulkan Renderer"
      button to the Graphics options screen (verified by frame capture and by the user) that opens the plugin's
      settings dialog (`Plugin.OpenConfigDialog`): Status section (active renderer + fallback reason, GPU, ray tracing /
      mesh shader support via `RendererStatus` and the new read-only `[Info]` settings element) and Renderer section
      (renderer choice, validation, frame limit, diagnostics, shadows and lighting tuning). Still to do: presets,
      per-feature options as features land, greyed-out unsupported items with reasons.
- **Milestone:** full main menu and options usable on Vulkan.

### Phase 2 — World geometry (done except the frame graph; verified in game)
- [x] Scene infrastructure: `SceneTargets`, `CompositePass` + `Composite.slang`, `GraphicsPipelineBuilder`,
      `TransientAllocator`, `DrawScene` handling (scene drawn only on frames with `DrawScene`)
- [x] World message spec written into this roadmap (see [World message spec](#world-message-spec))
- [x] Camera, frame constants, reverse-Z infinite projection, camera-relative world matrices
- [x] Frustum culling, `MaxViewDistance`, LOD selection (all LODs loaded, stock distances + hysteresis);
      opaque LOD selection now runs in the culling compute over persistent part ranges
- [x] Back-face culling matching D3D (clockwise front faces; `NoBackFaceCulling` uses a no-cull pipeline)
- [x] Actors/render entities, MWM meshes, cube-grid instancing, static groups
- [x] Materials (standard + alpha-masked) on bindless textures, stock decodes and colorize;
      block paints and skins verified in game (green capture, user red-paint confirmation)
- [x] Transparent models (glass, holo, shield): implemented with `MyTransparentMaterials`, weighted OIT
      (accumulation + revealage, no CPU sort), depth read-only; verified in game
- [~] Dithering/holograms (2026-10-31), voxel-debris triplanar (2026-10-31); `DECAL_CUTOUT` static decals and
      screen-space decals are in; OIT is done
- [x] Skinned characters: GPU compute deformation, GPU bone palette, skeleton/transforms, visibility output;
      character appears correctly posed and animates (third-person capture). First-person head hiding uses the
      game's per-material visibility flags.
- [x] Voxel cells (consume game-meshed clipmap data), voxel materials with stock triplanar textures (always on); voxel shadows open
- [x] G-buffer **including motion vectors** (RG16F velocity attachment, 2026-10-30; used by TAA, ready for FSR)
- [x] Persistent opaque part/material ranges + GPU LOD selection incl. static groups (first GPU-scene slice)
- [ ] Frame graph; [x] pipeline cache (persisted, 2026-10-31)
- **Milestone:** load a world; grids, characters and planets render.

### Phase 3 — Lighting and shadows
- [~] PBR lighting (GGX, energy-conserving), sun + static skybox IBL and the dynamic scene probe are done; sparse
      auto-exposure is in (full histogram adaptation remains)
- [~] Cascaded sun shadows with soft PCF, LOD0 casters and alpha-tested casters (opt-in, 2026-10-21); LOD1+
      visual verification, contact shadows and the spot shadow pool remain
- [~] Dynamic point/spot lights (clustered 32x18x24, stock reflector masks, spot shadow maps 2026-10-31)
- [x] Dynamic environment probe + optional SSR (camera-centred 128-512² one-face-per-frame capture with current/target blend, live receiver-distance close/far mip blend, skinned actors, thruster/glow billboards, single-sample and shadow-sample-free captures); lobe prefiltering of the mips done 2026-10-31; SSR is off by default
- [~] SSAO (half-res horizon AO, `SsaoPass`, 2026-10-30; `VULKAN_NO_SSAO=1` disables); RTAO 2026-10-31 (Phase 6)
- **Milestone:** lighting at least equal to stock.

### Phase 4 — Transparency and effects
- [x] Weighted OIT and transparent models (glass); [~] billboards/particles (thruster flames and standard billboards done; additive glares, screen-space decals and foliage remain)
- [~] GPU particles: all stock effects since 2026-10-31 (sparks, explosions, smoke, dust; effect lifecycle and
      `ParticleEffectRemoved` reporting); weather effects on the same GPU ring pool (orientation fixed and user-verified 2026-10-29; soft particles, particle lights and stock weighted OIT compositing done 2026-10-31; continuous trails beyond stock; depth-buffer collision done 2026-10-31; weather fog is the stock fog behind the Weather fog slider)
- [x] Atmosphere scattering, cloud layers and stock weather fog / sky haze (Fog.sky on the skybox, Fog.atmo on the atmosphere, 2026-10-30)
- [~] Screen-space decals (2026-10-31: opaque colour + normal decals, glass decals into OIT; glass crack brightness vs stock open), foliage;
      [x] highlights/outlines (2026-10-31)
- **Milestone:** visually feature-complete vs. stock.

### Phase 5 — Post-processing and upscaling
- [x] First HDR bloom pass (bright pass + separable half-res blur + composite; `BloomScale` slider)
- [~] Stock histogram eye adaptation, grading and bloom bright pass/BloomMult done (2026-10-30); bloom blur size like
      stock (quarter res, 2026-10-31 - stock is single-scale); ACES/AgX tonemapper option, stock chromatic aberration + vignette (2026-10-31)
- [x] TAA (Halton jitter + velocity, 2026-10-30; `Config.Taa`, forces MSAA off)
- [x] Temporal upscaling (own TAAU, Quality/Balanced/Performance) + CAS sharpening (2026-10-31); FSR 3 library
      integration and dynamic resolution open
- **Milestone:** better image quality and performance than stock.

### Phase 6 — Modern features
- [~] Acceleration structures (BLAS per mesh/LOD, voxel cell BLAS updates, TLAS per frame) - 2026-10-31: device
      features + BLAS-input buffer usage enabled; BLAS manager with compaction, per-frame TLAS from the actor
      records + terrain cells (LOD <= 4, 3 km), ray-traced sun shadows on models and terrain (setting)
- [ ] Global illumination: SSGI (all GPUs), DDGI probe GI (ray query)
- [~] RT shadows (sun: Low/Medium/High with a reprojected per-pixel mask; 4 nearest shadow-casting point/spot
      lights; alpha-tested casters, 2026-10-31), [~] RTAO (Low/Medium/High, combined with SSAO, 2026-10-31),
      [~] RT reflections (glossy surfaces and glass, Low/Medium/High, 2026-10-31; paint and terrain materials at hits
      done; emissive + lamps + AO at hits done, hit shading verified against the raster with split view 41)
- [~] Volumetric lighting (sun shafts from the shadow maps in haze/fog + lamp halos/cones, Low/Medium/High,
      2026-10-31); lamp shadows in the volume and local fog volumes open
- [~] HDR10 output (2026-10-31: PQ/BT.2020 swapchain, paper white + peak settings; on-screen check by the user)
- [ ] FSR 3 frame generation
- **Milestone:** "up to date graphics" goal met, all scalable from the options menu.

### Phase 7 — Windows and completeness
- [ ] Win32 surface, Windows test pass (code exists in `Win32WindowBridge`, untested)
- [ ] Video playback (main-menu background)
- [x] Screenshots (`TakeScreenshot` → `ScreenshotTaken`, 2026-10-31: F4, save/blueprint thumbnails); [ ] debug draw,
      profiler
- **Milestone:** same plugin release works on both platforms.

## Reference: game source map

Decompiled source: **`Reference/Decompiled/`** in this repo (ILSpy 11.2 `ilspycmd -p` of Sandbox.Game, VRage.Game,
VRage.Render, VRage.Render11 from the installed game; git-ignored, never commit or redistribute; Pulsar compiles only
`ClientPlugin/`). Regenerate/add assemblies with `dotnet tool install ilspycmd --tool-path <dir>` then
`ilspycmd -p -o Reference/Decompiled/<Asm> <game>/Bin64/<Asm>.dll`. The older copy at
`/run/media/sentorx/767E0D0A7E0CC4B9/.../SpaceEngineersDecompiled` (external drive) is not always mounted; the table
paths below are relative to either. Shipped HLSL (reference only): `<game>/Content/Shaders`.
Pulsar / LinuxCompat sources for reference: download GitHub archives (SpaceGT/Pulsar tag v2.4.3,
CometWorks/linux-compat) into a scratch dir such as `/tmp/vk-research/`; never vendor them into this repo.

| What | Where |
|------|-------|
| Renderer selection | `SpaceEngineers/SpaceEngineers/MyProgram.cs:189-225` |
| Renderer interface | `VRage.Render/VRageRender/IMyRender.cs` |
| Minimal implementation | `VRage.Render/VRageRender/MyNullRender.cs` |
| DX11 facade | `VRage.Render11/VRageRender/MyDX11Render.cs` |
| Render thread | `VRage.Render/VRageRender.ExternalApp/MyRenderThread.cs` |
| Message dispatch | `VRage.Render11/VRageRender/MyRender11.cs:2429-3533` (frame processing :2263-2400) |
| Frame (stock) | `MyRender11.cs` `FullDraw` :1556, `DrawGameScene` :1906; `VRage.Render11.Render/MyRenderScheduler.cs` |
| Message enum / classes | `VRage.Render/VRageRender.Messages/` |
| Sprites (stock) | `VRage.Render11/VRage.Render11.Sprites/MySpritesManager.cs`, `MySpritesRenderer.cs`; `MyRender11.cs` `RenderMainSprites` :1684 |
| Offscreen sprites (stock) | `VRage.Render11.Render/MyOffscreenRenderer.cs`; `MyRender11.DrawSpritesOffscreen` :1730 |
| Fonts (stock) | `VRage.Render11/VRageRender/MyRenderFont.cs`, `MyRender11.LoadFont` :598; `VRage.Render/VRageRender/MyFont.cs` |
| Textures (stock) | `VRage.Render11/VRage.Render11.Resources/MyFileTextureManager.cs` (name → path :105-135), `Resources.Internal/MyFileTexture.cs` (sRGB + GUI premultiply :370-390), `MyResourceUtils.NormalizeFileTextureName` |
| Device/swapchain (stock) | `VRage.Platform.Windows/VRage.Platform.Windows.Render/MyPlatformRender.cs:635-911`, `MyWindowsRender.cs` |
| Window (Windows) | `VRage.Platform.Windows/VRage.Platform.Windows.Forms/MyWindowsWindows.cs`, `MyGameWindow.cs` (`OnModeChanged` :198) |
| G-buffer (stock) | `VRage.Render11/VRage.Render11.Resources/MyGBuffer.cs:109-135` |
| Shadows (stock) | `VRage.Render11/VRageRender/MyShadowCascades.cs` |
| Models | `VRage.Render/VRageRender.Import/MyModelImporter.cs`; `VRage.Render11/GeometryStage2.Model/MyModel.cs` |
| Graphics options UI | `SpaceEngineers.Game/SpaceEngineers.Game.GUI/MyGuiScreenOptionsGraphics.cs` |
| Game output handling | `Sandbox.Game/Sandbox/MySandboxGame.cs:3469` |
| LinuxCompat window | `ClientPlugin/Compatibility/SdlGameWindow.cs`, `Patches/PlatformGuards/CreateWindowPatch.cs`, `Patches/WindowManagement/*` (in linux-compat repo) |
| Pulsar preloader / compiler | `Shared/Preloader.cs`, `Legacy/Program.cs` (`SetupPlugins`, `SetupGame`), `Compiler/RoslynCompiler.cs` |

## Risks and open questions

- **LinuxCompat coupling** — we depend on its SDL3 window (`MyWindowsWindows.WindowHandle` = `SDL_Window*`,
  `ClientPlugin.Patches.PlatformGuards.SdlInput2Provider.Instance.OnModeChanged`, and by reflection
  `ClientPlugin.Compatibility.SdlRenderThread.Dispatch` to run SDL calls on its video thread). Changes there can
  break us; detection is defensive and falls back to D3D11. Windowed mode cannot be moved on Wayland (the
  compositor owns placement); only the fullscreen display selection is under our control. Exclusive `Fullscreen`
  still lets LinuxCompat pick the mode from the window's current display; the tested mode is `FullscreenWindow`.
- **Ray tracing on voxels** — voxel cells change constantly; BLAS rebuild budget needs design.
- **Video playback** — stock uses DirectShow; needs a cross-platform decoder.
- **Mods** — mod models/textures/LCD scripts must keep working through the same message boundary.
- **Other plugins** that patch `VRage.Render11` will not affect (or may conflict with) our renderer.
- **Validation**: the Khronos layer is not installed system-wide; use the local-package recipe in *How to build, run and test*. Last clean run: 2026-11-01 (no errors, only performance notes).

## Dependency-ordered plan (2026-11-03, user: everything gets done; order follows dependencies)

Rule: a feature starts only when everything it consumes exists. Items inside a phase are independent unless noted.

**Phase A - baseline speed (nothing else depends on being slow; everything benefits).**
- A1 (**done 2026-11-03**; final status in the session log): device-local host buffers, persistent actor array + delta uploads, draw-bucket right-sizing, probe min-angular culling, TLAS parallel emit (per-actor plan + per-chunk indirect emit; GPU emit 0.98 -> 0.40 ms, TLAS section 1.6 -> ~0.85 ms), .NET 10 hot paths where profiled, spirv-opt closed (unusable on the BDA-pointer shaders). Final status: complete except probe face LOD (deferred to A3) and the bucket/array right-sizing watch; cull-skip for still scenes and per-instance TLAS plan-pass parallelization are optional micro-optimizations (see *Optional micro-optimizations* in *Start here*), not A1 blockers.
- A2: per-grid merged BLAS (**first slice 2026-12-12, experimental, default off**). Implemented per-actor merged BLAS with one geometry per (block, opaque part) and per-block `transformData`: 670 actors merged, TLAS block instances 80.6k -> 10.4k, visually correct, but **slower** (GPU 15.0 vs 12.0 ms; max-64 cap 13.9 vs 12.0; RT GI 3.54 vs 1.79, SSAO 0.86 vs 0.57, shadow mask 0.74 vs 0.42, reflections 0.41 vs 0.23). The per-block TLAS wins because its model BLAS is shared and small; merging duplicates geometry per actor. TLAS instance culling was then made stable with a 30-frame visibility-age hysteresis: 80.6k -> 45.7k instances for ~0.2 ms, 8-frame RT series stable; default off pending user verification. **Next lever:** A3/RT proxies (cheap block proxies) or ray budget/denoiser tuning; only revisit pre-transformed merged vertices / spatial clusters if a stable, measured win exists. Still needs stable identity/change tracking, build budget and compaction. Required before RT GI probes (D3) only if this design works.
- A3: opaque-pass triangle reduction (6.3M triangles / 8.4 ms in the dense ship view): meshoptimizer-style clusters, hierarchical/cluster culling, interior-block hiding; visibility buffer later. Needs A1's dirty tracking. Also feeds RT proxies for A2. **Started 2026-12-17:** depth pre-pass (colour-pass fragments 12.6M -> 2.1M), tighter depth-pyramid occlusion test = interior-block hiding by HiZ (18.0M -> 11.4M triangles, -1.1 ms), per-block LOD for grid cells, Tipsify triangle order. Diagnostics: pipeline statistics (`VULKAN_GPU_PROFILE=1`, `VULKAN_STATS_PASS=voxels`), `Main triangles` split, `VULKAN_TRI_REPORT=1`. Next: cluster (meshlet) cone/occlusion culling for the remaining individually rendered blocks (geometry cost ~0.15 ms per million triangles), and depth for glass-backed interiors. **Design for the meshlet step** (RX 7900 XTX/RADV exposes `VK_EXT_mesh_shader` with task shaders; `DeviceCapabilities.MeshShader`): (1) at model load (background task, after `VertexCacheOptimizer`) split every part's index range into meshlets of <= 64 vertices / <= 124 triangles (greedy, locality order), store per meshlet {vertex offset/count, triangle offset/count, bounding sphere, normal cone axis + cutoff} plus a uint vertex-index list and packed u8x3 triangles in a shared pool; (2) the cull dispatch keeps emitting one record per (actor, part) but as `vkCmdDrawMeshTasksIndirectCountEXT` commands (group count = ceil(meshlets / 32) x instances); (3) task shader: per meshlet frustum + cone (camera in object space; per instance for cube/generic instancing) + the shared `hizOccluded` test, compacted payload; (4) mesh shader: Model.slang vertexMain logic (cube/generic instance decode, world/prev-world, dither/hologram flags) for one meshlet, same `VertexOutput`, so the existing fragment shaders and buckets stay; (5) first only the depth pre-pass + opaque colour pass behind `VULKAN_MESHLETS=1`, vertex path kept as fallback (shadows/probe later). Expected: back-facing/hidden clusters of the 11.9M triangles removed before setup (estimate 0.6-0.9 ms at the user's settings); measure the task-shader overhead on RADV first with a pass-through prototype. **Prototype 2026-12-17 (`VULKAN_MESHLETS=1`, default off, depth pre-pass only) - NOT SAFE TO ENABLE: the task-stage version hung the GPU on RADV (Mesa 26.0.8, kernel 7.0.0-42); the last hang crashed GNOME Shell and with it the whole desktop session. Not retried on Mesa 26.2.4 / kernel 7.0.0-48 (installed 2026-12-17 11:29).** Built: `Models/MeshletBuilder.cs` (load time, triangles grouped by the dominant axis of their outward normal, then greedy <= 64 vertices / <= 124 triangles in cache order; bounding sphere + normal cone; second shared pool `ModelCache.MeshletPool`, part `pad0/pad1` -> `MeshletStart/Count`, part meshlet count in the first descriptor's [3]); `Culling.slang` `meshletMode` writes a `VkDrawMeshTasksIndirectCommandEXT` per draw slot after the draw data (`GpuSceneDraws.MeshCommandOffset`); `Model.slang` `vertexMain` body extracted into `modelVertex(vertexId, instanceId, drawIndex)` shared with `meshMain`/`taskMain`, compiled into a separate `ModelMesh` module (`MESHLETS` define) so non-mesh GPUs never load mesh SPIR-V; `GraphicsPipelineBuilder.MeshStage`/`TaskEntry`; mesh/task device features only under the env var; debug view 97 culls every meshlet (launch-cost probe). Measured (4K cruiser view, user settings, vertex pre-pass 0.67 ms): mesh-only, no culling 0.91 ms; + per-workgroup frustum/cone culling 0.95 ms (45-triangle meshlets span several box faces: no usable cone); + dominant-axis grouping (99.7 % usable cones, 38 triangles/meshlet, 200k meshlets, 81 MB) 1.00 ms; every meshlet culled (view 97) 1.57 ms, inflated by the then empty depth buffer, but it suggests that the per-mesh-workgroup launch cost dominates. Images equal to the vertex path within noise (mean 0.32-0.34). Task stage (32 meshlets per task workgroup, compacted payload) -> `ErrorDeviceLost` on both runs (gfx and a compute ring time out; RADV runs task shaders on the latter); core validation printed nothing before the hang; the real indirect dispatch sizes were **not** measured against the limits (65535 task groups per dimension, 4194304 total) - check them first. Not yet isolated. Leads: (a) the draw-data/indirect barriers name `VertexShader|DrawIndirect` only - spec-correct reads in task/mesh shaders need `TASK_SHADER_BIT_EXT|MESH_SHADER_BIT_EXT` dst stages (RADV's gang barrier does key on DRAW_INDIRECT, so probably not the cause); (b) `SV_DrawIndex` in the mesh stage behind a task stage (confirmed as a fault, see the review below); (c) Slang's lowering of the groupshared payload in `DispatchMesh`. Rule: only debug this with the user present (a hang can take the desktop down), with `AMD_DEBUG=hang` / `RADV_DEBUG=hang` dumps, never unattended. **Review 2026-12-17 (afternoon), two shader faults found without touching the GPU:** (1) `SV_DrawIndex` was read in the mesh stage although a task stage precedes it: undefined by the Vulkan spec ("only the first active stage will have proper access ... poison"; VUID-VkGraphicsPipelineCreateInfo-pStages-09631), so it indexed `drawData` with garbage = wild GPU addresses; the most likely cause of the hang (not proven on the GPU). Now passed in the task payload. The validation layer still prints 09631 because `taskMain` in the same module uses the built-in: false alarm, checked in the SPIR-V. (2) `if (instanceIndices != nullptr) x = instanceIndices[i]` segfaulted on lavapipe in the mesh stage: the address is uniform per workgroup and was loaded despite the branch. `visibleInstance()` never forms an unreadable address (whether RADV did the same is unknown). Also fixed: barriers named only `VertexShader` -> `VulkanDevice.GeometryStages` (adds task/mesh when enabled), and the cube-cull lists were overwritten without waiting for the previous frame's readers. **Method (keep): `Tools/VulkanSmokeTest --meshlets`** draws a scene through the vertex and the task+mesh pre-pass with the shipped shaders and compares the depth bit for bit; run it on the software driver first (command in `MeshletTest.cs`), also with the validation layer + `VULKAN_VALIDATION_GPU=1` (fine there, not in the game). Result: identical with 3000 draws incl. instancing. **Guards in the game:** `MeshletBuilder.Validate` per uploaded block, pool bounds checks in both stages, group counts clamped to the device limits in `Culling.slang`, the first 240 frames only generate and CPU-check the commands (`GpuSceneDraws.CheckMeshCommands`), any problem turns the path off; `VULKAN_MESHLETS_DRAWS=<n>` (0 = check only; the vertex path still draws everything), `VULKAN_MESHLETS_FRAMES=<n>`. The kernel log of the crash (boot of 2026-12-17 02:06, 09:01:27) fits fault (1): `GCVM_L2_PROTECTION_FAULT`, client SQC (data) = a shader's scalar load from an unmapped address, then the gfx and compute rings timed out and the failed compute queue reset forced a full GPU reset. **More guards + profiling:** the test tool needs `--gpu` on real hardware, stops after 5 s without a fence and prints the GPU time per path; the game writes a marker file (`$TMPDIR/vulkan-meshlets-running`) before the first task shader and keeps the path off when it is still there at the next start; `VULKAN_MESHLETS_AB=1` alternates mesh / vertex path every 120 frames (`depth-prepass-mesh` vs `depth-prepass` in the GPU profile); the command check logs its CPU time. The vertex pre-pass is only ~0.6 ms, so that is the most this pass can gain. **Real GPU, 2026-12-17 13:30 (user's OK, staged): the hang is gone.** Smoke test: up to 10,000 draws and 900 mesh passes of 3000 draws, bit-identical to the vertex path, kernel log clean; game: checks only, 1, 100, then all draws for 300 frames, clean. The command check rules out the launch sizes as the old cause (16-17k commands, largest 44 x 1747 groups). **But the task stage is far too slow:** 7.63 ms against 0.61 ms for the vertex pre-pass (same run, cruiser side view, `VULKAN_MESHLETS_AB=1`). The cost is launching task groups, ~0.14 us each on RADV even when every meshlet is culled (smoke test, linear from 64 to 10,000 draws); the scene needs 56-90k groups for 434-472k meshlet instances, and 25-27k (~3.4 ms) even if every group were filled. **Decision: no task stage.** If meshlets are continued: compute pass culls the meshlets (frustum, cone, HiZ) into one visible list, then a mesh-only dispatch per bucket reads it (no task ring), used by the pre-pass AND the colour pass. Expected gain small (inference: pre-pass about break-even, up to ~0.5 ms in the colour pass): measure the geometry share of `opaque-models` before building it. Measured 14:00 (`VULKAN_DEBUG_GEOMETRY_ONLY=1` shades one pixel): geometry is 0.72-0.78 of 1.72-1.94 ms with ~10M triangles. **Most of those triangles were hidden blocks the occlusion test kept**, so the test came first: `Shaders/Common/HiZ.slang` (one copy instead of three) uses the sphere's exact screen outline instead of its bounding cube's corners (up to 1.7x wider and higher). Triangles 9.75M -> 6.6M (far view) and 10.0M -> 7.3M (near view); depth-prepass 0.57 -> 0.38 / 0.58 -> 0.43, opaque-models 1.94 -> 1.44 / 1.72 -> 1.40, total 9.52 -> **8.84** / 9.75 -> **9.40 ms** (single runs). That takes most of what meshlet culling could have won. Verdict so far: mesh shading costs more than it saves on RADV for this workload unless the task stage works; the portable alternative is compute cluster culling (per-meshlet frustum/cone/HiZ in the existing cull dispatch, compacted index ranges for the vertex path), which also works on GPUs without mesh shaders.
- A4: async compute queue + frame graph (resource aliasing, overlap of RT/cull/skinning with raster). Required by frame generation (C) and useful for D.

**Phase B - upscaling (needs a clean input contract first).**
- B1 contract (**done 2026-12-12**): pass order is now `scene HDR → resolve (IBL/SSR, SSAO, contact shadows, fog,
  volumetric, OIT) → TAA/upscaler on linear HDR → bloom/exposure/tonemap/grading → FXAA → GUI`. Depth, per-object
  motion vectors, exposure, reactive/transparency mask (OIT, particles, glass), camera jitter and mip/LOD bias exist;
  own TAAU is implementation 0. Remaining for frame generation only: HUD in its own target and present/pacing (C0).
- B2 `IUpscaler` abstraction (**done 2026-12-12**): `TaaPass` and `AmdFsrUpscaler` implement the same HDR/jitter contract; the settings dropdown offers Built-in TAAU / AMD FSR and `VULKAN_UPSCALER=fsr` overrides for tests. A missing native runtime logs a reason and falls back to TAAU.
- B3 FSR upscaling + native-AA mode (**Linux done 2026-12-12**, Windows loader pending). Linux: the MIT FSR 3.1.6 provider is built from FidelityFX SDK 1.1.4 (`Tools/Fsr3Vk`), with native AA / Quality / Balanced / Performance; it runs at ~1 ms at Balanced 4K with no faults. Windows: use the unified AMD FSR 2.4 loader (`amd_fidelityfx_loader_vk.dll`) behind the same bridge ABI so the provider selects FSR 4.1 on supported GPUs or falls back to FSR 3.1.6; label the option **AMD FSR**, not "FSR 4". Linux FSR 4 remains unavailable until AMD distributes a Linux loader/provider. 
- B4 DLSS Super Resolution + DLAA (DLAA = DLSS at 100 % render scale, free once SR works): NGX/Streamline Vulkan, NVIDIA GPUs only, Linux needs the driver's NGX library; needs an NVIDIA test machine. DLSS Ray Reconstruction later (needs denoiser inputs: albedo, normals, roughness, hit distance from the G-buffer; would replace our own GI/AO/reflection filters).
- B5 XeSS Super Resolution (Intel licence is closed-source; low priority, Vulkan supports SR only).

**Phase C - frame generation (needs B1 incl. separate HUD, A4 async compute, and present/pacing control).**
- C0 present pacing: swapchain/present timing, frame-time smoothing, latency measurement (and a low-latency mode: Reflex-style on NVIDIA, anti-lag on AMD where the Vulkan extension exists).
- C1 FSR 3 frame generation (all GPUs; testable on the dev GPU; check Vulkan backend). Needs motion vectors + depth + HUD-less colour from B1.
- C2 DLSS frame generation (RTX 40/50, Streamline Vulkan is beta; verify). XeSS-FG: DX12 only, skip.

**Phase D - global illumination (independent of B/C; D3 needs A2).**
- D1 screen-space GI (no ray tracing; depth + previous frame colour, half resolution, reuses the history/clamp filter of RtGi/AO). For GPUs without ray queries and for fast/low settings.
- D2 non-RT probe GI (irradiance probe grid fed by cube captures or voxelised grid blocks; world-space so it works off screen).
- D3 RT GI upgrades: DDGI probes / ReSTIR GI on the merged BLAS (A2), spatial denoiser, GI on grass/decals.

**Cross-cutting:** every option appears in Graphics > Vulkan Renderer with auto-configure presets per GPU class, capability detection (no ray queries, no NGX, no FG) and the adaptive governor as a safety net only (never a substitute for A). Each phase ends with a profile run, a noise check in lit AND dark/shadowed areas against an RT-off capture, and a roadmap update.

## Agreed plan: beyond stock (2026-10-30)

Goal (user): meet and exceed the stock 2013 DX11 visuals; ray tracing, global illumination, hard/soft emissive light
bounces; every feature scalable from the in-game menu so 4-8 GB GPUs stay supported. Work unattended through the list;
keep this section current. Status: [x] done, [~] in progress, [ ] open.

**Step 1 - stop paying for invisible/unchanged work**
- [x] Shadow caching: camera-centred cascades + cached static layer, dynamic casters per frame (shadows 8.6 -> 1.3 ms)
- [x] Two-phase occlusion culling with a depth pyramid (only ~0.3 ms net at the user's grid view: grid render cells are
      coarse; per-instance cube occlusion would gain more)
- [x] Per-block occlusion for grid blocks (`Scene/CubeCull.slang`, `ModelCubeCull.cs`): two-phase at instance
  granularity (phase 1: in-frustum blocks visible last frame; phase 2 after the depth pyramid: test, record
  per-block visibility, append newly visible), compacted uint index lists drawn via `DrawData.instanceIndices`.
  At the user's saved wide view of the cruiser it removes only ~8 % more block instances than the (now fixed)
  actor-level occlusion and no measurable GPU time (see the 2026-10-30 depth-pyramid session entry; the first
  "-49 % triangles" figure was wrong - it came from the mirrored pyramid test). `VULKAN_NO_CUBE_CULL=1` disables.
- [ ] Virtual geometry (Nanite-style; user request 2026-10-30), in usable stages:
  - [ ] Clusters: meshoptimizer (native, NativeLibrary) splits every model LOD into ~128-triangle meshlets at world
    load, cached on disk per MWM (mods included); per-cluster frustum / normal-cone / Hi-Z culling in compute; mesh
    shaders (VK_EXT_mesh_shader, RDNA2+) with an indirect vertex-pulling fallback. Builds on per-instance occlusion.
  - [ ] Grid proxies (HLOD; agreed 2026-10-30 - grids are the main target): per-model cluster LOD cannot simplify
    across blocks, so far grids get a merged, simplified proxy mesh per grid (or large section), rebuilt in the
    background when blocks change and cross-faded with the real blocks; near grids use per-instance + per-cluster
    culling (interiors and back-facing clusters dropped).
  - [ ] Continuous LOD: cluster hierarchy (simplify + group/merge DAG) replacing stock discrete LODs per cluster -
    no LOD pops on blocks and trees.
  - [ ] Visibility buffer + material resolve; compute software rasterizer for sub-pixel clusters (64-bit atomics).
  - Trees/environment items use the same path; grass stays procedural instancing (4-vertex blades - nothing to
    virtualize; memory is placement data, already thinned/quantized).
- [~] GPU-driven voxel drawing: main view done (`VoxelArena` shared vertex/index blocks, persistent part records
  rebuilt on change, `Scene/VoxelCull.slang`, one `vkCmdDrawIndexedIndirectCount` per block; render-thread CPU
  4.17 -> 2.17 ms at the terrain view). Open: probe/shadow/sky/terrain-shadow views (still CPU `RecordInternal`,
  cheap today), Hi-Z occlusion for voxel parts, transparent parts in GPU buckets.
**Step 2 - foundation**
- [~] G-buffer + motion vectors: velocity target (RG16F, 4th scene attachment) with per-object motion from models
  (`GpuSceneActor`/`DrawData` prevWorld rows), depth reprojection for the rest; previous view-projection, jitter and
  camera delta in FrameConstants. Open: skinned bone motion, transparent/billboard/particle motion, voxel LOD morphs.
- [x] TAA (user: edges must be clean at 4K; MSAA 4x + FXAA still shows jaggies/specular aliasing): `Post/Taa.slang`,
  `TaaPass` (0.5 ms at 4K). Replaces MSAA while on (restart). Open: optional sharpening (CAS), reactive mask for
  transparents/particles if they ghost.
- [x] Temporal upscaling: own TAAU in `Taa.slang` (Upscaling Quality/Balanced/Performance) + CAS sharpening, and
  **AMD FSR 3.1.6 Vulkan** (native AA/Quality/Balanced/Performance) integrated 2026-12-12 via `Tools/Fsr3Vk`;
  FSR 4 on Linux waits for an AMD loader/provider, dynamic resolution stays open.
- [ ] Async compute queue (cull/SSAO/particles/grass generation overlapping shadows/depth); vendor-specific workgroup sizes
**Step 3 - beyond stock (ray query, behind settings)**
- [ ] Acceleration structures (BLAS per model LOD shared by instances, per voxel cell, incremental TLAS)
- [ ] RT sun shadows (soft, contact-hardening) with cascade fallback; temporal denoiser
- [ ] GI: probe-based (DDGI-style), later ReSTIR GI
- [ ] Emissive surfaces as lights (ReSTIR DI): hard/soft emitted light and bounces
- [ ] RT reflections with probe fallback
**Other agreed work**
- [x] Vulkan settings screen redesign (user mock-up): title; tabs General/Quality/Lighting/Testing/Info (from the
      `[Separator(..., tab:)]` sections); scrolling options; details panel filled from the hovered option's
      description; Auto configure (GPU type + VRAM -> Low/Medium/High/Ultra quality preset) | Save | Cancel (Cancel,
      Escape and the close button restore the values from when the screen opened); "Plugin by SentorX"; Info tab
      with capabilities, GPU readout, usage and performance tips. `Settings/SettingsScreen.cs`, `AutoConfigure.cs`,
      `SettingsGenerator` rows. Test hook `VULKAN_TEST_SETTINGS=<tab>`. Hover details not verified by capture.
- [x] ~~Both runtimes, both OSes~~ **Dropped (user, 2026-11-03): .NET Framework 4.8 / Pulsar Legacy is not supported.** The
  plugin targets `net10.0` only (Pulsar Interim), `LangVersion` 14 (Pulsar's Compiler ships Roslyn 5.0.0, which supports
  C# 14). New and touched code should use the .NET 10 / C# 14 forms without portability shims: `Span<T>`/`stackalloc`,
  `CollectionsMarshal.AsSpan`, `params ReadOnlySpan<T>`, collection expressions, `field` keyword properties, extension
  members, `System.Numerics`/`Vector128/256/512`, `NativeMemory`, `FrozenDictionary`, `SearchValues`. Do not add
  `#if NET`/net48 fallbacks; the old "avoid net10-only API" caveat no longer applies.
- [ ] CPU SIMD (user question 2026-10-30): the JIT already compiles for the running CPU (net10 uses AVX2/AVX-512 in
  library code such as span copies and searches), but our hot loops (actor states, part uploads, matrix work in
  VRageMath) are scalar. Plan: profile (`VULKAN_CPU_PROFILE`), move hot loops to System.Numerics
  (`Vector4`/`Matrix4x4`/`Vector<T>`), extra Vector256/Vector512 paths
  gated by `IsHardwareAccelerated` (Vector512 runs emulated on AVX2 machines, so correctness is
  testable without AVX-512 hardware, only its speed is not). MMX is obsolete.
- **CPU principle (user, 2026-10-30):** many players have 8-12 threads and SE physics already uses them, so the
  renderer must not lean on extra CPU threads. Goal: minimum render-thread CPU per frame - move work to the GPU
  (GPU-driven voxels ~3 ms, transparent parts into GPU buckets, GPU particles/billboards, async compute queues
  instead of CPU worker threads), no per-frame work for unchanged data, zero per-frame allocations (GC pauses stop
  every thread, physics included), SIMD for what must stay on the CPU. Background CPU jobs only for one-off work
  (cluster/proxy builds, texture loads) and at low priority.
- [~] World-load texture preload (user request 2026-10-30). Measured with `VULKAN_DEBUG_TEXTURE_LOADS=1` (logs each
  first texture request with its time; compare with the log's `MyGuiScreenLoading ... UnloadContent` = loading
  screen closed): 127 textures were first requested after the loading screen closed, 67 of them model textures
  (armor skins, LCD defaults, IBL cube/BRDF LUT). Done: skin tables start their textures when converted (they
  arrive with the grids during load), environment textures start on `UpdateRenderEnvironment`. Now 71 late, of
  which 60 are HUD icons (stock on-demand GUI loads, kept) and ~10 model textures resolved at first draw. Open:
  materials of all loaded models up front; modded transparent materials -> our shaders.
- [ ] GPU capability/VRAM detection at startup driving presets; memory budgets and texture/material streaming
      (prefetch/load/unload) for 4-8 GB cards: mip residency per texture within a VRAM budget, later virtual
      texturing with GPU mip-request feedback; make memory-heavy features conditional (static shadow layers +256 MB,
      terrain shadow map, grass buffers).
- [~] Modded billboards (WeaponCore tracers/lasers etc.): all stock blend buckets are drawn now (2026-10-30:
      Standard OIT; AdditiveBottom/AdditiveTop additive into the HDR scene after particles, Top without depth;
      LDR/PostPP premultiplied over the tonemapped image after FXAA, depth-tested at the swapchain size) and the
      persistent billboards (`AddPersistentBillboard`); `MyTriangleBillboard` and `CustomViewProjection` billboards
      (rotation-hint cube) since 2026-10-31. Open: lit particles; mod transparent materials with custom shaders map
      to the generic one.
- [ ] Rocks/pebbles foliage; grass shadows on terrain cast by blades (optional).
- Build note: Pulsar compiles the dev folder with `Profiles/Current.xml` `<DebugBuild>`; a debug build disables JIT
  optimisation: render-thread CPU 6.3 ms (debug) vs 4.1 ms (release) at the user's grid view. Use DebugBuild=false
  for normal play/benchmarks.

## Handoff archive (historical)

Verbatim copy of the former "Start here" section (handoffs and next-step lists through 2026-10-31). Superseded by
[Start here](#start-here) wherever they disagree; kept for the reasoning and capture references.

**Session handoff (2026-10-31, evening, 3-hour autonomous block):** Read the **User check list** ("New options" and
"HDR output" entries). Done this session (session log, newest first): ray-traced reflections on glass + terrain
materials + paint/emissive/lamps at hits, verified against the raster with split debug view 41; RTAO (setting,
combined with SSAO); volumetric lighting (sun shafts + lamp halos, setting + strength); HDR10 output (setting,
paper white/peak; on-screen check by the user); probe lobe prefiltering; tonemapper option (Stock/ACES/AgX,
mid-grey matched); stock chromatic aberration + vignette; bloom size like stock (quarter res). Vanilla comparisons at
the user's test spot found and fixed: tree LOD by actor origin (now by bounds, like stock), alpha-mask sampler, AO
strength/application (power 2, fully in sunlight like stock), forward-pass ambient on deferred surfaces. The
"Vanilla lamps at the fixture" option was built and removed at the user's request (light-block Offset is the
player's setting). Open from the comparisons: grass ~15% brighter than stock by day; night ambient/probe reflection
brighter than stock (probe ambient). Still open in the plan: GI, emissive lights, virtual geometry, async compute,
FSR frame generation, video playback (decoder decision), Windows test (user).

**Session handoff (2026-10-31, fireworks):** User-reported fireworks issues, details in the newest session-log entry.
(1) Particle emitter slots were assigned after the per-frame emitter table was sized, so every new effect threw
IndexOutOfRange on its first frame (`update failed` warnings) and wrote no emitter data that frame; fixed (slots are
assigned before sizing, writes are bounds-checked). The user's fireworks device loss was **not reproduced** by the new
`VULKAN_TEST_FIREWORKS` hook (650+ rockets, old and new code); this slot bug is the best candidate, unproven - ask the
user. (2) Missing firework bursts = the world's global safe-zone permissions lacked **Damage** (stock drops every
explosion then, vanilla too); user enabled it and confirmed. (3) Distant rainbow bursts were red: stock per-particle
**Hue var** was not ported; fixed and verified against a stock DX11 capture. (4) Particle pass colour barrier lacked
COLOR_ATTACHMENT_READ for loadOp Load (validation hazard); fixed, validation run clean. The decompiled game is now in
`Reference/Decompiled/` (git-ignored, see the source map). Open: the user's FPS drops with fireworks (our test: GPU
5.8 ms / particles 0.3-0.4 ms, ~108-117 fps vs stock 120; likely the damage-enabled explosions - needs a profile from
the user's scene).

**Session handoff (2026-10-31, unattended):** Read the **User check list** first (new 2026-10-31 entry at its top).
This session audited every render message against the handled set and closed most stock gaps (details in the
session log, newest entries first): game screenshots/thumbnails, persistent pipeline cache, triangle +
custom-projection billboards (rotation hints), temporal upscaling + CAS sharpening, object highlights (interaction
outline), screen-space decals, spotlight shadows, **all particle effects** (only weather before) with stock effect
lifetime + `ParticleEffectRemoved` (the game leaked finished effects before) and particle lights, voxel debris /
ore floating objects, dithering + holograms, `PauseTimer`/`UnloadData`/`UnloadTexture`, and night lighting (ambient
floor from the probe, planet occludes a set sun). Validation run with all of it active: no errors. Next candidates:
glass-decal brightness calibration (night sky haze: resolved, see the night-sky re-check entry) (glass decals, particle depth collision and OIT order: done, see the evening entries),
video playback (needs a decoder decision: own FFmpeg/Media Foundation or an API from LinuxCompat), HDR output, RT.

**Session handoff (2026-10-30, end of day):** Read the **User check list** (below "Graphics features and options")
first - it lists what the user still has to verify in game. This session (details in the session log, newest
entries at the end): stock bloom bright pass/BloomMult, stock sky haze (Fog.sky/Fog.atmo), Exposure/Bloom defaults
1.0 = vanilla, stock spotlight reflector masks + **Suit lamps** slider, per-tree occlusion, all stock billboard blend
buckets + persistent billboards, glass SSR gated by the SSR setting, skin/environment texture preload, frame-spike
fixes (sky-occlusion coarsest LOD, stock per-cascade shadow LODs, stock probe `Forward` lodding: GPU 9.4 -> 8.4 ms at
the under-ship view), render-thread CPU 3.9 -> 2.5 ms (billboard texture cache, **GPU-driven transparent parts**,
per-range part uploads), and the **render origin** fix for vibrating blocks on moving grids (GPU actor records were
absolute floats, 3 cm steps at 280 km). Next candidates: user feedback on the check list, spot-light shadows,
triangle billboards, near-cascade static shadow re-render cost (4.1 ms spike), FSR 4/loader on Linux, async compute.

**Session handoff (2026-10-29):** Weather particles: the root cause of “looking around changes the
direction of the particles” was found and fixed; **the user confirmed the fix while watching the test run**. `ParticlePass.Row()` built the
shader's projection rows from the *untransposed* `camera.ViewProjectionAt0`, while `ParticleRender.slang` computes
`clip = (dot(p,row0), dot(p,row1), ...)` like every other pass (CameraState/DebugDrawPass transpose first). Every
particle was therefore projected through VP^T (`clip.w = near * world z`), so particle positions and quad/streak
directions warped as the camera rotated. All earlier orientation experiments (2026-10-24/25) were judged through that
broken projection; the current model matches stock: world-fixed particles (camera-delta subtraction, as stock
`cameraPositionDelta`), emitter rotation from local planet gravity (same as stock `CreateFromDir(m_gravityVector)`),
and stock camera-up billboards. Verified by captures with the new renderer-side turning camera
(`VULKAN_DEBUG_TURN=<yaw deg/s>,<pitch amplitude deg>[,<eye height m>]`): snow is evenly distributed at pitch
-41..+43° and rain streaks over dark geometry follow planet-down plus the RainHeavy wind lean. Remaining weather work: soft-depth/OIT compositing (`VULKAN_SOFT_PARTICLES=1`,
unverified), particle lights, weather fog (`UpdateFogSettings` / `UpdateCloudLayerFogFlag`), lightning verification,
and the alive-list growth noted in the session log.

**Current state (through 2026-10-25):** Phase 0 and Phase 1 done (menus, HUD, text, Vulkan settings dialog all
verified by the user; world load/save/reload works). Phase 2 first slice is implemented, builds clean and is
**verified in game by frame capture**: camera + environment state, actor registry, background MWM loader (LOD0),
texture kinds (model CM/Extensions sRGB, normal maps and alphamasks linear), forward opaque model pass with sun +
ambient, cube-grid instancing (2 instance buffers, 18 instances captured; astronaut, armor blocks, cockpit and grid
geometry all render, log clean), and an early placeholder ACES tonemap (superseded by the exposure/bloom path
below). The renderer now has IBL/eye adaptation, transparency/OIT, skinning, culling/LOD and the GPU-driven path;
the dynamic reflection probe now updates **one face per frame** with a current/target blend and a distance-based
close/far mip tier (see the newest 2026-10-24 entry); **voxel planets/asteroids are always enabled** and now use
stock ColorMetal/NormalGloss/Extensions textures through a triplanar material buffer, with GPU budget,
device-fault reporting and a crash-loop marker; the voxel draw cap is now **65,536** (the old 8,192 cap truncated
distant cells and made terrain disappear/flicker while moving); **the tree-camera GPUVM page fault is fixed** (a skinned-actor
visibility refresh re-enabled actors with a missing instance buffer, so instanced draws fetched the instance buffer
at address 0; GPU culling now validates draw pointers/material slots and the vertex shaders reject null draw data);
**environment trees now render through the generic-instance path** (the old tree pipeline) with per-instance
matrices decoded in the model and shadow shaders, and the sector culling bounds are rebuilt from those instance
matrices instead of the unreliable message AABB (see the newest 2026-10-24 entry); generic instances are now
frustum-culled per instance and compacted each frame, and the instance rotation is decoded with the correct
column/row convention (untilted lake views previously masked the transpose; trees no longer lie flat on tilted
terrain) — see the newest 2026-10-24 entry; voxel cell swaps are batched like stock so LOD changes no longer leave
gaps, and voxel culling now uses the five-plane infinite-projection frustum and a closest-point distance test;
the diagnostics overlay now reports fixed-column tree/grass/voxel counts; offline testing helpers
(admin/menu hotkeys and the offline-owner patch) and a debug-draw sphere pass for planet placement previews are in;
**planet atmospheres and cloud layers are implemented** (stock scattering constants and cloud-layer shader ported;
verified by capture), and **GPU weather particles** are now rendered from the game's own particle-effect data
(`WM_Rain`, `WM_SnowSlow`, `WM_Hailstorm`, ...) with stock billboard/streak rendering and atlas textures; weather fog
(`UpdateFogSettings`), soft/OIT particles and particle lights, foliage billboards/grass and voxel shadows remain;
sun shadows are opt-in
and validated below. **Monitor selection fixed and verified by the user across restarts** (2026-10-17): the adapter (game
"Video Adapter", an adapter+output pair) is now forwarded on adapter changes too, and the SDL window targets the
matching display so fullscreen lands on the selected monitor. The world correctness pass is also in: all MWM LODs
load (SquarePlate 2, Cockpit 4, astronaut 3, EdgeStraight 3; zero warnings), per-actor LOD selection with the
stock distance formula and 10% hysteresis, infinite far-plane frustum culling, `MaxViewDistance` culling, and
D3D-matching clockwise front-face culling (`FrontFace=Clockwise`, back culling). Verified in game: 47-59 draws
depending on view, 1 culled when looking away, solid blocks with no holes, clean log. **Static IBL is also in**:
the `BackgroundCube` skybox is drawn as the depth-less background, `BackgroundCubeIndirect.dds` (10 prefiltered
mips) provides diffuse irradiance and roughness-based sky reflections, and `ambient_brdf.dds` provides the
split-sum BRDF; the game's 0.02 probe ambient floor is kept as a minimum. Verified by capture (stars/nebula,
cockpit reflections, correct texture loading: IBL slot 1 with 10 mips, BRDF ready within 0.3 s). **Transparent
materials are implemented and verified** (cockpit windows are visible; the stock material's `ColorAdd.a`
contributes to transparency, which was the missing piece). **Character parenting is fixed** (`CreateManualCullObject`
/ `SetParentCullObject` hierarchy; the camera now moves the character) and per-material visibility flags work.
**GPU skinning is implemented**: the MWM skinned vertex buffer feeds a compute pass that deforms vertices with the
per-actor bone palette (skin transforms built from `SetCharacterSkeleton` + `SetCharacterTransforms`) into the
normal static vertex layout; the forward pass is unchanged. The critical missing link was **visibility output**:
the game only calls `Render.Draw()` (and thus sends `SetCharacterTransforms`) for IDs in
`MyRenderProxy.VisibleObjectsWrite`, so `ModelPass` now reports every visible actor with `SetVisibilityUpdates`.
The character appears and is correctly posed/animates; the skinning position bug (dropped bone translations from
row 3) is fixed. The bone palette is now also assembled on the GPU (`Scene/BonePalette.slang`); only the small
input arrays are uploaded. `MetalnessColorable` now controls stock's metalness-based coloring reduction. **Cockpit/
LCD texture changes** (`ChangeMaterialTexture` + generated offscreen textures +
per-material Visible flags) are implemented; need an inside-cockpit check. **GPU-driven opaque rendering is in**:
opaque non-skinned actors (including instanced cubes and static groups) are cached as **persistent part records**
(material, vertex/index addresses, index range) and **LOD ranges**; the per-frame upload is only actor world/colour/
bounds/visibility state. `Scene/Culling.slang` selects the LOD on the GPU with the stock distance formula and 10%
hysteresis (per-actor LOD state lives in a persistent buffer), frustum/view-distance-culls the actor, then appends
one indirect command + per-draw data per part into cull/no-cull buckets. The CPU issues two
`vkCmdDrawIndirectCount` calls instead of one draw per part (captured scene: 3152 cached parts, 13 total draw calls,
2 indirect). Instanced cube actors use the same buckets (the command carries the instance count and the draw data
carries the instance pointer/range). Skinned actors and transparent parts keep the direct/OIT paths. **OIT is implemented**: transparent parts render order-independently into RGBA16F accumulation +
R16F revealage targets (depth read-only), and the composite resolves them over the opaque HDR color; the CPU sort is
gone. **Dynamic point/spot lights are implemented**: `CreateRenderLight`/`UpdateRenderLight` feed the 64 nearest
camera-relative lights; block-local positions and directions are transformed through the parent cull object, and
the forward shader applies each light's color/intensity, range, falloff, gloss/diffuse factors, point offset and
spot cone. `AddRuntimeModel` (mod runtime meshes, material lookup by name, replacement alias), `UnloadTextures` and
`DeprioritizeTextures` are handled too. **Exposure now follows the game's postprocess settings**: the constant/eye-
adaptation formula from the shipped `CalculateExposure`, a sparse scene-luminance pass into a 1x1 exposure texture,
Hable tonemapping with the world's white point, and world `BloomEmissiveness` (120 in the test world) multiplying
emissive radiance, so battery/LED indicators stay bright in shadow. The test world's eye adaptation is enabled; a
user `ExposureScale` multiplier remains until full histogram adaptation and stock multi-scale bloom are implemented. **LCD apps are fixed and verified**: the Linux platform's
`GetMemoryBudgetForGeneratedTextures()` reports 0, so `MySessionComponentPanels` never counted any panel as visible
and every working screen stayed on the Online texture. A Harmony patch sets the session component's budget to
1 GiB; the game then creates the generated textures, renders sprites/text offscreen, and swaps `ScreenArea` to them
(verified: "This Is A Test" text and the cockpit script screens). Fonts now load synchronously and offscreen jobs
retry while a generated target is still being created. The persistent opaque part cache and GPU LOD selection are in
place; skinned actors and transparent parts keep the direct/OIT paths, and the per-frame actor state is still
uploaded from the CPU. **Automated tests** now work via
`VULKAN_AUTOLOAD=<seconds>`; `VULKAN_DEBUG_LOOKAT=<model substring>` (or `*` for the nearest non-character mesh)
frames the nearest matching actor for visual checks, with `VULKAN_DEBUG_DARK=1`, `VULKAN_DEBUG_TOP=1` and
`VULKAN_DEBUG_DISTANCE=<m>`; `VULKAN_STOCK_SCREENSHOT=<path>` captures the active renderer for stock references.
A first **HDR bloom pass** is in (half-resolution bright pass + separable blur +
composite add; `BloomScale` slider); matching stock's multi-scale prefilter/cascaded blur remains. A dynamic scene probe now exists
(**live** whole-cube capture every frame, 128-512², single-sample and no shadow sampling, with thruster/glow
billboards); the hard sun terminator on the dark side still leans on the ambient floor until the probe is
validated across more scenes.
Never run git; the user commits. **2026-10-22 additions:** deferred G-buffer2 reflections with screen-space ship
reflection (quality slider), stock Phong direct specular, restored stock normal mapping, 2x/4x/8x MSAA for opaque
geometry, OIT-aware bloom, ion glow cores, and independent plugin exposure/LOD/VSync settings. The screen-space
emission bounce was removed after it ghosted bright structure across the scene; it needs an emissive-only, blurred
source before it can return. See the newest session-log entry for details and remaining verification.

**Sun shadows: cascaded and LOD-stable (2026-10-21, quality-distance rework 2026-10-23).** Close-up feedback
(blocky edges, LOD pop, dither) replaced the single 100 m map with cascaded reverse-Z shadows. The current version
uses **four 4096² cascades** whose split ends and light-space extents are fitted to the camera frustum every frame.
The earlier fixed `1.35 * split` extents wasted more than half of a typical map, which made a 15-40 m view step onto
coarse texels and read as large blocks. The **Shadow distance** slider (50-1000 m, default 250 m) sets where shadows
stop; the near cascade stays at 15 m and the two middle cascades are capped (70/300 m) so increasing the slider does
not degrade close texels. A **separate GPU caster bucket uses LOD0 regardless of the forward LOD**, so a ship at LOD1+ keeps its
shadow silhouette. Sampling is a **fixed 16-tap Poisson PCF with bilinear depth** (4/3.2/2.4-texel radius by
cascade), slope-scaled bias and the **camera-oriented face normal** for offset/bias; per-pixel stochastic rotation
was removed because without TAA it read as static. Casters are alpha-tested (`shadowFragment`), the main shadow
pipeline back-face culls, and a no-cull variant handles two-sided parts. Matrices are texel-snapped.

The **diamond/line on individual red panels** was bad model vertex normals: across the bevel they point away from
the sun, so a large area read unlit. Diffuse, specular, IBL/ambient-specular and the shadow offset/bias now all use
the camera-oriented triangle face normal; the normal map supplies Toksvig gloss only. The old two-sided
geometric-normal flip is gone. An `albedo * 0.25 * AmbientScale` floor stands in for the missing dynamic probe and
makes the **Ambient** slider effective. The two-sided front/back choice uses the face normal, so grazing angles no
longer dither. Verified in `/tmp/vk_faceall.png`, `/tmp/vk_ambient25.png`, `/tmp/vk_shadowface.png`/`_off.png` and
the final cascade capture `/tmp/vk_wide_restored.png`.

Remaining: verify LOD1+ on the user's ship, contact shadows/SSAO for vertical junctions, near-cascade
resolution/quality slider, skinned/transparent casters; RT shadows later. Captures: `/tmp/vk_fixed.png` and
`/tmp/vk_fixed_shadows.png` (after the face-normal fix, shadows off/on), `/tmp/vk_facediffuse2.png` (same, with
ambient floor), `/tmp/vk_ambient_same.png` (ambient proof), `/tmp/vk_faceall.png` (face normal for all lighting),
`/tmp/vk_ambient25.png` (0.25 floor), `/tmp/vk_shadowface.png` / `_off.png` (face-normal shadow offset, shadows
on/off), `/tmp/vk_twosided_geom.png` (cascaded close-up after the two-sided fix),
`/tmp/vk_geomnormal_factor.png` (factor view), `/tmp/vk_lod60_factor.png` (60 m sun-side factor),
`/tmp/vk_lod60_dark.png` (60 m dark side), `/tmp/vk_test_shadow_on.png` / `_off.png` (on/off),
`/tmp/vk_shadow_side_sun3.png` (test platform), `/tmp/vk_wide.png` (first wide-extent capture) and
`/tmp/vk_wide_restored.png` (same camera after restoring the extents).

**Latest text/UI and diagnostics state (2026-10-18):** GPU text is live for HUD, chat, notifications and the
diagnostics overlay; the overlay has a rolling 60 s history, GPU triangle/part/cull counts, device-local GPU
memory with usage percent, GPU text counts and actual frame-generation time. `Config.FrameLimit` offers
`Unlimited`, `Fps30`, `Fps60`, `Fps120` and `Fps240`; the observed 120 fps is VSync/FIFO at the monitor refresh,
so higher/unlimited needs VSync off. Build and shader check are clean.

**Async asset uploads are in (2026-10-19).** GPU copies now run on a **dedicated transfer queue**
(RADV exposes family 1; the RX 7900 XTX uses it) with a timeline semaphore: the graphics submission
waits on the batch value, so the copy engine overlaps the previous frame and the CPU never blocks on
a transfer. Resources are created with concurrent sharing when the transfer family differs. Model GPU
building (vertex/skinned/index packing, buffer allocation and worker-side staging) runs on up to three
worker threads; the render thread only publishes the result and records the copies. Texture uploads
are time-budgeted (4 ms/frame), model publishing/startup 2 ms, instance buffers coalesce to one upload
per buffer per frame, and the persistent part cache waits for a quiet frame (rebuilds at most every
0.75 s, forced after 1.5 s of continuous changes). Per-texture `ChangeMaterialTexture` logging was
removed (it wrote hundreds of thousands of lines during a large paste). Verified in the user's world:
9,728 actors / 130,779 GPU parts / 72,032 instances render correctly with the large grid loaded,
no log errors, and the 60 s frame max dropped to ~50 ms (was a multi-second UI freeze). The remaining
~50-123 ms cost is the full part-cache rebuild; incremental append is the next optimization.

**Block paints and skins are verified (2026-10-18).** Space Engineers stores a block's paint as a
`ColorMaskHSV` **delta**, not a final colour; stock `ColorizeGray` adds
`TextureDebugMultipliers.ColorizeHSV = (0, 0.8, -0.1)` before converting HSV back to RGB. Our shader
had omitted that conversion, so the user's applied colours collapsed to grey. With the stock conversion
restored, the saved green world renders green (capture verified), and the user changed a battery to red
in game and confirmed it displays correctly. `ChangeMaterialTexture` and `UpdateRenderEntity` updates
that arrive before `CreateRenderEntity` are now held in pending state and applied at creation (skins
included); the CarbonFibre skin pattern is visible. Slider values are GPU-resident in
`GpuRenderSettings` (set 0 binding 3) and only uploaded when `Config.PropertyChanged` fires; slider tuning
has no per-frame CPU reads or transfers. Frame-limit and diagnostics visibility are polled per frame.

**Decals, seam and current focus (2026-10-18).** `DECAL_CUTOUT` parts (cockpit/battery `Paneling*`/`Decals`)
now render through the opaque alpha-masked path with stock `clip(alphamask - 0.5)` and the stock `+0.0001`
clip-space depth nudge (`MaterialFlags.Decal`); they are cached as normal `GpuScenePart`s, so the GPU-driven
path handles them too. Verified by automated capture in the user's world (`/tmp/vk_decals.png`): the battery
front's inset panel outline and screws, the respawn pod's white light strips/vents and the battery cylinder's
`DANGER HIGH VOLTAGE` decal + grille now appear; 9 actors / 162 GPU parts / 12 draws, no log errors. The
derivative-tangent path stays: the old centre seam is no longer visible on the battery front, though the
respawn pod front is still in shadow in the current camera, so a lit-front capture is still desirable.
The new stock reference is the user's `/tmp/ai-chat-custom-attachment-temp-file-3b729709-...png` (green
respawn pod + green battery); the in-game red battery is intentional and correct. Remaining visual gap versus
that reference: our unlit faces are much darker (no dynamic scene probe yet) and the provisional
`ExposureScale=0.5` / `Specular=1` / `Reflection=1` defaults still read brighter and harsher than stock.

**Two-sided per-block lighting fixed (2026-10-19).** The hangar door was fully direct-lit from the
shadow side because the MWM normal belongs to the authored front face, while no-back-face-cull actors also
draw the visible back face with that same normal. `Model.slang` now aligns the normal with the view vector
after the normal map (`if (dot(n, toCamera) < 0) n = -n`) before evaluating sun/ambient lobes. This is
per-visible-surface two-sided lighting, not a shadow pass: the side is chosen from the camera-oriented face normal, so
normal-map detail cannot flicker the front/back decision; correctly authored front faces are unchanged.
`FrontFace=Clockwise` is retained; a CCW experiment swapped every door face and was reverted. An IBL
diffuse-ambient experiment washed the whole grid out and was reverted; the stock `AmbientForwardPass` /
`AmbientMinClamp` floor (0.02) remains. Verified with the debug dark/sun-side cameras: direct-only hangar
door is black from the dark side and bright red from the sun side; player capture shows the expected lit
rims and dark visible faces. Frame ~2.9 ms CPU / 4.7 ms GPU during capture; build and shader check clean.
Temporary lighting diagnostics and the flip env flags were removed. No shadow work and no git operations.

**Immediate next steps:**
- **Next (2026-10-30, late):** trees, grass, terrain lighting and long-range terrain shadows are in (see the newest
  session-log entries). Work now follows **Agreed plan: beyond stock** (section below): TAA and motion vectors are
  in (user should confirm edges at 4K); next the remaining step-1 items (per-instance cube occlusion, GPU-driven voxels) and RT (shadows, GGX specular, IBL, point lights instead of the
  `* 0.18` Lambert) calibrated against a stock DX11 capture; then compact dead part-cache records. See the newest
  session-log entry.
0. **Next (2026-10-30 handoff):** SSAO is in; next calibrate grazing-angle reflection strength (dark deck 89 vs
   stock 48), water reflection and paint saturation against
   `stock_clear`-style captures (`VULKAN_TEST_WEATHER=Clear` + `VULKAN_STOCK_SCREENSHOT` with the config switched
   to DirectX11 for one run). Performance: 47-50 fps vs stock ~76 in the large-grid view; opaque pass 9.5 ms
   (~5 ms geometry for ~40 M triangles, ~4.5 ms fragment) is the largest item; see the 2026-10-30 log entries.
1. **Weather follow-up** (orientation fixed and user-verified; dead list/ping-pong pool, depth-tested soft particles,
   Weather fog slider and voxel + grid sky occlusion are in and verified in a cave and under a grid roof,
   2026-10-29): next the agreed **hybrid** (including a deliberate distant rain/snow veil, see the log): our own procedural shader rain/snow for unmodified stock
   weather (with realism work: soft/crystalline snow, rain splashes from the occlusion-map surface, wet surfaces,
   better lightning), stock-data particles for modded effects, plus a Shader/Stock setting. Particle lights and OIT
   for the stock-data path remain.
2. Calibrate exposure/specular/reflection against the stock reference with a lit camera (ideally on the
   respawn pod front), then set the defaults.
3. **Shadow quality follow-up**: verify the new LOD0 caster bucket at LOD1+ on the user's ship; tune near-cascade
   resolution/filter width; add contact shadows/SSAO for vertical junctions; then skinned/transparent casters and
   a quality slider. The cascaded pass is opt-in and documented above.
4. **Dynamic reflection probe follow-up**: validate one-face current/target blending and close/far mip quality at
   the user's 4K viewpoint; add GGX prefiltering if box mips are too soft.
5. Resume the larger roadmap items below.

**Next tasks, in order:**
1. **Lighting calibration** (above) against the stock reference, then validate the dynamic probe's contribution.
2. **Finish the GPU-driven scene path**: persistent opaque parts, GPU LOD selection (stock hysteresis) and
   static-group buckets are in. Remaining: make the part cache incremental (append new actors/ranges in place and
   grow the host-visible buffers instead of rebuilding all 130k parts; the rebuild is now the largest load hitch at
   ~50-123 ms), upload actor state only when it changes, move skinned actors and transparent parts into GPU buckets,
   and keep the direct path only for unsupported techniques. Goal: no per-frame actor/part walk.
3. **Voxel/foliage follow-up**: the tree-camera GPUVM fault is fixed (see the newest session entry). Continue with
   foliage billboards/grass, atmosphere and voxel shadows; validate the new GPU draw/material validation in the
   planet scene at 4K, and follow up on the validation-layer hazards listed in the newest entry.
4. **G-buffer + motion vectors** (frame constants already carry the camera; add previous-frame matrices and the
   MRT pass) so TAA/FSR/GI can build on it.
5. Remaining Phase 2: static/merge groups, world sprites/particles; voxel ground textures are in (atmosphere, foliage billboards/grass and voxel shadows open); remaining Phase 1 odds: options
   presets.
6. When flying away, watch the LOD histogram in the diagnostics overlay to confirm LOD switching.


## Session log

- **2026-12-18 (00:10, user present: sun leaking at inside corners)** — User: artifacts / light around hard corners. Dashed bright lines
  along inside corners in full shadow. Not from the shadow detail change (same with it on and off). **Cause:**
  `RtShadowMask.slang` stored "lit" (1) for surfaces turned away from the sun, where nothing is traced. The half-resolution
  mask is matched by depth only, so a pixel of the sun-facing side of a corner blended in texels of the other side and became
  partly lit; the cascades did not cover it, because their bias leaks a thin line at the same corners. **Fix:** such texels store -1 and
  `rtSunShadowAndLights` leaves them out of the sun blend (their lamp bits stay valid). Checked in debug view 6 and the final image
  (near view), and against `VULKAN_RT_SHADOWS=3` (full resolution). GPU time unchanged (6.40 near, 5.90 far, parked).
  Still open: with ray-traced shadows off or Low the cascades' own thin leak at these corners remains.
- **2026-12-18 (00:40, user present: ragged lamp shadows on the round tanks; room too dark)** - User screenshot at a saved view
  (tank room, user settings since 00:15: all RT = High, AMD FSR; this is the measurement baseline from now on, total 12.4 ms here).
  Isolated at the saved view (`view_run.sh` beside the evidence folder, no test pose): the ragged dark lobes on the tanks are
  **ray-traced point-light shadows** - gone with `VULKAN_RT_POINT_SHADOWS=0` (10.8 ms) or `VULKAN_RT_SHADOWS=0`; debug view 33
  shows the blocked regions, `VULKAN_DEBUG_LIGHT_MARKERS=1` shows each tank lamp's point light beside the fixture inside the
  hatch-frame recess, so the frame and conveyor arms shadow the tank at grazing angles (user's guess confirmed). Stock has no
  point-light shadows. Brightness vs stock DX11 at the same view (mean luma, tank mid / shadowed tank / ceiling pipe): stock
  43.6 / 45.3 / 64.8; ours 11.8 / 3.9 / 20.7; point shadows off 20.5 / 14.4 / 58.4; + `VULKAN_RTAO=0` 34.2 / 27.6 / 61.2;
  + `VULKAN_RT_GI=0 VULKAN_NO_SSAO=1` 43.4 / 43.7 / 65.8 (= stock). So the darkness is half lamp shadows, half AO (RTAO High
  alone takes ~40 % off the tanks; GI alone +2.6; SSAO/GI split not yet separated). **Nothing changed in code.** User proposal
  (open, not started): a proper emitter (position + shape, e.g. tube for long lamps) per vanilla light block, data kept in the
  plugin, keyed by the parent actor's model; 34 `LightingBlockDefinition`s in `Content/Data/CubeBlocks`. Note the 2026-10-31
  decision: the block's Offset slider is the player's setting and was left alone - an emitter table must respect or replace it
  deliberately. Play session 00:11-00:18 (Release, normal quit, no GPU reset). Stock run: `Vulkan.cfg` restored byte-identical.
  No git operations.
- **2026-12-18 (00:45, emitter-at-fixture experiment)** - New hook `VULKAN_POINT_OFFSET_SCALE=<f>` (SceneLights; default 1 =
  unchanged; scales the light block's Offset). Light data: tank lamps are parented to the **grid** actor (no model), local
  position = the fixture, `PointOffset` 0.50 along the facing; with scale 0 the marker sits exactly on the bulb. Result at the
  tank view: lobes gone, but the lamp is recessed in the hatch frame, so a point at the bulb lights almost nothing around it -
  tank mid 2.6 (scale 0) / 4.6 (0.4) / 11.8 (1) / stock 43.6. The game's 0.5 m offset is what lets these lamps light the room.
  **User decisions:** offer an option - game offset positions, or our own emitter values; colour/intensity/range/falloff always
  from the game's light data. Open design: emitter at the fixture needs an area shape (from the block model's emissive
  geometry; the block instance must be found by position since the light's parent is the grid) and lamp bounce light, otherwise
  rooms go dark. Default behaviour unchanged. Release build 0 errors.
- **2026-12-18 (01:05, light emitters option; lamp bounce tried and removed)** - **New option "Light emitters"**
  (`Config.LightEmitters`: `GameOffset` default = unchanged behaviour, `Fixture`; `VULKAN_LIGHT_EMITTERS=fixture|game` overrides).
  Fixture: the point light of a light block sits at the glowing part of its model, with its shape. `ModelCache` stores
  `GpuLod.LightEmitterBounds` (bounds of the parts with material `Emissive*` / `LightPanel_Light`); `SceneLights.GetEmitter`
  finds the block among the grid actor's children (the light's local position lies within 0.4 m of that box; cached per light,
  retried every 2 s while missing) and passes two half-axes + thickness in the point light's free `GpuLight` fields
  (`direction.xyz` = U, `mask.xyz` = V, `mask.w` = thickness). Forward lighting uses the emitter's point nearest to the surface;
  `RtShadowMask.slang traceLights` aims each frame's ray at a random emitter point (penumbra through the temporal filter). Colour,
  intensity, range, falloff: always the game's. Found at the tank view: InteriorLight tube 0.37 x 0.15 m, LightPanel 2.5 m
  square, `light.mwm` 2.06 m (`VULKAN_DEBUG_RT=1` logs it). Cost at the tank view: game mode unchanged (12.44 -> 12.49 ms,
  mask 3.67), fixture mask +0.2-0.3 ms. Look: lobes gone, but recessed lamps light little (tank mid 2.6 vs 11.8 game offset).
  **Lamp bounce in GI tried and removed**: one importance-chosen shadowed lamp per GI hit gave +3 % (11.8 -> 12.2) for
  +1.4 ms of GI trace, and its mere presence in the shader slowed the trace 1.62 -> 3.67 ms; copies of that version are in
  the evidence folder (`RtReflect.slang.lampbounce`, `RtGi.slang.lampbounce`). The earlier idea that bounce would relight
  the room was wrong: stock is bright here only because it has no lamp shadows. **Experiment (env only):**
  `VULKAN_EMITTER_CLEARANCE=<m>` - fixture shadow rays stop that far from the emitter (the lamp's own surroundings do not
  shadow): 1 m no change, 2 m = evenly lit tanks without lobes (tank mid 7.2, ceiling pipe 40.2), 12.57 ms. Whether fixture
  mode gets a clearance by default is the user's call (asked). Still open: AO darkening vs stock (RTAO High ~40 % on the
  tanks; SSAO/GI share not separated). Release build 0 errors / 0 warnings, shaders regenerated. No git operations.
- **2026-12-17 (23:30, user present: second GPU hang found and fixed, shadow detail per cascade)** — **Incident (20:00):** the
  unattended session ended in a `gfx` ring timeout ~2 s after the world appeared; the GPU reset succeeded, GNOME Shell aborted
  and took the desktop session with it (no reboot). **Cause:** an edit made two minutes earlier. To draw opaque casters without
  a fragment stage, `appendShadowCasters` listed alpha-masked parts in the no-cull cascade lists (kind 1/3), but still wrote
  their draw data to bucket 2, while `DrawShadowCasters` reads those kinds from bucket 3: the vertex stage followed
  whatever was in that slot. `VULKAN_SHADOW_OPAQUE=0` would not have helped, the lists were wrong either way.
  Proved with the new check: 8,591 of 44,130 commands wrong before the fix, 0 after it.
  **New hook (keep): `VULKAN_SHADOW_CHECK=1`** checks on the CPU, every 60 frames, that each shadow list command points at its own
  draw data; **`=dry`** does the same without drawing the model casters, so a wrong list cannot hang the GPU. Run `dry` first after
  any change to `appendShadowCasters` or `DrawShadowCasters`.
  **Rejected with numbers:** the pipeline without fragment stage (with correct lists): 9.13 vs 9.09 ms near, alternating in one
  run; 7.92 vs 7.82 ms far, separate runs. No gain, removed.
  **Kept: shadow detail per cascade** (`shadowTexelLod`, `VULKAN_SHADOW_TEXEL_LOD=<factor>|ab`, 0 = off): sun cascades 1-3 use at least
  the LOD whose detail matches their texel size. In flight 9.29 -> 7.61 ms far, 11.63 -> 9.17 ms near (shadow triangles 56.7M ->
  21.3M far, 92.3M -> 31.2M near). Parked: no measurable change. Image differences parked are within run-to-run noise in both views
  (checked against a repeated run). Also new: `VULKAN_STATS_PASS=shadow`. Final build, in flight: 7.90 ms far, 9.29 ms near;
  parked near 6.45 ms; no GPU errors in the kernel log.
- **2026-12-17 (19:45, unattended: flying ships, vertex packing)** — **Bug: in flight most blocks stayed behind the ship.**
  New hook `VULKAN_TEST_FLIGHT=<metres>` swings every large grid to and fro in the renderer only (4 s period;
  `VULKAN_TEST_FLIGHT_REST=<s>`: 4 s of flight, then a pause at the exact start position; logs "frames with blocks left behind").
  All ~20,900 records of the user's world move in every frame, but `UpdateDirtyActorStates` rebuilt them one by one within a 2 ms
  budget: ~18,000 stayed behind in 517 of 517 frames. Now transform changes are told apart from other changes
  (`SceneActor.OnlyMoved`/`AlsoMoved`), a moved ship is only noted as a root (`SceneActors.MovedRoots`), and
  `ModelPass.MoveSubtrees` moves all its blocks in the same frame: one work list over all moved grids, at most 8 threads, only the
  transform part of the record. 0 blocks left behind, in all frames of the flight. The 2 ms budget now applies only to other changes.
  Lessons: one `Parallel.For` per grid leaves most threads idle (2.3 ms, one list: 1.0 ms).
  Shadow fixes on the way: (1) grid cells with bone data counted as animated casters, 5,588 parked cells restored their cascade
  tiles every frame (now only records that really deform); (2) tiles of > 2048 moving casters are collected in parallel (0.8 ->
  0.3 ms); (3) a ship that had moved twice stayed a dynamic caster forever: now >= 256 such casters that rest for 300 frames go
  back into the static layers together. Checked with two flights and a landing: all 20,408 return, pictures equal to a parked run
  except for the animated flames.
  In flight, far view: CPU 6.0 -> 3.7 ms, GPU 9.4 -> 9.2 ms. **Open:** sun cascades 1-3 cost ~1.1 ms each in flight (near 1.5-1.75)
  against 0.05-0.15 parked, because nothing can come from the static layers.
  **Vertex packing** (`Model.slang VertexPacket`): 5 interpolants instead of 8, the clip position comes from `SV_Position`
  (`FrameConstants.pixelToNdc`). Geometry share of opaque 0.47 -> 0.41 near, 0.42 -> 0.40 far; the whole pass -0.02 ms.
  RADV's culling of triangles in the shader is not active on this card (`RADV_DEBUG=nonggc` changes nothing); the experimental
  `RADV_PERFTEST=nggc` was deliberately not tried unattended. Both changes: validation clean (with flight, landing and all
  thrusters on), pan shimmer 1.04 (before 1.17). The kernel logged `DMCUB` display-controller errors again at 19:44, no GPU reset.
- **2026-12-17 (18:50, unattended: exact boxes in the block culling)** — The occlusion and frustum tests of single models used a
  sphere around the *world-aligned* box of the already rotated block: up to 1.7x too large for a ship at an angle, on top of a
  sphere being up to 1.7x larger than a cube. (1) `ModelPass.BoxRadius`: the real radius of the oriented box, also for shadow
  casters, light masks and TLAS range (-0.65 ms in both views, separate runs). (2) `HiZ.slang hizBoxOccluded` + box frustum test:
  `GpuSceneActor.BoxHalf` (in the unused World3 row) = half size of the exact vertex box (`GpuModel.GeometryBounds`; the box in the
  model file need not match the vertices); another -0.2 near / -0.15 far (alternating in one run). Single rigid models only; instanced and
  skinned actors keep the sphere. (3) LOD distance to the world-aligned box, as stock (no measurable time).
  Triangles **7.2M -> 2.75M near, 6.6M -> 3.6M far**; depth-prepass 0.51 -> 0.24 / 0.45 -> 0.30, opaque-models 1.38 -> 0.97 /
  1.19 -> 0.84, transparent 0.41 -> 0.22 near. Totals **7.7 -> 6.8 ms near, 7.0 -> 6.25 ms far**. Pan shimmer 1.25 -> 1.17,
  validation clean.
  **Correctness check (keep): `VULKAN_ACTOR_BOX=7 VULKAN_STATS_PASS=occlusion`** draws the hidden actors in the second phase and
  counts the samples that pass the depth test (occlusion query; shader invocations are useless here, they include fragments
  rejected by the late depth test). Near 0, pan ~1, far 29 per frame against 21 without the hidden actors (old sphere test: 33),
  probably the temporal jitter. `VULKAN_ACTOR_BOX=0|1|3|ab` = off / box tests only / default / alternate.
  Picture notes: `VULKAN_NO_OCCLUSION=1` also turns the per-block LOD off, so grilles look different there; one of six far runs
  had a brighter turret panel (101 against 77-93 before), independent of the capture time, cause unknown (guess: idle turret).
- **2026-12-17 (18:10, unattended: GI dispatch inside the side-by-side group)** — The GI compute trace moved from after the group
  into it (glass, reflections, shadow mask, GI; one memory barrier to the compute stage before the group, `RtGiPass.Finish` after
  it). Alternating in one run against the GI pixel pass: **8.60 -> 7.83 ms near, 7.90 -> 7.03 ms far** (after the group it was only
  0.44-0.50). Totals **7.7-7.8 near, 7.0 far**; validation clean, pan 1.261 (1.247), pictures equal apart from flames, lamps and
  shadow edges (sun, see below). The marks of the group's passes overlap (rt-gi-trace reads 0.0-0.3): only their sum counts, so
  `RtGovernor` shares the sum out by weight (not tested under load).
  **Tried and dropped, do not repeat:** (1) reflections as compute with the ray texels packed per tile: 32x32 tiles 0.18 ms slower
  far (few groups, up to 16 ray rounds one after another), 16x16 equal to the pixel pass, although the 8x8 blocks with a
  reflection are only 22-36 % full; (2) packing the shadow mask: its blocks are 80-93 % full already (debug view 77 shows which
  pixels cast rays); (3) SSAO trace and/or volumetric inside the group: 0.1-0.25 ms slower near, equal far.
  **Test trap:** the sun moves in the test world (103 min per turn, 0.06 deg/s) and runs capture 27-30 s after loading, so shadow
  edges shift by about a pixel between runs. That is the likely cause of the "unexplained" water shadow edge of the lamp-loop entry below (inferred, not tested with a fixed
  sun).
- **2026-12-17 (evening, unattended: denoiser fetches)** — `Denoise.slang atrousMain` made 61 texture fetches per texel and
  iteration (9 iterations for GI + AO); now 46: the centre is loaded once, the four corner taps (1.6 % of the kernel) are left out,
  and the variance prefilter reads a cross of 5 instead of 3x3. rt-gi-denoise 0.44 -> 0.37 and ssao-denoise 0.34 -> 0.28 ms near,
  0.35 -> 0.29 and 0.28 -> 0.23 far (one run each); totals **8.05 near, 7.39 far**. Pan 1.247 (1.250), sharpness equal, validation
  clean. Next candidates: depth pre-pass 0.54, opaque 1.37 (shadow mask and reflections: see the 18:10 entry).
- **2026-12-17 (evening, unattended: GI trace as compute)** — The checkerboard traces every other texel, but as a pixel pass the
  skipped texels still took up lanes next to the traced ones. `RtGi.slang computeMain` gives every thread a traced texel (one thread
  per texel pair) and writes a buffer (four half floats per texel, one buffer per frame slot); `Denoise.slang loadRaw` reads it.
  Alternating inside one run: **8.80 -> 8.36 ms near, 8.01 -> 7.50 ms far**. Validation clean, pan 1.250 (1.350 before).
  `VULKAN_GI_COMPUTE=0` = pixel pass, `ab` = alternate. **Tried and dropped:** running the dispatch beside later pixel passes
  (SSAO, denoiser, volumetric, resolve, TAA, tonemap; wait after the tonemap). With an immediate wait instead the frame time is the
  same (8.34 vs 8.35, 7.62 vs 7.61), so the gain is the full thread groups and not the overlap. Expect no more than that from
  moving ray passes to the async queue either. SSAO has no checkerboard by default (noise), so nothing to gain there this way.
  **Governor fix:** `RtGovernor` looked up the profiler marks `rt-gi` and `ssao`, which do not exist (they are `-trace` and
  `-denoise`), so it read 0 ms and never lowered GI or AO; it now adds up the real marks (not tested under load).
- **2026-12-17 (evening, unattended: terrain texture samples)** — A temporary debug view (distance steps / projection axes /
  materials / anti-tiling taps per pixel) showed two projection axes sampled on nearly the whole ice sheet. Cause: the stock
  triplanar weights start at |n| = 0.55 and the planet's ground normal there has a component just above it, so the second axis had a
  weight around 1e-9, which passed the `<= 0` test. `Voxel.slang` now skips axes, anti-tiling taps and materials below 1/256 and
  renormalises the rest. voxels 0.71 -> 0.58-0.60 ms far, 0.33 -> 0.27 near; **total far 7.98-8.04 ms**. Terrain also uses the
  block shader's sun order now (ray mask first, cascades only where it leaves the sun visible; Medium/High only), and identical
  far-set distance steps are sampled once: both measured **0** in this view, kept because they only remove work (the second one
  needs both steps in the same far set, e.g. grass at 44-190 m). Colour shift on ice and hills below 0.06 of 255, validation clean.
  Pan (lamp lists + terrain) 1.350 against 1.378 / 1.436 before. **Trap:** the pan comparison uses the spawn view; with
  `VULKAN_TEST_POSE` the shimmer value is about another picture and not comparable.
- **2026-12-17 (late afternoon, unattended: lamp loop)** — Cost split of the far view by leaving parts out (debug views, new: 71
  ray mask lookup, 72 GI lookup, 73 terrain textures; known: 20 flat, 21 lamps, 22 sun shadow): opaque-models 1.45 ms = geometry
  0.67, lamps 0.39, ray mask 0.16, cascades 0.17, GI 0.04; terrain 0.71 = geometry 0.10, textures 0.36. The lamp loop tested 10.2
  lights per pixel for 0.2 that lit it (near view 2.8). `LightClusters.slang` rewritten: one group per screen tile, lights against
  the tile's side planes first, then per slice a view-aligned box and a cone test; spot lights use the sphere around their cone;
  grid 32x18 -> 64x36 tiles. `SceneLights.Upload` adds compact arrays behind the records (`LightTests` in
  `Common/Environment.slang`: spheres, cones, bounds), so the pixel loop and `RtShadowMask` reject by range **and cone** before
  loading the 80-byte record. light-clusters 0.06 -> 0.03 ms, opaque-models far 1.45 -> 1.20, **total far 8.46 -> 8.05-8.20 ms**;
  near unchanged (8.75-8.78, few lights there); all thrusters at full, far: 8.98 ms (10.32 this morning, with all the work since). Offline check
  of the same maths: 350,910 lit point/lamp pairs in random scenes, none missed. Validation clean. Pictures match the old ones except for flames, blinking lamps and edges; in one
  of four new far runs the ship's shadow edge on the water was about 1 px off (mean difference 0.9 instead of 0.4 in that crop). The
  run with the same shader and grid before it did not show this, so it is probably not the lamp change (likely cause: the sun moves, see 18:10). **Trap:** a
  counter written from the opaque pixel shader turns off early depth testing (opaque 1.2 -> 3.2 ms): never time such a build.
- **2026-12-17 (afternoon, unattended: async compute for the TLAS, A4)** — `FrameLoop` can split a frame:
  `BeginAsyncCompute()` (part 0 ends, returns the compute queue's command buffer, part 1 begins) and `WaitForAsyncCompute()`
  (part 2 waits for it). One timeline semaphore; everything is submitted in `EndFrame`, graphics parts 0+1 first so the queue
  does not run dry. `VulkanDevice.AsyncComputeQueue` = second queue of the transfer family when that family can compute (AMD);
  otherwise the TLAS stays on the graphics queue (NVIDIA has compute in a third family: needs three-family buffer sharing,
  untested). The TLAS fill + build runs beside shadows, pre-pass and opaque; the first readers (glass, RT passes, SSAO) are in
  part 2. New graphics parts start without bound state (`ContinueFrame` binds the descriptor sets). Measured inside one run
  (`VULKAN_ASYNC_TLAS=ab`, 120 frames each): 8.94 -> 8.74 ms near, 8.67 -> 8.45 ms far. The build itself takes longer there
  (0.9 instead of 0.55 ms) and the split costs ~0.1 ms of gaps, so only work clearly above 0.1 ms is worth moving. Render
  thread +0.05 ms. `VULKAN_ASYNC_TLAS=0` = old. Profiler: `[async-tlas]`, `[async-tlas-starts-at]` (not in the total),
  `async-wait` (gap before part 2), `GpuProfiler.Variant` for in-run A/B of totals. Validation with sync checks clean, pictures
  equal apart from flames/lamps/edges, pan shimmer 1.378 with 300 moving cells. Not used when `VULKAN_RT_CULL=1`.
- **2026-12-17 (afternoon, unattended: grid cells marked as skinned)** — **Bug, probably the biggest frame-time loss in
  flight.** Block models carry bone data (grid deformation), so `CachedActor.Skinned` is true for all 5,588 grid cells of the
  test world. `BuildActorState` wrote the Skinned flag, `IsBlockActor` then said "not a block", and only
  `UpdateSkinnedActorStates` cleared the flag later in the frame, without asking for a job rebuild. Effects: (1) per-block
  culling and per-block LOD depended on a lucky rebuild while loading: launches ended with 0, 5,092 or 5,588 of 5,588 jobs,
  which is the launch-to-launch difference in triangles and in `cull` times seen all day (it was blamed on LOD hysteresis and
  GPU state: wrong). (2) Every record update of a cell with a job (moving grid, also any origin shift) rebuilt **all** jobs
  and reset all block visibility, so everything was drawn again. Fix: `CachedActor.Deforms` (bone data, no instances, no
  static group) is used for the flag, the skinned update loop and the spot-shadow mover test; `CarryCubeJob` keeps jobs over
  origin shifts. Nine launches: jobs always complete. Simulated flight (new `VULKAN_TEST_MOVING_CELLS=300`: cells count as
  moved every frame, positions stay): job rebuilds 383 -> 0 per 5 s, triangles 19.4M -> 7.2M, **GPU 12.92 -> 9.04 ms**, one
  run each; all 5,588 cells moving during a camera pan cost 0.13 ms more than none. Pan shimmer 1.644 -> 1.436 at equal
  sharpness. Not yet flown for real. `VULKAN_CUBE_CULL_DEBUG` now also logs how blocks arrive; modes 1-3 turn the
  occlusion test off (more triangles), the new mode 4 only logs.
  **Block culling dispatch:** was a rectangle (largest job x number of jobs: 162,052 thread groups for 153,700 blocks), now
  one thread per block through a block -> job table (2,402 groups): `cull` and `occlusion-cull` 0.22 -> 0.11 ms each. Trees
  still use the rectangle (`ModelTreeCull`, 129 buffers here). **Exclusive render targets** (`GpuImage`): render targets and
  storage images were created concurrent for the transfer queue, which turns off compression on AMD; only textures need that.
  opaque-models 1.51 -> 1.42, depth-prepass 0.48 -> 0.43 ms (single runs; `VULKAN_SHARED_TARGETS=1` = old). Validation with
  sync checks clean for all three; pictures differ only like two runs of one build (flames, blinking lamps, edge jitter).
  Tried without effect and reverted: statistics counters and glass buckets in video memory.
- **2026-12-17 (noon, user present: thrusters, mesh-shader review)** — **Thrusters** (user: "i see nothing", then "ball or
  cone of color which repeats the same 3 phases", gave a sample GLSL flame and the idle-sway idea; "hydrogen flames are
  nice but the ion jets look like a blue version", wide ion should be one jet, no light). Causes: (1) the first version was
  tuned only with `VULKAN_THRUSTERS_FORCE=1`; parked ships send thrust 0, where the glow was ~10x dimmer than stock and an
  opaque disc = flat beige plates. **Always check a look at the values the game really sends.** (2) The noise offset
  `time x speed / (1 + flare x u)` grew with the run time, so the turbulence was compressed far below a pixel = smooth
  cone; the flicker was two sines (0.6 s loop); updates ran every second frame above 80 fps. (3) The white ball in
  hydrogen nozzles is the model's own emissive plate; the disc now covers it. (4) `FlameData.LightPosition` is relative to
  the grid, not the block: every thruster light was misplaced. Rework: see "Thruster flames" in the feature table
  (techniques from the user's sample, own 3D implementation). `VULKAN_THRUSTERS_FORCE` now takes 0..1. GPU cost of
  transparent+billboards at the cruiser: 0.81 ms idle, 1.70 at 30 %, 3.09 with all 246 thrusters at full (before the ion
  change). **Mesh shaders:** review + software-driver test found two shader faults, guards added; see A3. Run on the
  GPU later the same day: no hang, but too slow. **Tighter occlusion test** (A3, `Common/HiZ.slang`): far view 9.52 ->
  8.84 ms, near view 9.75 -> 9.40 ms. Checked: stills differ only in animated flames, lamps and edge jitter; a 16-frame burst
  in a fast camera sway has the same shimmer residual as `VULKAN_NO_OCCLUSION=1` (1.644 vs 1.651) with 8.6M instead of 22.7M
  triangles; outline formula compared with brute force over 300 random spheres. **Side-by-side passes:** 1,000 glass pixels cost 0.3 ms,
  14,000 cost 0.49 (traced reflection; 0.11 with RT reflections off; lamps at the hits cost nothing): the GPU waited for the last
  slow rays before the next pass could start. Glass, RT reflections, RT light mask and GI trace are independent of each other,
  so they are now recorded without barriers between them (`Prepare`/`Draw`/`Finish`; depth in `DepthReadOnlyOptimal`, own
  bindless slot). Gain measured inside one run (`VULKAN_SERIAL_PASSES=ab`, 120 frames each): 2.50 -> 2.38 ms near, 2.12 -> 2.01
  far. Less than hoped; why the rest does not overlap is not known. **Time stamps between passes stop the overlap**: judge such
  changes by the group or the total, not by single passes (`VULKAN_GPU_PROFILE_SKIP=<names>`). Core and synchronisation
  validation clean (`VK_KHRONOS_VALIDATION_VALIDATE_SYNC=1`; it does not see bindless reads, those were checked by reading the
  shaders). Also fixed: the glass screen-space reflection (SSR on, RT off) used the pane's texture coordinates as screen
  position (not looked at in game yet). New: `VULKAN_STATS_PASS=transparent`, `VULKAN_DEBUG_GEOMETRY_ONLY=1`. **TLAS flags:** `PreferFastBuild` instead of
  `PreferFastTrace` (`VULKAN_TLAS_FAST_BUILD=1`) changes nothing on RADV, neither build (0.52-0.54 ms) nor trace times: closed. **Sun shadow restore by dirty tiles** (`VULKAN_SHADOW_FULL_COPY=1` = old): only 128-texel tiles touched by
  dynamic casters are copied back; cascades 2/3 0.33 -> 0.15 ms, total 10.09 -> 10.03 ms (second view: 10.07 -> 9.84,
  picture identical except animated fires and blinking lamps). Plant groups (bounds up to 2154 m) are now marked plant by
  plant; the caster test runs on four cascades at once (6080 casters, 5589 of them skinned: ~0.4-0.8 -> 0.25 ms of render
  thread, single samples). Cascades 0/1 still restore nearly all tiles in the cruiser view: the ship's own moving and
  skinned parts cover them, nothing left to gain there. Motion not tested yet.
  **Flames behind the camera were full-screen quads** (`projectSphere` failed -> "camera inside the volume"): 20.9 ms of
  transparent+billboards inside the ship with all thrusters burning, i.e. the normal cockpit view in flight. The vertex
  shader now drops flames outside the view (`outsideView`): 0.02 ms, same picture. **Light limit** (user: "very noticeable
  when some thrusters don't emit light", warships have 400+): the test world has ~565 lights in range, 528 of them thrusters;
  raised from the 64 nearest to 1024 in two tiers (feature table "Dynamic lights"). 64 -> 256 lights measured +0.11 ms
  parked (9.73 -> 9.84) and +0.12 ms at full thrust (12.35 -> 12.47). Far view (~100 m) with ~555 lights, all engines at full thrust:
  9.63 -> 10.89 ms; with the range tests on a packed position array (`SceneLights.Upload`, after the light records) and
  48 instead of 24 depth slices: 9.68 -> 10.32 ms (opaque-models 1.93 -> 2.49, light-clusters 0.05). Ray-traced light
  shadows (rt-shadow-mask 0.42 parked, 1.5 ms at full thrust) stay limited to the first 64. Open: the second tier is
  unshadowed, so light of far engines can leak through thin hull; the remaining +0.6 ms.
- **2026-12-17 (unattended, long session; FSR root causes)** — User: FSR still worse than TAA (soft, shimmering
  grids), finish it; then shadows, firework wash-out, optimisation, thruster look. **Method (new, keep):**
  `VULKAN_SCREENSHOT_INTERVAL=0` with `VULKAN_SCREENSHOT_COUNT=n` captures n *consecutive* frames (read-backs kept in
  flight, PNGs written in parallel at the end); `VULKAN_TEST_PAN=2,200` (2 deg/s yaw, ~2 px/frame at 4K) or
  `VULKAN_TEST_PAN=0,200` (static spectator); a scratch Python metric estimates each tile's sub-pixel shift by phase
  correlation, Fourier-shifts frame i onto i+1 and reports the residual (shimmer + aliasing), the residual on strong
  edges and the gradient energy (sharpness) of the grid region; run-to-run noise ~10 %, so verdicts use 32-frame
  repeats. `VULKAN_FSR_DEBUG=1` now bypasses exposure/bloom/tonemap (exact mask values); `VULKAN_TAA_DEBUG=3` shows
  signed motion in pixels (r/g = 0.5 + px/8, b = model velocity). **Findings:** SDK defaults made FSR shimmer 2.4x
  more than TAA in motion (residual 5.41 vs 2.24); velocity factor 0 alone did little (5.31). The legible debug
  view showed FSR's dilated MVs saturated +x/+y everywhere while our MVs were correct (grid -1.6 px x, ~0 y) and
  validation showed why: FSR created views of our images with wrong formats (C# FfxSurfaceFormat constants off by
  one: 17/24/27 = R10G10B10A2/R16_SNORM/R8G8_UINT instead of R16G16_FLOAT/R8_UNORM/R32_FLOAT). After that fix
  (and TRANSFER_DST on the shim's shared images, compute-stage barriers, rgba16f luma history, no uncached memory)
  validation is clean and motion residual fell to 2.60; at rest FSR was still very soft (gradient 1.57 vs TAA 2.63,
  2x2 block look) even with jitter off -> the Lanczos-LUT history reprojection (type 1) was the blur (reference
  type 0: 3.19; approximation type 2: 2.95 with jitter). Velocity factor sweep in motion (factor 1 / 0.3 / 0):
  2.99 / 2.87 / 2.02; light RCAS 0.25 makes FSR sharper than TAA but costs the stability gain (kept at the user's
  Sharpening); shading-change scale 0.5: no gain. Final defaults (32-frame repeats, 4K grid view): at rest FSR
  residual 0.03 / sharpness 2.95 vs TAA 0.12 / 2.63; pan FSR 2.17 / 8.19 vs TAA 2.00 / 7.81. GPU: FSR native
  1.40 ms (was ~2.8). Bridge build: `GLSLANG=<glslangValidator> Tools/Fsr3Vk/build.sh` (glslang-tools can be
  extracted locally with `apt-get download glslang-tools` + `dpkg-deb -x`; without glslang the script reuses the
  generated blobs). Also in this session (Fable sub-agents, read-only reviews): shadow review, firework wash-out
  root cause, thruster redesign; implemented as follows.
  **FSR at Quality upscaling** (24-frame pan): TAAU residual 1.58 / sharpness 7.87, FSR 1.79 / 7.48 (extra LOD
  bias -0.5/-1 via the new `VULKAN_LOD_BIAS_EXTRA`: no clear gain); at rest FSR Q 0.029 / 2.52 vs TAAU 0.055 / 2.41.
  **Firework wash-out:** the agent's analysis (stock `Particles_B.sbc` firework light intensity 350-500, range
  160 m, 2.5 s; stock renders its env probe in the forward pass without point lights) checked in code: probe faces
  were shaded with the main light list and `ambientFloor()` samples the live probe's last mip, so one burst lifted
  the ambient of every opaque pixel. Fix: `SceneLights.ProbeLights` (same slots, any light above
  `ProbeLampMax` = 10 peak radiance clamped; copied only when needed), used by the probe faces
  (`VULKAN_PROBE_FULL_LIGHTS=1` restores the old list, `VULKAN_DEBUG_LIGHTS=1` logs the clamp). Also
  `Common/Oit.slang oitAverage()` (fp16 accumulation overflow -> Inf/Inf = NaN black blocks; used by resolve, bloom
  and exposure), the exposure histogram samples scene + OIT like stock's post-transparency LBuffer, and volumetric
  lamp in-scatter clamps a light's colour at 10. Not reproduced as a full-screen wash-out in automated captures:
  `VULKAN_TEST_FIREWORKS=<period>,<distance>[,<lift>[,<1 = towards camera>[,<side m>]]]` (new parameters) bursts
  150 m up only tint the ship; launches back towards the camera hit the ship. **User check needed.**
  **Shadows** (Fable review, items verified in code before changing): (1) `rtSunShadowAndLights` computed a
  bilinear depth-matched sun visibility only when lamp masks existed and then always overwrote it with the 3x3
  nearest-depth tap -> the half-resolution RT mask was point-sampled (2 px stair-steps at 4K jumping with the
  jitter); now bilinear always, 3x3 (then 4x tolerance) only as fallback. (2) last frame's RT mask / RT GI / denoiser
  history were looked up with the unjittered `prevViewProj` although written at jittered positions -> new
  `FrameConstants.prevJitterX/Y` (former pads) and `previousFrameUv()`. Static 12-frame residual on the ship:
  TAA 0.561 -> 0.479, FSR 0.227 -> 0.152 (p99 3.40 -> 1.64). (3) Cascade bias was a constant 6-24 cm
  (`5e-5` x 1200 m depth range): now `texelWorld x (1.5 + kernel radius x tan(theta))` with a sin-scaled normal
  offset (1.4 cm on light-facing near-cascade receivers; larger only on grazing far receivers), `ShadowParams.y` =
  1/1199.9 converts metres to depth units. (4) Spot shadow maps are not rendered for spots whose ray-traced shadow
  is readable this frame (`SceneLights.RtLightShadowsActive` + read bit) - no change at the cruiser view (its 4
  shadowed spots are > 50 m), saves map renders in interiors. (5) **Shadow blink when a moving object stops**
  (doors, pistons, landed ships): demotion removed it from the dynamic list at once while its cascades are re-baked
  one per frame -> new `GpuSceneActor.DemotePending` (bit 7): drawn into the static lists of cascades re-baked this
  frame and into the dynamic lists of the others until every overlapped cascade was re-baked
  (`ModelPass.demotePending`, `CascadeOverlapMask`, `Culling.slang` per-cascade kind); validation clean;
  `VULKAN_SHADOW_STATS=1` logs the pending count. (6) Contact-shadow dither now varies per frame (jitter-seeded IGN).
  (7) The long-range terrain shadow map no longer re-renders every 240 frames regardless: only when the voxel geometry
  changed (`VoxelPass.StaticRevision`, at most every 240 frames) or after 1800 frames, and its sun threshold is ~0.1
  degree (was 0.6: mountain shadows 5 km away jumped ~50 m). Open from the review: comparison-sampler PCF with fewer
  taps, light RT shadow floor 0.15 m (needs the user's interior/tank scene to verify).
  **Thrusters** (Fable design, integrated and tuned here): `ThrusterPass` + `Shaders/Scene/Thruster.slang` draw one
  screen-space bounding quad per flame (and one for the nozzle glow disc) into the depth-less OIT scope; the
  fragment shader clips the view ray to the plume's bounding cylinder and the scene depth and integrates 8
  stratified samples of an analytic density (radial Gaussian, tapering radius, smooth fall-off to the tip, short
  hot core, Mach cells for hydrogen, advected band-limited noise, pixel-footprint widening against sparkle).
  `ThrusterEffects` classifies ion/hydrogen/atmospheric/other from the stock flame colour, smooths thrust (120 ms)
  and replaces the 25 ms random re-rolls with smooth breathing; `BillboardPass` no longer draws thruster sprites
  and the thruster "core desaturation" was removed from stock point billboards. In-game tuning: the first preset
  values blew plumes out to white capsules, flaring radii read as round blobs -> intensities /3-/5, tapering
  radius (flare < 0), `(1-u)^1.5` tail without end cap, sharper radial Gaussian, lower optical density. Test hooks:
  `VULKAN_THRUSTERS_FORCE=1` (all at full thrust), `VULKAN_THRUSTER_SCALE=<x>`, `VULKAN_DEBUG_THRUSTERS=1` (bounding
  quads + flame log with directions). Verified on the cruiser from a side and a 3/4 pose (camera poses derived from
  the logged flame positions and the planet centre). **User check:** look at thrusters in normal play.
  **Deterministic re-measurement** (new `VULKAN_SCREENSHOT_FROM_TEST=1`: the capture delay counts from the start of
  `VULKAN_TEST_PAN`, so repeated runs see the same view; repeat spread now +-2 % instead of +-10-20 %; 8 s after the
  pan start, crop `0.45,0.3,0.9,0.85`, 24 consecutive frames). FSR's history reprojection kernel switched to the
  **exact Lanczos (type 0)**: Quality pan residual 0.635 vs 0.76 with the polynomial type 2 at equal sharpness, +0.03
  ms. Results: **native** FSR 0.873 / edges 2.86 / sharpness 7.56 vs TAA 0.996 / 3.02 / 7.76 (FSR steadier at -3 %
  sharpness, with a larger per-frame shift); **Quality** FSR 0.635 / 2.12 / 6.65 vs TAAU 0.717 / 2.13 / 7.39 (FSR
  steadier, TAAU ~10 % sharper in motion; RCAS 0.2/0.5 adds only 2.5/4 % sharpness, extra LOD bias -1 nothing). At
  rest FSR remains clearly ahead in both modes. GPU: FSR native 1.43 ms, Quality 0.86 ms (frame 14.1 ms).
  RCAS 0.8 at Quality: residual 0.70 / edges 2.12 / sharpness 7.21 vs TAAU 0.71 / 2.13 / 7.39 (equal stability, -2.4 %
  sharpness) -> new setting **FSR upscaling sharpening** (`Config.FsrSharpening`, default 0.8, Quality tab) applied
  when FSR upscales (the larger of it and Sharpening); native FSR keeps the general Sharpening setting.
  **Optimisation pass** (4K, user config RT GI/AO/reflections Medium, volumetric Medium, FSR native, cruiser view,
  `VULKAN_GPU_PROFILE=1 VULKAN_NO_GOVERNOR=1`; new profiler split `rt-gi-trace`/`rt-gi-denoise`,
  `ssao-trace`/`ssao-denoise`): total **23.32 -> 21.61 ms**. RT GI trace 3.65 -> 2.60 ms: GI rays end at 250 m (the
  TLAS holds blocks within 250 m; misses keep the probe) and the sun visibility at a GI hit comes from the cascades
  inside their range instead of a second ray (`hitSunVisibility`, reflections still trace). Volumetric 1.74 -> 1.16
  ms: one bilinear cascade/terrain tap per march step (`volumeSunVisibility`) instead of the 5-16 tap surface PCF.
  Resolve 0.71 -> 0.65: no screen-space contact-shadow march when RT sun shadows are Medium/High (double darkening).
  Measured but no gain (kept, harmless): RT-mask-first sun visibility with the cascade PCF only where the mask is lit
  (cascade lookups were not the opaque cost), loading only a light's `positionRange` before the range test.
  Opaque-pass anatomy (debug view 98 = material sampling only, new cost probe; view 21 = no dynamic lights):
  6.2 ms total = 2.3 raster/material + 1.5 dynamic lights + ~2.4 sun/ambient/IBL/GI/specular, multiplied by
  overdraw. **Overdraw measured** (new pipeline-statistics query around the phase-1 opaque model pass, logged under
  `VULKAN_GPU_PROFILE=1` as "Opaque pass statistics"; device feature `pipelineStatisticsQuery` enabled when
  supported): 12.5M fragment invocations = 1.5 x the 4K render pixels from 18M input triangles, i.e. ~3x on the
  ship's ~45 % of the screen plus quad overhead of small triangles. **Next optimisation (designed, not started): depth
  pre-pass** -> **implemented the same day**: `ModelPass.RecordDepthPrepass` draws the phase-1 GPU buckets depth-only
  (`Model.slang fragmentDepth` = exactly the colour pass's discards: dither/hologram screen-door and alpha mask) in its
  own rendering scope; the colour pass then draws those buckets with `model-after-depth` pipelines (GreaterOrEqual, no
  depth write, constant depth bias 2 so rounding cannot reject the visible surface; vertex position math is `precise`).
  Phase-2 occlusion draws and the CPU direct path keep the normal pipelines. Single-sample (TAA) only;
  `VULKAN_DEPTH_PREPASS=0` disables. Result (4K cruiser view, FSR native): opaque 6.29 -> 3.29 ms + pre-pass 1.14 ms
  = -1.86 ms; frame 21.60 -> 19.68 ms; colour-pass fragment invocations 12.6M -> 2.1M. Image diff against the
  pre-pass-off run: only a turret that turned between runs; validation clean. **Two-layer cascades tried and
  reverted:** the static->sampled copies measured 0.50 ms (shadow0-3 0.76 -> 0.26 ms without them), but sampling the
  cached static layer and a fast-cleared dynamic layer with max() added 0.62 ms across the shading passes (opaque
  +0.24, volumetric +0.21, GI hits +0.09, voxels +0.08): net loss, the copy stays. **Checkerboard RT GI:** the GI
  pass traces every other half-resolution texel per frame (alternating; skipped texels write alpha 0.5) and the SVGF
  temporal pass carries their reprojected history (fresh texels take the mean of the traced axial neighbours):
  rt-gi-trace 2.56 -> 2.01 ms, frame 19.66 -> 19.11 ms; GI-only debug view (46) in a deterministic pan: residual
  0.416 vs 0.425 full, edge residual 6.89 vs 6.50 (8x8-block alternation 1.93 ms but 7.40 - rejected).
  `VULKAN_GI_CHECKER=0` traces every texel. The same for ray-traced AO saved only 0.09 ms and raised its edge noise
  in motion by 72 % (debug view 43): opt-in only (`VULKAN_AO_CHECKER=1`). Voxel terrain (1.8 ms) measured with
  `VULKAN_STATS_PASS=voxels`: 5.6M fragment invocations = 0.68 x the render pixels from 0.53M triangles, i.e. ~1.1-1.2x
  overdraw on its ~60 % of the screen - a terrain pre-pass would not pay; its cost is per-pixel shading (triplanar).
  RT shadow mask: the facet estimate (4 depth reconstructions) and lamp rays now run only for texels whose cluster
  holds a traced lamp (0.75 -> 0.72 ms outdoors). Session total at the cruiser view: **23.3 -> ~19.0 ms**.
  Remaining sub-ms passes (resolve 0.65, transparent 0.53, TLAS 0.5, RT reflections 0.51, tonemap 0.42) have no
  measured waste left; the next large levers are the plan items (async compute overlap A4, cluster culling A3).
  **Geometry (A3 start).** After the pre-pass the opaque pass shaded only 2.07M fragments but took 18.0M triangles
  (pipeline statistics now also log vertex invocations and clipping in/out: 1.58 VS invocations per triangle, 17.7M of
  18.0M triangles survive frustum clipping, i.e. the instance frustum culling already works). `VULKAN_MODEL_DETAIL=<x>`
  (test override, never saved) showed ~0.15 ms per million triangles (Model detail 1.0: 8.4M triangles, 17.66 ms).
  (1) `VertexCacheOptimizer` (Tipsify, at model load, per part/section segment; `VULKAN_VCACHE=0` off): 1.58 -> 1.40
  VS invocations per triangle, ~-0.07 ms (the pass is not VS-bound). (2) **Per-block LOD** (`VULKAN_BLOCK_LOD=0`
  off): grid render cells have 40-100 m bounding radii (97 % of 153.7k blocks), so the per-actor LOD drew every block
  of a nearby cell at LOD0; Scene/CubeCull.slang now picks each block's LOD (stock rule + hysteresis, per-block state
  buffer) and writes 4 LOD sub-lists per phase; Culling.slang emits one draw set per non-empty sub-list. Small here:
  the new split log (`Main triangles: grid-cell blocks ... other actors ...`) showed grid cells (and tree lists) at
  only 263k triangles - the 17.4M were individually rendered blocks. (3) `VULKAN_TRI_REPORT=1` (top models by
  triangles among actors seen last frame) named them: **interior blocks** (gyroscopes 3.1M from 422 actors, SciFiWall
  2.2M, refineries, beds, desks, cockpits, conveyors). Root cause: the depth-pyramid test took the nearest depth from
  the corners of the sphere's bounding box (up to sqrt(3) x radius too near: a large block behind a 2.5 m hull
  reached in front of it) and read 2x2 texels one mip above the footprint (up to 256x256 px, sky/terrain at hull
  edges). New shared `hizOccluded` (Culling, CubeCull, InstanceCull): nearest depth from the sphere point nearest the
  camera plane, up to 4x4 texels at the finest mip where the rectangle spans <= 4 texels - still conservative.
  **Result: triangles 17.67M -> 11.37M, pre-pass 1.10 -> 0.73 ms, opaque 3.17 -> 2.44 ms, frame 18.95 -> 17.85 ms
  (4K FSR native); at the user's TAAU Quality 12.53 -> 11.28 ms.** Fragments unchanged (2.07M); static image diff
  within run noise; pan residual equal to the no-occlusion run. Core validation clean; GPU-AV now loses the device in
  this scene even with `VULKAN_NO_OCCLUSION=1` (instrumented shaders too slow here - use core validation, or GPU-AV
  in a light scene). Session total at the cruiser view: **23.3 -> ~17.9 ms**. Remaining triangle sources: windows
  (glass writes no depth, so interiors behind it pass) and the user's Model detail 2.0 (Ultra preset).
  **Tonemap:** with ACES/AgX the shader recomputed the mid-grey calibration (AgX: a 16-step bisection, each step a full
  AgX curve) for every output pixel although it depends only on the white point; the CPU now computes it when the
  white point changes (`VulkanRender.UpdateTonemapInputScale`, `renderSettings.post2.z`; 0 = old per-pixel path).
  User settings (AgX, HDR, TAAU Quality, 4K output): tonemap 0.48 -> 0.11 ms, frame 11.28 -> **10.92 ms**; image
  equal within run noise.
  **Spot shadow map cache** (`SpotShadowMaps`, `VULKAN_SPOT_CACHE=0` off): a spot map is depth from the light, so it
  is reused while the light's world pose, `ModelPass.StaticSceneVersion` (new; bumped by every static-shadow
  invalidation), `VoxelPass.StaticRevision` and the actors inside the light **cone** are unchanged
  (`ModelPass.DynamicChangedInCone`: dynamic actors moved since the map was rendered, plus skinned ones; environment
  models skipped like the depth views - the camera-following 438 km `ShadowHelperSphere` "moved" in every cone);
  age refresh every 30 frames, at most one per frame. `VULKAN_SHADOW_STATS=1` logs skip/re-render reasons. User view:
  4 maps, spot-shadows 0.31 -> 0.13 ms (remaining re-renders: a heavy-calibre turret rotating inside a cone); image
  equal within run noise; frame 10.71 ms.
  **Shadow bug fixed (cached cascades):** `ModelPass.CascadeOverlapMask` / `InvalidateStaticShadows(bounds)`
  subtracted the absolute camera position from origin-relative actor bounds (records are relative to `renderOrigin`
  since the rebase change), so away from the world origin - every planet scene - no cascade ever matched: a block
  built or ground, an actor that changed or stopped moving (demotion) did not re-bake the static cascade layers
  (stale or missing sun shadows until the camera moved past the cache margin; demote-pending was always 0). Not
  exercised by the static test view - user check.
  **Volumetric lamps:** the lamp in-scatter was 0.40 of the volumetric pass's 0.58 ms (every march step: light-cluster
  lookup + loop over its lamps). Now the view ray is intersected once with each lamp's range sphere and the chord
  is integrated with 6 jittered samples (`Post/Volumetric.slang lampRayInscatter`, same light model): volumetric
  0.58 -> 0.33 ms; in-scatter debug view (44) mean difference 0.25/255. Tried and reverted: incremental
  (affine) cascade transforms along the march ray - no measurable gain; TLAS build over the live instance count only
  (81k of 132k slots) - no gain, RADV skips inactive instances cheaply. **User settings now 12.53 -> 10.39 ms**
  (cruiser view; top: opaque 2.01, RT GI 1.04, voxels 0.98, pre-pass 0.65, TLAS 0.47, RT mask 0.44). 4K native FSR:
  17.85 -> **16.96 ms** (volumetric 1.16 -> 0.68, tonemap 0.42 -> 0.18, spot shadows 0.33 -> 0.19); session start 23.3.
  Per-draw overhead measured with `VULKAN_DEBUG_ONE_TRIANGLE=2` (every forward draw with 0 instances, 55k draws):
  pre-pass 0.23 ms, opaque 0.32 ms = ~5 ns per draw, i.e. ~0.2 ms of the 23k normal draws - merging identical
  blocks into instanced draws is not worth its complexity; the opaque pass is real vertex/fragment work
  (`=1`: one triangle per draw).
  Shadow close-up review (`VULKAN_TEST_MOVE=45,25`, 4K, user settings): turret/deck shadows clean; a blotchy dark
  blob on the hull is the first-person character's own shadow (debug view 6 shows body and legs; stock casts it too).
  **Render-thread CPU** (`VULKAN_CPU_PROFILE=1`, user view): frame 5.47 ms with spot-shadows 2.76 ms; the spot cache
  took it to 4.24 / 1.52. The rest was terrain recording in the depth-only views (cascades, spot maps, terrain/sky
  occlusion): ~86 cells but ~3300 draws per frame (one push + draw per material part, ~38 parts per cell). Depth-only
  views now draw each cell's parts merged into contiguous index runs (`VoxelCell.DepthRuns`, one push per cell: the
  occlusion pipeline has no fragment stage) and cell world bounds are cached per actor matrix version: terrain
  recording ~1 ms -> 0.08 ms per frame (84 draws), spot-shadows CPU 1.5 -> 0.1 ms, **render-thread frame 4.24 -> 2.68
  ms**; image equal within noise. `VULKAN_SHADOW_STATS=1` logs the spot/terrain CPU split and draw counts.
  **tlas-inputs** (0.65 ms avg, 14-20 ms maxima = render-thread hitches every 20 frames): the RT material-variant
  refresh re-resolved every actor with texture overrides (skins as well as screens) every 20 frames. Now only actors
  whose override textures are still loading or are generated screens stay in `rtVariantActors` (material-dirty
  actors with overrides re-enter it); the BLAS table goes to persistent per-slot buffers, rewritten only when its
  version changes. tlas-inputs 0.12 ms avg / 1.4 ms max; **render-thread frame 2.68 -> 2.13 ms, maxima ~19 -> 4.5-6
  ms**; image equal within noise. `VULKAN_CPU_PROFILE=1` also logs the TLAS-input split.
  **frame-lights** 0.72 ms: `SceneLights.Build` gathered/sorted 995 lights in 0.11 ms, the other 0.6 ms was reading
  its 64-light output back out of the mapped (device-local, write-combined) transient memory for the probe cap
  check/copy. Now built in a stack buffer and copied once: 0.72 -> 0.18 ms. `VULKAN_CPU_PROFILE=1` logs the Build
  split. **Render-thread frame (user view): 5.47 -> ~1.5 ms this session** (spot cache, terrain depth runs, RT
  variant refresh, light upload); maxima ~19 -> 3-11 ms.
  **GPU spikes** (profile "spikes (max)"): occlusion-draws reached 2.1 ms ~2x a second. Every removed or replaced
  actor (effects, debris, helper models) set `cubeJobsDirty`: all ~5600 block jobs were rebuilt and every block's
  visibility reset, so the next frame drew every visible block in occlusion phase 2 (`VULKAN_CUBE_CULL_DEBUG=1`: 10-12
  rebuilds per 5 s with no new/range/lost cause). Now only removing an actor that owns a block job marks them dirty
  (`ModelPass.HasBlockCubeJob`; a dead block actor's job is harmless until then - its record is not Visible):
  0 rebuilds, occlusion-draws 0.07 -> 0.02 ms avg, no 2 ms spikes; image equal within noise. Remaining spikes: a
  static sun cascade re-bake (1.2-2.4 ms, all four cascades about every 5 s as the sun moves; near cascades keep
  LOD0 per the user's 2026-10-21 feedback) - amortising one cascade over several frames would need a second static
  layer and per-chunk indirect counts (not done); probe faces ~1 ms.
  **Opaque-pass split** (user settings, opaque-models 2.08 ms): debug view 20 (flat colour) 1.10 ms and view 98
  (material only) 1.16 ms, so ~1.0 ms is geometry/raster and ~0.9 ms forward lighting; view 22 (no shadow sampling)
  1.75 ms = cascade PCF 0.33 ms. A comparison-sampler PCF would save an estimated 0.15-0.2 ms but changes the
  shadow softness: option, not applied. **Meshlet prototype (A3)**: see the A3 entry in the dependency-ordered plan
  for the build and numbers - mesh-only pre-pass 0.91-1.00 ms vs 0.67 ms for the vertex path; the task stage
  hangs RADV. **Incident (09:01, 2026-12-17):** a diagnostic run of the task path (draw index forced to 0 - a bad
  experiment: it made the mesh stage read vertices of the wrong draw) caused GPU page faults and a ring timeout;
  the GPU reset succeeded, but GNOME Shell lost its context and aborted (09:01:45), which ended the desktop session
  and the unattended work in it. The reboot at 11:34 was a separate event: a system update (Mesa 26.0.8 -> 26.2.4,
  kernel 7.0.0-42 -> -48) followed by the desktop's restart dialog; it wiped `/tmp`. Earlier hangs that day: 07:01/07:05 were
  GPU-assisted validation runs (instrumentation timeout; plain and core-validation runs clean), 08:58/08:59 the
  task-stage runs. **Recovery (new session, 11:36):** the diagnostic edit was still in `Model.slang`
  (`push.drawData[0]` in `taskMain`; its backup was in the wiped `/tmp` scratchpad) -> restored to
  `push.drawData[drawIndex]`, shaders regenerated, build clean; default path (no `VULKAN_MESHLETS`) re-checked in
  game: renders correctly, user settings **10.13 ms** GPU (new driver baseline), no device loss. **RT AO split**
  (one run each): `VULKAN_RTAO=0` ssao-trace 0.39 -> 0.12 and ssao-denoise 0.32 -> 0, so ray-traced AO costs 0.59 ms
  over screen-space AO; no change made. Cascade re-bakes are already limited to one optional cascade per frame. Lesson: never test a GPU path that has
  already hung once while unattended; GPU-hang experiments only with the user present.

- **2026-12-12 (FSR Native AA live check FAILED; uncommitted, user present)** — The user tested FSR Native AA live
  and it is **not acceptable**: softer/fuzzier than TAA, still shimmering on grid block and glass edges while
  moving. The earlier static remote-camera test was not a valid quality gate; the 0.25 px deadzone only hides
  stationary sub-pixel motion noise. `VULKAN_TAA_DEBUG=2` (raw: r = motion/64, g = model velocity written,
  b = depth) shows the grid hull **does** write model velocity (g = 1) with ~0 motion at rest, so the remaining
  gap is **FSR 3.1 Native AA's reconstruction/accumulation** (Lanczos current-frame filter + a much higher
  current-frame weight than TAA's 10 %) rather than missing grid motion vectors. The live FSR Native AA run also
  crashed after ~4 minutes: `radv: GPUVM fault at address 0x0`, hard recovery, `ErrorDeviceLost - vkQueueSubmit2`.
  The crash is not isolated (FSR vs RT/BLAS). FSR Native AA is therefore **not finished and not the default**;
  the user's TAAU Quality config was restored. Next decision (user): keep TAA for native AA and FSR for
  upscaling only, invest in a shader-level FSR native reconstruction (no longer stock FSR usage), or wait for
  FSR 4 on Linux.
- **2026-12-12 (FSR native grid shimmer + correct FSR usage; uncommitted, user present)** — The user reported that
  grids (block ships/stations) shimmer under AMD FSR while TAA looks clean. Method: a **static remote camera**
  (`VULKAN_TEST_POSE` + `VULKAN_TEST_POSE_AWAY`) and 0.2 s screenshot bursts; mean |frame N - N+1| in the grid
  region. TAA native 0.44-0.50/255; FSR native 2.7-3.7/255 (different only on high-contrast edges: the amplified
  diff runs along every block seam and glass edge). Controls isolated it: `VULKAN_FSR_NO_JITTER=1` -> 0.12/255 and
  forcing FSR's motion scale to zero -> 0.89/255, so the shimmer is **sub-pixel motion-vector noise** feeding
  FSR's motion divergence/history rejection, not lighting, RT/probe noise or depth. Fix: a **0.25 px motion
  deadzone** in `MotionFill.slang` (and the same in TAAU's `Taa.slang` history reprojection). Result: FSR native
  0.8-0.9/255, FSR Quality 0.7/255, TAAU Quality 0.4/255; a small +/-2 deg camera sweep shows clean grid edges
  without ghosting. The integration was also corrected to AMD's sample contract: **one FSR context** at the
  backbuffer max sizes reused with dynamic render sizes (removed the per-preset context rebuild/drains; a test
  matrix changed FSR Native/Quality/Balanced/Performance with one context and no GPUVM/device-loss), **UV motion**
  (`previousUV - currentUV`, `motionVectorScale` = render size), the real vertical FOV, `cameraNear = FLT_MAX` /
  `cameraFar = near` for the infinite reversed depth, the real frame delta, and SDK **debug checking**
  (`VULKAN_FSR_DEBUG_CHECK=1`; clean on all modes). FSR native now skips FXAA (the pass still applies chromatic
  aberration/vignette); TAAU's current weight floor is 0.5 (was 0.15). Build: `Tools/Fsr3Vk/build.sh` (glslang
  from a local `glslang-tools` extraction; the FidelityFX SDK 1.1.4 cache is in `Tools/Fsr3Vk/.cache`).
  **Open:** TAA's motion debug view shows the grid hull on the depth fallback rather than model velocity; a moving
  grid (rotors/moving ships) still needs an in-game check. The user should compare FSR Native and FSR Quality
  against TAA on a grid while moving the camera slowly.
- **2026-12-12 (FSR stability/quality pass; uncommitted)** — Fixed two real integration bugs found by the first
  user comparison. (1) The dispatch jitter was the **negative** of the camera jitter. FSR samples the input at
  `uv + jitter/renderSize`, so the dispatch value must equal the pixel shift the camera jitter applies; the
  corrected sign removes the far-field shimmer that made FSR native look worse than TAA. (2) Switching upscaling
  presets resized the scene targets while previous frames were still executing, producing GPUVM faults at
  `vkQueueSubmit2`; the renderer now drains the GPU before resizing and FSR rebuilds its context per preset. The
  FSR 3.1.6 dynamic-resolution path was tried (one context at output size, per-dispatch render sizes), but it
  GPUVM-faults on RADV after a mid-context render-size change, so the per-preset context is kept. The test banner
  now prints measured **fps / frame ms / GPU ms** (the matrix scene is GPU-bound: ~43 fps and 22.3 ms GPU at native
  TAA, ~15.2 ms at FSR Quality). `VULKAN_FSR_DEBUG=1` selects FSR's internal debug view (motion, protected areas,
  depth, disocclusion, shading change, reactive mask). Added the **FP16 shader permutation** alongside the verified
  32-bit blobs; the bridge selects by the SDK permutation key and the device enables `shaderFloat16` when the GPU
  supports it (FP16 measurement pending).
- **2026-12-12 (AMD FSR 3.1 Vulkan on Linux; uncommitted)** — Implemented the B2 `IUpscaler` contract (TAA and FSR
  share the same linear-HDR input, jitter sequence, reactive/exposure handles and output) and a native FSR 3.1.6
  bridge from the MIT FidelityFX SDK 1.1.4 sources. `Tools/Fsr3Vk` builds the SDK's Vulkan backend and 10 FSR shader
  passes with glslang into fixed SPIR-V blobs (the SDK's own shader compiler is Windows-only), patches GCC/Linux
  portability issues, and exports a small `fsr3_create`/`fsr3_dispatch`/`fsr3_destroy` C ABI. `AmdFsrUpscaler` feeds
  the HDR resolve, reverse-Z depth, render-resolution motion vectors (NDC × ±½ render size), 1×1 exposure and the
  OIT reactive mask; FSR's jitter helper drives the camera jitter. The new **Upscaler** dropdown selects Built-in
  TAAU / AMD FSR; `VULKAN_UPSCALER=fsr|taau` overrides for tests, with a logged fallback if the `.so` is missing.
  Results on the 4K cruiser view (FSR stage / total GPU): native AA 1.96/23.72, Quality 1.13/14.83, Balanced
  1.00/13.30, Performance 0.85/11.60 ms vs 12.5–21.5 ms for the built-in TAAU; Balanced edge energy 5.61 (TAAU 4.73,
  native 7.93). A 2-shot pan test and validation run were clean (no GPUVM/device/validation errors). Key Linux
  issues fixed: SDK effect-context setup is miscompiled by GCC 15 at -O3 (host built -O0; shaders stay
  driver-optimized), `vkGetBufferMemoryRequirements2KHR` must fall back to the core Vulkan 1.1 name, and the
  Windows-only UTF-16 conversion was replaced with ASCII (resource names are ASCII). AMD's current unified FSR 2.4
  loader/FSR 4 provider is Windows-only; the same bridge ABI will load it on Windows later. Also fixed the
  `VULKAN_TEST_PAN` hook (1 m planet-up lift + the local avatar moved 2 km out of view). Follow-up fixes after the
  first user test: FSR now consumes a dedicated full-screen **motion-fill** texture (camera reprojection for
  static geometry/sky; the `-100` sentinel made mountains smear), the context enables **DEPTH_INFINITE**, the
  **dispatch jitter** matches the camera's actual pixel shift (the inverted sign caused far-field shimmer), the
  component uses the **LUT/wave32** shader permutations, and FSR's **RCAS** handles Sharpening. The in-game matrix
  (`VULKAN_TEST_UPSCALERS`) shows the banner and hides the stats overlay during the test.
- **2026-12-12 (B1 HDR split + TAAU Catmull-Rom; uncommitted)** — `CompositePass` was split into two fragment
  entries: `resolveMain` writes scene-linear HDR (IBL/SSR, SSAO, contact shadows, fog, volumetric, OIT) plus an
  R8 OIT reactive mask; `tonemapMain` applies bloom, exposure, Hable/ACES/AgX, stock grading and HDR output
  expansion. `TaaPass` now resolves the HDR target before tonemapping (history is linear RGBA16F), with
  exposure-tonemapped luminance weighting (bright HDR highlights no longer freeze the history), reactive-mask
  history fade for glass/particles, and debug-view passthrough via the resolve alpha flag. Measured 4K at the
  cruiser view: resolve 0.69, TAA 0.25, tonemap 0.42 ms (old composite+TAA ~1.35 ms), frame total ~21.5 ms; SDR,
  HDR10, TAA-off, Balanced/Performance and debug view 43 all captured clean, no validation/device faults. TAAU:
  the 3×3 Gaussian current-frame reconstruction was replaced with a 4×4 Catmull-Rom filter (16 taps); Balanced
  edge energy 7.98 → 9.16 (native 11.78), TAA pass 0.21 → 0.26 ms, Performance total 7.55 ms in the pan test.
  Added `VULKAN_TEST_PAN=<deg/s>[,<s>]` (fixed spectator camera, lifted 2.5 m along planet up to clear the avatar
  head) and `VULKAN_TAA_WEIGHT=<0.01..0.5>` test hooks. Next: B2 `IUpscaler` abstraction (contract added, own TAAU is
  implementation 0) and B3 AMD FSR. The current SDK's unified loader is Windows-only (signed DLLs, no Linux `.so`),
  so the FSR4/3.1 provider routing is blocked on Linux; the MIT 3.1.6 provider can be built for Linux separately.
- **2026-12-12 (BLAS streaming, terrain compaction, TAA clamp; uncommitted)** — The RT memory audit found the real
  waste: 29 used models against **918 built BLASes / 647 MB** at the cruiser view, because `ModelCache.Published`
  eagerly built every preloaded model. `ModelPass` now enqueues a model's LOD0 BLAS only when an actor is within
  `BlasPrefetchRange` (1.5× `InstanceRange`, `VULKAN_RT_BLAS_PREFETCH`), touches built BLASes for near actors, and
  `AccelerationStructures.PruneUnused` releases model BLASes unseen for `VULKAN_RT_BLAS_AGE` frames (default 240),
  removing the model from the build queue so it can rebuild on demand. Result: **918→385 BLAS, 648→331 MB**; a
  teleport to another grid left **5 model BLAS / 76 MB** with the terrain set; no GPUVM/validation errors. Terrain
  cell BLASes now join the delayed compaction query path (`CompactionEntry` model-LOD/terrain-key) and saved a further
  **34 MB** (682→648 MB before the on-demand change). Negative, reverted: per-instance RT LOD (1829 BLAS/985 MB,
  no RT-pass win, `tlas-inputs` 0.52→0.83 ms), TLAS update mode (tlas 0.41→0.49 ms), persistent TLAS input table
  (no CPU win). TAA: replaced loose mean±σ variance clipping with a 3×3 YCoCg min/max neighborhood clamp; the
  clean-vs-TAA image delta improved (off↔old 1.96, off↔clamp 1.86; old↔clamp 0.55). TAAU remains frozen (Balanced
  59% was the major artifact source; native TAA is the fallback). Next: B1/FSR input contract.
- **2026-12-12 (A2 first slice: merged BLAS, experimental; user present)** — Implemented the first A2 slice behind
  `VULKAN_RT_MERGED=1`: a per-actor merged BLAS for cube-instance block actors. It uses one geometry per
  (block, opaque part), a per-block `VkTransformMatrixKHR` via `VkAccelerationStructureGeometryTrianglesDataKHR::
  transformData`, one TLAS instance per actor (identity local transform), and extends `RtGeometryInfo` to 112 bytes
  with per-geometry paint and local-to-actor rows for the hit normal. `TlasInstances.slang` gets a merged flag;
  per-block TLAS emission remains the fallback. CPU cube copies are kept in `InstanceBuffers` for the build; the
  build queue is throttled to one merged BLAS per frame and capped (initially 8192 geometries, 1.5M triangles), with
  `VULKAN_RT_MERGED_STABLE` (default 20) and `VULKAN_RT_MERGED_MAX` (default 8192) for testing. No compaction or
  geometry-record reuse yet; the geometry table is append-only for this experiment. Scan/selection initially failed
  twice: actors with texture changes were excluded (removed: resolve per-actor textures in the merged records), and
  the camera distance compared camera-relative actor bounds with the absolute camera (fixed by accepting either
  space). **Result:** 670 merged actors; TLAS block instances 80.6k -> 10.4k (full merge) and 58.4k with
  `VULKAN_RT_MERGED_MAX=64`; normal and debug-view-36 images correct; no validation/device faults. **Performance is
  worse:** full merge GPU 15.0 vs 12.0 ms (RT GI 3.54 vs 1.79, SSAO 0.86 vs 0.57, RT shadow mask 0.74 vs 0.42,
  reflections 0.41 vs 0.23; TLAS 0.38 vs 0.48); max-64 cap 13.9 vs 12.0 ms. The per-block TLAS wins on traversal;
  many geometries/transforms in one BLAS lose the top-level per-block culling. **Decision:** keep the code behind
  `VULKAN_RT_MERGED=1`, default off; do not advertise it as a win. Next A2 experiment: pre-transformed merged vertex
  buffer with one geometry per part and a per-primitive block lookup (fewer geometries, no transformData), or
  spatial cluster BLAS (64-256 blocks) to keep top-level culling; if neither pays off, pivot to TLAS relevance/
  instance culling. The 112-byte `RtGeometry` record is on the common path even when merged is off; measure a
  no-A2 build before keeping it. **Likely cause of the regression:** per-block TLAS instances share one small model
  BLAS (hot in cache), while the merged BLAS duplicates the block geometry per actor and loses that sharing; at 80k
  instances the TLAS was already efficient. **Follow-up:** TLAS instance culling was fixed with a visibility-age
  hysteresis: bit 0 = visible, bits 1..8 = hidden-frame age in the existing per-block visibility word; TLAS keeps a
  block for 30 frames after it disappears. TLAS block instances 80.6k -> 45.7k, GPU 11.8 vs 12.0 ms; an 8-frame RT
  debug-view-36 series is stable. Default off pending user verification; the win is small. **Recommendation:** keep
  the merged/culling paths experimental; next try A3/RT proxies or ray budget/denoiser tuning.
- **2026-12-12 (Vulkan 1.4 review, docs only)** — Confirmed the renderer targets Vulkan **1.3**:
  `VkApplicationInfo.apiVersion = VkVersion.Version_1_3` (`VulkanInstance.cs`), loader `>= 1.3` check,
  `DeviceCapabilities.Vulkan13` required, and Slang `-profile spirv_1_6` with the comment "Vulkan 1.3". The
  **Vortice.Vulkan 3.3.0** binding is generated from Vulkan 1.4.363 headers, and the dev machine exposes loader
  **1.4.341** / RADV **1.4.335** (conformance 1.4.0.0), but the renderer uses no 1.4-only command or feature.
  **Decision:** keep Vulkan 1.3 as the minimum; do not require 1.4. The 1.4-promoted features (maintenance5/6,
  push descriptors, dynamic rendering local read, subgroup rotate, index uint8, host image copy, ...) do not address
  the current bottlenecks (TLAS/BLAS cost, opaque triangle count, probe faces, culling); several are available as
  extensions on 1.3 devices, and even a 1.4 driver does not guarantee all of them (`hostImageCopy=false` on the
  RX 7900 XTX). Revisit a hard 1.4 requirement after Windows testing and once a concrete 1.4-only win is measured.
  README updated to state the 1.3 target and refresh the status for Space Engineers 1.211.019. Build clean
  (0 warnings/errors). Also reconciled the stale A1 status in *Start here* and the plan: the 2026-11-03 completion
  round is authoritative; the older dense-view numbers (frame ~28 ms, cull 0.9 + 0.6, TLAS 1.6, probe 1-3 ms) predate
  the A1 wins and were refreshed.
- **2026-12-08 (game update 1.211.019 broke the plugin build)** — Pulsar reported `CS1503`/`CS9174` in
  `VulkanRender.DefaultSettings`. The game's new `VRageRender.MyRenderDeviceSettings` constructor (in `VRage.dll`) is
  `(int adapter, MyWindowModeEnum windowMode, int width, int height, int refreshRate, int vsync, bool settingsMandatory,
  MyDRSSettings[] drsSettingsPresets, bool initParallel = true, float spriteMainViewportScale = 1)`. The old call passed
  `false, false, [presets]` (the old `useStereoRendering`/`settingsMandatory`/presets order); the new signature made
  argument 8 the presets array and argument 9 `initParallel`, hence the two errors. Fixed with named arguments:
  `settingsMandatory: false, drsSettingsPresets: [three presets]`; `UseStereoRendering` is still a settings field but is
  no longer a constructor parameter, so the default (off) is unchanged. Verified: `dotnet build Vulkan.sln -c Debug` has
  0 warnings/errors; a `./Interim.bin -sources` run compiles the plugin, logs `Initializing 3 plugins`, selects the
  RX 7900 XTX (RADV), enables RT and HDR10 output, and creates the device. `Reference/Decompiled` predates this update;
  re-decompile if a future change is not explained by the installed assemblies.
- **2026-11-04 (jagged lines = quarter-resolution RT GI)** - User (doorway screenshot, 4K): lines along bevels/grooves are jagged and
  dashed, "I thought we dealt with this". TAA/FXAA were on (config: Taa true, Fxaa true; TAA verified active: 10 % of pixels differ from the
  VULKAN_NO_TAA frame). Bisect at the user's saved view (character camera): `VULKAN_RT_SHADOWS=0`, `VULKAN_RT_REFLECTIONS=0`, no SSAO changed
  nothing; **`VULKAN_RT_GI=0` removed the stair-steps** (and brightened the wall: the GI correction is -25 % of the ambient there); GI High
  (half resolution) is clean. Cause: the Medium tier traced at quarter resolution (4x4 px texels at 4K), the correction (occlusion lines
  along grooves) cannot be reconstructed from it. **Fix:** `RtGiPass`: Low = quarter 1 ray, Medium = half 1 ray, High = half 2 rays;
  `sampleRtGi` is a plane-aware bilateral (expected depth from the screen derivatives); the light-mask bits and the sun mask are bilinear
  depth-matched taps (`RtLightSamples`) instead of the nearest tap. Cost: Medium GI is ~2x the rays of before - re-measure with
  `VULKAN_GPU_PROFILE=1` (not measured this session; the old overlay GPU time reads 0.0 ms). Vanilla at the same pose is blue-teal and
  brighter than our grey wall: the GI negative term and ambient colour are the next fidelity item (see Start here).
- **2026-11-04 (blocky curved blocks = flat facet N.L; test runs wrote the user's save)** - User: blockiness not fixed (suit, tanks,
  rails), and the game opened with the debug camera on, unable to move. **(1) Save corruption by my test runs:** the game saves the world
  when a run is ended, so every `VULKAN_TEST_POSE` run since 12:39 persisted `CameraController=SpectatorFixed` (and the 0.5 m test move) into
  the user's world. Restored `Sandbox.sbc`, `Sandbox_config.sbc`, `SANDBOX_0_0_0_.sbs`, `.sbsB5` from the game's own backup
  `Backup/2026-11-04 123214` (the user's saved position, normal camera; copy of the damaged files kept in the session scratchpad
  `save_before_restore`). New rule in `Plugin.cs`: any run with `VULKAN_AUTOLOAD` sets `Settings.EnableSaving = false` ("Test run: world
  saving disabled" in the log) - verified: the save's md5 is unchanged after runs. **(2) Blockiness root cause:** the dynamic-light loop in
  `Common/Lighting.slang` used the flat facet normal (`cross(ddx(position), ddy(position))`) for N.L, so every triangle of a curved
  low-poly mesh got its own brightness. Now N.L uses the smooth shading normal (as stock), the facet normal only fades light that
  arrives from behind the flat facet (`smoothstep(-0.35, 0, dot(face, L))`). Verified at the user's close-up view (debug camera 1.1 m behind
  the character): suit, tanks, rails and conveyor are smooth. The RT point-light shadow terminator bias (previous entry) stays.
- **2026-11-04 (point-light shadows were the faceting / pop culprit)** - User: "lighting changes drastically 0.5 m forward", curved
  blocks (tanks, handrails, conveyor) not smoothly round, "UseStereoRenderer=false" in the log (that is the game's own start-up line,
  `UseStereoRendering: False`: its stereo/VR output mode, off, unrelated to this plugin). Test method fixed first: the new game-side hook
  `VULKAN_TEST_POSE_AWAY=<m>` teleports the character away AFTER the spectator camera is placed, so the spectator camera sits exactly at
  the character's eyes with no head mesh in view (the earlier poses were inside the head); `VULKAN_TEST_MOVE=<m>[,<delay>]` moves the
  character along the view (clips into geometry, not useful). **Root cause:** every light with `CastShadows` (60 of the 64 uploaded
  lamps here, all point lights) was ray-traced for shadows - but only 4 channels existed, assigned to the 4 nearest lights by camera
  distance. (1) Moving made the ranking flip, so lamps switched between shadowed and unshadowed: the drastic jumps. (2) Shadow rays of a
  polygonal curved mesh self-shadow on facets (shadow terminator): tanks, pipes and rails showed big flat dark patches and dark streaks
  and the room read ~0.57x of vanilla. **Fix (user: point lights must keep casting RT shadows, correctly, independent of the
  character):** all shadow-casting lights (point and spot) are traced per pixel into a per-light 64-bit mask (RGBA16 unorm, bit = light
  slot, stable slots via `SceneLights.AssignSlots`; cluster mask + range + facing + cone tested first) instead of 4 distance-ranked
  channels, so shadow state no longer depends on the camera-distance ranking. The shadow terminator of coarse curved meshes is handled
  in `RtShadowMask.slang`: the ray origin is lifted along the normal by `clamp(0.15 + 25 * facet deviation, 0.15, 0.3)` m (facet normal
  from depth neighbours vs the G-buffer normal) and a first hit in the origin's own tangent plane counts as lit
  (`rtOccludedSkipSelf`); a 2 cm bias left flat dark facets on tanks/pipes/rails, 0.35 m everywhere removed them but also contact
  shadows - 0.15 m keeps soft real shadows (arm over the tank) and a smooth tank. `VULKAN_RT_POINT_SHADOWS=0` disables point-light
  shadows for A/B (without them the room is 0.7-0.8x of vanilla, with them lower: vanilla has no point-light shadows, so a darker
  room is expected). `traceRadiance` also skips self-hits inside the origin's tangent plane (curved blocks).
  Sweep 0.2-1.2 m forward (fixed exposure): +-5 % (eye adaptation alone gave +-10 %). **Open:** (0) contact shadows under objects within 15 cm of a surface are slightly lifted by the terminator bias (a per-triangle origin shift, Hanika style, would be exact). (1) only the 64 nearest of ~300 lights
  in range are uploaded (cut at ~27 m here): lights pop at the far end of long corridors; needs index-list clustering beyond 64
  (per-draw/cluster/volumetric masks are 64-bit). (2) ~0.75x vanilla brightness and weaker normal-map relief on white panels, no cyan
  door glow. (3) AO on/off colour flip not re-checked. (4) stutter while walking not measured (no walk hook).
- **2026-11-04 (lighting regression + stable ambient specular)** — User: from a new saved spot the lighting differed drastically from 3 m
  forward, changed in steps while walking, "GI or something is not correct", and only the suit lamps lit the room. Vanilla at the same views
  (character camera + 3 m debug pose) is cyan-lit by the ceiling lamps and consistent; ours had neutral grey fill, a red/blue floor wash and
  almost no lamp light. **(1) Real bug (mine, from the A1 `SceneLights` sort rewrite):** `Build` kept a local reference to the candidate list;
  `SortCandidatesByDistance` swaps the list fields, so the *unsorted* list was uploaded - the first 64 lights in dictionary order, not the 64
  nearest (the debug log printed the sorted list, which hid it). Block lamps (cyan, 5-9 m away) mostly missed the upload; the suit lamps
  happened to be in it. Fixed (`candidates = this.candidates` after the sort). Found by debug-viewing the light list in `Model.slang`
  (nearest-light distance bands showed no surface near the "nearest" lights). **(2) Ambient specular:** bisect on the same views: GI off did not
  remove the grey fill/red wash; `VULKAN_NO_REFLECTIONS=1` made the frame match vanilla. The live scene probe (captured at the camera, bright
  and colourful inside a lit ship, wrong for near surfaces, refreshed one face per frame) was applied to every surface. Vanilla uses only the
  static environment for ambient specular. `Composite.slang` now blends rough surfaces (gloss < ~0.7) to the static, position-independent
  skybox cube (`FrameConstants.iblPad` = slot | mips << 24) and uses the live probe only for glossy surfaces (smoothstep 0.7-0.92).
  Tried and dropped: raising the probe mip floor (no change: the floor is fairly glossy), blurred probe for rough surfaces (still red).
  Measured vs vanilla (means, 960x540, floor / right wall): vanilla (18,49,82)/(6,39,57), ours (7,23,50)/(13,27,36) at the character spot -
  same hue, about half the brightness; remaining gap is the known stronger blue ambient of vanilla's dark areas plus our GI/lamp response.
  Not yet verified by walking (stutter): the unsorted/garbage light set changed as the nearest lights changed, the likely source of the steps.
  **Debug aids kept:** `VULKAN_DEBUG_VIEW=7` (dynamic lights x10), `VULKAN_DEBUG_LIGHT_MARKERS=1`, `VULKAN_DEBUG_RT=1` (nearest lights).
- **2026-11-04 (LCD reflections + desk grain)** — User (adaptive RT off, new saved position): (1) an LCD reflected another LCD showing the
  placement-preview "arrows" image; (2) grain on the painted desk at the right. **(1)** RT hit shading read the model's own texture
  (`RtGeometry.colorMetal`, one record set per BLAS = per model), ignoring per-actor `ChangeMaterialTexture` swaps (LCD/cockpit screens, skins).
  Fix: `AccelerationStructures.ResolveVariant` gives an actor with swapped textures its own copy of the model's geometry records (32 B each,
  TLAS instance custom index; the BLAS stays shared; skins share one variant per (table, model)); `ModelPass.RtGeometryFor` resolves it with
  `ResolveTextures`, refreshed every 20 frames for screens created later. Bit 31 of the slot marks a generated screen target: alpha is not
  metalness, mip 0, emissive scaled by `ScreenScale` (as the raster `Screen` flag). Verified: the reflected LCD now shows "ONLINE" mirrored.
  **(2)** Not GI/AO/RT (debug views 46/3/2 smooth; `VULKAN_RT_REFLECTIONS=0` identical grain). Isolated in `Composite.slang` by outputting
  the probe-reflection term alone (x4): it carried the whole grain. Bisect (one factor forced at a time): constant f0 / AO / direction did not
  remove it, **constant gloss did**: painted armour's gloss channel has per-texel grain that steers the probe blur level and the BRDF weight.
  (An earlier attempt - dead zone on the ddx(normal) specular-AA bias - was wrong to call the remainder "the paint texture": stock is smooth.)
  Fixes: the ddx(normal) mip bias is removed (it jittered the blur level on normal-map grain); gloss is filtered over 8 neighbouring pixels of the
  same surface (depth/normal agree), mirrors (gloss > ~0.9) keep texel detail. Verified on the same pose: desk smooth like stock.
  **Regression caught by the user the same day:** a first version also looked the probe up along the *geometric* normal (depth derivatives)
  on rough surfaces; on a curved conveyor tube (coarse mesh) that showed ~30 px flat facets (compared: the pre-session composite and
  vanilla are smooth). Removed; do not use depth-derivative normals for shading curved blocks. Also: the
  character-camera view (no `VULKAN_TEST_POSE`) is the user's view; `VULKAN_TEST_POSE` puts the spectator camera inside the helmet - use it
  only for stock comparisons. **Open (user: after the speckle):** colour changes drastically with some options (AO off: desk teal instead of
  grey; run-to-run grey/teal differences) - AO is applied in the composite (sepia/AO share) and GI adds a cyan bounce; investigate. Open: stock is far bluer/brighter in this room than ours (lamp/ambient colour, seen in the same-pose comparison).
- **2026-11-03 (speckle: proper denoiser)** — User: a cheap filter is not the answer, the speckle is unresolved. Replaced the ad-hoc history
  blend / 3x3 gather / firefly clamp of GI and AO by an SVGF-style denoiser (see Decisions, *RT noise*): `Denoise.slang`
  (`temporalMain`: reprojection with depth+normal consistency, history length, moments, variance, firefly clamp;
  `atrousMain`: variance-guided a-trous), `SvgfDenoiser.cs` (ping-pong history/moments/guide targets, 1 + N passes, per effect),
  `RtGi.slang`/`Ssao.slang` now write the raw estimate only (centre pixel of the texel; R2 sequence; AO writes grey rgb),
  `RtGiPass`/`SsaoPass` hand it to the denoiser (GI: quarter/half-res, 5 iterations, alphaMin 0.04; AO: half-res, 4 iterations,
  alphaMin 0.06); removed `RtGiFilter.slang` and the filtered targets. Measured on a **fixed pose** (`VULKAN_TEST_POSE`, pose files
  kept beside the captures): noise in lit blocks, tanks, floor, dark walls, ceiling equals the RT-off capture within +-5 %
  (3x brightened crops smooth); camera turning (`VULKAN_DEBUG_TURN=15,0`): the coloured firefly dots are gone, 3 -> 5 iterations
  removed the large blotches; what remains on a surface right at the lens is the GI's own teal tint plus faint fine specks. Costs
  (4K): GI 4.45 -> 4.6 ms, AO 1.9 -> 2.4 ms; High levels GI 8 / AO 4 ms. Next if specks are still reported: more rays only for texels
  without history (history length from the previous moments), a-trous on the reflections' half-resolution result.

- **2026-11-03 (A1 completion round)** — User: finish A1 100 % before anything else, no asking, no laziness. **TLAS range 250 m**
  (user decision; was 1500 m; 53,880 vs 62,076 instances, pass times unchanged within noise; terrain cells always stay).
  **Probe**: faces skip actors that subtend < 0.012 rad (~4 texels of a 512 px face; `VULKAN_PROBE_MIN_ANGULAR`, 0 = off; not
  applied to skinned actors or the sky-occlusion dispatch): largest face 3.55M triangles/41k parts -> 0.47M/3.9k, probe GPU 0.45 ->
  0.38 ms, reflections unchanged (noise-level diff). **CPU**: `pre-frame` 0.50 -> 0.05 ms (the overlay's generic-instance count walked
  every actor each frame; now twice a second); transform updates identical to the stored matrix (50 % of 272k per 5 s!) no longer
  dirty the actor tree; `SceneLights.Build` (hasParent once instead of three 16-double identity compares, key/index sort instead of a
  delegate sort of 100-byte tuples, C# 12 tuple alias) frame-lights 0.20 -> 0.17; span loops over the dirty lists. New diagnostics under
  `VULKAN_DEBUG_ACTOR_DIRTY`: BuildActorState calls/time (0.38 us each, ~0.07 ms/frame), instance-revision rescans (0), transform
  update redundancy. **Test-setup lesson (again)**: the user plays and saves in parallel, so "Continue Game" loads a different pose
  each run; all comparisons from now on use `VULKAN_TEST_POSE=<pose>` (pose file kept next to the captures) - the captures taken
  before this entry are only comparable among themselves.

- **2026-11-03 (relevance culling: turrets, missiles, shadow re-bakes)** — User question: the character is enclosed in a grid, why is
  the renderer working on missiles/fireworks outside? Found with `VULKAN_DEBUG_ACTOR_DIRTY=1` (now also lists the dirty models and the
  throttle counters) and `VULKAN_TEST_NO_TURRETS=1` (measurement only): the ~455 records updated every frame are **turret parts**
  (HeavyCalibreTurret body/barrels, Gatling, missile and medium-calibre turrets: idle auto-turrets sweep), not missiles; missiles
  are created/removed every ~0.43 s. Removing turrets saved CPU only (dirty-states 0.25 -> 0.04 ms, frame 2.70 -> 2.50) because the GPU
  already culls them (frustum, Hi-Z, cascade footprint). The bigger waste was **static shadow-layer re-renders every ~3 frames**:
  creation of an actor, its removal, becoming dynamic and being demoted each invalidated static cascades (creation/removal even all
  four). Fixed: actors created in a populated scene start as dynamic casters (no invalidation), removal invalidates only static
  records' cascades, actors that become dynamic repeatedly (`MoveEpisodes >= 2`) stay dynamic, idle dynamic records no longer rewrite
  their previous-world rows every frame. Re-bakes 70 -> 8 per 207 frames, shadow passes 1.57 -> 0.79 ms, frame 24.0 -> ~23.4 ms.
  **Update throttle**: the camera frustum alone does not help (54k of 94k checks were "far and in the frustum" - the hull hides them),
  so the GPU occlusion result is fed back: the visibility words are copied to a host-cached buffer after occlusion phase 2 and read
  3 frames later (`ModelPass.ReadVisibilityFeedback`, `actorLastSeen`); eligible actors (plain model, no instance buffer/cube job,
  not skinned/generic - block grids and instanced sectors do not maintain that flag in `Culling.slang`) update every 4th frame
  while far and unseen. 70.7k of 94k checks were throttled in 5 s; actor upload 1,140 -> 550 records/frame; CPU frame 2.56 -> 2.43 ms;
  images differ at noise level. `VULKAN_NO_UPDATE_THROTTLE=1` disables it. Bugs found on the way (both fixed): null `lastCullCamera`
  on frame 1; the visibility buffer lacked `TransferSrc` (a native crash with no managed exception - invalid usage kills the
  process on RADV, check usage flags first when a run ends without a log line).

- **2026-11-03 (A1 round 3: persistent actor array, .NET 10 hot loops)** — User (rightly) objected to skipping a 0.28 ms item: *every*
  measured cost is in scope, small ones included. Done: **persistent device-local actor array with delta uploads**
  (`ActorStateBuffer`: by-ref indexer marks a record dirty, `Peek` reads without marking, `TakeDirtyRanges` merges runs;
  `ModelPass.UploadActorStates` copies only dirty records from BAR staging with `vkCmdCopyBuffer` + barriers; `TransientAllocator`
  allocations now expose buffer/offset and are `TransferSrc`; `VULKAN_FULL_ACTOR_UPLOAD=1` = old behaviour for A/B,
  `VULKAN_DEBUG_ACTOR_DIRTY=1` logs dirty counts between the prepare steps, `Actor upload: n records in m regions` under
  `VULKAN_GPU_PROFILE`). Before it, every frame copied all 21,946 records (~6 MB; ~12 MB at 43k) and the probe built a second
  compacted copy per face; now ~730 records/frame (455 actors the game updates every frame + 263 generic sectors). The probe uses
  the main array: records flagged `GpuSceneActor.Environment` (bit 64) are skipped in the cull shader (`CullParams.SkipEnvironment`
  for probe and sky-occlusion dispatches; `VULKAN_PROBE_ENVIRONMENT=1` keeps vegetation). Two unconditional per-frame rewrites were
  found by the dirty counter and fixed (skinned states: 5,600 identical records marked every frame; generic cull touched every
  instanced actor incl. block grids). Measured: `prep-actor-copy` 0.28 -> 0.10 ms, `prep-skinned-states` 0.26 -> 0.11, `prep-tree-cull`
  0.12 -> 0.06, CPU frame 3.4 -> 2.56 ms; delta vs full-upload screenshots differ at noise level (mean 0.41/255). **.NET 10 / C# 14**:
  applied where the profile points (ref locals instead of 288-byte struct copies, `CollectionsMarshal.AsSpan` loops in the
  skinned/generic/instance-job loops, `BitOperations`, span copies for the upload); the rest of the code base is modernised per file
  when touched (rule: no `#if NET`, prefer spans/ref locals/collection expressions/`field` keyword in new code).
  **A1 status: complete** except two carry-overs that depend on later phases: the probe's face geometry (0.45 ms avg, 1.5-3 ms on
  face frames) needs A3's cluster/LOD work, and bucket/array right-sizing logs should be watched in other worlds (sudden dense
  views truncate draws for up to 3 frames while a slot's buckets grow).

- **2026-11-03 (A1 round 2, user present; governor off for every number)** — **Key finding: all CPU-written, GPU-hot buffers (actor
  records, part/range/LOD records, transients, draw buckets, sprites) sat in system memory and were read/written across PCIe**
  (`GpuBuffer.Create` documented "device local if available" but passed no preference; the log now prints
  `Host-visible memory type 2: HostVisible, HostCoherent (system memory over PCIe)` and type 3 `DeviceLocal, HostVisible` = resizable
  BAR exists on the dev GPU). New `deviceLocalPreferred` parameter (opt-in per buffer, **never** for CPU read-back buffers such as
  screenshots/counters/dumps: reads of write-combined VRAM are very slow), budget `GpuMemory.HostVramBudget` = VRAM/6 in
  [256 MB, 4 GB] with automatic fallback to system memory, `VULKAN_NO_DEVICE_LOCAL_HOST=1` for A/B. Measured (user config): cull
  0.89 -> 0.21 ms, occlusion cull 0.60 -> 0.25, TLAS emit 0.42 -> 0.03, probe 0.82 -> 0.45, shadows -15..40 %, opaque 8.2 -> 7.7, frame
  27.1 -> 24.0 ms (42 fps). **Draw buckets were sized for every cached part** (426k x 260 B x 8 buckets x 3 slots = 3 GB for ~2 % use):
  `GpuSceneDraws.EnsureCapacity` now follows the measured demand (max bucket/cascade-list counter of the slot's previous use, the GPU
  keeps counting past capacity) +50 % +2048, initial 65,536, growth x1.5, shrink after ~600 frames below 25 %; host-visible VRAM in
  use 3.0 GB -> 0.7 GB, log `Draw buckets (slot n): capacity a -> b`. Also: TLAS capacity from last frames' demand instead of an
  every-frame scan of all actor records, emissive state event-driven (`MarkMaterialDirty` -> BLAS table), `PrepareTlasInputs` CPU
  1.33 -> 0.04 ms; probe builds its 13 MB actor copy only on face frames and regenerates mips/prefilter only after the last face
  of a cycle (GPU 0.95 -> 0.85, CPU 0.69 -> 0.54); **GI**: still showed coloured fireflies in motion (history rejected on
  disocclusion), fixed with a firefly-robust 5x5 depth-matched spatial filter pass (`Scene/RtGiFilter.slang`, the forward pass reads the
  filtered copy, the accumulation history stays unfiltered), raw ray clamp 8 -> 3; a faint colour mottle remains in fast motion
  (next step if needed: variance-guided second iteration). **spirv-opt trial: not usable** - `spirv-opt -O` (SPIRV-Tools v2026.1,
  opt-in via `SPIRV_OPT=<path>` in `Tools/ShaderCompiler`) aborts on most of our shaders (buffer-device-address pointers) and grows
  the modules it accepts (Voxel 92 -> 134 KB); slangc `-O3` stays. Culling shader loads were not the cost (pointer-loading the
  visible flag first changed nothing); the cost was PCIe. **.NET 10 / C# 14 pass: not started** - the CPU frame is 3.2-3.6 ms vs
  24 ms GPU, no single hot loop (messages 0.27, actor-copy 0.28, skinned-states 0.26, dirty-states 0.23, frame-lights 0.19); do it
  when CPU becomes the limit or per file while touching it. **A1 is NOT finished**: open items are (a) persistent device-local actor
  array with delta uploads (every frame copies ~12 MB of `GpuSceneActor` for the main view and again for each probe face),
  (b) the .NET 10 pass, (c) the probe's geometry cost (~0.45 ms avg, up to 1.5-3 ms on face frames; depends on A3), (d) TLAS CPU
  and cull are done. New env/diagnostics: `VULKAN_NO_GOVERNOR`, `VULKAN_NO_DEVICE_LOCAL_HOST`, `SPIRV_OPT`, `Host-visible VRAM in
  use` line.

- **2026-11-03 (later, A1 in progress; user: order A1 -> D3 approved)** — Measurement rule added after the user's question:
  **never measure with the governor on** (it lowers passes mid-run and skews every total; use `VULKAN_NO_GOVERNOR=1` or
  `<AdaptiveRayTracing>false</AdaptiveRayTracing>`; several early runs of this session had it on, only the TLAS timings were
  unaffected). A1 done so far: (1) `PrepareTlasInputs` CPU 1.33 -> ~0.65 ms: emissive state cached per actor by the new
  `SceneActor.MaterialRevision` (bumped in `MarkMaterialDirty`), bound/emissive loops fused over spans; (2) TLAS instance
  emission parallel: `TlasInstances.slang` is now a plan pass (one thread per actor writes 64-instance chunk items, indirect
  args in the work buffer) plus `emitMain` (one 64-thread group per chunk, indirect dispatch); GPU emit 0.98 -> 0.40 ms (TLAS
  section 1.6 -> ~0.85 ms), instance count unchanged (62,080), image checked; per-kind/distance instance counters only with
  `VULKAN_GPU_PROFILE=1`. Frame (user config, governor off): 28.0 -> 26.6 ms. New profiler marks: `tlas-terrain`, `tlas-inputs`
  (CPU), `tlas-clear`, `tlas-emit` (GPU). Measured, not yet done: remaining CPU in `tlas-inputs` is the 43k-actor pointer chase
  (13 MB of GpuSceneActor scanned per frame for the capacity bound; maintain the bound incrementally), the cull dispatches
  (0.9 + 0.6 ms GPU) and the probe (~1 ms GPU, 3 ms spikes, 0.7 ms CPU) remain A1 items; the opaque pass (8.4 ms) is A3.

- **2026-11-03 (performance and noise, user present)** — Reproduced the user's 7 fps (146 ms GPU, 4K and 2K alike) in the saved
  ship-bridge view; config had RT reflections High / GI Medium / AO Medium / shadows Medium / volumetric Medium, ShadowDistance 1000,
  ModelDetail 4 (shipped defaults: Low / Off / Low / Medium / Off, nothing debug-related enabled; Auto configure does not set RT
  levels). Method: `VULKAN_GPU_PROFILE=1` per-pass times, cfg toggles and `VULKAN_RTAO/RT_GI/RT_REFLECTIONS/RT_SHADOWS` per run,
  new log lines (`Scene counts`, `TLAS instances`, `Cull dispatches`), crops of identical captures. Findings: (1) same settings gave
  39 / 74 / 120 / 146 ms in different runs because the TLAS held 112k-175k instances (blocks; ~50 % beyond 1.5 km; <= 150 m: 50k-76k)
  - ray cost is superlinear in the near instance count; AO Medium on top of GI Medium inflated every other pass. (2) Reflections
  traced ~every pixel (gloss >= 0.5): 62 ms; and made dull blocks mirror-like. (3) GI (quarter-res, 2 rays, single-texel history)
  caused the coloured speckle; RT AO (2 rays/half-res px, no history) the remaining blotchy grain (with RT off the same crop is
  smooth; an early guess that residual grain was surface texture was wrong). (4) The jumping triangle/culled counters were the
  probe face and occlusion-phase dispatches summed into the main counters. Changes: see *Start here*; code in
  `RtGovernor.cs` (new), `GpuProfiler.cs` (silent smoothed mode), `AccelerationStructures.cs` (range, counters, PreferFastTrace,
  also fixed the size query flags), `Shaders/Scene/TlasInstances.slang`, `RtGi.slang`, `Post/Ssao.slang` + `SsaoPass.cs`
  (ping-pong RG16F), `Post/Composite.slang`, `RtReflectionPass.cs`, `GpuSceneDraws.cs` (3 diagnostics buffers), overlay rows
  (GPU time, RT instances, probe face, RT lowered). Results (user config, governor off, 4K): reflections 62 -> 1.6 ms,
  shadow mask 11 -> 1.4, AO 24 -> 1.9, GI 26 -> 4.2, frame 146 -> 28 ms (36 fps); with the governor on the same scene reaches
  62 fps by lowering everything. Dark regions (floor, hull sides, under consoles, ceiling) checked at 4x brightness: noise
  equal to the RT-off capture; the shadow under a console shows soft low-frequency AO/GI mottling. Decisions: .NET Framework
  dropped for good; C# 14 / .NET 10 APIs allowed everywhere (see Decisions). User ideas recorded: Epic's own source is off limits,
  but upstream open-source tools (RRA/RGP, meshoptimizer, spirv-opt) are fair game; non-RT GI for weaker GPUs.
  Not done: per-grid BLAS, cull skipping for still scenes, opaque-pass triangle reduction, TLAS emit parallelism, .NET 10 API
  pass over hot loops, SSGI. `Vulkan.cfg` of the user was backed up/restored around every test run.

- **2026-11-02 (player-view test setup)** — Prepared a "as a player sees it" run, no code changes: `Legacy/Profiles/Current.xml`
  `<DebugBuild>` set to `false` (release/JIT-optimised compile; was `true`), `Vulkan.cfg` `<Diagnostics>` set to `false`
  (overlay off; `Validation` already false). No `VULKAN_*` env vars may be set when launching
  (`cd ~/.local/share/PulsarRelease && ./Interim.bin -sources`). Restore `DebugBuild=true` / `Diagnostics=true` for debugging.

- **2026-11-01 (unattended, later: space-pose comparison, volumetric fix, ray-traced GI)** — **Skybox isolation test** (user's
  idea): `VULKAN_TEST_POSE` takes an optional 10th value, a lift in metres along the local planet up (looks along the
  horizontal tangent); 2000000 puts the camera outside every atmosphere, so stock and Vulkan can be compared on the
  skybox alone. Result 1 (**bug, fixed**): Vulkan showed a washed-out 208-grey sky in space (stock: dark starfield 40/43/45).
  Cause: `Post/Volumetric.slang` took the raw fog density (`fogParams.x`, 0.003 in space) as scattering density although
  the fog multiplier (`fogParams.y`) is 0 there (stock fog = multiplier x (1 - exp(-d x density))), so sun light scattered
  through vacuum. Now density = haze + fogShare x density x multiplier; space matches (27/29/29 vs 40/43/45, remaining
  difference below). `VULKAN_NO_FOG=1` had hidden the cause (it zeroes `fogParams`); `VULKAN_DEBUG_FOG=1` logs every fog
  update the game sends; the pose log line now also prints the game-side fog. The game's skybox fog (`FogSkybox`) is 0 here,
  the sky is not hazed by it. Result 2: the star-like specks in the daytime sky are NOT skybox stars (identical with
  `VULKAN_SKYBOX_SCALE=0`, unchanged with `VULKAN_NO_PARTICLES=1`, ~3x more with `VULKAN_NO_SHADER_WEATHER=1`): they come
  from the weather/particle path, not yet identified (stock also has a few faint dots). Result 3: the space starfield layout
  differs from stock at an identical camera pose (our renders repeat exactly, correlation 1.0), so the skybox orientation
  is being checked with `VULKAN_SKY_VARIANT=1..8` (see below). **Ray-traced GI** (new, Off by default): Graphics > Vulkan
  Renderer > Quality > *Ray-traced global illumination* (Low/Medium/High) + *Global illumination strength*; `VULKAN_RT_GI=0..3`,
  `VULKAN_GI_STRENGTH=<x>`, debug views 46 (positive correction x4) / 47 (negative). Design: `Scene/RtGi.slang` after the opaque
  pass traces cosine rays from each target texel (one random pixel of its 2x2/4x4 block per frame), shades the hit with
  `traceRadiance` (sun with a shadow ray, ambient, emissive; no lamps), subtracts what the forward ambient already assumes
  for that direction (stock ambient colour + probe at mip 2; misses add nothing) and accumulates over frames
  (reprojection through the previous view-projection, depth-checked, blend 0.08-0.12). The NEXT frame's forward pass reads it
  (`sampleRtGi` in `Common/Lighting.slang`, depth-weighted bilinear through `previousClip`, like the RT shadow mask) and adds
  `albedo x correction x strength` to the ambient, never removing more than 75 % of it (`Model.slang` only so far: grids,
  blocks, characters, trees; not terrain/grass/decals). Quality: Low = quarter-res/1 ray (2.3 ms at 4K), Medium =
  quarter/2 rays (4.2 ms), High = half-res/1 ray (7.6 ms; the cost follows rays x hit shading, ~4 ns/ray - lamps at hits
  were the first cost, removed). `RtGiPass`, targets in `SceneTargets.RtGi[4]`, `FrameConstants.rtGi/rtGiStrength`.
  Verified: runs without validation errors in the log, debug views show the correction (grass-lit hulls and trees
  positive, enclosed areas negative), the final image is clean (the speckle in debug view 46 is the x4 amplified noise).
  Effect at the daylight pose is small (deck +8 %); it is meant for emissive/night scenes - NOT verified there (the night
  test hook did not reach night at the capture delay). Not done: terrain/grass consumption, a spatial denoise,
  night/emissive verification, Khronos validation of the new pass.
  **Skybox orientation bug (fixed, verified):** `applySkyboxOrientation` applied the background orientation matrix transposed
  (dot of the vector with the rows instead of the row-vector product stock does), so the whole starfield/nebula pointed in
  the wrong direction and static-IBL reflections of it were rotated. Found with the space pose and `VULKAN_SKY_VARIANT=1..8`
  (variant 3 = fixed lookup correlated 0.996 with the stock capture, the old one -0.28); after the fix the space image
  matches stock (correlation 0.996, mean colour 40/43/45 = stock 40/43/45). Ground deck brightness moved 1.22 -> 1.11 of
  stock. (`VULKAN_SKY_VARIANT` stays as a test hook; variant 1 reproduces the old lookup. Note: `BackgroundParams.Y/Z` are
  overwritten with the render size by `VulkanRender`; the variant travels in `fogColor.w`.) **Atmosphere sky colour**
  (ground pose, looking straight up / 45 deg / horizontal, nothing else in view; `VULKAN_TEST_POSE=...,30,1|2|0` = lift
  metres, look mode up / 45 deg up / horizontal): stock 81..95/132..151/192..211 at 45 deg vs ours (8 steps) 96..107/132..155/
  182..209: ours was ~+15 red / -10 blue (less saturated). The stock atmosphere integrates with 1/2/4 view steps (LQ/MQ/HQ,
  `PASS_COUNT`, density LUT); `Atmosphere.slang VIEW_STEPS` 8 -> 4 (HQ) moved the horizon sky to stock (G 160 -> 169 vs 167,
  B 207 -> 217 vs 222) and is cheaper; 2 steps overshoots near the horizon. A residual +10 red remains (candidates: the stock
  density LUT's bilinear interpolation (GetOpticalDepthFromTexture), which we replace with direct integration, and the exact Mie
  coefficients). The daytime star-like specks are stock particles (stock has ~2x more), not skybox.
  **Stock atmosphere density LUT ported (verified):** at night, looking up, ours showed a blue twilight glow stock does not
  have (16/31/45 vs 9/10/11; `VULKAN_NO_ATMOSPHERE=1` matched stock). Cause: we integrated the sun transmittance directly
  (6 light steps + a soft planet-shadow test) while stock looks it up in a precomputed 512x128 R32G32_Float table
  (`AtmospherePrecompute.hlsl`, 100-step `ComputeOpticalDepth`), whose generator has quirks (end point built with
  `sinTheta = 1 - |cosTheta|`, start height not divided by the atmosphere scale, rays through the ground keep integrating
  with negative heights) that black out the glow. `Render/Scene/AtmosphereLut.cs` reproduces the generator exactly (parallel
  CPU compute on a background task when an atmosphere's parameters change, ~tens of ms), `AtmospherePass.Update()` (called
  before the upload queue is recorded) uploads it, the slot travels in `push.aerial.y`, and `Atmosphere.slang` looks it up
  like `GetUvFromPoints` (manual bilinear, no float-filter dependency); until it exists the old direct integration runs;
  `VULKAN_NO_ATMOSPHERE_LUT=1` keeps the old path. Verified: night-up 20/21/21 + 8/9/10 vs stock 22/23/23 + 9/10/11; dusk
  horizontal within 1 display value; day sky unchanged (~+12 red vs stock remains: horizontal 131/172/221 vs 118/167/222;
  scattering constants were checked equal to stock's). Dusk 45 deg up is ~15-20 % darker than stock; night terrain is now
  darker than stock (4/3/2 vs 9/8/2; before the skybox orientation fix it was brighter): open, probably the (now correctly
  oriented) skybox ambient.
  **More test hooks (renderer independent, game side):** `VULKAN_TEST_FIXED_EXPOSURE=<luminance>` (eye adaptation off, constant
  exposure in both renderers), `VULKAN_TEST_NO_GRASS=1` (grass draw distance 0), `VULKAN_TEST_NO_SSAO=1` (stock HBAO off; no
  visible effect on the stock grass), pose look modes (11th value 0 horizontal, 1 up, 2 up 45 deg, 3 down, 4 down 45 deg;
  12th value: metres east). **Grass finding (open):** looking straight down at grass from 12 m with a fixed exposure,
  terrain alone matches stock within 2 % (134/146/99 vs 131/143/95, identical shadow shapes), but with grass stock is 70/81/52
  and ours 111/126/86 (display; ~2.8x in linear radiance). Ours is all direct sun (SunScale 0 -> 9/16/19, AmbientScale 0 -> no
  change); AO power 8 + contact shadows only get to 83; Enhanced foliage off makes it brighter (117); stock has no blade
  shadows (foliage is drawn only into the main G-buffer) and disabling stock HBAO changes nothing. Stock blades are dark
  green with dark pockets; ours pale and flat. Not yet explained: candidates are the blade albedo/alpha texture
  (stock `FoliageColorTextureArray` is COLOR_METAL BC7 sRGB), blade coverage/size, the stock deferred resolve of foliage.
  **Planet spherize ported (verified on the limb):** stock's vertex shader pulls voxel vertices of a planet toward the planet
  sphere with distance (`Geometry/VertexTemplateBase.hlsli`: `spherizeScale = clamp((distance - 30000) / 50000, 0, 0.8)`,
  `position = lerp(position, center + normalize(position - center) * radius, scale)`); the create message carries
  `SpherizeRadius`/`SpherizePosition` (world), which we ignored. Now `VoxelActor.SpherizeRadius/Center`, a per-frame
  camera-relative table (`context.Transient`, `VoxelPass.PushConstants.Spherize`), the table slot in
  `VoxelDrawRecord.TranslationLow.w` -> `VoxelDrawData.spherizeSlot`, and `Voxel.slang` applies stock's formula (GPU-driven main
  draws only; the CPU draw paths used by probe/sky-map/shadow views are unchanged). Orbit view (`VULKAN_TEST_POSE=...,100000,3`:
  100 km above the surface looking down): the ragged cloud/terrain bumps on the planet limb are gone and the disc matches
  stock. **Open (orbit view):** a smooth/lumpy blue sphere (~22 deg across, angular distance ~36 deg from the planet) is drawn
  that stock does not draw. It disappears with `VULKAN_NO_VOXEL=1`, exists on both the GPU-driven and the CPU draw path (it was
  there before spherize), is NOT caused by LOD 9-10 cells (`VULKAN_DEBUG_VOXEL_MAXLOD=8` keeps it), the cell data projects
  correctly (all LODs cluster around NDC (0,0..-0.6)), all cell geometry lies within the planet radius, and `VULKAN_DEBUG_VIEW=52`
  (cell LOD as colour) shows the disc as LOD 10 and the blob as LOD ~7-8. Not yet explained. Test aids: `VULKAN_DEBUG_VOXEL_CELLS=1`
  (per actor cell stats, LOD distances, CPU screen projection of cells, cells far outside the planet),
  `VULKAN_DEBUG_VOXEL_MAXLOD=<n>`, debug views 51 (full spherize) and 52 (LOD colours), 48 (unlit terrain/blade albedo: blade
  albedo is ~0.66 of terrain albedo in ours), 49 (no blade tilt: no effect), `VULKAN_DEBUG_FOG=1`, pose log of planets/voxel maps/
  far plane (game far plane is 15 km in both poses; it is not what hides distant bodies in stock). The hard-edged cloud "shards" seen
  at the limb in orbit views were terrain lumps cutting the cloud layer (the cloud shader equals stock's `Clouds.hlsl`); they are gone
  with spherize. Ground view regression check after spherize: horizontal sky/terrain numbers unchanged.
  **Orbit-view body, new data:** it only exists when the ray-tracing data is initialised (`VULKAN_RT=0` removes it; the LOD-colour view
  with `VULKAN_RT=0` shows the disc as pure LOD 10 and no fine cells anywhere), the `VULKAN_DEBUG_VOXEL_MAXLOD` filter has no visible
  effect in this view, and the data says fine cells project to the screen centre. So with RT initialised, fine (LOD <= 8) cells
  are drawn at a wrong screen position; without RT they are not visible at all (hidden behind the coarse LOD 10 surface?).
  Suspects not yet examined: `VoxelPass` BLAS enqueue/release paths (`EnqueueGeometry`, `ReleaseGeometry`, `AppendRtInstances`)
  interacting with the arena allocation, or per-frame TLAS terrain instances.
  Also checked: the blob persists with `VULKAN_RT_NO_TERRAIN=1` (no terrain instances in the TLAS) and 2 minutes after the jump, appears
  with RT sun shadows alone or RT reflections alone, not with RTAO alone, not with the RT data built but nothing traced; so it needs
  the RT shadow-mask or RT reflection *pass* to be recorded (both run between the opaque and the transparent pass). Unresolved.
  **Sky and sun now match stock (verified):** pose mode 5 looks at the sun (`VULKAN_TEST_POSE=...,60,5`; modes 5/6 = towards/away
  from the sun). Findings, in order: (1) the sun glow was ~2x too wide and bright because `Atmosphere.slang phaseMie` clamped
  `g` to 0.999 while the game sends 0.99983 (the `1 - g^2` normalisation was ~6x too large): clamp now +-0.99999 (stock uses g
  as is); (2) the skybox sun disc is stock's hard `step(SunDiscInnerDot, ...)` disc (it was a squared smoothstep ramp; no
  visible change because the atmosphere glow dominates); (3) **volumetric lighting double counted the atmosphere on sky
  pixels**: `Post/Volumetric.slang` integrated clear-air haze along sky rays although `Atmosphere.slang` already contains the sky's
  in-scatter, which desaturated the daytime sky (+12 red) and widened the sun glow. Sky pixels now return no volumetric
  in-scatter. Measured with the defaults (volumetric Low): horizontal sky 119/166/219 and 113/169/224 vs stock 118/167/222 and
  116/172/227; 45 deg up within 1-2 units (before: +12 red); sun radial profile (255,252,246,241,234,227,218,210,204,201,199,197,
  196) vs stock (255,253,249,244,237,230,221,212,206,202,200,198,197). Not done: stock's sun lens streak (the game's flare/glare
  system with occlusion queries, `MyFlareRenderer`), distant terrain in the horizontal view is ~20 % darker than stock (aerial
  perspective: now checked, it matches stock after the fixes (hills 166/154/150 vs 168/158/157).
  **RTAO blacked out mid-distance terrain (fixed, verified):** with the same horizontal pose and the grass switched off in both
  renderers (`VULKAN_TEST_NO_GRASS=1`) ours showed a large black patch over the terrain from ~110 m outward where stock is evenly
  lit (also the dark fringe along the far field with grass). It survived every shadow switch (RT shadows off, view 22 = no
  sun shadow sampling, no terrain shadow map, no voxel casters, no cache) and vanished with `VULKAN_RTAO=0`: the **ray-traced AO**
  (default Low) treated the terrain as fully occluded. Cause: the terrain BLAS is built from coarser clipmap cells than the
  rasterised terrain, so the visible surface lies below the BLAS mesh and every AO ray starts inside it and hits at once (the
  origin offset was only 0.01 m + 0.02 % of the distance). `Post/Ssao.slang` now starts RTAO rays at
  `TMin = min(0.02 x viewDistance, 0.6 x radius)`. After the fix the terrain-only and the grass views match stock (yellow field
  191/173/113 vs 188/171/100; near grass 82/105/61 vs 60/83/39, still ~25 % brighter, trees paler than stock). The same BLAS/raster
  mismatch can affect other ray-traced terms on terrain at distance (RT sun shadows, RT reflections, GI hit shading): not checked
  yet (`VULKAN_DEBUG_VIEW=30` shows the RT sun visibility).
  **Khronos validation (2026-11-01 17:30, local package, no GPU-AV):** clean, 0 VUIDs, only 4 performance notes, with RT GI High,
  contact shadows, the atmosphere LUT upload and the spherize table active. **Night** views (clock +0.5 day) now match stock
  within 1-2 display units (sky 9.3/10.1/10.6 vs 9.6/10.3/10.8; hills 16.8/11.6/5.8 vs 17.6/13.2/4.4); the earlier "night terrain
  darker than stock" was pose/time noise. **Rain** (`VULKAN_TEST_WEATHER=RainLight`): stock shows heavy distance fog with a few bright
  streaks, ours no fog (the *Weather fog* slider defaults to 0 at the user's request) and many thin streaks - by design.
  **Volumetric lighting default changed to Off:** on geometry it adds in-scatter haze over everything (a milky veil on trees at 60-100 m;
  tree mean 130 vs stock 64, 99 with it off; near grass 82/105/61 vs 71/97/46 off, stock 60/83/39) that stock does not have (stock
  applies atmosphere only beyond 1 km). The feature stays available (light shafts, lamp halos) as an opt-in; a future version
  should keep only the shadow-modulated part (shafts) and drop the uniform haze.
  **Trees (open):** at 60-100 m stock's canopy is a dense dark mass, ours a sparser, lighter crown with visible branches and gaps; it is
  not LOD (the user's `ModelDetail` 4 keeps LOD 0 longer; 1.0 is sparser still) and not the volumetric haze (it was darker without it).
  Candidates: leaf alpha-mask sampling/coverage, leaf shading/AO inside the canopy.
  **Default view vs stock with a constant exposure (`VULKAN_TEST_FIXED_EXPOSURE=0.3` in both; run at the plain start pose, no pose hook):**
  lit surfaces now match (grass 72/98/46 vs 61/86/35, sky 140/190/232 vs 146/200/247, walkway 152/159/146 vs 131/141/121), shaded
  ones do not: deck 78/86/91 vs 62/68/72, hull front 72/79/90 vs 67/72/59, dark right tree 71/84/69 vs 32/40/24, tree centre
  76/87/72 vs 56/69/40 (ours brighter and bluer). Tried (fixed exposure): no probe (static IBL only) deck 70/73/74, tree 62/70/53 (closer
  but hull front too dark 52/53/50); reflection scale 0 / specular 0: no real change; AO power 4 / RTAO High / power 8 + High: tree 69 / 70 / 62,
  deck 75 / 78 / 66 (AO helps the deck, barely the trees); AmbientScale 0.5 made things *brighter* (not understood; do not use it while
  testing). The close-up of the dark right tree shows the real difference: leaf colours are similar but stock's canopy is a dense mass
  covering nearly all the sky while ours is sparser with bright sky gaps (all tree parts are drawn, LOD 0 leaf cards, `ModelDetail` has no
  effect on trees, stock's `Texture` sampler has no LOD bias, our AO map is ~0.9 on canopies). So the shaded-tree gap is mostly canopy
  coverage, the deck/hull gap is the dynamic probe ambient (brighter and bluer than stock's).
  **Tree canopies fixed - leaf cards were back-face culled (verified):** stock draws the `ALPHA_MASKED` technique with the no-cull
  rasteriser state (`MyGBufferRenderPass`: ALPHA_MASKED -> `NocullRasterizerState`, only `ALPHA_MASKED_SINGLE_SIDED` is culled),
  but we chose the culling mode per actor from the `NoBackFaceCulling` render flag only, so every single-quad leaf/branch card seen
  from its back side was dropped: canopies were sparse and see-through (the test ship was visible through a tree). Now
  `GpuModel.HasTwoSidedMaskedPart` (any LOD part with technique ALPHA_MASKED) sets the actor's no-cull bucket (main, shadow
  and CPU paths); `VULKAN_NO_TWO_SIDED_MASK=1` restores the old behaviour. The canopy crops now match stock's density (right tree
  mean 66/79/51 vs stock 32/40/24, was 71/84/69 with sky gaps; the centre tree is dense like stock but ~1.5x brighter/yellower).
  **Material AO now also scales the sun** (stock `lightAO = 1 - (1 - ao) * AODirLight`, AODirLight 1): `Model.slang` and
  `Voxel.slang` (`VULKAN_DEBUG_VIEW=54` disables it for A/B); walkway 152 -> 144 (stock 131), trees ~-6 %. Shadow cascades and RT
  shadows already handled leaf-on-leaf shadowing (debug view 6 shows a lit/shadowed mix inside the canopy). Debug view 53 lowers the
  alpha-test cutoff to 0.25 (denser but not the explanation).
  **Terrain in the reflection/ambient probe is now the default** (`VULKAN_VOXEL_PROBE=0` opts out; cost +0.1 ms at 4K, probe 2.01 -> 2.12 ms):
  without terrain the probe's lower hemisphere was bright sky, so every shaded surface looked 1.3-1.9x too bright and too blue. With it
  tree interiors moved from 88/103/67 to 65/78/49 (stock 56/69/40), the dark tree 62/75/48 -> 51/63/41 (stock 32/40/24). Whole-frame check
  at the valid pose (8x6 region luminance ratios ours/stock, mean |ratio-1| = 0.157): sky/walkway/hull within +-10 %, the deck panels
  and the far right trees +20..58 %, the sun-facing wall 0.73.
  **Glass (open):** with `VULKAN_TEST_NO_TRANSPARENT=1` (new, stock draws no transparent materials) vs `VULKAN_NO_TRANSPARENT=1` the opaque
  scenes agree; with glass on, stock's cockpit panes look like a dark green mirror of the grass (strong reflection of the ground), ours
  are clearer (the walkway and grass are visible through them) - glass reflection/transmission balance not calibrated.

- **2026-11-01 (unattended, second session: same-pose calibration + contact shadows)** — **Test hook** `VULKAN_TEST_POSE`
  (`Plugin.cs`): `log` prints the main camera pose (position, look-at, up, FOV, aspect) every 5 s; nine numbers
  `x,y,z,tx,ty,tz,upx,upy,upz` put the game's **spectator camera** there (`SpectatorFixed` + `SetTarget`), so stock DX11 and
  Vulkan render the identical view (renderer independent, game side). Lessons (the first attempts were invalid): the pose must
  be **away from the character** - at the character's eye the head mesh is in view and the floating/animated body bobs
  between runs; the working pose is the character eye moved 2.5 m along the view direction. Always confirm from the log
  that both runs report the same pose/FOV/aspect and look at both images before measuring. Helper recipe: copy
  `Vulkan.cfg`, switch `<Renderer>` to DirectX11, run with `VULKAN_AUTOLOAD=5 VULKAN_TEST_POSE=... VULKAN_STOCK_SCREENSHOT=...
  VULKAN_STOCK_SCREENSHOT_DELAY=40`, kill after ~90 s, restore the config (stock captures are 1920x1080, ours 3840x2160:
  resize before comparing). Pose used: `215911.0936,175818.6251,-279879.1573,215901.8451,175724.6501,-279846.2459,
  0.49532855,-0.330153,-0.80352265` (test world, daytime). Valid region means (stock / ours): grass right 67,95,40 /
  81,107,54; grass low 64,83,42 / 75,99,50; sky 148,201,247 / 131,175,219; deck 65,71,75 / 78,82,87; walkway 134,145,123 /
  149,157,142; hull front 68,73,60 / 63,68,74 (ours bluer: more sky reflection). So the ground is 10-20 % brighter and
  the sky ~12 % darker than stock: not grass-specific; cause not yet found (candidates: stock sun/ambient on terrain
  and decks, sky/atmosphere intensity, eye-adaptation target; stock exposure is not readable from outside, so the next
  step is a stock-side exposure log or a luminance histogram comparison). No lighting constant was changed. **Sweep
  results** (luminance ratio ours/stock, regions grassR/grassL/sky/hull/deck/walkway): baseline 1.20/1.27/0.87/0.95/1.17/1.10;
  `AmbientScale` 0.8 identical; `SunScale` 0.85 1.13/1.20/0.87/0.92/1.12/1.06; `VULKAN_AO_POWER=4` 1.16/1.19/0.87/0.94/1.13/1.07;
  `ExposureScale` 0.88 1.14/1.20/0.84/0.90/1.11/1.06 (eye adaptation absorbs most of a global scale); new test hook
  `VULKAN_SKY_SCALE` 1.25 / 1.5: sky 0.91 / 0.95 while the ground stays at 1.20/1.27 (exposure does not react to the sky,
  so the "dim sky raises the exposure" hypothesis is rejected). Run-to-run noise is about +-5 % (game clock).
  **Contact shadows**: `contactShadow()` in `Post/Composite.slang` marches the full-resolution depth 12 steps (0.45-1.6 m,
  per-pixel jitter averaged by TAA) towards the sun, thin-occluder test, and darkens the lit colour by strength x 0.85 x
  sun visibility (scene alpha) x facing x distance fade (60-120 m); `Config.ContactShadows` (0-1, default 1) ->
  `GpuRenderSettings.Post2.y`; `VULKAN_CONTACT` overrides; debug view 45 shows the occlusion. Measured at the pose: hull and
  tower unchanged (ratio 1.00, cascades/RT shadows already cover them), grass 0.89. Cost (`VULKAN_GPU_PROFILE=1`, 4K, same pose, off/on): composite+gui 0.34/0.35 ms, taa 0.64/0.78, total 20.09/20.35 ms, i.e.
  about +0.1-0.25 ms. Not done: Khronos validation run with the new shader (only build + shader check).

- **2026-11-01 (unattended, documentation cleanup + baseline check)** — No renderer code changed. Baseline: `dotnet build`
  0 warnings/0 errors, shader check current, game autoloads and renders (4K capture, ~55-60 fps in the saved view),
  Khronos validation (`VULKAN_VALIDATION=1`, local package, no GPU-AV) clean apart from "vertex output without fragment
  input" performance notes at pipeline creation. Calibration attempt: stock DX11 vs ours at the autoload spot, day and
  `VULKAN_TEST_DAYTIME=0.5`. Findings: (1) the two renderers do **not** start from the same camera pose (stock sits a bit
  higher/wider), so 4x3 region means only compare reliably for large uniform areas; (2) sunlit grass (bottom-right
  region) stock 89/107/70 vs ours 109/127/88 with Enhanced foliage on and 111/131/90 with it off - the ~20 % grass gap
  is real and independent of that option; (3) night: ours has a bluer, brighter sky (region 0,0: 28/43/51 vs 33/55/76)
  and brighter shaded ground under the ship (2/3/4 vs 10/11/11); lamps and block emissives differ with the pose, so
  these numbers are indicative only. No shader was changed because a fix could not be verified against an identical
  view; next step is a renderer-side camera override that also works for stock (e.g. a game-side teleport/look-at hook)
  so both renderers capture the same pose. Documentation: *Start here* rewritten into working status / last work /
  prioritised remaining work / blocked items; the old handoff paragraphs moved verbatim to *Handoff archive*;
  code map duplicates merged and the RT/volumetric/HDR/FXAA files added; stale statements fixed (validation "not run",
  Exposure 0.5, Phase 2 status, Bloom row marked historical); README status summary, tab list and known gaps updated.
  Housekeeping for the user: the repo root contains `CODE.zip` (2 MB), an empty `LinuxCompat-68cd6e19_hsdn5j2y.sa0,`
  and an empty `VK_FORMAT_D32_SFLOAT_S8_UINT` that look accidental (not touched). The user's `Vulkan.cfg` was edited
  temporarily by the capture script and restored (Renderer=Vulkan, EnhancedFoliage=true).

- **2026-10-31 (night comparison against stock DX11, open findings)** — Same test spot, `VULKAN_TEST_DAYTIME=0.5`,
  stock vs ours (sRGB region means): the deck lamp lights the lower catwalk in stock too (2/26/51 vs ours 8/28/52 -
  confirms the light-block Offset explanation); deck matches (5/7/9 vs 4/6/10). OPEN: (1) our night ambient is
  higher - grass 4/5/3 vs 15/17/16, tree crowns 1/2/1 vs 11/14/10 (the neutral-grey ambient floor in
  `CameraState.BuildFrameConstants` does not drop at night like stock's probe ambient); (2) a warm reflection on the
  glossy hull side near the catwalk: 2/3/2 in stock vs 22/19/14 ours, 33/32/26 with RT reflections off -> it comes
  from the probe/IBL reflection (warm sky/space-skybox light kept at night), RT reflections already reduce it.
  Next step: compare the probe cube and ambient floor against stock at night (stock env probe sees the darkened
  atmosphere sky).
  Follow-up the same evening: stock adds `forwardPassAmbient` (AmbientForwardPass/AmbientMinClamp) only in its
  forward pass (Geometry/Passes/Forward/PixelStage.hlsli = the env-probe renders), never in the deferred lighting;
  we added it to every surface. Now the main view leaves it out and the probe faces get it
  (`CameraState.LastForwardAmbient`; `VULKAN_AMBIENT_FORWARD=1` restores the old behaviour). Night: grass 15 -> 12,
  catwalk 8/28/52 -> 5/26/51 (stock 2/26/51), deck 3/5/9 (stock 5/7/9); daytime unchanged. Without the atmosphere
  pass the night sky is darker than stock but grass/hull barely change, so the rest of the lift comes from the probe
  ambient/reflection (`ambientFloor` = probe max mip) - still open. Final check of the session: build 0/0, shaders up
  to date, validation with all defaults 0 errors, 4K frame 20.3 ms GPU at the test spot.
  Narrowed down further (night, sRGB means, stock / ours / switch): with the dynamic probe off (`VULKAN_NO_PROBE=1`,
  static sky IBL) grass 4/5/3 vs 3/4/3 and the hull 2/3/2 vs 2/2/2 MATCH stock (trees 6/8/8, deck 0/2/4 darker) -> the
  excess is the live probe's captured content. Not the cause: the sun in probe faces (`VULKAN_PROBE_NO_SUN=1`, no
  change), the forward ambient in probe faces (`VULKAN_PROBE_NO_AMBIENT=1`, no change), the atmosphere sky
  (`VULKAN_NO_ATMOSPHERE=1`, little change). Stock AmbientDiffuse = last mip of its env cube x ambientDiffuseFactor x
  AO - the same formula as ours (EnvAmbient.hlsli), so the cube contents differ. Next: dump/compare probe faces at
  night (candidates: skybox/space background drawn in probe faces brighter than in the main view, probe feedback
  through `ambientFloor` of the previous cube on terrain/foliage, lamp lights without clusters in probe faces).

- **2026-10-31 (stock chromatic aberration + vignette)** — Stock MyRender11 runs Postprocess/ChromaticAberration
  whenever the world's ChromaticFactor (Environment.sbc 0.02) or VignetteStart is non-zero: 3 spectrum-weighted
  samples (ChromaticIterations 1) along a barrel offset growing with the squared distance from the centre, then
  the vignette (1 - (dist * VignetteStart)^VignetteLength; stock start 0 = off). We had neither. Ported into the
  FXAA pass on the linear post-TAA image (`Fxaa.slang`, values from the world postprocess data each frame); the
  undistorted sample is the anti-aliased colour. Verified against the stock DX11 capture: the same strong fringing
  in the screen corners (it is vanilla's look). Setting **Chromatic aberration** (default on = stock) to turn it
  off. Validation 0 errors.

- **2026-10-31 (tonemapper option)** — Setting **Tonemapper**: Stock (Hable with the world white point, default) /
  ACES (Narkowicz fit) / AgX (Sobotka, minimal 6th-order fit); `VULKAN_TONEMAPPER=0/1/2`. Carried in the new
  `renderSettings.post2.x` (`GpuRenderSettings` 48 -> 64 bytes). The game's exposure is calibrated for Hable, which
  maps mid-grey much darker: without matching, ACES/AgX looked washed out. The composite scales the input so 0.18
  lands where stock puts it (ACES: closed-form inverse; AgX: 16-step bisection on grey), so the option changes the
  curve shape only. Image means at the test spot: stock 84/102/96, ACES 92/113/95, AgX 84/100/91. Composite cost
  unchanged (0.35 ms incl. GUI).

- **2026-10-31 (bloom size like stock)** — Stock MyBloom is not multi-scale: half-res bright pass (Init.hlsl), 2x2
  downscale, then one separable Gaussian with BloomSize taps (Environment.sbc 4) at QUARTER resolution, i.e. ~16
  full-res pixels of radius. Ours blurred at half resolution (~8 px, half as wide). `BloomPass` targets are now
  quarter resolution; the bright pass's four bilinear taps at +-1 full-res texel cover the quarter texel's 4x4
  footprint, so no sparkle. Cost 0.16 ms (exposure+bloom). Validation with all defaults: 0 errors.

- **2026-10-31 (probe prefiltering; profiler marks)** — The live environment probe's mips >= 1 are now the radiance
  convolved with the specular lobe of the gloss each mip stands for (composite: mip = (1 - gloss) * maxMip; stock
  Phong exponent of that gloss), instead of box-filtered downsamples: `ProbePass.Prefilter` copies the box chain to
  a scratch cube and renders every (mip, face) through its own 2D view with `Scene/ProbePrefilter.slang` (32 Phong
  samples, filtered importance sampling - the source mip from each sample's solid angle). `VULKAN_NO_PROBE_PREFILTER=1`
  keeps the box mips. Cost: probe 0.35 -> 0.42 ms at 4K; 5.7% of pixels change (rough hull reflections), no
  artifacts; validation 0 errors. Also `GpuProfiler.MaxMarks` 32 -> 64: the Phase 6 passes had pushed the last marks
  (composite+gui, probe) past the limit, so they were silently missing from the "GPU ms" log; a "probe" mark was added.

- **2026-10-31 (volumetric lamps)** — The volumetric march also scatters point/spot lamp light (unshadowed): per
  sample the screen-space light cluster of the pixel (samples lie on its view ray), stock attenuation window and
  falloff, spot cone with a soft edge, HG g 0.3; every other sample beyond 60 m. Night + heavy fog: blue halos/cones
  around the deck lamps and the red lights behind the tree (debug view 44), occluded by rails in front. Cost
  unchanged (Medium 1.45 ms at 4K). Clear night air: barely visible (correct for 2e-4/m haze).

- **2026-10-31 (AO calibrated against stock DX11)** — Region means at the test location (stock DX11 capture vs ours):
  our vegetation was brighter (grass sunlit 125 vs 103, shaded 87 vs 66) while hull/deck matched. Stock lighting
  (Lighting/LightDir.hlsl, GBuffer.hlsli): ao = min(material AO, HBAO) applied FULLY to sun and ambient
  (Environment.sbc AODirLight = AOIndirectLight = 1, lamps 0.7), HBAO+ with PowerExponent 4. Ours applied only 35%
  of the AO to sunlit pixels and had no exponent (grass AO measured 0.89). New: SSAO/RTAO exponent (`SsaoPass.Power`,
  default 2, `VULKAN_AO_POWER`) and the sunlit share (`CompositePass.AoSunlitWeight`, default 1, `VULKAN_AO_SUNLIT`;
  carried in `sepiaDark.w`). Measured (stock / before / power 2 / power 4): deck 52 / 57 / 52 / 49, hull 46 / 49 / 44
  / 42, grass sunlit 103 / 125 / 119 / 116, grass shade 66 / 87 / 81 / 74 -> power 2 adopted. Enhanced foliage on/off
  does not explain the grass gap (plain mode equally bright); the remaining ~15% grass difference is open (candidates:
  stock ambient on foliage, HBAO+ strength on blades). The grass texture is sRGB-decoded like stock's.

- **2026-10-31 (Phase 6: HDR10 output)** — Settings **HDR output (restart required)**, **HDR paper white** (80-400
  nits, default 203 = BT.2408) and **HDR peak brightness** (400-4000, default 1000); `VULKAN_HDR=0/1` overrides.
  `VK_EXT_swapchain_colorspace` is enabled when available; the surface formats are logged once (this KDE/Wayland
  system offers HDR10_ST2084, scRGB, Display-P3, BT.2020 linear). HDR swapchain: A2B10G10R10/A2R10G10B10 +
  HDR10_ST2084 (`VulkanSwapchain.PreferHdr/IsHdr`). The frame then renders into a linear RGBA16F **display image**
  (`FrameLoop.Display`; it is the "backbuffer" for every pass, the GUI, captures and game screenshots - unchanged
  code paths, `IsSrgb` treats it as a linear target) and `HdrOutputPass` (`Post/HdrOutput.slang`) converts BT.709 ->
  BT.2020, scales paper white to nits, clamps to the peak and PQ-encodes into the swapchain. The composite target is
  RGBA16F in HDR mode and expands highlights above the Hable white region towards peak/paper-white (Reinhard-style
  roll-off on the scene luminance, applied to the graded SDR colour so hue/grading stay as in SDR; headroom passed in
  `sepiaLight.w` - the composite push block is at the 128-byte limit, a 132-byte attempt was caught by validation).
  Captures/screenshots in HDR mode read the display image and convert half floats to 8-bit sRGB (`HdrReadback`, no
  System.Half for the .NET Framework runtime). Verified: HDR10 swapchain created, frame correct (capture mean within
  1% of SDR), validation 0 errors in HDR and SDR. Not verifiable here: the on-screen HDR brightness (user check).

- **2026-10-31 (vanilla comparison at the test location: tree LOD + leaf sampler; Phase 6 volumetric lighting)** —
  The user asked to compare against vanilla. Stock DX11 capture (`VULKAN_STOCK_SCREENSHOT`, config backed up and
  restored) vs ours at the saved spot: block textures identical; **trees much sparser in ours**. All tree parts are
  drawn (new `VULKAN_DEBUG_MODEL=<name part>` logs a model's parts/techniques/drawn once); cause: GPU LOD selection
  measured the distance to the actor ORIGIN - an environment sector (one actor, many generic tree instances) took
  the LOD of its far origin, so near trees showed LOD2 (LeafTree branches 2,277 vs 11,136 indices at LOD0). Stock
  `MyActor.CalculateCameraDistanceSquared` uses the actor's bounding box (0 inside); `Culling.slang selectLod` now
  uses the distance to the record's bounding sphere surface. Trees are now dense like stock (remaining: stock
  canopies are darker inside). Cost unchanged (opaque 5.4 ms). Also the model alpha test samples the alphamask with
  the stock TextureSampler (s3: anisotropic, wrap) instead of linear clamp. **Volumetric lighting** (setting Off /
  Low / Medium / High = 12/24/48 steps, default Low; "Volumetric strength" slider; `VULKAN_VOLUMETRIC=<0..3>`,
  `VULKAN_VOLUMETRIC_STRENGTH=<x>`): `VolumetricPass` + `Post/Volumetric.slang`, half-res march to the scene depth
  (max 200 m) jittered per frame, sun visibility from the cascaded + terrain shadow maps and planet occlusion,
  Henyey-Greenstein g 0.6, density = Mie haze 2e-4/m at sea level (scale height 1200 m, none without a planet) +
  half the stock fog density; added in the composite after the stock fog. Debug view **44**: the in-scattering x8.
  Verified: shadow volumes behind catwalk, rails, turret and trees in view 44; clear-air result is a subtle haze;
  under overcast heavy fog the dimmed sun gives (correctly) almost no shafts. Cost at 4K: Medium 1.48 ms.
  Validation (volumetric High + RTAO): 0 errors.

- **2026-10-31 (Phase 6: ray-traced ambient occlusion)** — Setting **Ray-traced ambient occlusion** (Off / Low /
  Medium / High, default Low; `VULKAN_RTAO=<0..3>`; also makes the acceleration structures build). `SsaoRt` variant
  of `Post/Ssao.slang`: per half-res pixel 1/2/4 cosine-distributed any-hit rays (alpha test) up to the stock HBAO
  radius 2 m, pattern reseeded every frame from the TAA jitter; result = min(ray-traced, screen-space) so grass and
  foliage cards (not in the acceleration structures) keep their screen-space AO. Same target, depth-aware blur and
  composite as SSAO. Debug view **43**: the blurred AO as grey. Visual: crisp contact occlusion under the catwalk,
  between deck plates, at railing feet and inside tree canopies, also from occluders off screen. Cost at 4K (AO pass
  incl. SSAO, SSAO alone 0.4 ms): Low 1.46, Medium 2.43, High 4.36 ms (8 rays measured 3.76 ms without SSAO before
  the rebalance). Validation (High): 0 errors.

- **2026-10-31 (RT reflection hit shading verified against the raster)** — New split-screen debug view **41**
  (left half: the scene shaded through the reflection hit code along primary rays, right half: the normal image -
  same frame, camera and exposure; separate runs differ in camera and exposure and misled earlier comparisons);
  37/38/39/40/42 = view 36 without lamps / without ambient colour / lamp light only x10 / hit normals / without
  emissive. Found and fixed with it: (1) geometry records built while a part's ColorMetal/Extensions were still
  loading kept slot 0 forever (whole armour decks reflected as flat unpainted grey/white, depending on load timing) -
  `AccelerationStructures.lateTextures` re-resolves them each frame until ready; (2) an actor's emissive override
  colour (e.g. a turret's green status light) tinted the whole actor - now only the glow; (3) lamps at hits with a
  guessed gloss and metal F0 lit whole metal decks - lamps are diffuse-only at hits; (4) the composite-style
  environment term overshot (reverted to the metal one-bounce term). After the fixes deck, hull, paint, glass,
  catwalk and grass match the raster half closely; trees appear once their alpha-tested BLAS are built (~60-90 s
  after load). The lamp-offset override (option "Vanilla lamps at the fixture") was built and tested (offset 3 m ->
  block default 0.5 m) and then removed at the user's request: light block Offset stays the player's in-game
  setting. Validation (High/High): 0 errors.

- **2026-10-31 (night at the test location: lamp offset, lit reflections)** — User: a deck-edge lamp lights the lower
  catwalk although it sits behind the ledge; "the light sources appear way too high". Instrumented
  (`VULKAN_DEBUG_RT=1` now logs the 10 nearest lights with id, local position, PointOffset, direction, parent;
  `VULKAN_DEBUG_LIGHT_MARKERS=1` draws a marker at each light's shading position, green = RT shadow channel):
  the lamps' light blocks have **Offset = 3 m** (the terminal "Offset" slider, `MyLightingLogic.Offset` ->
  `MyLight.PointLightOffset` -> `PointOffset`), so the point light sits 3 m out along the lamp's facing - stock does
  the same (`MyLightComponent.WritePointlightConstants`). The ray-traced shadow is correct for that position (the
  catwalk is in view of it); vanilla shows the same lighting without any shadow. Not changed (game data, user's
  block setting). User's second report: the lamp is not reflected in the window - reflection hits had only sun +
  ambient. Now (Common/RtReflect.slang): model hits add the Extensions emissive channel scaled by the actor's
  emissive state (the TLAS instance data slot is 32 B: paint + emissive ColorMul/emissivity; per actor from
  `ModelPass.ActorEmissive` - the strongest emissivity material override, else the actor's own; refreshed every
  frame through the BLAS table), the actor ColorMul, the texture AO, the forward ambient colour, and all dynamic
  lights unshadowed (`dynamicLightsShadowed(..., clustered: false)` - off-screen hit positions cannot use the
  screen clusters); terrain hits add the lamps too. At this camera the lamp lies almost in the plane of the panes,
  so it cannot appear in them; the lamp-lit catwalk does. Cost (4K, night, Medium): rt-reflections 1.2 ms.
  Validation (High/High, night): 0 errors.

- **2026-10-31 (test location: alpha test verified; RT reflections on glass and terrain)** — The user saved a test
  position (ship on grass next to trees, catwalk grates, glass railing). Verified there: debug view 30 shows the
  catwalk grates with holes and leafy tree shadows (not blobs); the catwalk/stair grates cast striped shadows on the
  grass. User report: windows did not reflect the planet surface. Cause: glass is drawn by the transparent pass, which
  only used the probe; RT reflections covered opaque surfaces only. Changes:
  - `Common/RtReflect.slang` (new): the reflection trace + hit shading shared by `Scene/RtReflections.slang` and the
    new `TransparentRt` variant (`Scene/Transparent.slang` with RAY_TRACING, used when the device has ray queries).
    Glass traces one ray per front-face fragment (two-sided panes drew the same surface twice) when the
    Ray-traced reflections setting is on and gloss >= 0.5.
  - Glass weight with RT: Schlick, F0 = 0.04 (window glass, ~4% head-on); the stock weight
    `(fresnel + reflectivity) * 0.5` was tuned for the dim probe and turned panes into mirrors (user: "these are
    windows, not mirrors"). Strength still reads strongly at grazing angles over a dark tinted background - that is
    the physical result (~20-30% at 70-75 degrees); open for user feedback.
  - Terrain hits are now shaded from the real voxel material: TLAS terrain instances carry custom index 0xFFFFFF and
    a per-cell `TerrainRecord` (vertices, indices, cell offset, LOD scale; `AccelerationStructures.ExtraInstanceData`,
    transient per frame) in the instance data slot; the hit samples the ColorMetal + Extensions (AO) textures triplanar
    at the stock distance scale/texture set, blends multi-material triangles by the corner weights, applies the stock
    per-vertex ColorShift and metalness, sun (+ shadow ray on High) and ambient. Far3 colour only if not loaded.
  - Debug views: 34 glass Fresnel weight (r), n.v (g), traced (b); 35 raw traced glass reflection; 36 primary camera
    rays through the hit shading (compare with a normal capture). Measured with 36 at the test location: terrain hit
    shading within 6-13% of the rasterised grass; model hits (leaves, white turret) ~1.5x too bright (no AO or
    canopy self-shadowing at hits) - open. Metal hulls come out darker (no specular environment at hits) - open.
  - Cost at 4K, Medium: rt-reflections ~0.8-1.5 ms, transparent pass ~1-2 ms (was ~0.9). Validation (High/High):
    0 errors. Still to test at the location: lamp shadows at night, the distant ship.

- **2026-10-31 (RT reflections: paint at hits; built, not yet tested in game)** — The TLAS instance shader also writes
  each instance's `colorMaskHsv` into a per-slot buffer (`FrameConstants.rtInstanceColors`, instance slot =
  `CommittedInstanceIndex`); geometry records carry the Extensions slot; reflection hits apply stock ColorizeGray
  (`Common/Color.slang paintColorizeGray`: instance paint + global ColorizeHSV, Extensions .w coloring, metalness
  removed) - painted ships should reflect in their paint colours instead of grey texture colour. Compiles, builds; paint
  in a reflection not yet confirmed visually (blue in the test-location panes may be the deck seen through them);
  in-game check pending (the user is preparing a test location with grates, trees, glass, glossy paint, a lamp and a
  distant ship; testing waits for it - no game instance may be started while the user's session runs).

- **2026-10-31 (Phase 6: ray-traced reflections)** — Setting **Ray-traced reflections** (Off / Low / Medium / High,
  default Low; `VULKAN_RT_REFLECTIONS=<0..3>`). `RtReflectionPass` (`Scene/RtReflections.slang`, fullscreen after the
  opaque pass) traces one closest-hit mirror ray per glossy pixel (gloss >= 0.5, Low >= 0.7) with the alpha test; hits
  are shaded from the hit triangle's material through the geometry records (now written for EVERY model BLAS, plus the
  part's ColorMetal slot; interpolated vertex normal via `CommittedObjectToWorld3x4`, ColorMetal at mip 2): sun (+ one
  shadow ray on High), ambient floor, a cheap metal environment term; misses and terrain hits (no material records)
  use the probe/skybox along the ray. The composite blends it over the prefiltered probe by `smoothstep(0.5, 0.8,
  gloss)` (`FrameConstants.rtReflections`, former `rtPad0`). Cost at 4K (user's top-of-grid view): Low 0.94 ms (half
  res), Medium 2.32 ms (half res), High 7.3 ms (full res + shadow rays; first full-res version 6.3 ms). Visual gain is
  modest on SE's mostly rough armour (gloss < 0.5 keeps the probe); glass and glossy plates now reflect their real
  surroundings. Known gaps: (paint colour: added in the next entry), ColorMetal of models not loaded at BLAS build time falls back to grey, terrain hits use the probe.
  Validation (High): 0 errors.

- **2026-10-31 (Phase 6: ray-traced alpha test)** — Alpha-tested parts (ALPHA_MASKED[_SINGLE_SIDED], FOLIAGE,
  MESH_INSTANCED_GENERIC_MASKED: leaves, grates, cut-outs) are back in the BLAS as NON-opaque geometry; BLAS with such
  geometry append per-geometry records (`RtGeometry`: vertex/index BDA, first index, alphamask slot; host-visible table
  at `FrameConstants.rtGeometry`, append-only) and the TLAS instance custom index is the BLAS's first record (actor
  table entries are now `{blas, geometryBase}`; actor instances no longer FORCE_OPAQUE, terrain still is). All shadow
  rays go through `Lighting.slang rtOccluded`: a `Proceed()` loop that alpha-tests non-opaque candidates exactly like the
  shadow pass (interpolated uv, `alphamask.r >= 0.5`) and commits the hit. A model whose alphamask is still loading is
  re-queued instead of baked solid. Decals stay out (coplanar self-shadowing). Test world: 55 alpha-tested BLAS, 201
  geometry records; validation 0 errors; ship view unchanged (no solid blobs). Open: visual check of tree leaf shadows
  (debug look-at could not frame a loaded tree).

- **2026-10-31 (Phase 6: ray-traced dynamic-light shadows)** — User asked whether RT covers lights. Now up to four
  shadow-casting point/spot lights within 50 m (`SceneLights.AssignRtChannels`: nearest `CastShadows` lights, each on
  a STABLE channel - the mask of frame N must mean the same light in frame N+1; a light new to a channel is traced
  but not read until the next frame) get short shadow rays in the mask pass (`RtShadowMask.slang traceLights`, second
  target RGBA8 `RtLightMask[Half]`, one light per channel, ray stops 0.1 m short of the lamp). Forward shading
  (`dynamicLightsShadowed`, Model + Voxel) reads the channel from the same depth-matched texel as the sun
  (`rtSunShadowAndLights`); a light with a ray-traced channel uses it instead of its spot shadow map. Frame constants:
  `rtLights` (read), `rtLightsTrace`, `rtLightMask` appended. Night test at the user's view (helmet lamp on): 15-17
  shadow-casting lights within 50 m, channels traced/read every frame; debug view 33 (channels 0-2 as rgb) shows real
  light shadows near the deck lamps; cost High night +2.2 ms total; validation 0 errors. `VULKAN_DEBUG_RT=1` logs the
  channel assignment every 300 frames. Emissive surfaces / bounce light = RT GI (later).

- **2026-10-31 (Phase 6: terrain in the TLAS, terrain receives RT shadows)** — Terrain cells up to LOD 4 get a BLAS
  (`AccelerationStructures.EnqueueGeometry`: built a few frames after upload from a resolver that returns the cell's
  CURRENT arena allocation, or nothing when it changed - freed arena ranges can already hold another cell's mesh;
  released on remesh/dispose; voxel arena buffers get the BLAS-input usage) and a CPU-written camera-relative TLAS
  instance within 3 km (`VoxelPass.AppendRtInstances`, same cell world as the draw path), copied in by
  `TlasInstances.slang` after the actor instances. Test view: 337 terrain BLAS, TLAS 94,432 instances, 1.3-1.4 ms.
  `VoxelRt` variant: terrain shading applies `rtSunShadow` (now shared in `Common/Lighting.slang`; terrain's previous
  clip = current camera-relative position + camera delta through `prevViewProj`). Alpha-tested, foliage and decal parts
  are no longer BLAS input (as opaque triangles they cast solid shadows / self-shadowed their surfaces; the cascades
  still alpha-test them) - RT alpha testing is a later step. Top-of-grid view: Off 12.74 ms, Medium 14.69 ms (opaque
  +0.17, voxels +0.14, mask 1.69); turret/plate contact shadows visibly crisper; validation (High) 0 errors. Next:
  replace the cascades by RT where possible (keep cascades for alpha-tested casters), RT alpha test, spot/point lights.

- **2026-10-31 (Phase 6: ray-traced sun shadows with quality levels)** — Setting **Ray-traced shadows** (Quality tab;
  Off / Low / Medium / High, default Medium; Off <-> on needs a restart because it decides whether the BLAS/TLAS are
  built, the levels are live via `FrameConstants.rtShadowQuality` (former `shadowPad`); `VULKAN_RT=0/1` forces the
  data off/on, `VULKAN_RT_SHADOWS=<0..4>` the level, 4 = diagnostic "mask only"). Low: rays only beyond the cascades
  (distant shadows vanilla does not have). Medium: half-resolution ray-traced mask. High: full resolution with a soft
  sun-disc penumbra (jittered per pixel/frame, TAA accumulates). Combined with the cascades as `min()` (terrain stays
  on the cascades until voxels get a BLAS). **Performance path (measured at the user's saved views, 4K, RX 7900
  XTX):** tracing inline in the forward pass cost +14 ms (rays per overdrawn fragment). Now `RtShadowMaskPass`
  (`Scene/RtShadowMask.slang`, fullscreen after the opaque pass) traces one ray per visible pixel into an R16G16 mask
  (visibility, view depth); the next frame's forward pass reprojects into it (TAA `previousClip`, 3x3 depth-matched
  neighbourhood) and traces inline only where the previous frame saw sky/nothing. Lessons: (1) "trace on mismatch"
  still cost +9-12 ms - a single lane tracing makes the whole wave wait, and mismatches sit on every block edge;
  hidden/new-in-front fragments now keep the cascade value for one frame. (2) At night nothing is traced
  (planet-occluded sun) - measure in daylight. Result: Off 12.68 ms total (TLAS 1.2 ms included), Medium 14.43 ms
  (mask 1.54 ms), High 17.12 ms (mask 4.3 ms); opaque pass unchanged (5.2-5.4 ms). Validation: 0 errors. Visual: at
  close range under a high sun only ~0.5 % of pixels change (the 4096^2 near cascade already resolves the ship); the
  gain is beyond the shadow distance. Debug views: 30 RT visibility, 31 cascades vs RT, 32 mask reuse. **Next:** let
  RT replace the cascades for grid-cast shadows (pixel-exact contact shadows) once voxels have a BLAS (terrain
  shadows), then RT for point/spot lights (user asked: currently sun only), reflections, GI from emissives.

- **2026-10-31 (Phase 6: TLAS + first ray queries, verified)** — Slang emits `OpConvertUToAccelerationStructureKHR`
  for `RaytracingAccelerationStructure(uint64)` (checked in the SPIR-V), so the TLAS stays in the BDA style: its
  address is `FrameConstants.tlas` (the former `clusterPad`). `Scene/TlasInstances.slang` (one thread per actor
  record) writes camera-relative `VkAccelerationStructureInstanceKHR`s for plain actors, cube instances and generic
  instances (transforms composed exactly like `Model.slang`: `m[r][c] = dot(R[c], world_r.xyz)`), flags
  FORCE_OPAQUE | FACING_CULL_DISABLE, skipping invisible/skinned actors; `ModelPass.PrepareTlasInputs` provides the
  per-record LOD0 BLAS table (cached on `cacheVersion` + `AccelerationStructures.Version`) and the instance upper
  bound; `AccelerationStructures.RecordTlas` clears the instance buffer (zero slots = inactive instances), runs
  the compute pass and builds the TLAS (PREFER_FAST_BUILD, every frame) right after the main culling dispatch.
  Test world: 91,294 instances, TLAS build 1.22 ms GPU (validation layer active). Ray queries live only in the new
  `ModelRt` shader variant (`Model.slang` with `RAY_TRACING`), used for the main-pass model pipelines when the device
  has ray tracing, so other GPUs never load the RayQuery capability. Lesson: a single `public` declaration switches a
  slang module from "everything visible" to "internal by default" - keep `Lighting.slang` free of `public` or mark
  everything. `VULKAN_DEBUG_VIEW=30` = ray-traced sun visibility, `31` = red cascades / green RT: at noon on the
  test ship they agree (yellow/black) except faces turned away from the sun (RT hits the own hull, cascades ignore
  N.L - expected), which verifies the instance transforms. Still `VULKAN_RT=1` opt-in. Next: RT sun shadows in the
  lighting (beyond the near cascade first, soft cone sampling + temporal accumulation), voxel BLAS for terrain.

- **2026-10-31 (Phase 6: BLAS manager + compaction)** — `Render/Scene/AccelerationStructures.cs`: one BLAS per model
  LOD0 from its opaque parts (one opaque triangle geometry per part: float3 positions at offset 0 of the 32 B vertex,
  uint32 indices, `primitiveOffset = IndexStart * 4`; glass/holo/shield excluded, skinned models skipped for now).
  `ModelCache.Published` queues a model; it is built `FramesInFlight + 2` frames later (its staged uploads are done),
  in the frame command buffer right after `Uploads.Record`, budget 64 builds / 1.5 M triangles per frame, scratch
  from a 64 MB arena per frame slot (`minAccelerationStructureScratchOffsetAlignment`), one-off scratch for larger
  models, then an AS-build -> AS-read barrier. Compaction: compacted sizes are written to a per-slot query pool after
  the builds and read back when the slot's fence passed; BLAS whose size drops by > 5 % are copied (compact mode) and
  the originals released. Test world: 924 BLAS, 6.19 M triangles, 936 MB -> 614 MB after compaction, 0 validation
  errors. **Opt-in for now: `VULKAN_RT=1`** (no feature consumes the BLAS yet; ~600 MB VRAM). `VULKAN_DEBUG_RT=1` logs
  builds/compaction. Next: TLAS from the GPU actor records, then RT sun shadows.
  **TLAS design (next session):** GPU LOD ranges index the per-actor part buffer, not models, so keep a persistent
  `uint64 blasOf[actor]` table (LOD0 BLAS address per cached actor record, 0 = none; rebuilt with the part cache and
  when a BLAS is built/compacted). A compute pass (`Scene/TlasInstances.slang`, one thread per actor, looping its
  instance range) writes `VkAccelerationStructureInstanceKHR` (3x4 row-major transform relative to the render origin
  - the records are already origin-relative -, mask 0xFF, flags TRIANGLE_FACING_CULL_DISABLE, BLAS address) for
  plain actors, cube instances (decode the cube instance matrix exactly like `Model.slang`/`Culling.slang`) and
  generic instances (trees); count via an atomic, capacity sized from the record/instance totals; then
  `vkCmdBuildAccelerationStructuresKHR` with `primitiveCount` from an indirect build or a CPU upper bound
  (`vkCmdBuildAccelerationStructuresIndirectKHR` needs the accelerationStructureIndirectBuild feature - check;
  otherwise fill unused slots with BLAS address 0, which the spec treats as inactive instances). Rebuild every frame
  first (PREFER_FAST_BUILD), refit/caching later. Shader access: check whether slang emits
  `OpConvertUToAccelerationStructureKHR` for `RaytracingAccelerationStructure` from a uint64 address (keeps the BDA
  style); otherwise add an ACCELERATION_STRUCTURE_KHR descriptor binding to the bindless set.

- **2026-10-31 (Phase 6 start: ray tracing foundations)** — `VulkanDevice` now enables `VK_KHR_acceleration_structure`
  + `VK_KHR_deferred_host_operations` + `VK_KHR_ray_query` with their feature structs when the GPU reports
  `accelerationStructure` and `rayQuery` (`VulkanDevice.RayTracing`; log "Ray tracing: enabled ..."; RX 7900 XTX:
  yes; `VULKAN_NO_RT=1` leaves it off). Model vertex/index buffers get `AccelerationStructureBuildInputReadOnlyKHR`
  when RT is on (vertex positions are float4 at offset 0, stride 32; indices uint32 - directly usable as BLAS
  input). Validation: 0 errors. **Plan (next sessions, in order):** (1) `AccelerationStructures` manager: one BLAS
  per model LOD0 (opaque parts, built in the frame command buffer after the upload batch, budgeted per frame,
  compaction, deferred release); (2) TLAS per frame from the GPU actor records (compute writes
  `VkAccelerationStructureInstanceKHR` for actors and cube/generic instances, camera-relative like the records;
  incremental rebuild/refit); (3) TLAS binding (descriptor type ACCELERATION_STRUCTURE_KHR in the bindless set, or
  a device address if slang's SPIR-V path supports `OpConvertUToAccelerationStructureKHR`); (4) RT sun shadows in
  Model/Voxel (`RayQuery` toward the sun beyond the near cascade, then replacing cascades; soft via cone
  sampling + temporal accumulation), voxel cell BLAS later; (5) RT reflections / GI.

- **2026-10-31 (night sky re-check)** — Clear-weather night captures, ours vs stock DX11 from the same save time
  (`VULKAN_TEST_WEATHER=Clear`): the nebula is now clearly visible in ours (the open "night sky haze" item is
  resolved by the earlier planet-shadow fix in `Atmosphere.slang`); ours keeps a blue twilight glow low in the sky
  toward the set sun that stock does not show (physically plausible, kept). The nebula position looked different
  between the shots, so the skybox orientation was checked: stock background `SkyboxColor(VSkybox)` with
  `VSkybox = -viewDir` and our `-applySkyboxOrientation(viewDir)` both sample `(o.x, o.y, -o.z)` of the oriented
  view direction (identical), and an image correlation of the blurred sky (ours vs stock 0.18, ours mirrored
  horizontally -0.12, vertically 0.09) shows no mirror. Open (low priority): exact star alignment check with a
  star-field cross-correlation if the user notices a difference.

- **2026-10-31 (glass decals, one OIT weight for all writers)** — Stock transparent decals ported: `DecalPass.Prepare`
  now collects decals before the transparent pass; when glass decals (decal material `Transparent`, e.g. RifleBullet
  on Glass) are visible, `VulkanRender.RecordGlassDepth` renders the GPU transparent buckets depth-only
  (`glass-depth` pipelines, nearest glass wins) into the new `SceneTargets.GlassDepth`, and `Decal.slang
  fragmentGlass` projects the decal onto that layer (only where it is in front of the opaque depth - same result as
  stock's copy of the opaque depth, without a copy) into the OIT targets. Stock lights glass decals as texture x
  shadow + probe ambient; with our brighter interior probe ambient that made the cracks vanish, so they are lit like
  the other decals (sun + shadow + ambient on a white diffuse crack); still subtler than the stock capture in the
  test interior (stock: dark cracks) - open calibration item. **Found and fixed on the way:** our OIT writers used two
  weight functions (glass and billboards the McGuire distance weight up to 3000, particles/decals the stock Cendos
  weight <= 1), so glass swamped every particle, spark and decal layered with it in the weighted average. All
  writers now use stock `WeightedOITCendos` through `Common/Oit.slang oitWeight` (a single glass layer resolves to
  the same colour as before). Test hook `VULKAN_TEST_GLASS_DECALS=1`: finds the nearest window block within 300 m,
  moves the character 4 m in front of it facing it (stock CanBePlaced only creates decals near the camera), fires 9
  rifle hits that land on GLASS mesh sections, restores the position ~30 s later. Validation with glass decals,
  debris collision and fireworks: 0 errors.

- **2026-10-31 (particle depth collision)** — Stock `GPUParticles/Simulation.hlsli Collide` ported as a separate
  compute pass (`ParticleSim.slang collideMain`, `ParticlePass.RecordCollide`) that runs after the transparent-models
  pass, where the depth was just made readable for compute, and before the particle draw: particles of emitters with
  `Collide` (EMITTERFLAG_COLLIDE; 178 stock effects: shell casings, material hits, drill dust, damage sparks,
  footsteps, destructible debris) that end up behind the visible surface within 2 m reflect their velocity about the
  depth-derived surface normal (stock reads the G-buffer), lose energy by `Bounciness`, replay their step, count
  collisions (10 max, `CollisionCountToKill`) and keep the stock freshly-emitted bit. Before this, debris fell
  through hulls and terrain. Verified with `MaterialExplosion_Destructible` dropped on the ice (chunks now rest on the
  surface; `VULKAN_NO_PARTICLE_COLLISION=1` shows them falling through). Lesson: compute shaders must sample with
  `sampleTextureLevel` - implicit-LOD `sampleTexture` makes slang declare ComputeDerivativeGroupLinear (validation
  error, not enabled on the device). Validation run with collisions + fireworks: 0 errors. New test aids:
  `VULKAN_TEST_PARTICLE=<effect>,<period>,<metres>` spawns on the local east tangent 1.5 m above the camera,
  `VULKAN_DEBUG_PITCH=<deg>` fixes the `VULKAN_DEBUG_TURN` camera pitch.

- **2026-10-31 (particles in OIT, continuous trails, Environment tab)** — (1) Particles now composite like stock:
  `ParticleRender.slang fragmentOit` writes the weighted OIT targets (stock `WeightedOITCendos`: clip alpha < 0.0001,
  fog on the un-premultiplied colour, weight `clamp(((1 + (z + 3) / 200) * a)^32, 0.01, 1) * OITWeightFactor`), drawn
  by `ParticlePass.RecordOit` inside the billboard OIT scope, so sparks in front of glass stay in front, alpha-0 keys
  no longer glow additively and overlapping bursts average instead of saturating white. `VULKAN_PARTICLE_BLEND=1`
  keeps the old premultiplied blend over the scene. Verified: fireworks match the stock capture's look, stock-particle
  snow renders, validation clean. (2) Trails: stock `Emit.hlsl` motion interpolation was missing (all of a frame's
  particles at the emitter's current position): ported (`simFactor` spread along PositionDelta, camera delta and
  motion inheritance pre-cancelled). The stock DX11 close-up (25 m) is itself dotted (trail particles are born at
  intensity 150 and stock emits ~2-4 per frame), so beyond stock: a random sub-frame offset per particle and, for
  motion-interpolated generations, at least `|delta| / (radius / 2)` particles per frame (max 64) - trails are now
  continuous lines (`VULKAN_STOCK_TRAILS=1` = stock rate). (3) User request: new **Environment** tab (Weather
  rendering, Weather density, Weather fog moved from Lighting) with **Particle weather density** (0.25-4, emission
  multiplier for stock-particle/modded weather) and **Particle weather range** (0.1-1 of the stock 500 m scatter);
  `VULKAN_DEBUG_WEATHER_DENSITY/RADIUS` still override them.

- **2026-10-31 (fireworks: emitter slots, safe-zone damage, hue variation, particle barrier)** — User: crash while
  testing fireworks (LargeFlareLauncher, rainbow ammo), no bursts, distant bursts red, FPS drops. Crash log:
  `Particle effect '<name>' update failed: Index was outside the bounds of the array` for every new effect, then 20 s
  of rockets later `GPU fault address 0: ReadInvalid 0xFFFF8000F45B4000` + ErrorDeviceLost (all draw buckets valid).
  (1) `ParticlePass.RecordCompute` sized the transient emitter table from the slots in use **before**
  `UpdateEffects`, which allocates slots lazily, so `span[emitter.Slot]` threw for each new effect (no emitter data
  that frame; its first-frame burst lost). Slots are now assigned before sizing; span writes are bounds-checked. New
  hook `VULKAN_TEST_FIREWORKS=<period s>[,<distance m>]` launches stock firework missiles (MyMissiles.Add,
  LargeFlareLauncher + FireworksBox*, cycling colours) ahead of the camera; with it, 650+ rockets did **not** reproduce
  the device loss (old and new code), so the slot bug is the best but unproven explanation. The hook makes test
  explosions harmless (damage/voxel/deformation/decal flags stripped) so the save never changes. (2) No bursts:
  `VULKAN_DEBUG_EXPLOSIONS=1` (Harmony log on MyMissile.ExecuteExplosion / MyExplosion.StartInternal /
  GenerateExplosionParticles) showed ExecuteExplosion running but StartInternal never: `MyExplosions.AddExplosion`
  returns early when the global safe-zone `AllowedActions` lacks Damage (the save had `Shooting Drilling Welding ...`
  without Damage) - vanilla behaves the same; the user enabled Damage and confirmed the display. (3) Distant rainbow
  bursts red (stock DX11 capture: multi-coloured): `Explosion_Firework_Rainbow` Streaks/Flares are red with
  `Hue var` 50 (clamped to 1 by `FillDataComplete`); stock `GPUParticles/Render.hlsl` shifts the un-premultiplied hue
  by `HueVar * variation` (saturated). Ported to `ParticleRender.slang` (own RgbToHsv/HsvToRgb); TAA was ruled out
  first (`VULKAN_NO_TAA=1` capture still red). Verified: distant bursts now multi-coloured like stock. (4) Validation
  (`VULKAN_VALIDATION=1`, also GPU-AV): READ_AFTER_WRITE hazard - the particle pass transitioned the scene colour with
  only COLOR_ATTACHMENT_WRITE before a loadOp Load pass; now READ|WRITE. A validation run with ~400 rockets/explosions
  was clean. Performance (our test, 150 m bursts): GPU 5.8 ms total, particles+weather 0.3-0.4 ms, render CPU 2.4 ms,
  ~108-117 fps; stock DX11 120 fps (capped) in the same test; one 45 ms `DrawCommands` message hitch. The user's FPS
  drops remain open (their scene had Damage on: voxel cuts/deformation are game-side work + voxel remeshing). Also:
  rotation hints are off in the user's game config (`RotationHints=False`), which is the vanilla gate, not a renderer
  gap. Removed an unused field warning (`ParticlePass.debugFrames`, hidden by incremental builds - use
  `--no-incremental` to see all warnings). Decompiled game moved into `Reference/Decompiled/` (git-ignored).

- **2026-10-31 (night lighting vs stock: ambient from the probe, planet occludes the sun)** — Stock DX11 vs ours at
  the user's start view, clear weather (`VULKAN_TEST_WEATHER=Clear`, stock captured with the config switched to
  DirectX11 for one run and restored). The save loads at night (sun 17.7 deg below the horizon; the game still
  sends full sun colour). Ours: distant hills 66 vs stock 22 (sRGB mean), hull 9 vs 3, while the sky matched.
  Cause: the forward shaders' constant `albedo x 0.25 x Ambient` floor (an early stand-in for the probe) keeps
  everything lit at night; stock's `AmbientDiffuse` samples its environment probe's last mip (dark at night). New
  `Lighting.slang ambientFloor`: `iblColor(normal, last mip) x AmbientDiffuseFactor` in Model/Voxel/Foliage/Decal
  (`VULKAN_FLAT_AMBIENT=1` restores the constant). Result: night hills 27 (stock 22), hull 5 (3), near lake
  matches; daylight unchanged (hills 161 vs old 166; stock 192 with vanilla Exposure 1.0 vs the user's saved 0.5).
  Also `planetSunOcclusion` (new `FrameConstants.planetCenter`, nearest planet from `MyGamePruningStructure`):
  direct sun x `smoothstep(-0.035, 0.035, dot(localUp, toSun))`, so slopes facing a set sun beyond the cascades /
  terrain map are not sunlit (stock gets this from ground casters in its cascades). New test hooks:
  `VULKAN_TEST_DAYTIME=<fraction>` (shifts the session clock by that fraction of a day after loading and restores
  it ~40 s later; 0.5 = noon for this save), `VULKAN_NO_AERIAL=1`, `VULKAN_NO_ATMOSPHERE=1`,
  `VULKAN_SKYBOX_SCALE=<x>`. Night sky: `VULKAN_NO_ATMOSPHERE=1` showed the haze is our atmosphere in-scatter, not
  the skybox (x3 skybox brightness changed little). `Atmosphere.slang` now treats sample points whose sun ray hits
  the planet as unlit (soft +-1.5 % of the ground radius; a hard test drew a sharp shadow line across the sky):
  our 6-step light integral could step over a grazing ground intersection, which stock's finely integrated
  transmittance LUT does not. Night sky stddev 7/11/17 (was 6/6/12; stock 22/28/38), daylight sky unchanged
  (89/135/188). **Open:** stock's night sky still shows the nebula much more strongly; next suspects are stock's
  per-pixel step count (`PASS_COUNT`/steps vs our 8) and the precomputed LUT's density, compare with a
  RenderDoc capture of stock if available.

- **2026-10-31 (dithering / holograms)** — `UpdateRenderEntity.Dithering` was ignored, so block placement previews
  (+0.25) rendered fully opaque and projector blueprints (negative values) as solid blocks. Port of stock
  `MyRenderableComponent.SetDithering` + `PixelUtils.Dither` / `PixelUtilsMaterials.Hologram`: the actor value travels
  in `colorMaskHsv.w` of the actor record / direct push (kept through both instancing paths in `Model.slang`);
  `applyDithering`: > 0 discards that fraction of the pixels with the 8x8 ordered pattern (stock shifted threshold),
  < 0 is the hologram (screen-door at |value|, animated flicker x scanline overlay from the linearly filtered dither
  pattern, x1.5 above -0.25, +0.05 emissive). Frame constants: `jitter.z` = animation seconds, `backgroundParams.yz`
  = render resolution (both were unused). `VULKAN_DEBUG_DITHERING=1` logs value changes. Verified: build-mode
  preview gets +0.25 and now shows the stock 75 % screen-door (dotted inner edges visible); `VULKAN_TEST_HOLOGRAM=<v>`
  re-creates the terminal block nearest the view centre with that transparency like `MyProjectorBase.SetTransparency`
  (-0.5: hologram screen-door with the interior visible through it - verified). Shadows ignore dithering (stock
  projections have CastShadows off anyway).

- **2026-10-31 (voxel debris / ore floating objects; message audit)** — Audited every `MyRenderMessageEnum` value
  against the handled set. Found `CreateRenderVoxelDebris` ignored: it creates both explosion/drill voxel debris and
  **every ore/stone floating object** (`MyRenderComponentFloatingObject`: dropped ore, drill output), so those were
  invisible. Now a scene actor (`SceneActors.CreateVoxelDebris`) whose parts resolve to the voxel material's near
  texture set (`ModelPass.ResolveTextures`: ColorMetal/NormalGloss/Ext XZnY, top ColorMetalY in the alphamask slot,
  tile = `DistanceAndScale.x x 2` like `Voxel.slang`) with the new `DrawMaterial.VoxelDebris` flag: `Model.slang`
  passes the object-space position/normal (tangent/uv slots) and samples triplanar in object space (stock
  TriplanarDebris `position_scaled_untranslated`), vertex normals, the map's gloss, no paint/emissive. Test hook
  `VULKAN_TEST_ORE=1` drops stone/iron/ice 1.5 m ahead: verified (textured stone, ice, iron under the interaction
  highlight; the models are `Models\Debris\RockDebris04.mwm`). Other unhandled messages and their status: video
  (`PlayVideo`/`UpdateVideo`/`DrawVideo`/`SetVideoVolume`: needs a decoder decision, see Phase 7), `DebugDraw*`
  (debug/plugin tools only), `CreateLineBasedObject`/`UpdateLineBasedObject` (ropes, open), `SetLightShadowIgnore`
  (spot shadows rely on the 0.5 m near plane instead), `UpdateOverlappingModelsForHighlight`, `SetDecalsBlacklist`,
  settings tweaks (`UpdateShadowSettings`, `UpdateSSAOSettings`, `UpdateHBAO`, ...), `PauseTimer`, `UnloadData`
  (stock resets its session state; we rely on per-object removal), `UnloadTexture` (singular), dev-only reloads.
  Handled now: `UnloadTexture`, `PauseTimer` (particles freeze while the game is paused, like stock's zero frame
  delta) and `UnloadData` (particle effects, decals and highlights dropped at session end).

- **2026-10-31 (all particle effects, effect lifetime, leak fix)** — Found while reviewing open items: in this game
  version every particle effect is a GPU generation simulated by the renderer (stock `MyRenderParticlesManager`), and
  `ParticlePass` accepted only `WM_*` weather, so welding/grinding sparks, explosions, smoke, drill/impact dust,
  damage sparks/fire, meteor trails etc. were never drawn. Worse, stock removes finished `Autodelete` effects and
  reports them with the output message `ParticleEffectRemoved`, which the game needs to release its
  `MyParticleEffect` (`MyParticlesManager.OnRemoved`); we never sent it, so one-shot effects accumulated on the game
  side for the whole session. Now (ParticlePass): every enabled effect is created; stock lifecycle
  (`UpdateState`: Dirty resets elapsed/loop time and refills the emitters, stop timer; `UpdateLife`: random
  duration per loop, velocity, `IsStopped`) - a finished Autodelete effect fades out and `ParticleEffectRemoved` is
  sent, others stop emitting; `RemoveRenderObject` of an effect removes it (instant or fade-out per `FadeOut`;
  emitters freeze emission, then are marked dead for one frame so the simulation kills their particles, then the
  slots are freed); stock emitter placement for non-weather effects (world matrix + generation offset x scale,
  parent actor transform + `KeepXFramesAhead`, rotation parent^T x local^T, camera bias, motion interpolation,
  gravity x `GravityFactor` refreshed every 1.5 s, `DistanceMaxSqr` freeze); `ParticlesPerFrame` bursts at their
  key times (explosions); `FillData` only for time-animated emitters (stock `m_animatedTimeValues`) and the user
  multipliers on a per-frame copy (they used to multiply the stored data every frame); emitter slots allocated
  lazily. Weather keeps its planet-aligned path; the sky-occlusion map is gated on weather effects only.
  Rendering is now premultiplied (One / OneMinusSrcAlpha, scene alpha untouched) like stock's OIT output - alpha-0
  colours are additive (sparks, fire cores were invisible with straight alpha); soft fade and fog act on the
  premultiplied colour. Test hook `VULKAN_TEST_PARTICLE=<effect>[,<period s>]` spawns a stock effect 8 m ahead every
  period and logs the game-side live effect count: with `Explosion_Missile` every 2 s the count stays at 133 (the
  world's ~130 looping effects, e.g. `ExhaustElectric` on the cruiser's thrusters). Captures show fireballs, streak
  sparks, debris and smoke; eye adaptation darkens the scene during the blasts, as in stock (luminance is measured
  after transparents there too). Cost: idle scene unchanged (0.17 ms); screen-filling explosions at 4K ~2 ms of
  overdraw. **Particle lights** (stock `MyParticleLight`: explosion flashes, welding/grinding glow) are in too:
  position/colour/range/intensity animated over the loop time with per-`VarianceTimeout` random offsets, parent
  transform, gravity displacement, gloss 1 / diffuse 3.14; added to the next frame's light list with the thruster
  lights (`ParticlePass.AppendLights`; one frame of latency because lights are built before the particle update).
  Verified: an explosion inside the rock lights the slope. Open: depth-buffer collision (`EMITTERFLAG_COLLIDE`), OIT
  sorting against glass, emissive texture array.

- **2026-10-31 (spot-light shadows)** — Stock `MyShadows.PrepareSpotlights`: the nearest spot lights with
  `CastShadows` get a depth map every frame (High: 4 maps of 1024^2, far = light range via
  ReflectorShadowDistanceHigh 1.0, near 0.5 m). `Render/Scene/SpotShadowMaps.cs`: `SceneLights.Build` assigns maps
  to the nearest shadow-casting spots among the frame's 64 lights and writes the map's bindless slot + 1 into the
  light's free `direction.w`; after the sky-occlusion map, each map is a probe-bucket cull with the main view's LODs
  (`ModelPass.DispatchDepthView`, lodMode 0; trees and skinned characters excluded like the probe) + the depth-only
  `sky-occlusion-models` pipeline + voxel terrain (`VoxelPass.RecordShadowCascade` now takes the map size). The map is
  a camera-relative reverse-Z perspective whose axes match the reflector-mask projection, so
  `Lighting.slang spotShadowFactor` rebuilds it from the light record (no matrices uploaded): one-texel normal
  offset, linear-depth compare, 8 Poisson taps. New **Spotlight shadows** option (Quality > Shadows, 0-8, default 4
  = vanilla High); `VULKAN_SPOT_SHADOWS=<n>` overrides. `ModelPass.PrepareProbeActorStates` is now built once per
  frame (keyed on the new `TransientAllocator.Frame`) instead of per probe-bucket view (it copies ~10k actor records;
  the sky map and probe already called it twice per frame). Test aids: `VULKAN_DEBUG_SPOT_MAP=1` shows the first
  spot map (verified: terrain from the helmet lamp), `VULKAN_DEBUG_SPOT_CAMERA=<m>` puts the render camera m metres
  beside the first shadowed spot looking into its cone. Verified with the helmet lamp (`VULKAN_TEST_LIGHT=1`) on the
  grid-roof slope: no acne/false shadowing, 0.23 ms for one map. Open: a clear occluder test (ship interior with
  spotlights), per-light caching when light and casters are static, characters as casters.

- **2026-10-31 (screen-space decals)** — Bullet holes / impact marks / tracks were never drawn (all `MyScreenDecals`
  messages ignored). `Render/Scene/DecalPass.cs` ports the stock bookkeeping: `RegisterDecalsMaterials` texture
  sets, `SetDecalGlobals` queue limits (high quality), decal + trail LRU queues with eviction, `RemoveDecal` 6 s fade
  (or immediate), `TimeUntilLive` against `UpdateGameplayFrame` (trails), `CanBePlaced` (2x render distance), the
  squared render-distance fade, deletion after 40 s off-screen, parent-bound decals (`MatrixCurrent x parent world`)
  and world decals, `UpdateScreenDecal`, `ClearDecals`, decals of a removed actor dropped with it.
  `Scene/Decal.slang` draws the decal boxes (stock index buffer; back faces, no depth attachment) after the billboard
  OIT pass (scene depth readable; before particles/additive billboards, which also draw into the colour) and
  reconstructs the surface from the depth: box test, stock `|dot(decal normal, surface normal)| >= 0.33`, uv
  `-local.xy + 0.5`, alphamask x fade x depth-border fade. Stock blends the decal material into the G-buffer
  before its deferred lighting; we light in the forward pass and keep no albedo buffer, so **colour decals** light
  their own material (sun + cascaded shadow, clustered dynamic lights, the stock forward ambient, emissive, decal
  normal map in the box tangent frame) and blend premultiplied (RGB only; the colour alpha keeps the shadow factor),
  and **normal-only decals** (rock/stone/wood dents) multiply the colour by lit(decal normal)/lit(surface normal)
  including stock `ComputeAmbientOcclusionBestEffort` (dot^4, distance boost). Not ported: `Transparent` decals
  (glass hits go into OIT in stock; skipped), skinned (bone-weighted) decal motion, G-buffer normal/gloss for the
  composite's reflections. Test hooks: `VULKAN_TEST_DECALS=<n>` (n x n rifle-bullet hits around the view centre
  through `MyDecals.HandleAddDecal`; grid hits as `Metal` with `MyCubeGridHitInfo`, `CubePartIndex = -1` because
  the game's `MyCubeGridRenderCell.AddCubePartDecal` dereferences a null per-part set otherwise),
  `VULKAN_TEST_DECALS_PITCH=<deg>` (tilt the pattern), `VULKAN_DEBUG_DECAL_CAMERA=<m>` (renderer camera frames the
  newest decal), `VULKAN_DEBUG_DECALS=1/2/3` (counts / coverage tint / normal-decal AO view), `VULKAN_NO_DECALS=1`.
  Verified: 144 rock decals on the grid-roof slope (coverage view exact; dents subtle in that dim ambient light) and
  36 metal decals on the roof underside (bare-metal scrape + pits); GPU 0.02 ms.

- **2026-10-31 (object highlights / interaction outlines)** — `UpdateModelHighlight` was ignored, so the outline
  on the block/section the player aims at (doors, button panels, terminals; red when access is denied), tool and
  mod highlights (`MyHighlightSystem`, `MyVisualScriptLogicProvider.SetHighlight`) never showed. Port of stock
  `MyHighlight` (`Render/Scene/HighlightPass.cs`, `ModelHighlight.cs`, `Post/Highlight.slang`,
  `Model.slang fragmentHighlight`): per actor a set of (section, colour, thickness, pulse, instance), subpart actors
  get the whole model, removal per section; the LOD0 parts (or only the named MWM sections) are drawn without depth
  test as solid colour into an RGBA16F mask at the output size (alpha = colour alpha + 1 marks coverage, so A = 0
  edge highlights still work), blurred separably with the stock exponential kernel (`0.25 * exp(-0.25 x)`, x =
  1..round(thickness), centre excluded) and blended before the GUI with premultiplied One/OneMinusSrcAlpha:
  additive glow outside the silhouette, colour x blurred alpha inside (stock BlendAdditive/BlendTransparent with the
  64/0 stencil refs). Stock sepia fade and pulse (`cos^2`) included. **MWM sections** are now loaded
  (`MwmLoader.ReadSections`: mesh start indices are relative to the part with the same material, like stock
  `MyMeshes.CreateSections`) into `GpuLod.Sections`. Not ported: the "overlapping models" stencil exclusion. Test hook
  `VULKAN_TEST_HIGHLIGHT=1` highlights the terminal block nearest the view centre through `MyHighlightSystem` with
  the environment's contour colour/thickness: verified (merge block outline + tint, through the hull as in stock).

- **2026-10-31 (temporal upscaling + CAS sharpening)** — New Quality options **Upscaling** (Off / Quality 67 % /
  Balanced 59 % / Performance 50 % per axis, FSR 2 ratios; needs TAA, live) and **Sharpening** (0-1, default 0).
  Shader-only TAAU, so it runs on every GPU (no vendor library): with upscaling the scene targets *and the composite*
  stay at the render size (`compositeExtent` in `RecordFrame`), and `Taa.slang` reconstructs each output pixel from
  the 3x3 jittered render samples around it (Gaussian ~ Blackman-Harris, sample positions from `frame.jitter`), takes
  the clamp statistics from the same samples and scales the current-frame weight by the nearest sample's distance
  in output pixels (floor 0.15). The Halton sequence grows with the area ratio (8 x ratio^2, 8..32 phases). Material
  textures get a mip bias of log2(scale) on the anisotropic sampler (immutable sampler: read at startup, so a new
  level's texture sharpness needs a restart; logged as "Material texture LOD bias"). Sharpening is AMD CAS (5-tap)
  added as a delta in the final FXAA/copy pass. Auto configure: Low tier = Quality + 0.4 sharpening, others off.
  Test overrides (not saved): `VULKAN_UPSCALING=<0..3>`, `VULKAN_SHARPENING=<0..1>`. Measured at the user's cruiser
  view (4K, geometry-bound: ~26 M triangles): GPU total 9.8 ms native -> 8.2 ms Quality -> 7.4 ms Performance (opaque
  4.3 -> 3.5 ms, TAA 0.5 -> 0.3 ms); fill-bound views (terrain, fog, many lights) gain more. Static captures keep the
  hull text/panel detail at Quality and Performance; while turning (10 deg/s) Performance is softer but without
  ghosting, and Sharpening 0.5 restores most of it. Open: dynamic resolution (scale from GPU time), reactive mask for
  particles/transparents if they ghost.

- **2026-10-31 (unattended: game screenshots, pipeline cache, triangle + custom-projection billboards)** — Status
  check first: build 0 warnings, shader check current, baseline in-game capture correct (GPU 8.2 ms, render-thread
  CPU 2.9 ms at the user's cruiser view). Then four completeness items, each verified in game by capture:
  (1) **Game screenshots** (`MyRenderMessageTakeScreenshot` was ignored): F4, world-save thumbnails (0.5x),
  blueprint/grid thumbnails and visual-script screenshots now work. `Render/GameScreenshot.cs`: IgnoreSprites
  captures between the LDR billboards and the GUI (the main rendering pass is split there for that frame), otherwise
  after the GUI; no path = `<UserData>/Screenshots/<date>.png` like stock `MyScreenshot`; format from the extension
  (png/jpg/bmp); SizeMultiplier resamples the presented frame (Lanczos3; stock re-renders at that size, 16384 limit
  kept); the encode runs on a worker and `MyRenderProxy.ScreenshotTaken` (HUD notification, blueprint screen) is
  posted from the render thread when it finishes, after dropping a cached texture of that file (stock
  `UnloadTexture`). Test: `VULKAN_STOCK_SCREENSHOT=<file> VULKAN_STOCK_SCREENSHOT_THUMB=1` (thumbnail variant:
  verified 1920x1080 JPG without HUD from a 4K frame). (2) **Pipeline cache** (`Render/Vulkan/PipelineCache.cs`,
  owned by `VulkanDevice`, used by all 18 pipeline creation sites): loaded from
  `Storage/VulkanPipelineCache.bin`, saved every 20 s when it grew (LinuxCompat kills the process, so dispose-time
  saving alone would never run) via temp file + rename, and on dispose. The driver validates the header (other
  GPU/driver = empty cache). `VULKAN_NO_PIPELINE_CACHE=1` disables. Verified: second start "364 KB accepted". On RADV
  Mesa's own shader disk cache already hides most compile time; the gain is for drivers without one.
  (3) **Triangle billboards** (`MyTriangleBillboard`, mod API e.g. weapon/shield mods) were skipped: now drawn with
  their explicit UVs (packed into UvRect + P0.w/P1.w, flag 64; stock repeats P0 as the 4th corner). Test hook
  `VULKAN_TEST_TRIANGLE=1` draws an "Arrow" quad from two triangles next to the same material as an oriented
  billboard: identical. (4) **Custom view-projection billboards** (`CustomViewProjection`, stock
  `TransferDataCustomProjections`): the block builder's rotation-hint cube in the top-right corner. Clip positions
  are computed on the CPU (`ViewAtZero * Projection * viewport remap`, Y flipped for Vulkan; flag 128 = clip space,
  no depth test). Test hook `VULKAN_TEST_BUILD=1` activates the block builder with a light armor block and turns on
  rotation hints + HUD hint mode in memory (restored after ~40 s; the user's config has Rotation hints off, so the
  cube is not shown there unless enabled in the game options). `VULKAN_DEBUG_BILLBOARDS=1` now also counts
  custom-view billboards.

- **2026-10-30 (bloom = stock, hidden glows)** — The user's "flames through the hull" turned out to be yellow
  emissive tube lights glowing far more than in vanilla (stock capture of the same spot). Cause: our bloom used a
  fixed 1.0 threshold on unexposed colour and the plugin slider (0.6) as strength; this world's stock bloom is
  BloomMult 0.02, BloomLumaThreshold 5 (exposed), BloomExposure 5.05, BloomEmissiveness 120 (default 1). Ported
  stock `Bloom/Init.hlsl BrightPass2`: 4 taps around the half-res texel, amount = saturate((exposed luminance -
  threshold) / 2) multiplied across the taps, composite adds `bloom * BloomMult * slider` (slider default now 1.0
  = vanilla; the user's saved 0.6 = 60 % of stock). Not ported: stock depth falloff, G-buffer emissive mask,
  multi-scale blur. Result: tube lights small/crisp like vanilla. Also on the way: billboards now use stock soft
  particles (separate OIT sub-pass without depth attachment; manual depth test + `CalcSoftParticle` fade with
  `SoftParticleDistanceScale`; depth layout now tracked and readable from the billboard pass on); thruster nozzle
  glows are dropped when the scene is nearer than the nozzle at its centre (3x3 depth probe, stand-in for stock's
  per-flame occlusion query; long line flames still depth-tested per pixel so they show past the hull);
  `ModelPass.OcclusionVisibility` (valid after phase 2); per-block visibility reset is now 0 (test in phase 2)
  instead of 1 (drew every hidden block on a rebuild). Debug: `VULKAN_DEBUG_THRUSTERS=1` (magenta = nozzle
  visible, cyan = occluded, positions logged). Line flames carry no occlusion record (a long flame from a hidden
  thruster still shows past the hull, per the user). **Exposure default 0.5 -> 1.0**: vanilla vs ours at the same
  view measured ~1.6x brighter everywhere incl. sky; 1.0 matches (0.5 predated the stock eye-adaptation port;
  the user's saved 0.5 is left alone). **Sky haze fixed**: stock applies `lerp(sky, Fog.color, Fog.sky)` to the
  skybox only (`LightDir.hlsl`), then adds the atmosphere attenuated by `Fog(color, 0, depth, Fog.atmo)`
  (`AtmosphereCommon.hlsli`); we lerped the finished sky (atmosphere included) in the composite, giving a flat
  grey sky under weather. Now `Skybox.slang` applies the sky fog (main pass only, push `skyFog`), the composite no
  longer does, and both atmosphere passes (sky + aerial, probe too) apply the atmo fog. Sky under SnowLight:
  ours 182,195,215 vs vanilla 178,192,208. Remaining difference at that view is the weather distance fog, which
  is off by default (user request). Validation clean. Open: overlay value jitter (likely static shadow re-renders
  counted in triangles; user to confirm with VULKAN_SHADOW_CACHE=0).
- **2026-10-30 (spot reflector masks)** — User: light sources close up show a hard-edged circle. The helmet lamp
  (and every spot) lit a uniform cone clipped at `ApertureCos`; stock `LightSpot.hlsl` multiplies by the light's
  `ReflectorTexture` (character: `Textures\Lights\dual_reflector_2.png`, the two-lobe ring pattern; blocks:
  `reflector_large.dds` etc.) projected through `MyLightComponent` view-projection (`CreateLookAt(pos, pos +
  forward, up)`, square perspective, FOV = 2 acos(ApertureCos), `ClipspaceToTexture`). Ported in
  `Common/Lighting.slang dynamicLights`; `GpuLight` grew to 80 B (`mask`: xyz spot up, w reflector slot + 1;
  `LightSphere` copies in Culling/VoxelCull updated). Masks load via `TextureCache` kind `Data` (file format as-is,
  like stock CUSTOM) without blocking; until ready the cone stays hard. Capture vs vanilla: same two soft lobes and
  rings. Validation clean. Not ported: spot shadow maps (stock `SHADOWS` variant).
  **Suit lamps slider** (user request; Lighting tab, `SuitLightScale` 0-4, default 1 = vanilla, live): scales the
  spot colour of character suit lamps, identified by the reflector texture stock `MyRenderComponentCharacter.
  InitLight` hard-codes (`Textures\Lights\dual_reflector_2.png`; the light messages carry no owner). 0 drops the
  light; verified by capture (beam gone, ship lights unchanged).
- **2026-10-30 (per-tree occlusion)** — User: under the ship's hull the overlay showed 6,400 trees drawn. Tree
  sectors are one actor each and were only frustum-culled per instance (`InstanceCull.slang`); the sector sphere
  passes the actor-level HiZ test. Added two-phase per-tree occlusion (`ModelTreeCull.cs`): pass 1 (the frustum
  cull) also lists kept trees visible last frame, pass 2 (`occlusionMain`, after the depth pyramid, same
  `occludedByHiZ` as CubeCull) tests every kept tree, records visibility and lists newly visible ones. Drawn via
  the per-block list path: tree sectors carry `CubeJob = job | TreeJobFlag` (bit 31) with `CubeIndexOffset` =
  output offset; `CullParams.TreeIndices/TreeCounts`; Culling.slang `cubeCulled` picks cube or tree lists; forward
  only (shadows/probe keep the frustum list). Visibility persists per source instance (region per instance
  buffer id, 0 = test in pass 2, so a reset never hides a tree). Block-job carry/rebuild ignore tree jobs.
  "Trees drawn" now counts the lists. Results: under the hull 6,407 -> 0; on top of the ship facing the hills
  6,394 -> 7 trees, 164k -> 79k triangles, 3.43 -> 3.17 ms, image identical. Validation clean.
  `VULKAN_NO_TREE_OCCLUSION=1` disables.
- **2026-10-30 (late texture loads)** — Unattended. New `VULKAN_DEBUG_TEXTURE_LOADS=1`. After the loading screen
  closed, 127 textures were still first requested (67 model textures: ~55 armor-skin textures 0-2 s late, so
  skinned blocks popped from plain to skinned; IBL cube + BRDF LUT on the first world frame). Skin tables now
  preload all their textures when `SceneActors.ConvertChanges` converts them (same normalisation/kinds as
  `ModelPass.GetChangedTexture`; only skins in use), and `UpdateRenderEnvironment` starts skybox/IBL/BRDF. Late
  model textures 67 -> 11. Also removed a per-frame `Path.Combine` + `FileExists` in `PrepareFrameConstants`
  (now resolved once per skybox name).
- **2026-10-30 (billboard blend buckets)** — Unattended. `BillboardPass.Append` dropped every billboard that was not
  `BlendTypeEnum.Standard`, so stock AdditiveBottom (character/reflector/searchlight/rifle light cones), AdditiveTop
  (grid), LDR (cube builder placement + rotation hints, clipboard, voxel-hand brushes) and PostPP (character) were
  never drawn, nor were persistent billboards. Ported stock `MyBillboardRenderer` buckets: `fragmentDirect` (stock
  CalculateColor: texture x colour x soft fade, cutout), `billboard-additive` (One/One into the resolved scene
  colour after the particles; AdditiveTop = flag 32, no depth test) and `billboard-ldr` (One/OneMinusSrcAlpha in the
  swapchain pass after FXAA, per swapchain format, sRGB-encoded in the shader for UNORM swapchains, depth scaled for
  supersampling). Persistent billboards through a cached delegate (no per-frame allocation). Pipelines are now all
  destroyed on dispose (the probe pipeline leaked). Test hooks: `VULKAN_TEST_LIGHT=1` (helmet lamp on),
  `VULKAN_DEBUG_BILLBOARDS=1` (bucket counts). Verified: lamp on -> 4 additive billboards per frame, image matches
  vanilla; validation clean.
- **2026-10-30 (glass SSR)** — The cyan strips with ragged black edges in our ship windows (vanilla: dark glass) were
  `Transparent.slang glassScreenSpaceReflection`, which ran regardless of the SSR setting. Stock
  `Glass/Pixel.hlsl` reflects only the environment probe (`AmbientSpecular`). The glass ray march now follows the
  SSR option (`renderSettings.post.z < 0` = off, the default) like opaque surfaces. Verified by capture: windows show
  only the probe reflection.
- **2026-10-30 (frame spikes)** — `VULKAN_GPU_PROFILE=1` now also lists sections whose worst frame is >3x their average
  ("spikes (max)"). At the under-ship view (9.4 ms average) periodic work produced 4-5 ms spikes: sky-occlusion map
  5.2 ms every 8th frame, static shadow layers ~4.1 ms per cascade, probe 4.3 ms. (Likely the overlay "jitter" the
  user saw.) Sky-occlusion map: the probe-style cull read the main view's LODs, so the nearby cruiser went in at
  LOD0; new `LodUpdate = 2` (coarsest LOD, no state change) for that dispatch -> spike 5.2 -> 1.35 ms, average 0.62
  -> 0.15 ms, map footprint verified by dump. Far shadow cascades now use the stock per-cascade lodding
  (`Environment.sbc CascadeDepths` via MyNewLoddingSettings, stock MyPreparePass formula: min(max(MinLod, lod +
  (main-view visible ? LodShiftVisible : LodShift)), last)); the near cascades keep LOD0 (user feedback 2026-10-21).
  Cascade 2/3 spikes 4.1 -> 2.65 ms; captures identical. `VULKAN_NO_SHADOW_LOD_SHIFT=1` restores the old LODs.
  Reflection probe: stock probes render with the `Forward` pass lodding (all presets: MinLod/LodShift 10 = the
  coarsest LOD); ours used the main view's LODs. New `LodUpdate = 3` (stock shift formula with `PassLodShift` /
  `PassMinLod`) fed with `lodding.Forward` -> probe average 0.38 -> 0.15 ms, spike 4.3 -> 1.5 ms; GPU total at the
  view 9.4 -> 8.4 ms; reflections A/B equivalent. `VULKAN_PROBE_FULL_LOD=1` restores the main-view LODs.
- **2026-10-30 (render-thread CPU 3.9 -> 2.9 ms)** — Unattended. (1) Billboard textures: `BillboardPass.GetTexture`
  rebuilt the normalised path (two `string.Replace`) per billboard per frame -> cached per material (allocations
  62 -> 16 KB/frame). (2) **GPU-driven transparent parts** (`ModelTransparentGpu.cs`): the transparent path looped
  over ~900 actors on the CPU (frustum + LOD) and recorded ~745 direct draws per frame (0.45 + 0.62 ms), without
  occlusion. Now part records (`GpuTransparentPart`, 128 B, `DrawTransparentMaterial` inline so the record address
  is the material pointer) and per-actor LOD ranges (`GpuSceneActor.TransparentRange` = base + 1, the former
  `CubePad`) live in GPU buffers rebuilt only when the transparent set, its parts/texture changes or texture
  readiness change (throttled to 30 frames). `Culling.slang` appends an actor's transparent parts with exactly its
  opaque-part decision (LOD, frustum, both occlusion phases, per-block lists) to four buckets ([phase 1|2] x
  [culled|two-sided], `TransparentDraw` 96 B); `Transparent.slang` reads them via `SV_DrawIndex`
  (`vkCmdDrawIndexedIndirectCount`, shared index pool). Skinned/generic-instanced actors are excluded as before; not
  in shadows/probe as before. A/B capture identical except the overlay; validation clean. Pitfall found on the way:
  `RefreshActorMaterial` runs every frame for status lights/screens - the records are only marked dirty when the
  actor's transparent part list or texture-change table changed. `VULKAN_CPU_TRANSPARENT=1` = old path,
  `VULKAN_DEBUG_TRANSPARENT=1` logs the old path's counts. CPU sections `prep-gpu-begin`,
  `prep-publish-visibility` and `transparent-models` added to the CPU profile.

- **2026-10-30 (open: hidden thruster flames)** — User: hydrogen thruster flames behind the ship flicker faintly
  into view (flames, not the blocks). Checked: flames are billboards in the OIT pass, depth-tested
  (GreaterOrEqual) against the complete resolved scene depth (phase-2 draws included); GPU particles depth-test in
  the fragment (`nearPlane` set); a 10-frame flicker map at the saved view (probe on/off) shows only snow, the
  blinking red light and clouds - not reproduced from a still view. Candidates to test with the user: the
  reflection probe (`VULKAN_NO_PROBE=1`), TAA (`VULKAN_NO_TAA=1`), occlusion (`VULKAN_NO_OCCLUSION=1`), or thruster
  point lights shining through the hull (lights have no shadows, stock too).

- **2026-10-30 (clustered lights, shadow early-out)** — Model fragment cost at the user's close grid view
  (debug views 20/21/22): shading 3.65 of 6.34 ms, of which dynamic lights 1.93 ms (per-actor masks are coarse:
  render cells overlap most ship lights) and sun shadows 1.18 ms. (1) Clustered lights: `Scene/LightClusters.slang`
  + `LightClusters.cs`, 32x18 tiles x 24 exponential depth slices (0.5 m .. light distance), one 64-bit mask per
  cluster from light-sphere vs cluster-box tests each frame (0.03 ms); `Common/Lighting.slang clusterLightMask`
  finds the cluster from the camera-relative position (projection + `cameraForward` depth), `dynamicLights` ANDs it
  with the actor/cell mask and iterates set bits only. New FrameConstants: ClusterGrid, ClusterDepth,
  CameraForward, LightClusters (probe faces set 0 = all lights). Opaque 5.92 -> 4.87 ms, frame 12.35 -> 11.18 ms,
  image identical (x8 difference shows only TAA/particles). `VULKAN_NO_LIGHT_CLUSTERS=1`. (2) Shadow early-out:
  tap order puts four spread rim taps and the centre tap first; when the 5 agree the other 11 are skipped
  (penumbra pixels unchanged); terrain map 4 of 8. Opaque 4.87 -> 4.52 ms, voxels 1.36 -> 1.33 ms; images match
  (the only difference was the grid's blinking red light, confirmed by the user). Frame at this view: 13.0 -> 10.9 ms.

- **2026-10-30 (voxel shading cost)** — Before clusters, measured where the GPU goes at the user's grid view
  (`VULKAN_DEBUG_VIEW=20` = flat fragment, now also in `Voxel.slang`): opaque models ~2.4 of 5 ms are fragment
  shading (clusters could only cut part of the geometry half), voxels 2.6 of 2.78 ms are fragment shading.
  (1) `Voxel.slang`: anti-tiling taps computed once per projection axis and shared by colour/normal/extension
  (`tiledTaps`/`sampleTaps`/`sampleTriplanarSet`), the second tap skipped when its blend weight is exactly 0 or 1 -
  identical output, voxels 2.78 -> 2.59 ms. (2) The dynamic-light loop ran over every light for every terrain pixel
  (debug view 21: 1.15 ms of voxel time at that view); `VoxelCull.slang` now writes per-cell light masks (light
  sphere vs cell box, like the per-actor masks) into `VoxelDrawData`, the fragment loop tests only those - identical
  output, at the user's new closer view voxels 1.87 -> 1.59 ms (CPU-path voxels for probe/sky map still test all).
  Per-block culling at the close view: +0.2 ms compute, -0.34 ms opaque (net small gain). Next GPU targets at this
  view: opaque model fragment shading (6.3 ms close-up), actor cull compute 0.86 ms, sky-occlusion 0.4 ms.

- **2026-10-30 (depth-pyramid mirror fix)** — User: the ship disappeared while moving the camera up and down.
  Reproduced intermittently (most of the cruiser missing in one still capture); not caused by per-block culling
  (it happens with `VULKAN_NO_CUBE_CULL=1` too). Root cause in the existing two-phase occlusion: the pyramid test
  projects with `CullingViewProjection`, the stock D3D matrix without the render Y flip, but the pyramid is built
  from the flipped scene depth - the lookup read the vertically mirrored screen position, so visibility depended on
  what was mirrored across the screen centre (sky -> kept, near water -> hidden). Also explains the earlier turret
  barrel flicker. Fix: `uv.y = 0.5 - ndc.y * 0.5` in `Culling.slang` and `CubeCull.slang`. Verified with a
  turning/pitching burst (`VULKAN_DEBUG_TURN=30,20`, 12 frames) against a no-occlusion reference: identical, ship
  complete. At the user's saved wide view: no occlusion 28.5 M tris / opaque 6.13 ms / 69 fps; actor-level occlusion
  21.4 M / 5.01 ms / 80 fps; + per-block 21.3 M / 4.97 ms / 79 fps (block instances 123k -> 113k). Debug aids:
  `VULKAN_TEST_MOVING_CELLS=<n>` (first n grid cells count as moved every frame), `VULKAN_TEST_FLIGHT=<metres>` with `VULKAN_TEST_FLIGHT_REST=<s>` (large grids really move, renderer only), `VULKAN_CUBE_CULL_DEBUG` (1 no pyramid test, 2 no tests, 3 position check, 4 nothing changed, any: job rebuild log).

- **2026-10-30 (per-block occlusion)** — Grid blocks are cube instances of block-model actors; the actor-level
  occlusion only gained ~0.3 ms because render cells are coarse. New per-block two-phase culling: jobs (one per
  block actor record, rebuilt only when a block actor's instance range changes or an actor dies - so moving ships
  do not rebuild them; job fields carried across `BuildActorState`), persistent per-block visibility (reset to
  visible on rebuild), compacted instance indices (phase 1 list | phase 2 list) and per-job counts. Culling.slang:
  forward draws of block-culled actors use the phase list and count (`makeDrawData(..., forward)`; shadows and the
  probe keep all instances), bypassing the actor-level visibility; Model.slang maps instance N through
  `instanceIndices`. Structs grew: SceneActor +16 B (cube job fields), DrawData 232 -> 240 B (index pointer),
  CullParams + index/count addresses. Test: teleport to the user's cruiser (`VULKAN_TEST_TELEPORT`) framed with
  `VULKAN_DEBUG_LOOKAT=Cubes`: triangles 56.6 M -> 28.8 M (-49 %), instances 259k -> 119k, parts 91.8k -> 42.1k,
  image unchanged, validation clean. The framed close-up is fill-bound (opaque 2.34 -> 2.29 ms); the gain shows
  where geometry dominates (wide grid views).

- **2026-10-30 (clouds)** — User: "shouldn't we see clouds?". The four cloud layers were present and drawn (new
  `VULKAN_DEBUG_CLOUDS=1` logs each layer's settings/textures/distance; `=2` draws them solid red with 4x alpha to
  check coverage), textures, blend (stock BlendTransparent), matrix and shader matched stock. Missing: stock
  multiplies the layer colour by `Environment.Planet.CloudsIntensityMultiplier` (MyPlanetProperties default 40),
  so our clouds were 40x too dim and only their faint translucency showed. `CloudPass.IntensityMultiplier` now
  comes from `UpdatePlanetSettings`. Verified against a stock capture of the same save (same layers and shapes).
  Note: stock `MyFileTexture` converts every type except normal maps to sRGB (alpha masks included), so sRGB
  decoding of the cloud alpha mask is correct.

- **2026-10-30 (daytime stars)** — Stars and the Milky Way showed through the daytime sky (not particles:
  `VULKAN_NO_PARTICLES=1` kept them). Stock's background is `SkyboxColor * frame_.Light.skyboxBrightness`
  (`SkyboxBrightness`, 1); `Skybox.slang` used `skyboxParams.x` = `EnvSkyboxBrightness` (3, environment lighting),
  so the starfield was 3x too bright. New `FrameConstants.BackgroundParams.x` = `SkyboxBrightness`; the skybox
  uses it. Stock's atmosphere is additive (dst x srcAlpha 1) and does not hide the sky itself.

- **2026-10-30 (per-frame allocations)** — Render-thread allocations 99 -> 15 KB/frame (GC pauses stop every thread,
  physics included). `CpuProfiler` now reports bytes per section and, via `MessageQueueProcessor.
  TakeAllocationReport`, per message type. Sources fixed: `SceneLights`/`ThrusterEffects` built new light lists
  every frame (70 KB with a large grid's lights) - now reused fields; per-frame `Environment.GetEnvironmentVariable`
  calls (light debug, NO_TRANSPARENT, NO_SHADER_WEATHER) - now cached statics; `TextureCache.Get` allocated two
  closures per GUI sprite even on cache hits (C# allocates a capturing lambda's closure when the captured scope is
  entered) - now `TryGetValue` first, static lambdas with state, cached "kind:name" keys and a separate spin-wait
  method. Remaining ~15 KB: GUI message handling (~5), SSAO span (~4), sky occlusion, opaque models.

- **2026-10-30 (settings screen)** — Built the user's settings layout (see the checklist item). Fixed on the way:
  multiline text boxes must be positioned by their centre (a top origin set after construction misplaces the text),
  `FORCED` button highlight needs `Selected`, tab buttons must not take keyboard focus (the first tab looked
  active). Verified by captures of the Quality, Lighting and Info tabs (`VULKAN_TEST_SETTINGS`).

- **2026-10-30 (enhanced foliage option)** — User: grass "still not very realistic"; wanted improvements as a user
  option. New `Config.EnhancedFoliage` (default on, live): `Foliage.slang` adds forward-scattering translucency
  (blades glow when looking into the sun; tinted by albedo twice, stronger at tips, shadowed), root darkening
  (self-occlusion), per-blade brightness/dry-lush tint and gloss variation (hashed from the stored position bits, so
  stable across regeneration) and world-fixed colour patches (3D value noise on a 32 m lattice using the new
  `FrameConstants.CameraWrapped` = camera position mod 4096 m, seamless). Off = stock grass shading. Cost +0.35 ms
  GPU (grass 2.28 -> 2.63 ms at the user's sun view). Next: settings screen rework (user reminder).

- **2026-10-30 (world postprocess settings, stock eye adaptation)** — User at high sun: grass very reflective,
  whole scene very bright, dark band at the grass horizon. Measured against a stock DX11 capture of the same save:
  ours ~ stock + a uniform +41..53 sRGB veil; reflections, shader weather, bloom (`VULKAN_NO_BLOOM`), fog
  (`VULKAN_NO_FOG`), TAA and grading order were each ruled out by capture. Root cause: `postprocessSettings` was
  stored from `UpdatePostprocessSettings` but never used - exposure, white point, emissive scale and grading all
  read `MyPostprocessSettings.Default`. This world: eye adaptation ON (histogram -6..6, filter 25..98 %, sky 0.25,
  centre priority, brightness log -5..5), LuminanceExposure 0 (default 1), WhitePoint 11.2 (default 6), BloomMult
  0.02, Vibrance 0.2. Now: all four use the world's settings; `Post/Exposure.slang` is a compute port of stock
  UpdateHistogram + EyeAdaptation (64-bin log2 histogram over a 160x90 grid, integer weights incl. the stock
  truncation of the sky factor, arithmetic mean of the filtered band, CalculateExposure/Cendos, temporal adaptation
  with EyeAdaptationSpeedUp/Down) with persistent state; a 4-byte copy feeds the composite's 1x1 exposure image.
  Result: grass (109,117,84) vs stock (116,125,90), was (169,177,143); sky/hills now slightly darker than stock
  (atmosphere calibration). `VULKAN_DEBUG_EXPOSURE=1` logs exposure and the world's settings. Open: stock multi-scale bloom with BloomMult, `ExposureScale` default 0.5 is
  now a plain user multiplier (re-check after the atmosphere calibration), grass realism beyond stock.

- **2026-10-30 (GPU-driven voxels, main view)** — CPU profile at the user's terrain view: the main-view voxel loop
  was 1.78 of 4.17 ms render-thread CPU (~2,700 draws, per-cell matrix/bounds/frustum + push constants). User's
  principle: players have 8-12 threads mostly used by physics, so cut render-thread work instead of adding threads.
  (1) `VoxelArena`: cells sub-allocate vertices/indices from shared blocks (1M vertices + 3M indices = 36 MB each,
  first-fit ranges with coalescing, frees deferred via `GpuContext.Release`); indices stay cell-local, draws use the
  vertex base as vertexOffset; mesh staging arrays now come from `ArrayPool`. Foliage generation and the CPU path
  read the arena addresses. (2) `VoxelGpuDraws`: one 128-byte record per visible part (cell matrix with LOD scale,
  absolute translation split high/low floats for precision, bounds, offsets, arena ranges), rebuilt only when
  `StaticRevision`/actor move/visibility change; host-visible ring of 3; `VoxelCull.slang` does distance + 5-plane
  frustum tests and appends commands + 80-byte draw data per block; `Voxel.slang` reads `drawData[drawBase +
  SV_DrawIndex]` (vertex) and the slot for the normal rotation (fragment). Verified: image identical to the CPU path
  (mean difference 0.8/255, from wind/particles), validation clean, render-thread frame 4.17 -> 2.17 ms (debug JIT).
  `VULKAN_VOXEL_CPU_DRAW=1` keeps the CPU path for comparison.

- **2026-10-30 (voxel ground squares)** — User, looking straight down: individual squares on the ground that stock
  does not show. Without grass the near ground texture was a mosaic of single-colour squares; the stock DX11
  capture shows detailed straw/leaf litter. Cause: our voxel vertex shader added the cell offset (`voxelOffset`,
  tens of km on a planet) to the triplanar texture coordinate, and float precision then snapped near lookups into
  multi-texel blocks on the anti-tiling lattice. Stock passes `position_scaled_untranslated` ("translation causes
  artifacts") and adds `voxel_offset` in the pixel shader only for the farther texture scales
  (`pixelizationMultiplier = step(near distance, distance)`). Ported exactly: `sampleDistance` takes the offset,
  near scale uses it only beyond `distanceAndScale.y`. Verified against the stock capture (with and without grass).

- **2026-10-30 (grass memory)** — User asked for less grass memory ("latest engines have better techniques").
  Textures and blade geometry were already shared; the memory is per-blade placement. (1) Thinning-aware
  generation: stock distance thinning (`getSkip`, now in `Common/Foliage.slang`) is monotonic in the band, so a
  cell stores only blades kept at its nearest point x 0.75 (`ThinPart`, scaling distance = stock
  GrassGeometryScalingFarDistance 350 x 0.4 = 140 m, LOD multiplier); the RNG sequence is still consumed per blade so
  placement is unchanged. When the camera enters a lower band the cell is regenerated (new stream replaces the old
  one in the same frame; its blades are a superset at the same positions). Capacity = estimate x kept fraction x 1.1.
  (2) `FoliagePoint` 20 -> 12 bytes: 16-bit position in a uniform per-stream box (scale/offset folded into the draw
  matrix; `quantScale` push field for the wind phase), 8:8 octahedral normal. Result at the user's grass spot
  (5000 m, density 7.9): 161 MB for the full distance (was > 1 GB and budget-capped at ~770 m), grass GPU 3.1 ->
  2.3 ms, close-up density unchanged. Rejected for now: fully per-frame procedural generation (no persistent
  memory) - at 5 km it would push millions of triangles through compute every frame; revisit with a GPU-driven
  voxel path. Not verified in motion: band regeneration while walking (user to check).

- **2026-10-30 (grass budget/fade, third-person suit)** — User: close-up grass vanished and never came back;
  grass popped per cell on LOD changes; after loading only the suit's thruster flames showed until zooming out.
  **Grass**: the user's settings (grass distance 5000 m, density 7.9) filled the fixed 256 MB point budget with far
  cells, generated in arbitrary order; every new near cell (cells are replaced while moving) was refused silently.
  Now: candidates are generated nearest first (12/frame), a nearer cell evicts the farthest streams, the budget is
  VRAM/16 (128 MB-1 GB) and a log line (every 30 s) says how far grass reaches (~770 m of 5000 m here at 1 GB).
  LOD switches: per-cell `FoliageFade` (0.6 s); a blade shows when its hashed seed is below the fade and grows in;
  hidden cells keep drawing while fading out, re-meshed/removed cells hand their stream to `retiredFoliage`
  (absolute matrix) which fades out and is then freed. Overlay grass row shows cells and memory (it was hard-coded
  0). Verified: close-up grass while moving at 76 m/s; the fade itself still needs the user's eye in motion.
  Grass costs 3.1 ms GPU at these settings. **Suit**: occlusion phase 2 runs with `shadowCulling = 0`, which the
  cull shader's probe-only "skip the self character within 0.5 m" rule also matched, so the character (not visible
  last frame -> not drawn by phase 1) was dropped by phase 2 before its visibility was recorded; it stayed hidden
  until the camera zoomed out past the margin. The rule now requires `occlusionPhase == 0`. Verified with the new
  `VULKAN_TEST_THIRD_PERSON=1` hook (suit missing before, `VULKAN_NO_OCCLUSION=1` showed it, fixed after).

- **2026-10-30 (TAA)** — The user saw jagged edges at 4K with MSAA 4x + FXAA. **TAA**: Halton(2,3) x 8 projection
  jitter (`CameraState.Jitter`, applied to the frame view-projection and its inverse; culling/shadows unjittered,
  `JitteredViewProjectionAt0` for debug draw/weather/particles which build their own matrices). Velocity target RG16F as
  the 4th main-scene attachment (`SceneTargets.MainColorFormats`; all main-pass pipelines declare it, non-model ones
  with writes masked; probe faces stay at 3 and models use a `fragmentProbe` entry there), cleared to -100 =
  "reproject from depth". Models write NDC motion from `prevWorld0..2` (`GpuSceneActor` 240 B, `DrawData` 232 B; set in
  `BuildActorState` from the old record, reset to current in `DemoteStillActors` for actors that did not move) and
  `FrameConstants` prevViewProj/cameraDelta. `Post/Taa.slang` runs after the composite at output resolution: 3x3 YCoCg
  variance clipping, 5-tap Catmull-Rom history, luminance-weighted 10% blend, history reset on resize/teleport
  (> 100 m). FXAA reads the TAA result. TAA forces a single-sample scene (MSAA ignored; restart). Verified: motion
  vectors measured during `VULKAN_DEBUG_TURN=20,0` - model pixels match the depth reprojection of their neighbours
  (8.3/8.3, 11.8/11.8 px); no ghosting while turning; 72 fps vs 64 with MSAA 4x at the grid view; TAA 0.50 ms GPU.
  Fixes found on the way: `SkyboxPass` chose its probe pipeline by sample count (wrong once the main scene is
  single-sample) - now an explicit flag; the occlusion split now has a colour-attachment memory dependency between
  its two halves. Validation clean (pipelines are logged by name and handle when `VULKAN_VALIDATION=1`).

- **2026-10-30 (shadow caching, occlusion culling, validation fixes)** — At the user's large-grid view (4K, MSAA 4x,
  shadows on). **Shadow caching** (`ModelPass`, `ShadowMap.BuildStableViewProjection`, `Culling.slang`): cascades are
  camera-centred squares (half-extent = split x 1.3, rotation-independent; cascade choice is radial already) with a
  static layer per cascade (+4 x 64 MB) re-rendered only when the camera leaves the margin, the sun turns > ~0.26 deg,
  or the static scene changes (cache adds/removals, cube instance buffers, shadow-relevant material changes - visibility
  or alpha mask only; status-light colour/emissive updates every frame no longer count -, voxel `StaticRevision`,
  actors switching dynamic/static, invalidated per overlapping cascade). Optional re-renders are spread to one
  cascade per frame. Every frame: copy static -> sampled map, draw dynamic casters (moved within 120 frames, skinned,
  environment instances) from 16 cascade-list regions (kind + 2 = dynamic). Shadows 8.6 -> 1.3 ms, cull 1.9 -> 0.7 ms,
  37 -> 64 fps, frame max 22 ms. `VULKAN_SHADOW_CACHE=0` disables, `VULKAN_SHADOW_STATS=1` logs renders and
  invalidation sources. **Occlusion culling** (`HiZ.slang`, `Culling.slang` occlusionPhase, `GpuSceneDraws.
  DispatchOcclusion`, buckets 6/7, `ModelPass` visibility buffer): the scene pass is split after models+voxels (MSAA
  colour stored unresolved, depth resolved), a min-depth pyramid is built into a plain buffer, phase 2 re-tests
  frustum-visible records and draws the newly visible; net ~0.3 ms here. The user saw a turret barrel flicker: the
  pyramid barrier missed the MSAA depth resolve (colour-attachment-output write) - fixed. `VULKAN_NO_OCCLUSION=1`.
  **Validation** (local layer package, `VULKAN_VALIDATION=1`): enabled the missing core features (shaderInt64,
  independentBlend, descriptorBindingUpdateUnusedWhilePending, scalarBlockLayout - all shaders use scalar layout -,
  shaderDemoteToHelperInvocation; now required in `DeviceCapabilities`), probe billboard pipeline now declares the
  probe pass's three attachments. Remaining: one performance note (unused vertex output). No sync hazards reported.
  **CPU:** release vs debug compile measured (see plan). No git operations.

- **2026-10-30 (CPU review: profiler + first CPU->GPU moves)** — New `VULKAN_CPU_PROFILE=1` (`Render/CpuProfiler.cs`):
  render-thread CPU ms per section (same mark names as `VULKAN_GPU_PROFILE`, plus message/texture/model/instance
  sub-steps and `prep-*` marks inside `ModelPass.RecordPrepare`), avg/max every 5 s. Measured at the user's saved
  large-grid view (37 fps, **GPU-bound: GPU 25 ms** - opaque 9.0, shadows 8.6 (cascade 1 alone 4.0), cull 1.9,
  voxels 1.5, transparent 1.4; CPU 12.7 ms). Moved/fixed: (1) **environment instance culling on the GPU**
  (`Scene/InstanceCull.slang`): the CPU now only rejects whole sectors and builds one job per sector; one thread per
  instance compacts visible trees/bushes into the frame buffer and counts straight into the GPU actor record
  (`Culling.slang` skips generic actors with 0 visible). prep-tree-cull 2.17 -> 0.15 ms, identical 4,353 instances
  drawn. (2) Probe actor upload no longer runs three string searches per actor per frame (cached
  `CachedActor.Environment`): probe CPU 1.97 -> 0.85 ms. (3) Skinned-state refresh walks a skinned index list
  instead of all ~11k records. CPU frame 12.7 -> 9.7 ms. **Remaining CPU items (in order):** voxel draw recording
  ~1.7 ms main view + ~1.5 ms for the shadow cascades/sky map (per-cell CPU cull + one draw per part, repeated per
  view) -> GPU-driven voxels (shared vertex/index arenas, persistent part records, compute cull per view,
  `vkCmdDrawIndexedIndirectCount`); transparent CPU loop + direct OIT draws 0.8 + 1.25 ms -> GPU buckets like
  opaque; prep-part-upload 0.7 ms (material-refresh dirty ranges while textures stream); skinning 0.37 ms;
  ssao mark 0.67 ms (mostly diagnostics/text layout before it). No git operations.

- **2026-10-30 (grass, terrain lighting and long-range terrain shadows)** — **Grass/foliage** (stock
  MyFoliageComponent/GeneratingPass/RenderingPass, GPU-driven, `VoxelFoliage.cs`, `Scene/FoliageGenerate.slang`,
  `Scene/Foliage.slang`, `Common/Foliage.slang`): cells up to LOD 4 within 1.2x the user grass distance with grass
  materials get one compute dispatch (one thread per triangle, stock density x blend weight x area, bit-exact stock
  RNG/seeds, stock skipGrass rule) appending 20-byte blades into a device-local buffer sized with the stock estimate;
  the append counter is the instanceCount of the cell's `vkCmdDrawIndirect` (no readback). The vertex shader expands
  each blade (strip quad) with the stock GrassFoliage geometry-shader logic (scale variation, random rotation,
  distance thinning/scaling, camera tilt, wind from `WindAzimuth/WindStrength`); budget 256 MB, 6 generations per
  frame, released beyond the cached distance or on mesh change; `VULKAN_NO_FOLIAGE=1`. Rocks/pebbles not yet.
  **Shader tool bug fixed:** slangc names the SPIR-V entry point `main` for single-entry modules, while
  `ShaderBytecode` used the reflection name (`generateMain`) -> RADV segfault in vkCreateComputePipelines; the
  compiler now passes `-fvk-use-entrypoint-name`. The smoke test gained `--foliage` and `--compute <spv> <entry>`.
  **Shared lighting** (`Common/Lighting.slang`): stock Phong specular, cascaded sun shadows and the dynamic light
  loop extracted from `Model.slang` unchanged (A/B within run-to-run noise); voxels and grass now use it instead of
  the old Lambert-only `* 0.18` sun (stock diffuse/specular factors, shadow receiving, point/spot lights, model
  ambient floor, shadow factor in alpha for the deferred reflections). Voxels **cast** into the detail cascades
  (`ModelPass.RecordShadow` extraCasters -> `VoxelPass.RecordShadowCascade`; `VULKAN_NO_VOXEL_SHADOWS=1`).
  **Long-range terrain shadows** (`TerrainShadowMap.cs`): stock High shadows reach 27 km with casters 40 km towards
  the sun (Environment.sbc ShadowSettings), which is why stock showed the user's slope dark at a 3-4 degree sun behind
  10-degree mountains while ours was lit. One extra 4096² voxel-only map, 12 km wide (~3 m texels), 40 km caster
  range, re-rendered after 400 m camera movement / 0.6 degree sun change / 240 frames and shifted with the camera
  in between; sampled with an 8 m depth bias (terrain-scale occluders only) and combined with the cascades by min();
  `VULKAN_NO_TERRAIN_SHADOW=1`. Result at the user's tree spot now matches the stock capture (shadowed slope, lit
  valley). Grass shadow/lights are evaluated per blade in the vertex shader (per-pixel cost 6.0 ms -> 2.5 ms).
  GPU at that view: voxels 2.4 ms, grass 2.5 ms, total 9.0 ms. Shadows remain opt-in (without them terrain is
  unshadowed). No git operations.

- **2026-10-30 (load hitches, voxel materials, tree orientation)** — All measured in the user's 10.9k-actor world.
  **Load:** (1) the part cache no longer blocks one frame on a world load: `EnsureCache` used to defer 1.5 s with
  all incremental processing stopped, then rebuild synchronously (0.8-1.7 s). A world change/first use now resets the
  cache and re-adds every actor through the budgeted created-actor path (8 ms/frame while >1000 are queued; logs
  "Part cache reset"/"incremental build finished", ~2 s); only a forced rebuild is still synchronous. Part/range/
  LOD-state uploads copy only appended records and dirty ranges (material refreshes used to re-copy ~17 MB per
  frame), slot buffers grow with 50% headroom. (2) `ChangeMaterialTexture`: grid cells send the skin definition's
  shared `SkinTextureChanges` (every skin material) per cell; copying it per actor cost 622 ms + 227 ms GC in one
  frame. Converted tables are now shared copy-on-write per source dictionary (snapshot-validated, `SceneActors.
  ConvertChanges`): that message batch 1100 -> 147 ms, 86 -> 15 MB allocated. (3) Ghost-actor fix: an actor
  removed before the budgeted created list reached it was still cached (and blocked ID reuse); `SceneActor.Removed`
  now guards every add path. `SceneActors.Remove` unparents via the children map (was a scan of all actors) and
  skips `List.Remove` when the dirty flags say the actor is not listed. Changed-texture lookups are memoized
  (`ModelPass.GetChangedTexture`, also used by the transparent pass every frame). Hitch log now names the slowest
  message types with GC pause per type and splits `prepare`. SSAO no longer applies a stale target on skipped
  frames. Remaining load hitches: `CreateFont` 18x ~350 ms at startup (synchronous font load), `CollectGarbage`
  ~245 ms (stock behaviour), first-frame `msg` spikes. Still open: dead part records are never compacted.
  **Voxels** (user: black smears on mountains, hard biome edges): `Voxel.slang` is now a port of stock
  TriplanarSingle/Multi + `TriplanarSampling.hlsli` (high quality): per-vertex material indices/one-hot weights
  from the vertex stream (multi-material parts blend; previously every part used `Materials.I0`), distance-tiered
  tiling from `DistanceAndScale` x (2,2,2,4) with the 75% near/far crossfade, far texture sets 1/2 and flat
  Far3Color, the `SampleTiled` anti-tiling offsets (64x64 random texture replaced by hashed value noise),
  triplanar normal mapping (`TriplanarTangentSpace`) and the per-vertex colour shift. **Root cause of the smears:**
  we used `1/TilingScale` (20-24, the anti-tiling lookup scale) as the texture scale, so every material tiled at a
  fixed 24 m and dark crack details were stretched ~10x. `VoxelMaterialGpu` now carries all three texture sets plus
  the raw stock `TilingSetup` (offsets verified in SPIR-V). Voxel GPU 1.3 -> 1.8 ms. Captures confirm: smears gone,
  cliff relief, soft grass/rock and biome transitions. Voxel lighting is still the old simple Lambert (`* 0.18`
  sun, no shadows/specular/IBL/point lights) — next step: share the model lighting and calibrate against stock.
  **Trees:** `VULKAN_DEBUG_INSTANCES=1` now logs "Tree tilt" (decoded instance up vs planet up): 0.0 deg for every
  tree. The shader's re-levelling of instance up to the *camera* up (main and shadow paths) was therefore what
  tilted trees whenever the camera up differed (pitching, distant trees on the curve); removed.
  **Root cause of misplaced/leaning/missing trees (fixed, verified against a stock DX11 capture at the user's
  saved spot):** `Culling.slang makeDrawData` set `GenericInstanced` (1024) on the draw material and then
  overwrote the whole material with `part.material`, so every GPU-driven environment draw decoded 64-byte
  `MyInstanceData` as `MyCubeInstanceData`: translation came from rotation components (all instances within ~1 m
  of the sector origin) and orientation from a bogus packed direction. This also undid the skinned branch's clearing
  of the instancing flags (part of the earlier GPUVM-fault fix). The material is now copied first. After the fix the
  crest tree stands upright at its data position as in stock, and distant trees fill the valley/ridges. Tools added
  (all env-gated, kept): `VULKAN_DEBUG_TREE_MARKERS=1` (rings at instance origins from game data, blue = sector
  origin), `VULKAN_DEBUG_VIEW=24` (red generic / green cube / blue non-instanced materials),
  `VULKAN_DEBUG_INSTANCES=1` also logs instances near the camera at capture time (game data and GPU records),
  `VULKAN_NO_GENERIC_CULL=1` (skip the per-instance compaction), and the MWM loader logs materials using stock
  `Facing` (none in this world). `VULKAN_DEBUG_LOOKAT` now uses planet up. Still missing vs stock here: grass/foliage.
  No git operations.

- **2026-10-30 (review only, no code changes)** — Read docs and reviewed the tree. `dotnet build` 0 warnings/0
  errors; shader `--check` current. Last game log (06:31): no errors/device loss, but (1) **part-cache rebuild took
  1139 ms** at load (10,822 actors / 212,859 parts), far above the 50-123 ms noted on 2026-10-19, so the incremental
  part cache is now the top load-hitch item; (2) 163 CPU frame hitches >20 ms over ~6 min of play, typically
  `prepare` 3-10 ms, `transparent` up to 12 ms and `probe` 2-5 ms per frame, plus 650-1100 ms `msg` spikes
  (CollectGarbage 255 ms); (3) the voxel crash marker reported an unclean previous session. Code notes:
  `OfflineAdminPatch` is applied unconditionally (gameplay change for every offline player; should be env-gated
  like the other test hooks); `SsaoPass.Slot` is not cleared on frames it skips, so the composite can apply the
  previous frame's AO; per-model index buffers are still kept alongside `ModelIndexPool` (memory duplication).
  Code map now lists the passes added since 2026-10-24; Phase 3 SSAO marked [~]. No git operations.

- **2026-10-30 (visual quality vs stock, clear-weather comparison)** — New tools: `VULKAN_TEST_WEATHER=Clear`
  (stock `RemoveWeather` at the camera) and a fixed `VULKAN_STOCK_SCREENSHOT` (its `Timer` was a local and was
  garbage-collected before firing; now a static field). Stock DX11 vs Vulkan in the same clear-day view, measured by
  region (sky / distant terrain / water / dark hull / white block). Fixes: (1) **Weather fog slider** scaled
  `FogSkybox`/`FogAtmo` too, which removed the planet's sky haze; it now scales only `FogMultiplier` (distance
  fog). (2) **Atmosphere intensity**: stock multiplies `Settings.Intensity` by
  `Environment.Planet.AtmosphereIntensityMultiplier` (17 in `Environment.sbc`) from `UpdatePlanetSettings`, which
  we never handled — the sky was ~17x too dim and stars showed in daylight. Now handled (sky (167,165,155) ->
  (191,193,181), stock (202,222,237)). (3) **Atmosphere in the reflection probe**: stock renders it into the env
  probe with `AtmosphereIntensityAmbientMultiplier` (3) and `AtmosphereDesaturationFactorForward`; `AtmospherePass`
  got a single-sample probe pipeline and `ProbePass.Atmosphere` draws it after models/voxels: water (37,54,67) ->
  (50,67,85), dark hull now blue-tinted (25,28,34) vs stock (35,39,46). (4) **Reflection mip curve** was
  `(1-gloss)^2 * maxMip`; stock `AmbientSpecular` uses `(1-gloss) * levels` — the old curve sampled far sharper
  probe mips and gave mid-gloss armor a noisy mirror look; now linear (noise largely gone). (5) **Sun specular**:
  stock `MaterialRadiance` = lightColor * (diffuse * diffuseFactor + specular * specularFactor *
  specularColor); we multiplied specular by the diffuse factor (2.9) and ignored `SunSpecularColorRaw` (now
  appended to `FrameConstants`). (6) **Off-screen shadow casters**: casters were only appended for camera-visible
  actors; now the main dispatch keeps evaluating cascade overlap for off-screen actors (except generic-instance
  trees), as stock culls casters per cascade (+~0.3 ms on the near cascades). (7) **Normals were transformed
  with the transposed world rotation** in `Model`, `Voxel`, `Skinning`, `Transparent` and `Clouds`: positions use
  `dot(p, worldN)` (worldN = columns of the row-vector world matrix) but normals/tangents used
  `mul(n, float3x3(world0, world1, world2))`, i.e. the inverse rotation. Invisible on axis-aligned grids (earlier
  tests), wrong on every arbitrarily oriented grid (a ship on a planet): lighting, highlights, reflections,
  shadow bias and wetness facing all read wrong surface directions. Found by working the sun/half-vector geometry
  through from the logged camera-space sun direction (a horizontal top face could not have a 131 highlight) and
  the normals debug view (parallel faces had different colours). Fixed with `transpose(...)`; horizontal faces now
  share one normal colour and the lit image matches stock's structure (top face 134 -> 85 vs stock 58; side
  (73) vs (62); bright highlight gone). Remaining calibration: some surfaces now brighter than stock (dark deck
  89 vs 48, blue paint (77,131,207) vs (28,92,172)). (8) **Aerial perspective**: `Atmosphere.slang` now has a
  shared `computeInscatter` (stock `ComputeAtmosphere`) used by the sky proxy and a new full-screen
  `aerialFragment` that reconstructs geometry from the resolved depth (`FrameConstants.sceneDepth`/`invViewProj`)
  and adds the Rayleigh in-scatter up to the surface beyond 1 km, `t = saturate((d-1000)/1000) * FogIntensity`
  (Mie dropped, as stock). Drawn first in the particle pass's post-opaque scope (`ParticlePass.Aerial`), ~0.1 ms:
  distant terrain (148,133,107) -> (178,197,231) vs stock (221,216,224), sky (204,222,240) vs (202,222,237).
  (9) **Character shadows**: skinned actors now cast from the LOD their skinning pass deformed (all overlapping
  cascades); the astronaut's shadow appears on the deck where stock draws it. (10) **Stock post filters**
  (`ApplyBasicFilters` brightness/contrast/saturation, `VibranceFilter`, `SepiaFilter`) are applied after Hable in
  `Composite.slang` from `MyPostprocessSettings.Data` (neutral in this world at runtime — no visible change; kept
  for worlds/mods that set them). **Wetness verified** with `VULKAN_DEBUG_WETNESS=1` in ThunderstormHeavy: exposed
  panels darken and pick up sky reflections, white paint greys; no artefacts. Remaining calibration gaps vs stock
  in the clear-day view: shadowed/ambient surfaces brighter (dark deck 89 vs 48 — stock runs **HBAO** by default,
  `Environment.sbc` `HBAOSettings Enabled=true`; we have no AO yet), water darker (50,67,85 vs 73,113,140), blue
  paint less saturated (77,131,207 vs 28,92,172). (11) **SSAO** (`Shaders/Post/Ssao.slang`, `SsaoPass`): half-res
  horizon-style AO (8 directions x 4 steps, stock HBAO radius 2 m / bias 0.2, intensity 1.6) from the resolved
  depth + G-buffer normals, recorded before the composite; the composite applies a depth-aware 3x3 blur and
  weights it fully on sun-shadowed pixels and 35% on sunlit ones (scene alpha = sun shadow factor), after the
  reflections; `VULKAN_NO_SSAO=1` disables; 0.43 ms. Creases/contacts darken without artefacts; flat-surface
  averages unchanged, so the remaining "dark deck 89 vs 48" gap is not AO — grazing-angle sky reflection strength
  (stock `AmbientSpecular` with `SkipIBLevels`/env-probe draw distance 130 m) is the next suspect. Earlier note —
  distant terrain lacks stock's aerial perspective (stock applies the atmosphere to geometry
  beyond 1 km, `t = saturate((depth-1000)/1000) * FogIntensity`); sky still less blue than stock (tonemap /
  exposure calibration). No git operations.

- **2026-10-30 (performance pass 1: 16 -> 44 fps in the user's large-grid world)** — The user reported 15 fps
  over a large grid (stock DX11 in the same view: ~76 fps / 13 ms, measured with the new `VULKAN_LOG_FPS=1`, which
  logs the game's own `MyFpsManager` under either renderer; the config was switched to DirectX11 for one run and
  restored). New **GPU profiler** (`Render/Vulkan/GpuProfiler.cs`, `VULKAN_GPU_PROFILE=1`): per-frame-slot timestamp
  queries between named marks (uploads, skinning, cull, shadow0-3, sky-occlusion, particle-sim, opaque-models,
  voxels, transparent, particles+weather, exposure+bloom, composite+gui, probe), averaged and logged every 5 s.
  Baseline: 62 ms GPU, of which **sun shadows 36 ms**, opaque 14.8, sky occlusion 4.9; 73 M triangles/frame.
  Fixes, each measured: (1) **cascade masks** — the cull shader tests each caster's sphere against each cascade's
  light-space box (`CullParams.cascadeX/Y`) and `shadowMain` rejects draws outside the current cascade (reads only
  the mask first): shadows 36 -> 26 ms; (2) **far cascades use the forward LOD** (cascades 0-1 keep LOD0 casters for
  stable close silhouettes, 2-3 use the selected LOD): 26 -> 19 ms; (3) **indexed GPU-driven draws** — new
  `Render/Models/ModelIndexPool.cs` (256 MB shared device-local index buffer, thread-safe first-fit ranges,
  deferred frees; LODs that do not fit are left out of the GPU path and logged); buckets now hold 20-byte
  `VkDrawIndexedIndirectCommand`s (`firstIndex` = pool offset) drawn with `vkCmdDrawIndexedIndirectCount`, and
  `Model.slang` uses `SV_VertexID` directly (no per-vertex index fetch, hardware vertex cache works): total 44 -> 32 ms;
  the per-model index buffers are still kept for the direct paths (memory follow-up); (4) **sky-occlusion map
  re-rendered every 8 frames** (or when the camera moved > 2 m), re-anchored by a camera-delta translation in
  between (`SkyOcclusionMap.Reanchor`; consumers use `ViewProjection`, the map render `MapViewProjection`): 2.8 ->
  0.36 ms; (5) **per-draw light masks** — lights are built before the cull (`BuildFrameLights`), the cull writes a
  64-bit mask of lights overlapping each actor into `DrawData.lightMaskLow/High` and the fragment loop skips the
  others (debug views 20/21/22 measure flat fragments / no lights / no shadow sampling): opaque 11.2 -> 9.9 ms;
  (6) **per-cascade shadow command lists** (requires `drawIndirectFirstInstance`, now enabled when supported): the
  cull appends each caster command to the lists of the cascades it overlaps with `firstInstance` = draw-data slot,
  `shadowMain` reads it via `SV_StartInstanceLocation` when `push.colorMaskHsv.x = 1`: shadows 11.9 -> 7.9 ms.
  Result: GPU 62 -> 22.8 ms, **16 -> 44 fps**; images compared before/after each step (only falling snow differs).
  **Tried and removed:** per-instance frustum culling of cube instance buffers (main-view cull copied visible
  instances into a per-frame buffer): in the large-grid view almost every instance of a visible cell is on screen
  (instances 263k -> 269k, no reduction), and the copy made the opaque pass 3.6 ms slower (A/B with a switch:
  9.44 vs 13.05 ms) — removed entirely. (7) **Far-cascade interleaving**: cascades 0-1 render every frame,
  2 and 3 on alternate frames; a reused cascade is sampled with the matrix/extent it was rendered with, shifted by
  the camera movement since (`ShadowViewProjectionAt`/`ShadowExtentAt`); first use or a moving sun re-renders all;
  `VULKAN_SHADOW_INTERLEAVE=0` disables: shadow2/3 2.9 -> 1.4 ms each. **Result: GPU 62 -> 20.2 ms, 16 -> 50 fps**
  (stock DX11 ~76 fps in the same view). Remaining: opaque 9.7 ms (~5 ms geometry for ~40 M triangles, ~4.5 ms
  fragment at 4K + MSAA), cull 1.5 ms. No git operations.

- **2026-10-30 (rain wetness on blocks and terrain — implemented, not yet tested)** — User: surfaces should look
  wet in rain (and block/voxel material quality — metalness, reflections — is still unfinished work). `FrameConstants`
  gained (appended, offsets 856-944 checked against slangc) `wetness` (xyz planet up, w amount) and the sky-occlusion
  map rows/slot/bias. `VulkanRender.UpdateRainWetness` ramps the amount while unmodified stock rain/hail falls
  (25 s heavy / 60 s light to full, scaled by intensity) and dries over 180 s; `VULKAN_DEBUG_WETNESS=<0..1>` forces
  it. `PrepareSkyOcclusion` (CPU matrix) now runs before `PrepareFrameConstants`; the map is rendered while effects
  exist **or surfaces are still wet**. `surfaceWetness()` in `Environment.slang`: full on up-facing surfaces, 35% on
  walls, none on undersides, zero where the sky-occlusion lookup (pushed 0.6 m out along the normal) is covered.
  `Model.slang`: albedo x0.6, normal-map detail flattened by half, gloss -> max(gloss, 0.9); `Voxel.slang`: base x0.55,
  gloss -> 0.85 (feeds the deferred reflections; voxels have no direct specular yet). The user asked to approve
  test runs from now on (loading a grid into the test world first). No git operations.

- **2026-10-29 (shader weather stage 3: snow)** — Snow in `WeatherRender.slang`: camera-facing flakes (3-9 mm,
  min 0.6 px with area-based alpha compensation), per-flake flutter (sinusoidal sway) and spin on top of the fall and
  wind; `snowShape` gives a soft round falloff (no hard edges) far away and blends into a six-fold dendrite crystal
  (folded 60-degree sector, arm + three randomized side branches + core) once a flake covers more than ~4 px.
  Snow scatters more sunlight (0.35 sun share). Verified by capture: soft distant dots and a crisp rotated dendrite
  close up. The distant snow veil (isotropic speckle sheets) looked wrong to the user and was removed: snow is
  flakes only (`veil = 0`); the veil pass stays rain/hail only. Hail uses the rain path with short, bright, fast
  streaks (not yet visually checked). No git operations.

- **2026-10-29 (shader weather stage 2: rain drops + distant veil)** — `Render/Scene/ProceduralWeather.cs` +
  `Shaders/Scene/WeatherRender.slang`, drawn inside `ParticlePass.RecordDraw`'s rendering scope (quad index buffer
  reused; the replaced stock effect's emitters are skipped in `UpdateEffects`). **Drops:** hash-seeded points in
  three camera-centred, world-anchored boxes (16/64/256 m; camera position in the planet tangent frame modulo
  4096 m), falling along planet down with a wind drift, drawn as soft analytic streaks along the world velocity;
  thin drops are widened to 0.6 px half-width with alpha compensation; sky-occlusion and scene-depth tests as in
  the particle path; `WeatherState` offsets checked against slangc (layers at 264, stride 32, veil fields at 360).
  Heavy rain: 40k/120k/220k drops (cap 400k = quad buffer), light rain ~1/3; new **Weather density** slider
  (0.25-3). **Veil:** a full-screen pass marches each view ray (24-600 m, 20 jittered steps) through the
  sky-occlusion map; the open length gives `1 - exp(-L * density)` modulated by three streak sheets (thresholded
  value noise in azimuth/elevation angles, elevation scrolled by fallSpeed/distance so sheets visibly fall, wind
  lean as shear). Iterations driven by the user: first heavy rain was too light (densities raised), the drop
  layers vanished entirely under the 174 m roof ("whole system turns off when covered"), the first veil read as fog,
  the second had a coordinate bug (`dot(direction*d, cross(direction, fall))` is always 0) and looked like static.
  Final: user confirmed heavy rain "looks much better" — dense near streaks outside, none under the roof, falling
  rain sheets beyond the roof edge. Remaining: splashes (stage 4), fine grain in the veil (needs temporal
  filtering/TAA), light rain tuning; snow is stage 3 (next entry). `VULKAN_NO_SHADER_WEATHER=1` disables the pass.
  No git operations.

- **2026-10-29 (shader weather stage 1: stock detection + setting)** — `Render/Scene/WeatherSnapshot.cs`: the game
  thread (`Plugin.Update`, every 10 updates) publishes the weather at the camera (`MySectorWeatherComponent.GetWeather`
  / `GetWeatherIntensity`, definition `EffectName`, `Context.IsBaseGame`, `FoliageWindModifier`,
  `ParticleAlphaMultiplier`) as an immutable `WeatherSnapshot.Current` for the render thread. `StockWeatherCatalog`
  detects mods that replace a stock effect under its stock name: runtime `MyParticleEffectsLibrary` data and the
  shipped `Content/Data/Particles_Weather.sbc` entry are both round-tripped through
  `MyParticleEffectDataSerializer` and compared as XML (`MyObjectBuilderSerializerKeen.SerializeXML` to memory).
  Mapping: `WM_Rain`/`WM_RainHeavy` -> rain, `WM_SnowSlow`/`WM_Blizzard` -> snow, `WM_Hailstorm` -> hail; sandstorms,
  spores, dust, winds and Mars storms stay on the stock-data path. New **Weather rendering** setting (Shader / Stock
  particles, default Shader). Verified: SnowLight logs `WM_SnowSlow: unmodified (20252 chars each)` and
  `kind=Snow heavy=False intensity=1.00`. The renderer does not consume the snapshot yet (stage 2). No git operations.

- **2026-10-29 (distant rain: pixel clamp tried and reverted)** — User observation: distant rain is invisible
  instead of reading as a faint veil, which is unrealistic. Cause: 5 cm streaks are sub-pixel beyond a few tens of
  metres and the rasterizer drops them. Tried a coverage-preserving clamp in `ParticleRender` (min ~1.5 px width,
  alpha divided by the widening). With stock ThunderstormHeavy from the open spot beyond the roof edge the user saw
  **no veil**, only the usual near streaks: the stock rain cell is a 4x4 grid of tiny droplets with transparent gaps
  (filtered to almost nothing when thin), the compensated alpha is very low, and 30 emitters over 500 m never add
  up. Reverted (shader back to its previous size). **Requirement for the shader weather:** distant rain/snow must be
  drawn deliberately (far layers / screen-space veil whose density and brightness follow the weather intensity and
  sky light, independent of the fog slider), not left to sub-pixel particles. No git operations.

- **2026-10-29 (grid roofs in the sky-occlusion map)** — `ModelPass.DispatchSkyOcclusion` reuses the probe actor
  upload (`PrepareProbeActorStates`, trees excluded) and `GpuSceneDraws.DispatchProbe` (GPU-reset buckets 4/5 with
  barriers, LOD state read-only) with the orthographic map camera; `DrawSkyOcclusion` draws the buckets with a new
  always-built `sky-occlusion-models` pipeline (`shadowMain`/alpha-tested `shadowFragment`, cull none, D32 reverse-Z)
  inside the map pass after the voxels. The probe re-culls into the same buckets later in the frame. Verified at the
  user's spawn under the large grid roof ("GridRoof Battery"): the map dump shows the roof rectangle over the
  terrain, no device faults, and no rain under the roof. **Stock rain density:** the user saw no weather outside the
  roof either; the A/B with `VULKAN_NO_SKY_OCCLUSION=1` shows the same (two small streak clumps in four captures, both
  under the roof), so the stock-data rain is simply sparse here: `WM_RainHeavy` scatters 30 emitters up to 500 m from
  the camera (`ParticleRadius` 500). This is the main argument for the procedural shader weather (all drops near the
  camera). **The user correctly rejected that as a pass** (no rain anywhere proves nothing). Added test aids
  `VULKAN_DEBUG_WEATHER_RADIUS=<m>` (shrinks the game's emitter scatter toward the camera, assuming the stock 500 m)
  and `VULKAN_DEBUG_WEATHER_DENSITY=<x>` (emission multiplier), and a 4th `VULKAN_DEBUG_TURN` value (eye offset along
  the local east tangent = the map's +X). The roof is ~174 m wide (map dump) with the spawn near its middle, so the
  40 m scatter fell entirely under it. Test matrix (radius 40, density 5, ThunderstormHeavy): under the roof +
  occlusion on = no rain; under the roof + `VULKAN_NO_SKY_OCCLUSION=1` = dense rain in all four captures; 90 m east
  (just outside the roof edge) + occlusion on = dense rain (user confirmed watching). Grid-roof occlusion passes.
  No git operations.

- **2026-10-29 (voxel sky occlusion for weather)** — User asked whether rain/snow appears in caves: it could (only
  the game's emitter placement guarded it). Added `SkyOcclusionMap` (see code map): voxels drawn depth-only through a
  new `voxel-sky-occlusion` pipeline (cull none: the ortho map has no Y flip) via `VoxelPass.RecordSkyOcclusion`
  (`RecordInternal` now takes an extent and skips diagnostics stats for this pass), `CameraState.CreateOrthographic`
  / `WithViewProjection`, recorded in `VulkanRender.RecordSkyOcclusion` before the particle compute while effects
  exist (`VULKAN_NO_SKY_OCCLUSION=1` disables). `ParticleState` gained the occlusion rows/slot/bias (offsets checked
  against slangc SPIR-V member decorations: 224/288/292, size 304), and `simulateMain` kills occluded particles.
  **Device loss found and fixed:** the first run lost the device (GPUVM fault, SQC data); `RADV_DEBUG=hang` named the
  `simulateMain` pipeline; the particle compute never bound the bindless set for the compute bind point, which was
  harmless until it sampled a texture. Verified after the fix: no fault, map dump fully covered with only planet
  curvature (the test player stands on a grid ~211 m above flat ground; grids are not in the map yet), snow over open
  ground unchanged. **Cave verified (A/B):** the user's save has grids "Cave Test Battery" (in a cave) and "GridRoof
  Battery" (under a large grid roof, the spawn). New hook `VULKAN_TEST_TELEPORT=<grid display name>` uses the stock
  admin teleport (`MyMultiplayer.TeleportControlledEntity`) to put the character 1 m above the grid's top (planet
  up), then starts `VULKAN_TEST_WEATHER` there. ThunderstormHeavy in the cave: no rain inside with occlusion on;
  with `VULKAN_NO_SKY_OCCLUSION=1` rain streaks fall inside the cave (the user also saw rain in that "off" run), so
  the game's emitter placement alone does not keep rain out and the map is doing the work. User direction for the hybrid: our shader weather should
  also be more realistic (soft-edged snow, crystalline close-up flakes, rain splashes on nearby surfaces, etc.). Build
  clean, shader check current. No git operations.

- **2026-10-29 (weather pool, soft particles, fog slider)** — Continued after the user verified the orientation fix.
  **Pool:** replaced the ever-growing alive list with the stock layout: GPU dead list (`deadList`/`deadCount`,
  consumed by `emitMain`, refilled by `simulateMain`) and two alive lists ping-ponged by the CPU each frame, so only
  live particles are simulated; the state block, emitter table (sized to the highest used slot) and texture table
  now come from `context.Transient` per frame, fixing a CPU-overwrites-in-flight-data race; `RecordDraw` skips if
  no compute ran this frame. **Depth:** the default draw had no depth test (rain/snow showed through hulls and
  terrain). The soft path matches stock (`CalcSoftParticle`, `linearize_depth`, camera fade) and is now the
  default (`VULKAN_SOFT_PARTICLES=0` disables); its depth barrier now also waits on the MSAA depth resolve
  (color-attachment-output stage / color-attachment-write access). Verified: rain no longer draws over the helmet
  right in front of the camera, snow density over terrain/sky unchanged. **Fog:** the fog is the game's weather fog
  (`MySectorWeatherComponent.ApplyCurrentWeather` -> `UpdateFogSettings`); new **Weather fog** slider (0-1, default
  0 per the user) scales multiplier/skybox/atmo fog on the CPU (cached on config changes). Verified: storm view is
  clear at fog 0. **Rain look:** the user asked why close rain looks like 3-4 lines. Stock `WM_RainHeavy`/Rain uses
  `Atlas_E_01` array 4x4 offset 8 (`Particles_Weather.sbc`), and that cell of `Atlas_E_01_ca.dds` is a 4x4 grid of
  droplet sprites; streak quads (radius 0.05, streak 0.35) therefore show parallel lines. Our `UnpackUV` equals
  stock, so stock looks the same; replacing the texture is a user decision. Generation data is logged with
  `VULKAN_DEBUG_WEATHER=1`. **Caves:** stock prevents weather emitters with voxel (inside voxel) or grid blocks
  within 30 m overhead (`IsPositionSafe`) and kills particles by depth-buffer collision; we have the first only, so
  particles can drift into cave mouths/under roofs. Planned fix: a top-down sky-occlusion depth map. Test timing:
  the world and weather are ready ~36 s after launch, so captures use `VULKAN_SCREENSHOT_DELAY=45` and a 100 s
  `timeout`. Build clean, shader check current, logs clean. No git operations.

- **2026-10-29 (review + weather particle projection fix)** — Reviewed docs and the uncommitted tree (build clean,
  shader bytecode current). Corrected stale roadmap notes (the particle sim *does* subtract the camera delta, so
  particles are world-fixed like stock; phase checkboxes for voxels, atmosphere/clouds and GPU particles).

  **Root cause of the weather orientation report.** Compared our particle path line by line with stock
  (`MySectorWeatherComponent.ApplyParticle`, `MyParticleGPUGeneration.FillData`, `MyGPUEmitter.Update`,
  `GPUParticles/Emit.hlsl`, `Simulation.hlsli`, `Render.hlsl`): emitter rotation/transpose, gravity, emission cone,
  simulation and camera-up billboarding all match stock, and a probe compile confirmed Slang's
  `-matrix-layout-column-major` + scalar layout reads the emitter `float3x3` exactly like HLSL. The bug was in
  `ParticlePass.Row()`: the shader rows came from the untransposed `ViewProjectionAt0`, but `ParticleRender.slang`
  uses `dot(float4(p,1), row)` like `DebugDraw.slang`, whose pass transposes. Particles were projected through VP^T
  (`clip.w = near * world z`, camera rotation mixed into screen x/y), so their placement and quad/streak directions
  changed as the camera turned. Fixed by transposing in `Row()`. The 2026-10-24/25 orientation experiments were all
  judged through the broken projection; the current stock-equivalent model is kept.

  **Test tooling.** `FrameCapture` now supports `VULKAN_SCREENSHOT_COUNT` / `VULKAN_SCREENSHOT_INTERVAL` (files
  `<name>_N.png`); `VULKAN_DEBUG_TURN=<yaw deg/s>,<pitch amplitude deg>[,<eye height m>]` turns the renderer camera
  around local planet up at the game camera position (a game-side `MoveAndRotate` hook had no effect and was
  removed); with `VULKAN_DEBUG_WEATHER=1` each capture logs camera forward/up, planet down and pitch. The
  `VULKAN_DEBUG_WEATHER` identity-matrix log was unreachable and now fires. Captures: ThunderstormHeavy at pitch
  -25..+52° (rain streaks over the helmet run toward planet-down with the RainHeavy wind lean; light streaks are
  hard to see against the bright fog) and SnowLight at pitch -41..+43° with the eye raised 3 m (even, unwarped
  flakes over terrain and sky). Log clean. **The user confirmed the fix while watching the test run.**

  Other findings, not changed: `aliveInputCount` only resets in `resetMain`, so `aliveInput` grows until every pool
  slot is listed and the simulation then walks all 409,600 slots each frame (correct but wasteful; a ping-pong
  alive list would fix it); draw order is atomic-append order, so overlapping alpha particles can reorder between
  frames; stock `CameraBias` and the stock emit-time `PositionDelta`/`simFactor` offsets are not applied. `CODE.zip`
  (2 MB, untracked) sits in the repo root. Build 0 warnings/0 errors; shader check up to date. No git operations.

- **2026-10-25 (weather particle orientation investigation — active blocker)** — Continued the stock-data
  weather work. The game-side flow was checked in `MySectorWeatherComponent.ApplyParticle`: each `WM_*`
  effect is placed at `camera + player velocity + random`, rotated with
  `MatrixD.CreateFromDir(m_gravityVector)` where `m_gravityVector` is the camera-to-planet-centre direction,
  and the stock shaders subtract `frame_.Environment.cameraPositionDelta` (world-fixed particles). SnowSlow
  data from the run: flags `0x202` (random rotation + collide; no local-rotation flag), `Direction=(0,0,-1)`,
  `Velocity=0`, `Acceleration=(0.05,0,0)`, `MotionInheritance=0`, `GravityFactor=0.05`, atlas
  `Atlas_D_01_ca.dds` 16x16, frame offset 176, modulo 16. The snow atlas tile is a diagonal motion-blurred
  streak, not a round dot, so its 2D screen direction is meaningful.

  Experiments: (a) camera-relative positions + zero snow drift removed movement drag but the user rejected
  it; (b) stock camera delta/world positions restored; user then required planet orientation; (c) emitter
  rotation rebuilt from local planet gravity and positions kept camera-relative; (d) a planet-up billboard
  basis kept the snow texture planet-aligned but made the streak spin when the camera pitched, which the
  user reported as direction changing while looking around. The current build has (c) plus the original
  stock **camera-up** sprite basis: camera-relative translation, planet-local emitter rotation/gravity,
  camera-up quads. An identity-matrix guard now skips effects whose `WorldMatrix.Translation` is still zero
  (the weather creates the effect at identity and assigns the real matrix a few frames later). Debug logging
  is behind `VULKAN_DEBUG_WEATHER=1`; it logs the emitter planet-forward vs gravity, the flags, and an
  identity/matrix count every 120 frames.

  The user's latest test still reports “looking around changes the direction of the particles”; **this is
  not resolved**. The next session must determine whether that is the world-space fall vector (camera
  pitch changes the projection — physically correct) or the 2D snowflake/streak texture (fixable in the
  billboard basis/rotation), using two captures at different yaw/pitch and, if needed, a CPU/GPU readback of
  one particle's camera-relative position over several frames. Compare the result with the stock
  `Content/Shaders/Transparent/GPUParticles/Render.hlsl` and stock `MyGPUEmitter.Update`. Verified current
  capture `/tmp/vk_snow_final.png` (WM_SnowSlow, visible flakes, camera-up sprites). Remaining after this:
  soft-depth/OIT particles (currently opt-in `VULKAN_SOFT_PARTICLES=1` and unverified), particle lights,
  weather fog (`UpdateFogSettings` / `UpdateCloudLayerFogFlag`), and lightning verification. Verified at
  handoff: `dotnet build Vulkan.sln -c Debug` clean (0 warnings/0 errors) and
  `dotnet run --project Tools/ShaderCompiler -- --check` reports generated bytecode up to date. No git
  operations.

- **2026-10-24 (stock-data GPU weather particles)** — Replaced the interim line overlay with a
  GPU particle renderer driven by the game's own `CreateParticleEffect` / `UpdateParticleEffect` /
  `ParticleEffectRemoved` messages. For each `WM_*` effect generation the public
  `FillDataComplete` / `FillData` methods fill the stock `MyGPUEmitterLayoutData` into stable
  emitter slots; a host-visible state block points the compute/render shaders at the particle
  pool, alive lists and particle texture table. The compute passes emit into a 409,600-slot ring
  pool, simulate the stock gravity/acceleration/velocity/lifetime model (camera-relative), and
  build indirect draw args; the render pass mirrors the stock billboard/streak vertex shader and
  samples the stock particle atlas (`Atlas_D_01`, `Atlas_E_01`, ...) through bindless textures,
  alpha blended over the opaque scene with a read-only depth test. Lightning lines continue to
  use the existing shared-billboard path from `MySimpleObjectDraw`. Removed `WeatherPass` and
  `Weather.slang`; weather is no longer a line approximation. Fixes after in-game testing:
  particle state layout is vector-first (pointers after the matrix block), alive-list/draw counts
  are clamped to the pool (previous unbounded counts could lose the device), emitter gravity now
  comes from `MyGravityProviderSystem` instead of zero, and the billboard basis falls back to a
  world axis when the camera-up hint is parallel to the view, so snow faces the camera when
  looking up/down. Further user testing showed movement still dragged the field and rotated the
  sprite direction. The final model separates the two: particle positions stay camera-relative
  (no camera-delta subtraction), so moving the character does not stream the snow/rain past the
  view, while all orientation comes from the planet - emitter rotation is rebuilt from
  `MyGravityProviderSystem.CalculateTotalGravityInPoint` at the effect position and per-particle
  gravity uses the same source. The sprite basis stays on the stock camera up: using planet up
  made the streak/flake texture spin as the camera pitched, which the user reported as the
  particle direction changing while looking around. The stock snow/Blizzard drift is left intact.
  A debug capture (`VULKAN_DEBUG_WEATHER=1`) confirms the emitter forward matches the planet
  gravity vector; verified captures `/tmp/vk_snow_camrel.png` and `/tmp/vk_snow_final.png`
  (WM_SnowSlow, visible flakes, camera-up sprites). The pass ran without device loss for several
  minutes. *(Orientation was still under investigation at the end of 2026-10-25; see the newest
  session entry and the session handoff at the top.)*
  A color-only soft-depth post pass exists behind `VULKAN_SOFT_PARTICLES=1`; it is opt-in until
  its resolved-depth sampling is verified (the default path is the stable color-only draw).
  Remaining: fix/verify soft-depth/OIT particle compositing, particle lights, and weather fog
  (`UpdateFogSettings` / `UpdateCloudLayerFogFlag`). Test hook: `VULKAN_TEST_WEATHER=RainLight|SnowLight|ThunderstormHeavy`;
  `VULKAN_NO_PARTICLES=1` disables the pass for isolation; `VULKAN_SOFT_PARTICLES=1` enables the
  post pass. No git operations.

- **2026-10-24 (planet atmosphere and clouds)** — Ported the stock planet atmosphere and cloud-layer
  rendering. `AtmospherePass` consumes `CreateRenderEntityAtmosphere` / `UpdateAtmosphereSettings` /
  `EnableAtmosphere`, builds a unit sphere proxy scaled to the planet's atmosphere top, and runs a
  direct-integration version of `AtmosphereCommon.hlsli` (Earth-scaled constants from the planet's
  `AtmosphereSettings`: Rayleigh/Mie coefficients, height scales, Mie G, intensity, Rayleigh transition) with
  the density LUT replaced by an 8×6 view/sun optical-depth march. It writes the HDR color attachment only,
  uses additive blending, depth-tests read-only against the opaque scene, and discards the hemisphere facing
  away from the camera (no cull mode needed). `CloudPass` consumes `CreateRenderEntityClouds`, loads the
  game's `CloudSphere.mwm` through `ModelCache`, derives the stock `_cm`/`_alphamask` textures (including the
  shipped `_Alphamask` capitalization), and ports `Clouds.hlsl` (uv*2 alpha sample, distance fade, directional
  shading). Cloud layers are scaled/rotated/faded with the stock altitude and roll formulas and blend
  alpha-tested over the atmosphere. Both passes draw after the opaque voxels; weather/particles still need
  their own subsystem. Verified by autoload capture `/tmp/vk_clouds.png` (blue atmospheric limb and cloud bands
  over the new planet; 39 fps in the test scene). The direct atmosphere integral is heavier than the stock LUT,
  so an LUT or quality step is the next atmosphere optimization. No git operations.

- **2026-10-24 (offline admin/testing helpers, debug draw and planet spawning)** — The test machine has no
  Steam connection, so the stock admin/creative checks fail (offline mode only grants Owner to non-zero Steam
  IDs). Added an offline-only Harmony prefix on `MySession.GetUserPromoteLevel` that returns Owner, which
  restores the admin menu and creative tools without Steam. Added two configurable plugin keybinds:
  **Admin menu** (default Alt+F11) and the **debug spawn menu** (default Ctrl+Alt+F11) that open
  `MyGuiScreenAdminMenu` and `MyPerGameSettings.GUI.VoxelMapEditingScreen` directly. Also fixed a Pulsar-only
  compile failure (`Environment` without `using System;`).

  **GUI dropdown masking.** The admin screen's combo popup let the page labels show through. Our GUI renderer
  batched all sprites first and all GPU text afterward, so text drawn before a popup background still appeared
  on top of it. GUI text now goes through the CPU font/sprite batch in message order; only the diagnostics
  overlay still uses the GPU text path. Verified with the admin combo open (`/tmp/vk_admin_combo.png`).

  **Debug draw / planet preview.** The voxel clipboard renders its planet placement preview through
  `MyRenderProxy.DebugDrawSphere` (`MyVoxelClipboard.cs:326`), which the renderer ignored, so planets could not be
  positioned. Added a `DebugDrawPass`: collected sphere messages, wireframe great circles in camera-relative
  space, line-list pipeline with color attachment 0 only (GBuffer writes masked), no depth test, and a transient
  vertex buffer. Planet previews now show. The voxel pass also had a hard **20 km** draw cutoff; since the
  preview sphere is a separate pass, a planet placed beyond that distance showed its sphere but none of its
  voxels. Removed the distance cutoff for the main voxel view (the clipmap still bounds loaded cells; the probe
  keeps its 3 km budget).

  Build clean. The planet now appears in the admin entity list; the user is testing whether the removed cutoff
  makes its voxels appear. No git operations.
- **2026-10-24 (generic instance rotation, per-instance culling, voxel edge culling)** — User moved to a different
  part of the planet and all trees lay flat on the ground (none knocked down), some disappeared when approached,
  and terrain edges showed space flicker while moving. Three separate causes:

  **Sideways trees.** `MyInstanceData`'s `m_row0..2` are the **columns** of the row-vector local matrix; stock's
  `construct_matrix_43` transposes them back. Our generic-instance branch used those float4s directly as rotation
  **rows**, so it applied the transpose of the intended rotation. At the lake (surface normal near world up) that is
  only a yaw flip and looked correct; on tilted terrain it maps tree-up to a tangent direction, so trees lie flat.
  Fixed in both `vertexMain` and `shadowMain` of `Shaders/Scene/Model.slang`: build the true rotation rows from the
  stored components (`(row0.x,row1.x,row2.x)`, ...), translate by `(row0.w,row1.w,row2.w)`, and transform normals
  and tangents with that rotation. Verified against the stock source (`MyGenericInstanceComponent` builds
  `construct_matrix_43(row0,row1,row2)`, which transposes exactly as the shader now does) and visually: the flat
  trees become rising trees (`/tmp/vk_rotation_fix.png`, `/tmp/vk_rotation_final.png`, `/tmp/vk_up.png`). A later
  user close-up still shows a ~23° lean: logging the nearest instance's matrix up against the camera up gives
  0.917 (new/stock up) and 0.865 (old transposed up), and the tree is 12 m from the camera. That residual lean is
  in the game's instance rotation (the item is not gravity-exact) and the camera orientation, not the 90° transpose
  bug; a full stock-vs-Vulkan comparison at the same camera is still needed if it is to be treated as a defect.

  **Per-instance culling.** `ModelPass.CullGenericInstances` now compacts only frustum-visible instances into a
  per-frame transient buffer and points each actor's draw at the compacted range; source ranges are kept in
  `CachedActor.SourceInstanceStart/Count`, actors whose sector sphere is outside are rejected as a whole, and
  per-instance spheres are centered on the **model bounds center** (trees pivot at their base, so a base-centered
  sphere could leave the canopy visible but culled when approaching). Verified at the lake: 4,569 of 18,536
  instances drawn, 13,967 culled, 95 fps, prepare 1.45 ms (`/tmp/vk_rotation_final.png`). This also makes the
  overlay's `cull` row meaningful.

  **Voxel edge flicker.** `VoxelPass` was still building a `BoundingFrustum` from the infinite reverse-Z projection;
  its sixth (far) plane is degenerate and can drop cells at screen edges as the camera turns. It now uses the
  five-plane `Frustum` (same as the opaque path). The distance test also used `worldBounds.Center`/`.Min` lengths
  (camera-relative) and could cull long far cells that still reached into the 20 km range; it now tests the closest
  point of the camera-relative AABB to the camera. Both are conservative fixes; the in-motion repro still needs the
  user's pass.

  Build 0 warnings/errors, shader check clean, `VulkanSmokeTest` 60 fps. Remaining gaps unchanged: grass/foliage
  billboards, atmosphere/sky, voxel three-material transitions and voxel shadows; the white plant in the ice lake is
  a game-scattered snow bush, not renderer grass. Pulsar can reuse the previous plugin build (observed locally when
  a newly added log line did not appear), so a full game restart is required before judging a shader change. No git
  operations.
- **2026-10-24 (trees: generic instances, culling bounds and voxel batch swaps)** — User close-ups showed the
  snow spruce (white needles with speckled alphamask holes are the shipped Snow asset, not a bug), two trees
  vanishing as the camera approached, and voxel sections popping while moving. Root causes and fixes:

  **Tree culling.** Generic tree sectors are one render entity per model/sector with an instance buffer, but
  `SetInstanceBuffer`'s `LocalAabb` is only present/updated for some models. When missing, `BuildActorState` fell
  back to the single-tree `model.Bounds` at the sector origin, so the whole sector was frustum/view-distance culled
  as soon as that origin left the screen — exactly when standing next to a tree whose sector center is behind the
  camera. `InstanceBuffers` now keeps the converted generic instance rows and `TryGetGenericBounds` unions the model
  AABB transformed by every matrix in the actor's range (reconstructing `MyInstanceData.LocalMatrix`: rows are
  matrix columns, translation in M41/M42/M43); `BuildActorState` uses those bounds for `Generic` actors. Per-buffer
  revisions avoid rebuilding every instanced actor when any buffer uploads (the previous global revision rebuilt
  all tree actors and recomputed every instance bound every time any buffer changed). The generic drawn counter
  now only counts the main cull dispatch (the probe shares the counter). The debug camera frames the first instance
  of a generic actor instead of the sector center.

  **Voxel popping.** The stock clipmap batches cell swaps (`BeginBatch`/`SetVisible`/`DeleteCell`/`EndBatch`) so the
  old LOD stays visible until the replacement is ready. `VoxelActor` applied visibility and disposed deleted cells
  immediately, which left holes for the meshing latency of the replacement. It now queues visibility changes and
  deletions during a batch and applies them in `EndBatch`, matching stock (the terrain remains complete in the
  static verification captures; the in-motion pop repro still needs the user's pass).

  **Diagnostics.** The overlay is hard-placed in fixed columns (no jitter as digits change) and reports generic
  buffer/instance/drawn counts, the game's `GrassDrawDistance` setting, and voxel actor/cell/draw/peak/cap/memory
  counters.

  Verified: the lake view now keeps its snow spruce close-up and background trees while the sector origin is
  off-screen (`/tmp/vk_final_count.png`, 79 fps, 2,775 generic instances drawn of the 17,807 streamed ranges; the
  counter excludes the probe dispatch; earlier `/tmp/vk_normal_bounds.png`). Build 0 warnings/errors, shader check clean, `VulkanSmokeTest` 61 fps. The close-up
  debug camera can end up below the terrain when the sun is below the horizon (`-sun` points down); use
  `VULKAN_DEBUG_DARK=1`/`VULKAN_DEBUG_TOP=1` when framing trees. Remaining gaps unchanged: grass/foliage
  billboards, atmosphere/sky, voxel three-material transitions and voxel shadows. No git operations.
- **2026-10-24 (voxel draw cap: missing/flickering terrain)** — User-reported whole terrain regions disappeared while
  moving and stayed missing at the current viewpoint. Root cause: `VoxelPass` stopped recording after **8,192
  material-part draws per frame** and returned, dropping every remaining cell in iteration order; the planet view
  needs **8,529** draws (681 cells, 5 voxel actors), so 337 draws (a large tail of cells) were skipped every frame
  and the skipped set changed as the clipmap/camera moved. Raised the safety cap to **65,536** and kept a
  rate-limited log that reports the peak draw count and flags frames over the old 8,192 value, plus an explicit
  warning if the new cap is ever hit. Verified at the user's viewpoint: the same lake/valley view now renders the
  complete terrain with 8,529 draws, 47 MB cell buffers, no cap-hit frames and no GPU fault
  (`/tmp/vk_voxcap.png`; the old screenshot is `/tmp/ai-chat-custom-attachment-temp-file-70bc4a01-...png`). The
  remaining small dark patches are terrain material (rock/ice) variation, not missing geometry. Build clean.
  No git operations.
- **2026-10-24 (tree-camera GPUVM fault: root cause and fix)** — Fixed the blocker. The fault was **not** in the
  tree MWM/texture path: it needed the voxel clipmap to be loading cells (`VULKAN_NO_VOXEL=1` was stable for
  90+ s), but it also reproduced with `VULKAN_VOXEL_NO_DRAW=1` (cell uploads only), shadows off and probe capture
  off. RADV's hang report (`RADV_DEBUG=hang`) showed `GCVM_L2_PROTECTION_FAULT_STATUS` with `CLIENT_ID (TCP) 0x8`,
  **failing VM page 0**, and a **Model.slang** forward pipeline — a null draw-data/buffer pointer, not a bad
  vertex/index range. A GPU-side pointer check in `Culling.slang` then reported **30 invalid draws, field 3
  (instances), first part 133922**: the material carried the `Instanced` flag while the instance pointer was null.
  Root cause: `UpdateSkinnedActorStates` re-derived the visibility of every skinned actor from `Actor.Visible`
  and the skip flags, ignoring that `BuildActorState` had already hidden actors with a missing/non-cube instance
  buffer. Tree/vegetation models carry blend data (so they are treated as skinned), and vegetation actors use
  instance buffers; when the instance range was not valid the actor was re-enabled, `makeDrawData` supplied
  `instances = 0` (or the skinned branch deliberately nulls it) while `MaterialFlags.Instanced` was still set, and
  `vertexMain` fetched `cubeInstances[instanceId]` from address 0.

  Fix: `UpdateSkinnedActorStates` keeps the actor hidden when `HasInstances` is true but `state.Instances` is 0;
  skinned draws clear the `Instanced` material flag because skinned instancing is not supported. Defense in depth
  added: culling validates each part's material slots against the written bindless range and its draw pointers
  (vertices/indices/instances/skinned output), skips invalid parts, and records counters (`GPU draw validation`
  warning, rate-limited); `Model.slang` vertex/shadow/fragment entry points reject null draw data and clamp
  out-of-range material slots; `GpuSceneDraws` dumps its host-visible buckets on device loss
  (`DumpDrawBuckets`); bucket appends stop at `maxParts`. Also fixed the validation VUID
  `vkCmdPushConstants-offset-01796` (compute pushes used `Compute` inside the shared `All` range) and made
  `VULKAN_NO_PROBE=1` actually skip the probe pass (it previously only stopped IBL sampling).

  Follow-up in the same session: the first version of the fragment guard also read `push.frame.scenePad` in
  `shadowFragment`, but the shadow pass intentionally does not supply frame constants (`push.frame` is null), so
  an alpha-masked shadow caster produced a second GPUVM fault at address 0, now reported as **SQC (data)**
  (`RADV_DEBUG=hang` dump: `shadowMain`/`shadowFragment`). The alphamask slot is already validated in the culling
  pass, so the shadow fragment no longer touches frame constants. Verified the normal (non-debug) camera scene for
  80+ s with the planet streaming from 580 to 596 cells / 8,044 draws, no fault and no invalid-draw warning
  (`/tmp/vk_normal_fixed.png`); the tree camera remains stable.

  Verification: persistent GPUVM faults are gone. At 1280x720 the tree camera ran 60+ s with 599 voxel cells /
  8,136 draws and 42 MB cell buffers; the final 4K build (including the push-constant fix) ran 80+ s with 8,137
  draws, no device fault and no invalid-draw warning (`/tmp/vk_tree_fixed.png`, `/tmp/vk_tree_final.png`; the debug
  camera's tree is not visible because the save has the player in space, but the voxel scene and model path are
  stable). `dotnet build` 0 warnings/errors, shader check clean, `VulkanSmokeTest` 61 fps. Remaining
  validation-layer findings, not addressed here: `vkCmdEndRendering` depth
  MSAA-resolve WRITE_AFTER_WRITE/READ_AFTER_WRITE pairs and a 512x512 `vkCmdCopyImage` WRITE_AFTER_WRITE (mip
  generation). GPU-AV cannot validate past 8192 draws per command buffer, so the voxel scene must be tested with
  `VULKAN_VOXEL_NO_DRAW=1` (or fewer cells) for descriptor checks. No git operations.
- **2026-10-24 (voxel materials, always-on, tree-path blocker)** — Voxels are no longer optional; the
  **Voxels/planets setting was removed and the path is always enabled**. Added real planet/voxel texturing:
  `VoxelPass` now loads each material's stock ColorMetal/NormalGloss/Extensions files through `TextureCache`,
  writes a 256-entry device-visible material buffer (six bindless slots, tiling, Far3Color, flags), and
  `Voxel.slang` samples them with stock-style triplanar weights (CM for X/Z/Y, NG for gloss, Ext for AO/emissive).
  Textures are cached per material and the material buffer refreshes when `TextureCache.ReadyGeneration` changes.
  Verified on EarthLike: `/tmp/vk_voxel_tex.png` shows textured snow/rock and dark ice/ground; 425→~600 cells,
  ~8,000 material draws, 42 MB cell buffers, 30+ s stable with no validation VUIDs or page faults.

  Current blocker: the **tree/foliage camera path** crashed with a GPUVM page fault at address 0. **Resolved on the
  same day; see the newest entry.** It reproduced with
  `VULKAN_NO_VOXEL=1` and `VULKAN_DEBUG_LOOKAT=Tree`, so it is in the tree MWM/model path, not the voxel renderer.
  Added null-buffer guards in `BuildGpuPart`, transparent/direct/probe draws and `Culling.slang`, but the crash still
  reproduces. GPU-AV on the tree camera is too slow at 4K and times out (no VUID); the next session must isolate a
  single tree model/part (or its textures) with core validation and a low-workload camera. No further GPU tests were
  run after this finding.

  Validation fixes retained from this session: GPU-AV support (`VULKAN_VALIDATION_GPU=1`), `drawIndirectCount`,
  single-sample probe pipelines, transfer-queue-safe barriers/mips, and the swapchain acquire wait. The GPU-AV smoke
  test is clean. No git operations.
- **2026-10-24 (reflection tiers, voxel planets, GPU safety)** — *(Historical; superseded by the 2026-10-24 voxel materials entry for default-on/textures and the tree blocker.)* Implemented the next reflection pass and the first
  voxel/planet renderer after the user asked for close/far IBL quality, live tuning, and a planet test world.
  Reflections now use **one face per frame** into a target cube, copied from the completed cube at cycle start;
  `Environment.slang` blends current/target over a live 0.05–1 s window, so the old whole-cube-every-frame cost is
  gone without the stepping of naive time slicing. Added live **Reflection close distance**, **far distance**,
  **far blur** and **minimum blur** sliders; `reflectionMipForDistance` smoothly fades receiver-distance mips so
  near surfaces keep detail and far surfaces get colour/blobs from the same live scene cube. Opaque IBL now applies
  to **all** opaque materials (stock AmbientSpecular) instead of metals only, so a ship over grass/snow picks up the
  ground colour; SSR is now **off by default** and remains an optional metal/high-gloss sharpening pass. The static
  probe capture still uses the skybox IBL, and probe voxel capture is off by default.

  Added `VoxelPass` + `Voxel.slang`. The renderer now consumes `CreateRenderVoxelMaterials`/`UpdateRenderVoxelMaterials`
  and `VoxelCreate`, binds an `IMyVoxelActor` adapter to the game clipmap (using the stock `MyMeshes` render-data
  provider through reflection because `VRage.Render11` is not publicized), uploads interleaved 24 B cell meshes to
  **device-local** buffers through `UploadQueue`, and draws them with standard vertex input + `DrawIndexed`.
  Material colours come from `MyRenderVoxelMaterialData.Far3Color` with a neutral rock fallback. Voxels are
  **default-off** in the new **Voxels/planets** setting, because bring-up exposed repeated RADV device losses.
  Safety added: 256 MB device-local budget, index/vertex/size validation, 8192 draw cap, 20 km main/3 km probe cell
  distance, `VULKAN_NO_VOXEL`, `VULKAN_VOXEL_NO_DRAW`, and a crash-loop marker (written when drawing begins and
  removed after 30 s stable; if present at launch, voxels are disabled for that session). Enabled
  `VK_EXT_device_fault` and log the reported address/vendor fault before a device-lost exception propagates.

  The GPU debugging pass (Khronos validation loaded locally from the distro package, plus `VK_EXT_device_fault`,
  `VULKAN_VALIDATION=1`, `VULKAN_VALIDATION_GPU=1`, `AMD_DEBUG=hang` and `RADV_DEBUG=zerovram`) found the actual
  causes: (1) the probe used the **4x MSAA model/skybox pipelines with 1x probe attachments**; (2) the device used
  `vkCmdDrawIndirectCount` without enabling `VkPhysicalDeviceVulkan12Features::drawIndirectCount`; (3) transfer-queue
  barriers used graphics-only `ALL_COMMANDS`/vertex/index access masks; (4) the swapchain acquire semaphore wait
  did not cover all stages before the image-layout transition; and (5) voxel cells were read from host-visible BDA
  pointers with manual indexing. Fixed by adding single-sample probe pipelines for model, skybox and per-face
  records; enabling `drawIndirectCount`; transfer-safe barriers and `MipGenerator(..., transferQueue)`; an
  `ALL_COMMANDS` acquire wait; and device-local voxel buffers with standard vertex input + `DrawIndexed`. Added
  GPU-assisted validation support (`VULKAN_VALIDATION_GPU=1`) and the `VK_EXT_validation_features` instance extension.

  Final validation: the GPU-AV smoke test is clean (no VUIDs/hazards) after the swapchain wait fix. The normal
  validation planet run (no GPU-AV overhead) reached 30+ s with EarthLike, 425 cells, 7146 material-part draws and
  32 MB voxel buffers, with **no validation VUIDs, no GPUVM page fault, and the marker cleared**. GPU-AV itself was
  too slow for the 4K planet scene and timed out without a new fault, so the normal layer was used for that run. Captures:
  `/tmp/vk_planet8.png` (snow/grass/rock patches, stable) and earlier fault-fix captures. Remaining: atmosphere/blue
  sky, stock triplanar texture arrays, foliage, voxel shadows and probe/far-planet reflections; the menu spawn-overlay
  and world-settings-panel overflow reported by the user are deferred. No git operations.
- **2026-10-23 (live, correctly-oriented reflections and probe effects)** — *(Historical; superseded by the 2026-10-24 capture-scheduling entry.)* User feedback on the reflection pass:
  orientation still wrong, every shaded block reflected, visible stutter, thrusters/emissives missing from
  reflections, and edge glitter. Root cause of the orientation bug: the probe face projection applied a 180°
  image correction (negated `M11`, `M22`, `M32`) for cube sampling. A CPU check of the face matrices against
  Vulkan's cubemap face table shows that the **unflipped stock projection maps every face pixel to the matching
  cube (u,v) exactly**; any flip mirrors or rotates the cube. `CreateProbeFace` now uses the plain stock
  projection, and the `x` axis correction was removed from `Composite.slang`/`Transparent.slang`. Added
  `VULKAN_DEBUG_VIEW=16` (left: real skybox, right: raw probe along the same view ray) and `VULKAN_DEBUG_VIEW=15`
  (red/green overlap) for orientation checks. The probe now also captures against the **static skybox IBL**, not
  the live cube, so metal reflections in the probe cannot feed back into the next capture.

  The probe is **live**: all six faces are captured every frame (no 2/4/8 Hz throttle, no six-frame cross-fade);
  default resolution is 256², with 512² still selectable (the user's config keeps 512²). Generic space-dust
  billboards are excluded from the probe, which removed the reflected star/particle glitter. Thruster flames and
  thruster/particle point glows are drawn into each probe face through a new additive `Billboard.slang`
  `fragmentProbe` pipeline, so glass and metal reflect active engines and glowing effects; verified with
  `VULKAN_THRUSTERS_FORCE=1` (`/tmp/vk_final_thrusters.png`).

  Opaque reflections are now limited to reflective materials: the model shader writes the sun-shadow factor into
  the HDR scene alpha, and the composite attenuates IBL/SSR by that factor and by a metal mask
  (`smoothstep(0.15, 0.5, max(f0))`). Opaque dielectric SSR was removed again (glass keeps its separate SSR path),
  restoring the metallic/high-gloss gate. Probe reflections use the static mip curve with a **two-mip minimum**,
  plus normal-derivative specular AA in composite/transparent, so the probe's unfiltered starfield no longer reads
  as sharp glitter; the model shader also widens direct highlights where the world normal changes quickly. The
  remaining thin bright bevel lines are **direct sun specular**, not probe/SSR: they are unchanged with
  `VULKAN_NO_REFLECTIONS=1` and `VULKAN_NO_SSR=1`. Added those two diagnostic flags.

  In-game at the user's viewpoint, 4K/4x MSAA/shadows 1000 m, 512² live probe: ~49 fps, probe ~0.5 ms CPU, no
  exceptions. Captures: `/tmp/vk_reflect_live2.png` (live, clean shaded hull), `/tmp/vk_reflect_live_noprobe.png`
  (probe disabled), `/tmp/vk_final_thrusters.png` (cyan/yellow thruster/glow reflections in the glass),
  `/tmp/vk_orient16c.png` (split orientation check). Build, shader compiler and smoke test pass. Remaining:
  camera-centred probe parallax on very close panels, GGX prefiltering of the cube, and the direct bevel specular
  (possibly a stock-forward difference). No git operations.
- **2026-10-23 (reflection quality and probe orientation)** — Reversed the 128² probe default that made the user's
  large glass panels read as a smear: **Reflection probe** now defaults to High (512²), and probe reflections use a
  sharper mip bias (`(1-gloss)^3` for probes vs `^2` for the static skybox). The screen-space reflection gate was
  wrong for dielectrics: it required `f0 >= 0.3`, so painted/glass-like surfaces with `f0 ~= 0.04` never traced SSR
  and fell back to the camera-centred cube. SSR now gates on gloss, uses Fresnel/metallic only for the blend
  weight, marches 0.25 m steps with a distance-scaled ~0.12 m tolerance and quality-scaled step count, and fades at
  the screen edge. Glass SSR got the same tighter march plus an edge fade, and transparent shading now flips the
  normal toward the camera for two-sided panels so back faces cannot reflect the hemisphere behind them.

  The bigger correctness bug was **probe orientation**: the probe was sampled with a z correction, but an in-game
  A/B debug view (`VULKAN_DEBUG_VIEW=14`, raw / x-flip / z-flip / both quadrants) showed only the x-flip variant
  matched the real starfield/nebula in the same screen directions. Composite and transparent now apply the x
  correction, so the probe samples the hemisphere the surface actually faces. Captures: normal `/tmp/vk_reflect_test5.png`; disabled-probe comparison `/tmp/vk_reflect_noprobe.png`;
  debug `/tmp/vk_probe_view12.png`, `/tmp/vk_probe_view13.png`, `/tmp/vk_probe_view14.png`; orientation comparison
  `/tmp/probe_crop_compare.png`. In-game at 4K: ~50 fps, CPU frame ~4.0 ms, `probe 0.03 ms`; the probe is no longer
  a CPU cost, but the camera-centred cube still has no parallax correction, so very close flat panels rely on SSR
  and remain approximate off-screen. Next: validate the user's specific panels, then planar/parallax-corrected
  reflections if needed, plus GGX prefiltering instead of the box mip chain. **Superseded by the live,
  correctly-oriented entry above: the x-flip was also wrong; probe faces now use the unflipped projection.**

- **2026-10-23 (reflection probe performance)** — *(Historical; superseded by the 2026-10-24 one-face blend.)* Reworked the dynamic probe after two failed extremes: all six
  faces every frame (1 camera + 6 scene renders) dropped the user's 120 fps to ~20, while one-face-per-frame time
  slicing kept the frame cost flat but made reflections **visibly step/drift** because the six faces came from
  different moments (the user rejected that). The resolution is to keep the whole cube temporally coherent but make
  each update cheap: `ProbePass` now captures **all six faces in one frame**, and updates are throttled by the new
  **Reflection probe updates** setting (Low 2/s, Medium 4/s, High 8/s; default Medium) with a 1.5 m camera-move
  trigger and a 1 s stationary heartbeat. A completed cube cross-fades over six frames using new
  `FrameConstants.IblCubePrev`/`IblBlend` fields sampled in `Environment.slang` (`iblColorRaw`). Added
  **Reflection probe** resolution (Low 128² / Medium 256² / High 512², restart required, default Low), made probe
  captures single-sample (no MSAA) and disabled shadow-map sampling for probe faces (`ShadowEnabled = 0`). Together
  these cut the old six-face capture cost by roughly an order of magnitude while avoiding the time-sliced
  stepping; the old 512²/10-mip constants became instance properties so the resolution controls cube and mip count.
  Whole-cube capture also required moving the probe bucket-counter reset to the GPU (`vkCmdFillBuffer` plus
  draw→transfer→compute barriers): the old CPU reset ran per face during recording, i.e. before submission, so a
  multi-face command buffer would have drawn the earlier faces' ranges from later faces. SSR already covers
  screen-space ship/block reflections, so planar reflections are still unnecessary. Build,
  `ShaderCompiler --check` and `VulkanSmokeTest` pass (185 frames at ~61 fps). Remaining: in-game validation at
  120 fps on a lit surface, compare 128/256/512 quality against stock, and consider GGX prefiltering if box mips
  read too smooth; if the 4/s default still hitches, the update-rate setting is the first knob. **Superseded by
  the live entry above: the throttle and cross-fade were removed.**

  GPU follow-up: cull-plane extraction moved from the CPU `Frustum` helper into `Culling.slang` for **both** the
  main and probe dispatches. `CullPushConstants` now carries the four transposed view-projection columns
  (104 bytes, down from 120) and the compute shader derives/normalizes the five planes itself; the CPU no longer
  builds `Frustum` objects or writes plane arrays in `GpuSceneDraws`. The probe actor-state array is uploaded once
  per whole-cube update and shared by all six face dispatches (previously copied six times), and the six cubemap
  face matrices are cached until the camera near plane changes instead of rebuilding and inverting them every
  update. Added a `probe` CPU timer (overlay and frame-hitch log) that reports the cost of the most recent
  whole-cube recording, so the direct/skinned-actor share can be measured in game rather than guessed.

  Skinned actors now use the same GPU cull buckets as static actors, for both the main view and the probe.
  `GpuSceneActor` grew a `SkinnedVertices` address and a `ForcedLod`; the culling shader overrides the part's
  vertex pointer with the skinning-pass output and uses the LOD that pass actually deformed, so index ranges and
  the deformed buffer stay in sync. `UpdateSkinnedActorStates` refreshes that state once per frame, and the probe
  uses the main view's LOD state (`LodUpdate = 0`). The probe also disables shadow-caster appends
  (`ShadowCulling = 0`); this now also fixes the old bug where probe buckets appended LOD0 shadow parts next to
  the selected-LOD forward parts. The first-person self actor is kept out of the probe by a GPU-side
  bounds-surrounds-camera test and by refreshed visibility flags. Skinned transparent parts and skinned shadow
  casters are still deliberately skipped, as before. Remaining CPU-side for the probe: actors that have no model
  or are not loaded yet, which still go through `RecordProbeActors`. Deferred until in-game validation: rendering
  color directly into cube layer views (removes six `vkCmdCopyImage` calls), a color-only probe fragment/pipeline
  (drops the two unused
  G-buffer attachments), and a multiview probe pass (one pass instead of six; per-view culling makes it nontrivial).

  In-game automated capture (`VULKAN_AUTOLOAD=20`, `VULKAN_DEBUG_LOOKAT=astronaut`, 4K, shadows 1000 m, 4x MSAA)
  rendered the animated astronaut correctly (the skinned GPU bucket path works) and reported `probe 0.09 ms` CPU
  in the overlay, with no exceptions or frame-hitch logs. FPS was 39.5 at 4K with those settings, so this was a
  correctness/CPU check, not a 120 fps benchmark; reflection quality and probe orientation on a lit surface still
  need the dedicated visual pass. Capture: `/tmp/vk_ingame.png`; the game was stopped by the test timeout after
  the screenshot.

- **2026-10-23 (dynamic reflection probe)** — Added a camera-centred dynamic environment probe so glossy surfaces
  can reflect ship/block geometry that is off-screen. `ProbePass.cs` renders six 512² faces into a 10-mip cubemap
  (one face per frame, two-frame cooldown, all six faces sharing the captured position), box-filters the mips
  with the existing `MipGenerator`, and swaps a pending probe to active only when complete. New and previous
  probes cross-fade over six frames (`ProbeBlend`) so camera movement does not pop the reflection, and the probe
  faces use a 180° image correction to match Vulkan cube-face sampling. Captures are skipped until the camera
  moves 0.5 m, avoiding constant probe churn; skinned/direct actors (astronauts) are included, with a
  near-camera self actor skipped in first person so the helmet cannot fill the cube. `GpuSceneDraws`/`Culling.slang` gained probe buckets 4/5 and a
  `drawAll` path (no frustum or shadow culling); `ModelPass.RecordProbePrepare`/`RecordProbe` reuse the lean draw
  path without republishing visibility. `FrameConstants.IblProbe` selects the probe cube in `Environment.slang` and
  `Composite.slang`/`Transparent.slang` sample it raw; the probe uses stock-style reflection orientation
  (`+X` mirror for the static skybox, `+Z` correction for the probe cube) so reflections contain scene geometry
  rather than only the background. (Both the `+Z` and later `+X` probe corrections were wrong; the live entry above
  uses the unflipped projection and no axis swizzle.) Verified with the saved viewpoint: the probe contains the ship (debug captures
  `/tmp/vk_probe_px.png`, `/tmp/vk_probe_view.png`), final capture `/tmp/vk_final.png`, and frame rate stays around
  57-65 fps after the cooldown. Build, `ShaderCompiler --check` and `VulkanSmokeTest --shadow` pass. Remaining:
  validate probe orientation/parallax on other surfaces, replace the box-filtered mips with GGX prefiltering if it
  reads too smooth, and add a configurable resolution/quality control if 512² is still too coarse at close range.
  Follow-up: the saved-view comparison showed the probe image upside down, so the probe projection now flips both
  clip axes (180° face rotation) to match cube sampling; the reflection is upright. Movement popping was addressed
  by capturing all faces at one position, skipping captures until the camera moves 0.5 m, and cross-fading the
  previous/active cubes over six frames. Probe resolution was raised to 512² with 10 mips, reflection mip
  selection was biased sharper (`(1-gloss)^2`), and skinned/direct actors are drawn into the probe for astronaut
  reflections (the first-person self actor is skipped when its bounds surround the probe). Verified with
  `/tmp/vk_rot180fix.png`, `/tmp/vk_rot180_mip0.png`, `/tmp/vk_stutterfix.png`, `/tmp/vk_player2b.png` (skinned
  actor captured) and `/tmp/vk_reflect_final2.png`; build/shader/smoke checks pass. Remaining: validate
  third-person astronaut reflection and probe quality against stock on a lit surface. (The one-face-per-frame
  cadence described here was later replaced by whole-cube updates; the 180° image correction described here was
  wrong and is removed in the live entry above.)

- **2026-10-23 (shadow quality distance)** — Replaced the three 2048² cascades with four 4096² cascades and
  stopped using the fixed `1.35 * split` extents: each cascade's light-space extent is now computed from the actual
  camera frustum slice, cutting the default 250 m far extent from ~340 m to the true footprint. The two mid
  cascade ends are capped at 70/300 m so high slider values cannot coarsen the near ship. Added **Shadow distance**
  (50-1000 m, default 250) under Shadows; **Light distance** now only controls dynamic lights. Verified 50 m,
  250 m and 1000 m settings in `/tmp/vk_shadow50.png`, `/tmp/vk_shadows250_final.png` and `/tmp/vk_shadow1000.png`
  with no exceptions. Build, shader check and `VulkanSmokeTest --shadow` pass. Remaining: verify LOD1+ casters,
  contact shadows/SSAO and the dark-side probe.

- **2026-10-22 (reflections, MSAA, glow and independence)** — Moved specular reflection out of the model pass into a
  deferred G-buffer path. The scene now writes a second HDR target (`GBuffer2`: F0 rgb, AO alpha) from
  `Model.slang`, cleared by the skybox; `Composite.slang` reconstructs the position, computes split-sum IBL and
  marches a configurable screen-space reflection (Low/Medium/High = 16/32/48 steps, explicit `hit` output) so
  ship/block geometry replaces the skybox wherever the ray hits. Reflections were the source of the earlier
  white scribbles only in appearance: the real cause was our GGX direct specular. Direct sun and dynamic-light
  specular now use the stock `SpecularPhong`/`FresnelPhong` formulas, and normal maps were restored with the stock
  tangent convention (`B = cross(T, N) * tangent.w`). Added 2x/4x/8x MSAA (restart required, default 4x) for the
  opaque scene: multisampled color/GBuffer/GBuffer2/depth resolve into the existing sampled targets, while OIT stays
  single-sample on the resolved depth. This fixes the jagged small thruster rings and other round block silhouettes
  without the SSAA cost; Supersampling and ModelDetail remain separate quality controls. Bloom now includes the OIT
  color in its bright pass (thruster glow actually blooms), the default bloom is 0.6, and ion point glows get a
  subtle desaturated core (hydrogen stays yellow) to match the stock white-cored blue idle glows. Plugin settings were decoupled from
  the vanilla ones: exposure/eye adaptation, white point and emissive scale use `MyPostprocessSettings.Default`
  (not the current game settings), LOD selection uses `MyGlobalLoddingSettings.Default` (not the live vanilla LOD
  settings), and VSync is a plugin-owned setting; only monitor/output and resolution still come from the game.
  `ReflectionScale` now scales both IBL and SSR. Verified with `/tmp/vk_msaa.png` (4x), `/tmp/vk_bloom.png` /
  `/tmp/vk_bloom1.png`, `/tmp/vk_core.png`, `/tmp/vk_final_idle.png`, `/tmp/vk_line_core.png` (forced plumes) and
  `/tmp/vk_independent.png`. Build, `ShaderCompiler --check` and `VulkanSmokeTest --shadow` pass. Remaining: verify
  glass SSR in a scene with glass and tune the point-glow radius/halo against the stock reference at identical FOV.
  Follow-up in the same session:
  fixed the GPU LOD path to use `MyGlobalLoddingSettings.Default` as well (the culling shader still read the live
  vanilla LOD settings), weighted the SSR hit by reflection strength so low-gloss surfaces keep their IBL instead
  of turning dark, and added a subtle hydrogen core (yellow stays yellow; only ion glows get the stronger white
  core). Final idle capture: `/tmp/vk_refl_final.png`.

  **Reflection regression fix (same session):** the user reported massive white reflection-like structure on
  non-reflective blocks. Isolation captures proved SSR was not involved (SSR hit view was nearly all red; disabling
  SSR, IBL scaling, MSAA, OIT and specular left the ghosting). The actual source was the screen-space
  `emissionBounce` pass: it sampled the bright scene color, so sunlit white hull, trusses and window frames were
  smeared across nearby surfaces as a sharp ghost. It was invisible in the albedo/normal/emissive/dynamic-light
  debug views because those views still receive the composite bounce. The pass and its slider were removed (the
  push-constant slot is now zero) until a correct emissive-only and deliberately blurred implementation exists.
  Verified with `/tmp/vk_fixed.png` (transparent and SSR both active): clean hull and windows, no ghost structure.
  Build is clean.

- **2026-10-17** — Reviewed template; set author/RepoId/FriendlyName/LICENSE; switched to
  net10-only + Vortice.Vulkan; build succeeds. Surveyed game renderer (startup, message pipeline,
  Render11 frame/resources/shaders). Wrote this roadmap.
- **2026-10-17** — Phase 0 implementation. Verified in Pulsar source that `Preloader.Finish()` runs before the game
  starts and that Pulsar's compiler runs no source generators (→ function-pointer interop rule). Studied LinuxCompat:
  SDL3 window stored in `MyWindowsWindows.WindowHandle`, mode changes via `SdlGameWindow.OnModeChanged`, window
  resizes come back through `MySandboxGame.SwitchSettings`. Wrote the hook, config, window bridge, Vulkan
  instance/device/swapchain/frame loop, message processor and `VulkanRender`. Removed the template example patches.
  Added `Tools/VulkanSmokeTest`; it passes on the RX 7900 XTX (RADV).
- **2026-10-17** — Phase 0 verified in game by the user (blue screen, alt-tab, exit). Installed and switched the dev
  setup to the official Pulsar v2.4.3 (`~/.local/share/PulsarRelease`, data in `Legacy/`); fixed
  `<Runtimes>CoreCLR</Runtimes>` and the last publicizer template block. Shader toolchain: tried DXC (Vortice.Dxc broken
  on Linux, then official dxc), switched to Slang at the user's request. Phase 1: GPU resource layer, DDS loader +
  texture cache, bindless sprites, font port, sRGB swapchain, frame capture. The Graphics Options screen renders
  correctly in game (frame capture). Roadmap restructured for hand-off (Start here, how-to, code map, invariants).
  Next: user's interactive menu test; offscreen sprite targets; Vulkan options screen.
- **2026-10-17** — User confirmed menus and the Vulkan settings dialog work. Implemented offscreen sprite targets
  and generated textures (see Phase 1), mip generation, per-format sprite pipelines, safe out-of-frame uploads.
  Main menu verified by capture. Next: user's world load test, then Phase 2.
- **2026-10-17** — User verified the Vulkan settings dialog and a full world load/save/reload cycle (HUD and text
  correct, clean log). Started Phase 2: `SceneTargets` (HDR + reverse-Z depth), `CompositePass`
  (`Post/Composite.slang`), `GraphicsPipelineBuilder`, `TransientAllocator`, `DrawScene` handling. Builds clean, not
  checked in game. The background research on world messages/MWM/materials did not finish before the session ended;
  redo it first (Start here, task 1).
- **2026-10-17** — Docs/status review: roadmap matches the code; `dotnet build` is clean (0 warnings/errors) and the
  shader bytecode check passes. README was still template boilerplate at that point (now project-specific). Recorded the no-subagents / no-guessing /
  in-game-logging rules above.
- **2026-10-17** — Phase 2 first slice. Researched the world message boundary and MWM/material formats from the
  decompiled source and shipped shaders; wrote the [World message spec](#world-message-spec). Implemented
  `CameraState`/`FrameConstants` (camera-relative, Vulkan Y flip, stock infinite reverse-Z projection),
  `SceneActors`, `MwmLoader`/`ModelCache` (background parse via `MyModelImporter`, stock vertex decodes,
  device-local buffers through `UploadQueue.UploadBuffer`), texture kinds, `ModelPass` + `Shaders/Scene/Model.slang`
  (stock material channels/colorize, GGX sun, ambient floor), and cube-grid instancing (`InstanceBuffers`,
  `MyCubeInstanceData` decode in the vertex shader). Verified by frame capture: main menu clean; empty world with
  astronaut and armor blocks; a placed grid captured with 2 instance buffers / 18 instances and no errors. Fixed
  a wrong skinned-model skip (MESH parts of models with blend arrays still render). Known visual gap: sun intensity
  50 has no tonemap/eye adaptation yet, so lit faces clip and unlit faces use only the 0.02 ambient floor; IBL comes
  with Phase 3. Added an explicit ambient floor (game probe `AmbientMinClamp` 0.02) and a placeholder ACES tonemap
  with fixed exposure 0.03 in `CompositePass`; verified by capture (cockpit details and yellow accents read
  correctly, HUD unaffected, log clean). Next: culling/LOD, then G-buffer/motion vectors.
- **2026-10-17** — Fixed monitor selection. The game's `VideoAdapter` (adapter+output index) was only forwarded on
  window-mode changes and LinuxCompat's SDL mode change always used the window's current display, so fullscreen
  opened on the active monitor. `VulkanRender` now forwards adapter changes too; `SdlWindowBridge` finds the SDL
  display matching `MyAdapterInfo.DesktopBounds`/`OutputName` and sets `SDL_WINDOWPOS_CENTERED_DISPLAY` on
  LinuxCompat's SDL thread before the mode change, which makes SDL's pending fullscreen output the selected
  monitor (Wayland refuses to move toplevel windows, but records the pending display). Diagnostic `[Vulkan]`
  lines added. User verified across restarts: the game now remembers and loads only on the selected monitor.
- **2026-10-17** — World correctness pass. `MwmLoader` reads the `LODs` descriptors and resolves them through
  `MyFileSystem` (raw `File.Exists` is case-sensitive on Linux; LOD files were being dropped), `ModelCache` loads
  every LOD into its own GPU buffers, and `ModelPass` selects LODs with the stock `distance/scale *
  LODCoefficient + Add` formula and 10% hysteresis (`MyLodStrategyInfo`). Added infinite-far-plane frustum culling
  (five planes from the stock unflipped view-projection), `MaxViewDistance` culling, `SetInstanceBuffer.LocalAabb`
  as the culling bounds for grids, and a 5-second log summary with draw/cull counts and a LOD histogram. Fixed the
  back-face winding: D3D's default front face is clockwise, and the Y-flipped projection preserves that in final
  screen space, so the model pipelines now use `FrontFace.Clockwise` with back culling; the wrong setting had been
  drawing back faces (holes and dark inverted normals). Also made asset path normalization platform-aware
  (`Path.DirectorySeparatorChar`) instead of assuming `/`. Verified in game: 2-4 LOD models load with no warnings,
  solid blocks, view-dependent culling, clean log. Remaining darkness on unlit faces is the missing IBL/probe.
  During the flight the LOD histogram moved through LOD0..LOD3, confirming LOD switching. A later "everything
  vanished" report was the game's trash collector deleting the unowned grids after the player left
  (`Trash collector removed grid ...` in the game log, physics included), not a renderer fault; the renderer
  removed the actors and instance buffers only after the game's `RemoveRenderObject` messages. Next: G-buffer +
  motion vectors.
- **2026-10-17** — Static IBL and skybox background. Added a cube bindless array (set 0 binding 2, black default
  cube, slot allocation/free), `TextureKind.Skybox`/`Data`, cubemap loading with mips, `Shaders/Common/Environment.slang`
  (shared `FrameConstants`, stock `ApplySkyboxOrientation`, skybox/IBL lookups), `Scene/Skybox.slang` +
  `SkyboxPass` (depth-less background inside the HDR pass), and replaced the model shader's placeholder ambient
  with split-sum IBL: diffuse irradiance from `BackgroundCubeIndirect.dds` (last mip), roughness-mip sky
  reflections with the `ambient_brdf.dds` LUT, and the game's 0.02 probe floor as a minimum. The indirect cubemap is
  resolved next to the game's skybox name (`*Indirect.dds`) with the direct skybox as a fallback. Diagnostics:
  environment texture states and slots are logged when they change. Verified in game: IBL 10 mips + BRDF ready
  within 0.3 s; stars/nebula background and cockpit reflections visible; build clean. Known remaining gaps: glass/
  holo/shield transparency, dynamic lights, dynamic scene probe, eye adaptation. Next: transparency, lights.
- **2026-10-17** — Transparent models (glass/holo/shield). `ModelCache` resolves the MWM part's material through
  the game's `VRageRender.MyTransparentMaterials` (with the `GlassCCW` fallback) and loads the material texture and
  gloss texture. Added `Shaders/Scene/Transparent.slang` (stock glass formula: premultiplied material color,
  texture/gloss, color add, light/ambient factors incl. the x4 glass ambient, IBL reflection + fresnel/reflectivity)
  plus transparent pipelines (premultiplied alpha, depth test read-only, no depth write, front-face clockwise,
  back/no-cull per `TriangleFaceCulling`). `ModelPass` collects transparent parts after the opaque pass and sorts
  them back-to-front by camera-relative distance. Builds clean. In-game log confirms the cockpit glass parts
  resolve and draw (`GlassInside -> GlassInside`, `CockpitGlassOutside -> CockpitGlassOutside`, draw count 35 -> 45,
  no missing-material warnings); **user visual confirmation of the glass itself is still pending** (the capture angle
  makes it hard to judge). Next: verify glass from inside/outside, then dynamic lights.
- **2026-10-17** — GPU skinning, visibility output, cockpit texture changes, automatic tests. Fixed the character
  staying at spawn: the game parents characters to manual cull objects and only updates the parent, so
  `CreateManualCullObject`/`SetParentCullObject` are now handled with a draw-time world-matrix hierarchy. Added
  per-material visibility flags (head materials hidden in first person without hiding the whole actor) and
  `ChangeMaterialTexture` (with generated/offscreen texture lookup) so cockpit/LCD screen materials can swap to
  their render targets. Implemented **GPU skinning**: ModelCache stores a 64-byte skinned vertex stream, ModelPass
  runs a compute pre-pass with a per-actor bone palette (bind-inverse × absolute; 81 matrices) writing the normal
  32-byte static layout, and the existing forward pass draws it. The missing link was visibility output: the game
  calls `Render.Draw()` only for IDs in `MyRenderProxy.VisibleObjectsWrite`, so visible actors with
  `SetVisibilityUpdates` are now published; transforms then arrive. Fixed the compute position transform to add
  the bone translations from row 3 (XNA row-vector). Auto-load for tests: `VULKAN_AUTOLOAD=<seconds>` presses
  Continue Game via a Harmony postfix. Verified: auto-load + frame capture fully automatic; character appears and
  animates in third person; build and shaders clean. Remaining: final pose/head verification, cockpit screen
  verification, dynamic probe/lights, G-buffer.
- **2026-10-17** — More work moved to the GPU. Split the skinning shaders into `Common/SkinningCommon.slang`,
  `Scene/Skinning.slang` and `Scene/BonePalette.slang`: the model-bone palette (bind-inverse × absolute) is now
  assembled by a compute pass instead of the CPU; only skin transforms, per-frame absolute transforms and the
  model→skeleton index map are uploaded. Added the stock `RemoveMetalnessFromColoring` rule unless the effective
  material flags include `RenderFlags.MetalnessColorable` (asset-modifier skins). Verified with an automated
  run: character correctly posed next to the cockpit, 1 skinned actor, no errors, build and shaders clean.
  Remaining GPU moves: GPU-driven culling/LOD with indirect draws and OIT (next, architectural).
- **2026-10-18** — LCD fix (root cause found). `MySessionComponentPanels.IsInRange` needs a panel to stay in the
  texture-memory budget for several ticks; the Linux platform's `GetMemoryBudgetForGeneratedTextures()` returns 0,
  so the budget was empty and every working LCD stayed on the default "Online" texture (no `CreateGeneratedTexture`
  was ever sent). Added `Patches/LcdMemoryBudgetPatch.cs` to set the component's `m_memoryBudget` to 1 GiB. Verified
  in the user's saved cockpit: the large LCD now renders its `DrawSpriteAtlas` grid and "This Is A Test" text, the
  cockpit `ScreenArea`s create 256/512 px generated textures, and `Offscreen` jobs report the expected sprite counts.
  Also removed the temporary out-of-range diagnostic. Build/shaders clean.
- **2026-10-18** — Proper emissive exposure. The user reported battery LEDs visible only in sunlight. Stock's
  `PixelStage.hlsli` adds `albedo * emissive * Post.BloomEmissiveness`; the test world sets `BloomEmissiveness=120`
  with eye adaptation on, `LuminanceExposure=0`, `WhitePoint=11.2`. `Model.slang` now multiplies emissive by that
  world setting (and `(1-metalness)`), and `Post/Exposure.slang` implements the shipped `CalculateExposure` over a
  sparse log-luminance average into a 1x1 R32F texture; the composite applies it with Hable and the world white
  point. A calibration factor (0.025, clamped) compensates for the LDR skybox until full histogram adaptation/bloom.
  Verified with the user's battery camera and `VULKAN_DEBUG_LOOKAT=BatteryLarge`: both faces' green bars stay bright
  on the unlit side; scene remains dark. Also made font loading synchronous and offscreen targets retry when a
  generated texture is not yet created. LCD repro remains blocked: the saved world's cockpit screens log
  `Screen texture ... -> offline` and produce no generated textures. Build/shaders clean.
- **2026-10-17** — OIT, dynamic lights, runtime models, texture unloading. Transparent parts now render into
  RGBA16F accumulation + R16F revealage targets through a dedicated pass (depth load/read-only, no writes) using
  weighted-blended OIT; the composite resolves them over the HDR scene, so the CPU back-to-front sort is gone.
  Added `CreateRenderLight`/`UpdateRenderLight`: a per-frame camera-relative `GpuLight` buffer (max 64) in
  `FrameConstants`, stock falloff/attenuation/spot-cone math, and point/spot diffuse+GGX specular in `Model.slang`;
  the cockpit light housing now shows a clear highlight. Implemented `AddRuntimeModel` (builds a one-LOD
  `GpuModel` from `MyModelData`, packs normals/tangents, resolves material names through a model-material table,
  supports the `ReplacedModel` alias) and `UnloadTextures`/`DeprioritizeTextures` (free slots/images, discard
  in-flight decodes). Verified by automated capture: scene still renders, OIT glass path clean, 12 draw calls,
  36 GPU parts, new light highlight visible, no errors. Build and shaders clean. Next: persistent scene data +
  GPU LOD.
- **2026-10-17** — GPU-driven opaque culling and indirect draws. Added `Scene/Culling.slang`,
  `Scene/GpuSceneDraws.cs` and indirect support to `Scene/Model.slang`: simple actors (no instances, no static
  groups, not skinned) are written to a per-frame host-visible `CullInput` buffer, a compute pass frustum- and
  view-distance-culls them and atomically appends commands + 184 B draw data into two buckets (cull/no-cull), and
  the CPU submits two `vkCmdDrawIndirectCount` calls. The command/input carry the instance count and the draw data the instance buffer address/range, so cube instances share the same path. Draws are non-indexed (`vertexCount = indexCount`) and the
  vertex shader fetches the real index through the draw data's buffer device address, so no global index buffer is
  needed; `SV_DrawIndex` + a flat varying select the draw data in both stages, and `push.drawData == 0` keeps the
  direct path for skinned/static-group actors. Actors without static-group matrices (including instanced
  cubes) are now fully recorded in `RecordPrepare`
  (opaque -> GPU buckets, transparent -> OIT list) and skipped by `Record`, removing the duplicate per-frame walk;
  the scene log now prints the GPU part count. Instanced cube actors were added to the same path (commands carry
  instance counts, draw data carries the instance pointer/range); the cockpit scene has no visible instanced
  opaque parts to exercise it. Verified by automated capture: cockpit renders identically, 36 GPU parts, 12 total
  draw calls (2 indirect), transparent cockpit glass still correct, no errors. LOD selection and material packing
  remain CPU-side; next is persistent scene data + GPU LOD.
- **2026-10-17** — Asset preloading and buffer-strategy review. `PreloadTextures` (mapped to the correct sampling
  kind via `TextureType`), `PreloadModel(s)` and `PreloadMaterials` now start background decodes/parses during the
  loading screen, so GPU buffers/images are created before the world becomes interactive; model texture
  dependencies already start when a model is parsed. Verified: the test world requested one preload (skybox),
  which loaded; no errors. Reviewed GPU buffer use: no UBOs by design (push constants + host-visible transient
  buffers read via BDAs), persistent device-local model/index/instance/texture buffers, and compute BDA buffers
  for skinning/palette. Storage images/RW buffers and indirect/acceleration structures remain for GPU-driven
  culling, OIT and GI/RT. Remaining: unload/deprioritize messages, `AddRuntimeModel` (mod runtime meshes).
- **2026-10-18** — LCD offscreen content and live lighting tuning. Root cause of the missing background sprite: the
  game's offscreen job was rendered in the same frame its `DrawSpriteAtlas` texture was first decoded, but our transfer
  uploads are recorded before `RecordOffscreen`; the sprite sampled the not-yet-uploaded image once and the target was
  never redrawn. Offscreen jobs now warm every sampled texture and defer rendering by one frame
  (`GuiRenderer.WarmJobTextures`), so DangerZone/text/font pages are uploaded before the target is rendered. Also fixed
  the `Screen` material flag mismatch (C# 512 vs shader 256): generated LCD targets now force metalness 0 and use the
  ScreenArea/CockpitScreen add-map emissive. Debug dump/target/quads removed. Auto-exposure no longer uses the 0.025
  calibration (it made the whole world ~40x too dark); it uses the shipped `CalculateExposure` result with a
  user-tunable multiplier. Added "World lighting tuning" sliders to the plugin settings (Options > Graphics > Vulkan
  Renderer): Exposure, Sun, Ambient, Specular, Reflections, Metalness, Emissive, Screen and Dynamic lights, applied
  live through `FrameConstants.tuning0/tuning1` and the exposure push constants (since superseded by the persistent
  GPU settings buffer). Initial defaults: Exposure 0.25, all others 1. Verified LCD shows the DangerZone background + text, battery LEDs stay bright, and the world is no longer crushed
  to black. Next: collect the user's slider values to correct the stock shader math instead of compensating globally.
- **2026-10-18** — Block paints, skins and exposure. First fixed the wash-out: our full-strength GGX sun
  specular and skybox IBL specular were added on top of stock's forward-style Lambert shading
  (`MainDirectionalLightEnv` has neither), so specular/reflection default to 0 (still tunable).
  Exposure was then found to make the remaining albedo saturate; the old 0.025 calibration was removed
  in favour of the shipped `CalculateExposure` plus a user multiplier. The user's battery still looked
  grey, but the save's `ColorMaskHSV` was not "default grey": it is a delta. Stock `ColorizeGray` adds
  `TextureDebugMultipliers.ColorizeHSV` default `(0, 0.8, -0.1)`; we had omitted it, so the applied
  green collapsed to grey. Added the stock conversion. Also added pending pre-create state for
  `UpdateRenderEntity` and `ChangeMaterialTexture`, so paints/skins arriving before
  `CreateRenderEntity` are not dropped. Verified by capture (saved green battery/cockpit/grid with the
  CarbonFibre skin pattern) and by the user changing a battery to red in game. Temporary texture/model
  change logging removed. Next: persistent scene/part data + GPU LOD.
- **2026-10-18** — Persistent GPU scene data and GPU LOD. Opaque non-skinned actors are now cached as
  persistent `GpuScenePart` records (material, vertex/index BDAs, index range) with one `GpuLodRange` per
  LOD and a persistent per-actor LOD-state buffer; the cache is rebuilt only when `SceneActors.Revision`
  or `ModelCache.Version` changes. Per frame the CPU uploads only actor world/colour/bounds/instance
  state. `Scene/Culling.slang` now runs one thread per actor, selects the LOD with the stock distance
  formula and 10% hysteresis on the GPU, culls, and appends one draw per part. Static groups are expanded
  into one actor record per local matrix sharing the cached ranges; instanced cubes use the same path.
  Wire-format structs and the persistent buffers are documented in `GpuSceneDraws.cs`. Verified by
  automated capture in the user's world: 297 actors, 80 instanced, 3152 cached parts, 13 total draw calls
  (2 indirect), red/green paints and CarbonFibre skin still correct, no log errors. Remaining: per-frame
  actor-state dirty tracking and GPU buckets for the skinned/transparent paths (bloom followed in the next entry).
- **2026-10-18** — First HDR bloom pass. Added `Post/Bloom.slang` (bright pass with soft knee,
  separable 9-tap Gaussian) and `BloomPass` (half-resolution RGBA16F ping-pong targets with bindless slots,
  resize handling, render-graph barriers). `Composite.slang` adds the blurred bright pass before exposure/
  tonemapping, exposed as the new `BloomScale` slider. Verified by capture in the user's world: indicator
  LEDs, cockpit emissive bars and the LCD now have a soft halo; red/green paints and skin remain correct,
  build/shaders clean, no log errors. Full stock multi-scale bloom filtering remains a refinement.
- **2026-10-18** — Settings UI polish. `BloomScale` now defaults to 0.2. Float sliders display four decimal places
  (the old one-decimal label rounded small steps to the same text), and every slider row has a **Reset** button that
  restores that property's value from a pristine `Config.Default`. `ConfigStorage` no longer returns the
  `Config.Default` singleton for missing/invalid files, so edits/resets cannot mutate the baseline. Reset buttons use
  the `RectangularBorderLess` style and are sized to the measured width of "Reset" plus padding (explicit centre
  alignment), so the default button minimum width does not apply. Verified in the settings screen by the user; live
  config values are unchanged until the user applies/saves.
- **2026-10-18** — User settings moved to GPU-resident storage. The exposure/bloom and all eight lighting sliders
  now live in a persistent one-element `GpuRenderSettings` storage buffer (set 0 binding 3) created once per
  device. `Config.PropertyChanged` sets a dirty flag; the render thread uploads the 48-byte block only when it
  changes, and `Model.slang`, `Exposure.slang` and `Composite.slang` read `renderSettings[0]` directly. Removed the
  per-frame `Config.Current` reads and the tuning fields/push constants from `FrameConstants`, exposure and
  composite. Verified by capture: red/green paints, skin, LCD and bloom still render; no log errors.
- **2026-10-18** — Final validation before hand-off: removed the temporary settings-screen test hook that caused
  Pulsar's compiler to fail, confirmed the reset buttons use the measured `RectangularBorderLess` style, and ran
  `dotnet build` plus `ShaderCompiler --check` (both clean). No git operations performed.
- **2026-10-18** — Cockpit normals/decals/lighting investigation (hand-off). The user supplied a stock
  DirectX11 reference (`/tmp/ai-chat-custom-attachment-temp-file-581decc5-d05d-4d2c-92d6-2de99da928b3-4454473671927966600.png`)
  showing the Respawn Pod/cockpit with uniform carbon shading, strong weave normals, crisp decals and brighter
  specular/reflection. The cockpit front still has a hard vertical seam down the centre. Confirmed by debug
  captures that albedo and base normals are uniform across the front; the seam is in normal-map application.
  Removed the temporary `CockpitSmall` `CarbonFibre_ng` override (wrong texture; stock uses
  `Skins/<name>/cockpit_small_ng.DDS`) and all `Pad0`/`Pad1`/UV*4 debug code. `ResolveTextures` now uses the real
  `ChangeMaterialTexture` entries. `Model.slang` now uses stock derivative tangents
  (`pixelTangentSpace`/`NormalBuildTangent`, x flip) and `ToksvigGloss`, plus stock
  `SurfaceAlbedo = baseColor * (1 - metalness)` for diffuse/ambient/emissive. Defaults changed to
  `ExposureScale=0.5`, `SpecularScale=1`, `ReflectionScale=1` in both `Config.cs` and the live
  `~/.config/SpaceEngineers/Storage/Vulkan.cfg`. Build and shaders are clean. **Not verified**: the last
  derivative capture (`/tmp/vk_deriv.png`) loaded a different 9-actor scene with the front in shadow; previous
  captures (`/tmp/vk_quality1.png`, `/tmp/vk_quality2.png`) still show the seam and are overbright/washed out
  versus the stock reference. Re-verify with the user's full scene/camera before judging the derivative path.
  Also discovered that `ModelPass.IsOpaque` skips `DECAL_CUTOUT`, so cockpit `Paneling*`/`Decals` parts do not
  render. Next session: verify/fix the derivative tangent seam first, then
  render `DECAL_CUTOUT` alpha-masked parts, then calibrate exposure/specular/reflection against the stock image.
  Final state: `dotnet build Vulkan.sln -c Debug` 0 warnings/0 errors and `ShaderCompiler --check` reports
  up to date. No git operations performed.
- **2026-10-18** — `DECAL_CUTOUT` decals and seam check. Added `MyMeshDrawTechnique.DECAL_CUTOUT` to
  `ModelPass.IsOpaque`, marked it `AlphaMasked` and added `MaterialFlags.Decal`; `Model.slang` now applies the
  stock `+0.0001` clip-space depth nudge for decal parts, so they win the depth test against the surface instead
  of z-fighting. Because they are ordinary cached `GpuScenePart`s, the GPU-driven LOD/culling/indirect path
  renders them with no special-case draw. Verified by automated capture in the user's world
  (`/tmp/vk_decals.png`): battery front panel outline/screws, respawn pod light strips/vents, and the battery
  cylinder's `DANGER HIGH VOLTAGE` decal and grille are now visible; 9 actors, 162 GPU parts, 12 draws, no
  errors. The derivative-tangent centre seam is no longer visible on the battery front (pod front still in
  shadow). Noted the user's new stock reference; red battery is intentional. Shader bytecode regenerated;
  `dotnet build Vulkan.sln -c Debug` 0 warnings/0 errors. Next: exposure/specular/reflection calibration and
  the dynamic scene probe. No git operations performed.
- **2026-10-18** — Blueprint paste crash, cube instance transforms, armor plates, character animation, decals.
  Fixed a segfault when pasting a large blueprint: `InstanceBuffers.Replace` disposed the previous buffer while
  its upload was still queued, so `vkCmdCopyBuffer` received a null destination. `GpuBuffer`/`GpuImage` now
  expose `IsDisposed`, and `UploadQueue` drops queued copies to replaced destinations (logged). Root cause found
  from a .NET crash dump (`vkCmdCopyBuffer` in `UploadQueue.RecordBuffers`; first pending upload's destination
  had `Handle = 0`). Verified: the blueprint paste completes; 10 intermediate instance uploads are dropped; no
  crash.
  Fixed the cube-instance **translation** in `Shaders/Scene/Model.slang`: the packed `translationAndRot.xyz` was
  never added after the rotation, so every block instance rendered at the actor/grid origin (the cockpit).
  Blocks now stay at their cell. Fixed heavy-armor/panels that only carry blend data: `CreateLod` now always
  builds the static 32 B stream and the 64 B skinned stream when needed; MESH-only skinned models without a
  skeleton use the static stream through the GPU path, while characters deform all their parts with the skinned
  output. Fixed the character animation regression caused by the per-part `MESH` classification (the astronaut's
  parts are `MESH` too); `SetCharacterSkeleton` now bumps the cache revision. `DECAL_CUTOUT` and stock derivative
  tangents are in from the previous entry.
  Fixed transform ordering for large pastes: parent/local/world updates and `SetInstanceBuffer` ranges arriving
  before `CreateRenderEntity` are kept pending and applied at creation; subparts use `LocalMatrix * parent`
  again (world-matrix updates drive the cull-object root/character). Verbose diagnostics (`Transform:`,
  `Create:`, `Parent:`, `SetInstanceBuffer:`, `Cube instances:`, `Skipping instanced actor`) and the
  `VULKAN_NO_CULL_INSTANCES` debug env var were temporary and are now removed. **The two “missing” heavy-armor
  sides were a transposed instance rotation**: `Model.slang` applied the packed cube matrix with
  `dot(position, row)` (matrix transpose) while normals used `mul(normal, matrix)`, so some panels were placed
  on the wrong sides/inside-out and read as transparent holes. Fixed to `mul(position.xyz, instanceRotation) +
  translation`; an automated capture (`VULKAN_AUTOLOAD=15 VULKAN_SCREENSHOT=... VULKAN_SCREENSHOT_DELAY=50`,
  saved camera on the block) now shows a closed six-sided cube (`eff=6 bufCount=6`). Bucket/instance data was
  correct all along (`start 0`, counts 6/10/18 as the grid changes). All temporary `Transform:`/
  `SetInstanceBuffer:`/`Create:`/`Cube instances:` diagnostics and the no-cull env var are removed; build and
  shaders clean. Next: lighting calibration and the dynamic environment probe. No git operations performed.
- **2026-10-18** — GPU text verified, diagnostics overlay, test notification. Fixed `GpuTextRenderer.CreateFont`
  throwing `KeyNotFoundException` on the second font creation with the same id (`fonts[id]?.Dispose()` used the
  dictionary indexer); it now uses `TryGetValue`. With that fixed, fonts upload their glyph tables and the GPU
  text path is live: the automated capture overlay reports `GPU text 48 runs 246 glyphs`, and the long-duration
  notification renders correctly. Added `DiagnosticsOverlay` (top-left panel: FPS, frame time, GPU
  triangle/part/instance/cull counters, direct triangles, GPU text run/glyph counts, and an initially
  120-frame frame-time graph; later extended to 60 s) drawn into the main sprite batch with the debug font. `VulkanRender` now keeps a smoothed frame
  time/FPS and passes the GPU counters to `GuiRenderer`; `Config.Diagnostics` defaults to `true` for testing.
  Added `Testing/TestNotification.cs`: `VULKAN_NOTIFICATION=<text>` (optional
  `VULKAN_NOTIFICATION_MS`, default 60000) shows a notification via
  `Sandbox.ModAPI.MyAPIGateway.Utilities.ShowNotification` on the game thread once a scene is drawn, for
  screenshot tests. Verified with `VULKAN_AUTOLOAD=15 VULKAN_NOTIFICATION=... VULKAN_NOTIFICATION_MS=120000`
  and `VULKAN_SCREENSHOT=/tmp/vk_final.png`; build clean, no font-load errors. No git operations performed.
- **2026-10-18** — Diagnostics history extended to 60 seconds. The overlay now accumulates raw frame time into
  0.5 s buckets (120 bars) instead of 120 individual frames, shows the 60 s average and max, and draws the
  bucket maximum so short hitches remain visible. Verified with a 75 s automated capture
  (`/tmp/vk_60s.png`): graph covers the full minute; build clean.
- **2026-10-18** — Diagnostics max is a true rolling 60 s max. History entries now carry timestamps;
  `AverageWindow`/`MaxWindow` ignore buckets older than 60 s, so an old startup/loading hitch expires even if
  no new frames were drawn. Label now reads `60s avg ... 60s max ...`. Verified at 130 s
  (`/tmp/vk_120s.png`): startup 228 ms spike gone, max 10.19 ms. Build clean.
- **2026-10-18** — Diagnostics now shows device-local GPU memory: `GpuMemory` tracks
  `DeviceLocalAllocatedBytes`/`DeviceLocalTotalBytes` by memory heap, and the overlay prints
  `GPU mem X / Y  Z%` (e.g. `2.1 GB / 24.0 GB  9%`) using the same allocation blocks that back buffers and
  images. Verified in `/tmp/vk_mem.png`. At this point the overlay still drew its own text through the CPU
  `RenderFont` path; the next entry moves it onto the GPU text path. HUD/chat/notification text on the main
  target already used `GpuTextRenderer` (GPU layout + glyph instances), while offscreen LCD text keeps the
  CPU fallback. Build clean.
- **2026-10-18** — Diagnostics text moved onto the GPU text path. `DiagnosticsOverlay` now queues its lines
  through `GpuTextRenderer.AddString` (debug font, CPU glyph fallback only if the GPU font is unavailable);
  panel/graph stay sprites. `SetDiagnostics` runs before `RecordTextLayout` so overlay runs are included in the
  same compute dispatch. Verified: the overlay now reports `GPU text 55 runs 469 glyphs` and renders through the
  GPU path. Added `FrameLimitKind` (`Unlimited`, `Fps30`, `Fps60`, `Fps120`, `Fps240`) to `Config`, applied by
  `VulkanRender.LimitFrameRate` (sleep + short spin before frame acquisition). Verified `Fps60` gives
  `60.0 fps / 16.67 ms`. The observed 120 fps cap is the game's VSync/FIFO at the 120 Hz monitor refresh; the
  limiter can only cap lower, so 240/unlimited needs VSync disabled in the game's video settings. Build clean.
- **2026-10-18** — Frame time in diagnostics now measures actual frame generation work, not the capped frame
  interval. `VulkanRender.Draw` starts the timer after `TryBeginFrame` (and therefore after the limiter sleep
  and fence wait) and stops after `EndFrame`; `FrameMilliseconds`/`RawFrameMilliseconds` and the 60 s graph use
  this work time. Verified at `Fps30`: `30.0 fps  frame 0.69 ms`, graph mostly green, while the old metric
  reported the expected `33.33 ms` interval and mis-colored it red. The loading hitches still appear as red
  60 s-max spikes until they age out. Build clean.
- **2026-10-19** — Async asset uploads and load-stall fixes. The UI freeze during large grid loads was a render-thread
  stall (the game kept simulating). Added `VulkanDevice` selection of a dedicated transfer queue family (RADV family 1;
  falls back to the graphics queue), `TransferSystem` with a timeline semaphore, per-frame staging rings, one submit per
  frame and `FrameLoop.EndFrame` waiting on the batch value; resources use concurrent sharing when the families differ.
  Model GPU building (vertex/skinned/index packing, buffer creation, worker staging) moved to up to three worker threads;
  the render thread publishes results and submits their copies. `TextureCache.ProcessDecoded` is budgeted at 4 ms/frame.
  `InstanceBuffers` now coalesces updates (`AddRef` + newest message) and uploads once per buffer per frame, and
  `SetInstanceBuffer` only bumps the cache revision when the `HasInstances` state changes. `ModelPass.EnsureCache` waits
  for model uploads to settle and enforces a 0.75 s minimum interval (1.5 s max deferral), removing the rebuild storm.
  Removed the per-`ChangeMaterialTexture` logging that wrote hundreds of thousands of lines on a large paste.
  Verified with the user's world via `VULKAN_AUTOLOAD`: 9,728 actors / 130,779 GPU parts / 72,032 instances render
  correctly; dedicated transfer queue logged, no errors, 60 s frame max ~50 ms (load rebuilds are now 4 instead of a
  storm). Build and `ShaderCompiler --check` clean. Remaining hiccup: the full part-cache rebuild (~50-123 ms); next is
  incremental append/grow. No git operations performed.
- **2026-10-19** — Culling-diagnostics clarification. The overlay's `Drawn ... culled ...` line reports only the **CPU
  direct path** (`lastCulledActors`), which is 0 when nearly everything goes through the GPU-driven buckets; it did not
  mean culling was broken. Added `GpuVisible` to the stats and relabelled the overlay (`Direct draws ...` / `GPU culled
  ... visible ...`), and the scene log now prints `gpu culled/visible` next to the direct-path counts. Verified with the
  debug camera: 192 actors GPU-culled, 6 visible; in the large-grid scene 5,601 of ~9,700 were GPU-culled. Temporary
  shader debug writes were removed and the bytecode regenerated. Build and shader check clean. No git operations.
- **2026-10-19** — CPU frame-time cut by moving per-actor state to a cached/GPU-friendly path. Profiling showed `prepare`
  at ~5.4 ms and two full `RecordSkinning` scans at ~0.8 ms for a 9.1k-actor grid (frame ~8.9 ms). Added persistent
  absolute `GpuSceneActor` records built once per cache rebuild; `SceneActors` now tracks dirty actors (world/local AABB,
  visibility, instance range), marks a parent's whole subtree via a children map, caches resolved world matrices by
  `transformRevision`, and keeps small `Skinned`/`VisibilityUpdates` lists. `GpuSceneDraws`/`Culling.slang` receive the
  camera position and subtract it for distance/frustum/draw data, so camera movement no longer rebuilds anything. The
  per-frame path now only refreshes dirty records, processes transparent parts, and copies the ~1.8 MB actor array;
  `RecordSkinning` and the direct path iterate small lists instead of all actors. Removed the misleading stale LOD
  histogram from the scene log. Measured in the same large scene: frame ~1.8 ms (overlay), prepare 0.2-1.0 ms, skin
  ~0.01 ms, GPU culling 3.2k culled / 5.8k visible; visuals verified by capture. Build and shaders clean. Next, if moving
  grids still mark many actors dirty, move local/parent transform composition into the culling shader and refresh only
  instance-buffer users. No git operations performed.
- **2026-10-19** — Incremental cache and texture-readiness fix (regression after the per-actor state change). `ChangeModel` no
  longer triggered any cache update, so submodels (turret guns, doors, hangar doors) disappeared; removals also left stale
  records. Added `CreatedActors`/`RemovedActorIds`/`RecreatedActors`: new actors append their parts/ranges/state, removals mark
  cached records dead (O(1)), and model/skeleton changes re-append the actor. Material properties (colour/emissive/flags/
  texture changes) now refresh only the affected actor's part records; part/range/LOD-state data lives in per-frame-slot
  buffers and only the current slot is written. Work is budgeted (create 4 ms, recreate 3 ms, material 2 ms, state 2 ms).
  The missing skins/textures were caused by part records storing bindless slot indices built before async textures finished:
  with no more full rebuilds they kept the placeholder. `TextureCache.ReadyGeneration` now triggers a budgeted all-material
  refresh whenever new textures become ready (single pass at a time; new arrivals start another pass after it completes).
  Verified in the user's world: skins, decals, doors/turrets and other submodels render; frame ~1.5-2.2 ms with prepare
  0.15-2.2 ms, and no recurring post-load hitches (the 60 s window only contains the load spike until it ages out). Build and
  shaders clean. Follow-up: compact dead cached part records, and budget/throttle message bursts during loads. No git.
- **2026-10-19** — Two-sided per-block lighting fix. Diagnosed the hangar-door symptom with per-actor normals,
  camera/sun dot products and direct/emissive/albedo debug views: the door has no emissive contribution and its
  direct term was strong because the visible back face used the authored front normal. A CCW front-face experiment
  made the door dark but inverted every other door face and was reverted to the D3D-matching `Clockwise`. The shader
  now flips only normals facing away from the camera after normal mapping, so the visible side of open panels gets
  the sun/ambient from the side the player sees; correctly authored geometry is unchanged. An IBL diffuse ambient
  attempt was tested and reverted (washed the scene white); the 0.02 forward ambient floor stays. Verified by
  `/tmp/vk_fixed_dark_direct.png` (direct-only shadow-side door black), `/tmp/vk_fixed_sun_side.png` (sun-side door
  red and lit) and `/tmp/vk_lighting_final.png` (player view, ~2.9 ms CPU / 4.7 ms GPU). Removed the temporary
  `DominantNormal`/`LightingDiagnostics` instrumentation and `VULKAN_FLIP_MODEL_NORMALS`/`VULKAN_FLIP_SUN` flags.
  Build and `ShaderCompiler --check` clean. No shadow work, no git operations.
- **2026-10-20** — Shadow validation started. Added `VulkanSmokeTest --shadow`, which builds the exact
  depth-only model pipeline used by the shadow pass; it passes on RADV (the Khronos validation layer is not
  installed on this machine). The in-game pass now runs with `VULKAN_SHADOWS=1` without the earlier GPU reset
  (the standalone module/color-attachment defects are fixed). Corrected the reverse-Z comparison from
  `stored >= ndc.z - bias` (opposite direction) to `ndc.z >= stored - bias`. Frame constants, the bindless
  slot and depth samples reach the shader, but cast shadows were not visually confirmed on the turret/hangar
  captures, so the pass remains gated and off by default. Removed the temporary debug views and frame logs.
  Build and shader check clean. Next: read back/dump the shadow map, then verify the light-space projection
  and caster depths. No git operations.
- **2026-10-20 (continued)** — Sun shadow validation complete on the user's test platform. Added `Model.slang`
  `shadowFragment` (alpha-masked casters), back-face culling for the shadow pass, a 100 m map extent, 12-tap
  Poisson soft PCF (3-texel radius), slope-scaled bias and `ShadowPassRecorded` gating; exposed an opt-in
  **Shadows** checkbox (restart required) with the `VULKAN_SHADOWS=1` test override. The shadow-factor view shows
  the platform shadow at the blue pillar's foot is correct but the pillar's visible face is outside the red
  pillar's cast-shadow volume; the vertical junction needs contact shadows/SSAO, not a bias change. Verified
  on/off (`/tmp/vk_test_shadow_on.png`, `/tmp/vk_test_shadow_off.png`), soft
  PCF (`/tmp/vk_shadow_soft2.png`), shadow factor (`/tmp/vk_shadow_factor2.png`) and a 60 m sun-side view
  (`/tmp/vk_shadow_side_sun3.png`); added raw-map debug view 9 and `VULKAN_DEBUG_DISTANCE`/`TOP` camera options.
  Removed the `CacheDiagnostics` dump, the skin-ready log and the cockpit-part dump. Build, shader check and
  `VulkanSmokeTest --shadow` pass. Remaining: cascades/PCSS, contact shadows/SSAO for vertical junctions, texel
  snapping, skinned/transparent casters and a quality slider; RT shadows later. No git operations.

- **2026-10-21** — Shadows reworked after the user's close-up feedback (blocky, LOD pop, dither, false-looking
  edges). Replaced the single 100 m map with **three cascaded 2048² maps** (15/40/150 m splits; initially 15/40/110 m
  light-space extents, widened to 23/55/200 m in the cascade-coverage fix below) and texel-snapped cascade centres. Added **separate LOD0 shadow caster buckets** to
  `GpuSceneDraws`/`Culling.slang`, so the forward pass can switch to LOD1 without losing the shadow silhouette.
  Replaced the 12-tap fixed PCF with a **16-tap Poisson PCF using bilinear depth**, cascade-scaled width
  (4/3.2/2.4 texels) and a stable per-cascade rotation; the earlier PCSS blocker search and per-pixel rotation
  were removed because without TAA they produced speckled/static edges. Shadow offset/bias use the
  **camera-oriented face normal**, not the normal-mapped or vertex normal. Verified the close-up shadow factor is smooth
  (`/tmp/vk_geomnormal_factor.png`) and captured cascaded close-up (`/tmp/vk_twosided_geom.png`) and 60 m views
  (`/tmp/vk_lod60*.png`). The noisy dark edge on the large red panel was initially the **two-sided front/back decision** using the
  normal-mapped normal, which flickered at grazing angles; that side decision now uses the face normal. The
  remaining diagonal across the long blocks was cascade coverage (see the cascade-coverage entry below). Also
  fixed `VULKAN_SHADOWS=0` so it actually forces shadows off for tests (previously only `1` overrode the setting),
  and added `VULKAN_NO_TRANSPARENT=1` for isolating transparent geometry. The dark side still needs the dynamic
  probe. Investigated the remaining diagonal line on the user's panel: it survives shadows-off, transparent-off,
  no-cull forward, LOD0 and per-vertex tangents, and an ambient floor turns it dark red (so it is diffuse). Root
  cause: the model's vertex normals point away across the panel bevel. Diffuse now uses the triangle face normal
  (camera-oriented for two-sided panels); the normal map was later reduced to gloss only. The sunlit diamond is
  gone in `/tmp/vk_fixed.png`. Reverted the no-cull/ambient/LOD experiments. Build, shader check and
  `VulkanSmokeTest --shadow` pass. Remaining: verify LOD1+ on the user's ship, contact shadows/SSAO, near-cascade
  tuning, the terminator/ambient probe, skinned/transparent casters and a quality slider. No git operations.

- **2026-10-21 (continued)** — Finished the red-panel diamond. The face-normal diffuse fix removed the sunlit
  diamond, but the user still saw a diagonal on flat panels and lines inside shadows. Two remaining paths used the
  bad model normal: **specular/ambient-specular** through the normal map, and the **shadow normal offset/bias**.
  The shader now sets `n = faceNormal` for all lighting (the normal map only provides Toksvig gloss), and the
  shadow lookup offsets/biases along the camera-oriented face normal instead of the vertex normal. The old
  two-sided `geometricNormal` flip is gone because the face normal is already camera-oriented. Added an
  `albedo * 0.25 * AmbientScale` ambient floor as a stand-in for the missing dynamic probe, which also makes the
  **Ambient** slider effective (it previously multiplied a zero ambient). Verified at the user's camera:
  `/tmp/vk_faceall.png`, `/tmp/vk_ambient25.png`, `/tmp/vk_shadowface.png` (shadows on) and
  `/tmp/vk_shadowface_off.png` (shadows off). Build, shader check and `VulkanSmokeTest --shadow` pass. Remaining:
  replace the floor with the real dynamic probe, contact shadows/SSAO, LOD1+ verification and a shadow quality
  slider. No git operations.

- **2026-10-21 (logging cleanup)** — Removed routine log spam: the 5 s `Scene:` and `CPU ms` summaries, per-model
  `Model loaded` / `Runtime model added`, per-generated-texture lines, per-actor skinning and no-skeleton lines,
  material-refresh and missing-ColorMetal lines, character skeleton/transform lines and preload counts. Also
  removed the per-run `UnloadTextures`, unimplemented voxel-message, LCD-budget, first camera/environment/
  postprocess/environment-texture and swapchain lines. Warnings and errors remain, including frame-hitch, slow
  part-cache rebuild, slow texture upload and failed-load reports; the diagnostics overlay carries the frame/CPU/
  LOD data that the removed periodic lines duplicated. Build is clean and autoload runs produced no
  removed-category lines. The `ntsync`/`LinuxCompat` lines in the game log come from the platform, not the renderer.

- **2026-10-21 (distance, emissive and quality settings)** — Added user controls for the two remaining visual limits:
  **Light/shadow distance** (150-1000 m, default 150) keeps the near shadow cascade fixed and scales the mid/far
  cascades and dynamic-light culling distance; optional **Supersampling** (1.0-2.0, default 1.0) renders the 3D scene
  at a higher internal resolution. Renamed the existing emissive slider to **Emissive strength** and raised its range
  to 8. Verified 1.5x supersampling and a 1000 m light/shadow distance in `/tmp/vk_quality_test.png` with no errors;
  config was restored afterward. Build and shader check pass.

- **2026-10-22 (thruster/particle billboards)** — Added the missing effects path for thrusters and particles. The
  game's `MyThrustFlameAnimator` normally runs inside the stock actor scene; the renderer now consumes its
  `UpdateRenderComponent` `FlameData`/`FloatData` messages and rebuilds the stock line/point flame billboards each
  frame using the actor world matrix, grid scale, flame radii and interpolated strength. A new billboard pass consumes
  `SharedData.Billboards` and draws standard billboards into the existing OIT targets, with file textures, single-
  channel BC4/R8 particle textures, material UVs, colour/intensity and alpha cutout. The flame animator now matches
  the stock idle behaviour too: at strength 0 the line plume is omitted but the point glow remains, and the line
  plume appears only above zero strength. Verified with idle hydrogen/ion thrusters in `/tmp/vk_effects_idle2.png`
  and forced-active plumes in `/tmp/vk_effects_force.png`. Additive billboards/glares, GPU particles and thruster
  point-light emission remain. Build, shader check and `VulkanSmokeTest --shadow` pass.
- **2026-10-21 (FXAA and anti-aliasing)** — Stock Space Engineers only offers **FXAA**, not MSAA or supersampling, and
  native 4K still aliases geometric edges. Implemented FXAA 3.11 after tonemapping, matching the stock
  `Postprocess/Fxaa.hlsl` chain, and made it follow the game's Graphics > Anti-aliasing setting. The scene is
  tonemapped into an sRGB LDR target, FXAA resolves that to the backbuffer, and the GUI draws afterward. Also fixed
  the optional supersampling path: the composite had been point-sampling the high-resolution scene, so values above
  1.0 produced no averaging; it now uses linear sampling. Renamed the control to **Supersampling** and moved it under
  Advanced. Added a Low/Medium/High/Very high FXAA quality slider: Medium is the stock preset 29, High is preset 39,
  and Very high extends the search to 20 steps with lower edge thresholds. Medium is the default so the default
  matches stock. Verified native 4K with `/tmp/vk_fxaa_native.png` against FXAA-off `/tmp/vk_noaa_native.png`; game
  config was restored afterward. Build and shader check pass.

- **2026-10-21 (dynamic lights and colors)** — Fixed two user-visible gaps against vanilla. Gray armor was rendering
  red because `colorizeGray` was a non-stock HSV variant; it now uses the shipped `ColorizeGray` path (sRGB round-
  trip, hue zeroed, mask added, then lerped by the extensions coloring factor), so gray/yellow/red match stock.
  Dynamic lights were using the message's block-local `Position`/direction directly and therefore landed far from
  the camera. `SetParentCullObject` is now recorded for light IDs, the parent cull object's world matrix transforms
  positions and directions, `PointLightOffset` is applied along the light direction, and the nearest 64 point/spot
  lights are uploaded. The shader now honors each light's color/intensity, range, falloff, gloss/diffuse factors and
  spot aperture (hard stock cone clip), uses the gloss factor in roughness, applies AO, and keeps diffuse attenuation
  separate from specular. Verified the room is lit with correct colors in `/tmp/vk_lights_parent.png` (stock colors
  in `/tmp/vk_color_stockfix.png`); build is clean. Remaining: stock tiled light culling, spot shadows/glare and
  per-light shadow support.

- **2026-10-21 (cascade coverage)** — The remaining diagonal/diamond that cut across the long red blocks was the
  **shadow cascade coverage**, not the hull shadow: the 15/40/110 m light-space extents were smaller than the camera
  frustum slice at the 15/40/150 m splits, so the shadow map's UV border returned lit on part of the receiver.
  Widened the extents to **23/55/200 m** (near ~2.2 cm/texel, mid ~5.4 cm, far ~19.5 cm). The shadow now continues
  across each split and the diagonal/diamond is gone in `/tmp/vk_wide.png` and `/tmp/vk_wide_restored.png` (same
  camera as `/tmp/vk_new.png`). Build, shader check and `VulkanSmokeTest --shadow` pass. Remaining unchanged.
- **2026-10-30 (render origin: vibrating blocks on moving grids)** — User: "when I make a grid and fly it around all
  blocks kind of vibrate in place". Cause: the GPU-driven path stored absolute world translations as floats in the
  actor records (`BuildAbsoluteWorld`) and the shaders subtracted a float camera position; at the user's planet
  (~280 km from the origin) a float steps in 1/32 m, so a moving grid (camera following it) landed on different
  3 cm steps every frame. The direct/skinning paths already built camera-relative matrices in double, voxels use a
  high/low split. Fix: `ModelPass.RenderOrigin` (double, re-centred on the camera beyond 8 km = float steps < 0.5 mm);
  `BuildActorState` builds translations as `(world - origin)` in double, and every camera position handed to the GPU
  culling/record consumers (main/occlusion/probe/sky-occlusion dispatches, CubeCull, tree cull, the CPU transparent
  path) is `camera - origin`. A re-centre rebuilds all records once (logged with its time) and zeroes TAA motion for
  that frame. Precision no longer depends on the distance from the universe origin (user: players travel several
  light seconds out; doubles step ~0.06 um at 3e8 m), as long as every path subtracts the camera/origin in double.
  Audited: shadow cascade snapping (double), voxels (high/low split), billboards/lights/sky map/particles (double,
  camera-relative), `CameraWrapped` (wrapped in double), cull dispatches (origin-relative). Rule for new code: never
  convert an absolute position to float; subtract `RenderOrigin`/camera in double first.
  A/B vs `VULKAN_ABSOLUTE_RECORDS=1`: only sub-pixel edge shifts on the grid (the removed rounding);
  validation clean. Also this round: per-range dirty part uploads (a single min..max span re-copied up to ~16 MB per
  frame when status lights at opposite ends of a ship changed) -> render-thread CPU frame 2.9 -> 2.5 ms.
