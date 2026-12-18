// Opaque world geometry: MWM meshes with the stock material channels.
// Camera-relative: world matrices already have the camera position subtracted and the view matrix is
// rotation only. Depth is reverse-Z (0 = far); the projection is Y-flipped for Vulkan in C#.

import Common.Bindless;
import Common.Color;
import Common.Environment;
import Common.Lighting;

// Must match ClientPlugin/Render/Scene/ModelPass.cs (std430, 48 bytes)
struct DrawMaterial
{
    float4 colorMulEmissive; // rgb: multiplier, w: emissivity
    uint colorMetal;
    uint normalGloss;
    uint extensions;
    uint alphamask;
    uint flags;
    float depthBias;
    uint pad0;
    uint pad1;
};

enum MaterialFlags : uint
{
    HasColorMetal = 1,
    HasNormalGloss = 2,
    HasExtensions = 4,
    HasAlphamask = 8,
    HasTangent = 16,
    AlphaMasked = 32,
    Instanced = 64,
    MetalnessColorable = 128,
    Decal = 256, // static decal cutout: nudge the clip-space depth like stock VertexStage
    Screen = 512, // generated LCD target: never take metalness from its alpha channel
    GenericInstanced = 1024, // instance buffer holds MyInstanceData (32 B) instead of MyCubeInstanceData
    VoxelDebris = 2048, // ore/stone floating objects: voxel material triplanar in object space (see shadeFragment)
};

// Must match ClientPlugin/Render/Models/ModelCache.cs (32 bytes)
struct ModelVertex
{
    float4 position;
    float2 texcoord;
    uint normal;
    uint tangent;
};

// MyCubeInstanceData: 32 bytes of bone bytes the static cube path ignores, then the packed
// ortho matrix (Vector4.PackOrthoMatrix) and the instance key color. Must match InstanceBuffers.cs.
struct CubeInstance
{
    uint4 bones0;
    uint4 bones1;
    float4 translationAndRot;
    float4 colorMaskHsv;
};

// Generic instance (64 bytes): three float4 local matrix columns (M11,M21,M31,M41 / ...) plus
// the key color. InstanceBuffers.cs converts MyInstanceData to this layout on upload.
struct GenericInstance
{
    float4 row0;
    float4 row1;
    float4 row2;
    float4 colorMaskHsv;
};

// Per-draw data written by Scene/Culling.slang (240 bytes, instancing included). The indirect path reads everything from
// here, so the CPU submits one draw per bucket instead of one per part.
struct DrawData
{
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    float4 colorMaskHsv;
    DrawMaterial material;
    ModelVertex* vertices;
    uint* indices;
    uint indexStart;
    uint indexCount;
    uint lightMaskLow;  // lights 0..31 overlapping the actor (culling pass)
    uint lightMaskHigh; // lights 32..63
    CubeInstance* instances;
    uint instanceStart;
    uint instanceCount;
    uint cascadeMask; // shadow draws: bit i = overlaps sun cascade i (0 = every cascade)
    uint meshletStart; // mesh-shader path: the part's first meshlet descriptor (uint offset in the meshlet pool)
    // Previous frame's world rows, camera-relative to the current camera (TAA motion vectors).
    float4 prevWorld0;
    float4 prevWorld1;
    float4 prevWorld2;
    // Compacted visible-block indices (Scene/CubeCull.slang), relative to instanceStart; null = all instances.
    uint* instanceIndices;
};

// Must match ClientPlugin/Render/Scene/ModelPass.cs
struct PushConstants
{
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    float4 colorMaskHsv;
    FrameConstants* frame;
    DrawMaterial* material;
    ModelVertex* vertices;
    CubeInstance* instances;
    uint instanceStart;
    DrawData* drawData; // 0 for direct draws, bucket draw data for vkCmdDrawIndirectCount
};

// Base6Directions.GetVector order (VRage.Math), see VertexTransformations.hlsli
static const float3 PACKED_DIR[6] =
{
    float3(0, 0, -1), float3(0, 0, 1), float3(-1, 0, 0),
    float3(1, 0, 0), float3(0, 1, 0), float3(0, -1, 0)
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

// VF_Packer.UnpackNormal / VertexTransformations.hlsli unpack_normal
float3 unpackNormal(uint packed)
{
    uint2 p = uint2(packed & 0xFFFF, packed >> 16);
    float zsign = -1.0;
    if (p.x > 32767)
    {
        zsign = 1.0;
        p.x &= 0x7FFF;
    }

    float2 xy = float2(p) / 32767.0;
    xy = 2.0 * xy - 1.0;
    return float3(xy, zsign * sqrt(saturate(1.0 - dot(xy, xy))));
}

// VF_Packer.UnpackTangentSign / VertexTransformations.hlsli unpack_tangent_sign
float4 unpackTangentSign(uint packed)
{
    float4 p = float4(packed & 0xFF, (packed >> 8) & 0xFF, (packed >> 16) & 0xFF, packed >> 24) / 255.0;
    float sign = p.w > 0.5 ? 1.0 : -1.0;
    float zsign = p.y > 0.5 ? 1.0 : -1.0;
    if (zsign > 0.0)
        p.y -= 0.5;
    if (sign > 0.0)
        p.w -= 0.5;

    float2 xy = 256.0 * (p.xz + 256.0 * p.yw);
    xy /= 32767.0;
    xy = 2.0 * xy - 1.0;
    return float4(xy, zsign * sqrt(saturate(1.0 - dot(xy, xy))), sign);
}

// Build the generic-instance local matrix from MyInstanceData's stored columns (row0..2 are
// (M11,M21,M31,M41), ...), matching stock construct_matrix_43: the true rotation rows are
// (row0.x,row1.x,row2.x), (row0.y,row1.y,row2.y), (row0.z,row1.z,row2.z). The game already orients
// environment items to the local planet up (measured 0.0 deg with VULKAN_DEBUG_INSTANCES=1, "Tree tilt");
// an earlier re-levelling to the camera up tilted trees whenever the camera up differed from theirs.
float3x3 genericInstanceRotation(float4 row0, float4 row1, float4 row2)
{
    return float3x3(
        float3(row0.x, row1.x, row2.x),
        float3(row0.y, row1.y, row2.y),
        float3(row0.z, row1.z, row2.z));
}

// Math/Color.hlsli
float3 hsvToRgb(float3 hsv)
{
    float4 k = float4(1.0, 2.0 / 3.0, 1.0 / 3.0, 3.0);
    float3 p = abs(frac(hsv.xxx + k.xyz) * 6.0 - k.www);
    return hsv.z * lerp(k.xxx, saturate(p - k.xxx), hsv.y);
}

float3 rgbToHsv(float3 rgb)
{
    float4 k = float4(0.0, -1.0 / 3.0, 2.0 / 3.0, -1.0);
    float4 p = lerp(float4(rgb.bg, k.wz), float4(rgb.gb, k.xy), step(rgb.b, rgb.g));
    float4 q = lerp(float4(p.xyw, rgb.r), float4(rgb.r, p.yzx), step(p.x, rgb.r));
    float d = q.x - min(q.w, q.y);
    float e = 1.0e-10;
    return float3(abs(q.z + (q.w - q.y) / (6.0 * d + e)), d / (q.x + e), q.x);
}

float3 srgbToRgb(float3 srgb)
{
    return lerp(srgb / 12.92, pow((abs(srgb) + 0.055) / 1.055, 2.4), step(0.04045, srgb));
}

float3 rgbToSrgb(float3 rgb)
{
    return lerp(rgb * 12.92, pow(abs(rgb), 1.0 / 2.4) * 1.055 - 0.055, step(0.0031308, rgb));
}

// Geometry/Materials/PixelUtilsMaterials.hlsli ColorizeGray.
float3 colorizeGray(float3 texel, float3 hsvmask, float coloring)
{
    if (coloring <= 0.0)
        return texel;

    float3 hsv = rgbToHsv(rgbToSrgb(texel));
    hsv.xy = 0;
    float3 finalHsv = saturate(hsv + hsvmask);
    return lerp(texel, srgbToRgb(hsvToRgb(finalHsv)), coloring);
}

struct VertexOutput
{
    float4 position;
    float2 uv;
    float3 normal;
    float4 tangent;
    float3 worldPosition;
    float4 colorMaskHsv; // per draw / instance
    uint drawIndex;
    float4 previousClip; // TAA motion: the previous frame's clip position (unjittered), z unused
};

// What travels from the vertex to the fragment stage, packed into 5 slots instead of 8: every slot is exported per vertex.
struct VertexPacket
{
    float4 position : SV_Position;
    float4 uvPrevious : TEXCOORD0;     // uv, previousClip.xy
    float4 normalPrevious : TEXCOORD1; // normal, previousClip.w
    float4 tangent : TEXCOORD2;
    float3 worldPosition : TEXCOORD3;
    nointerpolation uint3 perDraw : TEXCOORD4; // colorMaskHsv as half floats, drawIndex
};

VertexPacket packVertex(VertexOutput v)
{
    VertexPacket p;
    p.position = v.position;
    p.uvPrevious = float4(v.uv, v.previousClip.xy);
    p.normalPrevious = float4(v.normal, v.previousClip.w);
    p.tangent = v.tangent;
    p.worldPosition = v.worldPosition;
    p.perDraw = uint3(f32tof16(v.colorMaskHsv.x) | (f32tof16(v.colorMaskHsv.y) << 16),
                      f32tof16(v.colorMaskHsv.z) | (f32tof16(v.colorMaskHsv.w) << 16), v.drawIndex);
    return p;
}

VertexOutput unpackVertex(VertexPacket p)
{
    VertexOutput v;
    v.position = p.position;
    v.uv = p.uvPrevious.xy;
    v.normal = p.normalPrevious.xyz;
    v.tangent = p.tangent;
    v.worldPosition = p.worldPosition;
    v.colorMaskHsv = float4(f16tof32(p.perDraw.x & 0xffffu), f16tof32(p.perDraw.x >> 16),
                            f16tof32(p.perDraw.y & 0xffffu), f16tof32(p.perDraw.y >> 16));
    v.drawIndex = p.perDraw.z;
    v.previousClip = float4(p.uvPrevious.zw, 0.0, p.normalPrevious.w);
    return v;
}

VertexOutput invalidVertexOutput()
{
    VertexOutput output;
    output.position = float4(2.0, 2.0, 2.0, 1.0); // outside the clip volume
    output.uv = float2(0.0, 0.0);
    output.normal = float3(0.0, 0.0, 1.0);
    output.tangent = float4(1.0, 0.0, 0.0, 1.0);
    output.worldPosition = float3(0.0, 0.0, 0.0);
    output.colorMaskHsv = float4(0.0, 0.0, 0.0, 0.0);
    output.drawIndex = 0;
    output.previousClip = float4(0.0, 0.0, 0.0, 1.0);
    return output;
}

[shader("vertex")]
VertexPacket vertexMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID,
    uint drawIndex : SV_DrawIndex)
{
    return packVertex(modelVertex(vertexId, instanceId, drawIndex));
}

