using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
#if !UNITY_WEBGL
using UnityEngine.Rendering.UnifiedRayTracing;
#endif
#if UNITY_7000_0_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

// TODO: Replace "FindObjectsByType" (per-frame scans) with "ObjectDispatcher" (currently internal in UnityEngine) incremental tracking.
// This helps eliminate the remaining per-frame managed array GC allocation in Play Mode (scales with active MeshRenderer count).

// Handles UnifiedRT acceleration structure, per-instance mesh & material tables, and scratch buffers for BVH fallback.
#if UNITY_7000_0_OR_NEWER
[NoAutoStaticsCleanup]
#endif
#if !UNITY_WEBGL
public static class PathTracingBVH
{
    const int k_MaxInstances = 65535;

    // Exclude transparent objects for now.
    const bool k_ExcludeTransparent = true;

    // Target LOD index included in the BVH per LODGroup (0 = LOD0). Clamped to [0, lods.Length - 1].
    const int k_LodBias = 0;

    static RayTracingContext s_Context;
    static IRayTracingAccelStruct s_Accel;
    static GraphicsBuffer s_BuildScratch;
    struct TraceScratchEntry
    {
        public GraphicsBuffer buffer;
        public uint width, height;
    }

    // Per-camera traversal scratch buffers to avoid cross-camera resize conflicts within the same frame.
    static readonly Dictionary<EntityId, TraceScratchEntry> s_TraceScratchPerCamera = new Dictionary<EntityId, TraceScratchEntry>();
    static readonly List<Material> s_SharedMaterials = new List<Material>();
    static int s_InstanceCount;
    static bool s_InitFailed;
    static string s_FailureReason;
#if !UNITY_7000_0_OR_NEWER
    static bool s_NonReadableSkippedWarned;
#endif

    public static bool Ready => s_Accel != null && !s_InitFailed;
    public static bool InitFailed => s_InitFailed;
    public static IRayTracingAccelStruct Accel => s_Accel;
    public static RayTracingBackend Backend => s_Context != null ? s_Context.BackendType : RayTracingBackend.Compute;
    public static string BackendDisplayName => Backend == RayTracingBackend.Hardware ? "Hardware RT" : "Software RT";
    public static int InstanceCount => s_InstanceCount;
    public static string FailureReason => s_FailureReason;

    // Matches the compute shader whitelist of SSPT and Unified RT.
    // Excludes OpenGL ES, OpenGL Core, WebGPU, Switch 1, and headless server.
    static bool IsComputeGraphicsApiSupported()
    {
    #if UNITY_SERVER
        return false;
    #else
        var api = SystemInfo.graphicsDeviceType;
        return api != GraphicsDeviceType.Null
            && api != GraphicsDeviceType.OpenGLES3
            && api != GraphicsDeviceType.OpenGLCore
            && api != GraphicsDeviceType.WebGPU
            && api != GraphicsDeviceType.Switch;
    #endif
    }

    /// <summary>
    /// Selects Hardware inline ray tracing when available, otherwise Compute (RadeonRays) inline ray tracing.
    /// </summary>
    public static bool TryGetSupportedBackend(out RayTracingBackend backend)
    {
        if (!IsComputeGraphicsApiSupported())
        {
            backend = RayTracingBackend.Compute;
            return false;
        }

    #if UNITY_6000_7_OR_NEWER
        if (RayTracingContext.GetCapabilities(RayTracingBackend.Hardware).HasFlag(CapabilityMask.InlineRayTracing))
        {
            backend = RayTracingBackend.Hardware;
            return true;
        }
        if (RayTracingContext.GetCapabilities(RayTracingBackend.Compute).HasFlag(CapabilityMask.InlineRayTracing))
        {
            backend = RayTracingBackend.Compute;
            return true;
        }
    #endif
        backend = RayTracingBackend.Compute;
        return false;
    }

    /// <summary>
    /// Returns true if either Hardware or Compute (Software) UnifiedRT inline ray tracing is supported.
    /// </summary>
    public static bool IsInlineRayTracingSupported() => TryGetSupportedBackend(out _);

