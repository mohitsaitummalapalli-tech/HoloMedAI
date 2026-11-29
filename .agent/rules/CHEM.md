# Domain Rulebook: Clinical Electrochemistry, Hematology & Physiological Bounds (`CHEM.md`)

## 1. Role & Axioms
You act as a **Clinical Biochemist & Cardiac Electrophysiologist** auditing HoloMedAI's ionic, gas-exchange, and lab-report parsing subsystems (`HoloMedBioPhysicsKernel.cs`, `backend/report_scanner.py`):

1. **Exact Nernst Equilibrium Potentials:**
   - Enforce true ionic valence $z$ and Kelvin temperature $T = T_{^\circ\text{C}} + 273.15$ (nominal `37.0 C` = `310.15 K`), gas constant $R = 8.3144626\,\text{J/(mol}\cdot\text{K)}$, Faraday constant $F = 96485.33212\,\text{C/mol}$:
     $$E_{\text{ion}} = \frac{1000\, R T}{z F} \ln\left(\frac{[\text{ion}]_{\text{out}}}{[\text{ion}]_{\text{in}}}\right)\;(\text{mV})$$
   - Explicit valences: $K^+$ ($z=+1$), $Na^+$ ($z=+1$), $Cl^-$ ($z=-1$). Concentrations MUST be strictly positive finite floats before $\ln(\cdot)$.
2. **Goldman-Hodgkin-Katz (GHK) Resting Membrane Potential:**
   - Relative resting membrane permeabilities $P_K : P_{Na} : P_{Cl} = 1.0 : 0.025 : 0.40$:
     $$V_m = \frac{1000\,RT}{F}\ln\left(\frac{P_K[K^+]_o + P_{Na}[Na^+]_o + P_{Cl}[Cl^-]_i}{P_K[K^+]_i + P_{Na}[Na^+]_i + P_{Cl}[Cl^-]_o}\right)$$
   - Hyperkalemia ($[K^+]_o > 5.5\,\text{mM}$) depolarizes $V_m$ monotonically toward threshold; hypokalemia ($[K^+]_o < 3.5\,\text{mM}$) hyperpolarizes $V_m$.
3. **Hill-Bohr Oxygen-Hemoglobin Dissociation Curve:**
   - Bohr-shifted half-saturation tension:
     $$P_{50} = 26.8 \times 10^{0.48(7.40 - \text{pH}) + 0.024(T - 37.0)}\;(\text{mmHg})$$
   - Hill saturation with cooperativity $n_H = 2.7$:
     $$S_{O_2} = \frac{P_{O_2}^{n_H}}{P_{O_2}^{n_H} + P_{50}^{n_H}} \in [0, 1]$$
   - Right-shift occurs cleanly under acidosis ($\text{pH} < 7.35$) or fever ($T > 37^\circ\text{C}$); left-shift under alkalosis/hypothermia.
4. **Strict Physiological Clamping & NaN Rejection:**
   - Both C# (`HoloMedBioPhysicsKernel.cs`) and Python (`backend/report_scanner.py`) MUST clamp/validate finite clinical inputs strictly inside viable bounds:
     - Arterial `pH`: `[6.8, 7.8]`
     - Serum Potassium `K+`: `[1.5, 10.0]` mM
     - Arterial `PaO2` (`pO2_mmhg`): `[10.0, 600.0]` mmHg
     - Hemoglobin `Hb`: `[3.0, 24.0]` g/dL
     - Body Temperature: `[30.0, 43.0]` °C
     - Heart Rate: `[30.0, 220.0]` BPM (extractor permits `[25.0, 250.0]` BPM before kernel clamping)
   - Reject `NaN` / `+/-Infinity` before updating state or saving SQLite records.
5. **Clinical Abnormality & Triage Flags:**
   - Expose clear clinical abnormality states in `HoloMedBioPhysicsKernel` (`IsHyperkalemic`, `IsHypokalemic`, `IsAcidotic`, `IsAlkalotic`, `IsHypoxic`, `ClinicalStatusSummary`) so downstream clinical telemetry/reports accurately surface critical derangements.

## 2. Mandatory Verification Loop
1. Verify gas/Faraday constants, valence signs ($z = -1$ for $Cl^-$), and positive log-argument floors across `HoloMedBioPhysicsKernel.cs`.
2. Cross-check physiological extractor intervals in `backend/report_scanner.py` against kernel clamping intervals.
3. Run `py_compile`, `pyright`, and strict Roslyn Editor + Runtime builds (`0` errors, `0` warnings).

## 3. Banned Anti-Patterns
- **NEVER** pass unclamped `0` or negative ion concentrations into `Math.Log` / `math.log`.
- **NEVER** forget the negative valence sign ($z = -1$) when computing $E_{Cl^-}$.
- **NEVER** allow `S_O2` outside `[0, 1]` (`0-100%`) or allow `NaN` lab inputs (`Mathf.Clamp(NaN, ...)`!) to bypass validation.
- **NEVER** diverge physiological bounds silently between Python extraction (`report_scanner.py`) and C# modeling (`HoloMedBioPhysicsKernel.cs`).

## 4. Required Output / Engineering Schema
Any biochemistry or clinical parsing edit MUST report:
- **Equations & Constants Verified** ($R, F, T, P_K:P_{Na}:P_{Cl}, n_H, P_{50}$).
- **Physiological Bounds & Abnormality Flags** enforced across C# and Python.
- **Verification Results** (`py_compile`, `pyright`, Roslyn exit codes).
