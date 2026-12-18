using System;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Vulkan;

internal static unsafe class ComputePipeline
{
    // A compute pipeline with the shared bindless layout.
    public static VkPipeline Create(GpuContext context, ReadOnlySpan<uint> code, string entry, string name)
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, code);
        try
        {
            using var names = new VkStringArray([entry]);
            var createInfo = new VkComputePipelineCreateInfo
            {
                stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute,
                    module = module,
                    pName = ((byte**)names)[0],
                },
                layout = context.Bindless.PipelineLayout,
            };
            VkPipeline result;
            api.vkCreateComputePipelines(context.Device.PipelineCache, 1, &createInfo, null, &result)
                .CheckResult($"vkCreateComputePipelines ({name})");
            return result;
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }
}
