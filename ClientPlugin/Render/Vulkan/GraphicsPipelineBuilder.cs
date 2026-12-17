using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace ClientPlugin.Render.Vulkan;

// Describes a graphics pipeline for dynamic rendering with the shared bindless pipeline layout.
// Viewport and scissor are always dynamic. No vertex input: vertex data is fetched through buffer device addresses.
internal sealed class GraphicsPipelineBuilder
{
    public VkSampleCountFlags Samples { get; init; } = VkSampleCountFlags.Count1;

    public ReadOnlyMemory<uint> Code { get; init; }           // SPIR-V module from ShaderBytecode
    public string VertexEntry { get; init; }
    // VertexEntry is a mesh-shader entry (VK_EXT_mesh_shader): no vertex input / input assembly state.
    public bool MeshStage { get; init; }
    public string TaskEntry { get; init; }                    // optional task (amplification) stage before the mesh stage
    public string FragmentEntry { get; init; }                // null for depth-only pipelines
    public VkFormat[] ColorFormats { get; init; } = [];

    private static readonly bool LogPipelines = Environment.GetEnvironmentVariable("VULKAN_VALIDATION") == "1";
    public VkVertexInputBindingDescription[] VertexBindings { get; init; } = [];
    public VkVertexInputAttributeDescription[] VertexAttributes { get; init; } = [];
    public VkFormat DepthFormat { get; init; } = VkFormat.Undefined;
    public VkPrimitiveTopology Topology { get; init; } = VkPrimitiveTopology.TriangleList;
    public VkCullModeFlags CullMode { get; init; } = VkCullModeFlags.None;
    public VkFrontFace FrontFace { get; init; } = VkFrontFace.CounterClockwise;
    public bool DepthTest { get; init; }
    public bool DepthWrite { get; init; }
    public VkCompareOp DepthCompare { get; init; } = VkCompareOp.GreaterOrEqual; // Reverse Z
    public bool DepthBiasEnable { get; init; }
    public float DepthBiasConstant { get; init; }
    public float DepthBiasSlope { get; init; }
    public VkPipelineColorBlendAttachmentState Blend { get; init; } = Opaque;
    public VkPipelineColorBlendAttachmentState[] BlendStates { get; init; } // per color attachment; null = Blend for all

    public static readonly VkPipelineColorBlendAttachmentState Opaque = new()
    {
        blendEnable = false,
        colorWriteMask = VkColorComponentFlags.All,
    };

    public unsafe VkPipeline Build(GpuContext context, string debugName)
    {
        var api = context.Device.Api;
        var module = ShaderModule.Create(context.Device, Code.Span);

        try
        {
            using var names = new VkStringArray([VertexEntry, FragmentEntry ?? "", TaskEntry ?? ""]);
            var stages = stackalloc VkPipelineShaderStageCreateInfo[3];
            stages[0] = new VkPipelineShaderStageCreateInfo
            {
                stage = MeshStage ? VkShaderStageFlags.MeshEXT : VkShaderStageFlags.Vertex,
                module = module,
                pName = ((byte**)names)[0],
            };
            var stageCount = 1u;
            if (FragmentEntry != null)
                stages[stageCount++] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = module, pName = ((byte**)names)[1] };
            if (MeshStage && TaskEntry != null)
                stages[stageCount++] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.TaskEXT, module = module, pName = ((byte**)names)[2] };

            var vertexInput = new VkPipelineVertexInputStateCreateInfo
            {
                vertexBindingDescriptionCount = (uint)VertexBindings.Length,
                vertexAttributeDescriptionCount = (uint)VertexAttributes.Length,
            };
            var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = Topology };
            var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var rasterization = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill,
                cullMode = CullMode,
                frontFace = FrontFace,
                lineWidth = 1,
                depthBiasEnable = DepthBiasEnable,
                depthBiasConstantFactor = DepthBiasConstant,
                depthBiasSlopeFactor = DepthBiasSlope,
            };
            var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = Samples };
            var depthStencil = new VkPipelineDepthStencilStateCreateInfo
            {
                depthTestEnable = DepthTest,
                depthWriteEnable = DepthWrite,
                depthCompareOp = DepthCompare,
            };

            var attachments = stackalloc VkPipelineColorBlendAttachmentState[Math.Max(1, ColorFormats.Length)];
            for (var i = 0; i < ColorFormats.Length; i++)
                attachments[i] = BlendStates != null && i < BlendStates.Length ? BlendStates[i] : Blend;
            var colorBlend = new VkPipelineColorBlendStateCreateInfo
            {
                attachmentCount = (uint)ColorFormats.Length,
                pAttachments = ColorFormats.Length > 0 ? attachments : null,
            };

            var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
            var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };

            fixed (VkFormat* colorFormats = ColorFormats)
            fixed (VkVertexInputBindingDescription* bindings = VertexBindings)
            fixed (VkVertexInputAttributeDescription* attributes = VertexAttributes)
            {
                vertexInput.pVertexBindingDescriptions = bindings;
                vertexInput.pVertexAttributeDescriptions = attributes;
                var rendering = new VkPipelineRenderingCreateInfo
                {
                    colorAttachmentCount = (uint)ColorFormats.Length,
                    pColorAttachmentFormats = ColorFormats.Length > 0 ? colorFormats : null,
                    depthAttachmentFormat = DepthFormat,
                };

                var createInfo = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &rendering,
                    stageCount = stageCount,
                    pStages = stages,
                    pVertexInputState = MeshStage ? null : &vertexInput,
                    pInputAssemblyState = MeshStage ? null : &inputAssembly,
                    pViewportState = &viewportState,
                    pRasterizationState = &rasterization,
                    pMultisampleState = &multisample,
                    pDepthStencilState = &depthStencil,
                    pColorBlendState = &colorBlend,
                    pDynamicState = &dynamicState,
                    layout = context.Bindless.PipelineLayout,
                };

                VkPipeline pipeline;
                api.vkCreateGraphicsPipelines(context.Device.PipelineCache, 1, &createInfo, null, &pipeline).CheckResult($"vkCreateGraphicsPipelines ({debugName})");
                // Validation messages name pipelines by handle only: map them back to the debug names.
                if (LogPipelines)
                    RenderLog.Info($"Pipeline {debugName}: 0x{pipeline.Handle:x} ({ColorFormats.Length} colour attachments)");
                return pipeline;
            }
        }
        finally
        {
            api.vkDestroyShaderModule(module, null);
        }
    }
}