    /// <summary>Initializes the ray-tracing context, acceleration structure, and scene tables.</summary>
    public static bool EnsureReady()
    {
        if (s_Accel != null) return true;
        if (s_InitFailed) return false; // Only hard failures are sticky.

        if (!PathTracingUnifiedRT.Available)
        {
            s_InitFailed = true;
            s_FailureReason = "UnifiedRT bridge unavailable";
            return false;
        }

        if (!TryGetSupportedBackend(out RayTracingBackend backend))
        {
            s_InitFailed = true;
            s_FailureReason = "no backend supports inline ray tracing";
            return false;
        }

        // Defer GPU resource creation while the scene has no active meshes.
        CollectSnapshots(s_Current, backend);
        if (s_Current.Count == 0)
        {
            s_FailureReason = "no mesh instances";
            return false;
        }

        try
        {
            var resources = new RayTracingResources();
            if (!resources.LoadFromRenderPipelineResources())
            {
                s_InitFailed = true;
                s_FailureReason = "RayTracingRenderPipelineResources unavailable";
                return false;
            }
            s_Context = new RayTracingContext(backend, resources);
            s_Accel = s_Context.CreateAccelerationStructure(new AccelerationStructureOptions());

            // Keep accel instances, material table, and geometry tables in identical snapshot order.
            s_Keys.Clear();
            s_HandleOf.Clear();
            s_MeshOfHandle.Clear();
            s_Snapshot.Clear();
            SyncTopology();

            s_FailureReason = null;
            return true;
        }
        catch (Exception e)
        {
            s_InitFailed = true;
            s_FailureReason = e.Message;
            Debug.LogWarning("SSPT BVH: init failed: " + e);
            Release();
            return false;
        }
    }

    /// <summary>Selects backend shader keywords. Must run before resolving kernel indices.</summary>
    public static void ApplyBackendKeywords(CommandBuffer cmd, ComputeShader cs)
    {
        PathTracingUnifiedRT.SetBackendKeywords(cmd, cs, Backend);
    }

    static readonly int s_UnifiedRtStackId = Shader.PropertyToID("_UnifiedRT_Stack");
    static readonly int s_MaterialTableId = Shader.PropertyToID("_SSPTMaterialTable");

    /// <summary>Binds the accel struct, material table, and software traversal stack.</summary>
    public static bool TryBind(CommandBuffer cmd, ComputeShader cs, int kernel, uint width, uint height, EntityId cameraId)
    {
        if (!Ready) return false;

        if (!PathTracingUnifiedRT.BindAccel(cmd, cs, kernel, s_Accel))
            return false;

        if (PathTracingUnifiedRT.RequiresTraceScratch(Backend))
        {
            if (!s_TraceScratchPerCamera.TryGetValue(cameraId, out var entry) ||
                entry.buffer == null ||
                (ulong)width * height > (ulong)entry.width * entry.height)
            {
                var resized = PathTracingUnifiedRT.ResizeTraceScratch(Backend, width, height, entry.buffer);
                if (resized == null) return false;

                entry = new TraceScratchEntry { buffer = resized, width = width, height = height };
                s_TraceScratchPerCamera[cameraId] = entry;
            }

            cmd.SetComputeBufferParam(cs, kernel, s_UnifiedRtStackId, entry.buffer);
        }

        if (PathTracingMaterials.Buffer != null)
            cmd.SetComputeBufferParam(cs, kernel, s_MaterialTableId, PathTracingMaterials.Buffer);

        PathTracingMeshData.Bind(cmd, cs, kernel);

        return true;
    }

    // Per-frame scene sync
    struct Snapshot
    {
        public MeshRenderer renderer;
        public EntityId rendererId;
        public Mesh mesh;
        public int subMesh;
        public Matrix4x4 matrix;
        public Material material;
        public Vector4 baseColor;
        public Vector4 props;
        public Vector4 emission;
    }

    static readonly List<Snapshot> s_Snapshot = new List<Snapshot>();
    static readonly List<Snapshot> s_Current = new List<Snapshot>();
    static readonly List<int> s_MovedIds = new List<int>();

    // Persistent accel handles keyed by (renderer, submesh) across topology changes.
    static readonly Dictionary<(EntityId, int), int> s_HandleOf = new Dictionary<(EntityId, int), int>();
    static readonly Dictionary<int, Mesh> s_MeshOfHandle = new Dictionary<int, Mesh>();
    static readonly List<(EntityId, int)> s_Keys = new List<(EntityId, int)>();
    static readonly Dictionary<EntityId, MeshFilter> s_FilterOf = new Dictionary<EntityId, MeshFilter>();
    static readonly List<EntityId> s_StaleFilterKeys = new List<EntityId>();
    static readonly HashSet<(EntityId, int)> s_WantedKeys = new HashSet<(EntityId, int)>();
    static readonly HashSet<EntityId> s_WantedRenderers = new HashSet<EntityId>();

