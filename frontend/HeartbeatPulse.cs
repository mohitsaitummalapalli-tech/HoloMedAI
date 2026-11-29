using System;
using UnityEngine;

namespace HoloMedAI.Anatomy
{
    /// <summary>
    /// HoloMed AI - Physiological Heartbeat Pulse Controller
    /// File: Assets/Scripts/HeartbeatPulse.cs
    /// 
    /// Applies a smooth, rhythmic scaling pulsation (using Mathf.Sin) to a target 3D transform
    /// to mimic an authentic living heartbeat cycle (systole and diastole).
    /// Exposes adjustable speed and magnitude parameters in the Unity Inspector.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Anatomy/Heartbeat Pulse")]
    public class HeartbeatPulse : MonoBehaviour
    {
        public enum PulseWaveform
        {
            /// <summary>
            /// Physiological double-peak contraction (systole 'lub' + diastole 'dub') with resting phase.
            /// </summary>
            AnatomicalDualBeat,

            /// <summary>
            /// Smooth unipolar sinusoidal pulse (0 to 1 scaling cycle).
            /// </summary>
            SmoothSinusoidal,

            /// <summary>
            /// Symmetrical harmonic oscillation around baseline scale (-1 to +1).
            /// </summary>
            HarmonicOscillation
        }

        [Header("Target 3D Transform")]
        [Tooltip("Target 3D Transform to apply the heartbeat pulse to. Defaults to this transform if null.")]
        [SerializeField] private Transform targetTransform;

        public Transform TargetTransform
        {
            get => targetTransform != null ? targetTransform : transform;
            set
            {
                if (targetTransform != value)
                {
                    ResetScale();
                    targetTransform = value;
                    if (targetTransform != null)
                    {
                        baseScale = targetTransform.localScale;
                    }
                }
            }
        }

        [Header("Heartbeat Inspector Parameters")]
        [Tooltip("Adjustable pulse rhythm speed multiplier. Higher values result in faster cardiac contractions.")]
        [Range(0.1f, 5.0f)]
        public float speed = 1.0f;

        [Tooltip("Adjustable pulse scaling magnitude. Determines how much the target 3D transform expands during systole.")]
        [Range(0.001f, 0.3f)]
        public float magnitude = 0.05f;

        [Header("Rhythm & Rate Calibration")]
        [Tooltip("Base heart rate in beats per minute (BPM) at 1.0x speed. Typical resting human range is 60-100 BPM.")]
        [Range(20f, 220f)]
        [SerializeField] private float beatsPerMinute = 72f;

        [Tooltip("Mathematical waveform shape driving the pulsation.")]
        [SerializeField] private PulseWaveform waveform = PulseWaveform.AnatomicalDualBeat;

        [Tooltip("Nonlinear exponent that tightens the systolic contraction burst for realistic muscular snap.")]
        [Range(1f, 8f)]
        [SerializeField] private float pulseSharpness = 3.5f;

        [Header("3D Scaling Axis Ratios")]
        [Tooltip("Directional scaling multiplier per axis (anatomical ventricular expansion is often pronounced laterally).")]
        [SerializeField] private Vector3 axisMultiplier = new Vector3(1.0f, 1.15f, 1.0f);

        [Header("Physiological Vitals Integration (Optional)")]
        [Tooltip("Drive realistic volume-preserving myocardial contraction directly from HoloMedBioPhysicsKernel when present.")]
        [SerializeField] private bool useBioPhysicsKernel = true;

        [Tooltip("Explicit reference to HoloMedBioPhysicsKernel (auto-detected if null).")]
        [SerializeField] private HoloMedBioPhysicsKernel bioPhysicsKernel;

        [Tooltip("Automatically sync BPM with the VitalsSimulationManager if present in the scene.")]
        [SerializeField] private bool syncWithVitals = true;

        [Tooltip("Explicit reference to VitalsSimulationManager (auto-detected if null).")]
        [SerializeField] private VitalsSimulationManager vitalsManager;

        [Header("State")]
        [Tooltip("Whether the heartbeat pulsation is currently active.")]
        [SerializeField] private bool isPulsing = true;

        // Runtime state
        private Vector3 baseScale = Vector3.one;
        private float currentPhase = 0f;
        private float currentPulseFactor = 0f;
        private bool hasInitializedBaseScale = false;

        // Public Events & Callbacks
        public event Action<float> OnPulsePhaseUpdated;
        public event Action<float> OnPulseIntensityChanged;

        // Public properties
        public float Speed
        {
            get => speed;
            set => speed = Mathf.Max(0.01f, value);
        }

        public float Magnitude
        {
            get => magnitude;
            set => magnitude = Mathf.Max(0f, value);
        }

        public bool UseBioPhysicsKernel
        {
            get => useBioPhysicsKernel;
            set => useBioPhysicsKernel = value;
        }

        public float BeatsPerMinute
        {
            get => beatsPerMinute;
            set
            {
                beatsPerMinute = Mathf.Clamp(value, 1f, 300f);
                if (bioPhysicsKernel != null)
                {
                    bioPhysicsKernel.TargetHeartRateBPM = beatsPerMinute;
                }
            }
        }

