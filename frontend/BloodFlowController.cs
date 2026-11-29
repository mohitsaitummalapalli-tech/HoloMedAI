using System;
using UnityEngine;

namespace HoloMedAI.Anatomy
{
    /// <summary>
    /// HoloMed AI - Cardiac Blood Flow Particle Manager
    /// File: Assets/Scripts/BloodFlowController.cs
    /// 
    /// Programmatically modulates particle emission rate, ejection velocity, and
    /// anatomical crimson color gradients on the BloodFlowEmitter particle system
    /// synchronized to the heart's real-time pulse phase and systolic/diastolic contractions.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Anatomy/Blood Flow Controller")]
    public class BloodFlowController : MonoBehaviour
    {
        [Header("Target References")]
        [Tooltip("HeartbeatPulse component driving the physiological cardiac cycle.")]
        [SerializeField] private HeartbeatPulse heartbeatPulse;

        [Tooltip("ParticleSystem simulating hemodynamic blood ejection from the cardiac ventricles/aorta.")]
        [SerializeField] private ParticleSystem bloodFlowEmitter;

        [Header("Emission Rate Calibration (Particles/Sec)")]
        [Tooltip("Diastolic resting emission rate during ventricular filling pause.")]
        [Range(0f, 100f)]
        [SerializeField] private float minEmissionRate = 15f;

        [Tooltip("Systolic peak emission rate during rapid ventricular ejection.")]
        [Range(50f, 600f)]
        [SerializeField] private float maxEmissionRate = 220f;

        [Header("Velocity Calibration (Ejection Speed)")]
        [Tooltip("Diastolic baseline particle velocity (m/s).")]
        [Range(0.1f, 5.0f)]
        [SerializeField] private float minVelocity = 0.8f;

        [Tooltip("Systolic peak particle velocity during arterial pulse surge (m/s).")]
        [Range(1.0f, 15.0f)]
        [SerializeField] private float maxVelocity = 4.8f;

        [Header("Crimson Color Gradients (Anatomical Blood)")]
        [Tooltip("Vibrant, high-pressure arterial crimson at peak systole.")]
        [SerializeField] private Color systolicArterialCrimson = new Color(0.92f, 0.05f, 0.16f, 1.0f); // #EB0D29

        [Tooltip("Deep scarlet mid-tone during transition.")]
        [SerializeField] private Color midScarletCrimson = new Color(0.72f, 0.02f, 0.12f, 0.90f); // #B8051E

        [Tooltip("Rich dark deoxygenated burgundy/maroon during diastolic resting phase.")]
        [SerializeField] private Color diastolicVenousCrimson = new Color(0.38f, 0.01f, 0.06f, 0.70f); // #61030F

        [Header("Modulation Dynamics")]
        [Tooltip("Smooth interpolation response speed for particle rate and velocity changes.")]
        [Range(2f, 30f)]
        [SerializeField] private float modulationSmoothing = 14f;

        [Tooltip("Allow auto-spawning a default BloodFlowEmitter ParticleSystem when none exists (disabled by default).")]
        [SerializeField] private bool autoSpawnEmitter = false;

        [Tooltip("Whether the hemodynamic blood flow particle simulation is actively pumping.")]
        [SerializeField] private bool isActive = false;

        // Runtime pulse tracking and smoothed values
        private float currentPulsePhase = 0f;
        private float currentPulseFactor = 0f;
        private float currentEmissionRate = 15f;
        private float currentVelocity = 0.8f;
        private Gradient dynamicCrimsonGradient;

        public float CurrentPulsePhase => currentPulsePhase;
        public float CurrentPulseFactor => currentPulseFactor;

        public HeartbeatPulse HeartPulse
        {
            get => heartbeatPulse;
            set => heartbeatPulse = value;
        }

        public ParticleSystem BloodEmitter
        {
            get => bloodFlowEmitter;
            set => bloodFlowEmitter = value;
        }

        public bool AutoSpawnEmitter
        {
            get => autoSpawnEmitter;
            set => autoSpawnEmitter = value;
        }

        public bool IsActive
        {
            get => isActive;
            set
            {
                isActive = value;
                if (bloodFlowEmitter != null)
                {
                    var em = bloodFlowEmitter.emission;
                    if (!isActive)
                    {
                        em.rateOverTime = 0f;
                        bloodFlowEmitter.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    }
                    else
                    {
                        em.rateOverTime = minEmissionRate;
                        if (!bloodFlowEmitter.isPlaying) bloodFlowEmitter.Play();
                    }
                }
            }
        }

