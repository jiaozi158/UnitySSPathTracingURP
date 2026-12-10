#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
#if !UNITY_WEBGL && UNITY_6000_7_OR_NEWER
using UnityEngine.Rendering.UnifiedRayTracing;
#endif
using UnityEngine.Rendering.Universal;
#if UNITY_7000_0_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

// Preserves URP's UniversalGBuffer ("GBuffer") shader pass variants in builds
// when SSPT runs on Forward(+) renderers without any Deferred(+) renderer in the active URP Assets.
#if UNITY_7000_0_OR_NEWER
[NoAutoStaticsCleanup]
#endif
internal static class SSPTKeepGBufferVariants
{
    const string k_PreprocessorTypeName = "UnityEditor.Rendering.Universal.ShaderBuildPreprocessor, Unity.RenderPipelines.Universal.Editor";
    const string k_ShaderFeaturesTypeName = "UnityEditor.Rendering.Universal.ShaderFeatures";

    static readonly Type s_PreprocessorType;
    static readonly FieldInfo s_SupportedFeaturesListField;
    static readonly PropertyInfo s_SupportedFeaturesListProperty;
    static readonly Type s_ShaderFeaturesType;
    static readonly long s_DeferredShadingMask;

    static readonly FieldInfo s_PrefilteringModeField;
    static readonly Type s_PrefilteringModeType;
    static readonly object s_PrefilteringRemove;
    static readonly object s_PrefilteringSelect;

    static bool s_UnsupportedWarningLogged;

    public static bool IsSupported { get; }

    static SSPTKeepGBufferVariants()
    {
        try
        {
            s_PreprocessorType = Type.GetType(k_PreprocessorTypeName);
            if (s_PreprocessorType != null)
            {
                s_SupportedFeaturesListField = s_PreprocessorType.GetField(
                    "s_SupportedFeaturesList",
                    BindingFlags.NonPublic | BindingFlags.Static);
                s_SupportedFeaturesListProperty = s_PreprocessorType.GetProperty(
                    "supportedFeaturesList",
                    BindingFlags.Public | BindingFlags.Static);
                s_ShaderFeaturesType = s_PreprocessorType.Assembly.GetType(k_ShaderFeaturesTypeName);
                if (s_ShaderFeaturesType != null && Enum.IsDefined(s_ShaderFeaturesType, "DeferredShading"))
                    s_DeferredShadingMask = Convert.ToInt64(Enum.Parse(s_ShaderFeaturesType, "DeferredShading"));
            }

            s_PrefilteringModeField = typeof(UniversalRenderPipelineAsset).GetField(
                "m_PrefilteringModeDeferredRendering",
                BindingFlags.NonPublic | BindingFlags.Instance);
            s_PrefilteringModeType = typeof(UniversalRenderPipelineAsset).GetNestedType(
                "PrefilteringMode",
                BindingFlags.NonPublic | BindingFlags.Public);
            if (s_PrefilteringModeType != null
                && Enum.IsDefined(s_PrefilteringModeType, "Remove")
                && Enum.IsDefined(s_PrefilteringModeType, "Select"))
            {
                s_PrefilteringRemove = Enum.Parse(s_PrefilteringModeType, "Remove");
                s_PrefilteringSelect = Enum.Parse(s_PrefilteringModeType, "Select");
            }

            IsSupported = s_PreprocessorType != null
                          && s_SupportedFeaturesListField != null
                          && s_ShaderFeaturesType != null
                          && s_DeferredShadingMask != 0
                          && s_PrefilteringModeField != null
                          && s_PrefilteringModeType != null
                          && s_PrefilteringRemove != null
                          && s_PrefilteringSelect != null;
        }
        catch
        {
            IsSupported = false;
        }
    }

    internal static void ResetBuildWarnings()
    {
        s_UnsupportedWarningLogged = false;
    }

    internal static void EnsureDeferredVariantsKept()
    {
        if (!IsSupported)
        {
            if (!s_UnsupportedWarningLogged)
            {
                s_UnsupportedWarningLogged = true;
                Debug.LogWarning(
                    "Screen Space Path Tracing: Unable to access URP shader stripping internals; " +
                    "UniversalGBuffer shader variants may be stripped in Forward / Forward+ builds unless a Deferred renderer is added to the URP Asset.");
            }
            return;
        }

        if (!AnalyzeBuildAssets(out var assetsNeedingPrefilterSelect, out bool anyAssetHasDeferred))
            return;

        for (int i = 0; i < assetsNeedingPrefilterSelect.Count; i++)
            EnsureDeferredPrefilteringSelected(assetsNeedingPrefilterSelect[i]);

        if (!anyAssetHasDeferred)
            PatchSupportedFeaturesList();
    }

