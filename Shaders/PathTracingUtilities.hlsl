#ifndef URP_SCREEN_SPACE_PATH_TRACING_UTILITIES_HLSL
#define URP_SCREEN_SPACE_PATH_TRACING_UTILITIES_HLSL

#if UNITY_VERSION >= 60030000
// Controls if the current URP renderer supports Reflection Probe Rotation.
float _ReflectionProbeRotation;
#endif

#if UNITY_VERSION >= 60070000
// Avoid a potential Shader Keyword Issue related to some Unity versions.
// See "https://discussions.unity.com/t/urp-reflection-probe-rotation-is-broken-in-all-builds-due-to-missing-variants/1707719"
#define _REFLECTION_PROBE_BOX_PROJECTION 1
// Reuse "REFLECTION_PROBE_ROTATION_KEYWORD_DECLARED" in URP 17.7 to check Reflection Probe Rotation suppport.
#define REFLECTION_PROBE_ROTATION_KEYWORD_DECLARED 1
#define REFLECTION_PROBE_ROTATION (_ReflectionProbeRotation > 0.5)
#endif

#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/SpaceTransforms.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/BSDF.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/BRDF.hlsl"

#include "./PathTracingConfig.hlsl" // Screen Space Path Tracing Configuration
#include "./PathTracingInput.hlsl"
#include "./PathTracingFallback.hlsl" // Reflection Probes Sampling


#ifndef kDieletricSpec
#define kDieletricSpec half4(0.04, 0.04, 0.04, 1.0 - 0.04) // standard dielectric reflectivity coef at incident angle (= 4%)
#endif

#ifdef _SUPPORT_REFRACTION
#define _SupportRefraction true
#else
#define _SupportRefraction false
#endif

// position  : world space ray origin
// direction : world space ray direction
// energy    : color of the ray (no more than 1.0)
struct Ray
{
    float3 position;
    half3  direction;
    half3  energy;
};

// position  : world space hit position
// distance  : distance that ray travels
// ...       : surfaceData of hit position
struct RayHit
{
    float3 position;
    float  distance;
    half3  albedo; // diffuse color or transmission tint
    half3  specular;
    half3  normal;
    half3  emission;
    half   smoothness;
    half   ior;
    half   insideObject; // inside refraction object
    half   bias;
    float  missReason;   // 0 = hit, 1 = left screen space, 2 = steps exhausted
};

// position : the intersection between Ray and Scene.
// distance : the distance from Ray's starting position to intersection.
// normal   : the normal direction of the intersection.
// ...      : material information from GBuffer.
RayHit InitializeRayHit()
{
    RayHit rayHit;
    rayHit.position = float3(0.0, 0.0, 0.0);
    rayHit.distance = REAL_EPS;
    rayHit.albedo = half3(0.0, 0.0, 0.0);
    rayHit.specular = half3(0.0, 0.0, 0.0);
    rayHit.normal = half3(0.0, 0.0, 0.0);
    rayHit.emission = half3(0.0, 0.0, 0.0);
    rayHit.smoothness = 0.0;
    rayHit.ior = -1.0;
    rayHit.insideObject = 0.0;
    rayHit.bias = RAY_BIAS;
    rayHit.missReason = 2.0;
    return rayHit;
}

uint UnpackMaterialFlags(float packedMaterialFlags)
{
    return uint((packedMaterialFlags * 255.0h) + 0.5h);
}

#if defined(_METHOD_BLUE_NOISE)
// From HDRP "RayTracingSampling.hlsl"
// This is an implementation of the method from the paper
// "A Low-Discrepancy Sampler that Distributes Monte Carlo Errors as a Blue Noise in Screen Space" by Heitz et al.
float GetBNDSequenceSample(uint2 pixelCoord, uint sampleIndex, uint sampleDimension)
{
    // wrap arguments
    pixelCoord = pixelCoord & 127;
    sampleIndex = sampleIndex & 255;
    sampleDimension = sampleDimension & 255;

    // xor index based on optimized ranking
    uint rankingIndex = (pixelCoord.x + pixelCoord.y * 128) * 8 + (sampleDimension & 7);
    uint rankedSampleIndex = sampleIndex ^ clamp((uint)(_RankingTileXSPP[uint2(rankingIndex & 127, rankingIndex / 128)] * 256.0), 0, 255);

    // fetch value in sequence
    uint value = clamp((uint)(_OwenScrambledTexture[uint2(sampleDimension, rankedSampleIndex.x)] * 256.0), 0, 255);

    // If the dimension is optimized, xor sequence value based on optimized scrambling
    uint scramblingIndex = (pixelCoord.x + pixelCoord.y * 128) * 8 + (sampleDimension & 7);
    float scramblingValue = min(_ScramblingTileXSPP[uint2(scramblingIndex & 127, scramblingIndex / 128)].x, 0.999);
    value = value ^ uint(scramblingValue * 256.0);

    // Convert to float (to avoid the same 1/256th quantization everywhere, we jitter by the pixel scramblingValue)
    return (scramblingValue + value) / 256.0;
}
#endif

