#ifndef URP_SCREEN_SPACE_PATH_TRACING_FALLBACK_HLSL
#define URP_SCREEN_SPACE_PATH_TRACING_FALLBACK_HLSL

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GlobalIllumination.hlsl"

half3 BoxProjectedDirection(half3 reflectVector, float3 positionWS, float3 probePosition, half3 boxMin, half3 boxMax)
{
    float3 factors = ((reflectVector > 0 ? boxMax : boxMin) - positionWS) * rcp(reflectVector);
    float scalar = min(min(factors.x, factors.y), factors.z);
    half3 sampleVector = reflectVector * scalar + (positionWS - probePosition);
    return sampleVector;
}

float3 RotateProbePointIfNeeded(float3 positionWS, float3 boxMin, float3 boxMax, float4 probeRotation)
{
    float3 result = positionWS;
#if UNITY_VERSION >= 60030000
    if (_ReflectionProbeRotation > 0.5)
    {
        float3 probeCenter = (boxMin + boxMax) * 0.5;
        result = RotateVectorByQuat(probeRotation, positionWS - probeCenter) + probeCenter;
    }
#endif
    return result;
}

half3 BoxProjectedDirectionWithRotation(half3 reflectVector, float3 rotatedPosWS, float3 probePosition, half3 boxMin, half3 boxMax, float4 probeRotation)
{
    half3 result;
#if UNITY_VERSION >= 60030000
    if (_ReflectionProbeRotation > 0.5)
    {
        half3 rotReflectVector = RotateVectorByQuat(probeRotation, reflectVector);
        half3 dir = BoxProjectedDirection(rotReflectVector, rotatedPosWS, probePosition, boxMin, boxMax);
        float4 inverseRotation = float4(-probeRotation.xyz, probeRotation.w);
        result = RotateVectorByQuat(inverseRotation, dir);
    }
    else
#endif
    {
        result = BoxProjectedDirection(reflectVector, rotatedPosWS, probePosition, boxMin, boxMax);
    }
    return result;
}

// Forward+ Reflection Probe Atlas
// _FP_REFL_PROBE_ATLAS is this package's own material keyword (fragment path). A .urtshader has no
// material, so it declares URP's global keyword instead -- accept either one.
#if defined(_FP_REFL_PROBE_ATLAS) || defined(_REFLECTION_PROBE_ATLAS)

#if UNITY_VERSION >= 60070000

// URP 17.7+ moved Forward+ parameters into GlobalShaderVariables.hlsl and switched cluster buffers
// to StructuredBuffer<uint>. Reuse URP's own sampling helper.
half3 SampleReflectionProbesAtlas(half3 reflectVector, float3 positionWS, half mipLevel, float2 normalizedScreenSpaceUV)
{
    // Invert URP's perceptual-roughness-to-mip quadratic so the requested mip is sampled directly.
    half k = saturate(max(mipLevel, 1.0) / UNITY_SPECCUBE_LOD_STEPS);
    half perceptualRoughness = (1.7 - sqrt(max(2.89 - 2.8 * k, 0.0))) / 1.4;
    return CalculateIrradianceFromReflectionProbes(reflectVector, positionWS, perceptualRoughness, normalizedScreenSpaceUV);
}

#else

#if !USE_CLUSTER_LIGHT_LOOP
// MAX_VISIBLE_LIGHTS is moved to URP-config package (configurable by users) starts from 2023.3.
#if UNITY_VERSION < 202330

// Must match: UniversalRenderPipeline.maxVisibleAdditionalLights
#if defined(SHADER_API_MOBILE) && (defined(SHADER_API_GLES) || defined(SHADER_API_GLES30))
#define MAX_VISIBLE_LIGHTS 16
#elif defined(SHADER_API_MOBILE) || (defined(SHADER_API_GLCORE) && !defined(SHADER_API_SWITCH)) || defined(SHADER_API_GLES) || defined(SHADER_API_GLES3) // Workaround because SHADER_API_GLCORE is also defined when SHADER_API_SWITCH is
#define MAX_VISIBLE_LIGHTS 32
#else
#define MAX_VISIBLE_LIGHTS 256
#endif

#endif

// Match with values in UniversalRenderPipeline.cs
#define MAX_ZBIN_VEC4S 1024
#if MAX_VISIBLE_LIGHTS <= 32
#define MAX_LIGHTS_PER_TILE 32
#define MAX_TILE_VEC4S 1024
#else
#define MAX_LIGHTS_PER_TILE MAX_VISIBLE_LIGHTS
#define MAX_TILE_VEC4S 4096
#endif

