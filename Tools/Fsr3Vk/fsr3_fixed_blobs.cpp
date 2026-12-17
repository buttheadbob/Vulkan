#include "fsr3_fixed_blobs_fp32.h"
#include "fsr3_fixed_blobs_fp16.h"
#include "blob_accessors/ffx_fsr3upscaler_shaderblobs.h"
#include <cstring>

FfxErrorCode fsr3UpscalerGetPermutationBlobByIndex(
    FfxFsr3UpscalerPass passId,
    uint32_t permutationOptions,
    FfxShaderBlob* outBlob)
{
    // FSR3UPSCALER_SHADER_PERMUTATION_ALLOW_FP16 (private enum in ffx_fsr3upscaler_private.h). The component only
    // sets this bit when its device capabilities report fp16Supported, so the selected blob always matches the
    // precision the effect context and shaders expect.
    const bool useFp16 = (permutationOptions & (1u << 7)) != 0;
    const FfxShaderBlob* blob = useFp16 ? fsr3blobs_fp16::GetBlob(passId) : fsr3blobs_fp32::GetBlob(passId);
    if (blob == nullptr)
        return FFX_ERROR_INVALID_ARGUMENT;
    memcpy(outBlob, blob, sizeof(FfxShaderBlob));
    return FFX_OK;
}

FfxErrorCode fsr3UpscalerIsWave64(uint32_t /*permutationOptions*/, bool& isWave64)
{
    isWave64 = false;
    return FFX_OK;
}