// Per-block occlusion: draw instance N is the N-th visible block of the phase's compacted list (null = all blocks).
uint visibleInstance(uint* instanceIndices, uint instanceId)
{
#if defined(MESHLETS)
    // In the task / mesh stages the instance is uniform per workgroup, and a driver may then execute the load without
    // honouring the branch (lavapipe does: segfault on the null list). Never form an address that is not readable.
    bool hasList = instanceIndices != nullptr;
    uint* readable = hasList ? instanceIndices : (uint*)push.drawData;
    uint mapped = readable[hasList ? instanceId : 0u];
    return hasList ? mapped : instanceId;
#else
    if (instanceIndices != nullptr)
        return instanceIndices[instanceId];
    return instanceId;
#endif
}

#if defined(MESHLETS)
// Mesh-shader geometry path (Docs/Roadmap.md A3, VULKAN_MESHLETS=1; first slice: the depth pre-pass, no culling yet).
// One workgroup per (meshlet, instance) of a GPU-driven draw: X = meshlet of the part (Models/MeshletBuilder.cs),
// Y = instance. Vertices go through modelVertex like the vertex path (bit-identical positions for the colour pass).
// GPU-driven draws do not use push.vertices: the mesh path passes the meshlet pool address there. Only compiled into
// the ModelMesh module (shaders.json): a module declaring MeshShadingEXT must not be loaded without the extension.
static const uint MeshletDescriptorUints = 12;

static const uint MeshletNoCull = 0x80000000u; // skinned draw: bind-pose bounds, no meshlet culling
static const uint MeshletNoCone = 0x40000000u; // two-sided / generic-instance draw: no back-face cone test

float4 meshletPlane(float4 p)
{
    float lengthSq = dot(p.xyz, p.xyz);
    return lengthSq > 1e-12 ? p * rsqrt(lengthSq) : p;
}

// Frustum and back-face cone test of one meshlet (Models/MeshletBuilder.cs bounds and outward-normal cone) under the
// draw's instance and world transforms (camera-relative, like modelVertex).
bool meshletVisible(DrawData draw, uint instanceId, uint* pool, uint descriptor, uint flags)
{
    if ((flags & MeshletNoCull) != 0u)
        return true;
    float3 center = asfloat(uint3(pool[descriptor + 4], pool[descriptor + 5], pool[descriptor + 6]));
    float radius = asfloat(pool[descriptor + 7]);
    float3 axis = asfloat(uint3(pool[descriptor + 8], pool[descriptor + 9], pool[descriptor + 10]));
    float coneCos = asfloat(pool[descriptor + 11]);

    float3x3 instanceRotation = float3x3(float3(1, 0, 0), float3(0, 1, 0), float3(0, 0, 1));
    float3 instanceTranslation = float3(0.0, 0.0, 0.0);
    if ((draw.material.flags & uint(MaterialFlags.Instanced)) != 0)
    {
        if (draw.instances == nullptr)
            return true;
        instanceId = visibleInstance(draw.instanceIndices, instanceId);
        if ((draw.material.flags & uint(MaterialFlags.GenericInstanced)) != 0)
        {
            GenericInstance instance = ((GenericInstance*)draw.instances)[draw.instanceStart + instanceId];
            instanceRotation = genericInstanceRotation(instance.row0, instance.row1, instance.row2);
            instanceTranslation = float3(instance.row0.w, instance.row1.w, instance.row2.w);
        }
        else
        {
            CubeInstance instance = draw.instances[draw.instanceStart + instanceId];
            float4 packed = instance.translationAndRot;
            int dir = (int)packed.w;
            float3 forward = PACKED_DIR[dir / 6];
            float3 up = PACKED_DIR[dir - (dir / 6) * 6];
            instanceRotation = float3x3(cross(up, -forward), up, -forward);
            instanceTranslation = packed.xyz;
        }
    }
    float4 p = float4(mul(center, instanceRotation) + instanceTranslation, 1.0);
    float3 world = float3(dot(p, draw.world0), dot(p, draw.world1), dot(p, draw.world2));
    float3x3 worldRotation = transpose(float3x3(draw.world0.xyz, draw.world1.xyz, draw.world2.xyz));
    float3x3 total = mul(instanceRotation, worldRotation);
    float scale = max(length(total[0]), max(length(total[1]), length(total[2])));
    float r = radius * scale * 1.01 + 0.01;

    FrameConstants* frame = push.frame;
    float4 c0 = frame.viewProj0;
    float4 c1 = frame.viewProj1;
    float4 c2 = frame.viewProj2;
    float4 c3 = frame.viewProj3;
    float4 planes[5] = { meshletPlane(c3 + c0), meshletPlane(c3 - c0), meshletPlane(c3 + c1), meshletPlane(c3 - c1),
                         meshletPlane(c3 - c2) };
    [unroll]
    for (uint i = 0; i < 5; i++)
    {
        if (dot(planes[i].xyz, world) + planes[i].w < -r)
            return false;
    }

    // Back faces: every point of the sphere sees every normal of the cone from behind when
    // d * cos(beta + alpha) > r (beta: angle between the outward axis and the camera-to-centre direction).
    if ((flags & MeshletNoCone) == 0u && coneCos > 0.0 && determinant(total) > 0.0)
    {
        float3 a = normalize(mul(axis, total));
        float d = length(world);
        if (d > r)
        {
            float cosB = dot(world / d, a);
            float sinB = sqrt(saturate(1.0 - cosB * cosB));
            float sinA = sqrt(saturate(1.0 - coneCos * coneCos));
            if (d * (cosB * coneCos - sinB * sinA) > r)
                return false;
        }
    }
    return true;
}

