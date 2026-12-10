using System;
using System.Reflection;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.Rendering.RendererUtils;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
#if UNITY_7000_0_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

[DisallowMultipleRendererFeature("Screen Space Path Tracing")]
[Tooltip("The Screen Space Path Tracing effect simulates how light rays interact with objects and materials to compute various effects in screen space.")]
[HelpURL("https://github.com/jiaozi158/UnitySSPathTracingURP/tree/main")]
#if UNITY_7000_0_OR_NEWER
[NoAutoStaticsCleanup]
#endif
public class ScreenSpacePathTracingAccumulation : ScriptableRendererFeature
{
    /// <summary>
    /// SSPT internal use for backend selection and diagnostics.
    /// </summary>
    internal enum RayTracingAvailability
    {
        Unknown = 0,
        Available,
        PixelShaderBackend,
        NonClusteredRenderingPath,
        ProbeAtlasDisabled,
        MissingRawMeshBuffer,
        DeviceNotSupported,
        MissingComputeShaders
    }

#if UNITY_EDITOR
    /// <summary>
    /// [Editor Only] Backend diagnostics captured on the last rendered frame.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [NoAutoStaticsCleanup]
#endif
    internal static class EditorState
    {
        internal static RayTracingAvailability Availability { get; set; } = RayTracingAvailability.Unknown;
        internal static bool TileOnlyMode { get; set; }
    }
#endif

    public enum Accumulation
    {
        [InspectorName("Disable")]
        [Tooltip("Disable accumulation.")]
        None = 0,

        [InspectorName("Offline")]
        [Tooltip("Offline mode provides the best quality.")]
        Camera = 1,

        [InspectorName("Real-time")]
        [Tooltip("Real-time mode will only execute in play mode.")]
        PerObject = 2,

        [InspectorName("Real-time + Spatial Denoise")]
        [Tooltip("Real-time + Spatial Denoise mode will only execute in play mode.")]
        PerObjectBlur = 3
    };

    /// <summary>
    /// Controls how reflection probes are rendered by path tracing.
    /// </summary>
    public enum ReflectionProbeMode
    {
        [InspectorName("Off")]
        [Tooltip("Disable path tracing for reflection probes.")]
        Off = 0,

        [InspectorName("Auto")]
        [Tooltip("Use BVH ray tracing for reflection probes when available, or fall back to screen-space tracing.")]
        Auto = 1,

        [InspectorName("Screen Space Tracing Only")]
        [Tooltip("Always use screen-space tracing for reflection probes.")]
        ScreenSpaceOnly = 2
    }

    /// <summary>
    /// Specifies the shader backend used by unified path tracing.
    /// </summary>
    public enum RenderingBackend
    {
        [InspectorName("Pixel Shader")]
        [Tooltip("Use a pixel shader to render path tracing. Supports screen-space algorithm only.")]
        PixelShader = 0,

        [InspectorName("Compute Shader")]
        [Tooltip("Use a compute shader to render path tracing when available. Supports both screen-space and BVH ray-tracing algorithms.")]
        ComputeShader = 1
    };


    public enum AccurateThickness
    {
        [InspectorName("Disable")]
        [Tooltip("Do not render back-face data.")]
        None = 0,

        [InspectorName("Depth")]
        [Tooltip("Render back-face depth.")]
        DepthOnly = 1,

        [InspectorName("Depth + Normals")]
        [Tooltip("Render back-face depth and normals.")]
        DepthNormals = 2
    }

    public enum SpatialDenoise
    {
        [InspectorName("Low")]
        [Tooltip("1-Pass Denoiser.")]
        Low = 0,

        [InspectorName("Medium")]
        [Tooltip("3-Pass Denoiser.")]
        Medium = 1,

        [InspectorName("High")]
        [Tooltip("5-Pass Denoiser.")]
        High = 2,
    }

    [Tooltip("Specifies the pixel shader used to render path tracing.")]
    [SerializeField] private Shader m_PathTracingShaderPS;

    [Tooltip("Specifies the compute shader used to render path tracing.")]
    [SerializeField] private ComputeShader m_PathTracingShaderCS;

    [Tooltip("Specifies the compute shader used to unpack raw mesh geometry buffers on the GPU.")]
    [SerializeField] private ComputeShader m_MeshCopyShaderCS;

    [Tooltip("Owen-scrambled lookup texture used by Blue Noise sampling.")]
    [SerializeField] private Texture2D m_OwenScrambledTexture;

    [Tooltip("Scrambling tile texture used by Blue Noise sampling.")]
    [SerializeField] private Texture2D m_ScramblingTileXSPP;

    [Tooltip("Ranking tile texture used by Blue Noise sampling.")]
    [SerializeField] private Texture2D m_RankingTileXSPP;

    [Tooltip("Specifies if the effect calculates path tracing refractions.")]
    [SerializeField] private bool refraction = false;

    [Tooltip("Add a progress bar to show the offline accumulation progress.")]
    [SerializeField] private bool progressBar = true;
    
    [Tooltip("Specifies the shader backend used to render path tracing.")]
    [SerializeField] private RenderingBackend renderingBackend = RenderingBackend.PixelShader;

    [Tooltip("Controls how reflection probes are rendered by path tracing.")]
    [SerializeField] private ReflectionProbeMode reflectionProbes = ReflectionProbeMode.Auto;

    private Material m_PathTracingMaterial;

    sealed class StandaloneHistoryEntry
    {
        public Camera camera;
        public BufferedRTHandleSystem rtSystem;
        public PathTracingAccumulationHistory history;
    }

    readonly Dictionary<EntityId, StandaloneHistoryEntry> m_FallbackHistories = new Dictionary<EntityId, StandaloneHistoryEntry>();
    readonly List<EntityId> m_StaleFallbackKeys = new List<EntityId>();

    /// <summary>
    /// It is suggested to control the accumulation (denoise) mode through SRP volume system.
    /// </summary>
    public Accumulation AccumulationMode
    {
        get
        {
            ScreenSpacePathTracing ssptVolume = VolumeManager.instance.stack.GetComponent<ScreenSpacePathTracing>();
            if (ssptVolume == null) { return Accumulation.None; }
            else { return (Accumulation)ssptVolume.denoiser.value; }
        }
        set
        {
            ScreenSpacePathTracing ssptVolume = VolumeManager.instance.stack.GetComponent<ScreenSpacePathTracing>();
            if (ssptVolume != null && (Accumulation)ssptVolume.denoiser.value != value)
                ssptVolume.denoiser.value = (ScreenSpacePathTracing.DenoiserType)value;
        }
    }

    /// <summary>
    /// Gets the runtime material used for the pixel shader and accumulation passes.
    /// </summary>
    public Material PathTracingMaterial => m_PathTracingMaterial;

    internal RenderingBackend RenderingBackendMode => renderingBackend;

    /// <summary>
    /// Specifies if the effect calculates path tracing refractions.
    /// </summary>
    public bool SupportRefraction
    {
        get { return refraction; }
        set
        {
            if (refraction != value)
                refraction = value;
        }
    }
    /// <summary>
    /// Add a progress bar to show the offline accumulation progress.
    /// </summary>
    public bool ProgressBar
    {
        get { return progressBar; }
        set { progressBar = value; }
    }

    /// <summary>
    /// SSPT: This method is no longer supported and will be removed in the future.
    /// </summary>
    [System.Obsolete("SSPT: This method is no longer supported and will be removed in the future.")]
    public bool UseOpaqueTexture
    {
        get { return false; }
        set { }
    }

    /// <summary>
    /// SSPT: This method is no longer supported and will be removed in the future. A similar setting has been added to the SSPT Volume.
    /// </summary>
    [System.Obsolete("SSPT: This method is no longer supported and will be removed in the future. A similar setting has been added to the SSPT Volume.")]
    public float TemporalIntensity
    {
        get { return 0.0f; }
        set {  }
    }

    private const string m_PathTracingShaderName = "Hidden/Universal Render Pipeline/Screen Space Path Tracing";
    private readonly string[] m_GBufferPassNames = new string[] { "UniversalGBuffer" };
    private PathTracingPass m_PathTracingPass;
    private AccumulationPass m_AccumulationPass;
    private BackfaceDepthPass m_BackfaceDepthPass;
    private TransparentGBufferPass m_TransparentGBufferPass;
    private ForwardGBufferPass m_ForwardGBufferPass;
    private readonly static FieldInfo renderingModeFieldInfo = typeof(UniversalRenderer).GetField("m_RenderingMode", BindingFlags.NonPublic | BindingFlags.Instance);
    private readonly static PropertyInfo renderingModeActualPropertyInfo = typeof(UniversalRenderer).GetProperty("renderingModeActual", BindingFlags.NonPublic | BindingFlags.Instance);
    private readonly static Func<UniversalRenderer, RenderingMode> s_GetRenderingModeActual = CreateRenderingModeGetter();
    private readonly static FieldInfo motionVectorPassFieldInfo = typeof(UniversalRenderer).GetField("m_MotionVectorPass", BindingFlags.NonPublic | BindingFlags.Instance);

    // Used in Forward GBuffer render pass
    private readonly static FieldInfo gBufferFieldInfo = typeof(UniversalRenderer).GetField("m_GBufferPass", BindingFlags.NonPublic | BindingFlags.Instance);
    private readonly static PropertyInfo accurateGbufferNormalsPropertyInfo = typeof(UniversalRenderer).GetProperty("accurateGbufferNormals", BindingFlags.NonPublic | BindingFlags.Instance);

    // [Resolve Later] The "_CameraNormalsTexture" still exists after disabling DepthNormals Prepass, which may cause issue during rendering.
    // So instead of checking the RTHandle, we need to check if DepthNormals Prepass is enqueued.
    //private readonly static FieldInfo normalsTextureFieldInfo = typeof(UniversalRenderer).GetField("m_NormalsTexture", BindingFlags.NonPublic | BindingFlags.Instance);

    // Avoid printing messages every frame
    private bool isMRTLogPrinted = false;
    private bool isMSAALogPrinted = false;
    private bool isEmptyShaderLogPrinted = false;

    // Shader Property IDs
    private static readonly int _MaxSample = Shader.PropertyToID("_MaxSample");
    private static readonly int _Sample = Shader.PropertyToID("_Sample");
    private static readonly int _MaxSteps = Shader.PropertyToID("_MaxSteps");
    private static readonly int _StepSize = Shader.PropertyToID("_StepSize");
    private static readonly int _MaxBounce = Shader.PropertyToID("_MaxBounce");
    private static readonly int _RayCount = Shader.PropertyToID("_RayCount");
    private static readonly int _TemporalIntensity = Shader.PropertyToID("_TemporalIntensity");
    private static readonly int _MaxBrightness = Shader.PropertyToID("_MaxBrightness");
    private static readonly int _IsProbeCamera = Shader.PropertyToID("_IsProbeCamera");
    private static readonly int _BackDepthEnabled = Shader.PropertyToID("_BackDepthEnabled");
    private static readonly int _IsAccumulationPaused = Shader.PropertyToID("_IsAccumulationPaused");
    private static readonly int _PrevInvViewProjMatrix = Shader.PropertyToID("_PrevInvViewProjMatrix");
    private static readonly int _PrevCameraPositionWS = Shader.PropertyToID("_PrevCameraPositionWS");
    private static readonly int _PixelSpreadAngleTangent = Shader.PropertyToID("_PixelSpreadAngleTangent");
    private static readonly int _FrameIndex = Shader.PropertyToID("_FrameIndex");

    private static readonly int _PathTracingEmissionTexture = Shader.PropertyToID("_PathTracingEmissionTexture");
    private static readonly int _CameraDepthTexture = Shader.PropertyToID("_CameraDepthTexture");
    private static readonly int _CameraDepthAttachment = Shader.PropertyToID("_CameraDepthAttachment");
    private static readonly int _CameraBackDepthTexture = Shader.PropertyToID("_CameraBackDepthTexture");
    private static readonly int _CameraBackNormalsTexture = Shader.PropertyToID("_CameraBackNormalsTexture");
    private static readonly int _PathTracingAccumulationTexture = Shader.PropertyToID("_PathTracingAccumulationTexture");
    private static readonly int _PathTracingAccumulationSubTexture = Shader.PropertyToID("_PathTracingAccumulationSubTexture");
    private static readonly int _ProgressBar = Shader.PropertyToID("_ProgressBar");
    private static readonly int _PathTracingHistoryTexture = Shader.PropertyToID("_PathTracingHistoryTexture");
    private static readonly int _PathTracingHistoryEmissionTexture = Shader.PropertyToID("_PathTracingHistoryEmissionTexture");
    private static readonly int _PathTracingSampleTexture = Shader.PropertyToID("_PathTracingSampleTexture");
    private static readonly int _PathTracingHistorySampleTexture = Shader.PropertyToID("_PathTracingHistorySampleTexture");
    private static readonly int _PathTracingHistoryDepthTexture = Shader.PropertyToID("_PathTracingHistoryDepthTexture");
    private static readonly int _TransparentGBuffer0 = Shader.PropertyToID("_TransparentGBuffer0");
    private static readonly int _TransparentGBuffer1 = Shader.PropertyToID("_TransparentGBuffer1");
    private static readonly int _TransparentGBuffer2 = Shader.PropertyToID("_TransparentGBuffer2");
    private static readonly int _GBuffer0 = Shader.PropertyToID("_GBuffer0");
    private static readonly int _GBuffer1 = Shader.PropertyToID("_GBuffer1");
    private static readonly int _GBuffer2 = Shader.PropertyToID("_GBuffer2");
    private static readonly int _OwenScrambledTextureId = Shader.PropertyToID("_OwenScrambledTexture");
    private static readonly int _ScramblingTileXSPPId = Shader.PropertyToID("_ScramblingTileXSPP");
    private static readonly int _RankingTileXSPPId = Shader.PropertyToID("_RankingTileXSPP");

    private static readonly int _RenderWidth = Shader.PropertyToID("_RenderWidth");
    private static readonly int _RenderHeight = Shader.PropertyToID("_RenderHeight");
    private static readonly int _BlitTexture = Shader.PropertyToID("_BlitTexture");
    private static readonly int _BlitTexture_TexelSize = Shader.PropertyToID("_BlitTexture_TexelSize");
    private static readonly int _OutputTexture = Shader.PropertyToID("_OutputTexture");
    private static readonly int _RayTracing = Shader.PropertyToID("_RayTracing");
    private static readonly int _SpecCube0 = Shader.PropertyToID("_SpecCube0");
    private static readonly int _SpecCube0_HDR = Shader.PropertyToID("_SpecCube0_HDR");
    private static readonly int _SpecCube0_BoxMin = Shader.PropertyToID("_SpecCube0_BoxMin");
    private static readonly int _SpecCube0_BoxMax = Shader.PropertyToID("_SpecCube0_BoxMax");
    private static readonly int _SpecCube0_ProbePosition = Shader.PropertyToID("_SpecCube0_ProbePosition");
    private static readonly int _SpecCube0_Rotation = Shader.PropertyToID("_SpecCube0_Rotation");
    private static readonly int _ProbeWeight = Shader.PropertyToID("_ProbeWeight");
    private static readonly int _ProbeSet = Shader.PropertyToID("_ProbeSet");
    private static readonly int _ReflectionProbeRotation = Shader.PropertyToID("_ReflectionProbeRotation");
    private static readonly int sspt_SHAr = Shader.PropertyToID("sspt_SHAr");
    private static readonly int sspt_SHAg = Shader.PropertyToID("sspt_SHAg");
    private static readonly int sspt_SHAb = Shader.PropertyToID("sspt_SHAb");
    private static readonly int sspt_SHBr = Shader.PropertyToID("sspt_SHBr");
    private static readonly int sspt_SHBg = Shader.PropertyToID("sspt_SHBg");
    private static readonly int sspt_SHBb = Shader.PropertyToID("sspt_SHBb");
    private static readonly int sspt_SHC = Shader.PropertyToID("sspt_SHC");

