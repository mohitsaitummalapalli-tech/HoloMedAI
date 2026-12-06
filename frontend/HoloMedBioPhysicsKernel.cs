using System;
using UnityEngine;

namespace HoloMedAI.Anatomy
{
    /// <summary>
    /// HoloMed AI - Computational Biophysics, Hemodynamics & Biochemistry Kernel
    /// File: Assets/Scripts/HoloMedBioPhysicsKernel.cs
    ///
    /// Implements:
    /// 1. Fixed-step 4th-Order Runge-Kutta (RK4) solver coupling:
    ///    - 0D Aliev-Panfilov cardiac excitation-recovery ODEs (u, v; k=8.0, a=0.15, eps0=0.002, mu1=0.2, mu2=0.3, tau=12.9 ms)
    ///    - Suga-Sagawa time-varying elastance E(t)
    ///    - 3-Element Windkessel arterial model (Rc, Rp, C)
    /// 2. Computational Electrochemistry & Oxygen Kinetics:
    ///    - Nernst reversal potentials & Goldman-Hodgkin-Katz (GHK) resting potential Vm
    ///    - Hill-Bohr oxygen dissociation curve S_O2(P_O2, pH, tempC)
    ///    - Beer-Lambert 3-wavelength spectral transmittance (660nm, 540nm, 450nm) for ArterialColor & VenousColor
    /// 3. Hemodynamic Rheology & Discrete Kalman Filter:
    ///    - Carreau-Yasuda shear-thinning viscosity mu(shearRate) & Womersley number alpha
    ///    - ScalarKalmanFilter & Vector2KalmanFilter for smooth UDP 5052 gesture delta filtering
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Anatomy/HoloMed BioPhysics Kernel")]
    public class HoloMedBioPhysicsKernel : MonoBehaviour
    {
        /// <summary>
        /// Lightweight 2-state constant-velocity Discrete Kalman Filter ([position, velocity]^T)
        /// for smoothing UDP 5052 depth/angle gesture deltas cleanly without deadzone stutter.
        /// </summary>
        [Serializable]
        public class ScalarKalmanFilter
        {
            [SerializeField] private float processNoisePos = 0.002f;
            [SerializeField] private float processNoiseVel = 0.05f;
            [SerializeField] private float measurementNoise = 0.02f;

            private float xPos;
            private float xVel;
            private float p00 = 1f;
            private float p01;
            private float p10;
            private float p11 = 1f;
            private bool initialized;

            public float Value => xPos;
            public float Velocity => xVel;

            public ScalarKalmanFilter() { }

            public ScalarKalmanFilter(float qPos, float qVel, float rNoise)
            {
                processNoisePos = Mathf.Max(1e-6f, qPos);
                processNoiseVel = Mathf.Max(1e-6f, qVel);
                measurementNoise = Mathf.Max(1e-6f, rNoise);
            }

            public void Reset(float initialValue = 0f)
            {
                xPos = initialValue;
                xVel = 0f;
                p00 = 1f;
                p01 = 0f;
                p10 = 0f;
                p11 = 1f;
                initialized = false;
            }

            /// <summary>
            /// Integrates a noisy delta measurement into the filtered state estimate.
            /// Returns the smoothed delta increment produced by this step.
            /// </summary>
            public float FilterDelta(float measuredDelta, float dt)
            {
                float prev = xPos;
                float filtered = Step(xPos + measuredDelta, dt);
                return filtered - prev;
            }

            /// <summary>
            /// Standard predict + update cycle for a noisy scalar measurement.
            /// </summary>
            public float Step(float measurement, float dt)
            {
                if (float.IsNaN(measurement) || float.IsInfinity(measurement)) return xPos;
                float safeDt = Mathf.Clamp(dt, 0.001f, 0.1f);

                if (!initialized)
                {
                    xPos = measurement;
                    xVel = 0f;
                    initialized = true;
                    return xPos;
                }

                // 1. Predict: x = F*x, P = F*P*F^T + Q
                float predPos = xPos + xVel * safeDt;
                float predVel = xVel;

                float dt2 = safeDt * safeDt;
                float fp00 = p00 + safeDt * (p10 + p01) + dt2 * p11 + processNoisePos;
                float fp01 = p01 + safeDt * p11;
                float fp10 = p10 + safeDt * p11;
                float fp11 = p11 + processNoiseVel;

                // 2. Update: K = P*H^T / (H*P*H^T + R), H = [1, 0]
                float innovation = measurement - predPos;
                float s = Mathf.Max(1e-6f, fp00 + measurementNoise);
                float k0 = fp00 / s;
                float k1 = fp10 / s;

                xPos = predPos + k0 * innovation;
                xVel = predVel + k1 * innovation;

                p00 = (1f - k0) * fp00;
                p01 = (1f - k0) * fp01;
                p10 = fp10 - k1 * fp00;
                p11 = fp11 - k1 * fp01;

                return xPos;
            }
        }