    static bool AnalyzeBuildAssets(out List<UniversalRenderPipelineAsset> assetsNeedingPrefilterSelect, out bool anyAssetHasDeferred)
    {
        assetsNeedingPrefilterSelect = null;
        anyAssetHasDeferred = false;

        using (UnityEngine.Pool.ListPool<UniversalRenderPipelineAsset>.Get(out var urpAssets))
        {
            if (!EditorUserBuildSettings.activeBuildTarget.TryGetRenderPipelineAssets(urpAssets) || urpAssets.Count == 0)
                return false;

            var visitedAssets = new HashSet<UniversalRenderPipelineAsset>();
            for (int i = 0; i < urpAssets.Count; i++)
            {
                var asset = urpAssets[i];
                if (asset == null || !visitedAssets.Add(asset))
                    continue;

                InspectAsset(asset, out bool assetHasDeferred, out bool assetNeedsForwardGBuffer);
                anyAssetHasDeferred |= assetHasDeferred;
                if (assetNeedsForwardGBuffer && !assetHasDeferred)
                {
                    assetsNeedingPrefilterSelect ??= new List<UniversalRenderPipelineAsset>();
                    assetsNeedingPrefilterSelect.Add(asset);
                }
            }
        }

        return assetsNeedingPrefilterSelect != null && assetsNeedingPrefilterSelect.Count > 0;
    }

#if !UNITY_WEBGL && UNITY_6000_7_OR_NEWER
    static bool HasAnyActiveBvhPathTracingInBuild()
    {
    #if UNITY_7000_0_OR_NEWER
        if (EditorGraphicsSettings.defaultMeshBufferTarget != DefaultMeshBufferTarget.Raw)
            return false;
    #endif

        using (UnityEngine.Pool.ListPool<UniversalRenderPipelineAsset>.Get(out var urpAssets))
        {
            if (!EditorUserBuildSettings.activeBuildTarget.TryGetRenderPipelineAssets(urpAssets) || urpAssets.Count == 0)
                return false;

            var visitedAssets = new HashSet<UniversalRenderPipelineAsset>();
            for (int i = 0; i < urpAssets.Count; i++)
            {
                var asset = urpAssets[i];
                if (asset == null || !visitedAssets.Add(asset))
                    continue;

                var renderers = asset.rendererDataList;
                for (int r = 0; r < renderers.Length; r++)
                {
                    if (renderers[r] is not UniversalRendererData rendererData)
                        continue;

                #if UNITY_6000_5_OR_NEWER
                    if (rendererData.tileOnlyMode)
                        continue;
                #endif

                    if (!ScreenSpacePathTracingAccumulation.IsClusteredRenderingMode(rendererData.renderingMode))
                        continue;

                    if (!ScreenSpacePathTracingAccumulation.HasProbeAtlasSupport(rendererData.renderingMode, asset))
                        continue;

                    var features = rendererData.rendererFeatures;
                    for (int f = 0; f < features.Count; f++)
                    {
                        if (features[f] is ScreenSpacePathTracingAccumulation sspt &&
                            sspt.isActive &&
                            sspt.RenderingBackendMode == ScreenSpacePathTracingAccumulation.RenderingBackend.ComputeShader)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }
#endif

    static void InspectAsset(UniversalRenderPipelineAsset asset, out bool hasDeferredRenderer, out bool needsForwardGBuffer)
    {
        hasDeferredRenderer = false;
        needsForwardGBuffer = false;

        var renderers = asset.rendererDataList;
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] is not UniversalRendererData rendererData)
                continue;

            if (IsDeferredRenderingMode(rendererData.renderingMode))
                hasDeferredRenderer = true;
            else if (HasActivePathTracing(rendererData))
                needsForwardGBuffer = true;
        }
    }

    static bool IsDeferredRenderingMode(RenderingMode mode)
    {
    #if UNITY_6000_1_OR_NEWER
        return mode == RenderingMode.Deferred || mode == RenderingMode.DeferredPlus;
    #else
        return mode == RenderingMode.Deferred;
    #endif
    }

    static bool HasActivePathTracing(UniversalRendererData rendererData)
    {
        var features = rendererData.rendererFeatures;
        for (int i = 0; i < features.Count; i++)
        {
            if (features[i] is ScreenSpacePathTracingAccumulation sspt && sspt.isActive)
                return true;
        }
        return false;
    }

    static void EnsureDeferredPrefilteringSelected(UniversalRenderPipelineAsset asset)
    {
        object currentMode = s_PrefilteringModeField.GetValue(asset);
        if (!Equals(currentMode, s_PrefilteringRemove))
            return;

        s_PrefilteringModeField.SetValue(asset, s_PrefilteringSelect);
        if (!AssetDatabase.IsAssetImportWorkerProcess())
        {
            EditorUtility.SetDirty(asset);
            AssetDatabase.SaveAssetIfDirty(asset);
        }
    }

    static void PatchSupportedFeaturesList()
    {
        if (!IsSupported || s_SupportedFeaturesListField.GetValue(null) is not IList list)
            return;

        // If called before URP's own preprocessor populated the list (e.g. standalone bundle flow),
        // reading the supportedFeaturesList property triggers URP's GatherShaderFeatures() first.
        if (list.Count == 0 && s_SupportedFeaturesListProperty != null)
            list = s_SupportedFeaturesListProperty.GetValue(null) as IList ?? list;

        for (int i = 0; i < list.Count; i++)
        {
            long current = Convert.ToInt64(list[i]);
            if ((current & s_DeferredShadingMask) == 0)
                list[i] = Enum.ToObject(s_ShaderFeaturesType, current | s_DeferredShadingMask);
        }
    }

    // Inspector fallback used only if future URP versions break reflection (IsSupported == false).
    internal static bool NeedsManualDeferredRendererFallback(UniversalRendererData rendererData)
    {
        if (IsSupported || rendererData == null || IsDeferredRenderingMode(rendererData.renderingMode))
            return false;

        if (!HasActivePathTracing(rendererData))
            return false;

        using (UnityEngine.Pool.ListPool<UniversalRenderPipelineAsset>.Get(out var urpAssets))
        {
            if (!EditorUserBuildSettings.activeBuildTarget.TryGetRenderPipelineAssets(urpAssets) || urpAssets.Count == 0)
                return false;

            var visited = new HashSet<UniversalRenderPipelineAsset>();
            for (int i = 0; i < urpAssets.Count; i++)
            {
                var asset = urpAssets[i];
                if (asset == null || !visited.Add(asset))
                    continue;

                InspectAsset(asset, out bool hasDeferred, out _);
                if (hasDeferred)
                    return false;
            }
        }

        return true;
    }

    internal static void AddFallbackDeferredRenderer(UniversalRendererData currentRenderer)
    {
        if (currentRenderer == null)
            return;

        using (UnityEngine.Pool.ListPool<UniversalRenderPipelineAsset>.Get(out var urpAssets))
        {
            if (!EditorUserBuildSettings.activeBuildTarget.TryGetRenderPipelineAssets(urpAssets))
                return;

            UniversalRenderPipelineAsset targetAsset = null;
            var visited = new HashSet<UniversalRenderPipelineAsset>();
            for (int i = 0; i < urpAssets.Count; i++)
            {
                var asset = urpAssets[i];
                if (asset == null || !visited.Add(asset))
                    continue;

                var renderers = asset.rendererDataList;
                for (int r = 0; r < renderers.Length; r++)
                {
                    if (renderers[r] == currentRenderer)
                    {
                        targetAsset = asset;
                        break;
                    }
                }
                if (targetAsset != null)
                    break;
            }

            if (targetAsset == null)
                return;

            string dir = System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(targetAsset));
            if (string.IsNullOrEmpty(dir))
                dir = "Assets";

            var fallbackRenderer = ScriptableObject.CreateInstance<UniversalRendererData>();
            fallbackRenderer.renderingMode = RenderingMode.Deferred;
            string assetPath = AssetDatabase.GenerateUniqueAssetPath(System.IO.Path.Combine(dir, "SSPT_DeferredFallbackRenderer.asset").Replace('\\', '/'));
            AssetDatabase.CreateAsset(fallbackRenderer, assetPath);

            var serializedAsset = new SerializedObject(targetAsset);
            var listProp = serializedAsset.FindProperty("m_RendererDataList");
            if (listProp != null && listProp.isArray)
            {
                int idx = listProp.arraySize;
                listProp.InsertArrayElementAtIndex(idx);
                listProp.GetArrayElementAtIndex(idx).objectReferenceValue = fallbackRenderer;
                serializedAsset.ApplyModifiedProperties();
            }

            AssetDatabase.SaveAssets();
        }
    }

#if UNITY_6000_0_OR_NEWER
    sealed class SSPTBuildPreprocessor : IPreprocessBuildWithContext
    {
        // Must match IPreprocessBuildWithContext (same phase as URP's ShaderBuildPreprocessor, callbackOrder == 0)
        // because URP clears and recomputes s_SupportedFeaturesList and m_PrefilteringModeDeferredRendering there.
        public int callbackOrder => 10;

