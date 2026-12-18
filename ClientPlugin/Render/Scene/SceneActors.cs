using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using ClientPlugin.Render.Textures;
using VRage.Utils;
using VRageMath;
using VRageRender;
using VRageRender.Import;
using VRageRender.Messages;

namespace ClientPlugin.Render.Scene;

internal sealed class MaterialOverride
{
    public Vector3? ColorMul;
    public float? Emissivity;
    public RenderFlagsChange? FlagsChange;
}

// A render object created by the game (CreateRenderEntity, CreateRenderCharacter, CreateStaticGroup).
internal sealed class SceneActor
{
    public uint Id;
    public string Model;
    public RenderFlags Flags;
    public MyMeshDrawTechnique Technique;
    public MatrixD WorldMatrix = MatrixD.Identity;
    public float Scale = 1f;
    public bool Visible = true;

    // RenderFlags.SkipInMainView is derived from Flags; kept separately for the visibility message
    public bool Near;

    public Vector3 ColorMaskHsv;
    // UpdateRenderEntity.Dithering (stock MyRenderableComponent.SetDithering): 0 none, > 0 dither out (that fraction
    // of the pixels discarded), < 0 hologram (projector blueprints, build previews); see Scene/Model.slang.
    public float Dithering;
    public Vector3 ColorMul = Vector3.One;
    public float Emissivity = 1f;
    public int DepthBias;
    // CreateRenderVoxelDebris (ore/stone floating objects, voxel debris): drawn with this voxel material's textures,
    // triplanar in object space, one texture tile per VoxelDebrisScale metres (the material's near tiling, set when the
    // textures resolve; stock VOXEL_MAP_SINGLE on the model); -1 = normal model.
    public int VoxelDebrisMaterial = -1;
    public float VoxelDebrisScale = 1f;
    public float MaxViewDistance = float.MaxValue;
    public BoundingBox? LocalAabb;
    public int Lod;
    public bool VisibilityUpdates; // SetVisibilityUpdates: report this ID to the game when visible

    public Dictionary<string, MaterialOverride> MaterialOverrides;

    // ChangeMaterialTexture: material slot -> replacement textures (cockpit/LCD screen areas)
    public Dictionary<string, MyTextureChange> TextureChanges;
    // TextureChanges is a converted skin table shared with other actors (SceneActors.ConvertChanges);
    // copy it before merging further changes into it.
    public bool TextureChangesShared;

    // CreateStaticGroup: one model drawn once per local matrix
    public Vector3D StaticTranslation;
    public Matrix[] StaticMatrices;

    // SetInstanceBuffer: draw the model once per instance in the given range
    public uint InstanceBufferId;
    public int InstanceStart;
    public int InstanceCount;

    public bool HasInstances => InstanceCount > 0 && InstanceBufferId != 0;

    // Manual cull object hierarchy: the game updates the root (e.g. a character's) world matrix
    // and expects the children to follow it; the child's own matrix is relative to the parent.
    public uint ParentId;
    public Matrix LocalMatrix = Matrix.Identity;

    // GPU skinning: skeleton description, per-frame absolute bone transforms, and the model-bone palette
    public MySkeletonBoneDescription[] SkeletonBones;
    public int[] SkeletonIndices;
    public Matrix[] SkinTransforms;     // per skeleton bone, uploaded once on skeleton change
    public uint[] SkeletonIndexUInts;   // model bone -> skeleton bone (GPU buffer source)
    public Matrix[] BoneTransforms;     // per skeleton bone, per frame
    public ulong SkinnedVertexAddress;  // this frame's compute output

    // Cached absolute world matrix, invalidated by SceneActors.TransformRevision
    public MatrixD CachedWorldMatrix;
    public long WorldRevision = -1;

    // Per-frame GPU actor record needs a refresh (world, visibility, instance range, local bounds)
    public bool StateDirty;
    // Nothing but the transform changed since the last record update (ModelPass.MoveRecords instead of a rebuild).
    public bool OnlyMoved;
    // Moved, but has other changes too: if those are postponed, it must still be moved in this frame.
    public bool AlsoMoved;
    // On SceneActors.MovedRoots.
    public bool SubtreeMoved;

    // Cached parts/material records need a refresh (colour, emissive, flags, texture changes)
    public bool MaterialDirty;
    // Bumped on every colour/emissivity/material-override change (consumers cache per-actor derived values by it).
    public int MaterialRevision;

    // Set by SceneActors.Remove/Clear. Renderer lists that are processed under a time budget (created,
    // deferred) can still hold the object; it must not be cached or drawn after this.
    public bool Removed;
}

// Actors by render object ID. The game owns lifetime; messages mutate this on the render thread only.
internal sealed class SceneActors
{
    private sealed class PendingActor
    {
        public Vector3? ColorMaskHsv;
        public float? Dithering;
        public Vector3? ColorMul;
        public Dictionary<string, MyTextureChange> TextureChanges;
        public bool TextureChangesShared;
        public uint? ParentId;
        public Matrix? LocalMatrix;
        public MatrixD? WorldMatrix;
        public BoundingBox? LocalAabb;
        public uint? InstanceBufferId;
        public int? InstanceStart;
        public int? InstanceCount;
    }