static const uint MeshletPoolUints = 67108864u; // ModelIndexPool.CapacityBytes / 4

struct MeshletPayload
{
    uint instance;
    // SV_DrawIndex is only valid in the first active stage (Vulkan spec, DrawIndex: "The value read by other stages is
    // poison"), so the mesh stage must get it from here. Reading the built-in there indexed drawData with garbage.
    uint drawIndex;
    uint meshlets[32]; // descriptor offsets of the visible meshlets
};

groupshared MeshletPayload meshletPayload;
groupshared uint meshletPayloadCount;

// Task stage: one workgroup tests 32 meshlets of a (draw, instance) and launches mesh workgroups only for the visible
// ones (a mesh workgroup per meshlet that then culls itself costs about as much as the whole vertex-path pre-pass).
[shader("amplification")]
[numthreads(32, 1, 1)]
void taskMain(uint3 threadId : SV_GroupThreadID, uint3 groupId : SV_GroupID, uint drawIndex : SV_DrawIndex)
{
    uint* pool = (uint*)push.vertices;
    DrawData draw = push.drawData[drawIndex];
    uint flags = draw.meshletStart & (MeshletNoCull | MeshletNoCone);
    uint first = draw.meshletStart & 0x3FFFFFFFu;
    // Guard: a start outside the pool launches nothing.
    uint meshletCount = first < MeshletPoolUints - 12u ? pool[first + 3] : 0u;
    uint meshlet = groupId.x * 32u + threadId.x;
    if (threadId.x == 0u)
        meshletPayloadCount = 0u;
    GroupMemoryBarrierWithGroupSync();
    uint descriptor = first + meshlet * MeshletDescriptorUints;
    // Debug view 97 (cost measurement): every meshlet culled - the task-stage cost alone.
    bool visible = meshlet < meshletCount && (int)push.frame.colorizeHsv.w != 97 &&
                   meshletVisible(draw, groupId.y, pool, descriptor, flags);
    if (visible)
    {
        uint slot;
        InterlockedAdd(meshletPayloadCount, 1u, slot);
        meshletPayload.meshlets[slot] = descriptor;
    }
    GroupMemoryBarrierWithGroupSync();
    meshletPayload.instance = groupId.y;
    meshletPayload.drawIndex = drawIndex;
    DispatchMesh(meshletPayloadCount, 1, 1, meshletPayload);
}

[shader("mesh")]
[numthreads(64, 1, 1)]
[outputtopology("triangle")]
void meshMain(uint3 threadId : SV_GroupThreadID, uint3 groupId : SV_GroupID,
              in payload MeshletPayload payload, out vertices VertexPacket verts[64], out indices uint3 triangles[124])
{
    uint* pool = (uint*)push.vertices;
    uint descriptor = payload.meshlets[groupId.x];
    uint instance = payload.instance;
    uint drawIndex = payload.drawIndex;
    uint vertexOffset = pool[descriptor];
    uint triangleOffset = pool[descriptor + 1];
    uint counts = pool[descriptor + 2];
    uint vertexCount = min(counts & 0xFFu, 64u);
    uint triangleCount = min((counts >> 8) & 0xFFu, 124u);
    if (vertexOffset >= MeshletPoolUints - 64u || triangleOffset >= MeshletPoolUints - 124u)
        vertexCount = triangleCount = 0u; // guard: lists outside the pool draw nothing
    SetMeshOutputCounts(vertexCount, triangleCount);
    uint lane = threadId.x;
    if (lane < vertexCount)
        verts[lane] = packVertex(modelVertex(pool[vertexOffset + lane], instance, drawIndex));
    for (uint t = lane; t < triangleCount; t += 64u)
    {
        uint packed = pool[triangleOffset + t];
        triangles[t] = uint3(packed & 0xFFu, (packed >> 8) & 0xFFu, (packed >> 16) & 0xFFu);
    }
}
#endif

