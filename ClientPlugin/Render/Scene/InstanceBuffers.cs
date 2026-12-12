using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ClientPlugin.Render.Vulkan;
using VRage;
using VRageMath;
using VRageRender.Messages;
using Vortice.Vulkan;

namespace ClientPlugin.Render.Scene;

// Float32 generic instance for the GPU path: 64 bytes, no half packing ambiguity. The three rows
// are the local matrix columns (M11,M21,M31,M41 / ...), matching MyInstanceData.
[StructLayout(LayoutKind.Sequential)]
internal struct GenericInstanceGpu
{
    public Vector4 Row0;
    public Vector4 Row1;
    public Vector4 Row2;
    public Vector4 ColorMaskHsv;

    public const int Size = 64;
}

// Raw 64-byte MyCubeInstanceData view for span casts (first 32 bytes are bone bytes the static cube path ignores).
[StructLayout(LayoutKind.Sequential)]
internal struct CubeInstanceRaw
{
    public Vector4 Bones0;
    public Vector4 Bones1;
    public Vector4 TranslationAndRot;
    public Vector4 ColorMaskHsv;
}

// CPU-side copy of the two MyCubeInstanceData fields the merged-BLAS builder needs (the first 32 bytes
// are bone bytes the static cube path ignores). Must match Shaders/Scene/Model.slang CubeInstance.
[StructLayout(LayoutKind.Sequential)]
internal struct CubeInstanceCpu
{
    public Vector4 TranslationAndRot;
    public Vector4 ColorMaskHsv;
}

internal sealed class InstanceBuffer
{
    public uint Id;
    public MyRenderInstanceBufferType Type;
    public GpuBuffer Buffer;
    public int Count;
    public int Stride;
    public long Revision;

    // The game sends many growing updates while a grid loads. Keep only the newest one per
    // buffer and upload it once per frame instead of copying/recreating the whole buffer for
    // every message.
    public MyRenderMessageUpdateRenderCubeInstanceBuffer PendingCube;
    public MyRenderMessageUpdateRenderInstanceBufferRange PendingGeneric;
    public bool PendingDirty;

    // CPU copy of the converted generic instances, used to rebuild the culling bounds of the
    // environment sectors. The game's SetInstanceBuffer bounds are not reliably updated for trees,
    // and a missing/stale local AABB culls the whole sector around its origin.
    public GenericInstanceGpu[] GenericData;

    // CPU copy of the cube transforms/paint for the per-actor merged BLAS (A2). Null for generic buffers.
    public CubeInstanceCpu[] CubeData;
}

// GPU instance buffers created with CreateRenderInstanceBuffer. Cube data is MyCubeInstanceData (64 bytes),
// generic data is MyInstanceData (32 bytes); both are uploaded raw and decoded by the shaders.
//
// Each update replaces the buffer with a fresh one, so a frame in flight that still reads the old contents is
// safe (the old buffer goes through deferred destruction).
internal sealed class InstanceBuffers : IDisposable
{
    public const int CubeStride = 64;
    private static int debugGenericLogged;

    private readonly GpuContext context;
    private readonly Dictionary<uint, InstanceBuffer> buffers = new();

    // Bumped whenever a buffer's contents/address change, so actor state that points at it refreshes.
    public long Revision { get; private set; }

    public int Count => buffers.Count;

    public int TotalInstances
    {
        get
        {
            var total = 0;
            foreach (var buffer in buffers.Values)
                total += buffer.Count;
            return total;
        }
    }

    // Diagnostics: generic instance buffers back the environment (trees) sectors.
    public int GenericBufferCount
    {
        get
        {
            var count = 0;
            foreach (var buffer in buffers.Values)
            {
                if (buffer.Type == MyRenderInstanceBufferType.Generic && buffer.Buffer != null)
                    count++;
            }
            return count;
        }
    }

    public int GenericInstanceCount
    {
        get
        {
            var total = 0;
            foreach (var buffer in buffers.Values)
            {
                if (buffer.Type == MyRenderInstanceBufferType.Generic)
                    total += buffer.Count;
            }
            return total;
        }
    }

    public InstanceBuffers(GpuContext context)
    {
        this.context = context;
    }