    private readonly Dictionary<uint, SceneActor> actors = new();
    private readonly Dictionary<uint, PendingActor> pending = new();
    private readonly HashSet<uint> reportedMissingTransforms = new();
    private readonly List<SceneActor> skinned = new();
    private readonly List<SceneActor> dirtyActors = new();
    private readonly List<SceneActor> materialDirtyActors = new();
    private readonly List<SceneActor> visibilityUpdates = new();
    private readonly List<SceneActor> createdActors = new();
    private readonly List<uint> removedActorIds = new();
    private readonly List<SceneActor> recreatedActors = new();
    private readonly Dictionary<uint, List<uint>> children = new();
    private long revision;
    private long fullRevision;
    private long transformRevision;
    private long revCreate, revRemove, revEntity, revProps, revTexture, revSkeleton, revInstance, revModel;

    // Diagnostics: which messages trigger part-cache rebuilds.
    public string RevisionCounters =>
        $"create {revCreate}, remove {revRemove}, entity {revEntity}, props {revProps}, " +
        $"texture {revTexture}, skeleton {revSkeleton}, instance {revInstance}, model {revModel}";

    public int Count => actors.Count;

    // Bumped on any change that affects persistent part/material data or the actor list.
    public long Revision => revision;

    // Actors whose skeleton has arrived and which therefore take the skinned compute/direct path.
    public IReadOnlyList<SceneActor> Skinned => skinned;
    public IReadOnlyList<SceneActor> DirtyActors => dirtyActors;
    public IReadOnlyList<SceneActor> MaterialDirtyActors => materialDirtyActors;
    // Span views for the per-frame loops (no interface enumerator, no virtual indexer). Valid until the lists change.
    public ReadOnlySpan<SceneActor> DirtyActorSpan => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(dirtyActors);
    public ReadOnlySpan<SceneActor> MaterialDirtyActorSpan =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(materialDirtyActors);
    public IReadOnlyList<SceneActor> VisibilityUpdates => visibilityUpdates;

    // Actors added since the last part-cache pass. ModelPass appends them incrementally.
    public IReadOnlyList<SceneActor> CreatedActors => createdActors;
    public void ClearCreatedActors() => createdActors.Clear();

    // Part-cache reset: every live actor is re-added through the budgeted created-actor path.
    public void RequeueAllAsCreated()
    {
        createdActors.Clear();
        createdActors.AddRange(actors.Values);
    }
    public void ClearRemovedActors() => removedActorIds.Clear();
    public void ClearRecreatedActors() => recreatedActors.Clear();

    public IReadOnlyList<uint> RemovedActorIds => removedActorIds;
    public IReadOnlyList<SceneActor> RecreatedActors => recreatedActors;

    public void TrimRemovedActors(int count)
    {
        if (count > 0)
            removedActorIds.RemoveRange(0, Math.Min(count, removedActorIds.Count));
    }

    public void TrimRecreatedActors(int count)
    {
        if (count > 0)
            recreatedActors.RemoveRange(0, Math.Min(count, recreatedActors.Count));
    }

    public void TrimCreatedActors(int count)
    {
        if (count > 0)
            createdActors.RemoveRange(0, Math.Min(count, createdActors.Count));
    }

    public void TrimMaterialDirty(int count)
    {
        if (count <= 0)
            return;

        count = Math.Min(count, materialDirtyActors.Count);
        for (var i = 0; i < count; i++)
            materialDirtyActors[i].MaterialDirty = false;
        materialDirtyActors.RemoveRange(0, count);
    }

    public void TrimDirty(int count)
    {
        if (count <= 0)
            return;

        count = Math.Min(count, dirtyActors.Count);
        for (var i = 0; i < count; i++)
            dirtyActors[i].StateDirty = false;
        dirtyActors.RemoveRange(0, count);
    }

    // Changes that require a full part-cache rebuild rather than an incremental append.
    public long FullRevision => fullRevision;

    private void MarkDirty(SceneActor actor, bool onlyMoved = false)
    {
        if (actor.StateDirty)
        {
            actor.OnlyMoved &= onlyMoved;
            actor.AlsoMoved |= onlyMoved;
            return;
        }

        actor.StateDirty = true;
        actor.OnlyMoved = actor.AlsoMoved = onlyMoved;
        dirtyActors.Add(actor);
    }

    // Large parents (ships) are only noted when they move; ModelPass.MoveSubtrees walks their thousands of blocks in parallel.
    private const int ParallelMoveChildren = 64;
    private readonly List<SceneActor> movedRoots = new();
    public List<SceneActor> MovedRoots => movedRoots;
    public List<uint> ChildIds(uint id) => children.GetValueOrDefault(id);

    private void MarkMoved(SceneActor actor)
    {
        if (!children.TryGetValue(actor.Id, out var childIds) || childIds.Count < ParallelMoveChildren)
        {
            MarkDirtyTree(actor, onlyMoved: true);
            return;
        }
        if (actor.SubtreeMoved)
            return;
        actor.SubtreeMoved = true;
        movedRoots.Add(actor);
    }

    public bool AncestorMoved(SceneActor actor)
    {
        for (var depth = 0; depth < 8 && actor.ParentId != 0 && actors.TryGetValue(actor.ParentId, out actor); depth++)
        {
            if (actor.SubtreeMoved)
                return true;
        }
        return false;
    }

