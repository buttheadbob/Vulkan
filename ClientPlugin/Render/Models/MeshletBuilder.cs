using System;
using System.Collections.Generic;
using VRage.Import;
using VRageMath;

namespace ClientPlugin.Render.Models;

// Meshlets for the mesh-shader geometry path (Docs/Roadmap.md A3, VULKAN_MESHLETS=1): every part's index range is split
// greedily, in the vertex-cache-optimised triangle order, into meshlets of at most MaxVertices vertices and
// MaxTriangles triangles. Per meshlet: a bounding sphere and a normal cone (axis + cosine of the largest angle between
// the axis and a triangle normal) for frustum/back-face/occlusion culling in the mesh shader. The cone is built from
// the OUTWARD winding normals, -cross(b - a, c - a): SE meshes are right-handed with clockwise front faces, so the
// right-hand cross product of a front face points away from the viewer (checked against the stored vertex normals:
// WindingAgree / WindingDisagree, logged with the load statistics).
//
// Packed layout (uints; written into the shared meshlet pool, offsets absolute in the pool):
//   descriptors, DescriptorUints each: [0] vertex list offset, [1] triangle list offset, [2] vertexCount | triangleCount << 8,
//   [3] the part's meshlet count (first meshlet of a part only; the task shader reads it), [4..6] centre xyz (float bits),
//   [7] radius, [8..10] cone axis, [11] cone cosine (-1: no cone)
//   vertex lists: global vertex indices (into the LOD's vertex buffer)
//   triangle lists: local indices i0 | i1 << 8 | i2 << 16
internal static class MeshletBuilder
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("VULKAN_MESHLETS") == "1";
    public const int MaxVertices = 64;
    public const int MaxTriangles = 124;
    public const int DescriptorUints = 12;

    public sealed class Result
    {
        public readonly List<uint> Descriptors = new();
        public readonly List<uint> Vertices = new();
        public readonly List<uint> Triangles = new();
        // Per part (same order as the input ranges): first meshlet index and count.
        public readonly List<(int First, int Count)> Parts = new();
        public int MeshletCount => Descriptors.Count / DescriptorUints;
        public int TotalUints => Descriptors.Count + Vertices.Count + Triangles.Count;

        // Packs into one array with absolute offsets for a pool block starting at baseOffset (uints).
        public uint[] Pack(uint baseOffset)
        {
            var packed = new uint[TotalUints];
            var vertexBase = baseOffset + (uint)Descriptors.Count;
            var triangleBase = vertexBase + (uint)Vertices.Count;
            for (var i = 0; i < Descriptors.Count; i++)
                packed[i] = Descriptors[i];
            for (var m = 0; m < MeshletCount; m++)
            {
                packed[m * DescriptorUints] += vertexBase;
                packed[m * DescriptorUints + 1] += triangleBase;
            }
            Vertices.CopyTo(packed, Descriptors.Count);
            Triangles.CopyTo(packed, Descriptors.Count + Vertices.Count);
            return packed;
        }
    }

    public static long WindingAgree, WindingDisagree;

    public static Result Build(uint[] indices, Vector4[] positions, IReadOnlyList<(int Start, int Count)> ranges,
        uint[] normals = null)
    {
        if (normals != null && normals.Length == positions.Length)
            CountWinding(indices, positions, normals);
        var result = new Result();
        var stamp = new int[positions.Length];
        Array.Fill(stamp, -1);
        var local = new byte[positions.Length];
        var meshletId = 0;
        var vertices = new List<uint>(MaxVertices);
        var triangles = new List<uint>(MaxTriangles);
        var order = new List<int>();
        foreach (var (start, count) in ranges)
        {
            var first = result.MeshletCount;
            var end = Math.Min(start + count, indices.Length);
            // Triangles grouped by the dominant axis of their outward normal (+-X, +-Y, +-Z; stable, so each group
            // keeps the cache-optimised order): a meshlet of a small boxy block otherwise spans several faces and its
            // normal cone covers a hemisphere - never back-face culled (measured 2026-12-17: no gain at all).
            order.Clear();
            for (var group = 0; group < 7; group++)
            {
                for (var i = start; i + 2 < end; i += 3)
                {
                    if (DominantAxis(indices, positions, i) == group)
                        order.Add(i);
                }
                // Keep one direction per meshlet: close the current meshlet between groups.
                order.Add(-1);
            }
            foreach (var i in order)
            {
                if (i < 0)
                {
                    if (triangles.Count > 0)
                    {
                        Flush(result, vertices, triangles, positions);
                        meshletId++;
                    }
                    continue;
                }
                uint a = indices[i], b = indices[i + 1], c = indices[i + 2];
                if (a >= positions.Length || b >= positions.Length || c >= positions.Length)
                    continue;
                var added = (stamp[a] != meshletId ? 1 : 0) + (stamp[b] != meshletId && b != a ? 1 : 0) +
                            (stamp[c] != meshletId && c != a && c != b ? 1 : 0);
                if (vertices.Count + added > MaxVertices || triangles.Count >= MaxTriangles)
                {
                    Flush(result, vertices, triangles, positions);
                    meshletId++;
                }
                var la = Add(a, stamp, local, meshletId, vertices);
                var lb = Add(b, stamp, local, meshletId, vertices);
                var lc = Add(c, stamp, local, meshletId, vertices);
                triangles.Add(la | (uint)lb << 8 | (uint)lc << 16);
            }
            Flush(result, vertices, triangles, positions);
            meshletId++;
            result.Parts.Add((first, result.MeshletCount - first));
            if (result.MeshletCount > first)
                result.Descriptors[first * DescriptorUints + 3] = (uint)(result.MeshletCount - first);
        }
        return result;
    }

    // Every uploaded part: first descriptor -> meshlet count. GpuSceneDraws.CheckMeshCommands compares the commands the
    // culling shader wrote against it.
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, uint> UploadedParts = new();

    // Guard before upload: every offset, count and index of a packed block must stay inside the block and the model's
    // vertex buffer. The mesh shader reads them through raw buffer addresses, where a wrong value is a GPU page fault or a
    // hang instead of an error. Returns null when valid, otherwise what is wrong.
    public static string Validate(uint[] packed, uint baseOffset, Result result, int vertexCount)
    {
        ulong end = (ulong)baseOffset + (ulong)packed.Length;
        if (end > uint.MaxValue || (baseOffset & 0xC0000000u) != 0u)
            return $"pool offset {baseOffset} does not fit the 30-bit meshlet start";
        var count = result.MeshletCount;
        for (var m = 0; m < count; m++)
        {
            var d = m * DescriptorUints;
            ulong vertexOffset = packed[d], triangleOffset = packed[d + 1];
            uint vertices = packed[d + 2] & 0xFFu, triangles = packed[d + 2] >> 8;
            if (vertices is 0 or > MaxVertices || triangles is 0 or > MaxTriangles)
                return $"meshlet {m}: {vertices} vertices, {triangles} triangles";
            if (vertexOffset < baseOffset || vertexOffset + vertices > end ||
                triangleOffset < baseOffset || triangleOffset + triangles > end)
                return $"meshlet {m}: lists at {vertexOffset}/{triangleOffset} outside the block {baseOffset}..{end}";
            for (var i = 0u; i < vertices; i++)
            {
                if (packed[vertexOffset - baseOffset + i] >= (uint)vertexCount)
                    return $"meshlet {m}: vertex index {packed[vertexOffset - baseOffset + i]} of {vertexCount}";
            }
            for (var i = 0u; i < triangles; i++)
            {
                var t = packed[triangleOffset - baseOffset + i];
                if ((t & 0xFFu) >= vertices || (t >> 8 & 0xFFu) >= vertices || (t >> 16) >= vertices)
                    return $"meshlet {m}: triangle {i} = {t:x} with {vertices} vertices";
            }
            for (var i = 4; i < DescriptorUints; i++)
            {
                if (!float.IsFinite(BitConverter.UInt32BitsToSingle(packed[d + i])))
                    return $"meshlet {m}: non-finite bounds";
            }
        }
        foreach (var (first, parts) in result.Parts)
        {
            if (parts > 0 && (first < 0 || first + parts > count || packed[first * DescriptorUints + 3] != (uint)parts))
                return $"part at {first}: count {parts}, stored {packed[first * DescriptorUints + 3]}, {count} meshlets";
        }
        return null;
    }

    // 0..5: +X, -X, +Y, -Y, +Z, -Z of the outward normal; 6: degenerate or invalid.
    private static int DominantAxis(uint[] indices, Vector4[] positions, int i)
    {
        uint ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
        if (ia >= positions.Length || ib >= positions.Length || ic >= positions.Length)
            return 6;
        var a = positions[ia];
        var b = positions[ib];
        var c = positions[ic];
        var n = -Vector3.Cross(new Vector3(b.X - a.X, b.Y - a.Y, b.Z - a.Z), new Vector3(c.X - a.X, c.Y - a.Y, c.Z - a.Z));
        var ax = MathF.Abs(n.X);
        var ay = MathF.Abs(n.Y);
        var az = MathF.Abs(n.Z);
        if (ax + ay + az <= 0f)
            return 6;
        if (ax >= ay && ax >= az)
            return n.X >= 0f ? 0 : 1;
        if (ay >= az)
            return n.Y >= 0f ? 2 : 3;
        return n.Z >= 0f ? 4 : 5;
    }

    public static long ConeMeshlets, NoConeMeshlets;

    private static byte Add(uint vertex, int[] stamp, byte[] local, int meshletId, List<uint> vertices)
    {
        if (stamp[vertex] != meshletId)
        {
            stamp[vertex] = meshletId;
            local[vertex] = (byte)vertices.Count;
            vertices.Add(vertex);
        }
        return local[vertex];
    }

    private static void Flush(Result result, List<uint> vertices, List<uint> triangles, Vector4[] positions)
    {
        if (triangles.Count == 0)
        {
            vertices.Clear();
            return;
        }
        // Bounding sphere: AABB centre, farthest vertex.
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var v in vertices)
        {
            var p = new Vector3(positions[v].X, positions[v].Y, positions[v].Z);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        var center = (min + max) * 0.5f;
        var radiusSq = 0f;
        foreach (var v in vertices)
            radiusSq = Math.Max(radiusSq, Vector3.DistanceSquared(new Vector3(positions[v].X, positions[v].Y, positions[v].Z), center));

        // Normal cone (winding normals, as the rasteriser's front-face test sees them).
        var axis = Vector3.Zero;
        Span<Vector3> normals = stackalloc Vector3[MaxTriangles];
        var normalCount = 0;
        foreach (var packed in triangles)
        {
            var n = TriangleNormal(packed, vertices, positions);
            if (n.LengthSquared() > 0f)
            {
                normals[normalCount++] = n;
                axis += n;
            }
        }
        var cosine = -1f;
        if (normalCount > 0 && axis.LengthSquared() > 1e-12f)
        {
            axis = Vector3.Normalize(axis);
            cosine = 1f;
            for (var i = 0; i < normalCount; i++)
                cosine = Math.Min(cosine, Vector3.Dot(axis, normals[i]));
            if (cosine <= 0.0001f)
                cosine = -1f; // normals spread over a hemisphere or more: never back-face culled
        }
        else
            axis = Vector3.UnitZ;
        System.Threading.Interlocked.Increment(ref cosine > 0f ? ref ConeMeshlets : ref NoConeMeshlets);

        var d = result.Descriptors;
        d.Add((uint)result.Vertices.Count);   // relative; Pack adds the pool offsets
        d.Add((uint)result.Triangles.Count);
        d.Add((uint)vertices.Count | (uint)triangles.Count << 8);
        d.Add(0u);
        d.Add(BitConverter.SingleToUInt32Bits(center.X));
        d.Add(BitConverter.SingleToUInt32Bits(center.Y));
        d.Add(BitConverter.SingleToUInt32Bits(center.Z));
        d.Add(BitConverter.SingleToUInt32Bits(MathF.Sqrt(radiusSq)));
        d.Add(BitConverter.SingleToUInt32Bits(axis.X));
        d.Add(BitConverter.SingleToUInt32Bits(axis.Y));
        d.Add(BitConverter.SingleToUInt32Bits(axis.Z));
        d.Add(BitConverter.SingleToUInt32Bits(cosine));
        result.Vertices.AddRange(vertices);
        result.Triangles.AddRange(triangles);
        vertices.Clear();
        triangles.Clear();
    }

    private static Vector3 TriangleNormal(uint packed, List<uint> vertices, Vector4[] positions)
    {
        var a = positions[vertices[(int)(packed & 0xFF)]];
        var b = positions[vertices[(int)(packed >> 8 & 0xFF)]];
        var c = positions[vertices[(int)(packed >> 16 & 0xFF)]];
        // Outward (front-face) normal: minus the right-hand cross product (see the class comment).
        var n = -Vector3.Cross(new Vector3(b.X - a.X, b.Y - a.Y, b.Z - a.Z), new Vector3(c.X - a.X, c.Y - a.Y, c.Z - a.Z));
        var length = n.Length();
        return length > 1e-12f ? n / length : Vector3.Zero;
    }

    // Diagnostics: does -cross agree with the stored (outward) vertex normals? Sampled (every 7th triangle).
    private static void CountWinding(uint[] indices, Vector4[] positions, uint[] normals)
    {
        long agree = 0, disagree = 0;
        for (var i = 0; i + 2 < indices.Length; i += 21)
        {
            uint ia = indices[i], ib = indices[i + 1], ic = indices[i + 2];
            if (ia >= positions.Length || ib >= positions.Length || ic >= positions.Length)
                continue;
            var a = positions[ia];
            var b = positions[ib];
            var c = positions[ic];
            var n = -Vector3.Cross(new Vector3(b.X - a.X, b.Y - a.Y, b.Z - a.Z), new Vector3(c.X - a.X, c.Y - a.Y, c.Z - a.Z));
            var vertexNormal = VF_Packer.UnpackNormal(normals[ia]) + VF_Packer.UnpackNormal(normals[ib]) +
                               VF_Packer.UnpackNormal(normals[ic]);
            var dot = Vector3.Dot(n, vertexNormal);
            if (dot > 0f)
                agree++;
            else if (dot < 0f)
                disagree++;
        }
        System.Threading.Interlocked.Add(ref WindingAgree, agree);
        System.Threading.Interlocked.Add(ref WindingDisagree, disagree);
    }
}
