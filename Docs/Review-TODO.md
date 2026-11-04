# Review TODO (for the user's next review session)

Running list of things to check/decide after unattended sessions. Newest first. The detailed history is in
`Roadmap.md` (Session log, entries dated 2026-11-01); the older in-game checklist is its *User check list*. Remove items once
reviewed. Nothing below was verified by a human; every item was verified by automated captures against the stock DX11
renderer at an identical camera pose (recipe in `Roadmap.md`, *How to build, run and test*) and by log/validation checks.

## Session 2026-11-01 (long unattended session)

### Defaults that changed (check these first, they alter the normal look)
- [ ] **Terrain now appears in the reflection/ambient probe** (+0.1 ms): shaded surfaces (tree interiors, undersides, hulls near the
      ground) are darker and greener, closer to vanilla. `VULKAN_VOXEL_PROBE=0` for the old look. Please check ships low over terrain and
      reflections on glossy hulls for artefacts at the 3 km probe limit.
- [ ] **Glass** panes in vanilla reflect the ground much more strongly (dark green mirror) than ours (clearer); not calibrated yet.
- [ ] **Tree canopies are denser now (two-sided leaf cards):** leaf and branch cards were back-face culled (trees were see-through);
      stock draws them two-sided and so do we now. Check trees, bushes and shadows of trees; `VULKAN_NO_TWO_SIDED_MASK=1` shows the old look.
      Also new: the baked material AO now darkens the direct sun like vanilla (crevices and leaf interiors a bit darker).
- [ ] **Volumetric lighting is now Off by default** (it laid a milky haze over trees/terrain at 60-100 m that vanilla does not
      have: tree mean brightness 130 vs vanilla 64, 99 without it). Turn it on under Graphics > Vulkan Renderer > Lighting to
      evaluate the light shafts. It now only acts on geometry, not on the sky. *Decision:* do you want a shafts-only version
      (no uniform haze) as the default?
- [ ] **Ray-traced AO fix:** large areas of mid-distance terrain (about 100 m and beyond) could render black/very dark with
      the default ray-traced AO (Low); rays now start further out with distance. Look across hills and fields at 100-1000 m and
      check close contact AO under hulls/between blocks still looks as before.
- [ ] **Skybox orientation fixed:** the starfield/nebula was rotated the wrong way versus vanilla (correlation with the stock
      image -0.28 before, 0.996 after). Check space/night skies and sky reflections on hulls.
- [ ] **Atmosphere:** stock's density lookup table is now ported (no blue twilight glow at midnight), the sun glow is vanilla-sized
      (the Mie phase clamp made it ~2x too wide), 4 view steps like vanilla's High variant, and the sky pixels no longer get
      extra haze. Compare a clear day, a sunset and the night sky with vanilla. `VULKAN_NO_ATMOSPHERE_LUT=1` returns to the
      old integration.
- [ ] **Planets from space:** the planet limb is smooth now (stock "spherize" port: terrain bends toward the planet sphere with
      distance); before it had ragged cloud/terrain bumps. Distant mountains beyond 30 km bend slightly toward the horizon like vanilla.

### New features (all optional)
- [ ] **Contact shadows** (default 1.0): Graphics > Vulkan Renderer > Quality > Shadows > *Contact shadows*. Deeper between
      grass blades (~11 % darker), crisper junctions; check for shimmer on foliage edges and halos at silhouettes. Cost
      +0.1-0.25 ms at 4K. If you dislike it set the default to 0 in `Config.cs` (`contactShadows`).
- [ ] **Ray-traced global illumination** (default Off): Quality > Ray-traced global illumination (needs ray tracing; restart if the
      other RT features are off) + *strength*. Bounce light from sunlit ground/walls, emissive panels and lamp blocks lighting their
      surroundings at night (verified on the test ship: blue strips tint the deck). Cost at 4K: Low 2.3 ms, Medium 4.2 ms,
      High 7.6 ms. Affects models and terrain, not grass/decals yet; only a temporal filter (look for noise/ghosting while moving).

### Known bugs / open problems (found, not fixed)
- [ ] **Grass seen from above is ~2.8x too bright and flat** compared with vanilla (terrain alone matches within 2 %). At oblique
      angles it is within ~25 %. Ruled out: AO, ambient, sun scale, Enhanced foliage, blade tilt, atmosphere, blade shadows (vanilla
      has none). See the roadmap for the numbers. Contact shadows remove part of it.
- [ ] **Shaded surfaces** (deck, hull, tree interiors) are ~20-25 % brighter and bluer than vanilla with the same exposure (dynamic probe
      ambient; the static IBL is closer), and sunlit leaves are ~1.5x brighter/yellower than vanilla's.
- [ ] **Orbit views:** a lumpy blue sphere floats next to the planet in some views that vanilla does not draw. It only appears when
      ray-traced sun shadows or reflections are on (RTAO alone does not trigger it), on both voxel draw paths, and it is not
      the far LOD cells. Tell me if you see it in normal play and where.
- [ ] The vanilla **sun lens streak** (flare/glare system with occlusion queries) is not implemented.
- [ ] The probe/shadow/sky voxel views are not spherized (only the main view is).

### Decisions for you
- [ ] Grass/tree brightness: tell me whether grass in daylight looks too bright/flat to you compared with vanilla (it is the
      biggest remaining visible difference).
- [ ] Weather fog default is 0 (your earlier request) which makes rain look much clearer than vanilla's foggy rain; keep?

### Tooling added (keep)
- `VULKAN_TEST_POSE=log | x,y,z,tx,ty,tz,upx,upy,upz[,lift_m[,mode[,east_m]]]` identical game-side camera for stock-vs-Vulkan captures
  (modes: 0 horizontal, 1 up, 2 up 45, 3 down, 4 down 45, 5 toward the sun, 6 away; lift 2000000 = space). `VULKAN_TEST_FIXED_EXPOSURE`,
  `VULKAN_TEST_NO_GRASS`, `VULKAN_TEST_NO_SSAO`, `VULKAN_TEST_DAYTIME`, `VULKAN_TEST_WEATHER`.
- `VULKAN_RT_GI`, `VULKAN_GI_STRENGTH`, `VULKAN_CONTACT`, `VULKAN_SKY_SCALE`, `VULKAN_SKY_VARIANT`, `VULKAN_DEBUG_FOG`,
  `VULKAN_DEBUG_ATMOSPHERE`, `VULKAN_DEBUG_VOXEL_CELLS`, `VULKAN_DEBUG_VOXEL_MAXLOD`, `VULKAN_NO_ATMOSPHERE_LUT`.
- Debug views: 45 (contact shadows), 46/47 (GI positive/negative), 48 (unlit albedo, terrain and blades), 49 (no blade tilt),
  51 (full spherize), 52 (voxel cell LOD colours).