VertexOutput modelVertex(uint vertexId, uint instanceId, uint drawIndex)
{
    DrawMaterial material;
    ModelVertex vertex;
    float4 world0;
    float4 world1;
    float4 world2;
    float4 world3;
    float4 colorMaskHsv;
    float4 prevWorld0;
    float4 prevWorld1;
    float4 prevWorld2;
    CubeInstance* cubeInstances = push.instances;
    uint cubeInstanceStart = push.instanceStart;

    if (push.drawData != nullptr)
    {
        // GPU-driven path: indexed draws from the shared model index pool, so SV_VertexID is already the
        // model-local vertex index (the hardware vertex cache reuses shared vertices).
        DrawData draw = push.drawData[drawIndex];
        if (draw.vertices == nullptr || draw.indices == nullptr ||
            (((draw.material.flags & uint(MaterialFlags.Instanced)) != 0) && draw.instances == nullptr))
            return invalidVertexOutput();
        material = draw.material;
        vertex = draw.vertices[vertexId];
        world0 = draw.world0;
        world1 = draw.world1;
        world2 = draw.world2;
        world3 = draw.world3;
        prevWorld0 = draw.prevWorld0;
        prevWorld1 = draw.prevWorld1;
        prevWorld2 = draw.prevWorld2;
        colorMaskHsv = draw.colorMaskHsv;
        cubeInstances = draw.instances;
        cubeInstanceStart = draw.instanceStart;
        instanceId = visibleInstance(draw.instanceIndices, instanceId);
#if defined(MESHLETS)
        // Same reason as in visibleInstance: the instance reads below must be readable even when the branch is not taken.
        if (cubeInstances == nullptr)
        {
            cubeInstances = (CubeInstance*)push.frame;
            cubeInstanceStart = 0;
            instanceId = 0;
        }
#endif
    }
    else
    {
        if (push.vertices == nullptr)
            return invalidVertexOutput();
        material = *push.material;
        vertex = push.vertices[vertexId];
        world0 = push.world0;
        world1 = push.world1;
        world2 = push.world2;
        world3 = push.world3;
        prevWorld0 = world0;
        prevWorld1 = world1;
        prevWorld2 = world2;
        colorMaskHsv = push.colorMaskHsv;
    }

    if ((material.flags & uint(MaterialFlags.Instanced)) != 0 && cubeInstances == nullptr)
        return invalidVertexOutput();

    // precise (no FMA contraction): the depth pre-pass (fragmentDepth) and the colour pass must compute bit-identical
    // positions with different fragment stages attached.
    precise float4 position = vertex.position;
    float3 normal = unpackNormal(vertex.normal);
    float4 tangent = unpackTangentSign(vertex.tangent);
    float3x3 instanceRotation = float3x3(float3(1, 0, 0), float3(0, 1, 0), float3(0, 0, 1));

    if ((material.flags & uint(MaterialFlags.Instanced)) != 0)
    {
        if ((material.flags & uint(MaterialFlags.GenericInstanced)) != 0)
        {
            // MyInstanceData stores (M11,M21,M31,M41), (M12,M22,M32,M42), (M13,M23,M33,M43):
            // the columns of the row-vector local matrix (stock's construct_matrix_43 transposes
            // them back). Build the real rotation rows and translation from those columns; using
            // the stored float4s directly as rows would rotate by the transpose (upright only when
            // local up is near world up, sideways everywhere else on a planet).
            GenericInstance instance =
                ((GenericInstance*)cubeInstances)[cubeInstanceStart + instanceId];
            float4 row0 = instance.row0;
            float4 row1 = instance.row1;
            float4 row2 = instance.row2;
            instanceRotation = genericInstanceRotation(row0, row1, row2);
            float3 instanceTranslation = float3(row0.w, row1.w, row2.w);
            position = float4(mul(position.xyz, instanceRotation) + instanceTranslation, 1.0);
            normal = mul(normal, instanceRotation);
            tangent.xyz = mul(tangent.xyz, instanceRotation);
            colorMaskHsv = float4(instance.colorMaskHsv.xyz, colorMaskHsv.w); // w: actor dithering
        }
        else
        {
            // MyCubeInstanceData packed ortho matrix (Vector4.PackOrthoMatrix, VRage.Math)
            CubeInstance instance = cubeInstances[cubeInstanceStart + instanceId];
            float4 packed = instance.translationAndRot;
            int dir = (int)packed.w;
            float3 forward = PACKED_DIR[dir / 6];
            float3 up = PACKED_DIR[dir - (dir / 6) * 6];
            float3 right = cross(up, -forward);

            // Row-vector cube matrix, as VertexTransformations.hlsli translation_rotation_matrix.
            // HLSL/Slang mul(rowVector, matrix) uses the matrix columns; using dot(position, row)
            // here would apply the transpose. The packed matrix has a translation row, added after
            // the rotation.
            instanceRotation = float3x3(right, up, -forward);
            float3 translation = packed.xyz;
            position = float4(mul(position.xyz, instanceRotation) + translation, 1.0);

            normal = mul(normal, instanceRotation);
            tangent.xyz = mul(tangent.xyz, instanceRotation);
            colorMaskHsv = float4(instance.colorMaskHsv.xyz, colorMaskHsv.w); // w: actor dithering
        }
    }

    // Row-vector convention: clip = mul(mul(position, world), viewProjection)
    precise float4 worldPosition4 = float4(dot(position, world0),
                                   dot(position, world1),
                                   dot(position, world2),
                                   1.0);
    precise float4 clip = float4(dot(worldPosition4, push.frame.viewProj0),
                         dot(worldPosition4, push.frame.viewProj1),
                         dot(worldPosition4, push.frame.viewProj2),
                         dot(worldPosition4, push.frame.viewProj3));

    // Previous-frame position (relative to the previous camera) for TAA motion vectors.
    float4 previousPosition = float4(dot(position, prevWorld0) + push.frame.cameraDelta.x,
                                     dot(position, prevWorld1) + push.frame.cameraDelta.y,
                                     dot(position, prevWorld2) + push.frame.cameraDelta.z, 1.0);
    float4 previousClip = float4(dot(previousPosition, push.frame.prevViewProj0),
                                 dot(previousPosition, push.frame.prevViewProj1),
                                 dot(previousPosition, push.frame.prevViewProj2),
                                 dot(previousPosition, push.frame.prevViewProj3));

    // MyRenderableComponent.ApplyDepthBias: added to clip z, before the perspective divide
    clip.z += material.depthBias * 1e-6;

    // Geometry/Passes/GBuffer/VertexStage.hlsli: static decals are pushed slightly towards the
    // viewer in clip space so they win the depth test against the surface they are applied to.
    if ((material.flags & uint(MaterialFlags.Decal)) != 0)
        clip.z += 0.0001;

    // world0..2 are the columns of the row-vector world matrix (positions use dot(p, worldN)), so the
    // matching direction transform is mul(v, transpose(rows)); without the transpose, normals and
    // tangents got the inverse rotation on every non-axis-aligned grid.
    float3x3 worldRotation = transpose(float3x3(world0.xyz, world1.xyz, world2.xyz));

    VertexOutput output;
    output.position = clip;
    output.previousClip = previousClip;
    output.uv = vertex.texcoord;
    output.normal = normalize(mul(normal, worldRotation));
    output.tangent = float4(normalize(mul(tangent.xyz, worldRotation)), tangent.w);
    output.worldPosition = worldPosition4.xyz;
    output.colorMaskHsv = colorMaskHsv;
    output.drawIndex = drawIndex;
    // Voxel debris: object-space position (tangent.xyz) and normal (uv, tangent.w) for the triplanar lookup, so the
    // texture rotates with the object (stock TriplanarDebris: position_scaled_untranslated).
    if ((material.flags & uint(MaterialFlags.VoxelDebris)) != 0)
    {
        float3 localNormal = normalize(unpackNormal(vertex.normal));
        output.tangent = float4(vertex.position.xyz, localNormal.z);
        output.uv = localNormal.xy;
    }
    return output;
}

// Voxel debris: triplanar sample of a side (XZnY) map, with the top (Y) map on the +Y-facing axis.
float4 sampleDebrisTriplanar(uint sideTexture, uint topTexture, float3 position, float3 normal, float tile)
{
    float3 weights = pow(abs(normal), 4.0);
    weights /= max(weights.x + weights.y + weights.z, 1e-4);
    float3 p = position / max(tile, 1e-3);
    float4 x = sampleTexture(sideTexture, SamplerSlot.AnisotropicWrap, p.zy);
    float4 y = sampleTexture(normal.y > 0.0 ? topTexture : sideTexture, SamplerSlot.AnisotropicWrap, p.xz);
    float4 z = sampleTexture(sideTexture, SamplerSlot.AnisotropicWrap, p.xy);
    return x * weights.x + y * weights.y + z * weights.z;
}

static const float PI = 3.14159265359;

float3 fresnelSchlick(float3 f0, float voh)
{
    return f0 + (1.0 - f0) * pow(1.0 - voh, 5.0);
}

float distributionGGX(float noh, float alpha)
{
    float a2 = alpha * alpha;
    float d = noh * noh * (a2 - 1.0) + 1.0;
    return a2 / max(PI * d * d, 1e-6);
}

float visibilitySmithGGX(float nov, float nol, float alpha)
{
    float a2 = alpha * alpha;
    float gv = nol * sqrt(nov * nov * (1.0 - a2) + a2);
    float gl = nov * sqrt(nol * nol * (1.0 - a2) + a2);
    return 0.5 / max(gv + gl, 1e-4);
}

// Geometry/PixelUtils.hlsli PixelTangentSpace (derivative tangent basis)
float3x3 pixelTangentSpace(float3 normal, float3 position, float2 uv)
{
    float3 dpx = ddx(position);
    float3 dpy = ddy(position);
    float2 duvx = ddx(uv);
    float2 duvy = ddy(uv);

    float3 dpxPerp = cross(normal, dpx);
    float3 dpyPerp = cross(dpy, normal);
    float3 t = dpyPerp * duvx.x + dpxPerp * duvy.x;
    float3 b = dpyPerp * duvx.y + dpxPerp * duvy.y;
    float invMax = rsqrt(max(dot(t, t), dot(b, b)));
    return float3x3(t * invMax, b * invMax, normal);
}


