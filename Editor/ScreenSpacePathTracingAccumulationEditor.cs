using UnityEditor;
#if UNITY_7000_0_OR_NEWER
using UnityEditor.Inspector.GraphicsSettingsInspectors;
#endif
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering.Universal;

[CustomEditor(typeof(ScreenSpacePathTracingAccumulation))]
public sealed class ScreenSpacePathTracingAccumulationEditor : Editor
{
    SerializedProperty m_ShaderPS;
    SerializedProperty m_ShaderCS;
    SerializedProperty m_MeshCopyShaderCS;
    SerializedProperty m_OwenScrambledTexture;
    SerializedProperty m_ScramblingTileXSPP;
    SerializedProperty m_RankingTileXSPP;
    SerializedProperty m_Backend;
    SerializedProperty m_ReflectionProbes;
    SerializedProperty m_Refraction;
    SerializedProperty m_ProgressBar;

    void OnEnable()
    {
        m_ShaderPS = serializedObject.FindProperty("m_PathTracingShaderPS");
        m_ShaderCS = serializedObject.FindProperty("m_PathTracingShaderCS");
        m_MeshCopyShaderCS = serializedObject.FindProperty("m_MeshCopyShaderCS");
        m_OwenScrambledTexture = serializedObject.FindProperty("m_OwenScrambledTexture");
        m_ScramblingTileXSPP = serializedObject.FindProperty("m_ScramblingTileXSPP");
        m_RankingTileXSPP = serializedObject.FindProperty("m_RankingTileXSPP");
        m_Backend = serializedObject.FindProperty("renderingBackend");
        m_ReflectionProbes = serializedObject.FindProperty("reflectionProbes");
        m_Refraction = serializedObject.FindProperty("refraction");
        m_ProgressBar = serializedObject.FindProperty("progressBar");
    }

    const string k_ResourcesFoldoutKey = "SSPT.InternalResourcesFoldout";
    static readonly GUIContent k_RayTracingStatusLabel = new GUIContent(
        "Ray Tracing",
        "Runtime status of the UnifiedRT BVH acceleration structure used when Ray Tracing is enabled on a Volume.");

    public override void OnInspectorGUI()
    {
        serializedObject.Update();

        bool computeBackend = m_Backend != null &&
                              m_Backend.intValue == (int)ScreenSpacePathTracingAccumulation.RenderingBackend.ComputeShader;
        bool missingComputeShaders = (m_ShaderCS != null && m_ShaderCS.objectReferenceValue == null)
                                     || (m_MeshCopyShaderCS != null && m_MeshCopyShaderCS.objectReferenceValue == null);

        bool missingResources = (m_ShaderPS != null && m_ShaderPS.objectReferenceValue == null)
                                || (m_OwenScrambledTexture != null && m_OwenScrambledTexture.objectReferenceValue == null)
                                || (m_ScramblingTileXSPP != null && m_ScramblingTileXSPP.objectReferenceValue == null)
                                || (m_RankingTileXSPP != null && m_RankingTileXSPP.objectReferenceValue == null)
                                || (computeBackend && missingComputeShaders);

        if (missingResources)
        {
            EditorGUILayout.HelpBox(
                "One or more required internal shader or texture references are missing.",
                MessageType.Error);
        }

        var rendererData = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GetAssetPath(target)) as UniversalRendererData;
    #if UNITY_6000_5_OR_NEWER
        bool tileOnlyMode = rendererData != null && rendererData.tileOnlyMode;
    #else
        bool tileOnlyMode = false;
    #endif

        if (tileOnlyMode)
        {
            EditorGUILayout.HelpBox(
                "Screen Space Path Tracing is incompatible with the enabled 'Tile-Only Mode' and is skipped. Disable 'Tile-Only Mode' on this renderer.",
                MessageType.Warning);
        }

        if (SSPTKeepGBufferVariants.NeedsManualDeferredRendererFallback(rendererData))
        {
            CoreEditorUtils.DrawFixMeBox(
                new GUIContent(
                    "Unable to preserve UniversalGBuffer shader variants automatically for Forward / Forward+ builds in this Unity version. Add an empty Deferred renderer to the URP Asset to prevent stripping.",
                    CoreEditorStyles.iconWarn),
                "Add",
                () => SSPTKeepGBufferVariants.AddFallbackDeferredRenderer(rendererData));
        }

