using System;
using ClientPlugin.Render.Models;
using VRageMath;
using VRageRender;
using VRageRender.Messages;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Highlight geometry (HighlightPass): stock MyHighlight draws the highlighted actor's LOD0 parts, or only the named
// MWM sections (e.g. one button of a button panel), without depth test into the outline mask. Direct draws: only a
// handful of actors are highlighted at a time.
internal sealed unsafe partial class ModelPass
{
    // Draws actor (or, for a model-less actor such as a manual cull object, its direct children) with the bound
    // highlight pipeline. section: MWM section name, null = every part. instance: instance index within the
    // actor's instance range, -1 = all. Returns the number of draws.
    public int DrawHighlight(VkCommandBuffer commands, SceneActors actors, SceneActor actor, string section,
        int instance, Vector4 color, Vector3D cameraPosition, ulong frameConstants)
    {
        if (actor == null || !actor.Visible)
            return 0;

        var model = actor.Model != null ? models.Get(actor.Model) : null;
        if (model == null)
        {
            if (actor.Model != null)
                return 0;
            var draws = 0;
            foreach (var child in actors.All)
            {
                if (child.ParentId == actor.Id && child != actor && child.Model != null)
                    draws += DrawHighlight(commands, actors, child, section, instance, color, cameraPosition,
                        frameConstants);
            }
            return draws;
        }

        var lod = model.Lods[0];
        if (lod?.Vertices is not { DeviceAddress: not 0 } || lod.Indices is not { DeviceAddress: not 0 })
            return 0;

        (int IndexStart, int IndexCount)[] ranges = null;
        if (!string.IsNullOrEmpty(section))
        {
            // Stock: a section the model does not have draws nothing.
            if (lod.Sections == null || !lod.Sections.TryGetValue(section, out ranges))
                return 0;
        }

        InstanceBuffer instances = null;
        var instanceStart = 0;
        var instanceCount = 1;
        var flags = 0u;
        if (actor.HasInstances)
        {
            instances = instanceBuffers.Get(actor.InstanceBufferId);
            if (instances?.Buffer == null ||
                (instances.Type != MyRenderInstanceBufferType.Cube && instances.Type != MyRenderInstanceBufferType.Generic))
                return 0;
            instanceStart = actor.InstanceStart;
            instanceCount = Math.Min(actor.InstanceCount, instances.Count - instanceStart);
            if (instance >= 0)
            {
                if (instance >= instanceCount)
                    return 0;
                instanceStart += instance;
                instanceCount = 1;
            }
            if (instanceCount <= 0)
                return 0;
            flags = DrawMaterial.Instanced |
                    (instances.Type == MyRenderInstanceBufferType.Generic ? DrawMaterial.GenericInstanced : 0u);
        }

        var materialAllocation = context.Transient.Allocate<DrawMaterial>();
        materialAllocation.As<DrawMaterial>() = new DrawMaterial { ColorMulEmissive = Vector4.One, Flags = flags };

        var verticesAddress = lod.Vertices.DeviceAddress;
        var skinned = lod.Skinned && actor.SkinnedVertexAddress != 0;
        if (skinned)
            verticesAddress = actor.SkinnedVertexAddress;

        var api = context.Device.Api;
        api.vkCmdBindIndexBuffer(commands, lod.Indices.Handle, 0, VkIndexType.Uint32);
        var staticCount = actor.StaticMatrices?.Length ?? 1;
        var world = actor.StaticMatrices == null
            ? BuildWorld(actorsWorld(actors, actor), actor.Scale, cameraPosition)
            : default;
        var drawCount = 0;
        for (var s = 0; s < staticCount; s++)
        {
            // The skinning compute already applied the world matrix (camera-relative).
            var matrix = skinned ? Matrix.Identity
                : actor.StaticMatrices != null ? BuildStaticWorld(actor, cameraPosition, s) : world;
            var worldT = Matrix.Transpose(matrix);
            var push = new ModelPushConstants
            {
                World0 = new Vector4(worldT.M11, worldT.M12, worldT.M13, worldT.M14),
                World1 = new Vector4(worldT.M21, worldT.M22, worldT.M23, worldT.M24),
                World2 = new Vector4(worldT.M31, worldT.M32, worldT.M33, worldT.M34),
                World3 = new Vector4(worldT.M41, worldT.M42, worldT.M43, worldT.M44),
                ColorMaskHsv = color,
                Frame = frameConstants,
                Material = materialAllocation.Address,
                Vertices = verticesAddress,
                Instances = instances?.Buffer.DeviceAddress ?? 0,
                InstanceStart = (uint)instanceStart,
            };
            api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
                (uint)sizeof(ModelPushConstants), &push);

            if (ranges != null)
            {
                foreach (var range in ranges)
                {
                    if (range.IndexCount <= 0)
                        continue;
                    api.vkCmdDrawIndexed(commands, (uint)range.IndexCount, (uint)instanceCount, (uint)range.IndexStart, 0, 0);
                    drawCount++;
                }
                continue;
            }

            foreach (var part in lod.Parts)
            {
                if (part.IndexCount == 0 ||
                    (SceneActors.GetMaterialFlags(actor, part.MaterialName) & RenderFlags.Visible) == 0)
                    continue;
                api.vkCmdDrawIndexed(commands, (uint)part.IndexCount, (uint)instanceCount, (uint)part.IndexStart, 0, 0);
                drawCount++;
            }
        }

        return drawCount;

        static MatrixD actorsWorld(SceneActors a, SceneActor x) => a.GetWorldMatrix(x);
    }
}