#ifndef MAX_REFLECTION_PROBES
#define MAX_REFLECTION_PROBES (min(MAX_VISIBLE_LIGHTS, 64))
#endif

// The name of ZBinBuffer is different between 2022.x and 2023.x
#if UNITY_VERSION >= 202310
CBUFFER_START(urp_ZBinBuffer) // 2023.x
float4 urp_ZBins[MAX_ZBIN_VEC4S];
CBUFFER_END
#define URP_ZBins urp_ZBins
#else
CBUFFER_START(URP_ZBinBuffer) // 2022.x
float4 URP_ZBins[MAX_ZBIN_VEC4S];
CBUFFER_END
#define urp_ZBins URP_ZBins
#endif

CBUFFER_START(urp_TileBuffer)
float4 urp_Tiles[MAX_TILE_VEC4S];
CBUFFER_END

TEXTURE2D(urp_ReflProbes_Atlas);
SAMPLER(samplerurp_ReflProbes_Atlas);
float urp_ReflProbes_Count;

//half4 _GlossyEnvironmentCubeMap_HDR;
//TEXTURE2D(_GlossyEnvironmentCubeMap);
//SAMPLER(sampler_GlossyEnvironmentCubeMap);

#ifndef SHADER_API_GLES3
CBUFFER_START(urp_ReflectionProbeBuffer)
#endif
//half4 urp_ReflProbes_HDR[MAX_REFLECTION_PROBES];
float4 urp_ReflProbes_BoxMax[MAX_REFLECTION_PROBES];          // w contains the blend distance
float4 urp_ReflProbes_BoxMin[MAX_REFLECTION_PROBES];          // w contains the importance
float4 urp_ReflProbes_ProbePosition[MAX_REFLECTION_PROBES];   // w is positive for box projection, |w| is max mip level
float4 urp_ReflProbes_MipScaleOffset[MAX_REFLECTION_PROBES * 7];
#if UNITY_VERSION >= 60030000
float4 urp_ReflProbes_Rotation[MAX_REFLECTION_PROBES];
#endif
#ifndef SHADER_API_GLES3
CBUFFER_END
#endif

#if UNITY_VERSION < 60070000
float4 _FPParams0;
float4 _FPParams1;
float4 _FPParams2;
#endif

#define URP_FP_ZBIN_SCALE (_FPParams0.x)
#define URP_FP_ZBIN_OFFSET (_FPParams0.y)
#define URP_FP_PROBES_BEGIN ((uint)_FPParams0.z)
// Directional lights would be in all clusters, so they don't go into the cluster structure.
// Instead, they are stored first in the light buffer.
#define URP_FP_DIRECTIONAL_LIGHTS_COUNT ((uint)_FPParams0.w)

// Scale from screen-space UV [0, 1] to tile coordinates [0, tile resolution].
#define URP_FP_TILE_SCALE ((float2)_FPParams1.xy)
#define URP_FP_TILE_COUNT_X ((uint)_FPParams1.z)
#define URP_FP_WORDS_PER_TILE ((uint)_FPParams1.w)

#define URP_FP_ZBIN_COUNT ((uint)_FPParams2.x)
#define URP_FP_TILE_COUNT ((uint)_FPParams2.y)

// Debug switches for disabling parts of the algorithm. Not implemented for mobile.
#define URP_FP_DISABLE_ZBINNING 0
#define URP_FP_DISABLE_TILING 0

struct ClusterIterator
{
    uint tileOffset;
    uint zBinOffset;
    uint tileMask;
    // Stores the next light index in first 16 bits, and the max light index in the last 16 bits.
    uint entityIndexNextMax;
};

