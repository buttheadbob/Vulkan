// Debug/editor overlays: wireframe spheres used by the voxel clipboard's planet placement
// preview (MyVoxelClipboard.DebugDrawSphere) and other debug gizmos.

struct DebugVertex
{
    float4 position; // camera-relative
    float4 color;
};

struct PushConstants
{
    float4 viewProjection0;
    float4 viewProjection1;
    float4 viewProjection2;
    float4 viewProjection3;
    DebugVertex* vertices;
};

[[vk::push_constant]] ConstantBuffer<PushConstants> push;

struct VertexOutput
{
    float4 position : SV_Position;
    float4 color : COLOR0;
};

[shader("vertex")]
VertexOutput vertexMain(uint vertexId : SV_VertexID)
{
    DebugVertex v = push.vertices[vertexId];
    VertexOutput output;
    output.position = float4(dot(v.position, push.viewProjection0),
                             dot(v.position, push.viewProjection1),
                             dot(v.position, push.viewProjection2),
                             dot(v.position, push.viewProjection3));
    output.color = v.color;
    return output;
}

[shader("fragment")]
float4 fragmentMain(VertexOutput input) : SV_Target0
{
    return input.color;
}
