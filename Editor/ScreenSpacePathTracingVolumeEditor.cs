using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using RayTracingAvailability = ScreenSpacePathTracingAccumulation.RayTracingAvailability;

[CustomEditor(typeof(ScreenSpacePathTracing))]
public sealed class ScreenSpacePathTracingVolumeEditor : VolumeComponentEditor
{
    SerializedDataParameter m_Enable;
    SerializedDataParameter m_MaximumDepth;
    SerializedDataParameter m_MaximumIntensity;
    SerializedDataParameter m_SamplesPerPixel;
    SerializedDataParameter m_NoiseMethod;

    SerializedDataParameter m_MaximumSteps;
    SerializedDataParameter m_StepSize;
    SerializedDataParameter m_ThicknessMode;
    SerializedDataParameter m_RayTracing;
    SerializedDataParameter m_LayerMask;


    SerializedDataParameter m_Denoiser;
    SerializedDataParameter m_MaximumSamples;
    SerializedDataParameter m_AccumFactor;
    SerializedDataParameter m_SpatialDenoise;

    public override void OnEnable()
    {
        var o = new PropertyFetcher<ScreenSpacePathTracing>(serializedObject);

        m_Enable = Unpack(o.Find(x => x.state));
        m_MaximumDepth = Unpack(o.Find(x => x.maximumDepth));
        m_MaximumIntensity = Unpack(o.Find(x => x.maximumIntensity));
        m_SamplesPerPixel = Unpack(o.Find(x => x.samplesPerPixel));
        m_NoiseMethod = Unpack(o.Find(x => x.noiseMethod));

        m_MaximumSteps = Unpack(o.Find(x => x.maximumSteps));
        m_StepSize = Unpack(o.Find(x => x.stepSize));
        m_ThicknessMode = Unpack(o.Find(x => x.thicknessMode));
        m_RayTracing = Unpack(o.Find(x => x.rayTracing));
        m_LayerMask = Unpack(o.Find(x => x.layerMask));


        m_Denoiser = Unpack(o.Find(x => x.denoiser));
        m_MaximumSamples = Unpack(o.Find(x => x.maximumSamples));
        m_AccumFactor = Unpack(o.Find(x => x.accumFactor));
        m_SpatialDenoise = Unpack(o.Find(x => x.spatialDenoise));
    }