    public void ClearMovedRoots()
    {
        foreach (var actor in movedRoots)
            actor.SubtreeMoved = false;
        movedRoots.Clear();
    }

    // Takes everything off the dirty list except the given actors (postponed to the next frame, still marked).
    public void KeepDirty(List<SceneActor> postponed)
    {
        foreach (var actor in dirtyActors)
            actor.StateDirty = false;
        dirtyActors.Clear();
        foreach (var actor in postponed)
        {
            actor.StateDirty = true;
            actor.OnlyMoved = actor.AlsoMoved = false;
            dirtyActors.Add(actor);
        }
    }

    // A parent transform moves its whole subtree; cached world matrices are invalidated globally by
    // transformRevision, but every descendant needs its GPU actor record refreshed.
    private void MarkDirtyTree(SceneActor actor, int depth = 0, bool onlyMoved = false)
    {
        if (depth > 8)
            return;

        MarkDirty(actor, onlyMoved);
        if (!children.TryGetValue(actor.Id, out var childIds))
            return;

        foreach (var childId in childIds)
        {
            if (actors.TryGetValue(childId, out var child))
                MarkDirtyTree(child, depth + 1, onlyMoved);
        }
    }

    // VULKAN_TEST_FLIGHT_REST=<seconds>: 4 s of flight, then this long at rest, repeated (shadow state after landing).
    private static readonly double testFlightPause = double.TryParse(Environment.GetEnvironmentVariable("VULKAN_TEST_FLIGHT_REST"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pause) ? pause : 0.0;
    // VULKAN_TEST_FLIGHT=<metres> (measurement only): every large grid swings to and fro by this distance, one period in 4 s,
    // in the renderer only (the game and the save know nothing of it). As in real flight, all its blocks move every frame.
    private static readonly double testFlight = double.TryParse(Environment.GetEnvironmentVariable("VULKAN_TEST_FLIGHT"),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var metres) ? metres : 0.0;
    private readonly Dictionary<uint, MatrixD> testFlightRest = new();
    private long testFlightStart;
    private bool testFlightResting;
    public static bool TestFlight => testFlight > 0.0;

    public void SimulateFlight()
    {
        if (testFlightStart == 0)
            testFlightStart = Stopwatch.GetTimestamp();
        var time = Stopwatch.GetElapsedTime(testFlightStart).TotalSeconds;
        var resting = testFlightPause > 0.0 && (time %= 4.0 + testFlightPause) > 4.0;
        if (resting && testFlightResting)
            return;
        testFlightResting = resting;
        // The first frame at rest puts everything back exactly where it was.
        var offset = resting ? 0.0 : testFlight * Math.Sin(time * Math.PI / 2.0);
        foreach (var (id, list) in children)
        {
            if (list.Count < 100 || !actors.TryGetValue(id, out var root) || root.ParentId != 0)
                continue;
            if (!testFlightRest.TryGetValue(id, out var rest))
                testFlightRest[id] = rest = root.WorldMatrix;
            var moved = rest;
            moved.Translation += rest.Up * offset;
            root.WorldMatrix = moved;
            transformRevision++;
            MarkMoved(root);
        }
    }

    private void MarkMaterialDirty(SceneActor actor)
    {
        actor.MaterialRevision++;
        if (actor.MaterialDirty)
            return;

        actor.MaterialDirty = true;
        materialDirtyActors.Add(actor);
    }

    public void ClearDirty()
    {
        foreach (var actor in dirtyActors)
            actor.StateDirty = false;
        dirtyActors.Clear();
    }

    public void ClearMaterialDirty()
    {
        foreach (var actor in materialDirtyActors)
            actor.MaterialDirty = false;
        materialDirtyActors.Clear();
    }

    public int InstancedCount
    {
        get
        {
            var count = 0;
            foreach (var actor in actors.Values)
            {
                if (actor.HasInstances)
                    count++;
            }

            return count;
        }
    }

    public IEnumerable<SceneActor> All => actors.Values;

    public void Create(MyRenderMessageCreateRenderEntity message)
    {
        var actor = new SceneActor
        {
            Id = message.ID,
            Model = message.Model,
            Flags = message.Flags,
            Technique = message.Technique,
            WorldMatrix = message.WorldMatrix,
            Scale = message.Rescale != 0f ? message.Rescale : 1f,
            Visible = (message.Flags & RenderFlags.Visible) != 0,
            Near = (message.Flags & RenderFlags.Near) != 0,
            DepthBias = message.DepthBias,
            MaxViewDistance = message.MaxViewDistance,
        };
        ApplyPending(actor);

        actors[message.ID] = actor;
        createdActors.Add(actor);
        revCreate++;
        revision++;
        transformRevision++;
        MarkDirtyTree(actor);
    }

    // Stock MyRender11 CreateRenderVoxelDebris: a scene object with the model, its parts shaded with the voxel
    // material (MyRenderableComponent.DebrisEntityData -> VOXEL_MAP_SINGLE).
    public void CreateVoxelDebris(MyRenderMessageCreateRenderVoxelDebris message)
    {
        var actor = new SceneActor
        {
            Id = message.ID,
            Model = message.Model,
            Flags = RenderFlags.Visible | RenderFlags.CastShadows,
            Technique = MyMeshDrawTechnique.MESH,
            WorldMatrix = message.WorldMatrix,
            Visible = true,
            VoxelDebrisMaterial = message.VoxelMaterialIndex,
        };
        ApplyPending(actor);

        actors[message.ID] = actor;
        createdActors.Add(actor);
        revCreate++;
        revision++;
        transformRevision++;
        MarkDirtyTree(actor);
    }

    public void CreateCharacter(MyRenderMessageCreateRenderCharacter message)
    {
        actors[message.ID] = new SceneActor
        {
            Id = message.ID,
            Model = message.Model,
            Flags = message.Flags,
            Technique = MyMeshDrawTechnique.SKINNED,
            WorldMatrix = message.WorldMatrix,
            Visible = (message.Flags & RenderFlags.Visible) != 0,
            ColorMaskHsv = message.ColorMaskHSV ?? Vector3.Zero,
        };
        ApplyPending(actors[message.ID]);
        createdActors.Add(actors[message.ID]);
        revCreate++;
        revision++;
        transformRevision++;
        MarkDirtyTree(actors[message.ID]);
    }

    public void CreateStaticGroup(MyRenderMessageCreateStaticGroup message)
    {
        actors[message.ID] = new SceneActor
        {
            Id = message.ID,
            Model = message.Model,
            Flags = RenderFlags.Visible,
            Technique = MyMeshDrawTechnique.MESH,
            StaticTranslation = message.Translation,
            StaticMatrices = message.LocalMatrices,
            Visible = true,
        };
        ApplyPending(actors[message.ID]);
        createdActors.Add(actors[message.ID]);
        revCreate++;
        revision++;
        transformRevision++;
        MarkDirtyTree(actors[message.ID]);
    }

    public void CreateManualCullObject(MyRenderMessageCreateManualCullObject message)
    {
        actors[message.ID] = new SceneActor
        {
            Id = message.ID,
            WorldMatrix = message.WorldMatrix,
            Visible = true,
        };
        ApplyPending(actors[message.ID]);
        createdActors.Add(actors[message.ID]);
        transformRevision++;
        MarkDirtyTree(actors[message.ID]);
    }

    public void SetParentCullObject(MyRenderMessageSetParentCullObject message)
    {
        var child = Find(message.ID);
        if (child == null)
        {
            // Parenting can be sent before the object is created (large blueprints arrive as a
            // burst of state changes). Keep it and apply it at creation.
            var state = PendingFor(message.ID);
            state.ParentId = message.CullObjectID;
            state.LocalMatrix = message.ChildToParent;
            return;
        }

        if (child.ParentId != 0 && children.TryGetValue(child.ParentId, out var oldChildren))
            oldChildren.Remove(child.Id);
        child.ParentId = message.CullObjectID;
        if (child.ParentId != 0)
        {
            if (!children.TryGetValue(child.ParentId, out var list))
                children[child.ParentId] = list = new List<uint>();
            if (!list.Contains(child.Id))
                list.Add(child.Id);
        }
        if (message.ChildToParent.HasValue)
            child.LocalMatrix = message.ChildToParent.Value;
        transformRevision++;
        MarkDirtyTree(child);
    }

    public SceneActor Find(uint id) => actors.TryGetValue(id, out var actor) ? actor : null;

    // Color/skin updates can arrive before CreateRenderEntity. Stock keeps them on the render object
    // and applies them when the object appears; dropping them leaves the block uncoloured/unskinned.
    private void ApplyPending(SceneActor actor)
    {
        if (!pending.TryGetValue(actor.Id, out var state))
            return;

        pending.Remove(actor.Id);
        if (state.ColorMaskHsv.HasValue)
            actor.ColorMaskHsv = state.ColorMaskHsv.Value;
        if (state.Dithering.HasValue)
            actor.Dithering = state.Dithering.Value;
        if (state.ColorMul.HasValue)
            actor.ColorMul = state.ColorMul.Value;
        if (state.ParentId.HasValue)
        {
            actor.ParentId = state.ParentId.Value;
            if (actor.ParentId != 0)
            {
                if (!children.TryGetValue(actor.ParentId, out var list))
                    children[actor.ParentId] = list = new List<uint>();
                if (!list.Contains(actor.Id))
                    list.Add(actor.Id);
            }
        }
        if (state.LocalMatrix.HasValue)
            actor.LocalMatrix = state.LocalMatrix.Value;
        if (state.WorldMatrix.HasValue)
            actor.WorldMatrix = state.WorldMatrix.Value;
        if (state.LocalAabb.HasValue)
            actor.LocalAabb = state.LocalAabb.Value;
        if (state.InstanceBufferId.HasValue)
            actor.InstanceBufferId = state.InstanceBufferId.Value;
        if (state.InstanceStart.HasValue)
            actor.InstanceStart = state.InstanceStart.Value;
        if (state.InstanceCount.HasValue)
            actor.InstanceCount = state.InstanceCount.Value;
        if (state.TextureChanges != null)
        {
            if (actor.TextureChanges == null)
            {
                actor.TextureChanges = state.TextureChanges;
                actor.TextureChangesShared = state.TextureChangesShared;
            }
            else
            {
                var target = Writable(ref actor.TextureChanges, ref actor.TextureChangesShared);
                foreach (var pair in state.TextureChanges)
                    target[pair.Key] = pair.Value;
            }
        }
    }

    private PendingActor PendingFor(uint id)
    {
        if (!pending.TryGetValue(id, out var state))
            pending[id] = state = new PendingActor();
        return state;
    }

    // Manual cull objects move; their children (characters, optionally grid cells) are drawn
    // relative to them. Depth-limited against malformed/cyclic hierarchies.
    public MatrixD GetWorldMatrix(SceneActor actor)
    {
        if (actor.WorldRevision == transformRevision)
            return actor.CachedWorldMatrix;

        var world = ResolveWorldMatrix(actor, 0);
        actor.CachedWorldMatrix = world;
        actor.WorldRevision = transformRevision;
        return world;
    }

    private MatrixD ResolveWorldMatrix(SceneActor actor, int depth)
    {
        if (depth >= 4 || actor.ParentId == 0 || !actors.TryGetValue(actor.ParentId, out var parent))
            return actor.WorldMatrix;

        return (MatrixD)actor.LocalMatrix * ResolveWorldMatrix(parent, depth + 1);
    }

    // Statistics (VULKAN_DEBUG_ACTOR_DIRTY): transform updates received / of them identical to the stored matrix.
    private long updateMessages, redundantUpdates;
    public (long Messages, long Redundant) TakeUpdateStats()
    {
        var stats = (updateMessages, redundantUpdates);
        updateMessages = redundantUpdates = 0;
        return stats;
    }

    private static bool SameMatrix(in Matrix a, in Matrix b) =>
        a.M11 == b.M11 && a.M12 == b.M12 && a.M13 == b.M13 && a.M14 == b.M14 &&
        a.M21 == b.M21 && a.M22 == b.M22 && a.M23 == b.M23 && a.M24 == b.M24 &&
        a.M31 == b.M31 && a.M32 == b.M32 && a.M33 == b.M33 && a.M34 == b.M34 &&
        a.M41 == b.M41 && a.M42 == b.M42 && a.M43 == b.M43 && a.M44 == b.M44;

    private static bool SameMatrix(in MatrixD a, in MatrixD b) =>
        a.M11 == b.M11 && a.M12 == b.M12 && a.M13 == b.M13 && a.M14 == b.M14 &&
        a.M21 == b.M21 && a.M22 == b.M22 && a.M23 == b.M23 && a.M24 == b.M24 &&
        a.M31 == b.M31 && a.M32 == b.M32 && a.M33 == b.M33 && a.M34 == b.M34 &&
        a.M41 == b.M41 && a.M42 == b.M42 && a.M43 == b.M43 && a.M44 == b.M44;

    public void Update(MyRenderMessageUpdateRenderObject message)
    {
        var actor = Find(message.ID);
        if (actor == null)
        {
            var state = PendingFor(message.ID);
            if (message.Data.HasWorldMatrix)
                state.WorldMatrix = message.Data.WorldMatrix;
            if (message.Data.HasLocalMatrix)
                state.LocalMatrix = message.Data.LocalMatrix;
            if (message.Data.HasLocalAABB)
                state.LocalAabb = message.Data.LocalAABB;
            return;
        }

        // The relative transform (set by SetParentCullObject / a pending local update) is what
        // places subparts; world updates continue to drive the cull-object root and the character.
        // An update that repeats the matrix the actor already has changes nothing: no revision bump, no dirty subtree
        // (the game re-sends transforms of objects that did not move).
        if (message.Data.HasWorldMatrix)
        {
            updateMessages++;
            if (SameMatrix(in actor.WorldMatrix, in message.Data.WorldMatrix))
                redundantUpdates++;
            else
            {
                actor.WorldMatrix = message.Data.WorldMatrix;
                transformRevision++;
                MarkMoved(actor);
            }
        }
        if (message.Data.HasLocalMatrix)
        {
            updateMessages++;
            if (SameMatrix(in actor.LocalMatrix, in message.Data.LocalMatrix))
                redundantUpdates++;
            else
            {
                actor.LocalMatrix = message.Data.LocalMatrix;
                transformRevision++;
                MarkMoved(actor);
            }
        }
        if (message.Data.HasLocalAABB)
        {
            actor.LocalAabb = message.Data.LocalAABB;
            MarkDirty(actor);
        }
    }

    public void SetVisible(uint id, bool visible, bool near)
    {
        var actor = Find(id);
        if (actor != null)
        {
            actor.Visible = visible;
            actor.Near = near;
            MarkDirty(actor);
            MarkMaterialDirty(actor);
        }
    }

    // VULKAN_DEBUG_DITHERING=1: logs dithering changes (holograms, fades).
    private static readonly bool DebugDithering = System.Environment.GetEnvironmentVariable("VULKAN_DEBUG_DITHERING") == "1";
    private int loggedDithering;

    public void UpdateEntity(MyRenderMessageUpdateRenderEntity message)
    {
        var actor = Find(message.ID);
        if (actor == null)
        {
            var state = PendingFor(message.ID);
            if (message.ColorMaskHSV.HasValue)
                state.ColorMaskHsv = message.ColorMaskHSV.Value;
            if (message.Dithering.HasValue)
                state.Dithering = message.Dithering.Value;
            if (message.DiffuseColor.HasValue)
                state.ColorMul = message.DiffuseColor.Value.ToVector3();
            return;
        }

        if (message.ColorMaskHSV.HasValue)
            actor.ColorMaskHsv = message.ColorMaskHSV.Value;
        if (message.Dithering.HasValue)
        {
            if (DebugDithering && actor.Dithering != message.Dithering.Value && loggedDithering++ < 40)
                RenderLog.Info($"Dithering {message.ID} {actor.Model}: {message.Dithering.Value:F3}");
            actor.Dithering = message.Dithering.Value;
        }
        MarkDirty(actor);
        if (message.DiffuseColor.HasValue)
        {
            actor.ColorMul = message.DiffuseColor.Value.ToVector3();
            MarkMaterialDirty(actor);
            revEntity++;
        }
    }

    public void SetModelProperties(MyRenderMessageUpdateModelProperties message)
    {
        var actor = Find(message.ID);
        if (actor == null)
            return;

        var materialName = NameOf(message.MaterialName);
        if (string.IsNullOrEmpty(materialName))
        {
            if (message.FlagsChange.HasValue)
                actor.Flags = (actor.Flags | message.FlagsChange.Value.Add) & ~message.FlagsChange.Value.Remove;
            if (message.DiffuseColor.HasValue)
                actor.ColorMul = message.DiffuseColor.Value.ToVector3();
            if (message.Emissivity.HasValue)
                actor.Emissivity = message.Emissivity.Value;
            MarkDirty(actor);
            MarkMaterialDirty(actor);
            revProps++;
            return;
        }

        var overrides = actor.MaterialOverrides ??= new Dictionary<string, MaterialOverride>();
        if (!overrides.TryGetValue(materialName, out var material))
            overrides[materialName] = material = new MaterialOverride();

        // Material flags (e.g. screen areas hide/show only their own material, not the whole actor)
        if (message.FlagsChange.HasValue)
            material.FlagsChange = message.FlagsChange.Value;
        if (message.DiffuseColor.HasValue)
            material.ColorMul = message.DiffuseColor.Value.ToVector3();
        if (message.Emissivity.HasValue)
            material.Emissivity = message.Emissivity.Value;
        MarkMaterialDirty(actor);
        revProps++;
    }

    public void SetColorEmissivity(MyRenderMessageUpdateColorEmissivity message)
    {
        var actor = Find(message.ID);
        if (actor == null)
            return;

        var materialName = NameOf(message.MaterialName);
        var overrides = actor.MaterialOverrides ??= new Dictionary<string, MaterialOverride>();
        if (!overrides.TryGetValue(materialName, out var material))
            overrides[materialName] = material = new MaterialOverride();

        material.ColorMul = message.DiffuseColor.ToVector3();
        material.Emissivity = message.Emissivity;
        MarkMaterialDirty(actor);
        revProps++;
    }

    public void SetVisibilityUpdates(uint id, bool state)
    {
        var actor = Find(id);
        if (actor == null)
            return;

        actor.VisibilityUpdates = state;
        if (state)
        {
            if (!visibilityUpdates.Contains(actor))
                visibilityUpdates.Add(actor);
        }
        else
        {
            visibilityUpdates.Remove(actor);
        }
    }

    public void SetCharacterSkeleton(MyRenderMessageSetCharacterSkeleton message)
    {
        var actor = Find(message.CharacterID);
        if (actor == null)
            return;

        actor.SkeletonBones = message.SkeletonBones == null
            ? []
            : (MySkeletonBoneDescription[])message.SkeletonBones.Clone();
        actor.SkeletonIndices = message.SkeletonIndices == null
            ? []
            : (int[])message.SkeletonIndices.Clone();

        actor.SkinTransforms = new Matrix[actor.SkeletonBones.Length];
        for (var i = 0; i < actor.SkeletonBones.Length; i++)
            actor.SkinTransforms[i] = actor.SkeletonBones[i].SkinTransform;

        actor.SkeletonIndexUInts = new uint[actor.SkeletonIndices.Length];
        for (var i = 0; i < actor.SkeletonIndices.Length; i++)
            actor.SkeletonIndexUInts[i] = actor.SkeletonIndices[i] >= 0
                ? (uint)actor.SkeletonIndices[i]
                : uint.MaxValue;

        if (!skinned.Contains(actor))
            skinned.Add(actor);

        // The GPU part cache must drop this actor once it has a skeleton and move it to the
        // direct skinned path.
        revSkeleton++;
        revision++;
        if (!recreatedActors.Contains(actor))
            recreatedActors.Add(actor);
    }

    public void SetCharacterTransforms(MyRenderMessageSetCharacterTransforms message)
    {
        var actor = Find(message.CharacterID);
        if (actor == null)
        {
            if (reportedMissingTransforms.Add(message.CharacterID))
                RenderLog.Warning($"SetCharacterTransforms: actor {message.CharacterID} not found");
            return;
        }

        if (message.BoneAbsoluteTransforms == null)
            return;

        var source = message.BoneAbsoluteTransforms;
        var first = actor.BoneTransforms == null || actor.BoneTransforms.Length < source.Length;
        if (first)
            actor.BoneTransforms = new Matrix[source.Length];
        Array.Copy(source, actor.BoneTransforms, source.Length);
    }

    public void SetInstanceBuffer(MyRenderMessageSetInstanceBuffer message)
    {
        var actor = Find(message.ID);
        if (actor == null)
        {
            // New grid cells can send the instance range before the render entity exists.
            var state = PendingFor(message.ID);
            state.InstanceBufferId = message.InstanceBufferId;
            state.InstanceStart = message.InstanceStart;
            state.InstanceCount = message.InstanceCount;
            state.LocalAabb = message.LocalAabb;
            return;
        }

        var hadInstances = actor.HasInstances;
        actor.InstanceBufferId = message.InstanceBufferId;
        actor.InstanceStart = message.InstanceStart;
        actor.InstanceCount = message.InstanceCount;
        actor.LocalAabb = message.LocalAabb;

        MarkDirty(actor);

        // Range changes do not alter the persistent part data; only gaining/losing instances
        // changes the material's Instanced flag. Avoid rebuilding the whole cache per grid update.
        if (hadInstances != actor.HasInstances)
        {
            MarkMaterialDirty(actor);
            revInstance++;
        }
    }

    // MyStringId.String takes the game's global FastResourceLock; IDs never change once created, so the
    // render thread keeps its own copy.
    private readonly Dictionary<int, string> stringIds = new();

    private string NameOf(MyStringId id)
    {
        if (!stringIds.TryGetValue(id.Id, out var name))
            stringIds[id.Id] = name = id.String;
        return name;
    }

    // Grid render cells send the skin definition's own SkinTextureChanges dictionary (every material of the
    // skin) for each cell. Copying it per actor cost ~0.6 s and ~50 MB of garbage for the ~10k cells of a
    // large world in one frame. Each distinct source dictionary is converted once and shared by all actors
    // (copy-on-write). The source could be mutated and re-sent (cockpit screens), so a hit is checked against
    // a snapshot of the entries it was converted from (no allocation, reference compares only).
    private sealed class ConvertedChanges
    {
        public Dictionary<string, MyTextureChange> Table;
        public (int Key, MyTextureChange Value)[] Snapshot;
    }

    private readonly Dictionary<Dictionary<MyStringId, MyTextureChange>, ConvertedChanges> convertedChanges =
        new(ReferenceEqualityComparer.Instance);

    private Dictionary<string, MyTextureChange> ConvertChanges(Dictionary<MyStringId, MyTextureChange> source)
    {
        if (convertedChanges.TryGetValue(source, out var converted) && Matches(converted.Snapshot, source))
            return converted.Table;

        var table = new Dictionary<string, MyTextureChange>(source.Count, StringComparer.OrdinalIgnoreCase);
        var snapshot = new (int, MyTextureChange)[source.Count];
        var index = 0;
        foreach (var pair in source)
        {
            table[NameOf(pair.Key)] = pair.Value;
            snapshot[index++] = (pair.Key.Id, pair.Value);
            PreloadChange(pair.Value);
        }

        // Message-pool dictionaries (single-material changes) are new per call; only keep tables that
        // are worth sharing, and bound the cache in case a mod sends fresh dictionaries every time.
        if (source.Count > 1)
        {
            if (convertedChanges.Count > 4096)
                convertedChanges.Clear();
            convertedChanges[source] = new ConvertedChanges { Table = table, Snapshot = snapshot };
        }
        return table;
    }

    // Skin tables arrive with the grids during world load, but their textures were only requested when a part first
    // drew with them - after the loading screen closed, so skinned blocks popped from plain to skinned (measured:
    // ~70 skin textures first requested 0-2 s after the world appeared). Start the background loads as soon as a
    // table is converted, with the same names and kinds ModelPass.GetChangedTexture uses (only skins in use).
    public TextureCache Textures { get; set; }

    private void PreloadChange(in MyTextureChange change)
    {
        if (Textures == null)
            return;
        Preload(change.ColorMetalFileName, TextureCache.TextureKind.ColorMetal);
        Preload(change.NormalGlossFileName, TextureCache.TextureKind.NormalGloss);
        Preload(change.ExtensionsFileName, TextureCache.TextureKind.Extensions);
        Preload(change.AlphamaskFileName, TextureCache.TextureKind.Alphamask);
    }

    private void Preload(string fileName, TextureCache.TextureKind kind)
    {
        if (string.IsNullOrEmpty(fileName) || MyRenderProxy.IsValidGeneratedTextureName(fileName))
            return;
        Textures.Get(fileName.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar),
            waitTillLoaded: false, kind);
    }