        /// <summary>
        /// 2D Discrete Kalman Filter wrapper pairing two ScalarKalmanFilter channels.
        /// </summary>
        [Serializable]
        public class Vector2KalmanFilter
        {
            private readonly ScalarKalmanFilter filterX = new ScalarKalmanFilter();
            private readonly ScalarKalmanFilter filterY = new ScalarKalmanFilter();

            public void Reset(Vector2 initial = default)
            {
                filterX.Reset(initial.x);
                filterY.Reset(initial.y);
            }

            public Vector2 Step(Vector2 measurement, float dt)
            {
                return new Vector2(filterX.Step(measurement.x, dt), filterY.Step(measurement.y, dt));
            }

            public Vector2 FilterDelta(Vector2 deltaMeasurement, float dt)
            {
                return new Vector2(filterX.FilterDelta(deltaMeasurement.x, dt), filterY.FilterDelta(deltaMeasurement.y, dt));
            }
        }

        [Header("Cardiac Pacemaker & Solver Timing")]
        [Range(30f, 220f)]
        [SerializeField] private float targetHeartRateBPM = 72f;
        [SerializeField] private float rk4FixedStepSec = 0.001f;
        [SerializeField] private bool pauseSimulation = false;

        [Header("Aliev-Panfilov 0D Electrophysiology Constants")]
        [SerializeField] private float apK = 8.0f;
        [SerializeField] private float apA = 0.15f;
        [SerializeField] private float apEpsilon0 = 0.002f;
        [SerializeField] private float apMu1 = 0.2f;
        [SerializeField] private float apMu2 = 0.3f;
        [SerializeField] private float apTimeScaleTauSec = 0.0129f; // 12.9 ms

        [Header("Suga-Sagawa LV Elastance & 3-Element Windkessel")]
        [SerializeField] private float eMaxMmHgPerMl = 2.45f;
        [SerializeField] private float eMinMmHgPerMl = 0.075f;
        [SerializeField] private float deadVolumeMl = 10.0f;
        [SerializeField] private float leftAtrialPressureMmHg = 11.5f;
        [SerializeField] private float mitralResistance = 0.015f;
        [SerializeField] private float characteristicResistanceRc = 0.038f; // mmHg*s/mL
        [SerializeField] private float peripheralResistanceRp = 1.05f;      // mmHg*s/mL
        [SerializeField] private float arterialComplianceC = 1.45f;         // mL/mmHg
        [SerializeField] private float venousPressureMmHg = 4.0f;

        [Header("Electrochemistry (Human Serum & Myocyte Concentrations mM)")]
        [SerializeField] private float potassiumOutMm = 4.0f;
        [SerializeField] private float potassiumInMm = 140.0f;
        [SerializeField] private float sodiumOutMm = 140.0f;
        [SerializeField] private float sodiumInMm = 12.0f;
        [SerializeField] private float chlorideOutMm = 104.0f;
        [SerializeField] private float chlorideInMm = 10.0f;

        [Header("Blood Gases & Hematology")]
        [Range(6.8f, 7.8f)] [SerializeField] private float arterialPH = 7.40f;
        [Range(10f, 600f)] [SerializeField] private float arterialPO2MmHg = 95.0f;
        [Range(10f, 100f)] [SerializeField] private float venousPO2MmHg = 40.0f;
        [Range(30f, 43f)] [SerializeField] private float bodyTempCelsius = 37.0f;
        [Range(3f, 24f)] [SerializeField] private float hemoglobinGPerDl = 14.5f;

        [Header("Hemodynamic Rheology (Carreau-Yasuda & Aorta)")]
        [SerializeField] private float representativeShearRatePerSec = 180f;
        [SerializeField] private float aorticRadiusMeters = 0.012f;
        [SerializeField] private float bloodDensityKgPerM3 = 1060f;

        // RK4 Integrator State: [0]=u, [1]=v, [2]=mechanicalActivation, [3]=V_lv (mL), [4]=P_windkessel (mmHg)
        private double stateU;
        private double stateV;
        private double stateActivation;
        private double stateVolumeMl = 122.0;
        private double stateWindkesselMmHg = 80.0;

