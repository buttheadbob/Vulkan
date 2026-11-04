using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Textures;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

namespace ClientPlugin.Render.Scene;

// Screen-space decals (bullet holes, impact/explosion marks, wheel and foot tracks): port of stock MyScreenDecals'
// bookkeeping - per-material texture sets (RegisterDecalsMaterials), decal and trail queues with the definition's
// limits (SetDecalGlobals, high quality), least-recently-visible eviction, a 6 s fade on removal/expiry
// (TimeUntilLive vs the gameplay frame), the render-distance fade, deletion after 40 s off-screen, and decals bound
// to their parent actor's world matrix (or world-space ones). Drawing (Scene/Decal.slang) lights the decal in the
// shader because this renderer has no deferred lighting stage; see the shader header.
// VULKAN_NO_DECALS=1 disables drawing.
internal sealed unsafe class DecalPass : IDisposable
{
    private const long FadeMilliseconds = 6000;   // stock DECAL_FADE_DURATION
    private const float OffscreenMaxSeconds = 40f; // stock OFFSCREEN_MAX_TIME
    private const uint FlagColor = 1, FlagNormal = 2, FlagExtensions = 4, FlagAlphamask = 8;
    private static readonly bool Disabled = Environment.GetEnvironmentVariable("VULKAN_NO_DECALS") == "1";
    // VULKAN_DEBUG_DECALS=1: every 5 s, decal counts and why decals were not drawn.
    // =2 tints covered pixels, =3 shows normal-decal AO/ratio (Scene/Decal.slang).
    private static readonly bool DebugDecals = Environment.GetEnvironmentVariable("VULKAN_DEBUG_DECALS") is "1" or "2" or "3";
    private static readonly uint DebugTint = Environment.GetEnvironmentVariable("VULKAN_DEBUG_DECALS") switch
    {
        "2" => 1u,
        "3" => 2u,
        _ => 0u,
    };
    private long debugLog;
    private int created, rejectedCreate, noParent, farAway, noMaterial, loading, transparentSkipped;

    [StructLayout(LayoutKind.Sequential)]
    private struct DecalInstance
    {
        public Vector4 World0, World1, World2;
        public Vector4 Inverse0, Inverse1, Inverse2;
        public float Fade;
        public uint ColorMetal, NormalGloss, Extensions, Alphamask;
        public uint Flags;
        public uint Pad0, Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public ulong Decals;
        public ulong Frame;
        public uint DepthTexture;
        public uint GBufferTexture;
        public uint DebugMode;
        public uint Pad;
    }

    private sealed class Material
    {
        public TextureCache.Entry ColorMetal, NormalGloss, Extensions, Alphamask;
    }

    private sealed class Decal
    {
        public uint Id;
        public uint[] Parents;
        public MyDecalTopoData Topo;
        public MyDecalFlags Flags;
        public bool Trail;
        public string Material;
        public int MaterialIndex;
        public int TimeUntilLive;
        public float RenderSqDistance;
        public long FadeEnd = long.MaxValue; // ms since start; MaxValue = not fading
        public float Offscreen;
        public LinkedListNode<Decal> Node;
    }

    private readonly GpuContext context;
    private readonly TextureCache textures;
    private readonly VkPipeline colorPipeline;
    private readonly VkPipeline normalPipeline;
    private readonly VkPipeline glassPipeline;
    private readonly Dictionary<string, List<Material>> materials = new();
    private readonly LinkedList<Decal> decals = new();
    private readonly LinkedList<Decal> trails = new();
    private readonly Dictionary<uint, Decal> byId = new();
    private readonly Dictionary<uint, List<Decal>> byParent = new();
    private readonly List<DecalInstance> colorInstances = new();
    private readonly List<DecalInstance> normalInstances = new();
    private readonly List<DecalInstance> glassInstances = new();
    private bool prepared;
    private readonly List<Decal> visible = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private int[] queueSizes = [512, 1024, 4096];
    private int[] trailQueueSizes = [1024, 2048, 8192];
    private int gameplayFrame;
    private double lastFrameSeconds;

    public int Count => byId.Count;
    public int DrawnCount { get; private set; }

