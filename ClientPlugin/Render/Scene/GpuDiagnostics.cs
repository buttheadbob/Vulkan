using System.Runtime.InteropServices;

namespace ClientPlugin.Render.Scene;

// GPU counters for the GPU-driven opaque path. Must match GpuDiagnostics in Scene/Culling.slang.
// The culling compute increments these atomics; the CPU reads the previous use of a frame slot
// (after its fence) for the diagnostics overlay.
[StructLayout(LayoutKind.Sequential)]
internal struct GpuDiagnosticsCounters
{
    public uint Triangles;
    public uint Parts;
    public uint Instances;
    public uint VisibleActors;
    public uint CulledActors;
    public uint InvalidMaterials;
    public uint FirstInvalidPart;
    public uint FirstInvalidSlot;
    public uint InvalidDrawData;
    public uint FirstInvalidDrawPart;
    public uint FirstInvalidDrawKind; // 1: vertices, 2: indices, 3: instances, 4: skinned vertices
    public uint GenericInstancesDrawn;
    public uint BlockTriangles;      // forward triangles from per-block lists (grid cells)
    public uint Lod0Triangles;       // forward triangles drawn at LOD0
    public uint BlockLod0Triangles;  // both
}