        private float simAccumulator;
        private float cycleTimerSec;
        private double currentBeatMaxVol = 122.0;
        private double currentBeatMinVol = 48.0;
        private double currentBeatMaxAoP = 120.0;
        private double currentBeatMinAoP = 80.0;
        private bool wasDepolarized;

        public event Action OnVitalsChanged;
        public bool IsApplyingRemoteSync { get; set; }

        // Public Physiological Readouts
        public float TargetHeartRateBPM
        {
            get => targetHeartRateBPM;
            set
            {
                if (!IsFinite(value)) return;
                float clamped = Mathf.Clamp(value, 30f, 220f);
                bool changed = Mathf.Abs(clamped - targetHeartRateBPM) > 0.01f;
                targetHeartRateBPM = clamped;
                if (changed && !IsApplyingRemoteSync)
                {
                    OnVitalsChanged?.Invoke();
                }
            }
        }

        public float HeartRateBPM => targetHeartRateBPM;
        public float MembranePotential_mV { get; private set; } = -85.0f;
        public float LeftVentricularPressure_mmHg { get; private set; } = 10.0f;
        public float AorticPressure_mmHg { get; private set; } = 80.0f;
        public float LeftVentricularVolume_mL { get; private set; } = 120.0f;
        public float SystolicPressure_mmHg { get; private set; } = 120.0f;
        public float DiastolicPressure_mmHg { get; private set; } = 80.0f;
        public float StrokeVolume_mL { get; private set; } = 72.0f;
        public float EjectionFraction_Percent { get; private set; } = 60.0f;
        public float CardiacOutput_LMin { get; private set; } = 5.18f;
        public float NormalizedContractionStrain { get; private set; } = 0.0f;

        // Electrochemistry, Oxygen & Biophotonics Readouts
        public float NernstPotassium_mV { get; private set; } = -94.9f;
        public float NernstSodium_mV { get; private set; } = 65.7f;
        public float NernstChloride_mV { get; private set; } = -62.5f;
        public float RestingMembranePotential_mV { get; private set; } = -85.2f; // GHK Vm
        public float OxygenSaturation_SO2_Percent { get; private set; } = 97.2f;
        public float P50_mmHg { get; private set; } = 26.8f;
        public Color ArterialColor { get; private set; } = new Color(0.92f, 0.06f, 0.14f, 1f);
        public Color VenousColor { get; private set; } = new Color(0.42f, 0.02f, 0.08f, 1f);

        // Rheology & Clinical Abnormality Flags (CHEM.md)
        public float EffectiveViscosity_mPaS { get; private set; } = 3.7f;
        public float WomersleyAlpha { get; private set; } = 17.8f;
        public bool IsHyperkalemic => potassiumOutMm > 5.5f;
        public bool IsHypokalemic => potassiumOutMm < 3.5f;
        public bool IsAcidotic => arterialPH < 7.35f;
        public bool IsAlkalotic => arterialPH > 7.45f;
        public bool IsHypoxic => OxygenSaturation_SO2_Percent < 90.0f || arterialPO2MmHg < 60.0f;
        public string ClinicalStatusSummary { get; private set; } = "Normokalemic | Normal Acid-Base | Normoxic";

        // Inspector-accessible biochemical inputs
        public float PotassiumOutMm { get => potassiumOutMm; set { if (IsFinite(value)) { potassiumOutMm = Mathf.Clamp(value, 1.5f, 10.0f); RecomputeBiochemistryAndRheology(); if (!IsApplyingRemoteSync) OnVitalsChanged?.Invoke(); } } }
        public float ArterialPH { get => arterialPH; set { if (IsFinite(value)) { arterialPH = Mathf.Clamp(value, 6.8f, 7.8f); RecomputeBiochemistryAndRheology(); if (!IsApplyingRemoteSync) OnVitalsChanged?.Invoke(); } } }
        public float ArterialPO2MmHg { get => arterialPO2MmHg; set { if (IsFinite(value)) { arterialPO2MmHg = Mathf.Clamp(value, 10f, 600f); RecomputeBiochemistryAndRheology(); if (!IsApplyingRemoteSync) OnVitalsChanged?.Invoke(); } } }
        public float HemoglobinGPerDl { get => hemoglobinGPerDl; set { if (IsFinite(value)) { hemoglobinGPerDl = Mathf.Clamp(value, 3f, 24f); RecomputeBiochemistryAndRheology(); if (!IsApplyingRemoteSync) OnVitalsChanged?.Invoke(); } } }

        private void Awake()
        {
            InitializeSolverSteadyState();
            RecomputeBiochemistryAndRheology();
        }