// Generate a random value according to the current noise method.
float GenerateRandomValue(float2 screenUV, inout float seed)
{
    seed += 1.0;
#if defined(_METHOD_BLUE_NOISE)
    return GetBNDSequenceSample(uint2(screenUV * _ScreenSize.xy), _FrameIndex, (uint)seed);
#else
    return GenerateHashedRandomFloat(uint3(screenUV * _ScreenSize.xy, _FrameIndex + seed));
#endif
}

// Since Unity 6.6 (URP 17.6), the "_GBUFFER_NORMALS_OCT" keyword affects DepthNormals Prepass.
// See "https://github.com/AmplifyCreations/AmplifyShaderEditor-Feedback/issues/677#issuecomment-5912370799"
half3 DecodeBackNormal(half3 packedNormal)
{
#if UNITY_VERSION >= 60060000 && defined(_GBUFFER_NORMALS_OCT)
    float2 remappedOctNormalWS = Unpack888ToFloat2(packedNormal);
    float2 octNormalWS = remappedOctNormalWS.xy * 2.0 - 1.0;
    return half3(UnpackNormalOctQuadEncode(octNormalWS));
#else
    return packedNormal;
#endif
}

void HitSurfaceDataFromGBuffer(float2 screenUV, inout RayHit rayHit)
{
#if defined(_FOVEATED_RENDERING_NON_UNIFORM_RASTER)
    screenUV = (screenUV * 2.0 - 1.0) * _ScreenSize.zw;
#endif

    half4 transparentGBuffer1 = half4(0.0, 0.0, 0.0, 1.0);
    uint surfaceType = 0;
    bool isTransparentGBuffer = (rayHit.insideObject != 2.0 && _SupportRefraction);
    UNITY_BRANCH
    if (isTransparentGBuffer)
    {
        transparentGBuffer1 = SAMPLE_TEXTURE2D_X_LOD(_TransparentGBuffer1, my_point_clamp_sampler, screenUV, 0);
        surfaceType = UnpackMaterialFlags(transparentGBuffer1.a);
    }
    UNITY_BRANCH
    if (surfaceType == kSurfaceTypeRefraction && isTransparentGBuffer)
    {
        half4 transparentGBuffer0 = SAMPLE_TEXTURE2D_X_LOD(_TransparentGBuffer0, my_point_clamp_sampler, screenUV, 0);
        half4 transparentGBuffer2 = SAMPLE_TEXTURE2D_X_LOD(_TransparentGBuffer2, my_point_clamp_sampler, screenUV, 0);
        
        uint materialFlags = UnpackMaterialFlags(transparentGBuffer0.a);
        bool isSpecularSetup = (materialFlags & kMaterialFlagSpecularSetup) != 0;
        
        rayHit.albedo = transparentGBuffer0.rgb;
        rayHit.ior = isSpecularSetup ? (transparentGBuffer1.r * 2.0h + 1.0h) : max(1.0h, (transparentGBuffer1.r - (10.0h / 255.0h)) * (2.0h / 0.96h) + 1.0h);
        //rayHit.ior = isSpecularSetup ? (transparentGBuffer1.r * 2.0h + 1.0h) : transparentGBuffer1.r * 2.0h + 0.921875h;
        rayHit.specular = kDieletricSpec.rgb; // IorToF0(rayHit.ior);
        rayHit.normal = transparentGBuffer2.rgb;
        
    #if defined(_GBUFFER_NORMALS_OCT)
        float2 remappedOctNormalWS = Unpack888ToFloat2(rayHit.normal);                      // values between [ 0, +1]
        float2 octNormalWS = remappedOctNormalWS.xy * 2.0 - 1.0;                            // values between [-1, +1]
        rayHit.normal = half3(UnpackNormalOctQuadEncode(octNormalWS));                      // values between [-1, +1]
    #endif

        UNITY_BRANCH
        if (rayHit.insideObject == 1.0)
        {
            half3 backNormal = half3(0.0, 0.0, 0.0);
            UNITY_BRANCH
            if (_BackDepthEnabled == 2.0)
            {
                backNormal = SAMPLE_TEXTURE2D_X_LOD(_CameraBackNormalsTexture, my_point_clamp_sampler, screenUV, 0).rgb;
                if (any(backNormal))
                    rayHit.normal = -DecodeBackNormal(backNormal);
                else
                    rayHit.normal = -rayHit.normal;
            }
            else
                rayHit.normal = -rayHit.normal;
        }
        rayHit.smoothness = transparentGBuffer2.a;
        rayHit.emission = half3(0.0, 0.0, 0.0);

        // Enter and exit object
        rayHit.insideObject = (rayHit.insideObject == 2.0) ? 0.0 : rayHit.insideObject + 1.0;
    }
    else
    {
    #if _RENDER_PASS_ENABLED // Unused
        half4 gbuffer0 = LOAD_FRAMEBUFFER_INPUT(GBUFFER0, screenUV);
        half4 gbuffer1 = LOAD_FRAMEBUFFER_INPUT(GBUFFER1, screenUV);
        half4 gbuffer2 = LOAD_FRAMEBUFFER_INPUT(GBUFFER2, screenUV);
    #else
        // Using SAMPLE_TEXTURE2D is faster than using LOAD_TEXTURE2D on iOS platforms (5% faster shader).
        // Possible reason: HLSLcc upcasts Load() operation to float, which doesn't happen for Sample()?
        half4 gbuffer0 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer0, my_point_clamp_sampler, screenUV, 0);
        half4 gbuffer1 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer1, my_point_clamp_sampler, screenUV, 0);
        half4 gbuffer2 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer2, my_point_clamp_sampler, screenUV, 0);
    #endif
        half3 gbuffer3 = SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, my_point_clamp_sampler, screenUV, 0).rgb;

        bool isForward = false;
    #if IGNORE_FORWARD_OBJECTS
        isForward = (gbuffer2.a == 0.0);
    #endif

        // URP does not clear color GBuffer (albedo & specular), only the depth & stencil.
        // This can cause smearing-like artifacts.
        UNITY_BRANCH
        if (isForward)
        {
            rayHit.albedo = half3(0.0, 0.0, 0.0);
            rayHit.specular = half3(0.0, 0.0, 0.0);
        }
        else
        {
            uint materialFlags = UnpackMaterialFlags(gbuffer0.a);
            bool isSpecularSetup = (materialFlags & kMaterialFlagSpecularSetup) != 0;
            // 0.04 is the "Dieletric Specular" (kDieletricSpec.rgb)
            rayHit.specular = isSpecularSetup ? gbuffer1.rgb : lerp(kDieletricSpec.rgb, gbuffer0.rgb, gbuffer1.r); // Specular & Metallic setup conversion
            rayHit.albedo = gbuffer0.rgb * (1.0 - ReflectivitySpecular(rayHit.specular));
        }
        rayHit.normal = gbuffer2.rgb;
        
    #if defined(_GBUFFER_NORMALS_OCT)
        float2 remappedOctNormalWS = Unpack888ToFloat2(rayHit.normal);                      // values between [ 0, +1]
        float2 octNormalWS = remappedOctNormalWS.xy * 2.0 - 1.0;                            // values between [-1, +1]
        rayHit.normal = half3(UnpackNormalOctQuadEncode(octNormalWS));                      // values between [-1, +1]
    #endif

        rayHit.emission = gbuffer3.rgb;
        rayHit.smoothness = gbuffer2.a;
        rayHit.ior = -1.0;
        rayHit.insideObject = 0.0;
    }
}
//===================================================================================================================================