        public bool IsPulsing
        {
            get => isPulsing;
            set => isPulsing = value;
        }

        public Vector3 BaseScale
        {
            get => baseScale;
            set => baseScale = value;
        }

        public PulseWaveform Waveform
        {
            get => waveform;
            set => waveform = value;
        }

        /// <summary>
        /// Current pulse phase angle in radians [0, 2*PI].
        /// </summary>
        public float CurrentPhase => currentPhase;

        /// <summary>
        /// Current normalized pulse phase progress [0.0, 1.0] across the cardiac cycle.
        /// </summary>
        public float NormalizedPhase => currentPhase / (2f * Mathf.PI);

        /// <summary>
        /// Instantaneous pulse expansion factor / intensity [0.0, 1.0].
        /// </summary>
        public float CurrentPulseFactor => currentPulseFactor;
        public float PulseIntensity => currentPulseFactor;

        private void Awake()
        {
            InitializeTarget();
        }

        private void Start()
        {
            if (useBioPhysicsKernel && bioPhysicsKernel == null)
            {
                bioPhysicsKernel = GetComponent<HoloMedBioPhysicsKernel>() ?? FindAnyObjectByType<HoloMedBioPhysicsKernel>();
            }

            if (syncWithVitals && vitalsManager == null)
            {
                vitalsManager = FindAnyObjectByType<VitalsSimulationManager>();
            }

            if (syncWithVitals && vitalsManager != null)
            {
                BeatsPerMinute = vitalsManager.heartRateBPM;
            }
        }

        private void OnEnable()
        {
            InitializeTarget();
            if (syncWithVitals)
            {
                VitalsSimulationManager.OnVitalsUpdated += HandleVitalsUpdated;
            }
        }

        private void OnDisable()
        {
            if (syncWithVitals)
            {
                VitalsSimulationManager.OnVitalsUpdated -= HandleVitalsUpdated;
            }
            ResetScale();
        }

        private void InitializeTarget()
        {
            if (targetTransform == null)
            {
                Transform child = transform.Find("Human Heart");
                targetTransform = child != null ? child : transform;
            }

            if (!hasInitializedBaseScale || baseScale == Vector3.zero)
            {
                baseScale = targetTransform != null ? targetTransform.localScale : Vector3.one;
                if (baseScale == Vector3.zero)
                {
                    baseScale = Vector3.one;
                }
                hasInitializedBaseScale = true;
            }
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            if (targetTransform == null)
            {
                Transform child = transform.Find("Human Heart");
                targetTransform = child != null ? child : transform;
            }
        }

        private void Reset()
        {
            if (targetTransform == null)
            {
                Transform child = transform.Find("Human Heart");
                targetTransform = child != null ? child : transform;
            }
        }
#endif

        private void HandleVitalsUpdated(float bpm, int systolic, int diastolic, float spo2, VitalsSimulationManager.CardiacRhythm rhythm)
        {
            if (rhythm == VitalsSimulationManager.CardiacRhythm.Asystole_Flatline || bpm <= 0.1f)
            {
                isPulsing = false;
                ResetScale();
            }
            else
            {
                isPulsing = true;
                beatsPerMinute = bpm;
            }
        }

        private void LateUpdate()
        {
            if (!isPulsing || beatsPerMinute <= 0.01f || speed <= 0.001f || magnitude <= 0.0001f)
            {
                return;
            }

            if (useBioPhysicsKernel && bioPhysicsKernel == null)
            {
                bioPhysicsKernel = GetComponent<HoloMedBioPhysicsKernel>() ?? FindAnyObjectByType<HoloMedBioPhysicsKernel>();
            }

            Transform target = TargetTransform;
            if (target == null) return;

            Vector3 scaleMultiplier;
            if (useBioPhysicsKernel && bioPhysicsKernel != null && bioPhysicsKernel.isActiveAndEnabled)
            {
                // Keep kernel pacemaker aligned with explicit BPM scaling speed
                float effectiveKernelBpm = Mathf.Clamp(beatsPerMinute * speed, 30f, 220f);
                if (!Mathf.Approximately(bioPhysicsKernel.TargetHeartRateBPM, effectiveKernelBpm))
                {
                    bioPhysicsKernel.TargetHeartRateBPM = effectiveKernelBpm;
                }

                float angularVelocity = (effectiveKernelBpm / 60f) * (2f * Mathf.PI);
                currentPhase += Time.deltaTime * angularVelocity;
                if (currentPhase >= 2f * Mathf.PI)
                {
                    currentPhase %= (2f * Mathf.PI);
                }

                // Volume-preserving anisotropic myocardial contraction (s_x * s_y * s_z ~= 1.0)
                float strain = Mathf.Clamp01(bioPhysicsKernel.NormalizedContractionStrain);
                currentPulseFactor = strain;

                float radialContract = Mathf.Clamp(strain * magnitude * 1.15f, 0f, 0.28f);
                float lateralScale = Mathf.Max(0.65f, 1f - radialContract);
                float longitudinalScale = 1f / Mathf.Max(0.25f, lateralScale * lateralScale);
                float modulatedLong = Mathf.Lerp(1f, longitudinalScale, Mathf.Clamp01(axisMultiplier.y * 0.85f));
                float invSqrtLong = 1f / Mathf.Sqrt(Mathf.Max(0.4f, modulatedLong));

                scaleMultiplier = new Vector3(
                    invSqrtLong * (1f + 0.08f * (axisMultiplier.x - 1f) * magnitude * strain),
                    modulatedLong,
                    invSqrtLong * (1f + 0.08f * (axisMultiplier.z - 1f) * magnitude * strain)
                );
            }
            else
            {
                // Calculate cycle frequency modulated by speed parameter:
                // Angular velocity = speed * (BPM / 60) * 2 * PI
                float effectiveBPM = beatsPerMinute * speed;
                float angularVelocity = (effectiveBPM / 60f) * (2f * Mathf.PI);
                currentPhase += Time.deltaTime * angularVelocity;

                // Wrap phase cleanly to [0, 2*PI]
                if (currentPhase >= 2f * Mathf.PI)
                {
                    currentPhase %= (2f * Mathf.PI);
                }

                // Compute scaling factor using Mathf.Sin
                currentPulseFactor = EvaluatePulse(currentPhase);

                // Apply directional scaling to the target transform using magnitude
                scaleMultiplier = new Vector3(
                    1f + (axisMultiplier.x * magnitude * currentPulseFactor),
                    1f + (axisMultiplier.y * magnitude * currentPulseFactor),
                    1f + (axisMultiplier.z * magnitude * currentPulseFactor)
                );
            }

            target.localScale = Vector3.Scale(baseScale, scaleMultiplier);

            // Fire phase callbacks for connected subsystems (e.g. BloodFlowController)
            OnPulsePhaseUpdated?.Invoke(NormalizedPhase);
            OnPulseIntensityChanged?.Invoke(currentPulseFactor);
        }