    public override void Create()
    {
        if (m_PathTracingShaderPS == null)
            m_PathTracingShaderPS = Shader.Find(m_PathTracingShaderName);

        if (m_PathTracingShaderPS == null)
        {
            if (!isEmptyShaderLogPrinted)
            {
                Debug.LogError("Screen Space Path Tracing: Path Tracing shader is empty.");
                isEmptyShaderLogPrinted = true;
            }
            return;
        }
        isEmptyShaderLogPrinted = false;

        if (m_PathTracingMaterial != null && m_PathTracingMaterial.shader != m_PathTracingShaderPS)
        {
            CoreUtils.Destroy(m_PathTracingMaterial);
            m_PathTracingMaterial = null;
        }
        if (m_PathTracingMaterial == null)
            m_PathTracingMaterial = CoreUtils.CreateEngineMaterial(m_PathTracingShaderPS);

        if (m_OwenScrambledTexture != null) m_PathTracingMaterial.SetTexture(_OwenScrambledTextureId, m_OwenScrambledTexture);
        if (m_ScramblingTileXSPP != null) m_PathTracingMaterial.SetTexture(_ScramblingTileXSPPId, m_ScramblingTileXSPP);
        if (m_RankingTileXSPP != null) m_PathTracingMaterial.SetTexture(_RankingTileXSPPId, m_RankingTileXSPP);

        if (m_PathTracingPass == null)
        {
            m_PathTracingPass = new PathTracingPass(m_PathTracingMaterial);
            m_PathTracingPass.renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
        }
        else
        {
            m_PathTracingPass.m_PathTracingMaterial = m_PathTracingMaterial;
        }
        m_PathTracingPass.m_HistoryResolver = ResolveHistoryReadOnly;
        m_PathTracingPass.requiresIntermediateTexture = true;

        if (m_AccumulationPass == null)
        {
            m_AccumulationPass = new AccumulationPass(m_PathTracingMaterial, progressBar);
            // URP Upscaling is done after "AfterRenderingPostProcessing".
            // Offline: avoid PP-effects (panini projection, ...) distorting the progress bar.
            // Real-time: requires current frame Motion Vectors.
            m_AccumulationPass.renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing - 1;
        }
        else
        {
            m_AccumulationPass.m_PathTracingMaterial = m_PathTracingMaterial;
        }
        m_AccumulationPass.m_HistoryResolver = ResolveHistoryReadOnly;
        m_AccumulationPass.requiresIntermediateTexture = true;

        if (m_BackfaceDepthPass == null)
        {
            m_BackfaceDepthPass = new BackfaceDepthPass();
            m_BackfaceDepthPass.renderPassEvent = RenderPassEvent.AfterRenderingOpaques - 1;
        }

        if (m_TransparentGBufferPass == null)
        {
            m_TransparentGBufferPass = new TransparentGBufferPass(m_GBufferPassNames);
            m_TransparentGBufferPass.renderPassEvent = RenderPassEvent.AfterRenderingSkybox + 1;
        }

        if (m_ForwardGBufferPass == null)
        {
            m_ForwardGBufferPass = new ForwardGBufferPass(m_GBufferPassNames);
            // Set this to "After Opaques" so that we can enable GBuffers Depth Priming on non-GL platforms.
            m_ForwardGBufferPass.renderPassEvent = RenderPassEvent.AfterRenderingOpaques;
        }
    }

    protected override void Dispose(bool disposing)
    {
        // Do not release PathTracingBVH here. (see "PathTracingDeferredRelease" class)

        if (m_PathTracingPass != null)
            m_PathTracingPass.Dispose();

        if (m_PathTracingMaterial != null)
        {
            CoreUtils.Destroy(m_PathTracingMaterial);
            m_PathTracingMaterial = null;
        }

        DisposeFallbackHistories();
    }

    void DisposeFallbackHistories()
    {
        foreach (var entry in m_FallbackHistories.Values)
        {
            entry.history?.Reset();
            entry.rtSystem?.Dispose();
        }
        m_FallbackHistories.Clear();
    }

    void PruneDeadFallbackHistories()
    {
        if (m_FallbackHistories.Count == 0)
            return;

        m_StaleFallbackKeys.Clear();
        foreach (var kvp in m_FallbackHistories)
        {
            if (kvp.Value.camera == null)
                m_StaleFallbackKeys.Add(kvp.Key);
        }

        for (int i = 0; i < m_StaleFallbackKeys.Count; i++)
        {
            var key = m_StaleFallbackKeys[i];
            if (m_FallbackHistories.TryGetValue(key, out var entry))
            {
                entry.history?.Reset();
                entry.rtSystem?.Dispose();
                m_FallbackHistories.Remove(key);
            }
        }
    }

    // URP 17.3-17.6 skips attaching "UniversalAdditionalCameraData" to SceneView cameras unless SSR or Modern SSAO
    // is active, leaving "cameraData.historyManager" null.
    // We fall back to a per-camera "BufferedRTHandleSystem" so SceneView offline accumulation works on those Unity versions.
    PathTracingAccumulationHistory ResolveHistoryForFrame(Camera camera, UniversalCameraHistory historyManager, int width, int height)
    {
        if (historyManager != null)
        {
            historyManager.RequestAccess<PathTracingAccumulationHistory>();
            return historyManager.GetHistoryForWrite<PathTracingAccumulationHistory>();
        }

        if (camera == null || camera.cameraType != CameraType.SceneView)
            return null;

        PruneDeadFallbackHistories();

        EntityId camId = camera.GetEntityId();
        if (!m_FallbackHistories.TryGetValue(camId, out var entry))
        {
            var rtSystem = new BufferedRTHandleSystem();
            var item = new PathTracingAccumulationHistory();
            item.OnCreate(rtSystem, 0);
            entry = new StandaloneHistoryEntry { camera = camera, rtSystem = rtSystem, history = item };
            m_FallbackHistories.Add(camId, entry);
        }

        if (width > 0 && height > 0)
            entry.rtSystem.SwapAndSetReferenceSize(width, height);

        return entry.history;
    }

    PathTracingAccumulationHistory ResolveHistoryReadOnly(Camera camera, UniversalCameraHistory historyManager)
    {
        if (historyManager != null)
            return historyManager.GetHistoryForWrite<PathTracingAccumulationHistory>();

        if (camera != null && camera.cameraType == CameraType.SceneView && m_FallbackHistories.TryGetValue(camera.GetEntityId(), out var entry))
            return entry.history;

        return null;
    }

    /// <summary>
    /// Uploads the scene ambient spherical harmonics probe to the copy direct lighting pass.
    /// </summary>
    private static void UpdateAmbientSH(Material material)
    {
        var ambientProbe = RenderSettings.ambientProbe;
        material.SetVector(sspt_SHAr, new Vector4(ambientProbe[0, 3], ambientProbe[0, 1], ambientProbe[0, 2], ambientProbe[0, 0] - ambientProbe[0, 6]));
        material.SetVector(sspt_SHAg, new Vector4(ambientProbe[1, 3], ambientProbe[1, 1], ambientProbe[1, 2], ambientProbe[1, 0] - ambientProbe[1, 6]));
        material.SetVector(sspt_SHAb, new Vector4(ambientProbe[2, 3], ambientProbe[2, 1], ambientProbe[2, 2], ambientProbe[2, 0] - ambientProbe[2, 6]));
        material.SetVector(sspt_SHBr, new Vector4(ambientProbe[0, 4], ambientProbe[0, 5], ambientProbe[0, 6] * 3.0f, ambientProbe[0, 7]));
        material.SetVector(sspt_SHBg, new Vector4(ambientProbe[1, 4], ambientProbe[1, 5], ambientProbe[1, 6] * 3.0f, ambientProbe[1, 7]));
        material.SetVector(sspt_SHBb, new Vector4(ambientProbe[2, 4], ambientProbe[2, 5], ambientProbe[2, 6] * 3.0f, ambientProbe[2, 7]));
        material.SetVector(sspt_SHC, new Vector4(ambientProbe[0, 8], ambientProbe[1, 8], ambientProbe[2, 8], 1.0f));
    }

    // Computes a hash of parameters that affect the rendered output and invalidate offline accumulation.
    // Excludes "maximumSamples", "progressBar", and "reflectionProbes" to preserve existing accumulated samples.
    int ComputeConfigHash(ScreenSpacePathTracing volume)
    {
        unchecked
        {
            int h = 17;
            h = h * 31 + (int)renderingBackend;
            h = h * 31 + (volume.rayTracing.value ? 1 : 0);
            h = h * 31 + volume.layerMask.value.value;
            h = h * 31 + (refraction ? 1 : 0);
            h = h * 31 + (int)volume.thicknessMode.value;
            h = h * 31 + volume.maximumDepth.value;
            h = h * 31 + volume.maximumSteps.value;
            h = h * 31 + volume.stepSize.value.GetHashCode();
            h = h * 31 + volume.maximumIntensity.value.GetHashCode();
            h = h * 31 + volume.samplesPerPixel.value;
            h = h * 31 + (int)volume.noiseMethod.value;
            h = h * 31 + (int)volume.spatialDenoise.value;
            h = h * 31 + (int)volume.denoiser.value;
            return h;
        }
    }

    // Synchronize BVH transforms and materials once per frame before pass skipping.
    const int k_BvhIdleFramesBeforeRelease = 60;
    static int s_LastDeferredTickFrame = -1;
    static int s_LastBvhTickFrame = -1;
    static int s_LastBvhNeededFrame = -1;
    static int s_ActiveBvhLayerMask = -1;
    static int s_LastGameLayerMaskFrame = -1;
#if UNITY_EDITOR
    static int s_EditorTickCount;
#endif

    void TickBvhOnce(bool needBvh, int volumeLayerMask = -1, CameraType cameraType = CameraType.Game)
    {
#if UNITY_EDITOR
        int frameId = Application.isPlaying ? Time.frameCount : s_EditorTickCount;
#else
        int frameId = Time.frameCount;
#endif

        if (frameId < s_LastBvhNeededFrame)
        {
            s_LastBvhNeededFrame = frameId;
            s_LastGameLayerMaskFrame = -1;
        }

        // Probe and preview cameras evaluate their own volume stacks, let GameView (higher priority) or SceneView set the BVH mask.
        if (cameraType == CameraType.Game)
        {
            s_ActiveBvhLayerMask = volumeLayerMask;
            s_LastGameLayerMaskFrame = frameId;
        }
        else if (cameraType != CameraType.Reflection && cameraType != CameraType.Preview && s_LastGameLayerMaskFrame != frameId)
        {
            s_ActiveBvhLayerMask = volumeLayerMask;
        }

        if (s_LastDeferredTickFrame != frameId)
        {
            s_LastDeferredTickFrame = frameId;
            // Age out deferred GPU resources even when BVH is inactive this frame.
            PathTracingDeferredRelease.Tick();
        }

        if (needBvh)
        {
            s_LastBvhNeededFrame = frameId;
            PathTracingBVH.SetLayerMask(s_ActiveBvhLayerMask);
            if (s_LastBvhTickFrame != frameId)
            {
                s_LastBvhTickFrame = frameId;
                PathTracingMeshData.SetCopyShader(m_MeshCopyShaderCS);
                PathTracingBVH.EnsureReady();
                PathTracingBVH.Tick();
            }
            return;
        }

        // Release only after sustained inactivity so mixed cameras (ex. Forward & Forward+)
        // in the same frame do not rebuild the acceleration structure.
        if (PathTracingBVH.Ready && s_LastBvhNeededFrame >= 0 && (frameId - s_LastBvhNeededFrame) >= k_BvhIdleFramesBeforeRelease)
            PathTracingBVH.Release();
    }

#if UNITY_EDITOR
    static bool HasValidMeshBufferTarget() =>
    #if UNITY_7000_0_OR_NEWER
        UnityEditor.Rendering.EditorGraphicsSettings.defaultMeshBufferTarget == UnityEditor.Rendering.DefaultMeshBufferTarget.Raw;
    #else
        true;
    #endif
#endif

    static bool IsTileOnlyModeEnabled(ScriptableRenderer renderer)
    {
    #if UNITY_6000_5_OR_NEWER && !PLATFORM_WEBGL
        if (Display.main != null && Display.main.requiresSrgbBlitToBackbuffer)
            return false;

        var asset = UniversalRenderPipeline.asset
                    ?? QualitySettings.renderPipeline as UniversalRenderPipelineAsset
                    ?? GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        if (asset == null)
            return false;

        var renderers = asset.renderers;
        var dataList = asset.rendererDataList;
        int count = Mathf.Min(renderers.Length, dataList.Length);
        for (int i = 0; i < count; i++)
        {
            if (ReferenceEquals(renderers[i], renderer))
                return dataList[i] is UniversalRendererData urd && urd.tileOnlyMode;
        }
    #endif
        return false;
    }

    static Func<UniversalRenderer, RenderingMode> CreateRenderingModeGetter()
    {
        var method = renderingModeActualPropertyInfo?.GetGetMethod(true);
        if (method == null)
            return null;

        try
        {
            return (Func<UniversalRenderer, RenderingMode>)Delegate.CreateDelegate(typeof(Func<UniversalRenderer, RenderingMode>), method);
        }
        catch
        {
            return null;
        }
    }

    static RenderingMode GetActualRenderingMode(ScriptableRenderer renderer)
    {
        if (renderer is UniversalRenderer universalRenderer)
        {
            if (s_GetRenderingModeActual != null)
                return s_GetRenderingModeActual(universalRenderer);
            if (renderingModeActualPropertyInfo != null)
                return (RenderingMode)renderingModeActualPropertyInfo.GetValue(universalRenderer);
            if (renderingModeFieldInfo != null)
                return (RenderingMode)renderingModeFieldInfo.GetValue(universalRenderer);
        }
        return RenderingMode.Forward;
    }

    internal static bool IsClusteredRenderingMode(RenderingMode renderingMode)
    {
    #if UNITY_6000_1_OR_NEWER
        return renderingMode == RenderingMode.ForwardPlus || renderingMode == RenderingMode.DeferredPlus;
    #else
        return renderingMode == RenderingMode.ForwardPlus;
    #endif
    }

    internal static UniversalRenderPipelineAsset GetActiveURPAsset()
    {
        return UniversalRenderPipeline.asset
               ?? QualitySettings.renderPipeline as UniversalRenderPipelineAsset
               ?? GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
    }

    internal static bool HasProbeAtlasSupport(RenderingMode renderingMode)
    {
        return HasProbeAtlasSupport(renderingMode, GetActiveURPAsset());
    }

    internal static bool HasProbeAtlasSupport(RenderingMode renderingMode, UniversalRenderPipelineAsset asset)
    {
        if (!IsClusteredRenderingMode(renderingMode) || asset == null)
            return false;

        if (asset.gpuResidentDrawerMode != GPUResidentDrawerMode.Disabled)
            return true;

    #if UNITY_6000_1_OR_NEWER
        return asset.reflectionProbeBlending && (asset.reflectionProbeAtlas || renderingMode == RenderingMode.DeferredPlus);
    #else
        return asset.reflectionProbeBlending && asset.reflectionProbeAtlas;
    #endif
    }

    internal RayTracingAvailability GetRayTracingAvailability(RenderingMode renderingMode)
    {
        if (renderingBackend != RenderingBackend.ComputeShader)
            return RayTracingAvailability.PixelShaderBackend;

        if (!IsClusteredRenderingMode(renderingMode))
            return RayTracingAvailability.NonClusteredRenderingPath;

        if (!HasProbeAtlasSupport(renderingMode))
            return RayTracingAvailability.ProbeAtlasDisabled;

#if UNITY_EDITOR
        if (!HasValidMeshBufferTarget())
            return RayTracingAvailability.MissingRawMeshBuffer;
#endif

        if (m_PathTracingShaderCS == null || m_MeshCopyShaderCS == null)
            return RayTracingAvailability.MissingComputeShaders;

        if (!PathTracingBVH.IsInlineRayTracingSupported())
            return RayTracingAvailability.DeviceNotSupported;

        return RayTracingAvailability.Available;
    }

#if UNITY_EDITOR
    // Tracks Unity Editor operations and Frame Debugger status.
    static uint s_SceneEditVersion = 1;
    static EntityId s_DragResetCameraId;
    static bool s_WasFrameDebuggerEnabled;

    [UnityEditor.InitializeOnLoadMethod]
    static void HookAccumulationResetEvents()
    {
        UnityEditor.EditorApplication.update += () => s_EditorTickCount++;
        UnityEditor.Undo.undoRedoPerformed += () => s_SceneEditVersion++;
        UnityEditor.Undo.postprocessModifications += OnPostprocessModifications;
        UnityEditor.ObjectChangeEvents.changesPublished += OnObjectChangesPublished;

        UnityEditor.SceneView.duringSceneGui += sv =>
        {
            var e = Event.current;
            if (e != null && e.type == EventType.MouseDrag && sv.camera != null)
                s_DragResetCameraId = sv.camera.GetEntityId();
        };
    }