// internal
ClusterIterator ClusterInit(float2 normalizedScreenSpaceUV, float3 positionWS, int headerIndex)
{
    ClusterIterator state = (ClusterIterator)0;

    uint2 tileId = uint2(normalizedScreenSpaceUV * URP_FP_TILE_SCALE);
    state.tileOffset = tileId.y * URP_FP_TILE_COUNT_X + tileId.x;
#if defined(USING_STEREO_MATRICES)
    state.tileOffset += URP_FP_TILE_COUNT * unity_StereoEyeIndex;
#endif
    state.tileOffset *= URP_FP_WORDS_PER_TILE;

    float viewZ = dot(GetViewForwardDir(), positionWS - GetCameraPositionWS());
    uint zBinBaseIndex = (uint)((IsPerspectiveProjection() ? log2(viewZ) : viewZ) * URP_FP_ZBIN_SCALE + URP_FP_ZBIN_OFFSET);
#if defined(USING_STEREO_MATRICES)
    zBinBaseIndex += URP_FP_ZBIN_COUNT * unity_StereoEyeIndex;
#endif
    zBinBaseIndex = min(4*MAX_ZBIN_VEC4S - 1, zBinBaseIndex) * (2 + URP_FP_WORDS_PER_TILE);

    uint zBinHeaderIndex = zBinBaseIndex + headerIndex;
    state.zBinOffset = zBinBaseIndex + 2;

#if !URP_FP_DISABLE_ZBINNING
    uint header = Select4(asuint(urp_ZBins[zBinHeaderIndex / 4]), zBinHeaderIndex % 4);
#else
    uint header = headerIndex == 0 ? ((URP_FP_PROBES_BEGIN - 1) << 16) : (((URP_FP_WORDS_PER_TILE * 32 - 1) << 16) | URP_FP_PROBES_BEGIN);
#endif
#if MAX_LIGHTS_PER_TILE > 32
    state.entityIndexNextMax = header;
#else
    uint tileIndex = state.tileOffset;
    uint zBinIndex = state.zBinOffset;
    if (URP_FP_WORDS_PER_TILE > 0)
    {
        state.tileMask =
            Select4(asuint(urp_Tiles[tileIndex / 4]), tileIndex % 4) &
            Select4(asuint(urp_ZBins[zBinIndex / 4]), zBinIndex % 4) &
            (0xFFFFFFFFu << (header & 0x1F)) & (0xFFFFFFFFu >> (31 - (header >> 16)));
    }
#endif

    return state;
}

// internal
bool ClusterNext(inout ClusterIterator it, out uint entityIndex)
{
#if MAX_LIGHTS_PER_TILE > 32
    uint maxIndex = it.entityIndexNextMax >> 16;
    while (it.tileMask == 0 && (it.entityIndexNextMax & 0xFFFF) <= maxIndex)
    {
        // Extract the lower 16 bits and shift by 5 to divide by 32.
        uint wordIndex = ((it.entityIndexNextMax & 0xFFFF) >> 5);
        uint tileIndex = it.tileOffset + wordIndex;
        uint zBinIndex = it.zBinOffset + wordIndex;
        it.tileMask =
#if !URP_FP_DISABLE_TILING
            Select4(asuint(urp_Tiles[tileIndex / 4]), tileIndex % 4) &
#endif
#if !URP_FP_DISABLE_ZBINNING
            Select4(asuint(urp_ZBins[zBinIndex / 4]), zBinIndex % 4) &
#endif
            // Mask out the beginning and end of the word.
            (0xFFFFFFFFu << (it.entityIndexNextMax & 0x1F)) & (0xFFFFFFFFu >> (31 - min(31, maxIndex - wordIndex * 32)));
        // The light index can start at a non-multiple of 32, but the following iterations should always be multiples of 32.
        // So we add 32 and mask out the lower bits.
        it.entityIndexNextMax = (it.entityIndexNextMax + 32) & ~31;
    }
#endif
    bool hasNext = it.tileMask != 0;
    uint bitIndex = FIRST_BIT_LOW(it.tileMask);
    it.tileMask ^= (1 << bitIndex);
#if MAX_LIGHTS_PER_TILE > 32
    // Subtract 32 because it stores the index of the _next_ word to fetch, but we want the current.
    // The upper 16 bits and bits representing values < 32 are masked out. The latter is due to the fact that it will be
    // included in what FIRST_BIT_LOW returns.
    entityIndex = (((it.entityIndexNextMax - 32) & (0xFFFF & ~31))) + bitIndex;
#else
    entityIndex = bitIndex;
#endif
    return hasNext;
}
#endif // !USE_CLUSTER_LIGHT_LOOP

