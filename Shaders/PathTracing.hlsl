#ifndef URP_SCREEN_SPACE_PATH_TRACING_HLSL
#define URP_SCREEN_SPACE_PATH_TRACING_HLSL

#include "./PathTracingUtilities.hlsl"

#if defined(SSPT_SUPPORT_UNIFIED_RT) && (defined(UNIFIED_RT_BACKEND_COMPUTE) || defined(UNIFIED_RT_BACKEND_HARDWARE))
    #define SSPT_HAS_BVH_FALLBACK 1
    #define IsRayTracingEnabled() (_RayTracing > 0.5)
#else
    #define SSPT_HAS_BVH_FALLBACK 0
    #define IsRayTracingEnabled() (false)
#endif

// If no intersection, "rayHit.distance" will remain "REAL_EPS".
RayHit RayMarching(Ray ray, half insideObject, half dither, half3 viewDirectionWS, half sceneDistance = 0.0)
{
    RayHit rayHit = InitializeRayHit();
    
    half RdotV = dot(ray.direction, viewDirectionWS);

    // True:  The ray points to the scene objects.
    // False: The ray points to the camera plane.
    bool isFrontRay = (RdotV <= 0.0);

    // Store a frequently used material property.
    half stepSize = STEP_SIZE;

    // Adaptive exponential step size: fine near the origin, accelerating faster for grazing rays.
    half minStepSize = min(stepSize, clamp(sceneDistance * 0.002, SMALL_STEP_SIZE, MEDIUM_STEP_SIZE));
    half maxStepSize = max(stepSize * 50.0, minStepSize);
    half stepMultiplier = lerp(1.24, 1.36, Pow4(RdotV));
    half currStepSize = minStepSize;

    // Minimum thickness of scene objects without backface depth
    half marchingThickness = MARCHING_THICKNESS;

    // Initialize current ray position.
    float3 rayPositionWS = ray.position;

    // Interpolate the intersecting position using the depth difference.
    float lastDepthDiff = 0.0;
    float2 lastRayPositionNDC = ComputeNormalizedDeviceCoordinatesWithZ(ray.position, GetWorldToHClipMatrix()).xy;
    float3 lastRayPositionWS = ray.position; // avoid using 0 for the first interpolation

    bool startBinarySearch = false;
    bool wasInFrontOfObject = false;

    UNITY_LOOP
    for (int i = 1; i <= MAX_STEP; i++)
    {
        // Update current ray position.
        half stepLen = currStepSize + currStepSize * dither;
        rayPositionWS += stepLen * ray.direction;

        float3 rayPositionNDC = ComputeNormalizedDeviceCoordinatesWithZ(rayPositionWS, GetWorldToHClipMatrix());

        // Move to the next step if the current ray moves less than 1 pixel across the screen,
        if (!startBinarySearch && abs(rayPositionNDC.x - lastRayPositionNDC.x) < _BlitTexture_TexelSize.x && abs(rayPositionNDC.y - lastRayPositionNDC.y) < _BlitTexture_TexelSize.y)
        {
            currStepSize = min(currStepSize * stepMultiplier, maxStepSize);
            continue;
        }

    #if (UNITY_REVERSED_Z == 0) // OpenGL platforms
        rayPositionNDC.z = rayPositionNDC.z * 0.5 + 0.5; // -1..1 to 0..1
    #endif

        // Stop marching the ray when outside screen space.
        bool isScreenSpace = rayPositionNDC.x > 0.0 && rayPositionNDC.y > 0.0 && rayPositionNDC.x < 1.0 && rayPositionNDC.y < 1.0 ? true : false;
        if (!isScreenSpace)
            break;

        // Sample the 3-layer depth
        float deviceDepth; // z buffer (front) depth
    #if defined(_BACKFACE_TEXTURES)
        if (insideObject == 1.0 && _SupportRefraction)
            // Transparent Depth Layer 2
            deviceDepth = SAMPLE_TEXTURE2D_X_LOD(_CameraBackDepthTexture, my_point_clamp_sampler, rayPositionNDC.xy, 0).r;
        else if (insideObject == 2.0 && _SupportRefraction)
            // Opaque Depth Layer
            deviceDepth = SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture, my_point_clamp_sampler, rayPositionNDC.xy, 0).r;
        else
            // Transparent Depth Layer 1
            deviceDepth = SAMPLE_TEXTURE2D_X_LOD(_CameraDepthAttachment, my_point_clamp_sampler, rayPositionNDC.xy, 0).r;
    #else
        if (insideObject != 0.0 && _SupportRefraction)
            // Opaque Depth Layer
            deviceDepth = SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture, my_point_clamp_sampler, rayPositionNDC.xy, 0).r;
        else
            // Transparent Depth Layer 1
            deviceDepth = SAMPLE_TEXTURE2D_X_LOD(_CameraDepthAttachment, my_point_clamp_sampler, rayPositionNDC.xy, 0).r;
    #endif

        // Convert Z-Depth to Linear Eye Depth
        // Value Range: Camera Near Plane -> Camera Far Plane
        float sceneDepth = LinearEyeDepth(deviceDepth, _ZBufferParams);
        float hitDepth = LinearEyeDepth(rayPositionNDC.z, _ZBufferParams); // Non-GL (DirectX): rayPositionNDC.z is (near to far) 1..0

        // Calculate (front) depth difference
        // Positive: ray is in front of the front-faces of object.
        // Negative: ray is behind the front-faces of object.
        float depthDiff = sceneDepth - hitDepth;

        // Initialize variables
        float deviceBackDepth = 0.0; // z buffer (back) depth
        float sceneBackDepth = 0.0;

        // Calculate (back) depth difference
        // Positive: ray is in front of the back-faces of object.
        // Negative: ray is behind the back-faces of object.
        float backDepthDiff = 0.0;

        // Avoid infinite thickness for objects with no thickness (ex. Plane).
        // 1. Back-face depth value is not from sky
        // 2. Back-faces should behind Front-faces.
        bool backDepthValid = false; 
    #if defined(_BACKFACE_TEXTURES)
        if (insideObject == 1.0 && _SupportRefraction)
            deviceBackDepth = SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture, my_point_clamp_sampler, rayPositionNDC.xy, 0).r;
        else
            deviceBackDepth = SAMPLE_TEXTURE2D_X_LOD(_CameraBackDepthTexture, my_point_clamp_sampler, rayPositionNDC.xy, 0).r;
        sceneBackDepth = LinearEyeDepth(deviceBackDepth, _ZBufferParams);

        backDepthValid = (deviceBackDepth != UNITY_RAW_FAR_CLIP_VALUE) && (sceneBackDepth >= sceneDepth);

        if (backDepthValid)
            backDepthDiff = hitDepth - sceneBackDepth;
        else
            backDepthDiff = depthDiff - marchingThickness;
    #endif

        // Binary Search Sign is used to flip the ray marching direction.
        // Sign is positive : ray is in front of the actual intersection.
        // Sign is negative : ray is behind the actual intersection.
        half Sign;
        bool isBackSearch = (!isFrontRay && hitDepth > sceneBackDepth && backDepthValid);
        if (isBackSearch)
            Sign = FastSign(backDepthDiff);
        else
            Sign = FastSign(depthDiff);

        // Disable binary search:
        // 1. The ray points to the camera plane, but is in front of all objects.
        // 2. The ray leaves the camera plane, but is behind all objects.
        // 3. The ray is an outgoing (refracted) ray. (we only have 3-layer depth)
        bool cannotBinarySearch = (insideObject != 2.0) && !startBinarySearch && (isFrontRay ? hitDepth > sceneBackDepth : hitDepth < sceneDepth);

        // Start binary search when the ray is behind the actual intersection.
        startBinarySearch = !cannotBinarySearch && (startBinarySearch || (Sign == -1)) ? true : false;

        // Half the step size each time when binary search starts.
        // If the ray passes through the intersection, we flip the sign of step size.
        if (startBinarySearch)
        {
            currStepSize *= 0.5;
            currStepSize = (FastSign(currStepSize) == Sign) ? currStepSize : -currStepSize;
        }

        // Do not reflect sky, use reflection probe fallback.
        bool isSky = sceneDepth == UNITY_RAW_FAR_CLIP_VALUE ? true : false;

        // [No minimum step limit] The current implementation focuses on performance, so the ray will stop marching once it hits something.
        // Rules of ray hit:
        // 1. Ray is behind the front-faces of object. (sceneDepth <= hitDepth)
        // 2. Ray is in front of back-faces of object. (sceneBackDepth >= hitDepth) or (sceneDepth + marchingThickness >= hitDepth)
        // 3. Ray does not hit sky. (!isSky)
        bool hitSuccessful;
        bool isBackHit = false;

        // Ignore the incorrect "backDepthDiff" when objects (ex. Plane with front face only) has no thickness and blocks the backface depth rendering of objects behind it.
    #if defined(_BACKFACE_TEXTURES)
        UNITY_BRANCH
        if (backDepthValid)
        {
            // It's difficult to find the intersection of thin objects in several steps with large step sizes, so we add a minimum thickness to all objects to make it visually better.
            hitSuccessful = ((depthDiff <= 0.0) && (hitDepth <= max(sceneBackDepth, sceneDepth + abs(stepLen))) && !isSky) ? true : false;
            //hitSuccessful = !isSky && (isFrontRay && (depthDiff <= 0.1 && depthDiff >= -0.1) || !isFrontRay && (hitDepth <= max(sceneBackDepth , sceneDepth + MARCHING_THICKNESS) + 0.1 && hitDepth >= max(sceneBackDepth, sceneDepth + MARCHING_THICKNESS) - 0.1)) ? true : false;
            isBackHit = hitDepth > sceneBackDepth && Sign > 0.0;
        }
        else
    #endif
        {
            hitSuccessful = ((depthDiff <= 0.0) && (depthDiff >= -marchingThickness) && !isSky) ? true : false;
        }

        wasInFrontOfObject = (depthDiff > 0.0) ? true : wasInFrontOfObject;

        // If we find the intersection.
        if (hitSuccessful)
        {
            rayHit.position = rayPositionWS;
            rayHit.distance = length(rayPositionWS - ray.position);
            rayHit.insideObject = insideObject;

            // Lerp the world space position according to depth difference.
            // From https://baddogzz.github.io/2020/03/06/Accurate-Hit/
            // 
            // x: position from last marching
            // y: current ray marching position (successfully hit the scene)
            //           |
            // Cam->--x--|-y
            //           |
            // Using the position between "x" and "y" is more accurate than using "y" directly.
            if (Sign != FastSign(lastDepthDiff))
            {
                // Seems that interpolating screenUV is giving worse results, so do it for positionWS only.
                float interpDepthDiff = (isBackSearch) ? backDepthDiff : depthDiff;
                //rayPositionNDC.xy = lerp(lastRayPositionNDC, rayPositionNDC.xy, lastDepthDiff * rcp(lastDepthDiff - interpDepthDiff));
                rayHit.position = lerp(lastRayPositionWS, rayHit.position, lastDepthDiff * rcp(lastDepthDiff - interpDepthDiff));
            }

            // [Refraction] Project opaque intersections onto the depth surface to prevent self-intersection on the next BVH trace.
            bool isOpaqueFrontObject = !isBackHit && !(insideObject == 1.0 && _SupportRefraction);
            if (isOpaqueFrontObject)
            {
                // if (IsPerspectiveProjection()) originDepth = -TransformWorldToView(ray.position).z;
                float originDepth = TransformWorldToHClip(ray.position).w;
                
                float rayDepthDiff = hitDepth - originDepth;
                if (abs(rayDepthDiff) > REAL_EPS)
                {
                    float t = (sceneDepth - originDepth) * rcp(rayDepthDiff);
                    if (t > 0.0 && t <= 1.0)
                    {
                        rayHit.position = lerp(ray.position, rayPositionWS, t);
                        rayHit.distance = length(rayHit.position - ray.position);
                    }
                }

                // Scale ray bias with hit depth.
                rayHit.bias = max(RAY_BIAS, sceneDepth * RAY_BIAS_SCALE);
            }
            
            // Get the material data of the hit position.
            HitSurfaceDataFromGBuffer(rayPositionNDC.xy, rayHit);
            
            // Reverse the normal direction since it's a back face.
            // Reuse the front face GBuffer to save performance.
        #if defined(_BACKFACE_TEXTURES)
            if (isBackHit && _BackDepthEnabled == 2.0)
            {
                half3 backNormal = SAMPLE_TEXTURE2D_X_LOD(_CameraBackNormalsTexture, my_point_clamp_sampler, rayPositionNDC.xy, 0).rgb;
                if (any(backNormal))
                    rayHit.normal = -DecodeBackNormal(backNormal); // Accurate (refraction)
                else
                    rayHit.normal = -rayHit.normal; // Approximate
            }
            else if (isBackHit)
                rayHit.normal = -rayHit.normal; // Approximate
        #endif

            break;
        }
        // [Ray Tracing] Switch to BVH when marching behind an opaque occluder to reduce potential light leaking.
    #if defined(_BACKFACE_TEXTURES) && SSPT_HAS_BVH_FALLBACK
        else if (IsRayTracingEnabled() && insideObject == 0.0 && !startBinarySearch && !isSky &&
                 wasInFrontOfObject && i > 8 && backDepthValid && (hitDepth > sceneBackDepth + 0.05))
        {
            // Skip transparent occluders since they are excluded from BVH.
            bool isOpaqueOccluder = !_SupportRefraction ||
                (SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture, my_point_clamp_sampler, rayPositionNDC.xy, 0).r == deviceDepth);
            if (isOpaqueOccluder)
                break;
        }
    #endif
        // [Optimization] Smoothly increase stepSize as the ray travels further from its origin.
        else if (!startBinarySearch)
        {
            // As travel distance increases, gradually widen the step while clamping to maxStepSize.
            currStepSize = min(currStepSize * stepMultiplier, maxStepSize);
            marchingThickness += MARCHING_THICKNESS * 0.25;
        }

        // Update last step's depth difference.
        lastDepthDiff = (isBackSearch) ? backDepthDiff : depthDiff;
        lastRayPositionNDC = rayPositionNDC.xy;
        lastRayPositionWS = rayPositionWS.xyz;
    }
    return rayHit;
}