    public void Create(MyRenderMessageCreateRenderInstanceBuffer message)
    {
        buffers[message.ID] = new InstanceBuffer
        {
            Id = message.ID,
            Type = message.Type,
        };
    }

    public InstanceBuffer Get(uint id) => buffers.TryGetValue(id, out var buffer) ? buffer : null;

    // Sector-local bounds of one generic instance range, rebuilt from the uploaded matrices. The
    // game's SetInstanceBuffer bounds are only sent for some models; when they are missing the
    // actor falls back to the single-tree model bounds at the sector origin, which culls every
    // tree in that sector as soon as the origin leaves the frustum.
    public bool TryGetGenericBounds(uint id, int start, int count, BoundingBox modelBounds,
        out BoundingBox bounds)
    {
        bounds = BoundingBox.CreateInvalid();
        if (!buffers.TryGetValue(id, out var buffer) ||
            buffer.Type != MyRenderInstanceBufferType.Generic ||
            buffer.GenericData == null || start < 0 || count <= 0)
            return false;

        var data = buffer.GenericData;
        var end = Math.Min(data.Length, start + count);
        if (start >= end)
            return false;

        for (var i = start; i < end; i++)
        {
            var box = modelBounds.Transform(GenericMatrix(data[i]));
            bounds.Include(box);
        }

        return bounds.Min.X <= bounds.Max.X;
    }

    // Debug helper: local matrix of one instance, for framing an actual tree.
    public bool TryGetGenericInstanceMatrix(uint id, int index, out Matrix matrix)
    {
        matrix = Matrix.Identity;
        if (!buffers.TryGetValue(id, out var buffer) ||
            buffer.Type != MyRenderInstanceBufferType.Generic ||
            buffer.GenericData == null || index < 0 || index >= buffer.GenericData.Length)
            return false;

        matrix = GenericMatrix(buffer.GenericData[index]);
        return true;
    }

    // MyInstanceData rows are the matrix columns (MyInstanceData.LocalMatrix): the translation is
    // M41/M42/M43, not the fourth column.
    private static Matrix GenericMatrix(in GenericInstanceGpu instance) => new(
        instance.Row0.X, instance.Row1.X, instance.Row2.X, 0f,
        instance.Row0.Y, instance.Row1.Y, instance.Row2.Y, 0f,
        instance.Row0.Z, instance.Row1.Z, instance.Row2.Z, 0f,
        instance.Row0.W, instance.Row1.W, instance.Row2.W, 1f);

    public void UpdateCube(MyRenderMessageUpdateRenderCubeInstanceBuffer message)
    {
        var buffer = Get(message.ID);
        if (buffer == null)
            return;

        // Hold the newest message until the frame's upload point. The queue processor disposes
        // messages after the frame, so keep a reference until ProcessPending has copied the data.
        message.AddRef();
        buffer.PendingCube?.Dispose();
        buffer.PendingCube = message;
        buffer.PendingGeneric?.Dispose();
        buffer.PendingGeneric = null;
        buffer.PendingDirty = true;
    }

    public void UpdateGeneric(MyRenderMessageUpdateRenderInstanceBufferRange message)
    {
        var buffer = Get(message.ID);
        if (buffer == null)
            return;

        message.AddRef();
        buffer.PendingGeneric?.Dispose();
        buffer.PendingGeneric = message;
        buffer.PendingCube?.Dispose();
        buffer.PendingCube = null;
        buffer.PendingDirty = true;
    }