// Sample a visible GGX microfacet normal (Heitz 2018) in tangent space,
bool SampleGGXVNDFMicrofacet(float2 u,
                             float3 V,
                             float3x3 localToWorld,
                             float roughness,
                         out float3 localV,
                         out float3 localH,
                         out float VdotH)
{
    if (dot(V, localToWorld[2]) <= HALF_EPS)
    {
        localV = float3(0.0, 0.0, 0.0);
        localH = float3(0.0, 0.0, 1.0);
        VdotH = 0.0;
        return false;
    }

    if (roughness < 0.001)
    {
        localV = mul(localToWorld, V);
        localH = float3(0.0, 0.0, 1.0);
        VdotH = saturate(localV.z);
        return true;
    }

    // Clamp u.x away from 1.0 to avoid NaN when "u.x" -> 1 and "cos(phi)" -> 1.
    float2 safeU = float2(clamp(u.x, 0.0, 0.9999), u.y);
    SampleGGXVisibleNormal(safeU, V, localToWorld, roughness, localV, localH, VdotH);
    return true;
}

float GGXVNDFWeight(float3 localV, float3 localL, float roughness)
{
    if (roughness < 0.001)
        return 1.0;

    float alpha2 = roughness * roughness;
    float zv = max(localV.z, HALF_EPS);
    float zl = max(abs(localL.z), HALF_EPS);

    float av = sqrt(alpha2 + (1.0 - alpha2) * zv * zv);
    float al = sqrt(alpha2 + (1.0 - alpha2) * zl * zl);

    return (zl * (zv + av)) / max(zl * av + zv * al, FLT_EPS);
}

