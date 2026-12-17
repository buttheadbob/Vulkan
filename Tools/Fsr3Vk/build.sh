#!/usr/bin/env bash
# Builds the Linux AMD FSR 3.1 Vulkan bridge used by ClientPlugin/Render/Scene/AmdFsrUpscaler.cs.
#
# The bridge wraps the MIT FidelityFX SDK 1.1.4 FSR3 upscaler. The current AMD FSR 2.4 unified loader (FSR 4 / 3.1
# provider selection) ships as signed Windows DLLs only; Windows will use the same bridge ABI with the loader DLL.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$ROOT/../.." && pwd)"
SDK_VERSION="1.1.4"
CACHE="${FSR3_CACHE:-$ROOT/.cache}"
SDK_DIR="${FFX_SDK_DIR:-$CACHE/FidelityFX-SDK-$SDK_VERSION}"
BUILD_DIR="${FSR3_BUILD_DIR:-$ROOT/build}"
GENERATED="$BUILD_DIR/generated"
GLSLANG="${GLSLANG:-$(command -v glslangValidator || true)}"

if [[ -z "$GLSLANG" ]]; then
    if [[ -f "$GENERATED/fsr3_fixed_blobs_fp32.h" && -f "$GENERATED/fsr3_fixed_blobs_fp16.h" ]]; then
        echo "glslangValidator not found: reusing the generated shader blobs in $GENERATED"
    else
        echo "glslangValidator not found. Install glslang-tools (Ubuntu: sudo apt install glslang-tools) or set GLSLANG=." >&2
        exit 1
    fi
fi

if [[ ! -d "$SDK_DIR" ]]; then
    mkdir -p "$CACHE"
    TARBALL="$CACHE/FidelityFX-SDK-$SDK_VERSION.tar.gz"
    if [[ ! -f "$TARBALL" ]]; then
        echo "Downloading FidelityFX SDK $SDK_VERSION..."
        curl -L --fail --retry 3 -o "$TARBALL" \
            "https://github.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/archive/refs/tags/v$SDK_VERSION.tar.gz"
    fi
    tar -xzf "$TARBALL" -C "$CACHE"
    SDK_DIR="$CACHE/FidelityFX-SDK-$SDK_VERSION"
fi

# --- Patches required for GCC/Linux and Vulkan 1.1+ core-only devices -------------------------------------------
python3 - "$SDK_DIR" <<'PY'
import sys
sdk = sys.argv[1]

def patch(path, old, new):
    with open(path, 'r') as f:
        text = f.read()
    if new in text:
        return
    if old not in text:
        raise SystemExit(f'patch target not found in {path}')
    with open(path, 'w') as f:
        f.write(text.replace(old, new, 1))

types = f'{sdk}/sdk/include/FidelityFX/host/ffx_types.h'
patch(types,
      '#define FFX_SDK_DEFAULT_CONTEXT_SIZE (1024 * 128)',
      '#define FFX_SDK_DEFAULT_CONTEXT_SIZE (1024 * 256)')

vk = f'{sdk}/sdk/src/backends/vk/ffx_vk.cpp'
patch(vk,
'''void ConvertUTF8ToUTF16(const char* inputName, wchar_t* outputBuffer, size_t outputLen)
{
    memset(outputBuffer, 0, outputLen * sizeof(wchar_t));
    std::wstring_convert<std::codecvt_utf8<wchar_t>, wchar_t> converter;
    wcscpy_s(outputBuffer, outputLen, converter.from_bytes(inputName).c_str());
}
void ConvertUTF16ToUTF8(const wchar_t* inputName, char* outputBuffer, size_t outputLen)
{
    memset(outputBuffer, 0, outputLen * sizeof(char));
    std::wstring_convert<std::codecvt_utf8<wchar_t>, wchar_t> converter;
    strcpy_s(outputBuffer, outputLen, converter.to_bytes(inputName).c_str());
}''',
'''void ConvertUTF8ToUTF16(const char* inputName, wchar_t* outputBuffer, size_t outputLen)
{
    memset(outputBuffer, 0, outputLen * sizeof(wchar_t));
    size_t i = 0;
    for (; inputName && inputName[i] && i + 1 < outputLen; ++i)
        outputBuffer[i] = static_cast<wchar_t>(static_cast<unsigned char>(inputName[i]));
}
void ConvertUTF16ToUTF8(const wchar_t* inputName, char* outputBuffer, size_t outputLen)
{
    memset(outputBuffer, 0, outputLen * sizeof(char));
    size_t i = 0;
    for (; inputName && inputName[i] && i + 1 < outputLen; ++i)
        outputBuffer[i] = static_cast<char>(inputName[i]);
}''')

patch(vk,
'''        backendContext->vkFunctionTable.vkGetBufferMemoryRequirements2KHR = (PFN_vkGetBufferMemoryRequirements2KHR)vkDeviceContext->vkDeviceProcAddr(backendContext->device, "vkGetBufferMemoryRequirements2KHR");''',
'''        backendContext->vkFunctionTable.vkGetBufferMemoryRequirements2KHR = (PFN_vkGetBufferMemoryRequirements2KHR)vkDeviceContext->vkDeviceProcAddr(backendContext->device, "vkGetBufferMemoryRequirements2KHR");
        // Vulkan 1.1 core alias: the KHR entry point is only returned when the extension is enabled, but the backend
        // probes support by enumerating the device's available extensions. Fall back to the core name.
        if (!backendContext->vkFunctionTable.vkGetBufferMemoryRequirements2KHR)
            backendContext->vkFunctionTable.vkGetBufferMemoryRequirements2KHR = (PFN_vkGetBufferMemoryRequirements2KHR)vkDeviceContext->vkDeviceProcAddr(backendContext->device, "vkGetBufferMemoryRequirements2");''')