// Shipped Lighting/SpecularPhong.hlsli, used by both the sun and dynamic lights.
// Lighting/Brdf.hlsli ToksvigGloss: narrow normal-map detail also narrows the highlight.
float roughnessToSpecular(float roughness)
{
    return max(2.0 / max(roughness * roughness, 1e-6) - 2.0, 0.0);
}

float specularToGloss(float specular)
{
    return 1.0 - sqrt(2.0 / (specular + 2.0));
}

float toksvigGloss(float gloss, float normalLength)
{
    float specular = roughnessToSpecular(max(1.0 - gloss, 0.001));
    float ft = normalLength / lerp(specular, 1.0, normalLength);
    ft = max(ft, 0.001);
    return specularToGloss(ft * specular);
}

float3 addDirectionalLight(float3 n, float3 albedo, float3 f0, float gloss, float nov,
    float3 toCamera, float3 toLight, float3 color, float glossFactor, float diffuseFactor)
{
    if (glossFactor <= 0.0 && diffuseFactor <= 0.0)
        return 0.0;

    float nol = saturate(dot(n, toLight));
    float3 halfVector = normalize(toLight + toCamera);
    float noh = saturate(dot(n, halfVector));
    float voh = saturate(dot(toCamera, halfVector));
    float roughness = max(1.0 - gloss, 0.04);
    float alpha = roughness * roughness;
    float3 fresnel = fresnelSchlick(f0, voh);
    float specular = distributionGGX(noh, alpha) * visibilitySmithGGX(nov, nol, alpha);
    return (albedo * (nol / PI) * diffuseFactor + fresnel * specular * nol * glossFactor) * color;
}


// Sun shadow depth pass. Reuses the opaque ShaderBytecode.Model module (a standalone vertex-only
// module crashes RADV's pipeline compiler). The four "world" push constants carry the light
// view-projection rows instead of an object matrix.
struct ShadowVertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    nointerpolation uint alphamask : TEXCOORD1;
    nointerpolation uint flags : TEXCOORD2;
};

[shader("vertex")]
ShadowVertexOutput shadowMain(uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID,
    uint drawIndex : SV_DrawIndex, uint baseInstance : SV_StartInstanceLocation)
{
    // Per-cascade shadow lists (push.colorMaskHsv.x = 1) carry the draw-data slot in firstInstance;
    // SV_InstanceID already excludes the base instance.
    if (push.colorMaskHsv.x > 0.5)
        drawIndex = baseInstance;
    // The shadow pass passes the cascade index in push.instanceStart; casters outside it are dropped
    // before the draw data, index, vertex or instance fetches (only the 4-byte mask is read).
    uint cascadeMask = push.drawData[drawIndex].cascadeMask;
    bool otherCascade = cascadeMask != 0 && (cascadeMask & (1u << push.instanceStart)) == 0;
    DrawData draw = (DrawData)0;
    if (!otherCascade)
        draw = push.drawData[drawIndex];
    if (otherCascade || draw.vertices == nullptr || draw.indices == nullptr)
    {
        ShadowVertexOutput invalid;
        invalid.position = float4(2.0, 2.0, 2.0, 1.0);
        invalid.uv = float2(0.0, 0.0);
        invalid.alphamask = 0;
        invalid.flags = 0;
        return invalid;
    }
    // Indexed draw from the shared model index pool: SV_VertexID is the model-local vertex index.
    ModelVertex vertex = draw.vertices[vertexId];
    float4 position = vertex.position;

    if (draw.instanceCount > 0 && draw.instances != nullptr)
    {
        if ((draw.material.flags & uint(MaterialFlags.GenericInstanced)) != 0)
        {
            GenericInstance instance =
                ((GenericInstance*)draw.instances)[draw.instanceStart + instanceId];
            float4 row0 = instance.row0;
            float4 row1 = instance.row1;
            float4 row2 = instance.row2;
            float3x3 rotation = genericInstanceRotation(row0, row1, row2);
            position = float4(mul(position.xyz, rotation) +
                              float3(row0.w, row1.w, row2.w), 1.0);
        }
        else
        {
            CubeInstance instance = draw.instances[draw.instanceStart + instanceId];
            float4 packed = instance.translationAndRot;
            int dir = (int)packed.w;
            float3 forward = PACKED_DIR[dir / 6];
            float3 up = PACKED_DIR[dir - (dir / 6) * 6];
            float3 right = cross(up, -forward);
            float3x3 rotation = float3x3(right, up, -forward);
            position = float4(mul(position.xyz, rotation) + packed.xyz, 1.0);
        }
    }

    float4 world = float4(dot(position, draw.world0), dot(position, draw.world1),
                         dot(position, draw.world2), 1.0);

    ShadowVertexOutput output;
    output.position = float4(dot(world, push.world0), dot(world, push.world1),
                             dot(world, push.world2), dot(world, push.world3));
    output.uv = vertex.texcoord;
    output.alphamask = draw.material.alphamask;
    output.flags = draw.material.flags;
    return output;
}

// Alpha-masked casters (DECAL_CUTOUT, fences, grilles) keep their cutout silhouette in the
// shadow map instead of casting a full quad. Opaque casters still pay one fragment stage;
// the branch only samples the alphamask for alpha-masked materials. (A separate pipeline without fragment stage for
// them was measured 2026-12-17: no gain, 9.13 vs 9.09 ms in flight.)
[shader("fragment")]
void shadowFragment(ShadowVertexOutput input)
{
    // The culling shader already rejects parts with an unwritten alphamask slot, and the shadow
    // pass does not provide frame constants (push.frame is null here), so do not read it.
    if ((input.flags & uint(MaterialFlags.AlphaMasked)) != 0 &&
        (input.flags & uint(MaterialFlags.HasAlphamask)) != 0)
    {
        float alpha = sampleTexture(input.alphamask, SamplerSlot.AnisotropicWrap, input.uv).r; // stock TextureSampler (s3)
        if (alpha < 0.5)
            discard;
    }
}

struct FragmentOutput
{
    float4 color : SV_Target0;
    float4 gbuffer : SV_Target1; // xyz: world normal encoded 0..1, w: gloss
    float4 gbuffer2 : SV_Target2; // rgb: F0, a: ambient occlusion
    float4 velocity : SV_Target3; // TAA: xy = NDC motion (current - previous); main pass only
};

FragmentOutput makeOutput(float4 color, float3 n, float gloss)
{
    FragmentOutput output;
    output.color = color;
    output.gbuffer = float4(n * 0.5 + 0.5, gloss);
    output.gbuffer2 = 0.0;
    output.velocity = float4(-100.0, -100.0, 0.0, 0.0); // SceneTargets.VelocityUnset: reproject from depth
    return output;
}

// NDC motion of this fragment between the previous and the current frame, without the projection jitter.
float2 motionVector(VertexOutput input)
{
    float2 current = input.position.xy * push.frame.pixelToNdc - 1.0 - push.frame.jitter.xy;
    float2 previous = input.previousClip.xy / max(input.previousClip.w, 1e-6);
    return current - previous;
}

[shader("fragment")]
FragmentOutput fragmentMain(VertexPacket packet)
{
    return shadeFragment(unpackVertex(packet));
}

