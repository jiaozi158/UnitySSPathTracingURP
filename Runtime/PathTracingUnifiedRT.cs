#if !UNITY_WEBGL
using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.UnifiedRayTracing;
#if UNITY_7000_0_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

// Reflection bridge to internal UnifiedRayTracing helpers for binding acceleration structures to ComputeShaders.
// Remove if Unity exposes InlineRayTracing publicly; keep all reflection access isolated to this class.
#if UNITY_7000_0_OR_NEWER
[NoAutoStaticsCleanup]
#endif
public static class PathTracingUnifiedRT
{
    public const string AccelName = "_SSPTAccel";

    static bool s_InitDone;
    static bool s_Available;
    static MethodInfo s_SetAccel;
    static MethodInfo s_ResizeScratch;
    static Action<CommandBuffer, ComputeShader, int, string, IRayTracingAccelStruct> s_SetAccelDelegate;
    static bool s_InvokeFailureLogged;

    // Pre-resolved property IDs and instance delegates avoid UnifiedRayTracing's per-frame string concatenation ("_SSPTAccel" + suffix).
    static readonly int s_BvhId = Shader.PropertyToID(AccelName + "bvh");
    static readonly int s_BottomBvhsId = Shader.PropertyToID(AccelName + "bottomBvhs");
    static readonly int s_BottomBvhLeavesId = Shader.PropertyToID(AccelName + "bottomBvhLeaves");
    static readonly int s_InstanceInfosId = Shader.PropertyToID(AccelName + "instanceInfos");
    static readonly int s_VertexBufferId = Shader.PropertyToID(AccelName + "vertexBuffer");
    static readonly int s_HwAccelId = Shader.PropertyToID(AccelName + "accelStruct");

    static Type s_ComputeAccelType;
    static MethodInfo s_TopLevelBvhGetter;
    static MethodInfo s_BottomLevelBvhGetter;
    static MethodInfo s_InstanceInfoGetter;
    static FieldInfo s_BlasLeafNodesField;
    static FieldInfo s_BlasPositionsField;
    static MethodInfo s_VertexBufferGetter;
    static bool s_ComputeDirectReady;

    static Type s_HwAccelType;
    static MethodInfo s_HwAccelGetter;
    static bool s_HwDirectReady;

    static IRayTracingAccelStruct s_CachedComputeAccel;
    static Func<GraphicsBuffer> s_GetTopLevelBvh;
    static Func<GraphicsBuffer> s_GetBottomLevelBvh;
    static Func<GraphicsBuffer> s_GetInstanceInfos;
    static Func<GraphicsBuffer> s_GetVertexBuffer;
    static GraphicsBuffer s_CachedBlasLeafNodes;

    static IRayTracingAccelStruct s_CachedHwAccel;
    static Func<RayTracingAccelerationStructure> s_GetHwAccel;

    /// <summary>True when the internal bridge could be resolved. False means "run without BVH".</summary>
    public static bool Available
    {
        get { EnsureResolved(); return s_Available; }
    }

    /// <summary>Software backends need one trace stack per dispatch thread; hardware needs nothing.</summary>
    public static bool RequiresTraceScratch(RayTracingBackend backend) => backend != RayTracingBackend.Hardware;