        private void OnEnable()
        {
            RecomputeBiochemistryAndRheology();
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            targetHeartRateBPM = IsFinite(targetHeartRateBPM) ? Mathf.Clamp(targetHeartRateBPM, 30f, 220f) : 72f;
            rk4FixedStepSec = IsFinite(rk4FixedStepSec) ? Mathf.Clamp(rk4FixedStepSec, 0.00025f, 0.005f) : 0.001f;
            RecomputeBiochemistryAndRheology();
        }
#endif

        private void Update()
        {
            if (pauseSimulation) return;

            float rawDt = Time.deltaTime;
            if (!IsFinite(rawDt) || rawDt <= 0f) return;
            float dt = Mathf.Min(rawDt, 0.05f);
            simAccumulator += dt;

            float h = Mathf.Clamp(rk4FixedStepSec, 0.00025f, 0.004f);
            int maxSubsteps = 80;
            int steps = 0;

            while (simAccumulator >= h && steps < maxSubsteps)
            {
                StepCoupledSystemRK4(h);
                simAccumulator -= h;
                steps++;
            }

            if (steps == maxSubsteps && simAccumulator > h * 4f)
            {
                simAccumulator = 0f;
            }
        }

        /// <summary>
        /// Updates electrophysiology & blood-gas parameters dynamically from scanned patient reports or UI controls.
        /// Pass negative/zero or non-finite values to leave a specific lab marker unchanged.
        /// </summary>
        public void ApplyLabValues(
            float bpm = -1f,
            float potassium_mM = -1f,
            float pH = -1f,
            float pO2_mmHg = -1f,
            float hemoglobin_gPerdL = -1f)
        {
            if (IsFinite(bpm) && bpm > 0f) targetHeartRateBPM = Mathf.Clamp(bpm, 30f, 220f);
            if (IsFinite(potassium_mM) && potassium_mM > 0f) potassiumOutMm = Mathf.Clamp(potassium_mM, 1.5f, 10.0f);
            if (IsFinite(pH) && pH > 0f) arterialPH = Mathf.Clamp(pH, 6.8f, 7.8f);
            if (IsFinite(pO2_mmHg) && pO2_mmHg > 0f) arterialPO2MmHg = Mathf.Clamp(pO2_mmHg, 10f, 600f);
            if (IsFinite(hemoglobin_gPerdL) && hemoglobin_gPerdL > 0f) hemoglobinGPerDl = Mathf.Clamp(hemoglobin_gPerdL, 3f, 24f);

            RecomputeBiochemistryAndRheology();
            if (!IsApplyingRemoteSync)
            {
                OnVitalsChanged?.Invoke();
            }
        }

        /// <summary>
        /// Applies authoritative remote physiological vitals over LAN sync without echoing OnVitalsChanged.
        /// </summary>
        public void ApplyRemoteVitals(
            float bpm = -1f,
            float potassium_mM = -1f,
            float pH = -1f,
            float pO2_mmHg = -1f,
            float hemoglobin_gPerdL = -1f)
        {
            bool prev = IsApplyingRemoteSync;
            IsApplyingRemoteSync = true;
            try
            {
                ApplyLabValues(bpm, potassium_mM, pH, pO2_mmHg, hemoglobin_gPerdL);
            }
            finally
            {
                IsApplyingRemoteSync = prev;
            }
        }

        /// <summary>
        /// Resets clinical biochemistry and BPM back to standard resting adult physiology.
        /// </summary>
        public void ResetToNormalPhysiology()
        {
            targetHeartRateBPM = 72f;
            potassiumOutMm = 4.0f;
            sodiumOutMm = 140.0f;
            chlorideOutMm = 104.0f;
            arterialPH = 7.40f;
            arterialPO2MmHg = 95.0f;
            venousPO2MmHg = 40.0f;
            bodyTempCelsius = 37.0f;
            hemoglobinGPerDl = 14.5f;
            InitializeSolverSteadyState();
            RecomputeBiochemistryAndRheology();
            if (!IsApplyingRemoteSync)
            {
                OnVitalsChanged?.Invoke();
            }
        }

        private void InitializeSolverSteadyState()
        {
            stateU = 0.0;
            stateV = 0.0;
            stateActivation = 0.0;
            stateVolumeMl = 122.0;
            stateWindkesselMmHg = 80.0;
            cycleTimerSec = 0f;
            simAccumulator = 0f;
            wasDepolarized = false;

            currentBeatMaxVol = 122.0;
            currentBeatMinVol = 50.0;
            currentBeatMaxAoP = 120.0;
            currentBeatMinAoP = 80.0;

            RecomputeBiochemistryAndRheology();

            // Pre-warm ~3.5 seconds cleanly so LV Volume & 3-Element Windkessel start in homeostatic equilibrium
            double h = 0.002;
            for (int i = 0; i < 1800; i++)
            {
                StepCoupledSystemRK4(h);
            }
        }