    private static bool Matches((int Key, MyTextureChange Value)[] snapshot, Dictionary<MyStringId, MyTextureChange> source)
    {
        if (snapshot.Length != source.Count)
            return false;
        var index = 0;
        foreach (var pair in source)
        {
            ref readonly var entry = ref snapshot[index++];
            if (entry.Key != pair.Key.Id ||
                !ReferenceEquals(entry.Value.ColorMetalFileName, pair.Value.ColorMetalFileName) ||
                !ReferenceEquals(entry.Value.NormalGlossFileName, pair.Value.NormalGlossFileName) ||
                !ReferenceEquals(entry.Value.ExtensionsFileName, pair.Value.ExtensionsFileName) ||
                !ReferenceEquals(entry.Value.AlphamaskFileName, pair.Value.AlphamaskFileName))
                return false;
        }
        return true;
    }

    private static Dictionary<string, MyTextureChange> Writable(ref Dictionary<string, MyTextureChange> changes,
        ref bool shared)
    {
        if (changes == null)
        {
            changes = new Dictionary<string, MyTextureChange>(StringComparer.OrdinalIgnoreCase);
            shared = false;
        }
        else if (shared)
        {
            changes = new Dictionary<string, MyTextureChange>(changes, StringComparer.OrdinalIgnoreCase);
            shared = false;
        }
        return changes;
    }

