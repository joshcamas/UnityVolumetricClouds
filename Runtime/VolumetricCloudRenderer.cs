using UnityEngine;

namespace VolumetricCloud
{
    public class VolumetricCloudRenderer : MonoBehaviour
    {
        public static VolumetricCloudRenderer Instance { private set; get; } 
        
        [Header ("Main")]
        public Transform container;
        public Vector3 cloudTestParams;

        [Header ("March settings")]
        public int numStepsLight = 8;
        public float rayOffsetStrength;
        public Texture2D blueNoise;

        [Header ("Base Shape")]
        public float cloudScale = 1;
        public Vector3 shapeOffset;
        public Vector4 shapeNoiseWeights;

        [Header ("Detail")]
        public float detailNoiseScale = 10;
        public float detailNoiseWeight = .1f;
        public Vector3 detailNoiseWeights;
        public Vector3 detailOffset;

        [Header ("Lighting")]
        public float lightAbsorptionTowardSun = 1;
        [Range (0, 1)]
        public float darknessThreshold = .2f;
        [Range (0, 1)]
        public float forwardScattering = .83f;
        [Range (0, 1)]
        public float backScattering = .3f;
        [Range (0, 1)]
        public float baseBrightness = .8f;
        [Range (0, 1)]
        public float phaseFactor = .15f;

        [Header ("Animation")]
        public float baseSpeed = 1;
        public float detailSpeed = 2;

        [Header("Dynamic")]
        public Color cloudColor = Color.white;
        public float densityMultiplier = 1;
        public float densityOffset;
        public float lightAbsorptionThroughCloud = 1;
        public float sunlightBrightness = 1;

        private void OnEnable()
        {
            Instance = this;
        }
    }
}