// Depth pre-pass (ModelPass.RecordDepthPrepass): exactly the discards of shadeFragment (dither / hologram screen-door,
// alpha mask with the same slot guard and cutoff), so the colour pass that follows with depth-equal shading sees the
// same coverage. No other work: hidden fragments are never shaded afterwards.
[shader("fragment")]
void fragmentDepth(VertexPacket packet)
{
    VertexOutput input = unpackVertex(packet);
    DrawMaterial material = push.drawData != nullptr
        ? push.drawData[input.drawIndex].material
        : *push.material;
    uint flags = material.flags;
    uint slotBound = push.frame.scenePad;
    if (slotBound != 0 && material.alphamask >= slotBound)
        flags &= ~uint(MaterialFlags.HasAlphamask);
    float dithering = input.colorMaskHsv.w;
    if (dithering != 0.0)
    {
        float threshold = bayer8(uint2(input.position.xy));
        if (dithering > 0.0)
            clip(frac(threshold + 0.5) - dithering);
        else
            clip(threshold + dithering);
    }
    if ((flags & uint(MaterialFlags.AlphaMasked)) != 0 && (flags & uint(MaterialFlags.HasAlphamask)) != 0)
    {
        float alpha = sampleTexture(material.alphamask, SamplerSlot.AnisotropicWrap, input.uv).r;
        clip(alpha - ((int)push.frame.colorizeHsv.w == 53 ? 0.25 : 0.5));
    }
}

// Highlight mask (Render/Scene/HighlightPass.cs, stock MyHighlight): the outline colour from colorMaskHsv. Alpha
// is stored as colour alpha + 1 so covered pixels are recognisable even when the colour's alpha is 0.
[shader("fragment")]
float4 fragmentHighlight(VertexPacket packet) : SV_Target0
{
    return float4(push.colorMaskHsv.rgb, push.colorMaskHsv.a + 1.0);
}

// Reflection-probe faces have the scene's first three attachments only (no TAA velocity).
struct ProbeFragmentOutput
{
    float4 color : SV_Target0;
    float4 gbuffer : SV_Target1;
    float4 gbuffer2 : SV_Target2;
};

[shader("fragment")]
ProbeFragmentOutput fragmentProbe(VertexPacket packet)
{
    FragmentOutput full = shadeFragment(unpackVertex(packet));
    ProbeFragmentOutput output;
    output.color = full.color;
    output.gbuffer = full.gbuffer;
    output.gbuffer2 = full.gbuffer2;
    return output;
}

// Stock Dither8x8 (ordered dither): Bayer 8x8 thresholds in [0, 1).
float bayer8(uint2 p)
{
    static const uint BAYER[64] =
    {
         0, 32,  8, 40,  2, 34, 10, 42, 48, 16, 56, 24, 50, 18, 58, 26,
        12, 44,  4, 36, 14, 46,  6, 38, 60, 28, 52, 20, 62, 30, 54, 22,
         3, 35, 11, 43,  1, 33,  9, 41, 51, 19, 59, 27, 49, 17, 57, 25,
        15, 47,  7, 39, 13, 45,  5, 37, 63, 31, 55, 23, 61, 29, 53, 21
    };
    return float(BAYER[(p.y % 8u) * 8u + (p.x % 8u)]) / 64.0;
}