    public DecalPass(GpuContext context, TextureCache textures)
    {
        this.context = context;
        this.textures = textures;
        // Back faces only (front-face cull with the stock clockwise winding): every covered pixel is shaded once,
        // also with the camera inside the box. No depth attachment: the shader reads the scene depth itself.
        GraphicsPipelineBuilder Builder(string fragment, VkPipelineColorBlendAttachmentState blend) => new()
        {
            Code = ShaderBytecode.Decal.Code.ToArray(),
            VertexEntry = ShaderBytecode.Decal.VertexMain,
            FragmentEntry = fragment,
            ColorFormats = [SceneTargets.ColorFormat],
            CullMode = VkCullModeFlags.Front,
            FrontFace = VkFrontFace.Clockwise,
            Blend = blend,
        };
        // RGB only: the scene colour's alpha carries the sun-shadow factor for the composite's reflections.
        const VkColorComponentFlags rgb = VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B;
        colorPipeline = Builder(ShaderBytecode.Decal.FragmentColor, new VkPipelineColorBlendAttachmentState
        {
            blendEnable = true,
            srcColorBlendFactor = VkBlendFactor.One,
            dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
            colorBlendOp = VkBlendOp.Add,
            srcAlphaBlendFactor = VkBlendFactor.Zero,
            dstAlphaBlendFactor = VkBlendFactor.One,
            alphaBlendOp = VkBlendOp.Add,
            colorWriteMask = rgb,
        }).Build(context, "decal-color");
        normalPipeline = Builder(ShaderBytecode.Decal.FragmentNormal, new VkPipelineColorBlendAttachmentState
        {
            blendEnable = true,
            srcColorBlendFactor = VkBlendFactor.Zero,
            dstColorBlendFactor = VkBlendFactor.SrcColor,
            colorBlendOp = VkBlendOp.Add,
            srcAlphaBlendFactor = VkBlendFactor.Zero,
            dstAlphaBlendFactor = VkBlendFactor.One,
            alphaBlendOp = VkBlendOp.Add,
            colorWriteMask = rgb,
        }).Build(context, "decal-normal");
        // Glass decals (stock RENDER_TO_TRANSPARENT): projected onto the glass depth layer and written into the OIT
        // targets, so they composite with the glass.
        glassPipeline = new GraphicsPipelineBuilder
        {
            Code = ShaderBytecode.Decal.Code.ToArray(),
            VertexEntry = ShaderBytecode.Decal.VertexMain,
            FragmentEntry = ShaderBytecode.Decal.FragmentGlass,
            ColorFormats = [SceneTargets.OitAccumFormat, SceneTargets.OitRevealFormat],
            BlendStates = [BillboardPass.OitAccumBlend, BillboardPass.OitRevealBlend],
            CullMode = VkCullModeFlags.Front,
            FrontFace = VkFrontFace.Clockwise,
        }.Build(context, "decal-glass");
    }

    // Glass decals collected this frame (the caller renders the glass depth layer only when there are any).
    public bool HasGlassDecals => prepared && glassInstances.Count > 0;

    private long Now => clock.ElapsedMilliseconds;

    public void SetGameplayFrame(int frame) => gameplayFrame = frame;

    // Test camera (VULKAN_DEBUG_DECAL_CAMERA): position and outward normal of the most recently created decal.
    public bool TryGetNewest(SceneActors actors, out Vector3D position, out Vector3D normal)
    {
        position = default;
        normal = default;
        if (newest == null || !byId.ContainsKey(newest.Id))
            return false;
        MatrixD world = newest.Topo.MatrixCurrent;
        if ((newest.Flags & MyDecalFlags.World) == 0)
        {
            if (actors.Find(newest.Parents[0]) is not { } parent)
                return false;
            world = world * actors.GetWorldMatrix(parent);
        }
        position = newest.Topo.WorldPosition;
        normal = -Vector3D.Normalize(world.Backward);
        return true;
    }

    private Decal newest;

    // Stock SetDecalGlobals: queue sizes per quality level; the high level is used.
    public void SetGlobals(MyDecalGlobals globals)
    {
        if (globals.DecalQueueSize is { Length: 3 } && globals.DecalTrailsQueueSize is { Length: 3 })
        {
            queueSizes = globals.DecalQueueSize;
            trailQueueSizes = globals.DecalTrailsQueueSize;
        }
    }