// used by Forward+
half3 SampleReflectionProbesAtlas(half3 reflectVector, float3 positionWS, half mipLevel, float2 normalizedScreenSpaceUV)
{
    half3 irradiance = half3(0.0h, 0.0h, 0.0h);

    float totalWeight = 0.0f;
    uint probeIndex;
    ClusterIterator it = ClusterInit(normalizedScreenSpaceUV, positionWS, 1);
    [loop] while (ClusterNext(it, probeIndex) && totalWeight < 0.99f && probeIndex <= 32)
    {
        probeIndex -= URP_FP_PROBES_BEGIN;

        float4 probeRotation = float4(0.0, 0.0, 0.0, 1.0);
    #if UNITY_VERSION >= 60030000
        probeRotation = urp_ReflProbes_Rotation[probeIndex];
    #endif
        float3 rotPosWS = RotateProbePointIfNeeded(positionWS, urp_ReflProbes_BoxMin[probeIndex].xyz, urp_ReflProbes_BoxMax[probeIndex].xyz, probeRotation);

        float weight = CalculateProbeWeight(rotPosWS, urp_ReflProbes_BoxMin[probeIndex], urp_ReflProbes_BoxMax[probeIndex]);
        weight = min(weight, 1.0f - totalWeight);

        half3 sampleVector = reflectVector;
//#ifdef _REFLECTION_PROBE_BOX_PROJECTION
        sampleVector = BoxProjectedDirectionWithRotation(reflectVector, rotPosWS, urp_ReflProbes_ProbePosition[probeIndex].xyz, urp_ReflProbes_BoxMin[probeIndex].xyz, urp_ReflProbes_BoxMax[probeIndex].xyz, probeRotation);
//#endif // _REFLECTION_PROBE_BOX_PROJECTION

        uint maxMip = (uint)abs(urp_ReflProbes_ProbePosition[probeIndex].w) - 1;
        half probeMip = min(mipLevel, maxMip);
        float2 uv = saturate(PackNormalOctQuadEncode(sampleVector) * 0.5 + 0.5);

        // URP already fixed the flipped reflection probes on GL platforms when using Forward+.
        // Commit: "https://github.com/Unity-Technologies/Graphics/commit/43866acc92f39d326711bda6aee9d656836de1d8"
        // You can uncomment the following lines to resolve this issue if using an old version of URP.
        
        // [GL]: Flip the uv first.
    //#if !UNITY_REVERSED_Z
        //uv.y = 1.0 - uv.y;
    //#endif

        float mip0 = floor(probeMip);
        float mip1 = mip0 + 1;
        float mipBlend = probeMip - mip0;
        float4 scaleOffset0 = urp_ReflProbes_MipScaleOffset[probeIndex * 7 + (uint)mip0];
        float4 scaleOffset1 = urp_ReflProbes_MipScaleOffset[probeIndex * 7 + (uint)mip1];

        float2 uv0 = uv * scaleOffset0.xy + scaleOffset0.zw;
        float2 uv1 = uv * scaleOffset1.xy + scaleOffset1.zw;

        // URP already fixed the flipped reflection probes on GL platforms when using Forward+.
        // Commit: "https://github.com/Unity-Technologies/Graphics/commit/43866acc92f39d326711bda6aee9d656836de1d8"
        // You can uncomment the following lines to resolve this issue if using an old version of URP.
        
        // [GL]: Flip back after applying atlas offsets.
    //#if !UNITY_REVERSED_Z
        //uv0.y = 1.0 - uv0.y;
        //uv1.y = 1.0 - uv1.y;
    //#endif

        half3 encodedIrradiance0 = half3(SAMPLE_TEXTURE2D_LOD(urp_ReflProbes_Atlas, samplerurp_ReflProbes_Atlas, uv0, 0).rgb);
        half3 encodedIrradiance1 = half3(SAMPLE_TEXTURE2D_LOD(urp_ReflProbes_Atlas, samplerurp_ReflProbes_Atlas, uv1, 0).rgb);
        //real4 hdr = urp_ReflProbes_HDR[probeIndex];
        //irradiance += weight * DecodeHDREnvironment(lerp(encodedIrradiance0, encodedIrradiance1, mipBlend), hdr);
        //totalWeight += weight;
        irradiance += weight * lerp(encodedIrradiance0, encodedIrradiance1, mipBlend);
        totalWeight += weight;
    }

    return irradiance;
}

#endif // UNITY_VERSION >= 60070000

#else // (_FP_REFL_PROBE_ATLAS)

float4 _SpecCube0_Rotation;
float4 _SpecCube1_Rotation;