        /// <summary>
        /// Explicitly enables hemodynamic particle flow (optionally creating the emitter if missing).
        /// </summary>
        public void EnableBloodFlow(bool spawnIfMissing = true)
        {
            if (spawnIfMissing) autoSpawnEmitter = true;
            isActive = true;
            enabled = true;
            ResolveReferences();
            ConfigureParticleSystemDefaults();
        }

        private void Awake()
        {
            ResolveReferences();
            InitializeCrimsonGradient();
        }

        private void Start()
        {
            ResolveReferences();
            ConfigureParticleSystemDefaults();
        }

        private void OnEnable()
        {
            ResolveReferences();
            if (heartbeatPulse != null)
            {
                heartbeatPulse.OnPulsePhaseUpdated += HandlePulsePhaseUpdated;
                heartbeatPulse.OnPulseIntensityChanged += HandlePulseIntensityChanged;
            }
        }

        private void OnDisable()
        {
            if (heartbeatPulse != null)
            {
                heartbeatPulse.OnPulsePhaseUpdated -= HandlePulsePhaseUpdated;
                heartbeatPulse.OnPulseIntensityChanged -= HandlePulseIntensityChanged;
            }
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            ResolveReferences();
        }

        private void Reset()
        {
            ResolveReferences();
        }
#endif

        /// <summary>
        /// Auto-locates or creates the required references to HeartbeatPulse and BloodFlowEmitter.
        /// </summary>
        public void ResolveReferences()
        {
            if (heartbeatPulse == null)
            {
                heartbeatPulse = GetComponent<HeartbeatPulse>() ??
                                 GetComponentInParent<HeartbeatPulse>() ??
                                 FindAnyObjectByType<HeartbeatPulse>();
            }

            if (bloodFlowEmitter == null)
            {
                // 1. Search for existing child named BloodFlowEmitter
                Transform emitterTransform = transform.Find("BloodFlowEmitter");
                if (emitterTransform == null && heartbeatPulse != null)
                {
                    emitterTransform = heartbeatPulse.transform.Find("BloodFlowEmitter") ??
                                       heartbeatPulse.TargetTransform.Find("BloodFlowEmitter");
                }

                if (emitterTransform != null)
                {
                    bloodFlowEmitter = emitterTransform.GetComponent<ParticleSystem>();
                }

                // 2. Fallback to any child ParticleSystem
                if (bloodFlowEmitter == null)
                {
                    bloodFlowEmitter = GetComponentInChildren<ParticleSystem>();
                }

                // 3. Only instantiate BloodFlowEmitter automatically when explicitly opted in
                if (bloodFlowEmitter == null && autoSpawnEmitter && Application.isPlaying)
                {
                    bloodFlowEmitter = CreateDefaultBloodFlowEmitter();
                }
            }
        }

        /// <summary>
        /// Programmatically creates a dedicated BloodFlowEmitter GameObject configured with ideal hemodynamic settings.
        /// </summary>
        private ParticleSystem CreateDefaultBloodFlowEmitter()
        {
            Transform parentTransform = heartbeatPulse != null ? heartbeatPulse.TargetTransform : transform;
            GameObject emitterObj = new GameObject("BloodFlowEmitter");
            emitterObj.transform.SetParent(parentTransform, false);

            // Position at top center of heart (approximating ascending aorta base)
            emitterObj.transform.localPosition = new Vector3(0f, 0.45f, 0f);
            emitterObj.transform.localRotation = Quaternion.Euler(-90f, 0f, 0f);

            ParticleSystem ps = emitterObj.AddComponent<ParticleSystem>();

            // Ensure ParticleSystemRenderer has a valid particle material for URP
            ParticleSystemRenderer psRenderer = emitterObj.GetComponent<ParticleSystemRenderer>();
            if (psRenderer != null && (psRenderer.sharedMaterial == null || psRenderer.sharedMaterial.name.Contains("Default-Material")))
            {
                Shader particleShader = Shader.Find("Universal Render Pipeline/Particles/Unlit") ?? Shader.Find("Particles/Standard Unlit") ?? Shader.Find("Mobile/Particles/Additive");
                if (particleShader != null)
                {
                    Material pMat = new Material(particleShader);
                    pMat.name = "BloodParticleMaterial";
                    Texture2D softDisc = CreateSoftRadialParticleTexture();
                    if (pMat.HasProperty("_BaseMap")) pMat.SetTexture("_BaseMap", softDisc);
                    if (pMat.HasProperty("_MainTex")) pMat.SetTexture("_MainTex", softDisc);
                    psRenderer.sharedMaterial = pMat;
                }
            }

            return ps;
        }