    static bool IsTransientEditorObject(UnityEngine.Object obj)
    {
        if (obj == null)
            return true;

        if ((obj.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave)
            return true;

        return (obj.hideFlags & HideFlags.DontSaveInEditor) != 0 && !UnityEditor.EditorUtility.IsPersistent(obj);
    }

    static bool IsRenderAffectingGameObject(GameObject go)
    {
        if (IsTransientEditorObject(go))
            return false;

        return go.GetComponentInChildren<Renderer>(true) != null
            || go.GetComponentInChildren<LODGroup>(true) != null
            || go.GetComponentInChildren<Light>(true) != null
            || go.GetComponentInChildren<ReflectionProbe>(true) != null
        #if ENABLE_TERRAIN_MODULE
            || go.GetComponentInChildren<Terrain>(true) != null
        #endif
            || go.GetComponentInChildren<Volume>(true) != null;
    }

    static bool IsRenderAffectingTarget(UnityEngine.Object obj)
    {
        if (obj == null || IsTransientEditorObject(obj))
            return false;

        // Preserve accumulated samples when changing SSPT's own settings, such as Maximum Samples or Progress Bar.
        if (obj is ScreenSpacePathTracing || obj is ScreenSpacePathTracingAccumulation)
            return false;

        if (obj is GameObject go)
            return IsRenderAffectingGameObject(go);

        return obj is Material
            || obj is Texture
            || obj is Shader
            || obj is Mesh
            || obj is Renderer
            || obj is LODGroup
            || obj is MeshFilter
            || obj is Transform
            || obj is Light
            || obj is ReflectionProbe
        #if ENABLE_TERRAIN_MODULE
            || obj is Terrain
            || obj is TerrainData
        #endif
            || obj is LightingSettings
            || obj is RenderSettings
            || obj is LightmapSettings
            || obj is Volume
            || obj is VolumeProfile
            || obj is VolumeComponent;
    }

    static UnityEditor.UndoPropertyModification[] OnPostprocessModifications(UnityEditor.UndoPropertyModification[] modifications)
    {
        if (modifications != null)
        {
            for (int i = 0; i < modifications.Length; i++)
            {
                var mod = modifications[i];
                var target = mod.currentValue != null ? mod.currentValue.target : mod.previousValue?.target;
                if (IsRenderAffectingTarget(target))
                {
                    s_SceneEditVersion++;
                    break;
                }
            }
        }

        return modifications;
    }

#if UNITY_6000_3_OR_NEWER
    static UnityEngine.Object ResolveChangedObject(EntityId id) => UnityEditor.EditorUtility.EntityIdToObject(id);
#else
    static UnityEngine.Object ResolveChangedObject(int id) => UnityEditor.EditorUtility.InstanceIDToObject(id);
#endif

    static void OnObjectChangesPublished(ref UnityEditor.ObjectChangeEventStream stream)
    {
        for (int i = 0; i < stream.length; i++)
        {
            bool changed = false;
            switch (stream.GetEventType(i))
            {
                case UnityEditor.ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                {
                    stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var data);
                    if (data.scene.IsValid())
                    {
                    #if UNITY_6000_4_OR_NEWER
                        var obj = ResolveChangedObject(data.entityId);
                    #else
                        var obj = ResolveChangedObject(data.instanceId);
                    #endif
                        if (IsRenderAffectingTarget(obj))
                            changed = true;
                    }
                    break;
                }
                case UnityEditor.ObjectChangeKind.ChangeAssetObjectProperties:
                {
                    stream.GetChangeAssetObjectPropertiesEvent(i, out var data);
                #if UNITY_6000_4_OR_NEWER
                    var obj = ResolveChangedObject(data.entityId);
                #else
                    var obj = ResolveChangedObject(data.instanceId);
                #endif
                    if (IsRenderAffectingTarget(obj))
                        changed = true;
                    break;
                }
                case UnityEditor.ObjectChangeKind.CreateGameObjectHierarchy:
                {
                    stream.GetCreateGameObjectHierarchyEvent(i, out var data);
                    if (data.scene.IsValid())
                    {
                    #if UNITY_6000_4_OR_NEWER
                        var obj = ResolveChangedObject(data.entityId);
                    #else
                        var obj = ResolveChangedObject(data.instanceId);
                    #endif
                        if (IsRenderAffectingTarget(obj))
                            changed = true;
                    }
                    break;
                }
                case UnityEditor.ObjectChangeKind.DestroyGameObjectHierarchy:
                {
                    stream.GetDestroyGameObjectHierarchyEvent(i, out var data);
                    if (data.scene.IsValid())
                        changed = true;
                    break;
                }
                case UnityEditor.ObjectChangeKind.ChangeGameObjectStructure:
                {
                    stream.GetChangeGameObjectStructureEvent(i, out var data);
                    if (data.scene.IsValid())
                    {
                    #if UNITY_6000_4_OR_NEWER
                        var obj = ResolveChangedObject(data.entityId);
                    #else
                        var obj = ResolveChangedObject(data.instanceId);
                    #endif
                        if (obj == null || !IsTransientEditorObject(obj))
                            changed = true;
                    }
                    break;
                }
                case UnityEditor.ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                {
                    stream.GetChangeGameObjectStructureHierarchyEvent(i, out var data);
                    if (data.scene.IsValid())
                    {
                    #if UNITY_6000_4_OR_NEWER
                        var obj = ResolveChangedObject(data.entityId);
                    #else
                        var obj = ResolveChangedObject(data.instanceId);
                    #endif
                        if (obj == null || !IsTransientEditorObject(obj))
                            changed = true;
                    }
                    break;
                }
                case UnityEditor.ObjectChangeKind.ChangeGameObjectParent:
                {
                    stream.GetChangeGameObjectParentEvent(i, out var data);
                    if (data.newScene.IsValid() || data.previousScene.IsValid())
                    {
                    #if UNITY_6000_4_OR_NEWER
                        var obj = ResolveChangedObject(data.entityId);
                    #else
                        var obj = ResolveChangedObject(data.instanceId);
                    #endif
                        if (IsRenderAffectingTarget(obj))
                            changed = true;
                    }
                    break;
                }
                case UnityEditor.ObjectChangeKind.UpdatePrefabInstances:
                {
                    stream.GetUpdatePrefabInstancesEvent(i, out var data);
                    if (data.scene.IsValid())
                        changed = true;
                    break;
                }
                case UnityEditor.ObjectChangeKind.ChangeScene:
                {
                    stream.GetChangeSceneEvent(i, out var data);
                    if (data.scene.IsValid())
                        changed = true;
                    break;
                }
            }

            if (changed)
            {
                s_SceneEditVersion++;
                break;
            }
        }
    }
#endif

    static bool IsReflectionProbeRotationEnabled()
    {
    #if UNITY_6000_3_OR_NEWER
        return !GraphicsSettings.TryGetRenderPipelineSettings<URPReflectionProbeSettings>(out var settings) || settings.UseReflectionProbeRotation;
    #else
        return false;
    #endif
    }