        bool foldoutState = missingResources || SessionState.GetBool(k_ResourcesFoldoutKey, false);
        bool nextFoldout = EditorGUILayout.Foldout(foldoutState, "Internal Resources", true, EditorStyles.foldoutHeader);
        if (!missingResources && nextFoldout != foldoutState)
            SessionState.SetBool(k_ResourcesFoldoutKey, nextFoldout);

        if (nextFoldout)
        {
            using (new EditorGUI.IndentLevelScope())
            {
                Draw(m_ShaderPS, "Pixel Shader", "Shader used for the Pixel Shader path and accumulation/denoise passes.");
                Draw(m_ShaderCS, "Compute Shader", "Required by the Compute Shader backend.");
                Draw(m_MeshCopyShaderCS, "Mesh Copy Compute Shader", "Unpacks raw mesh geometry buffers on the GPU for BVH hit shading.");
                Draw(m_OwenScrambledTexture, "Owen Scrambled Texture", "Owen-scrambled lookup texture used by Blue Noise sampling.");
                Draw(m_ScramblingTileXSPP, "Scrambling Tile XSPP", "Scrambling tile texture used by Blue Noise sampling.");
                Draw(m_RankingTileXSPP, "Ranking Tile XSPP", "Ranking tile texture used by Blue Noise sampling.");
            }
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Configuration", EditorStyles.boldLabel);
        using (new EditorGUI.IndentLevelScope())
        {
            Draw(m_Backend, "Backend");
            DrawRayTracingStatus(computeBackend, missingComputeShaders, rendererData, tileOnlyMode);

            Draw(m_ReflectionProbes, "Reflection Probes");
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Materials", EditorStyles.boldLabel);
        using (new EditorGUI.IndentLevelScope())
        {
            Draw(m_Refraction, "Refraction", "Render a transparent G-buffer so transmissive materials refract traced rays.");
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Accumulation", EditorStyles.boldLabel);
        using (new EditorGUI.IndentLevelScope())
        {
            Draw(m_ProgressBar, "Progress Bar");
        }

        serializedObject.ApplyModifiedProperties();
    }

    internal const string k_UnsupportedDeviceMessage =
        "Ray Tracing will not run on this device because it does not support hardware ray tracing or compute shaders. Falling back to Screen Space only.";

    const string k_NonClusteredBackendMessage =
        "Compute Shader backend requires Forward+ or Deferred+ rendering path. Falling back to Pixel Shader.";

    const string k_ProbeAtlasBackendMessage =
        "Compute Shader backend requires Probe Atlas Blending in the active URP Asset. Falling back to Pixel Shader.";

    internal const string k_NonClusteredVolumeMessage =
        "Ray Tracing requires Forward+ or Deferred+ rendering path. Falling back to Screen Space only.";

    internal const string k_ProbeAtlasVolumeMessage =
        "Ray Tracing requires Probe Atlas Blending in the active URP Asset. Falling back to Screen Space only.";

    internal const string k_UnsupportedUnityVersionMessage =
        "Ray Tracing requires Unity 6.7 or newer. Falling back to Screen Space only.";

    internal const string k_ReadWriteMeshMessage =
        "Enable Read/Write in Mesh Import Settings for meshes used in Ray Tracing (required for smooth normals and software ray tracing).";

    const string k_MissingRawMeshBufferMessage =
        "Ray Tracing requires access to raw mesh buffers. Set Default Mesh Buffer Target to Raw in the Graphics Settings. Falling back to Screen Space only.";

    static void DrawFixMeBoxWithIcon(string message, MessageType messageType, string buttonLabel, System.Action onFix)
    {
        Texture icon = messageType switch
        {
            MessageType.Info => CoreEditorStyles.iconInfo,
            MessageType.Warning => CoreEditorStyles.iconWarn,
            MessageType.Error => CoreEditorStyles.iconFail,
            _ => null
        };
        CoreEditorUtils.DrawFixMeBox(new GUIContent(message, icon), buttonLabel, onFix);
    }

    internal static void DrawMissingRawMeshBufferFixMeBox(MessageType messageType)
    {
    #if UNITY_7000_0_OR_NEWER
        DrawFixMeBoxWithIcon(
            k_MissingRawMeshBufferMessage,
            messageType,
            "Open",
            () => GraphicsSettingsInspectorUtility.OpenAndScrollToElement(nameof(DefaultMeshBufferTarget)));
    #endif
    }

    internal static void DrawProbeAtlasFixMeBox(string message, MessageType messageType, UniversalRenderPipelineAsset targetAsset)
    {
        if (targetAsset != null)
        {
            DrawFixMeBoxWithIcon(
                message,
                messageType,
                "Select",
                () =>
                {
                    Selection.activeObject = targetAsset;
                    EditorGUIUtility.PingObject(targetAsset);
                });
        }
        else
        {
            EditorGUILayout.HelpBox(message, messageType);
        }
    }

    static bool ContainsRenderer(UniversalRenderPipelineAsset asset, UniversalRendererData rendererData)
    {
        if (asset == null || rendererData == null)
            return false;

        var renderers = asset.rendererDataList;
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] == rendererData)
                return true;
        }
        return false;
    }

    static UniversalRenderPipelineAsset ResolveTargetURPAsset(UniversalRendererData rendererData)
    {
        var activeAsset = ScreenSpacePathTracingAccumulation.GetActiveURPAsset();
        if (rendererData == null)
            return activeAsset;

        if (ContainsRenderer(activeAsset, rendererData))
            return activeAsset;

        using (UnityEngine.Pool.ListPool<UniversalRenderPipelineAsset>.Get(out var urpAssets))
        {
            if (EditorUserBuildSettings.activeBuildTarget.TryGetRenderPipelineAssets(urpAssets))
            {
                for (int i = 0; i < urpAssets.Count; i++)
                {
                    var candidate = urpAssets[i];
                    if (ContainsRenderer(candidate, rendererData))
                        return candidate;
                }
            }
        }

        return activeAsset;
    }

    // Read-only status under the Backend dropdown.
    // Whether "Ray Tracing" BVH is usable and active.
    static void DrawRayTracingStatus(bool computeBackend, bool missingComputeShaders, UniversalRendererData rendererData, bool tileOnlyMode)
    {
        if (!computeBackend)
        {
            EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Not Supported"));
            return;
        }

        if (tileOnlyMode)
        {
            EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Disabled"));
            return;
        }

    #if !UNITY_6000_7_OR_NEWER
        EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Not Supported"));
        EditorGUILayout.HelpBox(k_UnsupportedUnityVersionMessage, MessageType.Info);
        return;
    #else
        if (rendererData != null)
        {
            if (!ScreenSpacePathTracingAccumulation.IsClusteredRenderingMode(rendererData.renderingMode))
            {
                EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Not Supported"));
                EditorGUILayout.HelpBox(k_NonClusteredBackendMessage, MessageType.Info);
                return;
            }

            var targetAsset = ResolveTargetURPAsset(rendererData);
            if (!ScreenSpacePathTracingAccumulation.HasProbeAtlasSupport(rendererData.renderingMode, targetAsset))
            {
                EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Disabled"));
                DrawProbeAtlasFixMeBox(k_ProbeAtlasBackendMessage, MessageType.Info, targetAsset);
                return;
            }
        }

    #if UNITY_7000_0_OR_NEWER
        if (EditorGraphicsSettings.defaultMeshBufferTarget != DefaultMeshBufferTarget.Raw)
        {
            EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Disabled"));
            DrawMissingRawMeshBufferFixMeBox(MessageType.Info);
            return;
        }
    #endif

        if (missingComputeShaders)
        {
            EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Missing Shader"));
            return;
        }

        if (!PathTracingBVH.IsInlineRayTracingSupported())
        {
            EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Not Supported on Device"));
            EditorGUILayout.HelpBox(k_UnsupportedDeviceMessage, MessageType.Warning);
            return;
        }

        if (PathTracingBVH.InitFailed)
        {
            EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Initialization Failed"));
            if (!string.IsNullOrEmpty(PathTracingBVH.FailureReason))
            {
                EditorGUILayout.HelpBox(
                    $"Ray Tracing failed to initialize ({PathTracingBVH.FailureReason}). Falling back to Screen Space only.",
                    MessageType.Warning);
            }
            return;
        }

        if (!PathTracingBVH.Ready)
        {
            EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent("Not initialized yet"));
        }
        else
        {
            EditorGUILayout.LabelField(k_RayTracingStatusLabel, new GUIContent($"{PathTracingBVH.BackendDisplayName} ({PathTracingBVH.InstanceCount} instances)"));
        }
    #if !UNITY_7000_0_OR_NEWER
        EditorGUILayout.HelpBox(k_ReadWriteMeshMessage, MessageType.Info);
    #endif
    #endif
    }

    static void Draw(SerializedProperty property, string label, string tooltip = null)
    {
        if (property == null) return;
        var content = tooltip == null ? new GUIContent(label) : new GUIContent(label, tooltip);
        EditorGUILayout.PropertyField(property, content, true);
    }
}
