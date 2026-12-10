using System.Collections.Generic;
using UnityEngine;
#if UNITY_7000_0_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif

// Per-instance material table read by the BVH shader.
//
// Layout (3 x float4 per (renderer, submesh) instance, indexed by instanceID):
//   [0] = float4(baseColor.rgb, 1)
//   [1] = float4(smoothness, metallic, 0, 0)
//   [2] = float4(emission.rgb, 0)
#if UNITY_7000_0_OR_NEWER
[NoAutoStaticsCleanup]
#endif
public static class PathTracingMaterials
{
    public const int Floats4PerRecord = 3;

    const int k_MaxInstances = 65535;

    static readonly int _BaseColorId = Shader.PropertyToID("_BaseColor");
    static readonly int _ColorId = Shader.PropertyToID("_Color");
    static readonly int _SmoothnessId = Shader.PropertyToID("_Smoothness");
    static readonly int _GlossinessId = Shader.PropertyToID("_Glossiness");
    static readonly int _MetallicId = Shader.PropertyToID("_Metallic");
    static readonly int _EmissionColorId = Shader.PropertyToID("_EmissionColor");

    static GraphicsBuffer s_Buffer;
    static readonly List<Vector4> s_Records = new List<Vector4>();
    static int s_Count;
    static bool s_Dirty = true;

    /// <summary>Buffer bound as _SSPTMaterialTable, or null before the first collect.</summary>
    public static GraphicsBuffer Buffer => s_Buffer;
    public static int Count => s_Count;
    public static bool IsDirty => s_Dirty;

    /// <summary>Start a new collect pass. Follow with Add() per instance, then EndCollect().</summary>
    public static void BeginCollect()
    {
        s_Records.Clear();
    }

    /// <summary>Reads material properties (shared by table upload and BVH dirty checks).</summary>
    public static void ReadValues(Material m, out Vector4 baseColor, out Vector4 props, out Vector4 emission)
    {
        if (m == null)
        {
            baseColor = new Vector4(0.8f, 0.8f, 0.8f, 1f);
            props = new Vector4(0.5f, 0f, 0f, 0f);
            emission = new Vector4(0f, 0f, 0f, 0f);
            return;
        }

        Color albedo = m.HasProperty(_BaseColorId) ? m.GetColor(_BaseColorId)
                     : (m.HasProperty(_ColorId) ? m.GetColor(_ColorId) : Color.white);
        if (QualitySettings.activeColorSpace == ColorSpace.Linear)
            albedo = albedo.linear;

        float smoothness = m.HasProperty(_SmoothnessId) ? m.GetFloat(_SmoothnessId)
                         : (m.HasProperty(_GlossinessId) ? m.GetFloat(_GlossinessId) : 0.5f);
        float metallic = m.HasProperty(_MetallicId) ? m.GetFloat(_MetallicId) : 0f;

        // Check _EMISSION keyword since URP may keep _EmissionColor populated when emission is disabled.
        Color emit = Color.black;
        if (m.HasProperty(_EmissionColorId) && m.IsKeywordEnabled("_EMISSION"))
            emit = m.GetColor(_EmissionColorId);

        baseColor = new Vector4(albedo.r, albedo.g, albedo.b, 1f);
        props = new Vector4(smoothness, metallic, 0f, 0f);
        emission = new Vector4(emit.r, emit.g, emit.b, 0f);
    }

    public static void Add(Material m)
    {
        if (s_Records.Count / Floats4PerRecord >= k_MaxInstances) return;
        ReadValues(m, out var baseColor, out var props, out var emission);
        s_Records.Add(baseColor);
        s_Records.Add(props);
        s_Records.Add(emission);
    }

    /// <summary>Appends pre-sampled material records without re-querying shader properties.</summary>
    public static void Add(Vector4 baseColor, Vector4 props, Vector4 emission)
    {
        if (s_Records.Count / Floats4PerRecord >= k_MaxInstances) return;
        s_Records.Add(baseColor);
        s_Records.Add(props);
        s_Records.Add(emission);
    }

    /// <summary>Uploads collected material records, reallocating only when the instance count changes.</summary>
    public static void EndCollect()
    {
        int count = s_Records.Count / Floats4PerRecord;
        if (count == 0)
            return;

        if (s_Buffer == null || s_Count != count)
        {
            PathTracingDeferredRelease.Add(s_Buffer);
            s_Buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, s_Records.Count, 16);
            s_Count = count;
        }

        s_Buffer.SetData(s_Records);
        s_Dirty = false;
    }

    /// <summary>Marks the material table as dirty.</summary>
    public static void Invalidate() => s_Dirty = true;

    public static void Release()
    {
        PathTracingDeferredRelease.Add(s_Buffer);
        s_Buffer = null;
        s_Records.Clear();
        s_Count = 0;
        s_Dirty = true;
    }
}