    static void EnsureResolved()
    {
        if (s_InitDone) return;
        s_InitDone = true;

        try
        {
            Assembly core = typeof(RayTracingContext).Assembly;
            Type inline = core.GetType("UnityEngine.Rendering.UnifiedRayTracing.InlineRayTracing");
            if (inline == null)
            {
                Debug.LogWarning("SSPT BVH: InlineRayTracing type not found, BVH fallback disabled.");
                return;
            }

            s_SetAccel = inline.GetMethod("SetAccelerationStructure",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(CommandBuffer), typeof(ComputeShader), typeof(int), typeof(string), typeof(IRayTracingAccelStruct) },
                null);

            s_ResizeScratch = inline.GetMethod("ResizeScratchBufferForTrace",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new[] { typeof(RayTracingBackend), typeof(uint), typeof(uint), typeof(uint), typeof(GraphicsBuffer).MakeByRefType() },
                null);

            s_Available = s_SetAccel != null && s_ResizeScratch != null;

            if (s_Available)
            {
                // Cache delegate to avoid per-frame MethodInfo.Invoke boxing.
                try
                {
                    s_SetAccelDelegate = (Action<CommandBuffer, ComputeShader, int, string, IRayTracingAccelStruct>)
                        Delegate.CreateDelegate(typeof(Action<CommandBuffer, ComputeShader, int, string, IRayTracingAccelStruct>), s_SetAccel);
                }
                catch
                {
                    s_SetAccelDelegate = null;   // fall back to Invoke
                }

                ResolveDirectBindAccessors(core);
            }
            if (!s_Available)
                Debug.LogWarning("SSPT BVH: InlineRayTracing signatures changed, BVH fallback disabled.");
        }
        catch (Exception e)
        {
            Debug.LogWarning("SSPT BVH: reflection init failed (" + e.Message + "), BVH fallback disabled.");
            s_Available = false;
        }
    }

    static void ResolveDirectBindAccessors(Assembly core)
    {
        const BindingFlags instFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        s_ComputeAccelType = core.GetType("UnityEngine.Rendering.UnifiedRayTracing.ComputeRayTracingAccelStruct");
        if (s_ComputeAccelType != null)
        {
            s_TopLevelBvhGetter = s_ComputeAccelType.GetProperty("topLevelBvhBuffer", instFlags)?.GetGetMethod(true);
            s_BottomLevelBvhGetter = s_ComputeAccelType.GetProperty("bottomLevelBvhBuffer", instFlags)?.GetGetMethod(true);
            s_InstanceInfoGetter = s_ComputeAccelType.GetProperty("instanceInfoBuffer", instFlags)?.GetGetMethod(true);
            s_BlasLeafNodesField = s_ComputeAccelType.GetField("m_BlasLeafNodesBuffer", instFlags);
            s_BlasPositionsField = s_ComputeAccelType.GetField("m_BlasPositions", instFlags);
            s_VertexBufferGetter = s_BlasPositionsField?.FieldType.GetProperty("VertexBuffer", instFlags)?.GetGetMethod(true);

            s_ComputeDirectReady = s_TopLevelBvhGetter != null
                                && s_BottomLevelBvhGetter != null
                                && s_InstanceInfoGetter != null
                                && s_BlasLeafNodesField != null
                                && s_BlasPositionsField != null
                                && s_VertexBufferGetter != null;
        }

        s_HwAccelType = core.GetType("UnityEngine.Rendering.UnifiedRayTracing.HardwareRayTracingAccelStruct");
        if (s_HwAccelType != null)
        {
            s_HwAccelGetter = s_HwAccelType.GetProperty("accelStruct", instFlags)?.GetGetMethod(true);
            s_HwDirectReady = s_HwAccelGetter != null;
        }
    }

    static bool TryBindDirect(CommandBuffer cmd, ComputeShader shader, int kernelIndex, IRayTracingAccelStruct accel)
    {
        Type accelType = accel.GetType();
        if (s_ComputeDirectReady && accelType == s_ComputeAccelType)
        {
            try
            {
                if (!ReferenceEquals(s_CachedComputeAccel, accel))
                {
                    object blasPositions = s_BlasPositionsField.GetValue(accel);
                    if (blasPositions == null)
                        return false;

                    s_GetTopLevelBvh = (Func<GraphicsBuffer>)Delegate.CreateDelegate(typeof(Func<GraphicsBuffer>), accel, s_TopLevelBvhGetter);
                    s_GetBottomLevelBvh = (Func<GraphicsBuffer>)Delegate.CreateDelegate(typeof(Func<GraphicsBuffer>), accel, s_BottomLevelBvhGetter);
                    s_GetInstanceInfos = (Func<GraphicsBuffer>)Delegate.CreateDelegate(typeof(Func<GraphicsBuffer>), accel, s_InstanceInfoGetter);
                    s_GetVertexBuffer = (Func<GraphicsBuffer>)Delegate.CreateDelegate(typeof(Func<GraphicsBuffer>), blasPositions, s_VertexBufferGetter);
                    s_CachedBlasLeafNodes = s_BlasLeafNodesField.GetValue(accel) as GraphicsBuffer;
                    s_CachedComputeAccel = accel;
                }
                else if (s_CachedBlasLeafNodes == null || !s_CachedBlasLeafNodes.IsValid())
                {
                    // Re-fetch when RadeonRays reallocates m_BlasLeafNodesBuffer on BVH rebuilds (e.g. scene switch).
                    s_CachedBlasLeafNodes = s_BlasLeafNodesField.GetValue(accel) as GraphicsBuffer;
                }

                GraphicsBuffer topBvh = s_GetTopLevelBvh();
                GraphicsBuffer bottomBvh = s_GetBottomLevelBvh();
                GraphicsBuffer instanceInfos = s_GetInstanceInfos();
                GraphicsBuffer vertexBuf = s_GetVertexBuffer();

                if (topBvh == null || !topBvh.IsValid() ||
                    bottomBvh == null || !bottomBvh.IsValid() ||
                    s_CachedBlasLeafNodes == null || !s_CachedBlasLeafNodes.IsValid() ||
                    instanceInfos == null || !instanceInfos.IsValid() ||
                    vertexBuf == null || !vertexBuf.IsValid())
                {
                    return false;
                }

                cmd.SetComputeBufferParam(shader, kernelIndex, s_BvhId, topBvh);
                cmd.SetComputeBufferParam(shader, kernelIndex, s_BottomBvhsId, bottomBvh);
                cmd.SetComputeBufferParam(shader, kernelIndex, s_BottomBvhLeavesId, s_CachedBlasLeafNodes);
                cmd.SetComputeBufferParam(shader, kernelIndex, s_InstanceInfosId, instanceInfos);
                cmd.SetComputeBufferParam(shader, kernelIndex, s_VertexBufferId, vertexBuf);
                return true;
            }
            catch
            {
                s_ComputeDirectReady = false;
                ClearCachedBindings();
            }
        }
        else if (s_HwDirectReady && accelType == s_HwAccelType)
        {
            try
            {
                if (!ReferenceEquals(s_CachedHwAccel, accel))
                {
                    s_GetHwAccel = (Func<RayTracingAccelerationStructure>)Delegate.CreateDelegate(typeof(Func<RayTracingAccelerationStructure>), accel, s_HwAccelGetter);
                    s_CachedHwAccel = accel;
                }

                cmd.SetRayTracingAccelerationStructure(shader, kernelIndex, s_HwAccelId, s_GetHwAccel());
                return true;
            }
            catch
            {
                s_HwDirectReady = false;
                ClearCachedBindings();
            }
        }

        return false;
    }

    /// <summary>Invalidates the cached compute BLAS leaf buffer so it is re-fetched after a BVH rebuild.</summary>
    public static void InvalidateComputeLeafCache()
    {
        s_CachedBlasLeafNodes = null;
    }

    /// <summary>Clears cached accel delegates so released native/managed acceleration structures can be collected.</summary>
    public static void ClearCachedBindings()
    {
        s_CachedComputeAccel = null;
        s_GetTopLevelBvh = null;
        s_GetBottomLevelBvh = null;
        s_GetInstanceInfos = null;
        s_GetVertexBuffer = null;
        s_CachedBlasLeafNodes = null;
        s_CachedHwAccel = null;
        s_GetHwAccel = null;
    }

    /// <summary>Bind the accel struct for the given kernel. Returns false if it could not be bound.</summary>
    public static bool BindAccel(CommandBuffer cmd, ComputeShader shader, int kernelIndex, IRayTracingAccelStruct accel)
    {
        EnsureResolved();
        if (!s_Available || accel == null) return false;
        try
        {
            if (TryBindDirect(cmd, shader, kernelIndex, accel))
                return true;

            if (s_SetAccelDelegate != null)
                s_SetAccelDelegate(cmd, shader, kernelIndex, AccelName, accel);
            else
                s_SetAccel.Invoke(null, new object[] { cmd, shader, kernelIndex, AccelName, accel });
            return true;
        }
        catch (Exception e)
        {
            // Keep s_Available true so transient command buffer or device errors can retry on later frames.
            if (!s_InvokeFailureLogged)
            {
                s_InvokeFailureLogged = true;
                Debug.LogWarning("SSPT BVH: SetAccelerationStructure failed (" + e.Message + "); retrying on later frames.");
            }
            return false;
        }
    }

    /// <summary>Grows the per-dispatch software traversal stack for the given dispatch dimensions.</summary>
    public static GraphicsBuffer ResizeTraceScratch(RayTracingBackend backend, uint width, uint height, GraphicsBuffer current)
    {
        EnsureResolved();
        if (!s_Available || !RequiresTraceScratch(backend)) return current;
        try
        {
            object[] args = { backend, width, height, 1u, null };
            s_ResizeScratch.Invoke(null, args);
            var allocated = (GraphicsBuffer)args[4];
            if (allocated != null)
                PathTracingDeferredRelease.Add(current);
            return allocated ?? current;
        }
        catch (Exception e)
        {
            if (!s_InvokeFailureLogged)
            {
                s_InvokeFailureLogged = true;
                Debug.LogWarning("SSPT BVH: ResizeScratchBufferForTrace failed (" + e.Message + "); retrying on later frames.");
            }
            return current;
        }
    }

    static ComputeShader s_KeywordShader;
    static LocalKeyword s_KeywordCompute;
    static LocalKeyword s_KeywordHardware;

    /// <summary>Selects the backend shader keyword variant for the compute shader.</summary>
    public static void SetBackendKeywords(CommandBuffer cmd, ComputeShader shader, RayTracingBackend backend)
    {
        // Cache LocalKeywords per shader; check isValid in case shader reimport invalidates handles without domain reload.
        if (s_KeywordShader != shader || !s_KeywordCompute.isValid || !s_KeywordHardware.isValid)
        {
            s_KeywordShader = shader;
            s_KeywordCompute = new LocalKeyword(shader, "UNIFIED_RT_BACKEND_COMPUTE");
            s_KeywordHardware = new LocalKeyword(shader, "UNIFIED_RT_BACKEND_HARDWARE");
        }

        cmd.SetKeyword(shader, s_KeywordCompute, backend == RayTracingBackend.Compute);
        cmd.SetKeyword(shader, s_KeywordHardware, backend == RayTracingBackend.Hardware);
    }
}
#endif
