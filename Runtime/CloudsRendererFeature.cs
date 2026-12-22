using Unity.Profiling;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace VolumetricCloud
{
    public class CloudsRendererFeature : ScriptableRendererFeature
    {
        static readonly ProfilerMarker parameterMarker = new ProfilerMarker("Clouds :: Parameter");
        static readonly ProfilerMarker renderMarker = new ProfilerMarker("Clouds :: Render");

        private const string ShaderName = "Hidden/VolumetricCloud/Clouds";

        class CloudsPass : ScriptableRenderPass
        {
            private static readonly int CloudsFrustumBLID = Shader.PropertyToID("_CloudsFrustumBL");
            private static readonly int CloudsFrustumTLID = Shader.PropertyToID("_CloudsFrustumTL");
            private static readonly int CloudsFrustumTRID = Shader.PropertyToID("_CloudsFrustumTR");
            private static readonly int CloudsFrustumBRID = Shader.PropertyToID("_CloudsFrustumBR");
            private static readonly int CloudsCameraPosID = Shader.PropertyToID("_CloudsCameraPos");
            private static readonly int BlitScaleBiasID = Shader.PropertyToID("_BlitScaleBias");
            private static readonly int CloudsTexID = Shader.PropertyToID("_CloudsTex");
            private static readonly int CloudsLowResTexelID = Shader.PropertyToID("_CloudsLowResTexel");

            private readonly Vector3[] frustumCorners = new Vector3[4];
            public int downscale = 2;
            private Material material;
            private VolumetricCloudRenderer _volumetricCloudRenderer;

            public CloudsPass()
            {
                ConfigureInput(ScriptableRenderPassInput.Depth);
            }

            public bool Setup()
            {
                _volumetricCloudRenderer = VolumetricCloudRenderer.Instance;

                if (_volumetricCloudRenderer == null || !_volumetricCloudRenderer.enabled || _volumetricCloudRenderer.container == null)
                    return false;

                if (_volumetricCloudRenderer.densityMultiplier <= 0)
                    return false;

                if (material == null || material.shader == null || material.shader.name != ShaderName)
                {
                    var shader = Shader.Find(ShaderName);

                    if (shader == null)
                        return false;

                    CoreUtils.Destroy(material);
                    material = CoreUtils.CreateEngineMaterial(shader);
                }

                return true;
            }

            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                var cmd = CommandBufferPool.Get("Clouds");
                var cameraTarget = renderingData.cameraData.renderer.cameraColorTargetHandle;

                var camera = renderingData.cameraData.camera;

                parameterMarker.Begin();
                
                camera.CalculateFrustumCorners(new Rect(0, 0, 1, 1), camera.farClipPlane, Camera.MonoOrStereoscopicEye.Mono, frustumCorners);
                cmd.SetGlobalVector(CloudsFrustumBLID, camera.transform.TransformVector(frustumCorners[0]) / camera.farClipPlane);
                cmd.SetGlobalVector(CloudsFrustumTLID, camera.transform.TransformVector(frustumCorners[1]) / camera.farClipPlane);
                cmd.SetGlobalVector(CloudsFrustumTRID, camera.transform.TransformVector(frustumCorners[2]) / camera.farClipPlane);
                cmd.SetGlobalVector(CloudsFrustumBRID, camera.transform.TransformVector(frustumCorners[3]) / camera.farClipPlane);

                cmd.SetGlobalVector(CloudsCameraPosID, camera.transform.position);

                SetCloudProperties(_volumetricCloudRenderer);

                cmd.SetGlobalVector(BlitScaleBiasID, new Vector4(1, 1, 0, 0));

                var desc = renderingData.cameraData.cameraTargetDescriptor;
                int lowWidth = Mathf.Max(1, desc.width / downscale);
                int lowHeight = Mathf.Max(1, desc.height / downscale);

                desc.width = lowWidth;
                desc.height = lowHeight;
                desc.msaaSamples = 1;
                desc.depthBufferBits = 0;
                desc.useMipMap = false;
                desc.autoGenerateMips = false;
                desc.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;

                cmd.SetGlobalVector(CloudsLowResTexelID, new Vector4(1f / lowWidth, 1f / lowHeight, lowWidth, lowHeight));
                cmd.GetTemporaryRT(CloudsTexID, desc, FilterMode.Point);

                parameterMarker.End();
                renderMarker.Begin();

                CoreUtils.SetRenderTarget(cmd, new RenderTargetIdentifier(CloudsTexID));
                cmd.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 3, 1);

                CoreUtils.SetRenderTarget(cmd, cameraTarget);
                cmd.DrawProcedural(Matrix4x4.identity, material, 1, MeshTopology.Triangles, 3, 1);

                cmd.ReleaseTemporaryRT(CloudsTexID);

                context.ExecuteCommandBuffer(cmd);
                cmd.Clear();
                CommandBufferPool.Release(cmd);
                
                renderMarker.End();
            }

            private void SetCloudProperties(VolumetricCloudRenderer volumetricCloudRenderer)
            {
                var noise = VolumetricCloudNoiseGenerator.Instance;

                if (noise == null || !noise.enabled)
                    return;

                if (noise.ShapeTexture == null)
                    noise.GenerateAllChannels();

                material.SetTexture("NoiseTex", noise.ShapeTexture);
                material.SetTexture("DetailNoiseTex", noise.DetailTexture);
                material.SetTexture("BlueNoise", volumetricCloudRenderer.blueNoise);

                Vector3 size = volumetricCloudRenderer.container.localScale;
                int width = Mathf.CeilToInt(size.x);
                int height = Mathf.CeilToInt(size.y);
                int depth = Mathf.CeilToInt(size.z);

                volumetricCloudRenderer.numStepsLight = Mathf.Max(1, volumetricCloudRenderer.numStepsLight);

                material.SetFloat("scale", volumetricCloudRenderer.cloudScale);
                material.SetFloat("densityMultiplier", volumetricCloudRenderer.densityMultiplier);
                material.SetFloat("densityOffset", volumetricCloudRenderer.densityOffset);
                material.SetColor("cloudColor", volumetricCloudRenderer.cloudColor);

                // TODO: use volumetricCloudRenderer.sunLightTransform instead of hardcoding straight up
                material.SetVector("_CloudsSunDirection", Vector3.up);
                material.SetFloat("sunlightBrightness", volumetricCloudRenderer.sunlightBrightness);

                material.SetFloat("lightAbsorptionThroughCloud", volumetricCloudRenderer.lightAbsorptionThroughCloud);
                material.SetFloat("lightAbsorptionTowardSun", volumetricCloudRenderer.lightAbsorptionTowardSun);
                material.SetFloat("darknessThreshold", volumetricCloudRenderer.darknessThreshold);
                material.SetVector("params", volumetricCloudRenderer.cloudTestParams);
                material.SetFloat("rayOffsetStrength", volumetricCloudRenderer.rayOffsetStrength);

                material.SetFloat("detailNoiseScale", volumetricCloudRenderer.detailNoiseScale);
                material.SetFloat("detailNoiseWeight", volumetricCloudRenderer.detailNoiseWeight);
                material.SetVector("shapeOffset", volumetricCloudRenderer.shapeOffset);
                material.SetVector("detailOffset", volumetricCloudRenderer.detailOffset);
                material.SetVector("detailWeights", volumetricCloudRenderer.detailNoiseWeights);
                material.SetVector("shapeNoiseWeights", volumetricCloudRenderer.shapeNoiseWeights);
                material.SetVector("phaseParams", new Vector4(volumetricCloudRenderer.forwardScattering, volumetricCloudRenderer.backScattering, volumetricCloudRenderer.baseBrightness, volumetricCloudRenderer.phaseFactor));

                material.SetVector("boundsMin", volumetricCloudRenderer.container.position - volumetricCloudRenderer.container.localScale / 2);
                material.SetVector("boundsMax", volumetricCloudRenderer.container.position + volumetricCloudRenderer.container.localScale / 2);

                material.SetInt("numStepsLight", volumetricCloudRenderer.numStepsLight);

                material.SetVector("mapSize", new Vector4(width, height, depth, 0));

                material.SetFloat("baseSpeed", volumetricCloudRenderer.baseSpeed);
                material.SetFloat("detailSpeed", volumetricCloudRenderer.detailSpeed);
            }
        }

        public RenderPassEvent renderPassEvent = RenderPassEvent.AfterRenderingTransparents;

        [Range(1, 4)]
        public int downscale = 2;

        CloudsPass m_ScriptablePass;

        public override void Create()
        {
            m_ScriptablePass = new CloudsPass();
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            m_ScriptablePass.renderPassEvent = renderPassEvent;
            m_ScriptablePass.downscale = downscale;

            if (m_ScriptablePass.Setup())
                renderer.EnqueuePass(m_ScriptablePass);
        }
    }
}