    // ChangeMaterialTexture: merge per-material texture replacements; Changes == null clears them
    private void MergeChanges(ref Dictionary<string, MyTextureChange> changes, ref bool shared,
        Dictionary<MyStringId, MyTextureChange> source)
    {
        if (changes == null)
        {
            changes = ConvertChanges(source);
            shared = true;
            return;
        }

        var target = Writable(ref changes, ref shared);
        foreach (var pair in source)
            target[NameOf(pair.Key)] = pair.Value;
    }

    public void ChangeMaterialTexture(MyRenderMessageChangeMaterialTexture message)
    {
        var actor = Find(message.RenderObjectID);
        if (actor == null)
        {
            var state = PendingFor(message.RenderObjectID);
            if (message.Changes == null)
            {
                state.TextureChanges = null;
                return;
            }

            MergeChanges(ref state.TextureChanges, ref state.TextureChangesShared, message.Changes);
            revTexture++;
            return;
        }

        if (message.Changes == null)
            actor.TextureChanges = null;
        else
            MergeChanges(ref actor.TextureChanges, ref actor.TextureChangesShared, message.Changes);
        MarkMaterialDirty(actor);
        revTexture++;
    }

    public static RenderFlags GetMaterialFlags(SceneActor actor, string materialName)
    {
        // Runtime visibility (UpdateRenderObjectVisibility) is authoritative over the create flags.
        var flags = actor.Visible
            ? actor.Flags | RenderFlags.Visible
            : actor.Flags & ~RenderFlags.Visible;

        if (!string.IsNullOrEmpty(materialName) && actor.MaterialOverrides != null &&
            actor.MaterialOverrides.TryGetValue(materialName, out var material) && material.FlagsChange.HasValue)
        {
            flags = (flags | material.FlagsChange.Value.Add) & ~material.FlagsChange.Value.Remove;
        }

        return flags;
    }

