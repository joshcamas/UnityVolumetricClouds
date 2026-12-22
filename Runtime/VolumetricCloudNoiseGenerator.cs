using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;

namespace VolumetricCloud
{
    public class VolumetricCloudNoiseGenerator : MonoBehaviour
    {
        static readonly ProfilerMarker generateMarker = new ProfilerMarker("Clouds :: Generate Noise");

        public static VolumetricCloudNoiseGenerator Instance { private set; get; }

        const int computeThreadGroupSize = 8;

        public enum CloudNoiseType { Shape, Detail }
        public enum TextureChannel { R, G, B, A }

        [Header ("Noise Settings")]
        public int shapeResolution = 132;
        public int detailResolution = 32;

        public WorleyNoiseSettings[] shapeSettings;
        public WorleyNoiseSettings[] detailSettings;
        public ComputeShader noiseCompute;

        private List<ComputeBuffer> buffersToRelease;

        public RenderTexture ShapeTexture { private set; get; }

        public RenderTexture DetailTexture { private set; get; }

        [ContextMenu("Generate All Channels")]
        public void GenerateAllChannels () 
        {
            generateMarker.Begin ();
            foreach (CloudNoiseType type in System.Enum.GetValues (typeof (CloudNoiseType))) 
            {
                var settings = (type == CloudNoiseType.Shape) ? shapeSettings : detailSettings;
                for (int i = 0; i < settings.Length; i++) 
                {
                    GenerateChannel (type, (TextureChannel) i);
                }
            }
            generateMarker.End ();
        }

        public void GenerateChannel (CloudNoiseType type, TextureChannel channel) 
        {
            ValidateParamaters ();
            
            var shapeTexture = ShapeTexture;
            var detailTexture = DetailTexture;
            
            CreateTexture (ref shapeTexture, shapeResolution);
            CreateTexture (ref detailTexture, detailResolution);

            ShapeTexture = shapeTexture;
            DetailTexture = detailTexture;
            
            if (noiseCompute == null) {
                return;
            }

            WorleyNoiseSettings[] settings = (type == CloudNoiseType.Shape) ? shapeSettings : detailSettings;
            int channelIndex = (int) channel;
            if (channelIndex >= settings.Length) 
            {
                return;
            }

            WorleyNoiseSettings activeSettings = settings[channelIndex];
            RenderTexture activeTexture = (type == CloudNoiseType.Shape) ? ShapeTexture : DetailTexture;

            buffersToRelease = new List<ComputeBuffer> ();

            int activeTextureResolution = activeTexture.width;

            // Set values:
            noiseCompute.SetFloat ("persistence", activeSettings.persistence);
            noiseCompute.SetInt ("resolution", activeTextureResolution);
            noiseCompute.SetVector ("channelMask", ChannelMask (channel));

            // Set noise gen kernel data:
            noiseCompute.SetTexture (0, "Result", activeTexture);
            var minMaxBuffer = CreateBuffer (new int[] { int.MaxValue, 0 }, sizeof (int), "minMax", 0);
            UpdateWorley (activeSettings);
            noiseCompute.SetTexture (0, "Result", activeTexture);

            // Dispatch noise gen kernel
            int numThreadGroups = Mathf.CeilToInt (activeTextureResolution / (float) computeThreadGroupSize);
            noiseCompute.Dispatch (0, numThreadGroups, numThreadGroups, numThreadGroups);

            // Set normalization kernel data:
            noiseCompute.SetBuffer (1, "minMax", minMaxBuffer);
            noiseCompute.SetTexture (1, "Result", activeTexture);
            // Dispatch normalization kernel
            noiseCompute.Dispatch (1, numThreadGroups, numThreadGroups, numThreadGroups);

            // Release buffers
            foreach (var buffer in buffersToRelease) {
                buffer.Release ();
            }
        }

        static Vector4 ChannelMask (TextureChannel channel) {
            return new Vector4 (
                channel == TextureChannel.R ? 1 : 0,
                channel == TextureChannel.G ? 1 : 0,
                channel == TextureChannel.B ? 1 : 0,
                channel == TextureChannel.A ? 1 : 0
            );
        }

        void UpdateWorley (WorleyNoiseSettings settings) {
            var prng = new System.Random (settings.seed);
            CreateWorleyPointsBuffer (prng, settings.numDivisionsA, "pointsA");
            CreateWorleyPointsBuffer (prng, settings.numDivisionsB, "pointsB");
            CreateWorleyPointsBuffer (prng, settings.numDivisionsC, "pointsC");

            noiseCompute.SetInt ("numCellsA", settings.numDivisionsA);
            noiseCompute.SetInt ("numCellsB", settings.numDivisionsB);
            noiseCompute.SetInt ("numCellsC", settings.numDivisionsC);
            noiseCompute.SetBool ("invertNoise", settings.invert);
            noiseCompute.SetInt ("tile", settings.tile);
        }

        void CreateWorleyPointsBuffer (System.Random prng, int numCellsPerAxis, string bufferName) {
            var points = new Vector3[numCellsPerAxis * numCellsPerAxis * numCellsPerAxis];
            float cellSize = 1f / numCellsPerAxis;

            for (int x = 0; x < numCellsPerAxis; x++) {
                for (int y = 0; y < numCellsPerAxis; y++) {
                    for (int z = 0; z < numCellsPerAxis; z++) {
                        float randomX = (float) prng.NextDouble ();
                        float randomY = (float) prng.NextDouble ();
                        float randomZ = (float) prng.NextDouble ();
                        Vector3 randomOffset = new Vector3 (randomX, randomY, randomZ) * cellSize;
                        Vector3 cellCorner = new Vector3 (x, y, z) * cellSize;

                        int index = x + numCellsPerAxis * (y + z * numCellsPerAxis);
                        points[index] = cellCorner + randomOffset;
                    }
                }
            }

            CreateBuffer (points, sizeof (float) * 3, bufferName);
        }

        // Create buffer with some data, and set in shader. Also add to list of buffers to be released
        ComputeBuffer CreateBuffer (System.Array data, int stride, string bufferName, int kernel = 0) {
            var buffer = new ComputeBuffer (data.Length, stride, ComputeBufferType.Structured);
            buffersToRelease.Add (buffer);
            buffer.SetData (data);
            noiseCompute.SetBuffer (kernel, bufferName, buffer);
            return buffer;
        }

        void CreateTexture (ref RenderTexture texture, int resolution) 
        {
            var format = UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_UNorm;
            if (texture == null || !texture.IsCreated () || texture.width != resolution || texture.height != resolution || texture.volumeDepth != resolution || texture.graphicsFormat != format) {
                if (texture != null) {
                    texture.Release ();
                }
                texture = new RenderTexture (resolution, resolution, 0);
                texture.graphicsFormat = format;
                texture.volumeDepth = resolution;
                texture.enableRandomWrite = true;
                texture.dimension = UnityEngine.Rendering.TextureDimension.Tex3D;

                texture.Create ();
            }
            texture.wrapMode = TextureWrapMode.Repeat;
            texture.filterMode = FilterMode.Bilinear;
        }

        void ValidateParamaters () 
        {
            detailResolution = Mathf.Max (1, detailResolution);
            shapeResolution = Mathf.Max (1, shapeResolution);
        }

        private void OnEnable()
        {
            Instance = this;
        }

        private void OnDestroy()
        {
            if (ShapeTexture != null)
            {
                ShapeTexture.Release();
                Destroy(ShapeTexture);
            }

            if (DetailTexture != null)
            {
                DetailTexture.Release();
                Destroy(DetailTexture);
            }
        }
    }
}