    // Render thread, once per frame after messages are processed: uploads the newest contents of
    // every changed instance buffer exactly once.
    public void ProcessPending()
    {
        foreach (var buffer in buffers.Values)
        {
            if (!buffer.PendingDirty)
                continue;

            buffer.PendingDirty = false;
            var cube = buffer.PendingCube;
            var generic = buffer.PendingGeneric;
            buffer.PendingCube = null;
            buffer.PendingGeneric = null;

            try
            {
                if (cube != null)
                {
                    var data = cube.InstanceData;
                    if (data.Count == 0)
                    {
                        buffer.CubeData = null;
                        Replace(buffer, ReadOnlySpan<byte>.Empty, CubeStride, 0);
                        continue;
                    }

                    var size = Marshal.SizeOf<MyCubeInstanceData>();
                    if (size != CubeStride)
                        throw new InvalidOperationException($"MyCubeInstanceData is {size} bytes, expected {CubeStride}");

                    var raw = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(data));
                    // The CPU transform/paint copy is only needed by the experimental merged-BLAS path; normal runs
                    // stage the raw span directly and allocate nothing.
                    if (AccelerationStructures.MergedEnabled)
                    {
                        var rawInstances = MemoryMarshal.Cast<byte, CubeInstanceRaw>(raw);
                        var cubeData = new CubeInstanceCpu[rawInstances.Length];
                        for (var i = 0; i < cubeData.Length; i++)
                        {
                            cubeData[i].TranslationAndRot = rawInstances[i].TranslationAndRot;
                            cubeData[i].ColorMaskHsv = rawInstances[i].ColorMaskHsv;
                        }
                        buffer.CubeData = cubeData;
                    }
                    else
                        buffer.CubeData = null;
                    buffer.GenericData = null;
                    Replace(buffer, raw, CubeStride, data.Count);
                }
                else if (generic != null)
                {
                    var data = generic.InstanceData;
                    if (data == null || data.Length == 0)
                    {
                        buffer.GenericData = null;
                        buffer.CubeData = null;
                        Replace(buffer, ReadOnlySpan<byte>.Empty, 32, 0);
                        continue;
                    }

                    var converted = new GenericInstanceGpu[data.Length];
                    for (var i = 0; i < data.Length; i++)
                    {
                        converted[i] = new GenericInstanceGpu
                        {
                            Row0 = data[i].m_row0.ToVector4(),
                            Row1 = data[i].m_row1.ToVector4(),
                            Row2 = data[i].m_row2.ToVector4(),
                            ColorMaskHsv = data[i].ColorMaskHSV.ToVector4(),
                        };
                    }

                    buffer.GenericData = converted;
                    buffer.CubeData = null;
                    var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<GenericInstanceGpu>(converted));
                    if (Environment.GetEnvironmentVariable("VULKAN_DEBUG_INSTANCES") == "1" && debugGenericLogged < 5)
                    {
                        debugGenericLogged++;
                        var first = converted[0];
                        RenderLog.Info($"Generic instance buffer {buffer.Id}: {data.Length} instances, " +
                                       $"first translation {first.Row0.W},{first.Row1.W},{first.Row2.W}");
                    }
                    Replace(buffer, bytes, GenericInstanceGpu.Size, data.Length);
                }
            }
            finally
            {
                cube?.Dispose();
                generic?.Dispose();
            }
        }
    }

    private void Replace(InstanceBuffer buffer, ReadOnlySpan<byte> data, int stride, int count)
    {
        var old = buffer.Buffer;
        buffer.Stride = stride;
        buffer.Count = count;
        buffer.Buffer = null;

        if (data.Length != 0)
        {
            var gpuBuffer = GpuBuffer.Create(context, (ulong)data.Length,
                VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, hostVisible: false);
            gpuBuffer.DebugName = $"InstanceBuffer {buffer.Id} ({count} x {stride})";
            context.Transfer.UploadBuffer(gpuBuffer, data);
            buffer.Buffer = gpuBuffer;
        }

        old?.Dispose();
        buffer.Revision++;
        Revision++;
    }

    public void Remove(uint id)
    {
        if (!buffers.TryGetValue(id, out var buffer))
            return;

        buffers.Remove(id);
        buffer.Buffer?.Dispose();
        buffer.CubeData = null;
        buffer.GenericData = null;
        buffer.PendingCube?.Dispose();
        buffer.PendingGeneric?.Dispose();
        buffer.PendingCube = null;
        buffer.PendingGeneric = null;
        buffer.Revision++;
        Revision++;
    }

    public void Dispose()
    {
        foreach (var buffer in buffers.Values)
        {
            buffer.Buffer?.Dispose();
            buffer.PendingCube?.Dispose();
            buffer.PendingGeneric?.Dispose();
        }
        buffers.Clear();
    }
}
