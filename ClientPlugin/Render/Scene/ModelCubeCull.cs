using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Shaders;
using ClientPlugin.Render.Vulkan;
using Vortice.Vulkan;
using VRageMath;
using VRageRender.Import;

namespace ClientPlugin.Render.Scene;

// Per-block occlusion culling (Scene/CubeCull.slang) for cube-instanced actors (grid blocks): two-phase like the
// actor-level occlusion, but per block, so blocks hidden inside a large grid are not drawn. Jobs (one per block
// actor record) are rebuilt only when a block actor's instance range changes or an actor dies; per-block visibility
// persists between frames. Only active in frames where occlusion phase 1/2 run. VULKAN_NO_CUBE_CULL=1 disables it.
internal sealed unsafe partial class ModelPass
{
    [StructLayout(LayoutKind.Sequential)]
    private struct CubeCullJob
    {
        public uint Actor;
        public uint IndexOffset;
        public uint Count;
        public uint Pad;
        public Vector3 Center;
        public float Radius;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CubeCullParams
    {
        public Vector4 ViewProjection0;
        public Vector4 ViewProjection1;
        public Vector4 ViewProjection2;
        public Vector4 ViewProjection3;
        public Vector4 Camera;
        public uint JobCount;
        public uint IndexTotal;
        public uint HizMipCount;
        public uint DebugMode;
        public ulong Hiz;
        public fixed uint HizMips[64];
        public ulong DebugOut;
        // Per-block LOD (Scene/CubeCull.slang selectBlockLod; same values as the main CullParams).
        public float LodCoefficient;
        public float ObjectDistanceAdd;
        public float ObjectDistanceMult;
        public float Hysteresis;
        public uint EnableLodSelection;
        public uint LodSelection;
        public uint LodUpdate;
        public uint BlockLod;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CubeCullPush
    {
        public ulong Actors;
        public ulong Jobs;
        public ulong Params;
        public ulong Visibility;
        public ulong Indices;
        public ulong Counts;
        public uint ActorStride;
        public uint Phase;
        public ulong BlockLods;
        public ulong BlockJobs;
    }

    // Per-block LOD (2026-12-17): grid blocks take their LOD from their own distance (stock rule and hysteresis)
    // instead of their render cell's bounding sphere (40-100 m radius: every block of a nearby cell was LOD0).
    // VULKAN_BLOCK_LOD=0 restores the per-actor LOD. Must match Scene/CubeCull.slang BlockLodSlots.
    internal static readonly bool BlockLodEnabled = Environment.GetEnvironmentVariable("VULKAN_BLOCK_LOD") != "0";
    private const uint BlockLodSlots = 4;
    private GpuBuffer cubeBlockLods;

    private static readonly bool cubeCullRequested = Environment.GetEnvironmentVariable("VULKAN_NO_CUBE_CULL") != "1";
    private bool cubeJobsDirty = true;
    // VULKAN_CUBE_CULL_DEBUG: why jobs were rebuilt (block actors new / range changed / no longer block actors).
    private int cubeDirtyNew, cubeDirtyRange, cubeDirtyLost, cubeRebuilds, cubeCarryCalls, cubeCarryBlocks;
    private long cubeDebugLogTime;
    private static readonly uint cubeCullDebug =
        uint.TryParse(Environment.GetEnvironmentVariable("VULKAN_CUBE_CULL_DEBUG"), out var debugMode) ? debugMode : 0u;
    private readonly List<CubeCullJob> cubeJobs = new();
    private uint cubeIndexTotal;
    private GpuBuffer cubeJobBuffer;
    private GpuBuffer cubeBlockJobs; // job of every block, so that the dispatch has exactly one thread per block
    private GpuBuffer cubeVisibility;
    private GpuBuffer cubeIndices;
    private GpuBuffer cubeCounts;
    private bool cubeVisibilityNeedsReset;
    private VkPipeline cubeCullPipeline;
    private bool cubeCullThisFrame;

    // Block-culled draws this frame: Culling.slang reads these (0 = per-block lists off).
    private ulong CubeIndicesAddress => cubeCullThisFrame ? cubeIndices.DeviceAddress : 0;
    private ulong CubeCountsAddress => cubeCullThisFrame ? cubeCounts.DeviceAddress : 0;

    // A2 culling experiment: let the TLAS emitter use the main view's per-block list 1. Off by default because blocks
    // hidden from the camera can still cast RT shadows or appear in reflections; A/B with VULKAN_RT_CULL=1.
    public static readonly bool RtCullEnabled = Environment.GetEnvironmentVariable("VULKAN_RT_CULL") == "1";
    public static readonly uint RtCullAge =
        uint.TryParse(Environment.GetEnvironmentVariable("VULKAN_RT_CULL_AGE"), out var cullAge)
            ? Math.Min(cullAge, 255u)
            : 30u;
    // Per-block visibility word: bit 0 = visible, bits 1..8 = frames since last visible (written by CubeCull phase 2).
    // The TLAS emitter keeps blocks while age <= RtCullAge, so a one-frame occlusion change cannot make an RT
    // shadow/reflection flicker. Reusing the visibility buffer avoids a second pointer/buffer.
    public ulong CubeAgeAddress =>
        RtCullEnabled && cubeCullThisFrame ? cubeVisibility?.DeviceAddress ?? 0 : 0;
    private static bool rtCullLogged;

    private static bool IsBlockActor(in GpuSceneActor state) =>
        state.Instances != 0 && state.InstanceCount > 0 &&
        (state.Flags & (GpuSceneActor.GenericInstances | GpuSceneActor.Skinned)) == 0;

    // BuildActorState: keep the job fields while the block range is unchanged, otherwise rebuild the jobs. Jobs hold no
    // world position, so a moving grid or a render-origin shift keeps them (a cleared record has CubeJob 0).
    private void CarryCubeJob(in GpuSceneActor oldState, ref GpuSceneActor state)
    {
        var isBlock = IsBlockActor(state);
        cubeCarryCalls++;
        if (isBlock)
            cubeCarryBlocks++;
        if (isBlock && oldState.CubeJob != 0 && (oldState.CubeJob & TreeJobFlag) == 0 && oldState.Instances == state.Instances &&
            oldState.InstanceStart == state.InstanceStart && oldState.InstanceCount == state.InstanceCount)
        {
            state.CubeJob = oldState.CubeJob;
            state.CubeIndexOffset = oldState.CubeIndexOffset;
            state.CubeIndexTotal = oldState.CubeIndexTotal;
            return;
        }
        if (isBlock || (oldState.CubeJob != 0 && (oldState.CubeJob & TreeJobFlag) == 0))
        {
            cubeJobsDirty = true;
            if (!isBlock)
                cubeDirtyLost++;
            else if (oldState.CubeJob == 0)
                cubeDirtyNew++;
            else
                cubeDirtyRange++;
        }
    }

    // Only removing an actor that owns a block job changes the job list (2026-12-17: every removed or replaced actor -
    // effects, debris, helper models - rebuilt all ~5600 jobs and reset every block's visibility, ~2 times a second,
    // and the next frame drew every visible block in occlusion phase 2: 2 ms GPU spikes). A dead block actor's job
    // until the rebuild is harmless: its record is no longer Visible, so Culling.slang draws nothing for it.
    private bool HasBlockCubeJob(int index)
    {
        var job = actorStates.Peek(index).CubeJob;
        return job != 0 && (job & TreeJobFlag) == 0;
    }

    // CPU part, before this frame's actor states are copied for the GPU.
    private void UpdateCubeJobs()
    {
        if (cubeCullDebug != 0 && Environment.TickCount64 - cubeDebugLogTime > 5000)
        {
            cubeDebugLogTime = Environment.TickCount64;
            RenderLog.Info($"Cube cull: {cubeRebuilds} rebuilds in 5 s (dirty: new {cubeDirtyNew}, range {cubeDirtyRange}, " +
                           $"lost {cubeDirtyLost}), {cubeJobs.Count} jobs; state builds {cubeCarryCalls} (block {cubeCarryBlocks})");
            // How the blocks arrive: instanced render cells, single actors or merged static groups.
            int instanced = 0, instancedNoRange = 0, genericActors = 0, skinnedInstanced = 0, staticGroups = 0, alive = 0;
            long blockInstances = 0, staticMatrices = 0, plainVisible = 0;
            var hiddenGlass = new Dictionary<string, int>(); // grid-cell models whose transparent parts are skipped (bone data)
            for (var i = 0; i < cachedActors.Count; i++)
            {
                var cachedActor = cachedActors[i];
                if (cachedActor.Dead)
                    continue;
                alive++;
                ref readonly var st = ref actorStates.Peek(i);
                if (cachedActor.Actor.StaticMatrices != null)
                {
                    staticGroups++;
                    staticMatrices += cachedActor.Actor.StaticMatrices.Length;
                }
                if (!cachedActor.Actor.HasInstances)
                {
                    if ((st.Flags & GpuSceneActor.Visible) != 0)
                        plainVisible++;
                    continue;
                }
                instanced++;
                blockInstances += st.InstanceCount;
                if (cachedActor.Skinned && cachedActor.Model.Lods[0].Parts.Any(p => p.IndexCount > 0 && p.Technique.IsTransparent()))
                    hiddenGlass[cachedActor.Actor.Model] = hiddenGlass.GetValueOrDefault(cachedActor.Actor.Model) + (int)st.InstanceCount;
                if (st.Instances == 0) instancedNoRange++;
                if ((st.Flags & GpuSceneActor.GenericInstances) != 0) genericActors++;
                if ((st.Flags & GpuSceneActor.Skinned) != 0) skinnedInstanced++;
            }
            RenderLog.Info($"Cube cull actors: {alive} alive, {instanced} instanced ({blockInstances} instances; no GPU range {instancedNoRange}, " +
                           $"generic {genericActors}, skinned {skinnedInstanced}), static groups {staticGroups} ({staticMatrices} matrices), " +
                           $"plain visible {plainVisible}; transparent parts skipped in {hiddenGlass.Count} models: " +
                           string.Join(", ", hiddenGlass.OrderByDescending(p => p.Value).Take(12).Select(p => $"{System.IO.Path.GetFileNameWithoutExtension(p.Key)} x{p.Value}")));
            cubeRebuilds = cubeDirtyNew = cubeDirtyRange = cubeDirtyLost = cubeCarryCalls = cubeCarryBlocks = 0;
        }
        if (!cubeCullRequested || !cubeJobsDirty)
            return;
        cubeRebuilds++;
        cubeJobsDirty = false;
        cubeJobs.Clear();
        uint total = 0;
        uint maxCount = 0;
        for (var i = 0; i < cachedActors.Count; i++)
        {
            ref var state = ref actorStates[i];
            var cached = cachedActors[i];
            if (cached.Dead || !IsBlockActor(state))
            {
                if ((state.CubeJob & TreeJobFlag) == 0 || cached.Dead)
                    state.CubeJob = 0; // tree sectors keep their per-frame tree job (ModelTreeCull)
                continue;
            }
            var bounds = cached.Model.Bounds;
            var scale = Math.Max(cached.Actor.Scale, 1f);
            cubeJobs.Add(new CubeCullJob
            {
                Actor = (uint)i,
                IndexOffset = total,
                Count = state.InstanceCount,
                Center = bounds.Center * scale,
                Radius = (bounds.Max - bounds.Min).Length() * 0.5f * scale,
            });
            state.CubeJob = (uint)cubeJobs.Count;
            state.CubeIndexOffset = total;
            total += state.InstanceCount;
            maxCount = Math.Max(maxCount, state.InstanceCount);
        }
        for (var j = 0; j < cubeJobs.Count; j++)
            actorStates[(int)cubeJobs[j].Actor].CubeIndexTotal = total;
        cubeIndexTotal = total;
        if (cubeCullDebug != 0)
        {
            int withInstances = 0, generic = 0, skinned = 0, zeroCount = 0, dead = 0;
            for (var i = 0; i < cachedActors.Count; i++)
            {
                var st = actorStates.Peek(i);
                if (cachedActors[i].Dead) { dead++; continue; }
                if (cachedActors[i].Actor.HasInstances) withInstances++;
                if ((st.Flags & GpuSceneActor.GenericInstances) != 0) generic++;
                if ((st.Flags & GpuSceneActor.Skinned) != 0) skinned++;
                if (cachedActors[i].Actor.HasInstances && (st.Instances == 0 || st.InstanceCount == 0)) zeroCount++;
            }
            // Blocks binned by the bounding radius of their actor (LOD is chosen per actor from that sphere).
            Span<long> radiusBins = stackalloc long[5];
            foreach (var job in cubeJobs)
            {
                var radius = actorStates.Peek((int)job.Actor).Bounds.W;
                radiusBins[radius < 5f ? 0 : radius < 15f ? 1 : radius < 40f ? 2 : radius < 100f ? 3 : 4] += job.Count;
            }
            RenderLog.Info($"Cube cull blocks by actor radius: <5 m {radiusBins[0]}, 5-15 m {radiusBins[1]}, " +
                           $"15-40 m {radiusBins[2]}, 40-100 m {radiusBins[3]}, >100 m {radiusBins[4]}");
            RenderLog.Info($"Cube cull jobs rebuilt: {cubeJobs.Count} block actors, {total} blocks, max {maxCount} per actor " +
                           $"(groups {(total + 63) / 64}, before 2026-12-17 {(maxCount + 63) / 64 * cubeJobs.Count}); " +
                           $"records {cachedActors.Count} (dead {dead}), HasInstances {withInstances}, generic {generic}, " +
                           $"skinned {skinned}, instanced without GPU range {zeroCount}");
        }

        // New buffers per rebuild (the old ones may still be read by frames in flight; Dispose defers).
        cubeJobBuffer?.Dispose();
        cubeVisibility?.Dispose();
        cubeIndices?.Dispose();
        cubeCounts?.Dispose();
        cubeBlockLods?.Dispose();
        cubeBlockJobs?.Dispose();
        cubeBlockJobs = null;
        cubeJobBuffer = cubeVisibility = cubeIndices = cubeCounts = cubeBlockLods = null;
        if (cubeJobs.Count == 0)
            return;
        cubeJobBuffer = GpuBuffer.Create(context, (ulong)(cubeJobs.Count * sizeof(CubeCullJob)),
            VkBufferUsageFlags.StorageBuffer, hostVisible: true, deviceLocalPreferred: true);
        CollectionsMarshal.AsSpan(cubeJobs).CopyTo(new Span<CubeCullJob>(cubeJobBuffer.Mapped, cubeJobs.Count));
        cubeBlockJobs = GpuBuffer.Create(context, Math.Max(total, 1u) * 4ul, VkBufferUsageFlags.StorageBuffer,
            hostVisible: true, deviceLocalPreferred: true);
        cubeBlockJobs.DebugName = "cube block jobs";
        for (var j = 0; j < cubeJobs.Count; j++)
            new Span<uint>((uint*)cubeBlockJobs.Mapped + cubeJobs[j].IndexOffset, (int)cubeJobs[j].Count).Fill((uint)j);
        cubeVisibility = GpuBuffer.Create(context, Math.Max(total, 1u) * 4ul,
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
        // Two phases x BlockLodSlots LOD sub-lists, each with room for every block of the job.
        cubeIndices = GpuBuffer.Create(context, Math.Max(total, 1u) * 8ul * BlockLodSlots, VkBufferUsageFlags.StorageBuffer,
            hostVisible: false);
        cubeCounts = GpuBuffer.Create(context, (ulong)cubeJobs.Count * 8ul * BlockLodSlots,
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
        cubeBlockLods = GpuBuffer.Create(context, Math.Max(total, 1u) * 4ul,
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
        cubeBlockLods.DebugName = "cube block LODs";
        cubeJobBuffer.DebugName = "cube cull jobs";
        cubeVisibility.DebugName = "cube visibility/age";
        cubeIndices.DebugName = "cube visible indices";
        cubeCounts.DebugName = "cube visible counts";
        // Unknown visibility after a rebuild: every block goes through the phase 2 test once (like the actor-level
        // reset). Resetting to "visible" made phase 1 draw every hidden block on each rebuild - periodic spikes in
        // the triangle count and hidden thruster glows flashing through the hull.
        cubeVisibilityNeedsReset = true;
    }

    // Phase 1, before the main cull dispatch (which reads the counts).
    private void RecordCubeCullPhase1(VkCommandBuffer commands, CameraState camera, ulong actorArray)
    {
        cubeCullThisFrame = false;
        if (!cubeCullRequested || cubeJobs.Count == 0 || cubeJobBuffer == null)
            return;
        var api = context.Device.Api;
        if (cubeVisibilityNeedsReset)
        {
            cubeVisibilityNeedsReset = false;
            api.vkCmdFillBuffer(commands, cubeVisibility.Handle, 0, VK_WHOLE_SIZE, 0u);
            api.vkCmdFillBuffer(commands, cubeBlockLods.Handle, 0, VK_WHOLE_SIZE, 0u);
        }
        api.vkCmdFillBuffer(commands, cubeCounts.Handle, 0, VK_WHOLE_SIZE, 0u);
        // Fills, and the previous frame's phase 2 visibility writes, before this dispatch; and the previous frame's draws
        // must have finished reading the compacted lists it overwrites.
        CubeBarrier(commands, VkPipelineStageFlags2.Transfer | VkPipelineStageFlags2.ComputeShader | context.Device.GeometryStages,
            VkAccessFlags2.TransferWrite | VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderRead | VkAccessFlags2.ShaderWrite);
        DispatchCubeCull(commands, camera, actorArray, 1, 0, null, 0);
        CubeBarrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.ComputeShader | context.Device.GeometryStages, VkAccessFlags2.ShaderRead);
        cubeCullThisFrame = true;
        if (!rtCullLogged && RtCullEnabled)
        {
            rtCullLogged = true;
            RenderLog.Info($"Ray tracing: TLAS visibility-age culling enabled (VULKAN_RT_CULL=1, " +
                           $"keep hidden blocks {RtCullAge} frames)");
        }
    }

    // Phase 2, after the depth pyramid, before the actor-level phase 2 dispatch (which reads the counts).
    private void RecordCubeCullPhase2(VkCommandBuffer commands)
    {
        if (!cubeCullThisFrame)
            return;
        DispatchCubeCull(commands, lastCullCamera, lastActorArray, 2, hizBuffer.DeviceAddress, hizMips, hizMipCount);
        CubeBarrier(commands, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderWrite,
            VkPipelineStageFlags2.ComputeShader | context.Device.GeometryStages, VkAccessFlags2.ShaderRead);
    }

    private void DispatchCubeCull(VkCommandBuffer commands, CameraState camera, ulong actorArray, uint phase,
        ulong hiz, uint[] mips, uint mipCount)
    {
        var api = context.Device.Api;
        if (cubeCullPipeline == VkPipeline.Null)
            cubeCullPipeline = BuildComputePipeline(context, ShaderBytecode.CubeCull.Code,
                ShaderBytecode.CubeCull.CullMain, "cube-cull");

        var vp = camera.CullingViewProjection;
        var lodSettings = VRageRender.MyGlobalLoddingSettings.Default;
        var parameters = context.Transient.Allocate<CubeCullParams>();
        ref var p = ref parameters.As<CubeCullParams>();
        p = new CubeCullParams
        {
            ViewProjection0 = new Vector4(vp.M11, vp.M21, vp.M31, vp.M41),
            ViewProjection1 = new Vector4(vp.M12, vp.M22, vp.M32, vp.M42),
            ViewProjection2 = new Vector4(vp.M13, vp.M23, vp.M33, vp.M43),
            ViewProjection3 = new Vector4(vp.M14, vp.M24, vp.M34, vp.M44),
            Camera = new Vector4((Vector3)(camera.Position - renderOrigin), 0f),
            JobCount = (uint)cubeJobs.Count,
            IndexTotal = cubeIndexTotal,
            HizMipCount = mipCount,
            DebugMode = cubeCullDebug >= 4 ? 0u : cubeCullDebug, // 4: log only, same drawing as without the switch
            Hiz = hiz,
            DebugOut = cubeCullDebug == 3 ? CubeDebugBuffer(phase).DeviceAddress : 0,
            LodCoefficient = camera.LodCoefficient / Math.Max(Config.EffectiveModelDetail, 0.01f),
            ObjectDistanceAdd = lodSettings.ObjectDistanceAdd,
            ObjectDistanceMult = lodSettings.ObjectDistanceMult,
            Hysteresis = lodSettings.HisteresisRatio,
            EnableLodSelection = lodSettings.EnableLodSelection ? 1u : 0u,
            LodSelection = (uint)Math.Clamp(lodSettings.LodSelection, 0, 7),
            LodUpdate = lodSettings.IsUpdateEnabled ? 1u : 0u,
            BlockLod = BlockLodEnabled ? 1u : 0u,
        };
        if (mips != null)
        {
            for (var i = 0; i < Math.Min(mips.Length, 64); i++)
                p.HizMips[i] = mips[i];
        }

        var push = new CubeCullPush
        {
            Actors = actorArray,
            Jobs = cubeJobBuffer.DeviceAddress,
            Params = parameters.Address,
            Visibility = cubeVisibility.DeviceAddress,
            Indices = cubeIndices.DeviceAddress,
            Counts = cubeCounts.DeviceAddress,
            ActorStride = (uint)sizeof(GpuSceneActor),
            Phase = phase,
            BlockLods = cubeBlockLods.DeviceAddress,
            BlockJobs = cubeBlockJobs.DeviceAddress,
        };
        api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Compute, cubeCullPipeline);
        context.Bindless.Bind(commands, VkPipelineBindPoint.Compute);
        api.vkCmdPushConstants(commands, context.Bindless.PipelineLayout, VkShaderStageFlags.All, 0,
            (uint)sizeof(CubeCullPush), &push);
        // One thread per block, 64 per group, rows of 65536 blocks (CubeCull.slang BlocksPerRow).
        var groups = (cubeIndexTotal + 63) / 64;
        api.vkCmdDispatch(commands, Math.Min(groups, 1024), (groups + 1023) / 1024, 1);
    }

    private void CubeBarrier(VkCommandBuffer commands, VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
        VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = srcStage,
            srcAccessMask = srcAccess,
            dstStageMask = dstStage,
            dstAccessMask = dstAccess,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        context.Device.Api.vkCmdPipelineBarrier2(commands, &dependency);
    }

    private const ulong VK_WHOLE_SIZE = ulong.MaxValue;

    // VULKAN_CUBE_CULL_DEBUG=3: host-visible counters (see CubeCull.slang), logged and reset every ~2 s.
    private GpuBuffer cubeDebug;
    private int cubeDebugFrames;

    private GpuBuffer CubeDebugBuffer(uint phase)
    {
        if (cubeDebug == null)
        {
            cubeDebug = GpuBuffer.Create(context, 64, VkBufferUsageFlags.StorageBuffer, hostVisible: true);
            new Span<byte>(cubeDebug.Mapped, 64).Clear();
        }
        if (phase == 1 && ++cubeDebugFrames % 240 == 0)
        {
            var u = (uint*)cubeDebug.Mapped;
            var f = (float*)cubeDebug.Mapped;
            var job = u[9] < cubeJobs.Count ? cubeJobs[(int)u[9]] : default;
            RenderLog.Info($"Cube cull debug: tested {u[0]}, outside actor bounds {u[1]}; first: block ({f[2]:F1},{f[3]:F1},{f[4]:F1}) " +
                           $"actor bounds ({f[5]:F1},{f[6]:F1},{f[7]:F1}) r {f[8]:F1}, job {u[9]} (actor {job.Actor}, " +
                           $"count {job.Count}, model r {job.Radius:F2}) instance {u[10]} raw ({f[11]:F2},{f[12]:F2},{f[13]:F2},{f[14]:F2})");
            new Span<byte>(cubeDebug.Mapped, 64).Clear();
        }
        return cubeDebug;
    }

    private void DisposeCubeCull()
    {
        cubeJobBuffer?.Dispose();
        cubeVisibility?.Dispose();
        cubeIndices?.Dispose();
        cubeCounts?.Dispose();
        cubeBlockLods?.Dispose();
        cubeBlockJobs?.Dispose();
        var handle = cubeCullPipeline;
        if (handle != VkPipeline.Null)
            context.Release(() => context.Device.Api.vkDestroyPipeline(handle, null));
    }
}