    public static bool TryGetTextureChange(SceneActor actor, string materialName, out MyTextureChange change)
    {
        change = default;
        return !string.IsNullOrEmpty(materialName) && actor.TextureChanges != null &&
               actor.TextureChanges.TryGetValue(materialName, out change);
    }

    public void ChangeModel(MyRenderMessageChangeModel message)
    {
        var actor = Find(message.ID);
        if (actor == null)
            return;

        actor.Model = message.Model;
        actor.Scale = message.Scale != 0f ? message.Scale : 1f;
        revModel++;
        revision++;
        if (!recreatedActors.Contains(actor))
            recreatedActors.Add(actor);
    }

    public void Remove(uint id)
    {
        pending.Remove(id);
        if (!actors.Remove(id, out var removed))
            return;
        removed.Removed = true;
        skinned.Remove(removed);
        visibilityUpdates.Remove(removed);
        // The flags mirror list membership; skipping the O(n) scans matters when a grid with
        // thousands of cells is removed while the lists are long (world load/unload).
        if (removed.StateDirty)
        {
            removed.StateDirty = false;
            dirtyActors.Remove(removed);
        }
        if (removed.SubtreeMoved)
        {
            removed.SubtreeMoved = false;
            movedRoots.Remove(removed);
        }
        if (removed.MaterialDirty)
        {
            removed.MaterialDirty = false;
            materialDirtyActors.Remove(removed);
        }
        if (removed.ParentId != 0 && children.TryGetValue(removed.ParentId, out var oldChildren))
            oldChildren.Remove(id);

        // Unparent the children through the parent->children map (every ParentId assignment keeps it
        // current) instead of scanning all actors, which made bulk removals quadratic.
        if (children.Remove(id, out var childIds))
        {
            foreach (var childId in childIds)
            {
                if (!actors.TryGetValue(childId, out var child) || child.ParentId != id)
                    continue;
                child.ParentId = 0;
                MarkDirty(child);
            }
        }
        revRemove++;
        revision++;
        removedActorIds.Add(id);
        recreatedActors.Remove(removed);
        transformRevision++;
    }

    public void Clear()
    {
        foreach (var actor in actors.Values)
            actor.Removed = true;
        actors.Clear();
        pending.Clear();
        skinned.Clear();
        dirtyActors.Clear();
        materialDirtyActors.Clear();
        visibilityUpdates.Clear();
        createdActors.Clear();
        removedActorIds.Clear();
        recreatedActors.Clear();
        children.Clear();
        movedRoots.Clear();
        revRemove++;
        revision++;
        fullRevision++;
        transformRevision++;
    }
}