    struct CachedMaterialValues
    {
        public Vector4 baseColor;
        public Vector4 props;
        public Vector4 emission;
    }

    static readonly Dictionary<Material, CachedMaterialValues> s_MaterialCache = new Dictionary<Material, CachedMaterialValues>();
    static CachedMaterialValues s_NullMaterialValues;
    static bool s_HasNullMaterialValues;
    static int s_LayerMask = -1;
    static readonly HashSet<EntityId> s_KeptLodRenderers = new HashSet<EntityId>();
    static readonly HashSet<EntityId> s_ExcludedLodRenderers = new HashSet<EntityId>();
#if UNITY_EDITOR
    static UnityEngine.Object[] s_CachedEditorFound;
    static UnityEngine.Object[] s_CachedEditorLodGroups;
    static bool s_EditorRendererCacheDirty = true;
#endif

    /// <summary>Counters for BVH refits, topology rebuilds, and material refreshes.</summary>
    public static int RefitCount { get; private set; }
    public static int RebuildCount { get; private set; }
    public static int MaterialRefreshCount { get; private set; }

    /// <summary>Monotonic scene state version for invalidating offline accumulation.</summary>
    public static int SceneVersion => RebuildCount + RefitCount + MaterialRefreshCount;

    /// <summary>Per-frame sync of scene transforms, topology, and material properties.</summary>
    public static void Tick()
    {
        if (!Ready) return;

        CollectSnapshots(s_Current, Backend);

        bool topologyChanged = s_Current.Count != s_Snapshot.Count;
        if (!topologyChanged)
        {
            for (int i = 0; i < s_Current.Count; i++)
            {
                if (s_Current[i].rendererId != s_Snapshot[i].rendererId ||
                    s_Current[i].mesh != s_Snapshot[i].mesh ||
                    s_Current[i].subMesh != s_Snapshot[i].subMesh)
                {
                    topologyChanged = true;
                    break;
                }
            }
        }

        if (topologyChanged)
        {
            SyncTopology();
            return;
        }

        s_MovedIds.Clear();
        bool materialsChanged = false;
        for (int i = 0; i < s_Current.Count; i++)
        {
            if (s_Current[i].matrix != s_Snapshot[i].matrix)
                s_MovedIds.Add(i);
            // Compare property values, not only material references.
            if (s_Current[i].material != s_Snapshot[i].material ||
                s_Current[i].baseColor != s_Snapshot[i].baseColor ||
                s_Current[i].props != s_Snapshot[i].props ||
                s_Current[i].emission != s_Snapshot[i].emission)
                materialsChanged = true;
            s_Snapshot[i] = s_Current[i];
        }

        if (s_MovedIds.Count > 0)
            Refit();
        if (materialsChanged)
            RefreshMaterials();
    }

    static bool IsMeshSupportedForBvh(Mesh mesh, RayTracingBackend backend)
    {
        if (mesh.vertexCount <= 0 || !mesh.HasVertexAttribute(VertexAttribute.Position))
            return false;

    #if !UNITY_7000_0_OR_NEWER
        // Compute (RadeonRays) accel struct builds require either Read/Write access or Raw mesh buffers.
        // Without a global DefaultMeshBufferTarget.Raw setting (< Unity 7.0), non-readable meshes must be skipped.
        if (backend == RayTracingBackend.Compute && !mesh.isReadable &&
            ((mesh.vertexBufferTarget & GraphicsBuffer.Target.Raw) == 0 ||
             (mesh.indexBufferTarget & GraphicsBuffer.Target.Raw) == 0))
        {
            if (!s_NonReadableSkippedWarned)
            {
                s_NonReadableSkippedWarned = true;
                Debug.LogWarning($"SSPT BVH: skipping mesh '{mesh.name}' on Compute backend because Read/Write is disabled in Mesh Import Settings.");
            }
            return false;
        }
    #endif
        return true;
    }

    public static void SetLayerMask(int layerMask)
    {
        s_LayerMask = layerMask;
    }

    static UnityEngine.Object[] FindSceneMeshRenderers()
    {
    #if UNITY_6000_6_OR_NEWER
        return UnityEngine.Object.FindObjectsByType(typeof(MeshRenderer), FindObjectsInactive.Exclude);
    #else
        return UnityEngine.Object.FindObjectsByType(typeof(MeshRenderer), FindObjectsInactive.Exclude, FindObjectsSortMode.None);
    #endif
    }