    public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
    {
        // Skip preview cameras.
        var camType = renderingData.cameraData.camera.cameraType;
        if (camType == CameraType.Preview) return;

        if (camType == CameraType.Reflection && reflectionProbes == ReflectionProbeMode.Off) return;

        // Do not add render passes if any error occurs.
        if (isEmptyShaderLogPrinted || isMRTLogPrinted || m_PathTracingMaterial == null)
            return;

        bool tileOnly = IsTileOnlyModeEnabled(renderer);
    #if UNITY_EDITOR
        if (camType != CameraType.Reflection)
            EditorState.TileOnlyMode = tileOnly;
    #endif

        var stack = VolumeManager.instance.stack;
        ScreenSpacePathTracing ssptVolume = stack.GetComponent<ScreenSpacePathTracing>();

        if (tileOnly)
        {
            TickBvhOnce(false, ssptVolume != null ? ssptVolume.layerMask.value.value : -1, camType);
            return;
        }

        // Currently MSAA is not supported, because we sample the camera depth buffer without resolving AA.
        if (renderingData.cameraData.cameraTargetDescriptor.msaaSamples != 1)
        {
            if (!isMSAALogPrinted) { Debug.LogError("Screen Space Path Tracing: Camera with MSAA enabled is not currently supported."); isMSAALogPrinted = true; }
            return;
        }
        else
            isMSAALogPrinted = false;

        bool isActive = ssptVolume != null && ssptVolume.IsActive();

        if (ssptVolume != null)
        {
            // Thickness Mode (Back-face Depth or Normals Rendering)
            bool automaticThickness = ssptVolume.thicknessMode.value == ScreenSpacePathTracing.ThicknessMode.Automatic;
            m_BackfaceDepthPass.m_AccurateThickness = !automaticThickness
                ? AccurateThickness.None
                : (refraction ? AccurateThickness.DepthNormals : AccurateThickness.DepthOnly);

            m_AccumulationPass.m_SpatialDenoise = (SpatialDenoise)ssptVolume.spatialDenoise.value;
        }

        if (!isActive || !this.isActive)
            return;

        UpdateAmbientSH(m_PathTracingMaterial);

        m_PathTracingMaterial.SetFloat(_MaxSteps, ssptVolume.maximumSteps.value);
        m_PathTracingMaterial.SetFloat(_StepSize, ssptVolume.stepSize.value);
        m_PathTracingMaterial.SetFloat(_MaxBounce, ssptVolume.maximumDepth.value);
        m_PathTracingMaterial.SetFloat(_RayCount, ssptVolume.samplesPerPixel.value);
        m_PathTracingMaterial.SetFloat(_TemporalIntensity, Mathf.Lerp(0.8f, 0.97f, ssptVolume.accumFactor.value * 2.0f - 1.0f));
        m_PathTracingMaterial.SetFloat(_MaxBrightness, ssptVolume.maximumIntensity.value);

        m_AccumulationPass.maximumSample = Mathf.Clamp(ssptVolume.maximumSamples.value, 4, AccumulationPass.k_MaxTotalSamples);

        bool useBlueNoise = ssptVolume.noiseMethod.value == ScreenSpacePathTracing.NoiseType.BlueNoise;
        if (!useBlueNoise)
        {
            m_PathTracingMaterial.EnableKeyword("_METHOD_HASHED_RANDOM");
            m_PathTracingMaterial.DisableKeyword("_METHOD_BLUE_NOISE");
        }
        else
        {
            m_PathTracingMaterial.EnableKeyword("_METHOD_BLUE_NOISE");
            m_PathTracingMaterial.DisableKeyword("_METHOD_HASHED_RANDOM");
        }

        var universalRenderer = renderingData.cameraData.renderer as UniversalRenderer;
        var renderingMode = GetActualRenderingMode(universalRenderer);
        bool clusteredPath = IsClusteredRenderingMode(renderingMode);
        bool probeAtlasActive = HasProbeAtlasSupport(renderingMode);
        if (clusteredPath)
        {
            if (probeAtlasActive)
                m_PathTracingMaterial.EnableKeyword("_FP_REFL_PROBE_ATLAS");
            else
                m_PathTracingMaterial.DisableKeyword("_FP_REFL_PROBE_ATLAS");
            m_PathTracingMaterial.EnableKeyword("_CLUSTER_LIGHT_LOOP");
        }
        else
        {
            m_PathTracingMaterial.DisableKeyword("_FP_REFL_PROBE_ATLAS");
            m_PathTracingMaterial.DisableKeyword("_CLUSTER_LIGHT_LOOP");
        }

        // Update accumulation mode each frame since we support runtime changing of these properties.
        m_AccumulationPass.m_Accumulation = (Accumulation)ssptVolume.denoiser.value;

        bool isProbeCamera = renderingData.cameraData.camera.cameraType == CameraType.Reflection;
        m_PathTracingMaterial.SetFloat(_IsProbeCamera, isProbeCamera ? 1.0f : 0.0f);
        float reflectionProbeRotation = IsReflectionProbeRotationEnabled() ? 1.0f : 0.0f;
        m_PathTracingMaterial.SetFloat(_ReflectionProbeRotation, reflectionProbeRotation);

    #if UNITY_EDITOR
        // Motion Vectors of URP SceneView don't get updated each frame when not entering play mode.
        // Fall back to multi-frame offline accumulation when SceneView is not in play mode.
        bool isPlayMode = UnityEditor.EditorApplication.isPlaying;
        if (renderingData.cameraData.camera.cameraType == CameraType.SceneView && !isPlayMode && ((Accumulation)ssptVolume.denoiser.value == Accumulation.PerObject || (Accumulation)ssptVolume.denoiser.value == Accumulation.PerObjectBlur))
            m_AccumulationPass.m_Accumulation = Accumulation.Camera;
    #endif

        bool useTemporalAccum = !isProbeCamera &&
                                (m_AccumulationPass.m_Accumulation == Accumulation.PerObject || m_AccumulationPass.m_Accumulation == Accumulation.PerObjectBlur);
        if (useTemporalAccum)
            m_PathTracingMaterial.EnableKeyword("_TEMPORAL_ACCUMULATION");
        else
            m_PathTracingMaterial.DisableKeyword("_TEMPORAL_ACCUMULATION");

        // Enqueue the back-face pass before path tracing so its Render Graph local targets are recorded and available to bind.
        if (m_BackfaceDepthPass != null && m_BackfaceDepthPass.m_AccurateThickness != AccurateThickness.None)
        {
            renderer.EnqueuePass(m_BackfaceDepthPass);
            m_PathTracingMaterial.EnableKeyword("_BACKFACE_TEXTURES");
            if (m_BackfaceDepthPass.m_AccurateThickness == AccurateThickness.DepthOnly)
                m_PathTracingMaterial.SetFloat(_BackDepthEnabled, 1.0f); // DepthOnly
            else
                m_PathTracingMaterial.SetFloat(_BackDepthEnabled, 2.0f); // DepthNormals
        }
        else
        {
            m_PathTracingMaterial.DisableKeyword("_BACKFACE_TEXTURES");
            m_PathTracingMaterial.SetFloat(_BackDepthEnabled, 0.0f);
        }

        var availability = GetRayTracingAvailability(renderingMode);
        bool useBvhBackend = availability == RayTracingAvailability.Available;
        bool needBvh = useBvhBackend && ssptVolume.rayTracing.value && ssptVolume.layerMask.value.value != 0;

        // Sync the BVH and evaluate accumulation invalidation before skipping passes.
        // Deferring resets to "AccumulationPass" would lag by one frame and blit stale history.
    #if UNITY_EDITOR
        if (!isProbeCamera)
            EditorState.Availability = availability;
    #endif

        TickBvhOnce(needBvh, ssptVolume.layerMask.value.value, camType);

        var cam = renderingData.cameraData.camera;
        bool supportsAccumulation = cam.cameraType != CameraType.Reflection
                                    && m_AccumulationPass.m_Accumulation != Accumulation.None;

        PathTracingAccumulationHistory accumulationHistory = null;
        if (supportsAccumulation)
        {
            var targetDesc = renderingData.cameraData.cameraTargetDescriptor;
            accumulationHistory = ResolveHistoryForFrame(cam, renderingData.cameraData.historyManager, targetDesc.width, targetDesc.height);

            if (accumulationHistory != null)
            {
                Matrix4x4 camWorld = cam.cameraToWorldMatrix;
                Matrix4x4 camProj = cam.nonJitteredProjectionMatrix;

                bool cameraChanged = !accumulationHistory.hasPrevMatrices
                                     || accumulationHistory.prevCamWorldMatrix != camWorld
                                     || accumulationHistory.prevCamHClipMatrix != camProj;

                accumulationHistory.prevCamWorldMatrix = camWorld;
                accumulationHistory.prevCamHClipMatrix = camProj;
                accumulationHistory.hasPrevMatrices = true;

                if (cameraChanged)
                {
                    accumulationHistory.sample = 0;
                    accumulationHistory.isHistoryValid = false;
                }

                if (ssptVolume != null)
                {
                    int configHash = ComputeConfigHash(ssptVolume);
                    if (accumulationHistory.hasPrevConfigHash && configHash != accumulationHistory.prevConfigHash)
                    {
                        accumulationHistory.sample = 0;
                        accumulationHistory.isHistoryValid = false;
                    }
                    accumulationHistory.prevConfigHash = configHash;
                    accumulationHistory.hasPrevConfigHash = true;
                }

                // Invalidate accumulation when scene geometry or materials change.
                if (PathTracingBVH.Ready && PathTracingBVH.SceneVersion != accumulationHistory.prevBvhSceneVersion)
                {
                    accumulationHistory.prevBvhSceneVersion = PathTracingBVH.SceneVersion;
                    accumulationHistory.sample = 0;
                    accumulationHistory.isHistoryValid = false;
                }

            #if UNITY_EDITOR
                bool frameDebuggerActive = FrameDebugger.enabled;
                if (s_WasFrameDebuggerEnabled && !frameDebuggerActive)
                    s_SceneEditVersion++;
                s_WasFrameDebuggerEnabled = frameDebuggerActive;

                bool editorDirty = false;

                if (s_SceneEditVersion != accumulationHistory.prevSceneEditVersion)
                {
                    accumulationHistory.prevSceneEditVersion = s_SceneEditVersion;
                    editorDirty = true;
                }

                if (s_DragResetCameraId == cam.GetEntityId())
                {
                    s_DragResetCameraId = default;
                    editorDirty = true;
                }

                // Frame Debugger toggling releases history textures without changing descriptors.
                // Allocate() handles reallocation and sample reset via null-checks.

                if (editorDirty)
                {
                    accumulationHistory.sample = 0;
                    accumulationHistory.isHistoryValid = false;
                }
            #endif
            }
        }

        // If GBuffer exists, URP is in Deferred path. (Actual rendering mode can be different from settings, such as URP forces Forward on OpenGL)
        bool isUsingDeferred = gBufferFieldInfo.GetValue(renderer) != null;
        // OpenGL won't use deferred path.
        isUsingDeferred &= (SystemInfo.graphicsDeviceType != GraphicsDeviceType.OpenGLES3) & (SystemInfo.graphicsDeviceType != GraphicsDeviceType.OpenGLCore);  // GLES 2 is deprecated.
        bool accurateGbufferNormals = isUsingDeferred && accurateGbufferNormalsPropertyInfo != null && (bool)accurateGbufferNormalsPropertyInfo.GetValue(renderer);
        if (m_BackfaceDepthPass != null)
            m_BackfaceDepthPass.m_AccurateGbufferNormals = accurateGbufferNormals;

        // Stop path tracing after reaching the maximum number of offline accumulation samples
        // Note: keep the pass alive while the Frame Debugger is open for easier debugging
        bool frameDebuggerInspecting = false;
#if UNITY_EDITOR
        frameDebuggerInspecting = FrameDebugger.enabled;
    #endif
        GraphicsFormat historyFormat = accumulationHistory != null && accumulationHistory.Color != null && accumulationHistory.Color.rt != null
            ? accumulationHistory.Color.rt.graphicsFormat
            : renderingData.cameraData.cameraTargetDescriptor.graphicsFormat;
        int effectiveMaxSample = AccumulationPass.GetEffectiveMaxSample(m_AccumulationPass.maximumSample, historyFormat);
        bool accumulationComplete = accumulationHistory != null && accumulationHistory.sample >= effectiveMaxSample;
        if (frameDebuggerInspecting || !(m_AccumulationPass.m_Accumulation == Accumulation.Camera && accumulationComplete))
        {
            if (m_PathTracingPass != null)
            {
                var cameraType = renderingData.cameraData.camera.cameraType;

                // UnifiedRT fallback requires:
                //   - Compute Shader Backend
                //   - Ray Tracing Checked
                //   - Forward+ or Deferred+
                //   - Reflection Probes Atlas
                //   - BVH is not empty
                // Else, switch to Pixel Shader Backend
                bool bvhActive = needBvh && PathTracingBVH.Ready && PathTracingBVH.InstanceCount > 0;
                var effectiveBackend = bvhActive ? RenderingBackend.ComputeShader : RenderingBackend.PixelShader;
                bool probeBvhAvailable = bvhActive;
                bool computeAllowed = cameraType == CameraType.Game || cameraType == CameraType.SceneView
                                      || (cameraType == CameraType.Reflection
                                          && reflectionProbes == ReflectionProbeMode.Auto
                                          && probeBvhAvailable);

                m_PathTracingPass.m_Backend = computeAllowed ? effectiveBackend : RenderingBackend.PixelShader;
                m_PathTracingPass.m_EnableRayTracing = ssptVolume.rayTracing.value;
                m_PathTracingPass.ComputeShader = m_PathTracingShaderCS;
                m_PathTracingPass.m_ForwardGBufferPass = m_ForwardGBufferPass;
                m_PathTracingPass.m_BackfaceDepthPass = m_BackfaceDepthPass;
                m_PathTracingPass.m_NeedsEmissionCopy = (Accumulation)ssptVolume.denoiser.value != Accumulation.None;
                m_PathTracingPass.m_UseBlueNoise = useBlueNoise;
                m_PathTracingPass.m_UseTemporalAccumulation = useTemporalAccum;
                m_PathTracingPass.m_IsProbeCamera = isProbeCamera;
                m_PathTracingPass.m_ReflectionProbeRotation = reflectionProbeRotation;
                m_PathTracingPass.m_OwenScrambledTexture = m_OwenScrambledTexture;
                m_PathTracingPass.m_ScramblingTileXSPP = m_ScramblingTileXSPP;
                m_PathTracingPass.m_RankingTileXSPP = m_RankingTileXSPP;
                m_PathTracingPass.m_MaxSteps = ssptVolume.maximumSteps.value;
                m_PathTracingPass.m_StepSize = ssptVolume.stepSize.value;
                m_PathTracingPass.m_MaxBounce = ssptVolume.maximumDepth.value;
                m_PathTracingPass.m_RayCount = ssptVolume.samplesPerPixel.value;
                m_PathTracingPass.m_TemporalIntensity = Mathf.Lerp(0.8f, 0.97f, ssptVolume.accumFactor.value * 2.0f - 1.0f);
                m_PathTracingPass.m_MaxBrightness = ssptVolume.maximumIntensity.value;

                m_PathTracingPass.m_TransparentGBufferPass = m_TransparentGBufferPass;
                m_PathTracingPass.m_SupportRefraction = refraction;

                if (refraction)
                {
                    m_PathTracingMaterial.EnableKeyword("_SUPPORT_REFRACTION");
                    m_TransparentGBufferPass.m_AccurateGbufferNormals = accurateGbufferNormals;
                    renderer.EnqueuePass(m_TransparentGBufferPass);
                }
                else
                {
                    m_PathTracingMaterial.DisableKeyword("_SUPPORT_REFRACTION");
                }

                m_PathTracingPass.ConfigureInput(ScriptableRenderPassInput.Depth);
                renderer.EnqueuePass(m_PathTracingPass);
            }
        }

        // No need to accumulate when rendering reflection probes.
        bool shouldAccumulate = ((Accumulation)ssptVolume.denoiser.value == Accumulation.Camera) ? (renderingData.cameraData.camera.cameraType != CameraType.Reflection) : (renderingData.cameraData.camera.cameraType != CameraType.Reflection && renderingData.cameraData.camera.cameraType != CameraType.Preview);
        if (shouldAccumulate)
        {
            // Update progress bar toggle each frame since we support runtime changing of these properties.
            m_AccumulationPass.m_ProgressBar = progressBar;
            // [Solution 1]
            // There seems to be a bug related to CopyDepthPass
            // the "After Transparent" option behaves the same as "After Opaque", 
            // and "CopyDepthMode" returns the correct value ("After Transparent") only once, then "After Opaque" every time.
            /*
            FieldInfo copyDepthModeFieldInfo = typeof(UniversalRenderer).GetField("m_CopyDepthMode", BindingFlags.NonPublic | BindingFlags.Instance);
            var copyDepthMode = (CopyDepthMode)copyDepthModeFieldInfo.GetValue(universalRenderer);
            RenderPassEvent accumulationPassEvent = (copyDepthMode != CopyDepthMode.AfterTransparent) ? RenderPassEvent.BeforeRenderingTransparents : RenderPassEvent.AfterRenderingPostProcessing - 1;
            */

            // [Solution 2]
            // Change back to solution 1 when the bug is fixed.
            var motionVectorPass = universalRenderer != null && motionVectorPassFieldInfo != null
                ? motionVectorPassFieldInfo.GetValue(universalRenderer) as ScriptableRenderPass
                : null;
            if (motionVectorPass != null)
            {
                RenderPassEvent renderPassEvent = motionVectorPass.renderPassEvent;
                m_AccumulationPass.renderPassEvent = (renderPassEvent < RenderPassEvent.AfterRenderingTransparents) ? RenderPassEvent.BeforeRenderingTransparents : RenderPassEvent.AfterRenderingPostProcessing - 1;
            }
            else
                m_AccumulationPass.renderPassEvent = RenderPassEvent.AfterRenderingPostProcessing - 1;

        // No need to accumulate when rendering reflection probes, and all 6 cubemap faces share one "PathTracingAccumulationHistory".
        if (accumulationHistory != null && renderingData.cameraData.camera.cameraType != CameraType.Reflection && m_AccumulationPass.m_Accumulation != Accumulation.None)
        {
            if (m_AccumulationPass.m_Accumulation == Accumulation.PerObject || m_AccumulationPass.m_Accumulation == Accumulation.PerObjectBlur)
                m_AccumulationPass.ConfigureInput(ScriptableRenderPassInput.Motion);
            else
                m_AccumulationPass.ConfigureInput(ScriptableRenderPassInput.None);

        #if UNITY_EDITOR
            // Disable real-time accumulation when motion vectors are not updated (playing & paused) in editor
            if (!(UnityEditor.EditorApplication.isPlaying && UnityEditor.EditorApplication.isPaused && (m_AccumulationPass.m_Accumulation == Accumulation.PerObject || m_AccumulationPass.m_Accumulation == Accumulation.PerObjectBlur)))
                renderer.EnqueuePass(m_AccumulationPass);
        #else
            renderer.EnqueuePass(m_AccumulationPass);
        #endif
        }
        }

        // Render Forward GBuffer pass if the current device supports MRT.
        if (!isUsingDeferred)
        {
            if (SystemInfo.supportedRenderTargetCount >= 3) { renderer.EnqueuePass(m_ForwardGBufferPass); isMRTLogPrinted = false; }
            else { Debug.LogError("Screen Space Path Tracing: The current device does not support rendering to multiple render targets."); isMRTLogPrinted = true; }
        }

    }

#if UNITY_7000_0_OR_NEWER
    [NoAutoStaticsCleanup]
#endif
    public class PathTracingPass : ScriptableRenderPass
    {
        const string m_ProfilerTag = "Screen Space Path Tracing";

        public Material m_PathTracingMaterial;
        internal Func<Camera, UniversalCameraHistory, PathTracingAccumulationHistory> m_HistoryResolver;
        ComputeShader m_ComputeShader;
        int m_KernelIndex;

        public ComputeShader ComputeShader
        {
            get => m_ComputeShader;
            set
            {
                bool needsRefresh = m_ComputeShader != value
                                    || (value != null && (!m_KeywordHashedRandom.isValid || !m_KeywordBlueNoise.isValid));
                if (!needsRefresh) return;
                m_ComputeShader = value;
                m_KernelIndex = 0;
                if (value == null) return;

                m_KernelIndex = value.FindKernel("ScreenSpacePathTracing");
                m_KeywordBackfaceTextures = new LocalKeyword(value, "_BACKFACE_TEXTURES");
                m_KeywordSupportRefraction = new LocalKeyword(value, "_SUPPORT_REFRACTION");
                m_KeywordHashedRandom = new LocalKeyword(value, "_METHOD_HASHED_RANDOM");
                m_KeywordBlueNoise = new LocalKeyword(value, "_METHOD_BLUE_NOISE");
                m_KeywordTemporalAccumulation = new LocalKeyword(value, "_TEMPORAL_ACCUMULATION");
            }
        }

        public RenderingBackend m_Backend = RenderingBackend.PixelShader;

        public ForwardGBufferPass m_ForwardGBufferPass;
        public BackfaceDepthPass m_BackfaceDepthPass;

        public bool m_NeedsEmissionCopy;

        public bool m_EnableRayTracing = true;
        public TransparentGBufferPass m_TransparentGBufferPass;

        public bool m_SupportRefraction;
        public bool m_UseBlueNoise;
        public bool m_UseTemporalAccumulation;
        public bool m_IsProbeCamera;
        public float m_ReflectionProbeRotation;

        public Texture2D m_OwenScrambledTexture;
        public Texture2D m_ScramblingTileXSPP;
        public Texture2D m_RankingTileXSPP;

        public float m_MaxSteps;
        public float m_StepSize;
        public float m_MaxBounce;
        public float m_RayCount;
        public float m_TemporalIntensity;
        public float m_MaxBrightness;

        // Per-camera accumulation textures
        readonly Dictionary<EntityId, RTHandle> m_PerCameraOutputs = new Dictionary<EntityId, RTHandle>();

        static bool s_BindFailedLogged;

        LocalKeyword m_KeywordBackfaceTextures;
        LocalKeyword m_KeywordSupportRefraction;
        LocalKeyword m_KeywordHashedRandom;
        LocalKeyword m_KeywordBlueNoise;
        LocalKeyword m_KeywordTemporalAccumulation;

        private struct ResolvedProbe
        {
            public bool valid;
            public Texture texture;
            public Vector4 hdrDecodeValues;
            public Vector3 boxMin;
            public Vector3 boxMax;
            public Vector4 probePosition; // xyz = center, w = 1 when boxProjection is enabled
            public Vector4 rotation;      // inverse probe rotation quaternion (identity when disabled)
        }

        // Time
        private int frameCount = 0;

        public PathTracingPass(Material material)
        {
            m_PathTracingMaterial = material;
        }

        #region Render Graph Pass
        private class PassData
        {
            internal Material pathTracingMaterial;

            internal TextureHandle cameraColorTargetHandle;
            internal TextureHandle cameraDepthTargetHandle;
            internal TextureHandle emissionHandle;

            // GBuffers created by URP
            internal bool localGBuffers;
            internal TextureHandle gBuffer0Handle;
            internal TextureHandle gBuffer1Handle;
            internal TextureHandle gBuffer2Handle;

            // Compute backend
            internal RenderingBackend renderingBackend;
            internal bool enableRayTracing;
            internal bool supportRefraction;
            internal TextureHandle transparentGBuffer0;
            internal TextureHandle transparentGBuffer1;
            internal TextureHandle transparentGBuffer2;
            internal ResolvedProbe reflectionProbe;
            internal float reflectionProbeRotation;
            internal EntityId cameraId;
            internal ComputeShader computeShader;
            internal int kernelIndex;
            internal TextureHandle computeOutputHandle;
            internal int width;
            internal int height;
            internal Vector4 blitTexelSize;
            internal int frameIndex;
            internal TextureHandle cameraDepthCopyHandle;

            internal TextureHandle computeSourceHandle;
            internal bool needsEmissionCopy;

            // Volume and sampler state
            internal bool isProbeCamera;
            internal bool useBlueNoise;
            internal Texture2D owenScrambledTexture;
            internal Texture2D scramblingTileXSPP;
            internal Texture2D rankingTileXSPP;
            internal bool useTemporalAccumulation;
            internal TextureHandle sampleHistoryHandle;
            internal float maxSteps;
            internal float stepSize;
            internal float maxBounce;
            internal float rayCount;
            internal float temporalIntensity;
            internal float maxBrightness;

            // Back-face depth / normals (_BACKFACE_TEXTURES)
            internal TextureHandle backDepthHandle;
            internal TextureHandle backNormalsHandle;
            internal bool backfaceEnabled;
            internal float backDepthEnabled;

            internal LocalKeyword keywordBackfaceTextures;
            internal LocalKeyword keywordSupportRefraction;
            internal LocalKeyword keywordHashedRandom;
            internal LocalKeyword keywordBlueNoise;
            internal LocalKeyword keywordTemporalAccumulation;
        }

