Shader "Hidden/VolumetricCloud/Clouds"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        Cull Off ZWrite Off ZTest Always

        HLSLINCLUDE

        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

        // Textures
        Texture3D<float4> NoiseTex;
        Texture3D<float4> DetailNoiseTex;
        Texture2D<float4> BlueNoise;

        SamplerState samplerNoiseTex;
        SamplerState samplerDetailNoiseTex;
        SamplerState samplerBlueNoise;

        // Half-res march output: r = light energy, g = transmittance, b = scene eye depth,
        // a = distance along the ray at which the cloud first becomes visible.
        // Both distances are stored over the far plane - render distance is a user setting and raw eye
        // depth overflows a half well before it overflows a float.
        Texture2D<float4> _CloudsTex;
        float4 _CloudsLowResTexel; // xy = 1/size, zw = size

        // Set from CloudsRendererFeature - equivalents of Built-in's unity_CameraInvProjection/unity_CameraToWorld
        float3 _CloudsFrustumBL;
        float3 _CloudsFrustumTL;
        float3 _CloudsFrustumTR;
        float3 _CloudsFrustumBR;
        float3 _CloudsCameraPos;

        // Direction only - tracks the sky system's directional light transform, not its intensity/color
        float3 _CloudsSunDirection;
        float sunlightBrightness;

        // Shape settings
        float4 params;
        int3 mapSize;
        float densityMultiplier;
        float densityOffset;
        float scale;
        float detailNoiseScale;
        float detailNoiseWeight;
        float3 detailWeights;
        float4 shapeNoiseWeights;
        float4 phaseParams;

        // March settings
        int numStepsLight;
        float rayOffsetStrength;

        float3 boundsMin;
        float3 boundsMax;

        float3 shapeOffset;
        float3 detailOffset;

        // Light settings
        float lightAbsorptionTowardSun;
        float lightAbsorptionThroughCloud;
        float darknessThreshold;
        float4 cloudColor;
        float4 colB;

        // Animation settings
        float baseSpeed;
        float detailSpeed;

        float remap(float v, float minOld, float maxOld, float minNew, float maxNew) {
            return minNew + (v-minOld) * (maxNew - minNew) / (maxOld-minOld);
        }

        // Returns (dstToBox, dstInsideBox). If ray misses box, dstInsideBox will be zero
        float2 rayBoxDst(float3 boundsMin, float3 boundsMax, float3 rayOrigin, float3 invRaydir) {
            // Adapted from: http://jcgt.org/published/0007/03/04/
            float3 t0 = (boundsMin - rayOrigin) * invRaydir;
            float3 t1 = (boundsMax - rayOrigin) * invRaydir;
            float3 tmin = min(t0, t1);
            float3 tmax = max(t0, t1);

            float dstA = max(max(tmin.x, tmin.y), tmin.z);
            float dstB = min(tmax.x, min(tmax.y, tmax.z));

            float dstToBox = max(0, dstA);
            float dstInsideBox = max(0, dstB - dstToBox);
            return float2(dstToBox, dstInsideBox);
        }

        // Reconstruct world-space view ray per-pixel from CPU-computed frustum corners (Camera.CalculateFrustumCorners),
        // avoiding GPU projection-matrix Y-flip/handedness conventions entirely.
        void GetViewRay(float2 uv, out float3 rayDir, out float viewLength) {
            float3 top = lerp(_CloudsFrustumTL, _CloudsFrustumTR, uv.x);
            float3 bottom = lerp(_CloudsFrustumBL, _CloudsFrustumBR, uv.x);
            float3 viewVector = lerp(bottom, top, uv.y);
            viewLength = length(viewVector);
            rayDir = viewVector / viewLength;
        }

        // Henyey-Greenstein
        float hg(float a, float g) {
            float g2 = g*g;
            return (1-g2) / (4*3.1415*pow(1+g2-2*g*(a), 1.5));
        }

        float phase(float a) {
            float blend = .5;
            float hgBlend = hg(a,phaseParams.x) * (1-blend) + hg(a,-phaseParams.y) * blend;
            return phaseParams.z + hgBlend*phaseParams.w;
        }

        float beer(float d) {
            float beer = exp(-d);
            return beer;
        }

        float remap01(float v, float low, float high) {
            return (v-low)/(high-low);
        }

        float sampleDensity(float3 rayPos, bool withDetail = true) {
            // Constants:
            const int mipLevel = 0;
            const float baseScale = 1/1000.0;
            const float offsetSpeed = 1/100.0;

            // Calculate texture sample positions
            float time = _Time.y;
            float3 size = boundsMax - boundsMin;
            float3 boundsCentre = (boundsMin+boundsMax) * .5;
            float3 uvw = (size * .5 + rayPos) * baseScale * scale;
            float3 shapeSamplePos = uvw + shapeOffset * offsetSpeed + float3(time,time*0.1,time*0.2) * baseSpeed;

            // Calculate falloff at along x/z edges of the cloud container
            const float containerEdgeFadeDst = 50;
            float dstFromEdgeX = min(containerEdgeFadeDst, min(rayPos.x - boundsMin.x, boundsMax.x - rayPos.x));
            float dstFromEdgeZ = min(containerEdgeFadeDst, min(rayPos.z - boundsMin.z, boundsMax.z - rayPos.z));
            float edgeWeight = min(dstFromEdgeZ,dstFromEdgeX)/containerEdgeFadeDst;

            // Calculate height gradient
            float gMin = .2;
            float gMax = .7;
            float heightPercent = (rayPos.y - boundsMin.y) / size.y;
            float heightGradient = saturate(remap(heightPercent, 0.0, gMin, 0, 1)) * saturate(remap(heightPercent, 1, gMax, 0, 1));
            heightGradient *= edgeWeight;

            // Calculate base shape density
            float4 shapeNoise = NoiseTex.SampleLevel(samplerNoiseTex, shapeSamplePos, mipLevel);
            float4 normalizedShapeWeights = shapeNoiseWeights / dot(shapeNoiseWeights, 1);
            float shapeFBM = dot(shapeNoise, normalizedShapeWeights) * heightGradient;
            float baseShapeDensity = shapeFBM + densityOffset * .1;

            // Save sampling from detail tex if shape density <= 0
            if (baseShapeDensity > 0 && !withDetail)
                return baseShapeDensity * densityMultiplier * 0.1;

            if (baseShapeDensity > 0) {
                // Sample detail noise
                float3 detailSamplePos = uvw*detailNoiseScale + detailOffset * offsetSpeed + float3(time*.4,-time,time*0.1)*detailSpeed;
                float4 detailNoise = DetailNoiseTex.SampleLevel(samplerDetailNoiseTex, detailSamplePos, mipLevel);
                float3 normalizedDetailWeights = detailWeights / dot(detailWeights, 1);
                float detailFBM = dot(detailNoise, normalizedDetailWeights);

                // Subtract detail noise from base shape (weighted by inverse density so that edges get eroded more than centre)
                float oneMinusShape = 1 - shapeFBM;
                float detailErodeWeight = oneMinusShape * oneMinusShape * oneMinusShape;
                float cloudDensity = baseShapeDensity - (1-detailFBM) * detailErodeWeight * detailNoiseWeight;

                return cloudDensity * densityMultiplier * 0.1;
            }
            return 0;
        }

        // Calculate proportion of light that reaches the given point from the lightsource
        float lightmarch(float3 position) {
            float3 dirToLight = _CloudsSunDirection;
            float dstInsideBox = rayBoxDst(boundsMin, boundsMax, position, 1/dirToLight).y;

            float stepSize = dstInsideBox/numStepsLight;
            float totalDensity = 0;

            for (int step = 0; step < numStepsLight; step ++) {
                position += dirToLight * stepSize;
                totalDensity += max(0, sampleDensity(position, false) * stepSize);
            }

            float transmittance = exp(-totalDensity * lightAbsorptionTowardSun);
            return darknessThreshold + transmittance * (1-darknessThreshold);
        }

        ENDHLSL

        Pass
        {
            Name "Clouds March"

            Blend Off

            HLSLPROGRAM

            #pragma vertex Vert
            #pragma fragment Frag

            float4 Frag (Varyings i) : SV_Target
            {
                float2 uv = i.texcoord.xy;

                float3 rayDir;
                float viewLength;
                GetViewRay(uv, rayDir, viewLength);

                // Checkerboard of nearest/farthest full-res depth under this low-res pixel, so every 2x2 upsample
                // neighbourhood holds a tap marched to the foreground and one marched to the background. Max-only
                // left foreground pixels at silhouettes with no matching tap, which only cloudStart could hide -
                // and it can't once geometry sits inside or behind the cloud.
                float2 fullSize = _ScaledScreenParams.xy;
                int2 texLo = max(0, int2(floor((uv - 0.5 * _CloudsLowResTexel.xy) * fullSize)));
                int2 texHi = min(int2(fullSize) - 1, int2(ceil((uv + 0.5 * _CloudsLowResTexel.xy) * fullSize)) - 1);
                float eyeMin = 1e30;
                float eyeMax = 0;
                for (int ty = texLo.y; ty <= texHi.y; ty++)
                    for (int tx = texLo.x; tx <= texHi.x; tx++)
                    {
                        float eye = LinearEyeDepth(LoadSceneDepth(uint2(tx, ty)), _ZBufferParams);
                        eyeMin = min(eyeMin, eye);
                        eyeMax = max(eyeMax, eye);
                    }
                int2 lowCoord = int2(i.positionCS.xy);
                float sceneEye = ((lowCoord.x + lowCoord.y) & 1) ? eyeMax : eyeMin;

                // Create ray
                float3 rayPos = _CloudsCameraPos;

                float depth = sceneEye * viewLength;
                float2 rayToContainerInfo = rayBoxDst(boundsMin, boundsMax, rayPos, 1/rayDir);
                float dstToBox = rayToContainerInfo.x;
                float dstInsideBox = rayToContainerInfo.y;

                // point of intersection with the cloud container
                float3 entryPoint = rayPos + rayDir * dstToBox;

                float dstLimit = min(depth-dstToBox, dstInsideBox);
                float rayEnd = dstToBox + dstInsideBox;
                float invFar = 1.0 / _ProjectionParams.z;
                if (dstLimit <= 0)
                    return float4(0, 1, sceneEye * invFar, rayEnd * invFar);

                // random starting offset (makes low-res results noisy rather than jagged/glitchy, which is nicer)
                // 1:1 per low-res pixel - any resampling destroys the blue-noise spectrum and reads as static
                uint noiseW, noiseH;
                BlueNoise.GetDimensions(noiseW, noiseH);
                float randomOffset = BlueNoise.Load(int3(uint2(lowCoord) % uint2(noiseW, noiseH), 0)).r;
                randomOffset *= saturate(rayOffsetStrength);

                // Phase function makes clouds brighter around sun
                float cosAngle = dot(rayDir, _CloudsSunDirection);
                float phaseVal = phase(cosAngle);

                // Jitter the sample within each segment rather than the ray start, and clamp the last segment
                // to dstLimit - otherwise the integrated length varies by up to a full step per pixel, which is
                // most of the total when the camera is inside the cloud and geometry is only a few steps away.
                float dstTravelled = 0;

                // Steps grow with distance along the ray so grazing/horizon rays through the wide container stay cheap
                const float minStepSize = 11;
                const float stepGrowth = 0.02;

                // March through volume:
                float transmittance = 1;
                float lightEnergy = 0;
                float cloudStart = rayEnd;

                while (dstTravelled < dstLimit) {
                    float stepSize = max(minStepSize, (dstToBox + dstTravelled) * stepGrowth);
                    float segment = min(stepSize, dstLimit - dstTravelled);
                    rayPos = entryPoint + rayDir * (dstTravelled + randomOffset * segment);
                    float density = sampleDensity(rayPos);

                    if (density > 0) {
                        // sunlightBrightness blends between the real self-shadowed sun lighting (1) and a flat,
                        // uniformly-lit look (0, no directional light contribution at all) - skipping lightmarch
                        // entirely at 0 since it's the expensive part (numStepsLight samples).
                        float lightContribution = 1;
                        if (sunlightBrightness > 0) {
                            float lightTransmittance = lightmarch(rayPos);
                            lightContribution = lerp(1, lightTransmittance * phaseVal, sunlightBrightness);
                        }

                        lightEnergy += density * segment * transmittance * lightContribution;
                        transmittance *= exp(-density * segment * lightAbsorptionThroughCloud);

                        // First distance at which this ray carries enough cloud to matter (matched to the
                        // composite's alpha cutoff). Lets the composite discard, at full res, every pixel
                        // whose geometry sits in front of all of it - which is where the blocky edges live.
                        if (cloudStart >= rayEnd && transmittance < 0.999)
                            cloudStart = dstToBox + dstTravelled;

                        // Exit early if T is close to zero as further samples won't affect the result much
                        if (transmittance < 0.03) {
                            break;
                        }
                    }
                    dstTravelled += stepSize;
                }

                // cloudColor is a uniform tint, so a single energy channel is lossless here - it's applied
                // during the full-res composite instead, which frees .ba to carry what the upsample needs.
                return float4(lightEnergy, transmittance, sceneEye * invFar, cloudStart * invFar);
            }

            ENDHLSL
        }

        Pass
        {
            Name "Clouds Composite"

            Blend One OneMinusSrcAlpha

            HLSLPROGRAM

            #pragma vertex Vert
            #pragma fragment Frag

            float4 Frag (Varyings i) : SV_Target
            {
                float2 uv = i.texcoord.xy;

                float3 rayDir;
                float viewLength;
                GetViewRay(uv, rayDir, viewLength);

                if (rayBoxDst(boundsMin, boundsMax, _CloudsCameraPos, 1/rayDir).y <= 0)
                    return 0;

                float invFar = 1.0 / _ProjectionParams.z;
                float sceneEye = LinearEyeDepth(SampleSceneDepth(uv), _ZBufferParams) * invFar;

                float2 lowUV = uv * _CloudsLowResTexel.zw - 0.5;
                int2 baseCoord = int2(floor(lowUV));
                float2 lerpWeight = lowUV - baseCoord;

                int2 maxCoord = int2(_CloudsLowResTexel.zw) - 1;
                int2 lo = clamp(baseCoord, 0, maxCoord);
                int2 hi = clamp(baseCoord + 1, 0, maxCoord);

                float4 s00 = _CloudsTex.Load(int3(lo.x, lo.y, 0));
                float4 s10 = _CloudsTex.Load(int3(hi.x, lo.y, 0));
                float4 s01 = _CloudsTex.Load(int3(lo.x, hi.y, 0));
                float4 s11 = _CloudsTex.Load(int3(hi.x, hi.y, 0));

                // Exact, full-res occlusion: this pixel's own geometry is in front of every bit of cloud any
                // of the four taps found, so nothing can be visible here. This is the case that produces the
                // blocky silhouettes, and resolving it at full res rather than in the upsample below is what
                // keeps those edges pixel-sharp. Taking the min keeps it from ever erasing genuine cloud.
                float cloudStart = min(min(s00.a, s10.a), min(s01.a, s11.a));
                if (sceneEye * viewLength <= cloudStart)
                    return 0;

                // Relative rather than absolute depth tolerance - clouds are sky-distance content, so a fixed
                // epsilon that works near the camera is meaningless out at the far plane (and .b is a half).
                float4 depthDiff = abs(float4(s00.b, s10.b, s01.b, s11.b) - sceneEye);
                float4 s;

                if (dot(depthDiff, 1) < sceneEye * 0.01)
                {
                    s = lerp(lerp(s00, s10, lerpWeight.x), lerp(s01, s11, lerpWeight.x), lerpWeight.y);
                }
                else
                {
                    // Depth edge: bilinear would bleed marched-past-geometry samples across it, so take the
                    // single tap whose ray was terminated at the closest depth to this pixel's.
                    s = s00;
                    float minDiff = depthDiff.x;
                    if (depthDiff.y < minDiff) { s = s10; minDiff = depthDiff.y; }
                    if (depthDiff.z < minDiff) { s = s01; minDiff = depthDiff.z; }
                    if (depthDiff.w < minDiff) { s = s11; }
                }

                float cloudAlpha = 1 - s.g;
                if (cloudAlpha <= 0.001)
                    return 0;

                float3 cloudCol = s.r * cloudColor.rgb;

                // Premultiplied alpha (Blend One OneMinusSrcAlpha) - blends onto whatever's already
                // in the camera target (fog, AO, etc.) instead of manually compositing against a stale
                // pre-fog/pre-AO _CameraOpaqueTexture snapshot.
                return float4(cloudCol * cloudAlpha, cloudAlpha);
            }

            ENDHLSL
        }
    }
}