    public override void OnInspectorGUI()
    {
        bool tileOnlyMode = ScreenSpacePathTracingAccumulation.EditorState.TileOnlyMode;
        if (tileOnlyMode && m_Enable.value.boolValue)
        {
            EditorGUILayout.HelpBox(
                "Screen Space Path Tracing is incompatible with the enabled 'Tile-Only Mode' on the active renderer and is skipped.",
                MessageType.Warning);
            EditorGUILayout.Space();
        }

        EditorGUILayout.LabelField("General", EditorStyles.miniBoldLabel);
        using (new EditorGUI.IndentLevelScope())
        {
            PropertyField(m_Enable, new GUIContent("State"));
            PropertyField(m_MaximumDepth, new GUIContent("Maximum Depth"));
            PropertyField(m_MaximumIntensity, new GUIContent("Maximum Intensity"));
            PropertyField(m_SamplesPerPixel, new GUIContent("Samples Per Pixel"));
            PropertyField(m_NoiseMethod, new GUIContent("Noise Method"));
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Ray Marching", EditorStyles.miniBoldLabel);
        using (new EditorGUI.IndentLevelScope())
        {
            PropertyField(m_MaximumSteps, new GUIContent("Maximum Steps"));
            PropertyField(m_StepSize, new GUIContent("Step Size"));
            PropertyField(m_ThicknessMode, new GUIContent("Thickness Mode"));
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Ray Tracing Fallback", EditorStyles.miniBoldLabel);
        using (new EditorGUI.IndentLevelScope())
        {
            PropertyField(m_RayTracing, new GUIContent("Ray Tracing"));

        #if UNITY_6000_7_OR_NEWER
            if (m_RayTracing.value.boolValue)
            {
                using (new EditorGUI.IndentLevelScope())
                {
                    PropertyField(m_LayerMask, new GUIContent("Layer Mask"));
                }
            }
        #endif

            bool rayTracingActive = !tileOnlyMode
                                    && m_RayTracing.value.boolValue
                                    && (m_RayTracing.overrideState.boolValue || m_Enable.value.boolValue);
            if (rayTracingActive)
            {
            #if !UNITY_6000_7_OR_NEWER
                EditorGUILayout.HelpBox(
                    ScreenSpacePathTracingAccumulationEditor.k_UnsupportedUnityVersionMessage,
                    MessageType.Info);
            #else
                var availability = ScreenSpacePathTracingAccumulation.EditorState.Availability;
            #if UNITY_7000_0_OR_NEWER
                bool rawMeshBuffer = EditorGraphicsSettings.defaultMeshBufferTarget == DefaultMeshBufferTarget.Raw;
                if (availability == RayTracingAvailability.Available && !rawMeshBuffer)
                    availability = RayTracingAvailability.MissingRawMeshBuffer;
                else if (availability == RayTracingAvailability.MissingRawMeshBuffer && rawMeshBuffer)
                    availability = RayTracingAvailability.Available;
            #endif

                switch (availability)
                {
                    case RayTracingAvailability.Available:
                    #if !UNITY_7000_0_OR_NEWER
                        EditorGUILayout.HelpBox(
                            ScreenSpacePathTracingAccumulationEditor.k_ReadWriteMeshMessage,
                            MessageType.Info);
                    #endif
                        break;
                    case RayTracingAvailability.PixelShaderBackend:
                        EditorGUILayout.HelpBox(
                            "Ray Tracing is not supported on the Pixel Shader backend.",
                            MessageType.Warning);
                        break;
                    case RayTracingAvailability.NonClusteredRenderingPath:
                        EditorGUILayout.HelpBox(
                            ScreenSpacePathTracingAccumulationEditor.k_NonClusteredVolumeMessage,
                            MessageType.Warning);
                        break;
                    case RayTracingAvailability.ProbeAtlasDisabled:
                        ScreenSpacePathTracingAccumulationEditor.DrawProbeAtlasFixMeBox(
                            ScreenSpacePathTracingAccumulationEditor.k_ProbeAtlasVolumeMessage,
                            MessageType.Warning,
                            ScreenSpacePathTracingAccumulation.GetActiveURPAsset());
                        break;
                    case RayTracingAvailability.MissingRawMeshBuffer:
                        ScreenSpacePathTracingAccumulationEditor.DrawMissingRawMeshBufferFixMeBox(MessageType.Warning);
                        break;
                    case RayTracingAvailability.DeviceNotSupported:
                        EditorGUILayout.HelpBox(
                            ScreenSpacePathTracingAccumulationEditor.k_UnsupportedDeviceMessage,
                            MessageType.Warning);
                        break;
                    case RayTracingAvailability.MissingComputeShaders:
                        EditorGUILayout.HelpBox(
                            "One or more required internal shader or texture references are missing on the active Screen Space Path Tracing renderer feature.",
                            MessageType.Warning);
                        break;
                }
            #endif
            }
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Accumulation", EditorStyles.miniBoldLabel);
        using (new EditorGUI.IndentLevelScope())
        {
            PropertyField(m_Denoiser, new GUIContent("Denoiser"));

            int denoiser = m_Denoiser.value.intValue;
            bool offline = denoiser == (int)ScreenSpacePathTracing.DenoiserType.Offline;
            bool temporal = denoiser == (int)ScreenSpacePathTracing.DenoiserType.Temporal;
            bool spatialTemporal = denoiser == (int)ScreenSpacePathTracing.DenoiserType.SpatialTemporal;

            if (offline)
            {
                PropertyField(m_MaximumSamples, new GUIContent("Maximum Samples"));
                m_MaximumSamples.value.intValue = Mathf.Clamp(
                    m_MaximumSamples.value.intValue,
                    4,
                    ScreenSpacePathTracingAccumulation.AccumulationPass.k_MaxTotalSamples);
            }

            if (temporal || spatialTemporal)
                PropertyField(m_AccumFactor, new GUIContent("Accumulation Factor"));

            if (spatialTemporal)
                PropertyField(m_SpatialDenoise, new GUIContent("Spatial Denoise"));
        }
    }
}