        public void OnPreprocessBuild(BuildCallbackContext ctx)
        {
            ResetBuildWarnings();
            EnsureDeferredVariantsKept();
        }
    }
#else
    sealed class SSPTBuildPreprocessor : IPreprocessBuildWithReport
    {
        // Strictly after URP's ShaderBuildPreprocessor (callbackOrder == 0).
        public int callbackOrder => 10;

        public void OnPreprocessBuild(BuildReport report)
        {
            ResetBuildWarnings();
            EnsureDeferredVariantsKept();
        }
    }
#endif

    sealed class SSPTShaderPreprocessor : IPreprocessShaders
    {
        // Strictly after URP's UpdateShaderPrefilteringDataBeforeBuild (-100) and before ShaderScriptableStripper (0).
        public int callbackOrder => -50;
        bool m_VerifiedBeforeShaderStrip;

        public SSPTShaderPreprocessor()
        {
            EnsureDeferredVariantsKept();
        }

        public void OnProcessShader(Shader shader, ShaderSnippetData snippet, IList<ShaderCompilerData> data)
        {
            if (m_VerifiedBeforeShaderStrip)
                return;

            m_VerifiedBeforeShaderStrip = true;
            if (AnalyzeBuildAssets(out _, out bool anyAssetHasDeferred) && !anyAssetHasDeferred)
                PatchSupportedFeaturesList();
        }
    }

