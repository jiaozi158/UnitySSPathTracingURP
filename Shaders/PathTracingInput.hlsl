#ifndef URP_SCREEN_SPACE_PATH_TRACING_INPUT_HLSL
#define URP_SCREEN_SPACE_PATH_TRACING_INPUT_HLSL

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

// Do not change, from URP's GBuffer hlsl.
//===================================================================================================================================
// Light flags (can shader graph access stencil buffer?)
#define kLightingInvalid  -1  // No dynamic lighting: can aliase any other material type as they are skipped using stencil
#define kLightingLit       1  // lit shader
#define kLightingSimpleLit 2  // Simple lit shader
#define kLightFlagSubtractiveMixedLighting    4 // The light uses subtractive mixed lighting.

// Material flags (customize Lit shader to add new lighting model?)
#define kMaterialFlagReceiveShadowsOff        1 // Does not receive dynamic shadows
#define kMaterialFlagSpecularHighlightsOff    2 // Does not receivce specular
#define kMaterialFlagSubtractiveMixedLighting 4 // The geometry uses subtractive mixed lighting
#define kMaterialFlagSpecularSetup            8 // Lit material use specular setup instead of metallic setup

// Path Tracing Surface Type flags
#define kSurfaceTypeRefraction        2

TEXTURE2D_X_HALF(_GBuffer0); // color.rgb + materialFlags.a
TEXTURE2D_X_HALF(_GBuffer1); // specular.rgb + oclusion.a
TEXTURE2D_X_HALF(_GBuffer2); // normalWS.rgb + smoothness.a
// _GBuffer3                 // indirectLighting.rgb (B10G11R11 / R16G16B16A16)

// GBuffers for transparent objects (stores the first layer only)
TEXTURE2D_X_HALF(_TransparentGBuffer0); // color.rgb + materialFlags.a
TEXTURE2D_X_HALF(_TransparentGBuffer1); // surfaceData.rgb + surfaceType.a
TEXTURE2D_X_HALF(_TransparentGBuffer2); // normalWS.rgb + smoothness.a

TEXTURE2D_X_FLOAT(_CameraDepthAttachment); // CameraTransparentDepthTexture (stores the first layer only)
SAMPLER(sampler_CameraDepthAttachment);

TEXTURE2D_X_FLOAT(_CameraBackDepthTexture);
SAMPLER(sampler_CameraBackDepthTexture);

TEXTURE2D_X_HALF(_CameraBackNormalsTexture);

// GBuffer 3 is the current render target, which means inaccessible.
// It's also the Emission GBuffer when there's no lighting in scene.
//TEXTURE2D_X(_BlitTexture);   // indirectLighting.rgb (B10G11R11 / R16G16B16A16)

SAMPLER(my_point_clamp_sampler);

#if _RENDER_PASS_ENABLED

#define GBUFFER0 0
#define GBUFFER1 1
#define GBUFFER2 2

FRAMEBUFFER_INPUT_HALF(GBUFFER0);
FRAMEBUFFER_INPUT_HALF(GBUFFER1);
FRAMEBUFFER_INPUT_HALF(GBUFFER2);
#endif

// Scene ambient SH coefficients uploaded per-frame for direct lighting extraction (matching UnitySSGIURP).
real4 sspt_SHAr;
real4 sspt_SHAg;
real4 sspt_SHAb;
real4 sspt_SHBr;
real4 sspt_SHBg;
real4 sspt_SHBb;
real4 sspt_SHC;

half3 SSPTEvaluateAmbientProbe(half3 normalWS)
{
    // Linear + constant polynomial terms
    half3 res = SHEvalLinearL0L1(normalWS, sspt_SHAr, sspt_SHAg, sspt_SHAb);

    // Quadratic polynomials
    res += SHEvalLinearL2(normalWS, sspt_SHBr, sspt_SHBg, sspt_SHBb, sspt_SHC);

    return res;
}

#if UNITY_VERSION >= 202310
#if defined(PROBE_VOLUMES_L1) || defined(PROBE_VOLUMES_L2)
#include "Packages/com.unity.render-pipelines.core/Runtime/Lighting/ProbeVolume/ProbeVolume.hlsl"

void SSPTEvaluateAdaptiveProbeVolume(in float3 posWS, in half3 normalWS, in half3 viewDir, in float2 positionSS, in uint renderingLayer,
    out half3 bakeDiffuseLighting, out half4 probeOcclusion)
{
    bakeDiffuseLighting = half3(0.0, 0.0, 0.0);

#if UNITY_VERSION >= 202330
    posWS = AddNoiseToSamplingPosition(posWS, positionSS, viewDir);
#else
    posWS = AddNoiseToSamplingPosition(posWS, positionSS);
#endif

#if UNITY_VERSION >= 60000000
    APVSample apvSample = SampleAPV(posWS, normalWS, renderingLayer, viewDir);
#else
    APVSample apvSample = SampleAPV(posWS, normalWS, viewDir);
#endif

#ifdef USE_APV_PROBE_OCCLUSION
    probeOcclusion = apvSample.probeOcclusion;
#else
    probeOcclusion = 1;
#endif

    if (apvSample.status != APV_SAMPLE_STATUS_INVALID)
        EvaluateAdaptiveProbeVolume(apvSample, normalWS, bakeDiffuseLighting);
    else
        bakeDiffuseLighting = SSPTEvaluateAmbientProbe(normalWS);
}
#endif
#endif

half3 SSPTSampleProbeVolumePixel(in float3 absolutePositionWS, in float3 normalWS, in float3 viewDir, in float2 screenUV, out half4 probeOcclusion)
{
    probeOcclusion = 1.0;

#if defined(EVALUATE_SH_VERTEX) || defined(EVALUATE_SH_MIXED)
    return half3(0.0, 0.0, 0.0);
#elif defined(PROBE_VOLUMES_L1) || defined(PROBE_VOLUMES_L2)
    half3 bakedGI;
    if (_EnableProbeVolumes)
    {
        uint meshRenderingLayer = 0xFFFFFFFF; // RenderingLayerMask.Everything

        SSPTEvaluateAdaptiveProbeVolume(absolutePositionWS, normalWS, viewDir, screenUV * _ScreenSize.xy, meshRenderingLayer, bakedGI, probeOcclusion);
    }
    else
    {
        bakedGI = SSPTEvaluateAmbientProbe(normalWS);
    }
#ifdef UNITY_COLORSPACE_GAMMA
    bakedGI = LinearToSRGB(bakedGI);
#endif
    return bakedGI;
#else
    return half3(0.0, 0.0, 0.0);
#endif
}

half3 SSPTEvaluateAmbientProbeSRGB(half3 normalWS)
{
    half3 res = SSPTEvaluateAmbientProbe(normalWS);
#ifdef UNITY_COLORSPACE_GAMMA
    res = LinearToSRGB(res);
#endif
    return res;
}

#endif