// used by Forward or Deferred
half3 SampleReflectionProbesCubemap(half3 reflectVector, float3 positionWS, half mipLevel)
{
    half3 color = half3(0.0, 0.0, 0.0);
    // Check if the reflection probes are correctly set.
    if (_ProbeSet != 1.0)
        return color;
    UNITY_BRANCH
    if (_SpecCube0_ProbePosition.w > 0.0) // Box Projection Probe
    {
        float3 rotPosWS0 = RotateProbePointIfNeeded(positionWS, _SpecCube0_BoxMin.xyz, _SpecCube0_BoxMax.xyz, _SpecCube0_Rotation);
        half3 uvw = BoxProjectedDirectionWithRotation(reflectVector, rotPosWS0, _SpecCube0_ProbePosition.xyz, _SpecCube0_BoxMin.xyz, _SpecCube0_BoxMax.xyz, _SpecCube0_Rotation);
        color = DecodeHDREnvironment(SAMPLE_TEXTURECUBE_LOD(_SpecCube0, sampler_SpecCube0, uvw, mipLevel), _SpecCube0_HDR).rgb; // "mip level 1" will provide a less noisy result.
    }
    else
    {
        color = DecodeHDREnvironment(SAMPLE_TEXTURECUBE_LOD(_SpecCube0, sampler_SpecCube0, reflectVector, mipLevel), _SpecCube0_HDR).rgb;
    }

    UNITY_BRANCH
    if (_ProbeWeight > 0.0) // Probe Blending Enabled
    {
        half3 probe2Color = half3(0.0, 0.0, 0.0);
        UNITY_BRANCH
        if (_SpecCube1_ProbePosition.w > 0.0) // Box Projection Probe
        {
            float3 rotPosWS1 = RotateProbePointIfNeeded(positionWS, _SpecCube1_BoxMin.xyz, _SpecCube1_BoxMax.xyz, _SpecCube1_Rotation);
            half3 uvw = BoxProjectedDirectionWithRotation(reflectVector, rotPosWS1, _SpecCube1_ProbePosition.xyz, _SpecCube1_BoxMin.xyz, _SpecCube1_BoxMax.xyz, _SpecCube1_Rotation);
            probe2Color = DecodeHDREnvironment(SAMPLE_TEXTURECUBE_LOD(_SpecCube1, sampler_SpecCube1, uvw, mipLevel), _SpecCube1_HDR).rgb;
        }
        else
        {
            probe2Color = DecodeHDREnvironment(SAMPLE_TEXTURECUBE_LOD(_SpecCube1, sampler_SpecCube1, reflectVector, mipLevel), _SpecCube1_HDR).rgb;
        }
        // Blend the probes if necessary.
        color = lerp(color, probe2Color, _ProbeWeight).rgb;
    }
    return color;
}
#endif

half3 SampleReflectionProbes(half3 reflectVector, float3 positionWS, half mipLevel, float2 normalizedScreenSpaceUV)
{
    half3 color = half3(0.0, 0.0, 0.0);

    #if defined(_FP_REFL_PROBE_ATLAS) || defined(_REFLECTION_PROBE_ATLAS)
        color = ClampToFloat16Max(SampleReflectionProbesAtlas(reflectVector, positionWS, mipLevel, normalizedScreenSpaceUV));
    #else
        color = SampleReflectionProbesCubemap(reflectVector, positionWS, mipLevel);
    #endif
    
    // Limit the intensity of path tracing results accumulated in reflection probe
    return (_IsProbeCamera == 1.0) ? color * 0.3 : color;
}

// ---------------------------------------------------------------------------------------------
// BVH hit shading: one cluster search, two independent lookups per probe.
//
// Why two: a BVH hit is a surface we never shaded, so we have no lightmap/direct term for it.
//   * specular  -> box-projected along the reflected direction (what a mirror would see)
//   * diffuse   -> radial direction from *that probe's own centre* to the hit point. A probe
//                  captured its cubemap from its centre, so the ray centre->hit lands on the very
//                  texel that recorded this point's lighting (direct light included). Box
//                  projection is wrong here: it offsets towards the probe box, which for objects
//                  inside the room sends the ray through them onto the opposite wall.
// Both are accumulated with the same Forward+ probe weight and normalised once.
// ---------------------------------------------------------------------------------------------
#if (defined(_FP_REFL_PROBE_ATLAS) || defined(_REFLECTION_PROBE_ATLAS)) && ((UNITY_VERSION < 60070000) || USE_CLUSTER_LIGHT_LOOP)
half3 SampleProbeAtlasDir(half3 dir, uint probeIndex, half mip, uint maxMip)
{
    half clamped = min(max(mip, 1.0h), (half)maxMip);
    float2 uv = saturate(PackNormalOctQuadEncode(dir) * 0.5 + 0.5);

    float mip0 = floor(clamped);
    float mip1 = min(mip0 + 1.0, (float)maxMip);
    float mipBlend = clamped - mip0;

    float4 so0 = urp_ReflProbes_MipScaleOffset[probeIndex * 7 + (uint)mip0];
    float4 so1 = urp_ReflProbes_MipScaleOffset[probeIndex * 7 + (uint)mip1];

    half3 c0 = half3(SAMPLE_TEXTURE2D_LOD(urp_ReflProbes_Atlas, samplerurp_ReflProbes_Atlas, uv * so0.xy + so0.zw, 0).rgb);
    half3 c1 = half3(SAMPLE_TEXTURE2D_LOD(urp_ReflProbes_Atlas, samplerurp_ReflProbes_Atlas, uv * so1.xy + so1.zw, 0).rgb);
    return lerp(c0, c1, mipBlend);
}
#endif