    public void RegisterMaterials(Dictionary<string, List<MyDecalMaterialDesc>> descriptions)
    {
        materials.Clear();
        if (descriptions == null)
            return;
        foreach (var (name, list) in descriptions)
        {
            var sets = new List<Material>(list.Count);
            foreach (var desc in list)
            {
                sets.Add(new Material
                {
                    ColorMetal = Load(desc.ColorMetalTexture, TextureCache.TextureKind.ColorMetal),
                    NormalGloss = Load(desc.NormalmapTexture, TextureCache.TextureKind.NormalGloss),
                    Extensions = Load(desc.ExtensionsTexture, TextureCache.TextureKind.Extensions),
                    Alphamask = Load(desc.AlphamaskTexture, TextureCache.TextureKind.Alphamask),
                });
            }
            materials[name] = sets;
        }
    }

    private TextureCache.Entry Load(string path, TextureCache.TextureKind kind) =>
        string.IsNullOrEmpty(path)
            ? null
            : textures.Get(path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar),
                waitTillLoaded: false, kind);

    public void Create(MyRenderMessageCreateScreenDecal message, SceneActors actors, Vector3D cameraPosition)
    {
        if (message.ParentIDs == null || message.ParentIDs.Length == 0)
            return;
        var decal = new Decal
        {
            Id = message.ID,
            Parents = message.ParentIDs,
            Topo = message.TopoData,
            Flags = message.Flags,
            Trail = message.IsTrail,
            Material = message.Material,
            MaterialIndex = message.MaterialIndex,
            TimeUntilLive = message.TimeUntilLive,
            RenderSqDistance = message.RenderSqDistance,
        };

        var world = (decal.Flags & MyDecalFlags.World) != 0;
        SceneActor parent = null;
        if (!world)
        {
            parent = actors.Find(decal.Parents[0]);
            if (parent == null)
            {
                rejectedCreate++;
                return;
            }
            decal.Topo.WorldPosition = Vector3D.Transform((Vector3D)decal.Topo.MatrixCurrent.Translation,
                actors.GetWorldMatrix(parent));
        }

        // Stock CanBePlaced: not further than twice the render distance (unless it survives off-screen).
        var distanceSq = (decal.Topo.WorldPosition - cameraPosition).LengthSquared();
        if (distanceSq > decal.RenderSqDistance * 4f && (decal.Flags & MyDecalFlags.IgnoreOffScreenDeletion) == 0)
        {
            rejectedCreate++;
            return;
        }
        created++;

        var list = decal.Trail ? trails : decals;
        if (list.Count > (decal.Trail ? trailQueueSizes[2] : queueSizes[2]))
        {
            // Stock: the least recently visible decal that is not fading and not exempt from the limits fades out.
            for (var node = list.First; node != null; node = node.Next)
            {
                if (node.Value.FadeEnd == long.MaxValue && (node.Value.Flags & MyDecalFlags.IgnoreRenderLimits) == 0)
                {
                    StartFade(node.Value);
                    break;
                }
            }
        }

        if (byId.Remove(decal.Id, out var old))
            RemoveNow(old);
        decal.Node = list.AddLast(decal);
        byId[decal.Id] = decal;
        newest = decal;
        if (!byParent.TryGetValue(decal.Parents[0], out var siblings))
            byParent[decal.Parents[0]] = siblings = new List<Decal>();
        siblings.Add(decal);
    }

    public void Update(List<MyDecalPositionUpdate> updates, SceneActors actors)
    {
        if (updates == null)
            return;
        foreach (var update in updates)
        {
            if (!byId.TryGetValue(update.ID, out var decal))
                continue;
            if ((decal.Flags & MyDecalFlags.World) != 0)
            {
                decal.Topo.WorldPosition = update.Position;
            }
            else if (actors.Find(decal.Parents[0]) is { } parent)
            {
                decal.Topo.WorldPosition = Vector3D.Transform((Vector3D)update.Transform.Translation,
                    actors.GetWorldMatrix(parent));
            }
            decal.Topo.MatrixCurrent = update.Transform;
        }
    }

    public void Remove(uint id, bool immediately)
    {
        if (!byId.TryGetValue(id, out var decal))
            return;
        if (immediately)
            RemoveNow(decal);
        else
            StartFade(decal);
    }

    // Stock RemoveEntityDecals (actor destroyed): its decals go at once.
    public void RemoveParent(uint parentId)
    {
        if (!byParent.Remove(parentId, out var list))
            return;
        foreach (var decal in list)
        {
            decal.Node?.List?.Remove(decal.Node);
            byId.Remove(decal.Id);
            MyRenderProxy.RemoveMessageId(decal.Id, MyRenderProxy.ObjectType.ScreenDecal);
        }
    }

    public void Clear()
    {
        foreach (var id in byId.Keys)
            MyRenderProxy.RemoveMessageId(id, MyRenderProxy.ObjectType.ScreenDecal);
        decals.Clear();
        trails.Clear();
        byId.Clear();
        byParent.Clear();
    }

    private void StartFade(Decal decal)
    {
        if (decal.FadeEnd != long.MaxValue)
            return;
        decal.FadeEnd = Now + FadeMilliseconds;
        // Stock ReinsertNode: fading decals move to the end of the queue.
        var list = decal.Node.List;
        list.Remove(decal.Node);
        list.AddLast(decal.Node);
    }

    private void RemoveNow(Decal decal)
    {
        decal.Node?.List?.Remove(decal.Node);
        byId.Remove(decal.Id);
        if (byParent.TryGetValue(decal.Parents[0], out var list))
        {
            list.Remove(decal);
            if (list.Count == 0)
                byParent.Remove(decal.Parents[0]);
        }
        MyRenderProxy.RemoveMessageId(decal.Id, MyRenderProxy.ObjectType.ScreenDecal);
    }

    // Main view, after the opaque scene is complete and the depth is readable (ShaderReadOnly): draws into the scene
    // colour (any tracked layout) and leaves it in ShaderReadOnly.
    // Collects this frame's visible decals (opaque colour/normal and glass); before the transparent pass, so the
    // glass depth layer is rendered only when glass decals are visible.
    public void Prepare(CameraState camera, SceneActors actors, ulong frameConstants)
    {
        var seconds = clock.Elapsed.TotalSeconds;
        var delta = (float)Math.Min(seconds - lastFrameSeconds, 1.0);
        lastFrameSeconds = seconds;
        DrawnCount = 0;
        if (DebugDecals && Environment.TickCount64 - debugLog > 5000)
        {
            debugLog = Environment.TickCount64;
            RenderLog.Info($"Decals: {decals.Count} + {trails.Count} trails, created {created} (rejected {rejectedCreate}), " +
                           $"materials {materials.Count}; last frame drawn {colorInstances.Count} colour + " +
                           $"{normalInstances.Count} normal, no parent {noParent}, far {farAway}, no material {noMaterial}, " +
                           $"textures loading {loading}, transparent {transparentSkipped}");
        }
        prepared = false;
        colorInstances.Clear();
        normalInstances.Clear();
        glassInstances.Clear();
        if (byId.Count == 0 || frameConstants == 0 || Disabled)
            return;
        noParent = farAway = noMaterial = loading = transparentSkipped = 0;
        prepared = true;

        visible.Clear();
        Collect(decals, camera.Position, actors, delta);
        Collect(trails, camera.Position, actors, delta);
        // Stock AddDecalNodeForDraw: drawn decals move to the end (least recently visible ones are evicted first).
        foreach (var decal in visible)
        {
            var list = decal.Node.List;
            list.Remove(decal.Node);
            list.AddLast(decal.Node);
        }
    }

    public void Record(VkCommandBuffer commands, FrameLoop frameLoop, SceneTargets targets, CameraState camera,
        SceneActors actors, ulong frameConstants)
    {
        if (!prepared || frameConstants == 0 || (colorInstances.Count == 0 && normalInstances.Count == 0))
            return;

        var oldLayout = targets.ColorLayout;
        frameLoop.Barrier(targets.Color.Handle, targets.Color.FullRange,
            VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ColorAttachmentOutput,
            VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ColorAttachmentWrite, oldLayout,
            VkPipelineStageFlags2.ColorAttachmentOutput,
            VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal);
        var attachment = new VkRenderingAttachmentInfo
        {
            imageView = targets.Color.View,
            imageLayout = VkImageLayout.ColorAttachmentOptimal,
            loadOp = VkAttachmentLoadOp.Load,
            storeOp = VkAttachmentStoreOp.Store,
        };
        var extent = targets.Extent;
        var info = new VkRenderingInfo
        {
            renderArea = new VkRect2D(0, 0, extent.width, extent.height),
            layerCount = 1,
            colorAttachmentCount = 1,
            pColorAttachments = &attachment,
        };
        var api = context.Device.Api;
        api.vkCmdBeginRendering(commands, &info);
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        api.vkCmdSetViewport(commands, 0, 1, &viewport);
        api.vkCmdSetScissor(commands, 0, 1, &scissor);
        Draw(commands, colorPipeline, colorInstances, frameConstants, targets);
        Draw(commands, normalPipeline, normalInstances, frameConstants, targets);
        api.vkCmdEndRendering(commands);
        frameLoop.Barrier(targets.Color.Handle, targets.Color.FullRange,
            VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite, VkImageLayout.ColorAttachmentOptimal,
            VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageLayout.ShaderReadOnlyOptimal);
        targets.ColorLayout = VkImageLayout.ShaderReadOnlyOptimal;
        DrawnCount = colorInstances.Count + normalInstances.Count + glassInstances.Count;
    }

    // Inside the caller's OIT rendering scope (no depth attachment), after the glass depth layer was rendered.
    public void RecordGlass(VkCommandBuffer commands, SceneTargets targets, ulong frameConstants)
    {
        if (!HasGlassDecals || frameConstants == 0 || targets.GlassDepthLayout != VkImageLayout.ShaderReadOnlyOptimal)
            return;
        var extent = targets.Extent;
        var viewport = new VkViewport(0, 0, extent.width, extent.height, 0, 1);
        var scissor = new VkRect2D(0, 0, extent.width, extent.height);
        context.Device.Api.vkCmdSetViewport(commands, 0, 1, &viewport);
        context.Device.Api.vkCmdSetScissor(commands, 0, 1, &scissor);
        // depthTexture = glass layer, gbufferTexture = opaque depth (the glass layer counts only in front of it).
        Draw(commands, glassPipeline, glassInstances, frameConstants, targets, targets.GlassDepthSlot, targets.DepthSlot);
    }

    private void Draw(VkCommandBuffer commands, VkPipeline pipeline, List<DecalInstance> source, ulong frameConstants,
        SceneTargets targets, uint depthSlot = uint.MaxValue, uint secondSlot = uint.MaxValue)
    {
        if (source.Count == 0)
            return;
        var allocation = context.Transient.Allocate<DecalInstance>(source.Count);
        var span = allocation.AsSpan<DecalInstance>(source.Count);
        for (var i = 0; i < source.Count; i++)
            span[i] = source[i];

        var api = context.Device.Api;
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Graphics);
        var push = new PushConstants
        {
            Decals = allocation.Address,
            Frame = frameConstants,
            DepthTexture = depthSlot != uint.MaxValue ? depthSlot : targets.DepthSlot,
            GBufferTexture = secondSlot != uint.MaxValue ? secondSlot : targets.GBufferSlot,
            DebugMode = DebugTint,
        };
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(PushConstants), &push);
        api.vkCmdDraw(commands, 36, (uint)source.Count, 0, 0);
    }

    private void Collect(LinkedList<Decal> list, Vector3D cameraPosition, SceneActors actors, float delta)
    {
        var now = Now;
        for (var node = list.First; node != null;)
        {
            var next = node.Next;
            var decal = node.Value;
            node = next;

            if (decal.FadeEnd < now ||
                (decal.Offscreen > OffscreenMaxSeconds && (decal.Flags & MyDecalFlags.IgnoreOffScreenDeletion) == 0))
            {
                RemoveNow(decal);
                continue;
            }
            // Stock: a decal whose gameplay lifetime ended starts fading (trails pass gameplay frame + N).
            if (decal.TimeUntilLive <= gameplayFrame && decal.FadeEnd == long.MaxValue)
            {
                StartFade(decal);
                continue;
            }

            Matrix world;
            if ((decal.Flags & MyDecalFlags.World) != 0)
            {
                world = decal.Topo.MatrixCurrent;
                world.Translation = (Vector3)(decal.Topo.WorldPosition - cameraPosition);
            }
            else
            {
                var parent = actors.Find(decal.Parents[0]);
                if (parent == null)
                {
                    noParent++;
                    continue;
                }
                var full = (MatrixD)decal.Topo.MatrixCurrent * actors.GetWorldMatrix(parent);
                world = full;
                world.Translation = (Vector3)(full.Translation - cameraPosition);
            }

            var distanceSq = world.Translation.LengthSquared();
            if (distanceSq > decal.RenderSqDistance)
            {
                decal.Offscreen += delta;
                farAway++;
                continue;
            }
            decal.Offscreen = 0f;
            visible.Add(decal);
            // Stock draws Transparent decals (glass hits) into the OIT targets on the glass surface.
            var glass = (decal.Flags & MyDecalFlags.Transparent) != 0;
            if (glass)
                transparentSkipped++; // counted as "transparent" in the debug log

            if (!materials.TryGetValue(decal.Material ?? "", out var sets) || decal.MaterialIndex < 0 ||
                decal.MaterialIndex >= sets.Count)
            {
                noMaterial++;
                continue;
            }
            var material = sets[decal.MaterialIndex];
            var flags = 0u;
            if (!Ready(material.ColorMetal, FlagColor, ref flags) || !Ready(material.NormalGloss, FlagNormal, ref flags) ||
                !Ready(material.Extensions, FlagExtensions, ref flags) || !Ready(material.Alphamask, FlagAlphamask, ref flags))
            {
                loading++; // a texture is still loading
                continue;
            }
            if ((flags & (FlagColor | FlagNormal)) == 0)
                continue;

            // Stock PrepareMaterialBatches: 6 s fade-out, then the render-distance fade (squared distance).
            var fade = decal.FadeEnd == long.MaxValue ? 1f : Math.Clamp((decal.FadeEnd - now) / (float)FadeMilliseconds, 0f, 1f);
            fade *= 1f - Math.Clamp(distanceSq / (decal.RenderSqDistance * 0.9f), 0f, 1f);
            if (fade <= 0.002f)
                continue;

            var inverse = Matrix.Invert(world);
            var instance = new DecalInstance
            {
                World0 = new Vector4(world.M11, world.M21, world.M31, world.M41),
                World1 = new Vector4(world.M12, world.M22, world.M32, world.M42),
                World2 = new Vector4(world.M13, world.M23, world.M33, world.M43),
                Inverse0 = new Vector4(inverse.M11, inverse.M21, inverse.M31, inverse.M41),
                Inverse1 = new Vector4(inverse.M12, inverse.M22, inverse.M32, inverse.M42),
                Inverse2 = new Vector4(inverse.M13, inverse.M23, inverse.M33, inverse.M43),
                Fade = fade,
                ColorMetal = TextureCache.SlotOf(material.ColorMetal),
                NormalGloss = TextureCache.SlotOf(material.NormalGloss),
                Extensions = TextureCache.SlotOf(material.Extensions),
                Alphamask = TextureCache.SlotOf(material.Alphamask),
                Flags = flags,
            };
            if (glass)
            {
                if ((flags & FlagColor) != 0)
                    glassInstances.Add(instance);
                continue;
            }
            ((flags & FlagColor) != 0 ? colorInstances : normalInstances).Add(instance);
        }
    }

    // A missing texture is fine (that channel is off); a texture that exists must be loaded before drawing.
    private static bool Ready(TextureCache.Entry entry, uint flag, ref uint flags)
    {
        if (entry == null || entry.Status == TextureCache.State.Failed)
            return true;
        if (entry.Status != TextureCache.State.Ready)
            return false;
        flags |= flag;
        return true;
    }

    public void Dispose()
    {
        var api = context.Device.Api;
        var color = colorPipeline;
        var normal = normalPipeline;
        var glassHandle = glassPipeline;
        context.Release(() =>
        {
            api.vkDestroyPipeline(color, null);
            api.vkDestroyPipeline(normal, null);
            api.vkDestroyPipeline(glassHandle, null);
        });
    }
}