    static UnityEngine.Object[] FindSceneLodGroups()
    {
    #if UNITY_6000_6_OR_NEWER
        return UnityEngine.Object.FindObjectsByType(typeof(LODGroup), FindObjectsInactive.Exclude);
    #else
        return UnityEngine.Object.FindObjectsByType(typeof(LODGroup), FindObjectsInactive.Exclude, FindObjectsSortMode.None);
    #endif
    }

    static void CollectLodExclusions(UnityEngine.Object[] lodGroups)
    {
        s_KeptLodRenderers.Clear();
        s_ExcludedLodRenderers.Clear();

        if (lodGroups == null || lodGroups.Length == 0)
            return;

        for (int g = 0; g < lodGroups.Length; g++)
        {
            if (lodGroups[g] is not LODGroup lodGroup || !lodGroup.enabled || !lodGroup.gameObject.activeInHierarchy)
                continue;

            var lods = lodGroup.GetLODs();
            if (lods == null || lods.Length == 0)
                continue;

            int targetLod = Mathf.Clamp(k_LodBias, 0, lods.Length - 1);
            var keptRenderers = lods[targetLod].renderers;
            if (keptRenderers != null)
            {
                for (int r = 0; r < keptRenderers.Length; r++)
                {
                    if (keptRenderers[r] is MeshRenderer mr)
                        s_KeptLodRenderers.Add(mr.GetEntityId());
                }
            }

            for (int l = 0; l < lods.Length; l++)
            {
                if (l == targetLod)
                    continue;

                var excludedRenderers = lods[l].renderers;
                if (excludedRenderers == null)
                    continue;

                for (int r = 0; r < excludedRenderers.Length; r++)
                {
                    if (excludedRenderers[r] is MeshRenderer mr)
                        s_ExcludedLodRenderers.Add(mr.GetEntityId());
                }
            }
        }

        if (s_KeptLodRenderers.Count > 0)
            s_ExcludedLodRenderers.ExceptWith(s_KeptLodRenderers);
    }