        private void StepCoupledSystemRK4(double dt)
        {
            double beatPeriodSec = 60.0 / Math.Max(30.0, targetHeartRateBPM);
            cycleTimerSec += (float)dt;
            if (cycleTimerSec >= beatPeriodSec)
            {
                cycleTimerSec -= (float)beatPeriodSec;

                // Commit completed cardiac cycle hemodynamic totals
                double sv = Math.Max(5.0, currentBeatMaxVol - currentBeatMinVol);
                double edv = Math.Max(sv, currentBeatMaxVol);
                StrokeVolume_mL = (float)sv;
                EjectionFraction_Percent = Mathf.Clamp((float)((sv / edv) * 100.0), 5f, 92f);
                CardiacOutput_LMin = Mathf.Max(0.2f, (float)((sv * targetHeartRateBPM) / 1000.0));
                SystolicPressure_mmHg = (float)currentBeatMaxAoP;
                DiastolicPressure_mmHg = (float)currentBeatMinAoP;

                currentBeatMaxVol = stateVolumeMl;
                currentBeatMinVol = stateVolumeMl;
                currentBeatMaxAoP = stateWindkesselMmHg;
                currentBeatMinAoP = stateWindkesselMmHg;
            }

            // Pacemaker sinoatrial impulse (16 ms suprathreshold stimulus at t=0 of beat cycle)
            double stimCurrent = (cycleTimerSec < 0.016f && stateU < 0.35) ? 1.25 : 0.0;

            // Classic 4th-Order Runge-Kutta integration across coupled 5D ODE vector
            Derivatives(stateU, stateV, stateActivation, stateVolumeMl, stateWindkesselMmHg, stimCurrent,
                out double k1u, out double k1v, out double k1a, out double k1V, out double k1P);

            double h2 = dt * 0.5;
            Derivatives(
                stateU + h2 * k1u, stateV + h2 * k1v, stateActivation + h2 * k1a,
                stateVolumeMl + h2 * k1V, stateWindkesselMmHg + h2 * k1P, stimCurrent,
                out double k2u, out double k2v, out double k2a, out double k2V, out double k2P);

            Derivatives(
                stateU + h2 * k2u, stateV + h2 * k2v, stateActivation + h2 * k2a,
                stateVolumeMl + h2 * k2V, stateWindkesselMmHg + h2 * k2P, stimCurrent,
                out double k3u, out double k3v, out double k3a, out double k3V, out double k3P);

            Derivatives(
                stateU + dt * k3u, stateV + dt * k3v, stateActivation + dt * k3a,
                stateVolumeMl + dt * k3V, stateWindkesselMmHg + dt * k3P, stimCurrent,
                out double k4u, out double k4v, out double k4a, out double k4V, out double k4P);

            const double inv6 = 1.0 / 6.0;
            stateU = ClampDouble(stateU + dt * inv6 * (k1u + 2.0 * k2u + 2.0 * k3u + k4u), 0.0, 1.35);
            stateV = ClampDouble(stateV + dt * inv6 * (k1v + 2.0 * k2v + 2.0 * k3v + k4v), 0.0, 5.0);
            stateActivation = ClampDouble(stateActivation + dt * inv6 * (k1a + 2.0 * k2a + 2.0 * k3a + k4a), 0.0, 1.0);
            stateVolumeMl = ClampDouble(stateVolumeMl + dt * inv6 * (k1V + 2.0 * k2V + 2.0 * k3V + k4V), deadVolumeMl + 2.0, 240.0);
            stateWindkesselMmHg = ClampDouble(stateWindkesselMmHg + dt * inv6 * (k1P + 2.0 * k2P + 2.0 * k3P + k4P), 15.0, 260.0);

            ComputePressures(stateActivation, stateVolumeMl, stateWindkesselMmHg, out double lvP, out double aoP, out _);

            if (stateVolumeMl > currentBeatMaxVol) currentBeatMaxVol = stateVolumeMl;
            if (stateVolumeMl < currentBeatMinVol) currentBeatMinVol = stateVolumeMl;
            if (aoP > currentBeatMaxAoP) currentBeatMaxAoP = aoP;
            if (aoP < currentBeatMinAoP) currentBeatMinAoP = aoP;

            if (!wasDepolarized && stateU > 0.5)
            {
                wasDepolarized = true;
            }
            else if (wasDepolarized && stateU < 0.15)
            {
                wasDepolarized = false;
            }

            // Update public telemetry properties
            double vRest = RestingMembranePotential_mV;
            MembranePotential_mV = (float)(vRest + (24.0 - vRest) * ClampDouble(stateU, 0.0, 1.08));
            LeftVentricularPressure_mmHg = (float)lvP;
            AorticPressure_mmHg = (float)aoP;
            LeftVentricularVolume_mL = (float)stateVolumeMl;

            double volSpan = Math.Max(15.0, currentBeatMaxVol - currentBeatMinVol);
            double volStrain = ClampDouble((currentBeatMaxVol - stateVolumeMl) / volSpan, 0.0, 1.0);
            NormalizedContractionStrain = Mathf.Clamp01((float)(0.65 * stateActivation + 0.35 * volStrain));
        }