half3 EvaluateBRDF(inout Ray ray, inout RayHit rayHit, float3 positionWS, float2 screenUV, inout float rngSeed,
                   uint globalThreadIndex = 0, uint localThreadIndex = 0)
{
    // If the ray intersects the scene.
    if (rayHit.distance > REAL_EPS)
    {
        // Incoming Ray Direction
        half3 viewDirectionWS = -ray.direction;

        half perceptualRoughness = 1.0 - rayHit.smoothness;
        half roughness = perceptualRoughness * perceptualRoughness;

        float3x3 localToWorld = GetLocalFrame(rayHit.normal);
        float2 random = float2(GenerateRandomValue(screenUV, rngSeed), GenerateRandomValue(screenUV, rngSeed));

        // Roulette-select the ray's path.
        float roulette = GenerateRandomValue(screenUV, rngSeed);

        bool doRefraction = (rayHit.ior != -1.0);

        // Refraction Lobe
        UNITY_BRANCH
        if (doRefraction)
        {
            half eta = (rayHit.insideObject == 1.0) ? rcp(rayHit.ior) : rayHit.ior; // (air --> material) : (material --> air)

            // [Artistic] Apply some Beer-Lambert attenuation after traversing the interior.
            if (rayHit.insideObject == 2.0)
                ray.energy *= exp(-(1.0 - rayHit.albedo) * rayHit.distance * 0.2);

            half3 L;
            half  weightOverPdf;
            bool  isReflected;

            if (ImportanceSampleDielectricGGXVNDF(random, roulette, viewDirectionWS, localToWorld, roughness, eta, L, weightOverPdf, isReflected))
            {
                ray.direction = L;
                ray.energy *= weightOverPdf;

                if (isReflected)
                    rayHit.insideObject = max(0.0, rayHit.insideObject - 1.0);
                else if (rayHit.insideObject == 1.0)
                    ray.energy *= rayHit.albedo;
            }
            else
            {
                ray.energy = 0.0;
            }
        }
        // Opaque Lobe (Specular and Diffuse)
        else
        {
            half NdotV = ClampNdotV(dot(rayHit.normal, viewDirectionWS));
            half specWeight = ReflectivitySpecular(F_Schlick(rayHit.specular, NdotV));
            half diffWeight = ReflectivitySpecular(rayHit.albedo);
            half totalWeight = specWeight + diffWeight;
            half specProbability = (totalWeight > HALF_EPS) ? (specWeight / totalWeight) : 1.0h;

            // Specular
            if (roulette < specProbability)
            {
                half3 L;
                half  VdotH;
                half  weightOverPdf;

                if (ImportanceSampleGGXVNDF(random, viewDirectionWS, localToWorld, roughness, L, VdotH, weightOverPdf))
                {
                    half3 F = F_Schlick(rayHit.specular, VdotH);
                    ray.direction = L;
                    ray.energy *= rcp(specProbability) * F * weightOverPdf;
                }
                else
                {
                    ray.energy = 0.0;
                }
            }
            // Diffuse
            else
            {
                half diffProbability = 1.0 - specProbability;
                if (diffProbability > HALF_EPS)
                {
                    half3 L;
                    half  NdotL;
                    half  weightOverPdf;

                    // for Disney we still use a Cosine importance sampling, true Disney importance sampling imply a look up table
                    ImportanceSampleLambert(random, localToWorld, L, NdotL, weightOverPdf);

                    // Outgoing Ray Direction
                    ray.direction = L;

                    // For fixed luminance lighting units in URP, we don't need to do the PI division.
                #if USE_DISNEY_DIFFUSE
                    half  LdotV = saturate(dot(ray.direction, viewDirectionWS));
                    half3 brdf  = rayHit.albedo * DisneyDiffuseNoPI(NdotV, NdotL, LdotV, perceptualRoughness);
                #else
                    half3 brdf  = rayHit.albedo * LambertNoPI(); // "LambertNoPI()" is "1.0"
                #endif

                    ray.energy *= rcp(diffProbability) * brdf * weightOverPdf;
                }
                else
                {
                    ray.energy = 0.0;
                }
            }
        }

        bool isTransmitted = dot(ray.direction, rayHit.normal) < 0.0;
        ray.position = rayHit.position + rayHit.normal * (isTransmitted ? -RAY_BIAS : rayHit.bias);

        return rayHit.emission;
    }
    // If no intersection from ray marching.
    else
    {
        // Erase the ray's energy.
        ray.energy = 0.0;

#if SSPT_HAS_BVH_FALLBACK
        // Trace against the acceleration structure when screen-space marching misses.
        if (IsRayTracingEnabled() &&
            all(isfinite(ray.position)) && all(isfinite(ray.direction)) &&
            dot(ray.direction, ray.direction) > 1e-8)
        {
            UnifiedRT::Ray bvhRay;
            bvhRay.origin = ray.position;
            bvhRay.direction = normalize(ray.direction);
            bvhRay.tMin = 1e-3;
            bvhRay.tMax = 10000.0;

            UnifiedRT::RayTracingAccelStruct accelStruct = UNIFIED_RT_GET_ACCEL_STRUCT(_SSPTAccel);
            UnifiedRT::Hit bvhHit = UnifiedRT::TraceRayInline(
                globalThreadIndex, localThreadIndex, accelStruct, 0xFFu, bvhRay, UnifiedRT::kRayFlagForceOpaque);

            if (bvhHit.IsValid())
            {
                uint instanceID = bvhHit.instanceID;
                float4 matBase  = _SSPTMaterialTable[instanceID * 3];
                float4 matProps = _SSPTMaterialTable[instanceID * 3 + 1];
                half smoothness = matProps.x;
                half metallic   = matProps.y;
                half3 albedo    = matBase.rgb;

                float3 hitPos = bvhRay.origin + bvhRay.direction * bvhHit.hitDistance;

                // Try smooth vertex normal first, then geometric face normal as fallback.
                half3 hitNormal = -bvhRay.direction;
                {
                    uint slot = _SSPTInstanceMesh[instanceID];
                    uint4 range = _SSPTMeshRanges[slot];
                    uint localTri = bvhHit.primitiveIndex * 3u;

                    if (localTri + 2u < range.w)
                    {
                        uint triBase = range.y + localTri;

                        uint i0 = _SSPTMeshIndices[triBase + 0];
                        uint i1 = _SSPTMeshIndices[triBase + 1];
                        uint i2 = _SSPTMeshIndices[triBase + 2];

                        if (i0 < range.z && i1 < range.z && i2 < range.z)
                        {
                            float2 bary = bvhHit.uvBarycentrics;
                            float w0 = 1.0 - bary.x - bary.y;
                            float3 normalOS = _SSPTMeshNormals[range.x + i0].xyz * w0
                                            + _SSPTMeshNormals[range.x + i1].xyz * bary.x
                                            + _SSPTMeshNormals[range.x + i2].xyz * bary.y;

                            if (dot(normalOS, normalOS) <= 1e-12)
                            {
                                float3 v0 = _SSPTMeshVertices[range.x + i0].xyz;
                                float3 v1 = _SSPTMeshVertices[range.x + i1].xyz;
                                float3 v2 = _SSPTMeshVertices[range.x + i2].xyz;
                                normalOS = cross(v1 - v0, v2 - v0);
                            }

                            if (dot(normalOS, normalOS) > 1e-12)
                            {
                                float3x3 nMat = float3x3(_SSPTInstanceNormalMatrix[instanceID * 4 + 0].xyz,
                                                         _SSPTInstanceNormalMatrix[instanceID * 4 + 1].xyz,
                                                         _SSPTInstanceNormalMatrix[instanceID * 4 + 2].xyz);
                                float3 worldNormal = mul(nMat, normalOS);
                                float len2 = dot(worldNormal, worldNormal);
                                if (len2 > 1e-12)
                                {
                                    half3 n = (half3)(worldNormal * rsqrt(len2));
                                    hitNormal = (dot(n, bvhRay.direction) > 0.0) ? -n : n;
                                }
                            }
                        }
                    }
                }

                // Matching URP's EnvironmentBRDF()
                half perceptualRoughness = 1.0h - smoothness;
                half roughness2 = perceptualRoughness * perceptualRoughness;
                roughness2 *= roughness2;

                half oneMinusReflectivity = kDieletricSpec.a * (1.0h - metallic);
                half reflectivity = 1.0h - oneMinusReflectivity;
                half3 diffuseColor = albedo * oneMinusReflectivity;
                half3 F0 = lerp(kDieletricSpec.rgb, albedo, metallic);
                half surfaceReduction = rcp(roughness2 + 1.0h);
                half grazingTerm = saturate(smoothness + reflectivity);


                half3 reflDir = reflect(bvhRay.direction, hitNormal);
                half  specMip = perceptualRoughness * UNITY_SPECCUBE_LOD_STEPS;

                // Convert BVH hit world position to screen UV for reflection probe atlas sampling.
                float2 probeUV = screenUV;
                float4 hitClip = TransformWorldToHClip(hitPos);
        
                // Reject hit positions behind the camera. (hitClip.w <= 0)
                if (hitClip.w > 0.001)
                {
                    float2 hitUV = hitClip.xy * rcp(hitClip.w) * 0.5 + 0.5;
                    if (hitUV.x > 0.0 && hitUV.y > 0.0 && hitUV.x < 1.0 && hitUV.y < 1.0)
                        probeUV = hitUV;
                }

                half3 diffProbe, specProbe;
                SampleReflectionProbesForBVH(reflDir, -hitNormal, hitPos, specMip, 1.0h, probeUV, diffProbe, specProbe);
        
                // Approximate and blend the diffuse and specular contributions from probe atlas color.
                half3 diffuseLight = lerp((half3)Luminance(diffProbe), specProbe, metallic);

                half NoV = saturate(dot(hitNormal, -bvhRay.direction));
                half fresnelTerm = Pow4(1.0h - NoV);
                half3 envSpecularBRDF = surfaceReduction * lerp(F0, grazingTerm, fresnelTerm);
                half3 reflectedRadiance = diffuseColor * diffuseLight + specProbe * envSpecularBRDF;
                half3 hitEmission = _SSPTMaterialTable[instanceID * 3 + 2].rgb;
                return hitEmission + reflectedRadiance;
            }
        }
#endif

        // Reflection Probes Fallback
        half3 color = SampleReflectionProbes(ray.direction, ray.position, 1.0h, screenUV);
        return color;
    }
}