    static bool ShouldStripBvhComputeShaders()
    {
    #if UNITY_WEBGL || !UNITY_6000_7_OR_NEWER
        return true;
    #else
        return !HasAnyActiveBvhPathTracingInBuild();
    #endif
    }

    sealed class SSPTComputeShaderPreprocessor : IPreprocessComputeShaders
    {
        public int callbackOrder => 0;

        bool m_Initialized;
        bool m_StripBvhCompute;
        bool m_NeedsOctOn;
        bool m_NeedsOctOff;

        void EnsureInitialized()
        {
            if (m_Initialized)
                return;

            m_Initialized = true;
            m_StripBvhCompute = ShouldStripBvhComputeShaders();
            if (!m_StripBvhCompute)
                GetRequiredGbufferNormalsOctStates(out m_NeedsOctOn, out m_NeedsOctOff);
        }

        public void OnProcessComputeShader(ComputeShader shader, string kernelName, IList<ShaderCompilerData> data)
        {
            if (shader == null || data == null || data.Count == 0)
                return;

            if (shader.name != "ScreenSpacePathTracing" && shader.name != "PathTracingMeshCopy")
                return;

            EnsureInitialized();

            if (m_StripBvhCompute)
            {
                data.Clear();
                return;
            }

            if (shader.name != "ScreenSpacePathTracing")
                return;

            if ((!m_NeedsOctOn && !m_NeedsOctOff) || (m_NeedsOctOn && m_NeedsOctOff))
                return;

            var octKeyword = new ShaderKeyword("_GBUFFER_NORMALS_OCT");
            for (int i = data.Count - 1; i >= 0; i--)
            {
                bool hasOct = data[i].shaderKeywordSet.IsEnabled(octKeyword);
                if ((hasOct && !m_NeedsOctOn) || (!hasOct && !m_NeedsOctOff))
                    data.RemoveAt(i);
            }
        }
    }

    static void GetRequiredGbufferNormalsOctStates(out bool needsOctOn, out bool needsOctOff)
    {
        needsOctOn = false;
        needsOctOff = false;

        using (UnityEngine.Pool.ListPool<UniversalRenderPipelineAsset>.Get(out var urpAssets))
        {
            if (!EditorUserBuildSettings.activeBuildTarget.TryGetRenderPipelineAssets(urpAssets) || urpAssets.Count == 0)
                return;

            var visited = new HashSet<UniversalRenderPipelineAsset>();
            for (int i = 0; i < urpAssets.Count; i++)
            {
                var asset = urpAssets[i];
                if (asset == null || !visited.Add(asset))
                    continue;

                var renderers = asset.rendererDataList;
                for (int r = 0; r < renderers.Length; r++)
                {
                    if (renderers[r] is not UniversalRendererData rendererData || !HasActivePathTracing(rendererData))
                        continue;

                    if (IsDeferredRenderingMode(rendererData.renderingMode))
                    {
                        if (rendererData.accurateGbufferNormals)
                            needsOctOn = true;
                        else
                            needsOctOff = true;
                    }
                    else
                    {
                        // ForwardGBufferPass writes signed-normal R8G8B8A8_SNorm / R16G16B16A16_SFloat without octahedron encoding.
                        needsOctOff = true;
                    }
                }
            }
        }
    }

#if !UNITY_WEBGL && UNITY_6000_7_OR_NEWER
    sealed class SSPTRayTracingResourcesStripper : IRenderPipelineGraphicsSettingsStripper<RayTracingRenderPipelineResources>
    {
        public bool active => true;

        public bool CanRemoveSettings(RayTracingRenderPipelineResources settings)
        {
            return !HasAnyActiveBvhPathTracingInBuild();
        }
    }
#endif
}
#endif
