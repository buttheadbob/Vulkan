using System;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Space background drawn into the HDR scene target before geometry. It has no depth interaction;
// the depth format matches the scene pass so the pipeline is compatible with the same rendering info.
internal sealed unsafe class SkyboxPass : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Frame;
        public uint SkyFog;
    }

    private readonly GpuContext context;
    private readonly VkPipeline pipeline;
    private readonly VkPipeline probePipeline;

    public SkyboxPass(GpuContext context, VkSampleCountFlags samples)
    {
        this.context = context;
        pipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Skybox.Code.ToArray(),
            VertexEntry = ShaderBytecode.Skybox.VertexMain,
            FragmentEntry = ShaderBytecode.Skybox.FragmentMain,
            ColorFormats = SceneTargets.MainColorFormats,
            BlendStates = [GraphicsPipelineBuilder.Opaque, GraphicsPipelineBuilder.Opaque, GraphicsPipelineBuilder.Opaque,
                SceneTargets.NoColorWrite],
            DepthFormat = SceneTargets.DepthFormat,
            Samples = samples,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
        }.Build(context, "skybox");

        // Probe faces are single-sample; the main scene may use MSAA.
        probePipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Skybox.Code.ToArray(),
            VertexEntry = ShaderBytecode.Skybox.VertexMain,
            FragmentEntry = ShaderBytecode.Skybox.FragmentMain,
            ColorFormats = [SceneTargets.ColorFormat, SceneTargets.GBufferFormat, SceneTargets.GBufferFormat],
            DepthFormat = SceneTargets.DepthFormat,
            Samples = VkSampleCountFlags.Count1,
            DepthTest = false,
            DepthWrite = false,
            CullMode = VkCullModeFlags.None,
        }.Build(context, "skybox-probe");
    }

    // probe: reflection probe faces (three attachments); otherwise the main scene pass, which is also single-sample
    // when TAA replaces MSAA.
    public void Record(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants, bool probe = false)
    {
        var api = context.Device.Api;
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, probe ? probePipeline : pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);

        var viewport = new VkViewport(0, 0, targets.Extent.width, targets.Extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, targets.Extent.width, targets.Extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);

        var push = new PushConstants { Frame = frameConstants, SkyFog = probe ? 0u : 1u };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All,
            0, (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 3, 1, 0, 0);
    }

    public void Dispose()
    {
        var api = context.Device.Api;
        var handle = pipeline;
        var probe = probePipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(handle, null);
            api.vkDestroyPipeline(probe, null);
        });
    }
}