// Linear-filtered (wrapping) lookup into the 8x8 dither pattern, like stock Dither8x8.Sample(LinearSampler, uv).
float bayer8Filtered(float2 uv)
{
    float2 p = frac(uv) * 8.0 - 0.5;
    int2 i = int2(floor(p));
    float2 f = p - float2(i);
    float a = bayer8(uint2((i + int2(0, 0)) & 7));
    float b = bayer8(uint2((i + int2(1, 0)) & 7));
    float c = bayer8(uint2((i + int2(0, 1)) & 7));
    float d = bayer8(uint2((i + int2(1, 1)) & 7));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

// Stock MyRenderableComponent dithering (actor value in colorMaskHsv.w, see SceneActors.Dithering) and
// PixelUtils Dither / PixelUtilsMaterials Hologram: > 0 discards that fraction of the pixels (fade out); < 0 is the
// projector/build-preview hologram: screen-door transparency, an animated scanline overlay multiplying the colour
// and a little emissive. Returns the colour multiplier; emissiveAdd receives the extra emissive.
float3 applyDithering(float4 position, float dithering, out float emissiveAdd)
{
    emissiveAdd = 0.0;
    if (dithering == 0.0)
        return 1.0;
    uint2 pixel = uint2(position.xy);
    float threshold = bayer8(pixel);
    if (dithering > 0.0)
    {
        float shifted = frac(threshold + 0.5);
        clip(shifted - dithering);
        return 1.0;
    }
    clip(threshold + dithering);
    float t = push.frame.jitter.z / 10.0; // stock frameTime / 10
    // backgroundParams.yz: render resolution (stock screen_to_uv).
    float2 uv = position.xy / max(push.frame.backgroundParams.yz, float2(1.0, 1.0));
    float2 ndc = uv * 2.0 - 1.0;
    float2 param = float2(t, ndc.x + ndc.y);
    float flicker = frac(sin(dot(param, float2(12.9898, 78.233))) * 43758.5453) * 0.2 + 0.8;
    float offset = t * 500.0 * 0.2 + frac(sin(dot(float2(ndc.x, ndc.x), float2(12.9898, 78.233))) * 43758.5453) * 1.5;
    float overlay = bayer8Filtered(frac(float2(ndc.y, ndc.y) * 8.0 + offset / 16.0 + float2(0.0, 0.8)));
    float3 holo = flicker * pow(abs(overlay), 1.5);
    if (dithering >= -0.25)
        holo *= 1.5;
    emissiveAdd = 0.05;
    return holo;
}

FragmentOutput shadeFragment(VertexOutput input)
{
    // Debug view 20 (VULKAN_DEBUG_VIEW=20): flat output before any texture/lighting work, to measure how
    // much of the opaque pass is fragment shading versus geometry.
    if ((int)push.frame.colorizeHsv.w == 20)
        return makeOutput(float4(0.3, 0.3, 0.3, 1.0), float3(0.0, 1.0, 0.0), 0.5);
    DrawMaterial material = push.drawData != nullptr
        ? push.drawData[input.drawIndex].material
        : *push.material;
    // Defensive: a slot at or above the written bindless range has no image and faults the GPU.
    uint slotBound = push.frame.scenePad;
    if (slotBound != 0)
    {
        if (material.colorMetal >= slotBound)
        {
            material.colorMetal = uint(TextureSlot.White);
            material.flags &= ~uint(MaterialFlags.HasColorMetal);
        }
        if (material.normalGloss >= slotBound)
        {
            material.normalGloss = uint(TextureSlot.White);
            material.flags &= ~uint(MaterialFlags.HasNormalGloss);
        }
        if (material.extensions >= slotBound)
        {
            material.extensions = uint(TextureSlot.White);
            material.flags &= ~uint(MaterialFlags.HasExtensions);
        }
        if (material.alphamask >= slotBound)
        {
            material.alphamask = uint(TextureSlot.White);
            material.flags &= ~uint(MaterialFlags.HasAlphamask);
        }
    }
    uint flags = material.flags;
    float holoEmissive;
    float3 holoColor = applyDithering(input.position, input.colorMaskHsv.w, holoEmissive);
    // Debug view 24: instancing mode (red generic MyInstanceData, green cube instances, blue none).
    if ((int)push.frame.colorizeHsv.w == 24)
    {
        float3 mode = (flags & uint(MaterialFlags.GenericInstanced)) != 0 ? float3(1, 0, 0)
            : ((flags & uint(MaterialFlags.Instanced)) != 0 ? float3(0, 1, 0) : float3(0, 0, 1));
        return makeOutput(float4(mode, 1.0), normalize(input.normal), 0.0);
    }

    float4 cm = float4(1.0, 1.0, 1.0, 0.0);
    float4 ng = float4(0.5, 0.5, 0.5, 0.0);
    float4 extras = float4(1.0, 0.0, 0.0, 0.0);
    bool debris = (flags & uint(MaterialFlags.VoxelDebris)) != 0;
    if (debris)
    {
        // Ore/stone floating objects: the voxel material, triplanar in object space; vertex normals (no normal map),
        // the map's gloss; no emissive (the emissive slot carries the tile size).
        float3 localPosition = input.tangent.xyz;
        float3 localNormal = normalize(float3(input.uv, input.tangent.w));
        float tile = material.colorMulEmissive.w;
        if ((flags & uint(MaterialFlags.HasColorMetal)) != 0)
            cm = sampleDebrisTriplanar(material.colorMetal, material.alphamask, localPosition, localNormal, tile);
        if ((flags & uint(MaterialFlags.HasNormalGloss)) != 0)
            ng.w = sampleDebrisTriplanar(material.normalGloss, material.normalGloss, localPosition, localNormal, tile).w;
        if ((flags & uint(MaterialFlags.HasExtensions)) != 0)
            extras = sampleDebrisTriplanar(material.extensions, material.extensions, localPosition, localNormal, tile);
        extras.y = 0.0;
        extras.w = 0.0; // no paint colorization
        flags &= ~uint(MaterialFlags.HasNormalGloss | MaterialFlags.HasTangent);
        material.colorMulEmissive = float4(1.0, 1.0, 1.0, 0.0);
    }
    else
    {
        if ((flags & uint(MaterialFlags.HasColorMetal)) != 0)
            cm = sampleTexture(material.colorMetal, SamplerSlot.AnisotropicWrap, input.uv);
        if ((flags & uint(MaterialFlags.HasNormalGloss)) != 0)
            ng = sampleTexture(material.normalGloss, SamplerSlot.AnisotropicWrap, input.uv);
        if ((flags & uint(MaterialFlags.HasExtensions)) != 0)
            extras = sampleTexture(material.extensions, SamplerSlot.AnisotropicWrap, input.uv);
    }

    if ((flags & uint(MaterialFlags.AlphaMasked)) != 0 && (flags & uint(MaterialFlags.HasAlphamask)) != 0)
    {
        float alpha = sampleTexture(material.alphamask, SamplerSlot.AnisotropicWrap, input.uv).r; // stock TextureSampler (s3): anisotropic wrap keeps leaf cards dense at angles
        clip(alpha - ((int)push.frame.colorizeHsv.w == 53 ? 0.25 : 0.5)); // debug view 53 (test): lower alpha cutoff
    }

    extras.y += holoEmissive;

    float metalness = (flags & uint(MaterialFlags.Screen)) != 0
        ? 0.0
        : saturate(cm.w * renderSettings[0].tuning0.w);
    float coloring = extras.w;
    if ((flags & uint(MaterialFlags.MetalnessColorable)) == 0)
    {
        // Geometry/Materials/PixelUtilsMaterials.hlsli RemoveMetalnessFromColoring
        coloring *= saturate(1.0 - saturate(metalness - 0.4) / 0.3);
    }

    float3 paintMask = input.colorMaskHsv.xyz + push.frame.colorizeHsv.xyz;
    float3 baseColor = colorizeGray(cm.rgb, paintMask, coloring);
    baseColor *= material.colorMulEmissive.rgb * holoColor;
    // Stock SurfaceAlbedo: metals do not contribute diffuse, only their F0 does.
    float3 albedo = baseColor * (1.0 - metalness);
    // Debug view 98 (cost measurement): material sampling only, no lighting (compare the opaque-models GPU time).
    if ((int)push.frame.colorizeHsv.w == 98)
        return makeOutput(float4(albedo, 1.0), normalize(input.normal), 0.5);

    float3 n = normalize(input.normal);
    float gloss = debris ? ng.w : 0.5;
    if ((flags & uint(MaterialFlags.HasNormalGloss)) != 0)
    {
        float3 normalMap = ng.xyz * 2.0 - 1.0;
        float normalLength = length(normalMap);
        if (dot(input.tangent.xyz, input.tangent.xyz) > 1e-8)
        {
            normalMap.y *= -1.0;
            float3 tangent = normalize(input.tangent.xyz - n * dot(n, input.tangent.xyz));
            float3 bitangent = cross(tangent, n) * input.tangent.w;
            n = normalize(mul(normalMap, float3x3(tangent, bitangent, n)));
        }
        else
        {
            normalMap.x *= -1.0;
            n = normalize(mul(normalMap, pixelTangentSpace(n, input.worldPosition, input.uv)));
        }

        gloss = toksvigGloss(ng.w, min(normalLength, 1.0));
    }

    // Specular antialiasing: bevels and normal-map edges turn into razor-thin, shimmering white
    // lines when a high-gloss highlight is sampled once per pixel. Widen the lobe where the world
    // normal changes quickly.
    float normalVariance = length(ddx(n)) + length(ddy(n));
    gloss = saturate(gloss - normalVariance * 1.5);

    // Rain wetness: exposed surfaces darken (water fills porous albedo), the normal-map detail flattens
    // under the water film and gloss rises, so reflections strengthen. Metals keep their colour.
    float wet = surfaceWetness(*push.frame, input.worldPosition, normalize(input.normal));
    if (wet > 0.0)
    {
        albedo *= lerp(1.0, 0.6, wet);
        n = normalize(lerp(n, normalize(input.normal), wet * 0.5));
        gloss = lerp(gloss, max(gloss, 0.9), wet);
    }

    float ao = extras.x;
    float emissive = saturate(extras.y - 1.0 / 255.0) * material.colorMulEmissive.w;

    float3 toCamera = normalize(-input.worldPosition);
    float3 toSun = -normalize(push.frame.sunDirection.xyz);
    // Stock MaterialRadiance: lightColor * (diffuse * diffuseFactor + specular * specularFactor * specularColor).
    // The diffuse factor (2.9 by default) applies to the diffuse term only.
    float3 sunBase = push.frame.sunColor.rgb * renderSettings[0].tuning0.x;
    float3 sunColor = sunBase * push.frame.sunDirection.w;
    float3 sunSpecularColor = sunBase * push.frame.sunSpecularColor.rgb * push.frame.sunColor.w;

    float3 faceNormal = normalize(cross(ddx(input.worldPosition), ddy(input.worldPosition)));
    if (dot(faceNormal, toCamera) < 0.0)
        faceNormal = -faceNormal;
    float nol = saturate(dot(n, toSun));
    float3 halfVector = normalize(toSun + toCamera);
    float noh = saturate(dot(n, halfVector));
    float voh = saturate(dot(toCamera, halfVector));
    float nov = saturate(dot(n, toCamera));

    float3 f0 = lerp(0.04, baseColor, metalness);
    float3 specular = specularPhong(nol, noh, nov, voh, f0, gloss);

    float3 diffuse = albedo * (nol / 3.14159265);
    float3 direct = diffuse * sunColor + specular * nol * renderSettings[0].tuning0.z * sunSpecularColor;

    float planetOcclusion = planetSunOcclusion(push.frame, input.worldPosition, toSun);
    float faceSun = dot(faceNormal, toSun);
    float shadowFactor;
    float sunVisibility;
    RtLightSamples rtLightVisibility = noRtLightSamples();
    uint2 rtLightChannels = uint2(0u, 0u);
#if defined(RAY_TRACING)
    if (push.frame.tlas != 0 && push.frame.rtShadowQuality >= 2)
    {
        // Ray-traced shadows Medium/High (Phase 6, Common/Lighting.slang): the per-pixel mask first (the dynamic-light
        // channels come from the same matched texel). The cascade PCF (5-16 filtered taps) only where the mask leaves
        // the sun visible - it still covers casters outside the TLAS (blocks beyond the RT range, skinned characters);
        // surfaces facing away from the sun get no direct sun and visibility 0 without any lookup (2026-12-17: the
        // cascade was evaluated for every opaque fragment on top of the mask).
        bool sunLit = nol > 0.0 && faceSun > 0.0 && planetOcclusion > 0.0;
        float rtShadow = rtSunShadowAndLights(push.frame, input.worldPosition, input.previousClip, faceNormal, toSun,
                                              input.position.xy, sunLit, rtLightVisibility);
        float cascade = sunLit && rtShadow > 0.01
            ? sunShadowFactor(push.frame, input.worldPosition, faceNormal, toSun)
            : (sunLit ? 1.0 : 0.0);
        shadowFactor = min(cascade, rtShadow);
        sunVisibility = min(lerp(1.0, cascade, saturate(push.frame.shadowParams.x)), rtShadow);
        rtLightChannels = push.frame.rtLights.xy;
    }
    else
#endif
    {
        // Sun shadow cascades (Common/Lighting.slang).
        shadowFactor = sunShadowFactor(push.frame, input.worldPosition, faceNormal, toSun);
        sunVisibility = lerp(1.0, shadowFactor, saturate(push.frame.shadowParams.x));
#if defined(RAY_TRACING)
        // Ray-traced shadows Low: only beyond the cascades (Common/Lighting.slang rtSunShadowAndLights).
        if (push.frame.tlas != 0 && push.frame.rtShadowQuality != 0)
        {
            bool sunLit = nol > 0.0 && planetOcclusion > 0.0 && sunVisibility > 0.01;
            float rtShadow = rtSunShadowAndLights(push.frame, input.worldPosition, input.previousClip, faceNormal,
                                                  toSun, input.position.xy, sunLit, rtLightVisibility);
            sunVisibility = min(sunVisibility, rtShadow);
            shadowFactor = min(shadowFactor, rtShadow);
            rtLightChannels = push.frame.rtLights.xy;
        }
#endif
    }
    // Stock LightDir.hlsl: MainDirectionalLight * shadow * lightAO, lightAO = 1 - (1 - ao) * AODirLight (the environment's
    // AODirLight is 1): the material AO of the Extensions texture darkens the direct sun too, not only the ambient.
    direct *= sunVisibility * planetOcclusion * lerp(1.0, saturate(ao), (int)push.frame.colorizeHsv.w == 54 ? 0.0 : 1.0);
    shadowFactor *= planetOcclusion; // also dims the reflections the composite attenuates by it

    // Dynamic point/spot lights (Common/Lighting.slang). GPU-driven draws carry a mask of the lights
    // overlapping their actor; direct draws test all.
    uint2 lightMask = uint2(0xffffffffu, 0xffffffffu);
    if (push.drawData != nullptr)
        lightMask = uint2(push.drawData[input.drawIndex].lightMaskLow, push.drawData[input.drawIndex].lightMaskHigh);
    float3 dynamicLight = dynamicLightsShadowed(push.frame, input.worldPosition, n, faceNormal, toCamera, albedo, f0,
        gloss, ao, lightMask, rtLightVisibility, rtLightChannels);
    direct += dynamicLight;

    // Stock: shaded += albedo * emissive * BloomEmissiveness. LCD screen materials use the
    // ScreenArea_add/CockpitScreen_add emissive channel, so the display does not depend on scene
    // lighting. The Screen flag also forces metalness 0 (generated targets have opaque alpha).
    float screenScale = (flags & uint(MaterialFlags.Screen)) != 0 ? renderSettings[0].tuning1.w : 1.0;
    float3 emissiveColor = albedo * emissive * push.frame.emissiveScale *
                           renderSettings[0].tuning1.x * screenScale;

    // Forward ambient floor. Full skybox irradiance is intentionally not used here: the game's
    // AmbientForwardPass is the stock forward ambient and avoids washing albedo out to white.
    float3 ambient = albedo * push.frame.ambientColor.rgb * push.frame.ambientColor.w *
                     renderSettings[0].tuning0.y * ao;
    ambient += albedo * renderSettings[0].tuning0.y * ambientFloor(push.frame, n);
    int debugView = (int)push.frame.colorizeHsv.w;
#if defined(RAY_TRACING)
    // Ray-traced GI (Scene/RtGi.slang, previous frame): bounce and emissive light the probe misses, and ambient that
    // real geometry blocks. Never removes more than 75 % of the ambient.
    if (push.frame.rtGi != 0)
    {
        float3 gi = sampleRtGi(push.frame, input.previousClip) * push.frame.rtGiStrength;
        if (debugView == 46)
            return makeOutput(float4(max(gi, 0.0) * 4.0, 1.0), n, gloss);
        if (debugView == 47)
            return makeOutput(float4(max(-gi, 0.0) * 4.0, 1.0), n, gloss);
        ambient = max(ambient + albedo * gi, ambient * 0.25);
    }
#endif
    if (debugView == 1)
        return makeOutput(float4(n * 0.5 + 0.5, 1.0), n, gloss);
    if (debugView == 2)
        return makeOutput(float4(direct, 1.0), n, gloss);
    if (debugView == 3)
        return makeOutput(float4(ambient, 1.0), n, gloss);
    if (debugView == 4)
        return makeOutput(float4(emissiveColor, 1.0), n, gloss);
    if (debugView == 5)
        return makeOutput(float4(albedo, 1.0), n, gloss);
    if (debugView == 6)
        return makeOutput(float4(shadowFactor.xxx, 1.0), n, gloss);
#if defined(RAY_TRACING)
    // VULKAN_DEBUG_VIEW=30: ray-traced sun visibility (white lit, black blocked); 31: red = cascades, green = RT.
    if (debugView == 32 && push.frame.rtShadowMask != 0 && input.previousClip.w > 1e-3)
    {
        // Mask reuse check: green = reused, red = fallback; blue = stored depth / previous clip w (0.5 = equal).
        float2 previousUv = input.previousClip.xy / input.previousClip.w * 0.5 + 0.5;
        float2 mask = sampleTextureLevel(push.frame.rtShadowMask, SamplerSlot.PointClamp, previousUv, 0.0).rg;
        bool reused = abs(mask.g - input.previousClip.w) < 0.02 * input.previousClip.w + 0.05;
        return makeOutput(float4(reused ? 0.0 : 1.0, reused ? 1.0 : 0.0, saturate(0.5 * mask.g / input.previousClip.w), 1.0), n, gloss);
    }
    if (debugView == 33)
    {
        // Ray-traced visibility of lights 0..2 (slots) as rgb (1 = lit or not traced, 0 = blocked).
        return makeOutput(float4(rtLightVisibilityOf(rtLightVisibility, 0u), rtLightVisibilityOf(rtLightVisibility, 1u), rtLightVisibilityOf(rtLightVisibility, 2u), 1.0), n, gloss);
    }
    if (debugView == 30 || debugView == 31)
    {
        float rt = rayTracedSunVisibility(push.frame, input.worldPosition, faceNormal, toSun) * planetOcclusion;
        return makeOutput(debugView == 30 ? float4(rt.xxx, 1.0) : float4(shadowFactor, rt, 0.0, 1.0), n, gloss);
    }
#endif
    if (debugView == 7)
        return makeOutput(float4(saturate(dynamicLight * 10.0), 1.0), n, gloss);
    if (debugView == 8)
        return makeOutput(float4((float)push.frame.lightCount / 64.0, (float)push.frame.lightCount / 64.0, 0.0, 1.0), n, gloss);
    FragmentOutput result = makeOutput(float4(direct + ambient + emissiveColor, 1.0), n, gloss);
    // The composite attenuates environment reflections by this sun-shadow factor. Without it a
    // metal block in shadow reflected the fully lit probe and looked brighter than the scene.
    result.color.a = shadowFactor;
    result.gbuffer2 = float4(f0, ao);
    result.velocity = float4(motionVector(input), 0.0, 0.0);
    return result;
}