        private void Derivatives(
            double u,
            double v,
            double act,
            double volMl,
            double pWindkesselMmHg,
            double stimCurrent,
            out double duDt,
            out double dvDt,
            out double dActDt,
            out double dVolDt,
            out double dWindkesselDt)
        {
            double safeU = ClampDouble(u, 0.0, 1.35);
            double safeV = ClampDouble(v, 0.0, 5.0);

            // Restitution speed scaling keeps AP duration shorter under tachycardia (natural APD restitution)
            double rateCompression = Math.Max(1.0, targetHeartRateBPM / 75.0);
            double tau = Math.Max(0.004, apTimeScaleTauSec / Math.Pow(rateCompression, 0.35));

            // 1. Aliev-Panfilov ODEs
            double apF = apK * safeU * (safeU - apA) * (1.0 - safeU) - safeU * safeV + stimCurrent;
            double eps = apEpsilon0 + (apMu1 * safeV) / (apMu2 + safeU);
            double apG = eps * (-safeV - apK * safeU * (safeU - apA - 1.0));

            duDt = apF / tau;
            dvDt = apG / tau;

            // 2. Smooth Ca2+-mediated excitation-contraction coupling (EC coupling)
            double targetAct = smoothstepDouble(0.15, 0.88, safeU);
            double tauEc = targetAct > act ? 0.048 : 0.095;
            dActDt = (targetAct - act) / tauEc;

            // 3. Suga-Sagawa elastance + 3-Element Windkessel arterial ODEs
            ComputePressures(act, volMl, pWindkesselMmHg, out double lvP, out _, out double qAo);
            double qMitral = lvP < leftAtrialPressureMmHg
                ? (leftAtrialPressureMmHg - lvP) / Math.Max(0.002, mitralResistance)
                : 0.0;

            dVolDt = qMitral - qAo;
            double qPeriphery = (pWindkesselMmHg - venousPressureMmHg) / Math.Max(0.1, peripheralResistanceRp);
            dWindkesselDt = (qAo - qPeriphery) / Math.Max(0.1, arterialComplianceC);
        }

        private void ComputePressures(double act, double volMl, double pWindkesselMmHg, out double lvP, out double aoP, out double qAo)
        {
            double actShaped = Math.Pow(ClampDouble(act, 0.0, 1.0), 1.35);
            double elastance = eMinMmHgPerMl + (eMaxMmHgPerMl - eMinMmHgPerMl) * actShaped;
            lvP = Math.Max(0.0, elastance * Math.Max(0.0, volMl - deadVolumeMl));

            double rcSafe = Math.Max(0.005, characteristicResistanceRc);
            qAo = lvP > pWindkesselMmHg ? (lvP - pWindkesselMmHg) / rcSafe : 0.0;
            aoP = pWindkesselMmHg + qAo * rcSafe;
        }

        public static double CalculateNernstPotentialMv(double concOutMm, double concInMm, int valenceZ, double tempCelsius = 37.0)
        {
            if (valenceZ == 0 || !IsFinite(concOutMm) || !IsFinite(concInMm) || !IsFinite(tempCelsius)) return 0.0;
            const double gasR = 8.3144626;
            const double faradayF = 96485.33212;
            double tempKelvin = 273.15 + ClampDouble(tempCelsius, 30.0, 43.0);
            double safeOut = Math.Max(1e-4, concOutMm);
            double safeIn = Math.Max(1e-4, concInMm);
            return ((gasR * tempKelvin) / (valenceZ * faradayF)) * 1000.0 * Math.Log(safeOut / safeIn);
        }

