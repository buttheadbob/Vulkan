cmake_minimum_required(VERSION 3.20)
project(fsr3vk C CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

set(FFX_SDK_DIR "" CACHE PATH "FidelityFX SDK 1.1.4 source directory")
set(FSR3_GENERATED_DIR "" CACHE PATH "Directory containing the generated fsr3_fixed_blobs_{fp32,fp16}.h")
if(NOT EXISTS "${FFX_SDK_DIR}/sdk/include/FidelityFX/host/ffx_fsr3upscaler.h")
    message(FATAL_ERROR "Set FFX_SDK_DIR to an extracted FidelityFX-SDK-1.1.4 tree")
endif()
if(NOT EXISTS "${FSR3_GENERATED_DIR}/fsr3_fixed_blobs_fp32.h" OR
   NOT EXISTS "${FSR3_GENERATED_DIR}/fsr3_fixed_blobs_fp16.h")
    message(FATAL_ERROR "Run gen_fsr_blobs.py fp32/fp16 first (FSR3_GENERATED_DIR is missing the generated headers)")
endif()

find_package(Vulkan REQUIRED)

file(GLOB SDK_SHARED "${FFX_SDK_DIR}/sdk/src/shared/*.cpp")
add_library(fsr3vk SHARED
    "${FFX_SDK_DIR}/sdk/src/components/fsr3upscaler/ffx_fsr3upscaler.cpp"
    "${FFX_SDK_DIR}/sdk/src/backends/vk/ffx_vk.cpp"
    "${FFX_SDK_DIR}/sdk/src/backends/shared/ffx_shader_blobs.cpp"
    ${SDK_SHARED}
    fsr3_fixed_blobs.cpp
    fsr3_shim.cpp
)

target_include_directories(fsr3vk PRIVATE
    "${FFX_SDK_DIR}/sdk/include"
    "${FFX_SDK_DIR}/sdk/src/shared"
    "${FFX_SDK_DIR}/sdk/src/components/fsr3upscaler"
    "${FFX_SDK_DIR}/sdk/src/backends/shared"
    "${FFX_SDK_DIR}/sdk/src/backends/vk"
    "${FSR3_GENERATED_DIR}"
    "${CMAKE_CURRENT_SOURCE_DIR}"
)
target_compile_definitions(fsr3vk PRIVATE FFX_FSR3UPSCALER=1)
# -O0: the 1.1.4 Vulkan backend's effect-context setup is miscompiled by GCC 15 at -O3 (crashes in
# CreateBackendContextVK). The host code only records dispatches; the FSR shaders are SPIR-V and are optimized
# by the driver. Keep the forced portability header for the Windows CRT shims.
target_compile_options(fsr3vk PRIVATE -O0 -include "${CMAKE_CURRENT_SOURCE_DIR}/portability.h")
target_link_libraries(fsr3vk PRIVATE Vulkan::Vulkan dl pthread)
set_target_properties(fsr3vk PROPERTIES OUTPUT_NAME amdfidelityfx_fsr3_vk)