// Dielectric GGX importance sampling via VNDF.
// Returns false if the sampled outgoing ray falls into an invalid hemisphere or back-facing hit.
bool ImportanceSampleDielectricGGXVNDF(float2 u,
                                       float roulette,
                                       half3 V,
                                       half3x3 localToWorld,
                                       half roughness,
                                       half eta,
                                   out half3 L,
                                   out half weightOverPdf,
                                   out bool isReflected)
{
    float3x3 localToWorldF = localToWorld;
    float roughnessF = roughness;

    float3 localV;
    float3 localH;
    float VdotH;
    if (!SampleGGXVNDFMicrofacet(u, V, localToWorldF, roughnessF, localV, localH, VdotH))
    {
        L = half3(0.0, 0.0, 0.0);
        weightOverPdf = 0.0h;
        isReflected = false;
        return false;
    }

    // F_FresnelDielectric expects (ior_transmitted / ior_incident).
    half fresnel = F_FresnelDielectric(rcp(eta), max((half) VdotH, HALF_EPS));
    isReflected = (roulette < fresnel);

    float3 localL = isReflected
        ? reflect(-localV, localH)
        : refract(-localV, localH, (float) eta);

    bool isValid = isReflected ? (localL.z > HALF_EPS) : (localL.z < -HALF_EPS);
    if (!isValid)
    {
        L = half3(0.0, 0.0, 0.0);
        weightOverPdf = 0.0h;
        return false;
    }

    L = (half3) normalize(mul(localL, localToWorldF));
    weightOverPdf = (half) GGXVNDFWeight(localV, localL, roughnessF);
    return true;
}

// Opaque GGX importance sampling via VNDF.
// Fresnel "F" is applied outside the function.
bool ImportanceSampleGGXVNDF(float2 u,
                             half3 V,
                             half3x3 localToWorld,
                             half roughness,
                         out half3 L,
                         out half VdotH,
                         out half weightOverPdf)
{
    float3x3 localToWorldF = localToWorld;
    float roughnessF = roughness;

    float3 localV;
    float3 localH;
    float vdh;
    if (!SampleGGXVNDFMicrofacet(u, V, localToWorldF, roughnessF, localV, localH, vdh))
    {
        L = half3(0.0, 0.0, 0.0);
        VdotH = 0.0h;
        weightOverPdf = 0.0h;
        return false;
    }

    float3 localL = reflect(-localV, localH);
    if (localL.z <= HALF_EPS)
    {
        L = half3(0.0, 0.0, 0.0);
        VdotH = 0.0h;
        weightOverPdf = 0.0h;
        return false;
    }

    L = (half3) normalize(mul(localL, localToWorldF));
    VdotH = (half) vdh;
    weightOverPdf = (half) GGXVNDFWeight(localV, localL, roughnessF);
    return true;
}

#endif