void EvaluateScreenSpacePathTracing(float depth, float3 positionWS, float3 cameraPositionWS, half3 viewDirectionWS, float2 screenUV,
                                    out half3 color, uint globalThreadIndex = 0, uint localThreadIndex = 0)
{
    // [Important] Initialize out parameter explicitly to avoid unexpected behaviors on DXC Compiler.
    color = half3(0.0, 0.0, 0.0);
    
    float rngSeed = 0.0;

    // Skip if sky
    bool isBackground = depth == UNITY_RAW_FAR_CLIP_VALUE ? true : false;

    // Compute eye-space distance once before the bounce loop.
    half sceneDistance = LinearEyeDepth(depth, _ZBufferParams);

    // Dither the step size to reduce banding artifacts.
    half dither = 0.0;
#if RAY_MARCHING_DITHERING
    dither = (GenerateRandomValue(screenUV, rngSeed) * 0.2 - 0.1) * DITHER_INTENSITY;
#endif

    // Ignore ForwardOnly objects, the GBuffer MaterialFlags cannot help distinguish them.
    // Current solution is to assume objects with 0 smoothness are ForwardOnly. (DepthNormalsOnly pass will output 0 to gbuffer2.a)
    // Which means Deferred objects should have at least 0.01 smoothness.
    bool isForwardOnly = false;

#if defined(_TEMPORAL_ACCUMULATION)
    half historySample = SAMPLE_TEXTURE2D_X_LOD(_PathTracingSampleTexture, my_point_clamp_sampler, screenUV, 0).r;
#endif
    half rayCount = RAY_COUNT;

    UNITY_LOOP
    for (int i = 0; i < rayCount; i++)
    {
        RayHit rayHit = InitializeRayHit(); // should be reinitialized for each sample.
        half roughnessBias = 0.0;
        Ray ray;
        ray.position = cameraPositionWS;
        ray.direction = -viewDirectionWS; // viewDirectionWS points to the camera.
        ray.energy = half3(1.0, 1.0, 1.0);

        // [No ray marching needed] We already know the result of first hit, since it goes from the camera to scene.
        {
            rayHit.distance = length(cameraPositionWS - positionWS);
            rayHit.position = positionWS;

            HitSurfaceDataFromGBuffer(screenUV, rayHit);
            
            // Bias scales with distance; applied along the outgoing direction once it is known.
            rayHit.bias = max(RAY_BIAS, sceneDistance * RAY_BIAS_SCALE);
            
        #if defined(_TEMPORAL_ACCUMULATION)
            if (rayHit.smoothness > 0.5 || historySample == 1.0)
                rayCount = max(RAY_COUNT_LOW_SAMPLE, RAY_COUNT); // Cast more rays if the history sample is low.
        #endif

        #if IGNORE_FORWARD_OBJECTS
            isForwardOnly = rayHit.smoothness == 0.0 ? true : false;
        #endif
            if (isForwardOnly && !isBackground)
            {
                color = rayHit.emission;
                break;
            }
            else
            {
                // Firefly reduction
                // From https://twitter.com/YuriyODonnell/status/1199253959086612480
                // Seems to be no difference, need to dig deeper later.
                half oldRoughness = (1.0 - rayHit.smoothness);
                oldRoughness = oldRoughness * oldRoughness;
                half modifiedRoughness = min(1.0, oldRoughness + roughnessBias);
                //rayHit.smoothness = 1.0 - sqrt(modifiedRoughness);
                roughnessBias += oldRoughness * 0.75;

                half3 influx = ray.energy;
                half3 radiance = EvaluateBRDF(ray, rayHit, positionWS, screenUV, rngSeed, globalThreadIndex, localThreadIndex);
                color += influx * radiance * rcp(rayCount);
            }
        }

        // Other bounces.
        UNITY_LOOP
        for (int j = 0; j < RAY_BOUNCE; j++)
        {
            rayHit = RayMarching(ray, rayHit.insideObject, dither, viewDirectionWS, sceneDistance);
            // Firefly reduction
            // From https://twitter.com/YuriyODonnell/status/1199253959086612480
            // Seems to be no difference, need to dig deeper later.
            half oldRoughness = (1.0 - rayHit.smoothness);
            oldRoughness = oldRoughness * oldRoughness;
            half modifiedRoughness = min(1.0, oldRoughness + roughnessBias);
            //rayHit.smoothness = 1.0 - sqrt(modifiedRoughness);
            roughnessBias += oldRoughness * 0.75;

            half3 bounceInflux = ray.energy;
            half3 bounceRadiance = EvaluateBRDF(ray, rayHit, positionWS, screenUV, rngSeed, globalThreadIndex, localThreadIndex);
            color += bounceInflux * bounceRadiance * rcp(rayCount);

            if (!any(ray.energy))
                break;

            // Russian Roulette - Randomly terminate rays.
            // From https://blog.demofox.org/2020/06/06/casual-shadertoy-path-tracing-2-image-improvement-and-glossy-reflections/
            // As the throughput gets smaller, the ray is more likely to get terminated early.
            // Survivors have their value boosted to make up for fewer samples being in the average.
            half stopRayEnergy = GenerateRandomValue(screenUV, rngSeed);

            half maxRayEnergy = Max3(ray.energy.r, ray.energy.g, ray.energy.b);

            if (maxRayEnergy < stopRayEnergy)
                break;

            // Add the energy we 'lose' by randomly terminating paths.
            ray.energy *= rcp(maxRayEnergy);
        }
    }
}

#endif