void SampleReflectionProbesForBVH(
    half3 reflDir,
    half3 fallbackInwardDir,
    float3 hitPos,
    half specMip,
    half diffMip,
    float2 probeUV,
    out half3 outDiffProbe,
    out half3 outSpecProbe)
{
    outDiffProbe = half3(0.0, 0.0, 0.0);
    outSpecProbe = half3(0.0, 0.0, 0.0);

#if (defined(_FP_REFL_PROBE_ATLAS) || defined(_REFLECTION_PROBE_ATLAS)) && ((UNITY_VERSION < 60070000) || USE_CLUSTER_LIGHT_LOOP)
    uint probeCount = min((uint)urp_ReflProbes_Count, (uint)MAX_REFLECTION_PROBES);
    if (probeCount == 0)
        return;

    half3 diffAcc = half3(0.0, 0.0, 0.0);
    half3 specAcc = half3(0.0, 0.0, 0.0);
    float totalWeight = 0.0f;

    // Evaluate probe volumes in 3D world space so off-screen BVH hits still sample the right probe.
    [loop] for (uint i = 0; i < probeCount && totalWeight < 0.99f; i++)
    {
        float4 probeRotation = float4(0.0, 0.0, 0.0, 1.0);
    #if UNITY_VERSION >= 60030000
        probeRotation = urp_ReflProbes_Rotation[i];
    #endif
        float3 rotHitPos = RotateProbePointIfNeeded(hitPos, urp_ReflProbes_BoxMin[i].xyz, urp_ReflProbes_BoxMax[i].xyz, probeRotation);

        float weight = CalculateProbeWeight(rotHitPos, urp_ReflProbes_BoxMin[i], urp_ReflProbes_BoxMax[i]);
        weight = min(weight, 1.0f - totalWeight);
        if (weight <= 0.0f) continue;

        uint maxMip = (uint)abs(urp_ReflProbes_ProbePosition[i].w) - 1;
        float3 thisProbePos = urp_ReflProbes_ProbePosition[i].xyz;

        // Specular: box-projected along the reflected direction when box projection is enabled.
        half3 specVec = reflDir;
        if (urp_ReflProbes_ProbePosition[i].w > 0.0)
        {
            specVec = BoxProjectedDirectionWithRotation(
                reflDir, rotHitPos, thisProbePos,
                urp_ReflProbes_BoxMin[i].xyz,
                urp_ReflProbes_BoxMax[i].xyz,
                probeRotation);
        }
        specAcc += weight * SampleProbeAtlasDir(specVec, i, specMip, maxMip);

        // Diffuse: radial direction from the probe center to the hit point.
        half3 toHit = hitPos - thisProbePos;
        half3 radialDir = dot(toHit, toHit) > 1e-6 ? (half3)normalize(toHit) : fallbackInwardDir;
        diffAcc += weight * SampleProbeAtlasDir(radialDir, i, diffMip, maxMip);

        totalWeight += weight;
    }

    if (totalWeight > 1e-6f)
    {
        // Match the 0.3 attenuation applied in "SampleReflectionProbes()" during probe baking.
        half probeAtten = (_IsProbeCamera == 1.0) ? 0.3 : 1.0;

        outDiffProbe = diffAcc / totalWeight * probeAtten;
        outSpecProbe = specAcc / totalWeight * probeAtten;
    }
#else
    outDiffProbe = SampleReflectionProbes(fallbackInwardDir, hitPos, diffMip, probeUV);
    outSpecProbe = SampleReflectionProbes(reflDir, hitPos, specMip, probeUV);
#endif
}

#endif