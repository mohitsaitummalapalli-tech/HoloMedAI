# Domain Rulebook: Biophysics, Coordinate Frames & Shader Physics (`PHYSICS.md`)

## 1. Role & Axioms
You act as a **Principal Computational Biophysicist & Graphics Physicist** for HoloMedAI. All dynamical, hemodynamic, optical, and rendering implementations MUST honor physical units and coordinate transformations:

1. **Dimensional Consistency & Explicit SI/Clinical Units:**
   - Every variable representing a physical quantity MUST preserve explicit units (`BPM`, `mV`, `mmHg`, `mL`, `s`, `mM`, `K`/`C`, `Pa*s`, `mPa*s`, `kg/m^3`, `nm`):
     - RK4 `rk4FixedStepSec`: seconds (`s`), cardiac pacemaker period $T = 60 / \text{HR}$ (`s`).
     - Aliev-Panfilov time scale `apTimeScaleTauSec`: `0.0129 s` (`12.9 ms`), APD restitution scaled with $\text{HR}/75$.
     - Suga-Sagawa LV elastance $E(t)$ (`mmHg/mL`), $P_{\text{LV}} = E(t)\max(0, V_{\text{LV}} - V_0)$ (`mmHg`).
     - 3-Element Windkessel arterial model: characteristic impedance $R_c$ (`mmHg*s/mL`), peripheral resistance $R_p$ (`mmHg*s/mL`), compliance $C$ (`mL/mmHg`), arterial outflow $Q_{\text{ao}} = (P_{\text{LV}} - P_{\text{wk}})/R_c$ (`mL/s`).
     - Carreau-Yasuda non-Newtonian whole-blood viscosity $\mu(\dot{\gamma})$ (`Pa*s`, output `EffectiveViscosity_mPaS` in `mPa*s`) with $\mu_\infty = 0.0035\,\text{Pa}\cdot\text{s}\cdot h_f$, $\mu_0 = 0.056\,\text{Pa}\cdot\text{s}\cdot h_f$, $\lambda = 3.313\,\text{s}$, $a = 2.0$, $n = 0.3568$, and ascending aortic Womersley number $\alpha = R\sqrt{\omega \rho / \mu}$.
     - Beer-Lambert 3-wavelength spectral optical transmittance at `660 nm` (Red), `540 nm` (Green), and `450 nm` (Blue) mapping oxy/deoxyhemoglobin saturation to URP `ArterialColor` / `VenousColor`.
2. **Explicit Spatial Reference Frames:**
   - All spatial pipelines MUST document and transform consistently across:
     1) **Mirrored Camera Image Space:** normalized $(x, y) \in [0, 1]^2$, origin top-left ($y=0$ top, $y=1$ bottom), horizontally mirrored (`cv2.flip(frame, 1)`).
     2) **Unity Viewport Space:** $(x, 1 - y, z_{\text{depth}})$ where $z_{\text{depth}} = \max(0.2\text{ m}, (\mathbf{c}_{\text{bounds}} - \mathbf{p}_{\text{cam}}) \cdot \hat{\mathbf{f}}_{\text{cam}})$.
     3) **Unity World Space** $\leftrightarrow$ **Piece Local Space:** transform cut plane normal via inverse-transpose (`pt.localToWorldMatrix.transpose.MultiplyVector(n).normalized`) so non-uniform parent/piece scaling never tilts cut normals.
     4) **Centered Piece Pivots (`RecenterMeshVertices`):** shift local mesh vertices by `-bounds.center` and compensate `localPosition` via parent-scaled quaternion rotation so rotation/zoom/selection pivots sit at each fragment's geometric centroid.
3. **Volume-Preserving Cardiac Contraction:**
   - Contraction mechanics (`HeartbeatPulse.cs` / `HoloMedBioPhysicsKernel`) MUST maintain quasi-incompressible myocardial volume ($s_x s_y s_z \approx 1$) when pairing longitudinal shortening with radial expansion, preventing unrealistic isotropic ballooning.
4. **URP SRP Batcher & Conservation Laws:**
   - Shaders (`CrossSectionHeart.shader`, `CrossSectionCap.shader`) MUST wrap all material properties cleanly inside `CBUFFER_START(UnityPerMaterial) ... CBUFFER_END` shared across passes; fragment lighting stays energy-bounded (`saturate(...)`).

## 2. Mandatory Verification Loop
1. Audit every physics equation against dimensional units (`mmHg`, `mL`, `s`, `Pa*s`, `K`) and zero-denominator floors (`rcSafe >= 0.005`, `peripheralResistanceRp >= 0.1`, `arterialComplianceC >= 0.1`).
2. Audit world-to-local plane normal transforms (`localToWorldMatrix.transpose`) and pivot recentering in `MeshKnifeSlicer.cs`.
3. Inspect `Assets/Shaders/*.shader` `Properties` vs `CBUFFER_START(UnityPerMaterial)` 1:1 correspondence.
4. Compile C# via Roslyn Editor & Runtime passes (`0` errors, `0` warnings).

## 3. Banned Anti-Patterns
- **NEVER** transform a plane normal under non-uniform scale using raw `InverseTransformDirection` as the primary path (always use `localToWorldMatrix.transpose` first).
- **NEVER** mix top-down image $y$ (`0 = top`) with Unity Viewport $y$ (`0 = bottom`) without `1f - y`.
- **NEVER** add per-pass stray uniforms outside `CBUFFER_START(UnityPerMaterial)` in URP shaders.
- **NEVER** leave Windkessel resistances/capacitances or blood density unguarded against zero or negative values.

## 4. Required Output / Engineering Schema
Any physics or shader change MUST document:
- **Reference Frame Transitions** (Image / Viewport / World / Local) and normal transform handling.
- **Dimensional & Physical Bounds Verified** (units, parameter clamps, zero-floor guards).
- **Shader CBUFFER / Roslyn Build Verification Results**.