        private static Texture2D CreateSoftRadialParticleTexture()
        {
            const int size = 32;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            Color[] pixels = new Color[size * size];
            float half = (size - 1) * 0.5f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float dy = (y - half) / half;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float alpha = Mathf.Clamp01(1f - dist);
                    alpha = alpha * alpha;
                    pixels[y * size + x] = new Color(1f, 1f, 1f, alpha);
                }
            }
            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }

        /// <summary>
        /// Programmatically initializes standard modules on the BloodFlowEmitter ParticleSystem.
        /// </summary>
        private void ConfigureParticleSystemDefaults()
        {
            if (bloodFlowEmitter == null) return;

            var main = bloodFlowEmitter.main;
            main.playOnAwake = isActive;
            main.loop = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.6f, 1.2f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.04f, 0.08f);
            main.startSpeed = minVelocity;
            main.maxParticles = 800;

            var shape = bloodFlowEmitter.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = 18f;
            shape.radius = 0.08f;

            var emission = bloodFlowEmitter.emission;
            emission.enabled = isActive;
            emission.rateOverTime = isActive ? minEmissionRate : 0f;

            var colorOverLifetime = bloodFlowEmitter.colorOverLifetime;
            colorOverLifetime.enabled = true;
            if (dynamicCrimsonGradient == null) InitializeCrimsonGradient();
            colorOverLifetime.color = new ParticleSystem.MinMaxGradient(dynamicCrimsonGradient);

            var sizeOverLifetime = bloodFlowEmitter.sizeOverLifetime;
            sizeOverLifetime.enabled = true;
            AnimationCurve sizeCurve = new AnimationCurve();
            sizeCurve.AddKey(0f, 0.5f);
            sizeCurve.AddKey(0.3f, 1.0f);
            sizeCurve.AddKey(1f, 0.2f);
            sizeOverLifetime.size = new ParticleSystem.MinMaxCurve(1f, sizeCurve);

            if (isActive)
            {
                if (!bloodFlowEmitter.isPlaying) bloodFlowEmitter.Play();
            }
            else if (bloodFlowEmitter.isPlaying)
            {
                bloodFlowEmitter.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            }
        }

        /// <summary>
        /// Assembles an anatomical multi-stop crimson color gradient with alpha fade.
        /// </summary>
        private void InitializeCrimsonGradient()
        {
            dynamicCrimsonGradient = new Gradient();

            // Color stops: Arterial Crimson -> Mid Scarlet -> Venous Maroon
            GradientColorKey[] colorKeys = new GradientColorKey[3];
            colorKeys[0] = new GradientColorKey(systolicArterialCrimson, 0.0f);
            colorKeys[1] = new GradientColorKey(midScarletCrimson, 0.45f);
            colorKeys[2] = new GradientColorKey(diastolicVenousCrimson, 1.0f);

            // Alpha stops: soft birth fade-in, sustained opacity, graceful dissolution
            GradientAlphaKey[] alphaKeys = new GradientAlphaKey[4];
            alphaKeys[0] = new GradientAlphaKey(0.0f, 0.0f);
            alphaKeys[1] = new GradientAlphaKey(0.95f, 0.15f);
            alphaKeys[2] = new GradientAlphaKey(0.85f, 0.70f);
            alphaKeys[3] = new GradientAlphaKey(0.0f, 1.0f);

            dynamicCrimsonGradient.SetKeys(colorKeys, alphaKeys);
        }

        private void HandlePulsePhaseUpdated(float normalizedPhase)
        {
            currentPulsePhase = normalizedPhase;
        }

        private void HandlePulseIntensityChanged(float intensity)
        {
            currentPulseFactor = intensity;
        }

        private void LateUpdate()
        {
            if (!isActive || bloodFlowEmitter == null) return;

            // Retrieve current cardiac pulse intensity [0.0 - 1.0] from pulse phase & factor
            float pulseIntensity = currentPulseFactor;
            if (heartbeatPulse != null && heartbeatPulse.IsPulsing)
            {
                pulseIntensity = Mathf.Max(pulseIntensity, heartbeatPulse.CurrentPulseFactor);
                currentPulsePhase = heartbeatPulse.NormalizedPhase;
            }

            // 1. Modulate Particle Emission Rate
            float targetEmission = Mathf.Lerp(minEmissionRate, maxEmissionRate, pulseIntensity);
            currentEmissionRate = Mathf.Lerp(currentEmissionRate, targetEmission, Time.deltaTime * modulationSmoothing);

            var emission = bloodFlowEmitter.emission;
            emission.rateOverTime = currentEmissionRate;

            // 2. Modulate Particle Ejection Velocity
            float targetSpeed = Mathf.Lerp(minVelocity, maxVelocity, pulseIntensity);
            currentVelocity = Mathf.Lerp(currentVelocity, targetSpeed, Time.deltaTime * modulationSmoothing);

            var main = bloodFlowEmitter.main;
            main.startSpeed = currentVelocity;

            // 3. Modulate Dynamic Crimson Gradient Based on Systolic Blood Oxygenation
            UpdateDynamicCrimsonGradient(pulseIntensity);
        }

        /// <summary>
        /// Dynamically shifts gradient color balance towards hyper-oxygenated arterial crimson during systolic contraction.
        /// </summary>
        private void UpdateDynamicCrimsonGradient(float pulseIntensity)
        {
            if (bloodFlowEmitter == null) return;

            Color activeArterial = Color.Lerp(midScarletCrimson, systolicArterialCrimson, pulseIntensity);
            Color activeVenous = Color.Lerp(diastolicVenousCrimson, midScarletCrimson, pulseIntensity * 0.5f);

            GradientColorKey[] colorKeys = new GradientColorKey[3];
            colorKeys[0] = new GradientColorKey(activeArterial, 0.0f);
            colorKeys[1] = new GradientColorKey(Color.Lerp(midScarletCrimson, activeArterial, 0.5f), 0.4f);
            colorKeys[2] = new GradientColorKey(activeVenous, 1.0f);

            GradientAlphaKey[] alphaKeys = new GradientAlphaKey[4];
            alphaKeys[0] = new GradientAlphaKey(0.0f, 0.0f);
            alphaKeys[1] = new GradientAlphaKey(Mathf.Lerp(0.85f, 1.0f, pulseIntensity), 0.15f);
            alphaKeys[2] = new GradientAlphaKey(Mathf.Lerp(0.70f, 0.90f, pulseIntensity), 0.75f);
            alphaKeys[3] = new GradientAlphaKey(0.0f, 1.0f);

            if (dynamicCrimsonGradient == null) dynamicCrimsonGradient = new Gradient();
            dynamicCrimsonGradient.SetKeys(colorKeys, alphaKeys);

            var colorOverLifetime = bloodFlowEmitter.colorOverLifetime;
            if (colorOverLifetime.enabled)
            {
                colorOverLifetime.color = new ParticleSystem.MinMaxGradient(dynamicCrimsonGradient);
            }
        }

        /// <summary>
        /// Configures custom emission rates directly.
        /// </summary>
        public void SetEmissionRange(float minRate, float maxRate)
        {
            minEmissionRate = Mathf.Max(0f, minRate);
            maxEmissionRate = Mathf.Max(minEmissionRate, maxRate);
        }

        /// <summary>
        /// Configures custom ejection velocity range directly.
        /// </summary>
        public void SetVelocityRange(float minSpeed, float maxSpeed)
        {
            minVelocity = Mathf.Max(0.01f, minSpeed);
            maxVelocity = Mathf.Max(minVelocity, maxSpeed);
        }

        /// <summary>
        /// Reconfigures the crimson gradient colors.
        /// </summary>
        public void ConfigureCrimsonColors(Color arterial, Color mid, Color venous)
        {
            systolicArterialCrimson = arterial;
            midScarletCrimson = mid;
            diastolicVenousCrimson = venous;
            InitializeCrimsonGradient();
        }
    }
}