# The backend kept the LAST matching memory type for device-local requests; on RADV that is the
# DEVICE_COHERENT_AMD | DEVICE_UNCACHED_AMD type, so every FSR texture lived in uncached VRAM (slow, and invalid
# without the deviceCoherentMemory feature). Skip the AMD coherent/uncached types and keep the first match.
patch(vk,
'''        if ((memRequirements.memoryTypeBits & (1 << i)) && (memProperties.memoryTypes[i].propertyFlags & requestedProperties)) {

            // if just device-local memory is requested, make sure this is the invisible heap to prevent over-subscribing the local heap
            if (requestedProperties == VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT && (memProperties.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
                continue;

            bestCandidate = i;''',
'''        if ((memRequirements.memoryTypeBits & (1 << i)) && (memProperties.memoryTypes[i].propertyFlags & requestedProperties)) {

            // if just device-local memory is requested, make sure this is the invisible heap to prevent over-subscribing the local heap
            if (requestedProperties == VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT && (memProperties.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
                continue;
            // AMD device-coherent/uncached types bypass the GPU caches (and need the deviceCoherentMemory feature).
            if (memProperties.memoryTypes[i].propertyFlags & (VK_MEMORY_PROPERTY_DEVICE_COHERENT_BIT_AMD | VK_MEMORY_PROPERTY_DEVICE_UNCACHED_BIT_AMD))
                continue;
            // Keep the first (fastest) match for device-local requests.
            if (bestCandidate != UINT32_MAX && !(requestedProperties & VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT))
                continue;

            bestCandidate = i;''')

# SDK 1.1.4 GLSL declares the luma history UAV as rgba8 while the resource is R16G16B16A16_FLOAT (validation:
# "OpTypeImage Format Rgba8 doesn't match the VkImageView format"); declare the real format.
callbacks = f'{sdk}/sdk/include/FidelityFX/gpu/fsr3upscaler/ffx_fsr3upscaler_callbacks_glsl.h'
patch(callbacks,
      'layout (set = 0, binding = FSR3UPSCALER_BIND_UAV_LUMA_HISTORY, rgba8) uniform image2D  rw_luma_history;',
      'layout (set = 0, binding = FSR3UPSCALER_BIND_UAV_LUMA_HISTORY, rgba16f) uniform image2D  rw_luma_history;')

fsr = f'{sdk}/sdk/src/components/fsr3upscaler/ffx_fsr3upscaler.cpp'
patch(fsr,
'''    const uint32_t waveLaneCountMin = capabilities.waveLaneCountMin;
    const uint32_t waveLaneCountMax = capabilities.waveLaneCountMax;
    if (waveLaneCountMin == 32 && waveLaneCountMax == 64)
    {
        useLut         = true;
        canForceWave64 = haveShaderModel66;
    }
    else
    {
        canForceWave64 = false;
    }''',
'''    const uint32_t waveLaneCountMin = capabilities.waveLaneCountMin;
    const uint32_t waveLaneCountMax = capabilities.waveLaneCountMax;
    if (waveLaneCountMin == 32 && waveLaneCountMax == 64)
    {
        useLut         = true;
        canForceWave64 = haveShaderModel66;
    }
    else
    {
        canForceWave64 = false;
    }
    // The Linux bridge ships LUT Lanczos / wave32 shader permutations in both 32-bit and FP16 math. The FP16
    // permutation is built but currently disabled: on RADV it triggers a GPU hang after context creation in this
    // integration. The 32-bit permutation is the verified path.
    useLut = true;
    canForceWave64 = false;
    supportedFP16 = false;''')
PY

mkdir -p "$GENERATED"
if [[ -n "$GLSLANG" ]]; then
    python3 "$ROOT/gen_fsr_blobs.py" "$SDK_DIR" "$GENERATED" "$GLSLANG" fp32
    python3 "$ROOT/gen_fsr_blobs.py" "$SDK_DIR" "$GENERATED" "$GLSLANG" fp16
fi

cmake -S "$ROOT" -B "$BUILD_DIR" \
    -DFFX_SDK_DIR="$SDK_DIR" \
    -DFSR3_GENERATED_DIR="$GENERATED" \
    -DCMAKE_BUILD_TYPE=RelWithDebInfo
cmake --build "$BUILD_DIR" -j"$(nproc)"

OUT="$BUILD_DIR/libamdfidelityfx_fsr3_vk.so"
DEST="$REPO/ClientPlugin/Native/linux-x64"
mkdir -p "$DEST"
cp "$OUT" "$DEST/"
echo "Installed $DEST/libamdfidelityfx_fsr3_vk.so"

if [[ "${FSR3_INSTALL_PULSAR:-0}" == "1" ]]; then
    PULSAR_LOCAL="${PULSAR_LOCAL:-$HOME/.local/share/PulsarRelease/Local/Vulkan}"
    mkdir -p "$PULSAR_LOCAL"
    cp "$OUT" "$PULSAR_LOCAL/"
    echo "Installed $PULSAR_LOCAL/libamdfidelityfx_fsr3_vk.so"
fi