        static void BindMaterialDepthAndGBuffers(PassData data)
        {
            if (data.cameraDepthCopyHandle.IsValid())
                data.pathTracingMaterial.SetTexture(_CameraDepthTexture, data.cameraDepthCopyHandle);
            else if (data.cameraDepthTargetHandle.IsValid())
                data.pathTracingMaterial.SetTexture(_CameraDepthTexture, data.cameraDepthTargetHandle);

            if (data.gBuffer0Handle.IsValid())
            {
                data.pathTracingMaterial.SetTexture(_GBuffer0, data.gBuffer0Handle);
                data.pathTracingMaterial.SetTexture(_GBuffer1, data.gBuffer1Handle);
                data.pathTracingMaterial.SetTexture(_GBuffer2, data.gBuffer2Handle);
            }
            else
            {
                data.pathTracingMaterial.SetTexture(_GBuffer0, null);
                data.pathTracingMaterial.SetTexture(_GBuffer1, null);
                data.pathTracingMaterial.SetTexture(_GBuffer2, null);
            }
        }

        static void ExecutePass(PassData data, UnsafeGraphContext context)
        {
            CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);

            BindMaterialDepthAndGBuffers(data);

            if (data.computeOutputHandle.IsValid())
            {
                if (data.renderingBackend == RenderingBackend.ComputeShader && data.computeShader != null)
                {
                    ExecuteCompute(data, cmd);
                    return;
                }
            }

            UpdateReflectionProbe(data.pathTracingMaterial, data.reflectionProbe);
            data.pathTracingMaterial.SetTexture(_CameraDepthAttachment, data.cameraDepthTargetHandle);
            data.pathTracingMaterial.SetTexture(_PathTracingEmissionTexture, data.emissionHandle);

            Blitter.BlitCameraTexture(cmd, data.cameraColorTargetHandle, data.emissionHandle, RenderBufferLoadAction.DontCare, RenderBufferStoreAction.Store, data.pathTracingMaterial, pass: 8);
            Blitter.BlitCameraTexture(cmd, data.emissionHandle, data.cameraColorTargetHandle, RenderBufferLoadAction.DontCare, RenderBufferStoreAction.Store, data.pathTracingMaterial, pass: 0);
        }

        static void ExecuteCompute(PassData data, CommandBuffer cmd)
        {
            if (data.needsEmissionCopy)
                Blitter.BlitCameraTexture(cmd, data.cameraColorTargetHandle, data.emissionHandle, RenderBufferLoadAction.DontCare, RenderBufferStoreAction.Store, data.pathTracingMaterial, pass: 8);

            var cs = data.computeShader;
            int kernel = data.kernelIndex;

            if (data.keywordBackfaceTextures.isValid)
                cmd.SetKeyword(cs, data.keywordBackfaceTextures, data.backfaceEnabled);
            if (data.keywordSupportRefraction.isValid)
                cmd.SetKeyword(cs, data.keywordSupportRefraction, data.supportRefraction);
            if (data.keywordHashedRandom.isValid)
                cmd.SetKeyword(cs, data.keywordHashedRandom, !data.useBlueNoise);
            if (data.keywordBlueNoise.isValid)
                cmd.SetKeyword(cs, data.keywordBlueNoise, data.useBlueNoise);
            if (data.keywordTemporalAccumulation.isValid)
                cmd.SetKeyword(cs, data.keywordTemporalAccumulation, data.useTemporalAccumulation);

            cmd.SetComputeIntParam(cs, _RenderWidth, data.width);
            cmd.SetComputeIntParam(cs, _RenderHeight, data.height);
            cmd.SetComputeVectorParam(cs, _BlitTexture_TexelSize, data.blitTexelSize);
            cmd.SetComputeIntParam(cs, _FrameIndex, data.frameIndex);

            cmd.SetComputeFloatParam(cs, _MaxSteps, data.maxSteps);
            cmd.SetComputeFloatParam(cs, _StepSize, data.stepSize);
            cmd.SetComputeFloatParam(cs, _MaxBounce, data.maxBounce);
            cmd.SetComputeFloatParam(cs, _RayCount, data.rayCount);
            cmd.SetComputeFloatParam(cs, _TemporalIntensity, data.temporalIntensity);
            cmd.SetComputeFloatParam(cs, _MaxBrightness, data.maxBrightness);
            cmd.SetComputeFloatParam(cs, _IsProbeCamera, data.isProbeCamera ? 1f : 0f);
            cmd.SetComputeFloatParam(cs, _BackDepthEnabled, data.backDepthEnabled);
            cmd.SetComputeFloatParam(cs, _RayTracing, data.enableRayTracing ? 1f : 0f);

            var depthSource = data.cameraDepthTargetHandle.IsValid()
                ? data.cameraDepthTargetHandle
                : (data.cameraDepthCopyHandle.IsValid()
                    ? data.cameraDepthCopyHandle
                    : data.computeSourceHandle);
            cmd.SetComputeTextureParam(cs, kernel, _CameraDepthAttachment, depthSource);
            cmd.SetComputeTextureParam(cs, kernel, _CameraDepthTexture,
                data.cameraDepthCopyHandle.IsValid() ? data.cameraDepthCopyHandle : depthSource);

            cmd.SetComputeTextureParam(cs, kernel, _CameraBackDepthTexture,
                data.backDepthHandle.IsValid() ? data.backDepthHandle : data.computeSourceHandle);
            cmd.SetComputeTextureParam(cs, kernel, _CameraBackNormalsTexture,
                data.backNormalsHandle.IsValid() ? data.backNormalsHandle : data.computeSourceHandle);

            TextureHandle rgba0 = data.supportRefraction ? data.transparentGBuffer0 : data.computeSourceHandle;
            TextureHandle rgba1 = data.supportRefraction ? data.transparentGBuffer1 : data.computeSourceHandle;
            TextureHandle rgba2 = data.supportRefraction ? data.transparentGBuffer2 : data.computeSourceHandle;

            cmd.SetComputeTextureParam(cs, kernel, _TransparentGBuffer0, rgba0);
            cmd.SetComputeTextureParam(cs, kernel, _TransparentGBuffer1, rgba1);
            cmd.SetComputeTextureParam(cs, kernel, _TransparentGBuffer2, rgba2);
            cmd.SetComputeTextureParam(cs, kernel, _BlitTexture, data.computeSourceHandle);

            cmd.SetComputeTextureParam(cs, kernel, _GBuffer0, data.gBuffer0Handle.IsValid() ? data.gBuffer0Handle : data.computeSourceHandle);
            cmd.SetComputeTextureParam(cs, kernel, _GBuffer1, data.gBuffer1Handle.IsValid() ? data.gBuffer1Handle : data.computeSourceHandle);
            cmd.SetComputeTextureParam(cs, kernel, _GBuffer2, data.gBuffer2Handle.IsValid() ? data.gBuffer2Handle : data.computeSourceHandle);

            if (data.useBlueNoise)
            {
                cmd.SetComputeTextureParam(cs, kernel, _OwenScrambledTextureId,
                    data.owenScrambledTexture != null ? (Texture)data.owenScrambledTexture : Texture2D.blackTexture);
                cmd.SetComputeTextureParam(cs, kernel, _ScramblingTileXSPPId,
                    data.scramblingTileXSPP != null ? (Texture)data.scramblingTileXSPP : Texture2D.blackTexture);
                cmd.SetComputeTextureParam(cs, kernel, _RankingTileXSPPId,
                    data.rankingTileXSPP != null ? (Texture)data.rankingTileXSPP : Texture2D.blackTexture);
            }

            cmd.SetComputeTextureParam(cs, kernel, _PathTracingSampleTexture,
                data.useTemporalAccumulation && data.sampleHistoryHandle.IsValid() ? data.sampleHistoryHandle : data.computeSourceHandle);

            cmd.SetComputeFloatParam(cs, _ReflectionProbeRotation, data.reflectionProbeRotation);

            cmd.SetComputeTextureParam(cs, kernel, _OutputTexture, data.computeOutputHandle);

            PathTracingBVH.ApplyBackendKeywords(cmd, cs);
            PathTracingBVH.RecordBuild(cmd);

            bool dispatched = PathTracingBVH.Ready &&
                              PathTracingBVH.TryBind(cmd, cs, kernel, (uint)data.width, (uint)data.height, data.cameraId);

            if (dispatched)
            {
                cmd.DispatchCompute(cs, kernel, (data.width + 7) / 8, (data.height + 7) / 8, 1);
                Blitter.BlitCameraTexture(cmd, data.computeOutputHandle, data.cameraColorTargetHandle);
            }
            else if (!s_BindFailedLogged)
            {
                s_BindFailedLogged = true;
                Debug.LogWarning("SSPT: BVH not ready or bind failed (" + data.width + "x" + data.height +
                                 ", ready=" + PathTracingBVH.Ready +
                                 ", backend=" + PathTracingBVH.BackendDisplayName +
                                 ", instances=" + PathTracingBVH.InstanceCount +
                                 ", reason=" + (PathTracingBVH.FailureReason ?? "none") +
                                 "), skipping SSPT rendering.");
            }
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            UniversalCameraData historyCameraData = frameData.Get<UniversalCameraData>();
            PathTracingAccumulationHistory temporalHistory = m_UseTemporalAccumulation
                ? (m_HistoryResolver != null
                    ? m_HistoryResolver(historyCameraData.camera, historyCameraData.historyManager)
                    : historyCameraData.historyManager?.GetHistoryForWrite<PathTracingAccumulationHistory>())
                : null;

            using (var builder = renderGraph.AddUnsafePass<PassData>(m_ProfilerTag, out var passData))
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalRenderingData universalData = frameData.Get<UniversalRenderingData>();

                m_PathTracingMaterial.SetFloat(_FrameIndex, frameCount);
                frameCount += 33;
                frameCount %= 64000;

                RenderTextureDescriptor desc = cameraData.cameraTargetDescriptor;
                desc.depthBufferBits = 0;
                desc.stencilFormat = GraphicsFormat.None;
                desc.msaaSamples = 1;

                TextureHandle emissionHandle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, desc, name: "_PathTracingEmissionTexture", false, FilterMode.Point, TextureWrapMode.Clamp);
                builder.SetGlobalTextureAfterPass(emissionHandle, _PathTracingEmissionTexture);

                passData.pathTracingMaterial = m_PathTracingMaterial;

            #if UNITY_6000_1_OR_NEWER
                bool hasProbeAtlas = Shader.IsKeywordEnabled("_CLUSTER_LIGHT_LOOP") && Shader.IsKeywordEnabled("_REFLECTION_PROBE_ATLAS");
            #else
                bool hasProbeAtlas = Shader.IsKeywordEnabled("_FORWARD_PLUS");
            #endif
                passData.reflectionProbe = !hasProbeAtlas
                    ? GetClosestProbe(universalData.cullResults.visibleReflectionProbes, cameraData.camera.transform.position, m_ReflectionProbeRotation > 0.5f)
                    : default;

                passData.reflectionProbeRotation = m_ReflectionProbeRotation;

                passData.cameraColorTargetHandle = resourceData.activeColorTexture;
                passData.cameraDepthTargetHandle = resourceData.activeDepthTexture;
                passData.cameraDepthCopyHandle = resourceData.cameraDepthTexture;
                passData.emissionHandle = emissionHandle;

                passData.renderingBackend = m_Backend;
                passData.enableRayTracing = m_EnableRayTracing;
                passData.isProbeCamera = m_IsProbeCamera;
                passData.useBlueNoise = m_UseBlueNoise;
                passData.owenScrambledTexture = m_OwenScrambledTexture;
                passData.scramblingTileXSPP = m_ScramblingTileXSPP;
                passData.rankingTileXSPP = m_RankingTileXSPP;
                passData.maxSteps = m_MaxSteps;
                passData.stepSize = m_StepSize;
                passData.maxBounce = m_MaxBounce;
                passData.rayCount = m_RayCount;
                passData.temporalIntensity = m_TemporalIntensity;
                passData.maxBrightness = m_MaxBrightness;

                passData.cameraId = cameraData.camera.GetEntityId();

                bool computeReady = m_Backend == RenderingBackend.ComputeShader && m_ComputeShader != null;
                if (m_Backend == RenderingBackend.ComputeShader && !computeReady)
                    Debug.LogWarning("Screen Space Path Tracing: the Compute Rendering Backend is selected but no Compute Shader is assigned on the renderer feature, falling back to the Pixel Shader.");

                if (computeReady)
                {
                    passData.keywordBackfaceTextures = m_KeywordBackfaceTextures;
                    passData.keywordSupportRefraction = m_KeywordSupportRefraction;
                    passData.keywordHashedRandom = m_KeywordHashedRandom;
                    passData.keywordBlueNoise = m_KeywordBlueNoise;
                    passData.keywordTemporalAccumulation = m_KeywordTemporalAccumulation;

                    passData.computeShader = m_ComputeShader;
                    passData.kernelIndex = m_KernelIndex;
                    passData.needsEmissionCopy = true;
                    passData.computeSourceHandle = emissionHandle;

                    if (m_SupportRefraction && m_TransparentGBufferPass != null &&
                        m_TransparentGBufferPass.m_GraphTransparentGBuffer0.IsValid())
                    {
                        passData.supportRefraction = true;
                        passData.transparentGBuffer0 = m_TransparentGBufferPass.m_GraphTransparentGBuffer0;
                        passData.transparentGBuffer1 = m_TransparentGBufferPass.m_GraphTransparentGBuffer1;
                        passData.transparentGBuffer2 = m_TransparentGBufferPass.m_GraphTransparentGBuffer2;

                        builder.UseTexture(passData.transparentGBuffer0, AccessFlags.Read);
                        builder.UseTexture(passData.transparentGBuffer1, AccessFlags.Read);
                        builder.UseTexture(passData.transparentGBuffer2, AccessFlags.Read);
                    }

                    if (m_UseTemporalAccumulation && temporalHistory != null &&
                        temporalHistory.Sample != null && temporalHistory.Sample.rt != null)
                    {
                        passData.useTemporalAccumulation = true;
                        passData.sampleHistoryHandle = renderGraph.ImportTexture(temporalHistory.Sample);
                        builder.UseTexture(passData.sampleHistoryHandle, AccessFlags.Read);
                    }

                    var colorDescForOutput = renderGraph.GetTextureDesc(resourceData.activeColorTexture);
                    var outputDesc = cameraData.cameraTargetDescriptor;
                    outputDesc.width = colorDescForOutput.width;
                    outputDesc.height = colorDescForOutput.height;
                    outputDesc.depthBufferBits = 0;
                    outputDesc.msaaSamples = 1;
                    outputDesc.stencilFormat = GraphicsFormat.None;
                    outputDesc.graphicsFormat = SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormatUsage.LoadStore)
                        ? GraphicsFormat.R16G16B16A16_SFloat
                        : GraphicsFormat.R32G32B32A32_SFloat;
                    outputDesc.enableRandomWrite = true;

                    var camEntityId = cameraData.camera.GetEntityId();
                    var perCameraOutput = GetOrAllocateOutput(camEntityId, outputDesc);
                    m_PerCameraOutputs[camEntityId] = perCameraOutput;
                    var computeOutputHandle = renderGraph.ImportTexture(perCameraOutput);
                    builder.UseTexture(computeOutputHandle, AccessFlags.ReadWrite);

                    passData.computeOutputHandle = computeOutputHandle;
                    passData.width = outputDesc.width;
                    passData.height = outputDesc.height;
                    passData.blitTexelSize = new Vector4(1.0f / outputDesc.width, 1.0f / outputDesc.height, outputDesc.width, outputDesc.height);
                    passData.frameIndex = frameCount;

