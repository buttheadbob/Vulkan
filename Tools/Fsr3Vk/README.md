# AMD FSR 3.1 Vulkan bridge (Linux)

`ClientPlugin/Render/Scene/AmdFsrUpscaler.cs` loads `libamdfidelityfx_fsr3_vk.so` from the plugin folder (or
`<Pulsar>/Local/Vulkan`) and feeds it the B1 HDR contract: linear HDR color, reverse-Z depth, render-resolution
motion vectors, the 1×1 exposure, and the OIT reactive mask. The output is linear HDR and goes through the normal
tonemap pass; the HUD is drawn after it.

The bridge wraps the **MIT FidelityFX SDK 1.1.4 FSR 3.1.6** upscaler. The current AMD FSR SDK 2.4 "Redstone" ships
the unified loader/provider (FSR 4.1 / 3.1.6 selection) only as signed Windows DLLs (`ffx_api_loader.h` rejects
non-Windows). Linux therefore uses the open 3.1 provider; the Windows bridge will expose the same C ABI and load
`amd_fidelityfx_loader_vk.dll`, so the renderer code and the **AMD FSR** setting stay provider-agnostic. FSR 4 on
Linux remains unavailable until AMD ships a Linux loader/provider.

## Build

Prereqs: CMake, a C++17 compiler, Vulkan headers, Python 3, and `glslangValidator` (Ubuntu: `sudo apt install
glslang-tools`; alternatively set `GLSLANG=/path/to/glslangValidator`).

```sh
Tools/Fsr3Vk/build.sh
```

The script downloads FidelityFX SDK 1.1.4 into `.cache`, applies the Linux/Vulkan-core patches (UTF conversion,
Vulkan 1.1 `vkGetBufferMemoryRequirements2` fallback, context size), compiles the 10 FSR shader passes with glslang
into fixed SPIR-V blobs, and builds the bridge. The result is copied to `ClientPlugin/Native/linux-x64/` and the
plugin deploy step puts it next to `plugin.dll`.

Set `FSR3_INSTALL_PULSAR=1` to also copy it directly into `~/.local/share/PulsarRelease/Local/Vulkan/`.

Without a system glslang, extract it locally (`apt-get download glslang-tools && dpkg-deb -x glslang-tools_*.deb
<dir>`) and run `GLSLANG=<dir>/usr/bin/glslangValidator Tools/Fsr3Vk/build.sh`; if glslang is missing entirely the
script reuses the blobs in `build/generated`. `FSR3_REPROJECT_LANCZOS=<0|1|2>` selects the history-reprojection
kernel (default 0, exact Lanczos).

Pitfalls fixed 2026-12-17 (all were silent until the Khronos validation layer ran): the C ABI's image `format` is a
**VkFormat** (hand-copied `FfxSurfaceFormat` numbers were off by one and FSR read motion vectors/depth/exposure/
reactive as other formats); the SDK backend's `findMemoryTypeIndex` picked RADV's `DEVICE_COHERENT|UNCACHED_AMD`
type for every FSR texture (patched: first non-AMD-coherent device-local type); the Lanczos **LUT** reprojection
(type 1) blurred the history every frame on Linux (the exact type 0 is the default now; it is also steadier in
motion than the type 2 polynomial); the shared images need
`TRANSFER_DST` (FSR clears the reconstructed depth); the SDK GLSL declared `rw_luma_history` as rgba8 (patched to
rgba16f). `fsr3_set_constant(handle, key, value)` exposes the FSR 3.1 tuning keys (velocity factor, reactiveness,
shading change, accumulation per frame, minimum disocclusion).

The host library is compiled with `-O0`: GCC 15 miscompiles the 1.1.4 effect-context setup at `-O3` and it crashes
in `CreateBackendContextVK`. The FSR shaders are SPIR-V and are optimized by the driver; the host code only records
dispatches, so this costs no measurable time.

## Runtime

- Settings: **Upscaler → Amd Fsr** (Upscaling must be above Off; restart not needed).
- Test override: `VULKAN_UPSCALER=fsr` (or `taau`), `VULKAN_UPSCALING=0..3`.
- If the native library is missing, the renderer logs a warning and falls back to the built-in TAAU.

Measured at 4K on the RADV RX 7900 XTX cruiser view (GPU ms for the FSR stage / total):

| Mode | FSR | Total |
|---|---|---|
| Native AA | 1.96 (1.40 after the 2026-12-17 memory-type fix) | 23.72 |
| Quality (67 %) | 1.13 | 14.83 |
| Balanced (59 %) | 1.00 | 13.30 |
| Performance (50 %) | 0.85 | 11.60 |

The built-in TAAU totals 12.5–21.5 ms in the same view; FSR costs ~0.7–1.0 ms more but keeps thin grid lines and
edges sharp (edge-energy 5.61 vs 4.73 at Balanced against 7.93 native).

## License

The bridge is a derivative of the FidelityFX SDK; see `LICENSE-FidelityFX.txt` (MIT). The shim and build scripts in
this folder are part of the plugin and use the same license.