    static void CollectSnapshots(List<Snapshot> into, RayTracingBackend backend)
    {
        into.Clear();

        bool usingEditorCache = false;
        UnityEngine.Object[] found;
    #if UNITY_EDITOR
        if (Application.isPlaying)
        {
            s_CachedEditorFound = null;
            s_CachedEditorLodGroups = null;
            s_EditorRendererCacheDirty = true;
            found = FindSceneMeshRenderers();
            CollectLodExclusions(FindSceneLodGroups());
        }
        else
        {
            if (!s_EditorRendererCacheDirty && s_CachedEditorLodGroups != null)
            {
                for (int g = 0; g < s_CachedEditorLodGroups.Length; g++)
                {
                    if (s_CachedEditorLodGroups[g] == null)
                    {
                        s_EditorRendererCacheDirty = true;
                        break;
                    }
                }
            }

            if (s_CachedEditorFound == null || s_EditorRendererCacheDirty)
            {
                s_CachedEditorFound = FindSceneMeshRenderers();
                s_CachedEditorLodGroups = FindSceneLodGroups();
                CollectLodExclusions(s_CachedEditorLodGroups);
                s_EditorRendererCacheDirty = false;
            }
            found = s_CachedEditorFound;
            usingEditorCache = true;
        }
    #else
        found = FindSceneMeshRenderers();
        CollectLodExclusions(FindSceneLodGroups());
    #endif

        s_MaterialCache.Clear();
        try
        {
            for (int r = 0; r < found.Length; r++)
            {
                var obj = found[r];
                if (obj == null)
                {
                    // Stale entry in the Edit-Mode cache (e.g. destroyed via ExecuteAlways); rescan cleanly.
                    if (usingEditorCache)
                    {
                        usingEditorCache = false;
                        into.Clear();
                        found = FindSceneMeshRenderers();
                    #if UNITY_EDITOR
                        s_CachedEditorFound = found;
                        s_CachedEditorLodGroups = FindSceneLodGroups();
                        CollectLodExclusions(s_CachedEditorLodGroups);
                        s_EditorRendererCacheDirty = false;
                    #endif
                        r = -1;
                    }
                    continue;
                }

                if (obj is not MeshRenderer renderer) continue;
                if (!renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if ((s_LayerMask & (1 << renderer.gameObject.layer)) == 0) continue;

                EntityId rendererId = renderer.GetEntityId();
                if (s_ExcludedLodRenderers.Count > 0 && s_ExcludedLodRenderers.Contains(rendererId)) continue;
                if (!s_FilterOf.TryGetValue(rendererId, out var filter) || filter == null)
                {
                    if (!renderer.TryGetComponent<MeshFilter>(out filter))
                        filter = null;
                    s_FilterOf[rendererId] = filter;
                }
                if (filter == null || filter.sharedMesh == null) continue;
                var mesh = filter.sharedMesh;
                if (!IsMeshSupportedForBvh(mesh, backend)) continue;
                // Reuse list to avoid per-frame managed array allocations.
                renderer.GetSharedMaterials(s_SharedMaterials);
                var matrix = renderer.transform.localToWorldMatrix;

                for (int i = 0; i < mesh.subMeshCount && into.Count < k_MaxInstances; i++)
                {
                    if (mesh.GetTopology(i) != MeshTopology.Triangles || mesh.GetIndexCount(i) < 3)
                        continue;

                    var material = i < s_SharedMaterials.Count ? s_SharedMaterials[i] : null;
                    if (k_ExcludeTransparent && material != null && material.renderQueue > (int)RenderQueue.GeometryLast)
                        continue;

                    CachedMaterialValues matVals;
                    if (material == null)
                    {
                        if (!s_HasNullMaterialValues)
                        {
                            PathTracingMaterials.ReadValues(null, out var bc, out var pr, out var em);
                            s_NullMaterialValues = new CachedMaterialValues { baseColor = bc, props = pr, emission = em };
                            s_HasNullMaterialValues = true;
                        }
                        matVals = s_NullMaterialValues;
                    }
                    else if (!s_MaterialCache.TryGetValue(material, out matVals))
                    {
                        PathTracingMaterials.ReadValues(material, out var bc, out var pr, out var em);
                        matVals = new CachedMaterialValues { baseColor = bc, props = pr, emission = em };
                        s_MaterialCache[material] = matVals;
                    }

                    into.Add(new Snapshot
                    {
                        renderer = renderer,
                        rendererId = rendererId,
                        mesh = mesh,
                        subMesh = i,
                        matrix = matrix,
                        material = material,
                        baseColor = matVals.baseColor,
                        props = matVals.props,
                        emission = matVals.emission
                    });
                }
            }
        }
        finally
        {
            s_MaterialCache.Clear();
        }
    }

    // Refits transforms for moved instances.
    static void Refit()
    {
        RefitCount++;

        try
        {
            for (int m = 0; m < s_MovedIds.Count; m++)
            {
                int id = s_MovedIds[m];
                if ((uint)id >= (uint)s_Keys.Count || (uint)id >= (uint)s_Snapshot.Count) continue;
                if (!s_HandleOf.TryGetValue(s_Keys[id], out int handle)) continue;
                s_Accel.UpdateInstanceTransform(handle, s_Snapshot[id].matrix);
                PathTracingMeshData.SetTransformLocal(id, s_Snapshot[id].matrix);
            }

            PathTracingMeshData.FlushTransforms();
            s_NeedsBuild = true;
        }
        catch (Exception e)
        {
            // Stale handles fall back to a full topology resync.
            Debug.LogWarning("SSPT BVH: refit failed, resyncing: " + e.Message);
            s_Snapshot.Clear();
            CollectSnapshots(s_Current, Backend);
            SyncTopology();
        }
    }

    static void RefreshMaterials()
    {
        MaterialRefreshCount++;
        PathTracingMaterials.BeginCollect();
        foreach (var snap in s_Snapshot)
            PathTracingMaterials.Add(snap.baseColor, snap.props, snap.emission);
        PathTracingMaterials.EndCollect();
    }

    // Incrementally adds/removes accel instances on topology or mesh changes.
    static void SyncTopology()
    {
        RebuildCount++;

        s_WantedKeys.Clear();
        s_WantedRenderers.Clear();
        foreach (var snap in s_Current)
        {
            s_WantedKeys.Add((snap.rendererId, snap.subMesh));
            s_WantedRenderers.Add(snap.rendererId);
        }

        if (s_FilterOf.Count > s_WantedRenderers.Count)
        {
            s_StaleFilterKeys.Clear();
            foreach (var kvp in s_FilterOf)
            {
                if (!s_WantedRenderers.Contains(kvp.Key) || kvp.Value == null)
                    s_StaleFilterKeys.Add(kvp.Key);
            }
            for (int i = 0; i < s_StaleFilterKeys.Count; i++)
                s_FilterOf.Remove(s_StaleFilterKeys[i]);
            s_StaleFilterKeys.Clear();
        }

        for (int i = s_Keys.Count - 1; i >= 0; i--)
        {
            var key = s_Keys[i];
            if (s_WantedKeys.Contains(key)) continue;
            if (s_HandleOf.TryGetValue(key, out int gone))
            {
                s_Accel.RemoveInstance(gone);
                s_HandleOf.Remove(key);
                s_MeshOfHandle.Remove(gone);
            }
            s_Keys.RemoveAt(i);
        }

        foreach (var snap in s_Current)
        {
            var key = (snap.rendererId, snap.subMesh);
            if (s_HandleOf.TryGetValue(key, out int existingHandle))
            {
                // Re-add instance when sharedMesh changes.
                if (s_MeshOfHandle.TryGetValue(existingHandle, out var existingMesh) && existingMesh == snap.mesh)
                    continue;

                s_Accel.RemoveInstance(existingHandle);
                s_HandleOf.Remove(key);
                s_MeshOfHandle.Remove(existingHandle);
            }

            var desc = new MeshInstanceDesc(snap.mesh, snap.subMesh)
            {
                localToWorldMatrix = snap.matrix,
                instanceID = 0u, // Assigned below once dense order is built.
                enableTriangleCulling = true
            };
            int handle = s_Accel.AddInstance(desc);
            s_HandleOf[key] = handle;
            s_MeshOfHandle[handle] = snap.mesh;
            s_Keys.Add(key);
        }

        // Keep dense order aligned with material and mesh tables.
        s_Keys.Clear();
        foreach (var snap in s_Current)
            s_Keys.Add((snap.rendererId, snap.subMesh));

        PathTracingMaterials.BeginCollect();
        PathTracingMeshData.BeginCollect();
        foreach (var snap in s_Current)
        {
            PathTracingMaterials.Add(snap.baseColor, snap.props, snap.emission);
            PathTracingMeshData.AddInstance(snap.mesh, snap.subMesh, snap.matrix);
        }
        PathTracingMaterials.EndCollect();
        PathTracingMeshData.EndCollect();
        s_InstanceCount = s_Current.Count;

        for (int i = 0; i < s_Current.Count; i++)
        {
            int handle = s_HandleOf[s_Keys[i]];
            s_Accel.UpdateInstanceID(handle, (uint)i);
            s_Accel.UpdateInstanceTransform(handle, s_Current[i].matrix);
            PathTracingMeshData.SetTransformLocal(i, s_Current[i].matrix);
        }

        PathTracingMeshData.FlushTransforms();
        if (s_InstanceCount > 0)
        {
            EnsureBuildScratch();
            s_NeedsBuild = true;
        }
        else
        {
            s_NeedsBuild = false;
        }

        s_Snapshot.Clear();
        s_Snapshot.AddRange(s_Current);
    }

    // Grow-only build scratch buffer.
    static void EnsureBuildScratch()
    {
        ulong bytes = s_Accel.GetBuildScratchBufferRequiredSizeInBytes();
        int needed = (int)System.Math.Max(1, (long)(bytes / 4));
        if (s_BuildScratch != null && s_BuildScratch.count >= needed) return;

        PathTracingDeferredRelease.Add(s_BuildScratch);
        s_BuildScratch = new GraphicsBuffer(GraphicsBuffer.Target.Structured, needed, 4);
    }

    static bool s_NeedsBuild;

    /// <summary>Record GPU mesh copy commands and acceleration structure build into the render graph command buffer.</summary>
    public static void RecordBuild(CommandBuffer cmd)
    {
        if (!Ready) return;
        PathTracingMeshData.RecordGpuCopies(cmd);
        if (!s_NeedsBuild) return;
        s_NeedsBuild = false;
        s_Accel.Build(cmd, s_BuildScratch);
        PathTracingUnifiedRT.InvalidateComputeLeafCache();
    }

#if UNITY_EDITOR
    static void MarkEditorRendererCacheDirty()
    {
        s_EditorRendererCacheDirty = true;
    }

    static void OnSceneLoaded(UnityEngine.SceneManagement.Scene _, UnityEngine.SceneManagement.LoadSceneMode __)
    {
        s_EditorRendererCacheDirty = true;
    }

    static void OnEditorSceneOpened(UnityEngine.SceneManagement.Scene _, UnityEditor.SceneManagement.OpenSceneMode __)
    {
        s_FilterOf.Clear();
        s_KeptLodRenderers.Clear();
        s_ExcludedLodRenderers.Clear();
        s_EditorRendererCacheDirty = true;
        s_CachedEditorFound = null;
        s_CachedEditorLodGroups = null;
    }

    static void OnEditorSceneClosed(UnityEngine.SceneManagement.Scene _)
    {
        s_FilterOf.Clear();
        s_KeptLodRenderers.Clear();
        s_ExcludedLodRenderers.Clear();
        s_EditorRendererCacheDirty = true;
        s_CachedEditorFound = null;
        s_CachedEditorLodGroups = null;
    }

    static void OnEditorNewSceneCreated(UnityEngine.SceneManagement.Scene _, UnityEditor.SceneManagement.NewSceneSetup __, UnityEditor.SceneManagement.NewSceneMode ___)
    {
        s_FilterOf.Clear();
        s_KeptLodRenderers.Clear();
        s_ExcludedLodRenderers.Clear();
        s_EditorRendererCacheDirty = true;
        s_CachedEditorFound = null;
        s_CachedEditorLodGroups = null;
    }

    static void OnPrefabStageChanged(UnityEditor.SceneManagement.PrefabStage _)
    {
        s_KeptLodRenderers.Clear();
        s_ExcludedLodRenderers.Clear();
        s_EditorRendererCacheDirty = true;
        s_CachedEditorFound = null;
        s_CachedEditorLodGroups = null;
    }

    static void OnPlayModeStateChanged(UnityEditor.PlayModeStateChange _)
    {
        s_KeptLodRenderers.Clear();
        s_ExcludedLodRenderers.Clear();
        s_EditorRendererCacheDirty = true;
        s_CachedEditorFound = null;
        s_CachedEditorLodGroups = null;
    }

    static void OnEditorObjectChangesPublished(ref UnityEditor.ObjectChangeEventStream stream)
    {
        for (int i = 0; i < stream.length; i++)
        {
            switch (stream.GetEventType(i))
            {
                case UnityEditor.ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                case UnityEditor.ObjectChangeKind.CreateGameObjectHierarchy:
                case UnityEditor.ObjectChangeKind.DestroyGameObjectHierarchy:
                case UnityEditor.ObjectChangeKind.ChangeGameObjectStructure:
                case UnityEditor.ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                case UnityEditor.ObjectChangeKind.ChangeGameObjectParent:
                case UnityEditor.ObjectChangeKind.UpdatePrefabInstances:
                case UnityEditor.ObjectChangeKind.ChangeScene:
                    s_EditorRendererCacheDirty = true;
                    return;
            }
        }
    }

    [UnityEditor.InitializeOnLoadMethod]
    static void HookPlayModeExit()
    {
        // Teardown on domain unload or quit rather than play-mode exit so in-flight GPU frames finish safely.
        UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= TeardownNow;
        UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += TeardownNow;
        UnityEditor.EditorApplication.quitting -= TeardownNow;
        UnityEditor.EditorApplication.quitting += TeardownNow;

        UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
        UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
        UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= OnSceneUnloaded;
        UnityEngine.SceneManagement.SceneManager.sceneUnloaded += OnSceneUnloaded;

        UnityEditor.SceneManagement.EditorSceneManager.sceneOpened -= OnEditorSceneOpened;
        UnityEditor.SceneManagement.EditorSceneManager.sceneOpened += OnEditorSceneOpened;
        UnityEditor.SceneManagement.EditorSceneManager.sceneClosed -= OnEditorSceneClosed;
        UnityEditor.SceneManagement.EditorSceneManager.sceneClosed += OnEditorSceneClosed;
        UnityEditor.SceneManagement.EditorSceneManager.newSceneCreated -= OnEditorNewSceneCreated;
        UnityEditor.SceneManagement.EditorSceneManager.newSceneCreated += OnEditorNewSceneCreated;
        UnityEditor.SceneManagement.PrefabStage.prefabStageOpened -= OnPrefabStageChanged;
        UnityEditor.SceneManagement.PrefabStage.prefabStageOpened += OnPrefabStageChanged;
        UnityEditor.SceneManagement.PrefabStage.prefabStageClosing -= OnPrefabStageChanged;
        UnityEditor.SceneManagement.PrefabStage.prefabStageClosing += OnPrefabStageChanged;
        UnityEditor.EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
        UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        UnityEditor.Undo.undoRedoPerformed -= MarkEditorRendererCacheDirty;
        UnityEditor.Undo.undoRedoPerformed += MarkEditorRendererCacheDirty;
        UnityEditor.ObjectChangeEvents.changesPublished -= OnEditorObjectChangesPublished;
        UnityEditor.ObjectChangeEvents.changesPublished += OnEditorObjectChangesPublished;
    }
#else
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    static void HookRuntimeExit()
    {
        Application.quitting -= TeardownNow;
        Application.quitting += TeardownNow;
        UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= OnSceneUnloaded;
        UnityEngine.SceneManagement.SceneManager.sceneUnloaded += OnSceneUnloaded;
    }
#endif

    static void OnSceneUnloaded(UnityEngine.SceneManagement.Scene _)
    {
        s_FilterOf.Clear();
        s_KeptLodRenderers.Clear();
        s_ExcludedLodRenderers.Clear();
    #if UNITY_EDITOR
        s_EditorRendererCacheDirty = true;
        s_CachedEditorFound = null;
        s_CachedEditorLodGroups = null;
    #endif
    }

    static void TeardownNow()
    {
        Release();

        // Drain pending GPU commands before synchronous teardown.
        if (PathTracingDeferredRelease.PendingCount > 0)
        {
            try
            {
                using (var sync = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 4))
                {
                    AsyncGPUReadback.Request(sync);
                    AsyncGPUReadback.WaitAllRequests();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning("SSPT BVH: could not drain the GPU queue before teardown (" + e.Message + ")");
            }
        }

        PathTracingDeferredRelease.Flush();
    }

    public static void Release()
    {
        // Defer disposal so in-flight GPU frames are not freed prematurely.
        PathTracingDeferredRelease.Add(s_Accel);
        s_Accel = null;
        PathTracingUnifiedRT.ClearCachedBindings();
        PathTracingDeferredRelease.Add(s_Context);
        s_Context = null;
        PathTracingDeferredRelease.Add(s_BuildScratch);
        s_BuildScratch = null;
        foreach (var entry in s_TraceScratchPerCamera.Values)
            PathTracingDeferredRelease.Add(entry.buffer);
        s_TraceScratchPerCamera.Clear();
        PathTracingMaterials.Release();
        PathTracingMeshData.Release();
        s_HandleOf.Clear();
        s_MeshOfHandle.Clear();
        s_Keys.Clear();
        s_FilterOf.Clear();
        s_StaleFilterKeys.Clear();
        s_WantedKeys.Clear();
        s_WantedRenderers.Clear();
        s_KeptLodRenderers.Clear();
        s_ExcludedLodRenderers.Clear();
        s_MaterialCache.Clear();
        s_Snapshot.Clear();
        s_Current.Clear();
        s_LayerMask = -1;
    #if UNITY_EDITOR
        s_CachedEditorFound = null;
        s_CachedEditorLodGroups = null;
        s_EditorRendererCacheDirty = true;
    #endif
        s_InstanceCount = 0;
        s_NeedsBuild = false;
    #if !UNITY_7000_0_OR_NEWER
        s_NonReadableSkippedWarned = false;
    #endif
    }
}
#else
public static class PathTracingBVH
{
    public static bool Ready => false;
    public static bool InitFailed => false;
    public static string BackendDisplayName => "Unsupported";
    public static int InstanceCount => 0;
    public static string FailureReason => null;
    public static int RefitCount => 0;
    public static int RebuildCount => 0;
    public static int MaterialRefreshCount => 0;
    public static int SceneVersion => 0;

    public static bool IsInlineRayTracingSupported() => false;
    public static void SetLayerMask(int layerMask) { }
    public static bool EnsureReady() => false;
    public static void ApplyBackendKeywords(CommandBuffer cmd, ComputeShader cs) { }
    public static bool TryBind(CommandBuffer cmd, ComputeShader cs, int kernel, uint width, uint height, EntityId cameraId) => false;
    public static void Tick() { }
    public static void RecordBuild(CommandBuffer cmd) { }
    public static void Release() { }
}
#endif