        /// <summary>
        /// Evaluates Nernst reversal potentials, GHK Vm, Hill-Bohr S_O2, Beer-Lambert optical blood colors,
        /// Carreau-Yasuda effective blood viscosity, ascending aortic Womersley number, and clinical flags.
        /// </summary>
        public void RecomputeBiochemistryAndRheology()
        {
            const double gasR = 8.3144626;
            const double faradayF = 96485.33212;

            bodyTempCelsius = IsFinite(bodyTempCelsius) ? Mathf.Clamp(bodyTempCelsius, 30f, 43f) : 37f;
            arterialPH = IsFinite(arterialPH) ? Mathf.Clamp(arterialPH, 6.8f, 7.8f) : 7.40f;
            arterialPO2MmHg = IsFinite(arterialPO2MmHg) ? Mathf.Clamp(arterialPO2MmHg, 10f, 600f) : 95f;
            venousPO2MmHg = IsFinite(venousPO2MmHg) ? Mathf.Clamp(venousPO2MmHg, 10f, 100f) : 40f;
            hemoglobinGPerDl = IsFinite(hemoglobinGPerDl) ? Mathf.Clamp(hemoglobinGPerDl, 3f, 24f) : 14.5f;
            potassiumOutMm = IsFinite(potassiumOutMm) ? Mathf.Clamp(potassiumOutMm, 1.5f, 10.0f) : 4.0f;

            double tempKelvin = 273.15 + bodyTempCelsius;
            double rtOverF_mV = (gasR * tempKelvin / faradayF) * 1000.0;

            // 1. Nernst reversal potentials (mV) with exact valence z (+1 for K+/Na+, -1 for Cl-)
            double kOut = IsFinite(potassiumOutMm) ? Math.Max(0.1, potassiumOutMm) : 4.0;
            double kIn = IsFinite(potassiumInMm) ? Math.Max(1.0, potassiumInMm) : 140.0;
            double naOut = IsFinite(sodiumOutMm) ? Math.Max(1.0, sodiumOutMm) : 140.0;
            double naIn = IsFinite(sodiumInMm) ? Math.Max(0.5, sodiumInMm) : 12.0;
            double clOut = IsFinite(chlorideOutMm) ? Math.Max(1.0, chlorideOutMm) : 104.0;
            double clIn = IsFinite(chlorideInMm) ? Math.Max(0.5, chlorideInMm) : 10.0;

            NernstPotassium_mV = (float)CalculateNernstPotentialMv(kOut, kIn, +1, bodyTempCelsius);
            NernstSodium_mV = (float)CalculateNernstPotentialMv(naOut, naIn, +1, bodyTempCelsius);
            NernstChloride_mV = (float)CalculateNernstPotentialMv(clOut, clIn, -1, bodyTempCelsius);

            // 2. Goldman-Hodgkin-Katz (GHK) resting potential (P_K : P_Na : P_Cl = 1.0 : 0.025 : 0.40)
            const double pk = 1.0;
            const double pna = 0.025;
            const double pcl = 0.40;
            double numerator = pk * kOut + pna * naOut + pcl * clIn;
            double denominator = pk * kIn + pna * naIn + pcl * clOut;
            RestingMembranePotential_mV = (float)(rtOverF_mV * Math.Log(numerator / Math.Max(1e-6, denominator)));

            // 3. Hill-Bohr Oxygen Dissociation S_O2(P_O2, pH, tempC)
            double p50 = CalculateBohrShiftedP50(arterialPH, bodyTempCelsius);
            P50_mmHg = (float)p50;

            double satArterial = EvaluateHillSaturation(arterialPO2MmHg, p50);
            double satVenous = EvaluateHillSaturation(venousPO2MmHg, p50);
            OxygenSaturation_SO2_Percent = (float)(satArterial * 100.0);

            // 4. Beer-Lambert 3-wavelength spectral transmittance (660nm, 540nm, 450nm)
            ArterialColor = ComputeBeerLambertBloodColor(satArterial, hemoglobinGPerDl);
            VenousColor = ComputeBeerLambertBloodColor(satVenous, hemoglobinGPerDl);

            // 5. Carreau-Yasuda non-Newtonian blood viscosity & Womersley number
            float shear = IsFinite(representativeShearRatePerSec) ? Mathf.Max(0.1f, representativeShearRatePerSec) : 180f;
            float muPaS = EvaluateCarreauYasudaViscosity(shear, hemoglobinGPerDl);
            EffectiveViscosity_mPaS = muPaS * 1000.0f;

            float safeRadius = IsFinite(aorticRadiusMeters) ? Mathf.Max(0.001f, aorticRadiusMeters) : 0.012f;
            float safeDensity = IsFinite(bloodDensityKgPerM3) ? Mathf.Max(100f, bloodDensityKgPerM3) : 1060f;
            float omega = 2.0f * Mathf.PI * Mathf.Max(30f, targetHeartRateBPM) / 60.0f;
            WomersleyAlpha = safeRadius * Mathf.Sqrt((omega * safeDensity) / Mathf.Max(1e-4f, muPaS));

            string kFlag = IsHyperkalemic ? "Hyperkalemia" : (IsHypokalemic ? "Hypokalemia" : "Normokalemic");
            string phFlag = IsAcidotic ? "Acidosis" : (IsAlkalotic ? "Alkalosis" : "Normal Acid-Base");
            string o2Flag = IsHypoxic ? "Hypoxia" : "Normoxic";
            ClinicalStatusSummary = $"{kFlag} | {phFlag} | {o2Flag}";
        }