        /// <summary>
        /// Evaluates the normalized pulse intensity at the given phase angle using Mathf.Sin.
        /// </summary>
        /// <param name="phase">Phase angle in radians [0, 2*PI].</param>
        /// <returns>Pulse expansion multiplier.</returns>
        public float EvaluatePulse(float phase)
        {
            switch (waveform)
            {
                case PulseWaveform.AnatomicalDualBeat:
                default:
                    // Primary systolic contraction (S1 'lub'): major ventricular ejection
                    float primarySin = Mathf.Max(0f, Mathf.Sin(phase));
                    float primaryBeat = Mathf.Pow(primarySin, pulseSharpness);

                    // Secondary diastolic recoil (S2 'dub'): aortic/pulmonic valve closure
                    // Phase-shifted harmonic component
                    float secondaryPhase = (phase * 2f) - (Mathf.PI * 0.45f);
                    float secondarySin = Mathf.Max(0f, Mathf.Sin(secondaryPhase));
                    float secondaryBeat = Mathf.Pow(secondarySin, pulseSharpness) * 0.42f;

                    // Remaining fraction of the cycle [phase > PI] represents diastolic filling rest
                    return primaryBeat + secondaryBeat;

                case PulseWaveform.SmoothSinusoidal:
                    // Unipolar sine wave oscillating between 0.0 (rest) and 1.0 (peak)
                    float unipolarSin = (Mathf.Sin(phase - (Mathf.PI * 0.5f)) + 1f) * 0.5f;
                    return Mathf.Pow(unipolarSin, pulseSharpness);

                case PulseWaveform.HarmonicOscillation:
                    // Direct symmetric sine oscillation between -1.0 and +1.0
                    return Mathf.Sin(phase);
            }
        }

        /// <summary>
        /// Resets the target transform back to its unmodulated base scale.
        /// </summary>
        public void ResetScale()
        {
            if (targetTransform != null && baseScale != Vector3.zero)
            {
                targetTransform.localScale = baseScale;
            }
        }

        /// <summary>
        /// Recalibrates and captures the current localScale of the target transform as the new base scale.
        /// Call this when the organ has been zoomed or permanently resized.
        /// </summary>
        public void CaptureCurrentScaleAsBase()
        {
            if (TargetTransform != null)
            {
                baseScale = TargetTransform.localScale;
            }
        }

        /// <summary>
        /// Starts or resumes heartbeat pulsation.
        /// </summary>
        public void Play()
        {
            isPulsing = true;
        }

        /// <summary>
        /// Pauses heartbeat pulsation and restores rest scale.
        /// </summary>
        public void Pause()
        {
            isPulsing = false;
            ResetScale();
        }

        /// <summary>
        /// Sets a new pulse speed multiplier.
        /// </summary>
        public void SetSpeed(float newSpeed)
        {
            Speed = newSpeed;
        }

        /// <summary>
        /// Sets a new pulse magnitude.
        /// </summary>
        public void SetMagnitude(float newMagnitude)
        {
            Magnitude = newMagnitude;
        }

        /// <summary>
        /// Sets a new heart rate in Beats Per Minute.
        /// </summary>
        public void SetBPM(float bpm)
        {
            BeatsPerMinute = bpm;
        }
    }
}