                    if (m_BackfaceDepthPass != null)
                    {
                        var thickness = m_BackfaceDepthPass.m_AccurateThickness;
                        passData.backfaceEnabled = thickness != AccurateThickness.None;
                        passData.backDepthEnabled = thickness == AccurateThickness.DepthNormals ? 2.0f
                                                  : (thickness == AccurateThickness.DepthOnly ? 1.0f : 0.0f);
                        if (m_BackfaceDepthPass.m_GraphBackDepth.IsValid())
                            passData.backDepthHandle = m_BackfaceDepthPass.m_GraphBackDepth;
                        if (m_BackfaceDepthPass.m_GraphBackNormals.IsValid())
                            passData.backNormalsHandle = m_BackfaceDepthPass.m_GraphBackNormals;
                    }
                }
                else
                {
                    passData.renderingBackend = RenderingBackend.PixelShader;
                }

                builder.UseTexture(passData.cameraColorTargetHandle, AccessFlags.ReadWrite);
                builder.UseTexture(passData.cameraDepthTargetHandle, AccessFlags.Read);
                if (passData.cameraDepthCopyHandle.IsValid())
                    builder.UseTexture(passData.cameraDepthCopyHandle, AccessFlags.Read);
                builder.UseTexture(passData.emissionHandle, AccessFlags.ReadWrite);

                if (passData.backDepthHandle.IsValid())
                    builder.UseTexture(passData.backDepthHandle, AccessFlags.Read);
                if (passData.backNormalsHandle.IsValid())
                    builder.UseTexture(passData.backNormalsHandle, AccessFlags.Read);

                passData.localGBuffers = resourceData.gBuffer[0].IsValid();

                if (passData.localGBuffers)
                {
                    passData.gBuffer0Handle = resourceData.gBuffer[0];
                    passData.gBuffer1Handle = resourceData.gBuffer[1];
                    passData.gBuffer2Handle = resourceData.gBuffer[2];

                    builder.UseTexture(passData.gBuffer0Handle, AccessFlags.Read);
                    builder.UseTexture(passData.gBuffer1Handle, AccessFlags.Read);
                    builder.UseTexture(passData.gBuffer2Handle, AccessFlags.Read);
                }
                else if (m_ForwardGBufferPass != null && m_ForwardGBufferPass.m_GraphGBuffer0.IsValid())
                {
                    passData.gBuffer0Handle = m_ForwardGBufferPass.m_GraphGBuffer0;
                    passData.gBuffer1Handle = m_ForwardGBufferPass.m_GraphGBuffer1;
                    passData.gBuffer2Handle = m_ForwardGBufferPass.m_GraphGBuffer2;

                    builder.UseTexture(passData.gBuffer0Handle, AccessFlags.Read);
                    builder.UseTexture(passData.gBuffer1Handle, AccessFlags.Read);
                    builder.UseTexture(passData.gBuffer2Handle, AccessFlags.Read);
                }

                builder.SetRenderFunc((PassData data, UnsafeGraphContext context) => ExecutePass(data, context));
            }
        }
        #endregion

        #region Shared
        readonly struct RTHandleRelease : IDisposable
        {
            readonly RTHandle m_Handle;
            public RTHandleRelease(RTHandle handle) { m_Handle = handle; }
            public void Dispose() { m_Handle?.Release(); }
        }

        RTHandle GetOrAllocateOutput(EntityId cameraId, in RenderTextureDescriptor desc)
        {
            if (m_PerCameraOutputs.TryGetValue(cameraId, out var existing) && existing != null && existing.rt != null)
            {
                var rt = existing.rt;
                if (rt.width == desc.width && rt.height == desc.height && rt.graphicsFormat == desc.graphicsFormat)
                    return existing;

                PathTracingDeferredRelease.Add(new RTHandleRelease(existing));
            }

            return RTHandles.Alloc(desc, FilterMode.Point, TextureWrapMode.Clamp, name: "_PathTracingComputeOutput");
        }

        public void Dispose()
        {
            foreach (var handle in m_PerCameraOutputs.Values)
            {
                if (handle != null)
                    PathTracingDeferredRelease.Add(new RTHandleRelease(handle));
            }
            m_PerCameraOutputs.Clear();
        }

        private static void UpdateReflectionProbe(Material material, ResolvedProbe probe)
        {
            if (material == null)
                return;

            if (probe.valid && probe.texture != null)
            {
                material.SetTexture(_SpecCube0, probe.texture);
                material.SetVector(_SpecCube0_HDR, probe.hdrDecodeValues);
                material.SetVector(_SpecCube0_BoxMin, probe.boxMin);
                material.SetVector(_SpecCube0_BoxMax, probe.boxMax);
                material.SetVector(_SpecCube0_ProbePosition, probe.probePosition);
                material.SetVector(_SpecCube0_Rotation, probe.rotation);
                material.SetFloat(_ProbeWeight, 0.0f);
                material.SetFloat(_ProbeSet, 1.0f);
            }
            else
            {
                material.SetVector(_SpecCube0_ProbePosition, Vector4.zero);
                material.SetVector(_SpecCube0_Rotation, new Vector4(0.0f, 0.0f, 0.0f, 1.0f));
                material.SetFloat(_ProbeSet, 0.0f);
            }
        }

        private static ResolvedProbe GetClosestProbe(NativeArray<VisibleReflectionProbe> visibleReflectionProbes, Vector3 cameraPosition, bool useProbeRotation)
        {
            ResolvedProbe closest = default;
            float closestDistance = float.MaxValue;
            int highestImportance = int.MinValue;
            float smallestBoundsSize = float.MaxValue;

            foreach (var visibleProbe in visibleReflectionProbes)
            {
                ReflectionProbe probe = visibleProbe.reflectionProbe;
                if (probe == null || !probe.enabled || probe.texture == null)
                    continue;

                Bounds probeBounds = visibleProbe.bounds;
                Quaternion invRot = Quaternion.Inverse(probe.transform.rotation);
                Vector3 evalCameraPos = useProbeRotation
                    ? invRot * (cameraPosition - probeBounds.center) + probeBounds.center
                    : cameraPosition;
                int probeImportance = probe.importance;
                float boundsSize = probeBounds.size.magnitude;

                if (probeBounds.Contains(evalCameraPos))
                {
                    float distance = Vector3.Distance(cameraPosition, visibleProbe.localToWorldMatrix.GetColumn(3));

                    bool isMoreImportant = probeImportance > highestImportance;
                    bool isSizeSmaller = probeImportance == highestImportance && boundsSize < smallestBoundsSize;
                    bool isDistanceCloser = probeImportance == highestImportance && boundsSize == smallestBoundsSize && distance < closestDistance;

                    // Rules:
                    // 1. Find the probe(s) with highest importance index
                    // 2. Find the probe(s) with a smallest box size
                    // 3. Find the probe(s) with a closer distance to the camera
                    bool isCloserProbe = isMoreImportant || isSizeSmaller || isDistanceCloser;

                    if (isCloserProbe)
                    {
                        closestDistance = distance;
                        highestImportance = probeImportance;
                        smallestBoundsSize = boundsSize;

                        Vector3 probePos = visibleProbe.localToWorldMatrix.GetColumn(3);
                        closest = new ResolvedProbe
                        {
                            valid = true,
                            texture = probe.texture,
                            hdrDecodeValues = probe.textureHDRDecodeValues,
                            boxMin = probeBounds.min,
                            boxMax = probeBounds.max,
                            probePosition = new Vector4(probePos.x, probePos.y, probePos.z, visibleProbe.isBoxProjection ? 1.0f : 0.0f),
                            rotation = useProbeRotation
                                ? new Vector4(invRot.x, invRot.y, invRot.z, invRot.w)
                                : new Vector4(0.0f, 0.0f, 0.0f, 1.0f)
                        };
                    }
                }
            }
            return closest;
        }
        #endregion
    }

    public class AccumulationPass : ScriptableRenderPass
    {
        const string m_ProfilerTag = "Path Tracing Accumulation";

        const int k_MaxSubSamples = 128; // for "R16G16B16A16_SFloat"
        internal const int k_MaxTotalSamples = k_MaxSubSamples * k_MaxSubSamples; // Main and Sub Accumulation Textures

        internal static int GetEffectiveMaxSample(int requestedMaxSample, GraphicsFormat historyFormat)
        {
            int clamped = Mathf.Clamp(requestedMaxSample, 4, k_MaxTotalSamples);
            return historyFormat == GraphicsFormat.B10G11R11_UFloatPack32 ? Mathf.Min(clamped, 64) : clamped;
        }

        public int maximumSample = 64; // default value is for "B10G11R11_UFloatPack32"

        internal Material m_PathTracingMaterial;
        internal Func<Camera, UniversalCameraHistory, PathTracingAccumulationHistory> m_HistoryResolver;

        public SpatialDenoise m_SpatialDenoise;
        public Accumulation m_Accumulation;
        public bool m_ProgressBar;

    #if UNITY_EDITOR
        private bool prevPlayState;
    #endif

        public AccumulationPass(Material pathTracingMaterial, bool progressBar)
        {
            m_PathTracingMaterial = pathTracingMaterial;
            m_ProgressBar = progressBar;
        }

        #region Render Graph Pass
        // This class stores the data needed by the pass, passed as parameter to the delegate function that executes the pass
        private class PassData
        {
            internal Material pathTracingMaterial;

            internal bool progressBar;
            internal Accumulation accumulationMode;
            internal SpatialDenoise spatialDenoiseMode;

            internal TextureHandle cameraColorTargetHandle;
            internal TextureHandle cameraDepthTargetHandle;

            internal TextureHandle accumulateColorHandle;
            internal TextureHandle accumulateSubColorHandle;
            internal bool accumulateSubSample;
            internal bool mergeSubAccumulation;
            internal TextureHandle accumulateHistoryHandle;
            internal TextureHandle historyEmissionHandle;
            internal TextureHandle accumulateSampleHandle;
            internal TextureHandle accumulateHistorySampleHandle;
            internal TextureHandle historyDepthHandle;
            internal bool clearTemporalHistory;
        }

        // This static method is used to execute the pass and passed as the RenderFunc delegate to the RenderGraph render pass
        static void ExecutePass(PassData data, UnsafeGraphContext context)
        {
            CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);

            // Load & Store actions are important to support acculumation.
            if (data.accumulationMode == Accumulation.Camera)
            {
                if (data.accumulateSubSample)
                {
                    cmd.SetRenderTarget(
                        data.accumulateSubColorHandle,
                        RenderBufferLoadAction.Load,
                        RenderBufferStoreAction.Store,
                        data.accumulateSubColorHandle,
                        RenderBufferLoadAction.DontCare,
                        RenderBufferStoreAction.DontCare);

                    Blitter.BlitCameraTexture(cmd, data.cameraColorTargetHandle, data.accumulateSubColorHandle, data.pathTracingMaterial, pass: 3);
                }

                if (data.mergeSubAccumulation)
                {
                    cmd.SetRenderTarget(
                        data.accumulateColorHandle,
                        RenderBufferLoadAction.Load,
                        RenderBufferStoreAction.Store,
                        data.accumulateColorHandle,
                        RenderBufferLoadAction.DontCare,
                        RenderBufferStoreAction.DontCare);

                    Blitter.BlitCameraTexture(cmd, data.accumulateSubColorHandle, data.accumulateColorHandle, data.pathTracingMaterial, pass: 7);
                }

                Blitter.BlitCameraTexture(cmd, data.accumulateColorHandle, data.cameraColorTargetHandle,
                    RenderBufferLoadAction.DontCare, RenderBufferStoreAction.Store, data.pathTracingMaterial, pass: 4);
            }
            else if (data.accumulationMode == Accumulation.PerObject || data.accumulationMode == Accumulation.PerObjectBlur)
            {
                if (data.cameraDepthTargetHandle.IsValid())
                    data.pathTracingMaterial.SetTexture(_CameraDepthAttachment, data.cameraDepthTargetHandle);

                if (data.clearTemporalHistory)
                {
                    CoreUtils.SetRenderTarget(cmd, data.accumulateSampleHandle, ClearFlag.Color, Color.clear);
                    CoreUtils.SetRenderTarget(cmd, data.accumulateHistorySampleHandle, ClearFlag.Color, Color.clear);
                    CoreUtils.SetRenderTarget(cmd, data.historyDepthHandle, ClearFlag.Color, SystemInfo.usesReversedZBuffer ? Color.clear : Color.white);
                }

                // Load & Store actions are important to support acculumation.
                cmd.SetRenderTarget(
                    data.accumulateColorHandle,
                    RenderBufferLoadAction.Load,
                    RenderBufferStoreAction.Store,
                    data.accumulateColorHandle,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.DontCare);

                // [Spatial Denoise]
                if (data.accumulationMode == Accumulation.PerObjectBlur)
                {
                    for (int i = 0; i < ((int)data.spatialDenoiseMode); i++)
                    {
                        Blitter.BlitCameraTexture(cmd, data.cameraColorTargetHandle, data.accumulateColorHandle, data.pathTracingMaterial, pass: 5);
                        Blitter.BlitCameraTexture(cmd, data.accumulateColorHandle, data.cameraColorTargetHandle, data.pathTracingMaterial, pass: 5);
                    }

                    Blitter.BlitCameraTexture(cmd, data.cameraColorTargetHandle, data.accumulateColorHandle, data.pathTracingMaterial, pass: 5);
                }
                else
                    Blitter.BlitCameraTexture(cmd, data.cameraColorTargetHandle, data.accumulateColorHandle);

                cmd.SetRenderTarget(
                    data.accumulateSampleHandle,
                    RenderBufferLoadAction.Load,
                    RenderBufferStoreAction.Store,
                    data.accumulateSampleHandle,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.DontCare);

                RenderTargetIdentifier[] rTHandles = new RenderTargetIdentifier[2];
                rTHandles[0] = data.cameraColorTargetHandle;
                rTHandles[1] = data.accumulateSampleHandle;
                // RT-1: accumulated results
                // RT-2: accumulated sample count
                cmd.SetRenderTarget(rTHandles, data.accumulateSampleHandle);
                Blitter.BlitTexture(cmd, data.accumulateColorHandle, new Vector4(1.0f, 1.0f, 0.0f, 0.0f), data.pathTracingMaterial, pass: 1);

                cmd.SetRenderTarget(
                    data.accumulateHistoryHandle,
                    RenderBufferLoadAction.Load,
                    RenderBufferStoreAction.Store,
                    data.accumulateHistoryHandle,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.DontCare);
                // Copy history emission color
                Blitter.BlitCameraTexture(cmd, data.accumulateColorHandle, data.historyEmissionHandle, data.pathTracingMaterial, pass: 6);
                // Copy history color
                Blitter.BlitCameraTexture(cmd, data.cameraColorTargetHandle, data.accumulateHistoryHandle);
                // Copy history sample count
                cmd.SetRenderTarget(
                    data.accumulateHistorySampleHandle,
                    RenderBufferLoadAction.Load,
                    RenderBufferStoreAction.Store,
                    data.accumulateHistorySampleHandle,
                    RenderBufferLoadAction.DontCare,
                    RenderBufferStoreAction.DontCare);

                Blitter.BlitCameraTexture(cmd, data.accumulateSampleHandle, data.accumulateHistorySampleHandle);
                // Copy history depth
                Blitter.BlitCameraTexture(cmd, data.accumulateColorHandle, data.historyDepthHandle, data.pathTracingMaterial, pass: 2);
            }
        }

        // This is where the renderGraph handle can be accessed.
        // Each ScriptableRenderPass can use the RenderGraph handle to add multiple render passes to the render graph
        /// <summary>
        /// Cheap content hash of the visible light + reflection probe sets. Replaces the old
        /// NativeArray equality check, which compared temp-pool pointers and therefore reported a
        /// change every single frame (pinning the sample count at 0).
        /// </summary>
        static int ComputeLightingHash(UniversalLightData lightData, UniversalRenderingData renderingData)
        {
            unchecked
            {
                int h = 17;

                var lights = lightData.visibleLights;
                h = h * 31 + lights.Length;
                for (int i = 0; i < lights.Length; i++)
                {
                    var l = lights[i];
                    h = h * 31 + (int)l.lightType;
                    h = h * 31 + l.finalColor.GetHashCode();
                    h = h * 31 + l.range.GetHashCode();
                    h = h * 31 + l.localToWorldMatrix.GetHashCode();
                }

                var probes = renderingData.cullResults.visibleReflectionProbes;
                h = h * 31 + probes.Length;
                for (int i = 0; i < probes.Length; i++)
                {
                    var p = probes[i];
                    h = h * 31 + p.bounds.GetHashCode();
                    h = h * 31 + p.blendDistance.GetHashCode();
                    h = h * 31 + p.importance;
                    h = h * 31 + (p.texture != null ? p.texture.GetEntityId().GetHashCode() : 0);
                }

                return h;
            }
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            // add an unsafe render pass to the render graph, specifying the name and the data type that will be passed to the ExecutePass function
            // Per-camera accumulation state. Must be acquired before the pass is registered: returning
            // from inside AddUnsafePass leaves a pass without a render function.
            UniversalCameraData historyCameraData = frameData.Get<UniversalCameraData>();
            bool needsTemporalBuffers = m_Accumulation == Accumulation.PerObject || m_Accumulation == Accumulation.PerObjectBlur;
            var history = m_HistoryResolver != null
                ? m_HistoryResolver(historyCameraData.camera, historyCameraData.historyManager)
                : historyCameraData.historyManager?.GetHistoryForWrite<PathTracingAccumulationHistory>();
            if (history == null) return;

            RenderTextureDescriptor historyDesc = historyCameraData.cameraTargetDescriptor;
            history.Allocate(ref historyDesc, needsTemporalBuffers);

            using (var builder = renderGraph.AddUnsafePass<PassData>(m_ProfilerTag, out var passData))
            {
                // UniversalResourceData contains all the texture handles used by the renderer, including the active color and depth textures
                // The active color and depth textures are the main color and depth buffers that the camera renders into
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalRenderingData universalRenderingData = frameData.Get<UniversalRenderingData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalLightData lightData = frameData.Get<UniversalLightData>();

                if (m_Accumulation == Accumulation.Camera)
                {
                    // Camera and Editor changes are handled in AddRenderPasses.
                    int lightingHash = ComputeLightingHash(lightData, universalRenderingData);
                    if (history.hasPrevLightingHash && lightingHash != history.prevLightingHash)
                    {
                        history.sample = 0;
                    }

                    history.prevLightingHash = lightingHash;
                    history.hasPrevLightingHash = true;

                    m_PathTracingMaterial.SetFloat(_Sample, history.sample);
                    m_PathTracingMaterial.SetFloat(_ProgressBar, m_ProgressBar ? 1.0f : 0.0f);

                    GraphicsFormat historyFormat = history.Color != null && history.Color.rt != null
                        ? history.Color.rt.graphicsFormat
                        : GraphicsFormat.R16G16B16A16_SFloat;
                    int maxSample = GetEffectiveMaxSample(maximumSample, historyFormat);
                    m_PathTracingMaterial.SetFloat(_MaxSample, maxSample);
                    bool isPaused = false;
                #if UNITY_EDITOR
                    if (prevPlayState != UnityEditor.EditorApplication.isPlaying) { history.sample = 0; }
                    prevPlayState = UnityEditor.EditorApplication.isPlaying;
                    isPaused = (UnityEditor.EditorApplication.isPlaying && UnityEditor.EditorApplication.isPaused)
                               || FrameDebugger.enabled;
                #endif
                    bool historyInvalid = history.sample == 0 || !history.isHistoryValid;
                    bool pauseAccumulation = isPaused && !historyInvalid;
                    m_PathTracingMaterial.SetFloat(_IsAccumulationPaused, pauseAccumulation ? 1.0f : 0.0f);

                    passData.accumulateSubSample = !pauseAccumulation && history.sample < maxSample;
                    passData.mergeSubAccumulation = passData.accumulateSubSample &&
                                                   (history.sample + 1) % k_MaxSubSamples == 0;

                    if (history.sample < maxSample && !isPaused)
                        history.sample++;

                    history.isHistoryValid = true;
                }
                else
                {
                    history.sample = 0;
                }

                passData.pathTracingMaterial = m_PathTracingMaterial;
                passData.progressBar = m_ProgressBar;
                passData.accumulationMode = m_Accumulation;
                passData.spatialDenoiseMode = m_SpatialDenoise;

                passData.cameraColorTargetHandle = resourceData.activeColorTexture;
                builder.UseTexture(passData.cameraColorTargetHandle, AccessFlags.ReadWrite);

                passData.cameraDepthTargetHandle = resourceData.activeDepthTexture;
                builder.UseTexture(passData.cameraDepthTargetHandle, AccessFlags.Read);

                TextureHandle accumulateHistoryHandle;
                TextureHandle historyEmissionHandle;
                TextureHandle accumulateSampleHandle;
                TextureHandle accumulateHistorySampleHandle;
                TextureHandle historyDepthHandle;

                // Directly allocate RTHandles because these textures are stored across frames, they cannot be reused by Render Graph.
                m_PathTracingMaterial.SetTexture(_PathTracingAccumulationTexture, history.Color);
                TextureHandle accumulateColorHandle = renderGraph.ImportTexture(history.Color);
                passData.accumulateColorHandle = accumulateColorHandle;

                builder.UseTexture(accumulateColorHandle, AccessFlags.ReadWrite);

                if (m_Accumulation == Accumulation.Camera)
                {
                    m_PathTracingMaterial.SetTexture(_PathTracingAccumulationSubTexture, history.SubColor);
                    passData.accumulateSubColorHandle = renderGraph.ImportTexture(history.SubColor);
                    builder.UseTexture(passData.accumulateSubColorHandle, AccessFlags.ReadWrite);
                }

                passData.clearTemporalHistory = false;
                if (m_Accumulation == Accumulation.PerObject || m_Accumulation == Accumulation.PerObjectBlur)
                {
                    // [Temporal Accumulation]
                    var camera = cameraData.camera;
                    m_PathTracingMaterial.SetMatrix(_PrevInvViewProjMatrix, history.hasPrevTemporalMatrices ? history.prevTemporalInvVPMatrix : camera.previousViewProjectionMatrix.inverse);
                    m_PathTracingMaterial.SetVector(_PrevCameraPositionWS, history.hasPrevTemporalMatrices ? history.prevTemporalCameraPosWS : camera.transform.position);

                    history.prevTemporalInvVPMatrix = (GL.GetGPUProjectionMatrix(camera.nonJitteredProjectionMatrix, true) * cameraData.GetViewMatrix()).inverse;// (cameraData.GetGPUProjectionMatrix() * cameraData.GetViewMatrix()).inverse;
                    history.prevTemporalCameraPosWS = camera.transform.position;
                    history.hasPrevTemporalMatrices = true;

                    m_PathTracingMaterial.SetFloat(_PixelSpreadAngleTangent, Mathf.Tan(camera.fieldOfView * Mathf.Deg2Rad * 0.5f) * 2.0f / Mathf.Min(camera.scaledPixelWidth, camera.scaledPixelHeight));
                    m_PathTracingMaterial.SetTexture(_PathTracingHistoryTexture, history.History);
                    m_PathTracingMaterial.SetTexture(_PathTracingHistoryEmissionTexture, history.Emission);
                    accumulateHistoryHandle = renderGraph.ImportTexture(history.History);
                    historyEmissionHandle = renderGraph.ImportTexture(history.Emission);

                    m_PathTracingMaterial.SetTexture(_PathTracingSampleTexture, history.Sample);
                    m_PathTracingMaterial.SetTexture(_PathTracingHistorySampleTexture, history.HistorySample);
                    accumulateSampleHandle = renderGraph.ImportTexture(history.Sample);
                    accumulateHistorySampleHandle = renderGraph.ImportTexture(history.HistorySample);

                    m_PathTracingMaterial.SetTexture(_PathTracingHistoryDepthTexture, history.Depth);
                    historyDepthHandle = renderGraph.ImportTexture(history.Depth);

                    passData.accumulateHistoryHandle = accumulateHistoryHandle;
                    passData.historyEmissionHandle = historyEmissionHandle;
                    passData.accumulateSampleHandle = accumulateSampleHandle;
                    passData.accumulateHistorySampleHandle = accumulateHistorySampleHandle;
                    passData.historyDepthHandle = historyDepthHandle;
                    passData.clearTemporalHistory = !history.hasTemporalHistoryInitialized;
                    history.hasTemporalHistoryInitialized = true;

                    builder.UseTexture(accumulateHistoryHandle, AccessFlags.ReadWrite);
                    builder.UseTexture(historyEmissionHandle, AccessFlags.ReadWrite);
                    builder.UseTexture(accumulateSampleHandle, AccessFlags.ReadWrite);
                    builder.UseTexture(accumulateHistorySampleHandle, AccessFlags.ReadWrite);
                    builder.UseTexture(historyDepthHandle, AccessFlags.ReadWrite);
                    builder.UseTexture(resourceData.motionVectorColor, AccessFlags.Read);

                    builder.SetGlobalTextureAfterPass(accumulateHistoryHandle, _PathTracingHistoryTexture);
                    builder.SetGlobalTextureAfterPass(historyEmissionHandle, _PathTracingHistoryEmissionTexture);
                    builder.SetGlobalTextureAfterPass(accumulateSampleHandle, _PathTracingSampleTexture);
                    builder.SetGlobalTextureAfterPass(accumulateHistorySampleHandle, _PathTracingHistorySampleTexture);
                    builder.SetGlobalTextureAfterPass(historyDepthHandle, _PathTracingHistoryDepthTexture);
                }

                builder.SetGlobalTextureAfterPass(accumulateColorHandle, _PathTracingAccumulationTexture);

                // We disable culling for this pass for the demonstrative purpose of this sample, as normally this pass would be culled,
                // since the destination texture is not used anywhere else
                //builder.AllowGlobalStateModification(true);
                //builder.AllowPassCulling(false);

                // Assign the ExecutePass function to the render pass delegate, which will be called by the render graph when executing the pass
                builder.SetRenderFunc((PassData data, UnsafeGraphContext context) => ExecutePass(data, context));
            }
        }
        #endregion
    }

    public class BackfaceDepthPass : ScriptableRenderPass
    {
        const string m_ProfilerTag = "Path Tracing Backface Data";

        public AccurateThickness m_AccurateThickness;
        internal bool m_AccurateGbufferNormals = false;

        public TextureHandle m_GraphBackDepth;
        public TextureHandle m_GraphBackNormals;

        private RenderStateBlock m_DepthRenderStateBlock = new RenderStateBlock(RenderStateMask.Nothing);

        #region Render Graph Pass
        // This class stores the data needed by the pass, passed as parameter to the delegate function that executes the pass
        private class PassData
        {
            internal RendererListHandle rendererListHandle;
        }

        // This static method is used to execute the pass and passed as the RenderFunc delegate to the RenderGraph render pass
        static void ExecutePass(PassData data, RasterGraphContext context)
        {
            context.cmd.DrawRendererList(data.rendererListHandle);
        }

        // This is where the renderGraph handle can be accessed.
        // Each ScriptableRenderPass can use the RenderGraph handle to add multiple render passes to the render graph
        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            // Do not provide previous frame TextureHandles to other passes
            m_GraphBackDepth = default;
            m_GraphBackNormals = default;

            // add a raster render pass to the render graph, specifying the name and the data type that will be passed to the ExecutePass function
            using (var builder = renderGraph.AddRasterRenderPass<PassData>(m_ProfilerTag, out var passData))
            {
                // UniversalResourceData contains all the texture handles used by the renderer, including the active color and depth textures
                // The active color and depth textures are the main color and depth buffers that the camera renders into
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalRenderingData universalRenderingData = frameData.Get<UniversalRenderingData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalLightData lightData = frameData.Get<UniversalLightData>();

                var depthDesc = cameraData.cameraTargetDescriptor;
                depthDesc.msaaSamples = 1;

                // Render backface depth
                if (m_AccurateThickness == AccurateThickness.DepthOnly)
                {
                    TextureHandle backDepthHandle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, depthDesc, name: "_CameraBackDepthTexture", true, FilterMode.Point, TextureWrapMode.Clamp);
                    m_GraphBackDepth = backDepthHandle;

                    RendererListDesc rendererListDesc = new RendererListDesc(new ShaderTagId("DepthOnly"), universalRenderingData.cullResults, cameraData.camera);
                    m_DepthRenderStateBlock.depthState = new DepthState(true, CompareFunction.LessEqual);
                    m_DepthRenderStateBlock.mask |= RenderStateMask.Depth;
                    m_DepthRenderStateBlock.rasterState = new RasterState(CullMode.Front);
                    m_DepthRenderStateBlock.mask |= RenderStateMask.Raster;
                    rendererListDesc.stateBlock = m_DepthRenderStateBlock;
                    rendererListDesc.sortingCriteria = cameraData.defaultOpaqueSortFlags;
                    rendererListDesc.renderQueueRange = RenderQueueRange.all;

                    passData.rendererListHandle = renderGraph.CreateRendererList(rendererListDesc);

                    // We declare the RendererList we just created as an input dependency to this pass, via UseRendererList()
                    builder.UseRendererList(passData.rendererListHandle);

                    builder.SetRenderAttachmentDepth(backDepthHandle);

                    builder.SetGlobalTextureAfterPass(backDepthHandle, _CameraBackDepthTexture);

                    // We disable culling for this pass for the demonstrative purpose of this sample, as normally this pass would be culled,
                    // since the destination texture is not used anywhere else
                    //builder.AllowGlobalStateModification(true);
                    //builder.AllowPassCulling(false);

                    // Assign the ExecutePass function to the render pass delegate, which will be called by the render graph when executing the pass
                    builder.SetRenderFunc((PassData data, RasterGraphContext context) => ExecutePass(data, context));
                }
                // Render backface depth + normals
                else if (m_AccurateThickness == AccurateThickness.DepthNormals)
                {
                    TextureHandle backDepthHandle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, depthDesc, name: "_CameraBackDepthTexture", true, FilterMode.Point, TextureWrapMode.Clamp);

                    var normalsDesc = cameraData.cameraTargetDescriptor;
                    normalsDesc.msaaSamples = 1;
                    // normal normal normal packedSmoothness
                    // NormalWS range is -1.0 to 1.0, so we need a signed render texture.
                    normalsDesc.depthStencilFormat = GraphicsFormat.None;

                    // Since Unity 6.6 (URP 17.6), the "_GBUFFER_NORMALS_OCT" keyword affects DepthNormals Prepass.
                    // See "https://github.com/AmplifyCreations/AmplifyShaderEditor-Feedback/issues/677#issuecomment-5912370799"
                #if UNITY_6000_6_OR_NEWER
                    if (m_AccurateGbufferNormals)
                        normalsDesc.graphicsFormat = GraphicsFormat.R8G8B8A8_UNorm;
                    else
                #endif
                    if (SystemInfo.IsFormatSupported(GraphicsFormat.R8G8B8A8_SNorm, GraphicsFormatUsage.Render))
                        normalsDesc.graphicsFormat = GraphicsFormat.R8G8B8A8_SNorm;
                    else
                        normalsDesc.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;

                    TextureHandle backNormalsHandle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, normalsDesc, name: "_CameraBackNormalsTexture", true, FilterMode.Point, TextureWrapMode.Clamp);
                    m_GraphBackDepth = backDepthHandle;
                    m_GraphBackNormals = backNormalsHandle;

                    RendererListDesc rendererListDesc = new RendererListDesc(new ShaderTagId("DepthNormals"), universalRenderingData.cullResults, cameraData.camera);
                    m_DepthRenderStateBlock.depthState = new DepthState(true, CompareFunction.LessEqual);
                    m_DepthRenderStateBlock.mask |= RenderStateMask.Depth;
                    m_DepthRenderStateBlock.rasterState = new RasterState(CullMode.Front);
                    m_DepthRenderStateBlock.mask |= RenderStateMask.Raster;
                    rendererListDesc.stateBlock = m_DepthRenderStateBlock;
                    rendererListDesc.sortingCriteria = cameraData.defaultOpaqueSortFlags;
                    rendererListDesc.renderQueueRange = RenderQueueRange.all;

                    passData.rendererListHandle = renderGraph.CreateRendererList(rendererListDesc);

                    // We declare the RendererList we just created as an input dependency to this pass, via UseRendererList()
                    builder.UseRendererList(passData.rendererListHandle);

                    builder.SetRenderAttachment(backNormalsHandle, 0);
                    builder.SetRenderAttachmentDepth(backDepthHandle);

                    builder.SetGlobalTextureAfterPass(backNormalsHandle, _CameraBackNormalsTexture);
                    builder.SetGlobalTextureAfterPass(backDepthHandle, _CameraBackDepthTexture);

                    // We disable culling for this pass for the demonstrative purpose of this sample, as normally this pass would be culled,
                    // since the destination texture is not used anywhere else
                    //builder.AllowGlobalStateModification(true);
                    //builder.AllowPassCulling(false);

                    // Assign the ExecutePass function to the render pass delegate, which will be called by the render graph when executing the pass
                    builder.SetRenderFunc((PassData data, RasterGraphContext context) => ExecutePass(data, context));
                }
            }
        }
        #endregion
    }

    public class TransparentGBufferPass : ScriptableRenderPass
    {
        const string m_ProfilerTag = "Path Tracing Transparent GBuffer";

        private List<ShaderTagId> m_ShaderTagIdList = new List<ShaderTagId>();
        private FilteringSettings m_filter;

        // Depth Priming.
        private RenderStateBlock m_RenderStateBlock = new RenderStateBlock(RenderStateMask.Nothing);

        internal bool m_AccurateGbufferNormals = false;

        public TextureHandle m_GraphTransparentGBuffer0;
        public TextureHandle m_GraphTransparentGBuffer1;
        public TextureHandle m_GraphTransparentGBuffer2;

        public TransparentGBufferPass(string[] PassNames)
        {
            RenderQueueRange queue = RenderQueueRange.transparent;// new RenderQueueRange(3000, 3000);
            m_filter = new FilteringSettings(queue);
            if (PassNames != null && PassNames.Length > 0)
            {
                foreach (var passName in PassNames)
                    m_ShaderTagIdList.Add(new ShaderTagId(passName));
            }
        }

        // From "URP-Package/Runtime/DeferredLights.cs".
        public GraphicsFormat GetGBufferFormat(int index)
        {
            if (index == 0) // sRGB albedo, materialFlags
                return QualitySettings.activeColorSpace == ColorSpace.Linear ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm;
            else if (index == 1) // sRGB specular, occlusion
                return GraphicsFormat.R8G8B8A8_UNorm;
            else if (index == 2) // normal normal normal packedSmoothness
                if (m_AccurateGbufferNormals)
                    return GraphicsFormat.R8G8B8A8_UNorm;
                // NormalWS range is -1.0 to 1.0, so we need a signed render texture.
                else if (SystemInfo.IsFormatSupported(GraphicsFormat.R8G8B8A8_SNorm, GraphicsFormatUsage.Render))
                    return GraphicsFormat.R8G8B8A8_SNorm;
                else
                    return GraphicsFormat.R16G16B16A16_SFloat;
            else
                return GraphicsFormat.None;
        }

        #region Render Graph Pass
        // This class stores the data needed by the pass, passed as parameter to the delegate function that executes the pass
        private class PassData
        {
            internal bool isOpenGL;

            internal RendererListHandle rendererListHandle;
        }

        // This static method is used to execute the pass and passed as the RenderFunc delegate to the RenderGraph render pass
        static void ExecutePass(PassData data, RasterGraphContext context)
        {
            if (data.isOpenGL)
                context.cmd.ClearRenderTarget(true, true, Color.black);
            else
                // We have to also clear previous color so that the "background" will remain empty (black) when moving the camera.
                context.cmd.ClearRenderTarget(false, true, Color.clear);

            context.cmd.DrawRendererList(data.rendererListHandle);
        }

        // This is where the renderGraph handle can be accessed.
        // Each ScriptableRenderPass can use the RenderGraph handle to add multiple render passes to the render graph
        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            // add a raster render pass to the render graph, specifying the name and the data type that will be passed to the ExecutePass function
            using (var builder = renderGraph.AddRasterRenderPass<PassData>(m_ProfilerTag, out var passData))
            {
                // UniversalResourceData contains all the texture handles used by the renderer, including the active color and depth textures
                // The active color and depth textures are the main color and depth buffers that the camera renders into
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalRenderingData universalRenderingData = frameData.Get<UniversalRenderingData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalLightData lightData = frameData.Get<UniversalLightData>();

                RenderTextureDescriptor desc = cameraData.cameraTargetDescriptor;
                desc.msaaSamples = 1;
                desc.depthBufferBits = 0;

                // Albedo.rgb + MaterialFlags.a
                desc.graphicsFormat = GetGBufferFormat(0);

                // Do not provide previous frame TextureHandles to other passes
                m_GraphTransparentGBuffer0 = default;
                m_GraphTransparentGBuffer1 = default;
                m_GraphTransparentGBuffer2 = default;

                TextureHandle gBuffer0Handle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, desc, name: "_TransparentGBuffer0", false, FilterMode.Point, TextureWrapMode.Clamp);

                // Specular.rgb + Occlusion.a
                desc.graphicsFormat = GetGBufferFormat(1);
                TextureHandle gBuffer1Handle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, desc, name: "_TransparentGBuffer1", false, FilterMode.Point, TextureWrapMode.Clamp);

                // NormalWS.rgb + Smoothness.a
                desc.graphicsFormat = GetGBufferFormat(2);
                TextureHandle gBuffer2Handle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, desc, name: "_TransparentGBuffer2", false, FilterMode.Point, TextureWrapMode.Clamp);

                m_GraphTransparentGBuffer0 = gBuffer0Handle;
                m_GraphTransparentGBuffer1 = gBuffer1Handle;
                m_GraphTransparentGBuffer2 = gBuffer2Handle;

                // [OpenGL] Reusing the depth buffer seems to cause black glitching artifacts, so clear the existing depth.
                bool isOpenGL = (SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLES3) || (SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLCore); // GLES 2 is deprecated.

                m_RenderStateBlock.depthState = new DepthState(true, CompareFunction.LessEqual);
                m_RenderStateBlock.mask |= RenderStateMask.Depth;

                m_RenderStateBlock.blendState = new BlendState
                {
                    blendState0 = new RenderTargetBlendState
                    {

                        destinationColorBlendMode = BlendMode.Zero,
                        sourceColorBlendMode = BlendMode.One,
                        destinationAlphaBlendMode = BlendMode.Zero,
                        sourceAlphaBlendMode = BlendMode.One,
                        colorBlendOperation = BlendOp.Add,
                        alphaBlendOperation = BlendOp.Add,
                        writeMask = ColorWriteMask.All
                    },

                    blendState1 = new RenderTargetBlendState
                    {

                        destinationColorBlendMode = BlendMode.Zero,
                        sourceColorBlendMode = BlendMode.One,
                        destinationAlphaBlendMode = BlendMode.Zero,
                        sourceAlphaBlendMode = BlendMode.One,
                        colorBlendOperation = BlendOp.Add,
                        alphaBlendOperation = BlendOp.Add,
                        writeMask = ColorWriteMask.All
                    },

                    blendState2 = new RenderTargetBlendState
                    {

                        destinationColorBlendMode = BlendMode.Zero,
                        sourceColorBlendMode = BlendMode.One,
                        destinationAlphaBlendMode = BlendMode.Zero,
                        sourceAlphaBlendMode = BlendMode.One,
                        colorBlendOperation = BlendOp.Add,
                        alphaBlendOperation = BlendOp.Add,
                        writeMask = ColorWriteMask.All
                    }
                };
                m_RenderStateBlock.mask |= RenderStateMask.Blend;

                // GBuffer cannot store surface data from transparent objects.
                SortingCriteria sortingCriteria = cameraData.defaultOpaqueSortFlags;
                RendererListDesc rendererListDesc = new RendererListDesc(m_ShaderTagIdList[0], universalRenderingData.cullResults, cameraData.camera);
                rendererListDesc.stateBlock = m_RenderStateBlock;
                rendererListDesc.sortingCriteria = sortingCriteria;
                rendererListDesc.renderQueueRange = m_filter.renderQueueRange;

                // Setup pass data
                passData.isOpenGL = isOpenGL;
                passData.rendererListHandle = renderGraph.CreateRendererList(rendererListDesc);

                // We declare the RendererList we just created as an input dependency to this pass, via UseRendererList()
                builder.UseRendererList(passData.rendererListHandle);

                builder.SetRenderAttachment(gBuffer0Handle, 0);
                builder.SetRenderAttachment(gBuffer1Handle, 1);
                builder.SetRenderAttachment(gBuffer2Handle, 2);
                builder.SetRenderAttachmentDepth(resourceData.activeDepthTexture, AccessFlags.ReadWrite);

                builder.SetGlobalTextureAfterPass(gBuffer0Handle, _TransparentGBuffer0);
                builder.SetGlobalTextureAfterPass(gBuffer1Handle, _TransparentGBuffer1);
                builder.SetGlobalTextureAfterPass(gBuffer2Handle, _TransparentGBuffer2);

                // We disable culling for this pass for the demonstrative purpose of this sample, as normally this pass would be culled,
                // since the destination texture is not used anywhere else
                //builder.AllowGlobalStateModification(true);
                //builder.AllowPassCulling(false);

                // Assign the ExecutePass function to the render pass delegate, which will be called by the render graph when executing the pass
                builder.SetRenderFunc((PassData data, RasterGraphContext context) => ExecutePass(data, context));
            }
        }
        #endregion
    }

    public class ForwardGBufferPass : ScriptableRenderPass
    {
        const string m_ProfilerTag = "Path Tracing Forward GBuffer";

        private List<ShaderTagId> m_ShaderTagIdList = new List<ShaderTagId>();
        private FilteringSettings m_filter;

        // Depth Priming.
        private RenderStateBlock m_RenderStateBlock = new RenderStateBlock(RenderStateMask.Nothing);

        public TextureHandle m_GraphGBuffer0;
        public TextureHandle m_GraphGBuffer1;
        public TextureHandle m_GraphGBuffer2;

        public ForwardGBufferPass(string[] PassNames)
        {
            RenderQueueRange queue = RenderQueueRange.opaque;
            m_filter = new FilteringSettings(queue);
            if (PassNames != null && PassNames.Length > 0)
            {
                foreach (var passName in PassNames)
                    m_ShaderTagIdList.Add(new ShaderTagId(passName));
            }
        }

        // From "URP-Package/Runtime/DeferredLights.cs".
        public GraphicsFormat GetGBufferFormat(int index)
        {
            if (index == 0) // sRGB albedo, materialFlags
                return QualitySettings.activeColorSpace == ColorSpace.Linear ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm;
            else if (index == 1) // sRGB specular, occlusion
                return GraphicsFormat.R8G8B8A8_UNorm;
            else if (index == 2) // normal normal normal packedSmoothness
                                 // NormalWS range is -1.0 to 1.0, so we need a signed render texture.
                if (SystemInfo.IsFormatSupported(GraphicsFormat.R8G8B8A8_SNorm, GraphicsFormatUsage.Render))
                    return GraphicsFormat.R8G8B8A8_SNorm;
                else
                    return GraphicsFormat.R16G16B16A16_SFloat;
            else
                return GraphicsFormat.None;
        }

        #region Render Graph Pass

        // This class stores the data needed by the pass, passed as parameter to the delegate function that executes the pass
        private class PassData
        {
            internal bool isOpenGL;

            internal RendererListHandle rendererListHandle;
        }

        // This static method is used to execute the pass and passed as the RenderFunc delegate to the RenderGraph render pass
        static void ExecutePass(PassData data, RasterGraphContext context)
        {
            if (data.isOpenGL)
                context.cmd.ClearRenderTarget(true, true, Color.black);
            else
                // We have to also clear previous color so that the "background" will remain empty (black) when moving the camera.
                context.cmd.ClearRenderTarget(false, true, Color.clear);

            context.cmd.DrawRendererList(data.rendererListHandle);
        }

        // This is where the renderGraph handle can be accessed.
        // Each ScriptableRenderPass can use the RenderGraph handle to add multiple render passes to the render graph
        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            // add a raster render pass to the render graph, specifying the name and the data type that will be passed to the ExecutePass function
            using (var builder = renderGraph.AddRasterRenderPass<PassData>(m_ProfilerTag, out var passData))
            {
                // UniversalResourceData contains all the texture handles used by the renderer, including the active color and depth textures
                // The active color and depth textures are the main color and depth buffers that the camera renders into
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalRenderingData universalRenderingData = frameData.Get<UniversalRenderingData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalLightData lightData = frameData.Get<UniversalLightData>();

                RenderTextureDescriptor desc = cameraData.cameraTargetDescriptor;
                desc.msaaSamples = 1;
                desc.depthBufferBits = 0;

                // Albedo.rgb + MaterialFlags.a
                desc.graphicsFormat = GetGBufferFormat(0);
                TextureHandle gBuffer0Handle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, desc, name: "_GBuffer0", false, FilterMode.Point, TextureWrapMode.Clamp);

                // Specular.rgb + Occlusion.a
                desc.graphicsFormat = GetGBufferFormat(1);
                TextureHandle gBuffer1Handle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, desc, name: "_GBuffer1", false, FilterMode.Point, TextureWrapMode.Clamp);

                // [Resolve Later] The "_CameraNormalsTexture" still exists after disabling DepthNormals Prepass, which may cause issue during rendering.
                // So instead of checking the RTHandle, we need to check if DepthNormals Prepass is enqueued.

                /*
                TextureHandle gBuffer2Handle;
                // If "_CameraNormalsTexture" exists (lacking smoothness info), set the target to it instead of creating a new RT.
                if (normalsTextureFieldInfo.GetValue(cameraData.renderer) is not RTHandle normalsTextureHandle)
                {
                    // NormalWS.rgb + Smoothness.a
                    desc.graphicsFormat = GetGBufferFormat(2);
                    gBuffer2Handle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, desc, name: "_GBuffer2", false, FilterMode.Point, TextureWrapMode.Clamp);
                }
                else
                {
                    gBuffer2Handle = resourceData.cameraNormalsTexture;
                }
                */

                // NormalWS.rgb + Smoothness.a
                desc.graphicsFormat = GetGBufferFormat(2);
                TextureHandle gBuffer2Handle = UniversalRenderer.CreateRenderGraphTexture(renderGraph, desc, name: "_GBuffer2", false, FilterMode.Point, TextureWrapMode.Clamp);

                // [OpenGL] Reusing the depth buffer seems to cause black glitching artifacts, so clear the existing depth.
                bool isOpenGL = (SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLES3) || (SystemInfo.graphicsDeviceType == GraphicsDeviceType.OpenGLCore); // GLES 2 is deprecated.

                // Reduce GBuffer overdraw using the depth from opaque pass. (excluding OpenGL platforms)
                if (!isOpenGL && (cameraData.renderType == CameraRenderType.Base || cameraData.clearDepth))
                {
                    m_RenderStateBlock.depthState = new DepthState(false, CompareFunction.Equal);
                    m_RenderStateBlock.mask |= RenderStateMask.Depth;
                }
                else if (m_RenderStateBlock.depthState.compareFunction == CompareFunction.Equal)
                {
                    m_RenderStateBlock.depthState = new DepthState(true, CompareFunction.LessEqual);
                    m_RenderStateBlock.mask |= RenderStateMask.Depth;
                }

                // GBuffer cannot store surface data from transparent objects.
                SortingCriteria sortingCriteria = cameraData.defaultOpaqueSortFlags;
                RendererListDesc rendererListDesc = new RendererListDesc(m_ShaderTagIdList[0], universalRenderingData.cullResults, cameraData.camera);
                rendererListDesc.stateBlock = m_RenderStateBlock;
                rendererListDesc.sortingCriteria = sortingCriteria;
                rendererListDesc.renderQueueRange = m_filter.renderQueueRange;

                // Set pass data
                passData.isOpenGL = isOpenGL;
                passData.rendererListHandle = renderGraph.CreateRendererList(rendererListDesc);

                // We declare the RendererList we just created as an input dependency to this pass, via UseRendererList()
                builder.UseRendererList(passData.rendererListHandle);

                // Set render targets
                builder.SetRenderAttachment(gBuffer0Handle, 0);
                builder.SetRenderAttachment(gBuffer1Handle, 1);
                builder.SetRenderAttachment(gBuffer2Handle, 2);
                builder.SetRenderAttachmentDepth(resourceData.activeDepthTexture, AccessFlags.ReadWrite);

                // Set global textures after this pass
                builder.SetGlobalTextureAfterPass(gBuffer0Handle, _GBuffer0);
                builder.SetGlobalTextureAfterPass(gBuffer1Handle, _GBuffer1);
                builder.SetGlobalTextureAfterPass(gBuffer2Handle, _GBuffer2);

                m_GraphGBuffer0 = gBuffer0Handle;
                m_GraphGBuffer1 = gBuffer1Handle;
                m_GraphGBuffer2 = gBuffer2Handle;

                // We disable culling for this pass for the demonstrative purpose of this sample, as normally this pass would be culled,
                // since the destination texture is not used anywhere else
                //builder.AllowGlobalStateModification(true);
                //builder.AllowPassCulling(false);

                // Assign the ExecutePass function to the render pass delegate, which will be called by the render graph when executing the pass
                builder.SetRenderFunc((PassData data, RasterGraphContext context) => ExecutePass(data, context));
            }
        }

        #endregion
    }
}