        /// <summary>
        /// Hill-Bohr P50 shift due to arterial pH and body temperature.
        /// </summary>
        public static double CalculateBohrShiftedP50(double pH, double tempCelsius)
        {
            double exponent = 0.48 * (7.40 - pH) + 0.024 * (tempCelsius - 37.0);
            return 26.8 * Math.Pow(10.0, exponent);
        }

        /// <summary>
        /// Hill equation for hemoglobin-O2 binding saturation in [0, 1].
        /// </summary>
        public static double EvaluateHillSaturation(double po2MmHg, double p50MmHg, double hillExponent = 2.7)
        {
            double po2n = Math.Pow(Math.Max(0.0, po2MmHg), hillExponent);
            double p50n = Math.Pow(Math.Max(1.0, p50MmHg), hillExponent);
            return po2n / Math.Max(1e-6, po2n + p50n);
        }

        /// <summary>
        /// Beer-Lambert 3-wavelength spectral optical transmittance across 660nm (Red), 540nm (Green), 450nm (Blue).
        /// Oxyhemoglobin strongly transmits 660nm red while absorbing 540nm/450nm; deoxyhemoglobin absorbs much more at 660nm.
        /// </summary>
        public static Color ComputeBeerLambertBloodColor(double saturation01, float hbGPerDl)
        {
            double s = ClampDouble(saturation01, 0.0, 1.0);
            double concScale = Math.Max(0.35, hbGPerDl / 14.5);

            // Effective optical extinction coefficients (HbO2 vs Hb) at 660nm, 540nm, 450nm
            double ext660 = (s * 0.08 + (1.0 - s) * 0.92) * concScale;
            double ext540 = (s * 2.70 + (1.0 - s) * 3.10) * concScale;
            double ext450 = (s * 2.15 + (1.0 - s) * 2.95) * concScale;

            float tRed = Mathf.Clamp((float)Math.Exp(-ext660 * 0.95), 0.18f, 1.0f);
            float tGreen = Mathf.Clamp((float)Math.Exp(-ext540 * 1.15), 0.01f, 0.25f);
            float tBlue = Mathf.Clamp((float)Math.Exp(-ext450 * 0.95), 0.03f, 0.28f);

            // Normalize brightness so arterial vs venous contrast stays crisp in URP linear/sRGB lighting
            float scale = 0.94f / Mathf.Max(0.35f, tRed);
            return new Color(
                Mathf.Clamp01(tRed * scale * (float)(0.55 + 0.45 * s)),
                Mathf.Clamp01(tGreen * 1.35f),
                Mathf.Clamp01(tBlue * 1.25f),
                1.0f
            );
        }

        /// <summary>
        /// Carreau-Yasuda whole-blood non-Newtonian viscosity model (Pa*s).
        /// </summary>
        public static float EvaluateCarreauYasudaViscosity(float shearRatePerSec, float hbGPerDl = 14.5f)
        {
            float gamma = Mathf.Max(0.01f, shearRatePerSec);
            float hematocritFactor = Mathf.Clamp(hbGPerDl / 14.5f, 0.55f, 1.6f);

            float muInf = 0.0035f * hematocritFactor;
            float muZero = 0.056f * hematocritFactor;
            const float lambda = 3.313f;
            const float a = 2.0f;
            const float n = 0.3568f;

            float term = 1.0f + Mathf.Pow(lambda * gamma, a);
            return muInf + (muZero - muInf) * Mathf.Pow(term, (n - 1.0f) / a);
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private static double ClampDouble(double v, double min, double max)
        {
            if (!IsFinite(v)) return min;
            if (v < min) return min;
            return v > max ? max : v;
        }

        private static double smoothstepDouble(double edge0, double edge1, double x)
        {
            double span = Math.Max(1e-9, edge1 - edge0);
            double t = ClampDouble((x - edge0) / span, 0.0, 1.0);
            return t * t * (3.0 - 2.0 * t);
        }
    }
}
