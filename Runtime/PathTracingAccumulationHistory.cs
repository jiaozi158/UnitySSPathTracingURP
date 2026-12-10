using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

// Per-camera accumulation state for the path tracer.
public class PathTracingAccumulationHistory : CameraHistoryItem
{
    // Offline Accumulation
    const string k_ColorName = "_PathTracingAccumulationTexture";
    const string k_SubColorName = "_PathTracingAccumulationSubTexture";

    // Real-time Accumulation
    const string k_HistoryName = "_PathTracingHistoryTexture";
    const string k_EmissionName = "_PathTracingHistoryEmissionTexture";
    const string k_SampleName = "_PathTracingSampleTexture";
    const string k_HistorySampleName = "_PathTracingHistorySampleTexture";
    const string k_DepthName = "_PathTracingHistoryDepthTexture";

    readonly int[] m_Ids = new int[7];

    Hash128 m_DescKey;
    bool m_HasTemporalBuffers;

    // Per-camera state
    public int sample;
    public bool isHistoryValid;
    public bool hasPrevMatrices;
    public Matrix4x4 prevCamWorldMatrix;
    public Matrix4x4 prevCamHClipMatrix;
    public bool hasPrevLightingHash;
    public int prevLightingHash;
    public uint prevSceneEditVersion;
    public int prevConfigHash;
    public bool hasPrevConfigHash;
    public int prevBvhSceneVersion;
    public bool hasTemporalHistoryInitialized;
    public bool hasPrevTemporalMatrices;
    public Matrix4x4 prevTemporalInvVPMatrix;
    public Vector3 prevTemporalCameraPosWS;

    // Offline Accumulation
    public RTHandle Color         => GetCurrentFrameRT(m_Ids[0]);
    public RTHandle SubColor      => GetCurrentFrameRT(m_Ids[1]);

    // Real-time Accumulation
    public RTHandle History       => GetCurrentFrameRT(m_Ids[2]);
    public RTHandle Emission      => GetCurrentFrameRT(m_Ids[3]);
    public RTHandle Sample        => GetCurrentFrameRT(m_Ids[4]);
    public RTHandle HistorySample => GetCurrentFrameRT(m_Ids[5]);
    public RTHandle Depth         => GetCurrentFrameRT(m_Ids[6]);

    public override void OnCreate(BufferedRTHandleSystem owner, uint typeId)
    {
        base.OnCreate(owner, typeId);
        for (int i = 0; i < m_Ids.Length; i++)
            m_Ids[i] = MakeId((uint)i);
    }

    public override void Reset()
    {
        for (int i = 0; i < m_Ids.Length; i++)
            ReleaseHistoryFrameRT(m_Ids[i]);

        m_DescKey = Hash128.Compute(0);
        m_HasTemporalBuffers = false;

        sample = 0;
        isHistoryValid = false;
        hasPrevMatrices = false;
        hasPrevLightingHash = false;
        prevSceneEditVersion = 0;
        hasPrevConfigHash = false;
        hasTemporalHistoryInitialized = false;
        hasPrevTemporalMatrices = false;
    }

    /// <summary>
    /// Reallocate our HistoryItem when related settings has changed, 
    /// such as camera descriptors, SSPT volume settings, Unified RT, ...
    /// </summary>
    public void Allocate(ref RenderTextureDescriptor baseDesc, bool needsTemporalBuffers)
    {
        // Exclude cube-maps, mips, MSAA or depth-stencil bindings from the descriptor.
        baseDesc.dimension = TextureDimension.Tex2D;
        baseDesc.volumeDepth = 1;
        baseDesc.msaaSamples = 1;
        baseDesc.useMipMap = false;
        baseDesc.autoGenerateMips = false;
        baseDesc.depthBufferBits = 0;

        // Offline Accumulation uses a 16-bit per channel target.
        if (!needsTemporalBuffers && SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormatUsage.Blend))
            baseDesc.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;

        var newKey = Hash128.Compute(ref baseDesc);
        bool colorMissing = Color == null || Color.rt == null;
        bool temporalMissing = needsTemporalBuffers && (History == null || History.rt == null
                                                        || Emission == null || Emission.rt == null
                                                        || Sample == null || Sample.rt == null
                                                        || HistorySample == null || HistorySample.rt == null
                                                        || Depth == null || Depth.rt == null);
        bool subColorMissing = !needsTemporalBuffers && (SubColor == null || SubColor.rt == null);

        if (m_DescKey == newKey && m_HasTemporalBuffers == needsTemporalBuffers && !colorMissing && !temporalMissing && !subColorMissing)
            return;

        // Release before re-allocate history textures.
        for (int i = 0; i < m_Ids.Length; i++)
            ReleaseHistoryFrameRT(m_Ids[i]);

        AllocHistoryFrameRT(m_Ids[0], 1, ref baseDesc, k_ColorName);

        if (!needsTemporalBuffers)
            AllocHistoryFrameRT(m_Ids[1], 1, ref baseDesc, k_SubColorName);

        if (needsTemporalBuffers)
        {
            var sampleDesc = baseDesc;
            if (SystemInfo.IsFormatSupported(GraphicsFormat.R16_SFloat, GraphicsFormatUsage.Render))
                sampleDesc.graphicsFormat = GraphicsFormat.R16_SFloat;

            // History depth must keep full 32-bit float precision; B10G11R11 quantization rejects stationary pixels.
            var depthDesc = baseDesc;
            if (SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, GraphicsFormatUsage.Render))
                depthDesc.graphicsFormat = GraphicsFormat.R32_SFloat;

            AllocHistoryFrameRT(m_Ids[2], 1, ref baseDesc, k_HistoryName);
            AllocHistoryFrameRT(m_Ids[3], 1, ref baseDesc, k_EmissionName);
            AllocHistoryFrameRT(m_Ids[4], 1, ref sampleDesc, k_SampleName);
            AllocHistoryFrameRT(m_Ids[5], 1, ref sampleDesc, k_HistorySampleName);
            AllocHistoryFrameRT(m_Ids[6], 1, ref depthDesc, k_DepthName);
        }

        m_DescKey = newKey;
        m_HasTemporalBuffers = needsTemporalBuffers;

        // For rebuilt targets with no valid history, restart accumulation and skip the first blend.
        sample = 0;
        isHistoryValid = false;
        hasPrevMatrices = false;
        hasTemporalHistoryInitialized = false;
        hasPrevTemporalMatrices = false;
    }
}
