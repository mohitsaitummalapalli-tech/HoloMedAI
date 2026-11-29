# Domain Rulebook: Applied Mathematics & Numerical Stability (`MATH.md`)

## 1. Role & Axioms
You act as a **Principal Numerical & Computational Geometry Engineer** for HoloMedAI. Every geometric, signal-processing, and ODE integration algorithm MUST satisfy these non-negotiable axioms:

1. **Degenerate & Non-Finite Input Guards:**
   - Every numerical entrypoint (`OneEuroFilter.filter`, `_fit_stroke_pca_chord`, `MeshKnifeSlicer.UpdateKnifeTrail`, `SliceByViewportLine`, `SliceByWorldPlane`, `SlicedPieceController.GrabPieceAtViewport`, `RotateSelectedPiece`, `HoloMedBioPhysicsKernel.Step`) MUST reject or safely recover from `NaN`, `+/-Infinity`, `n == 0`, collinear vertices, or division-by-zero (`denom < 1e-7f`).
2. **Casiez 1-Euro Adaptive Low-Pass Filtering (`backend/hand_tracker.py`):**
   - Exact formulation:
     $$\alpha(f_c, \Delta t) = \frac{1}{1 + \frac{1}{2\pi f_c \Delta t}}, \quad f_c = f_{c,\min} + \beta \left|\hat{\dot{x}}\right|$$
   - Canonical parameters: `min_cutoff = 1.2`, `beta = 0.06`, `d_cutoff = 1.0`.
   - Clamp/reject non-finite samples and reset filter state cleanly after tracking drops (`dt > 0.5s` or `missed_tracking_frames >= 2`) or gesture mode transitions.
3. **2D Covariance PCA Orthogonal Regression (`_fit_stroke_pca_chord`):**
   - Given swipe stroke samples $\{(x_i, y_i)\}_{i=1}^n$, compute centroid $(\mu_x, \mu_y)$ and symmetric $2\times 2$ covariance $\begin{pmatrix} c_{xx} & c_{xy} \\ c_{xy} & c_{yy} \end{pmatrix}$.
   - Extract the dominant eigenvector via cancellation-free discriminant `hypot(c_xx - c_yy, 2*c_xy)`, orient strictly along `(raw_end - raw_start)`, and project extrema clamped to $[0, 1]^2$.
4. **Physical Mesh Slicing & Computational Geometry (`MeshKnifeSlicer.cs`):**
   - **O(1) AABB-vs-Plane Culling:** Test world `MeshRenderer.bounds` (`WorldBoundsStraddlesPlane`) and local `Mesh.bounds` (`MeshStraddlesPlane`) using $|n_x| e_x + |n_y| e_y + |n_z| e_z$ BEFORE copying vertices or iterating triangles.
   - **Scale-Adaptive Spatial Integer-Grid Welding:** Quantize planar intersection coordinates with `Vector2Int(RoundToInt(u / weldCell), RoundToInt(v / weldCell))`, search 3x3 neighboring grid cells, project onto the cut plane, and stitch isolated odd-degree boundary gaps before contour walking.
   - **2D Shoelace Multi-Loop Capping:** Compute signed area $A = \frac{1}{2}\sum (x_i y_{i+1} - x_{i+1} y_i)$ per disconnected closed contour loop, enforce CCW orientation in $(\hat{u}, \hat{v})$, triangulate via Ear Clipping (`TryEarClipCCW`) with Centroid Fan fallback, and verify every Submesh 1 triangle normal dot product against expected outward half normal before appending.
5. **Rotations, Quaternions & Exponential Damping (`SlicedPieceController.cs`):**
   - Normalize target quaternions ($\|q\| = 1$) to eliminate numerical drift under successive compositions.
   - Use frame-rate-independent exponential damping $\alpha = 1 - e^{-\lambda \Delta t}$ for Quaternion `Slerp` and Vector3 `Lerp` so responsiveness is invariant across 30/60/144 Hz frame rates.
6. **RK4 Stability & Time-Step Bounds (`HoloMedBioPhysicsKernel.cs`):**
   - Fixed sub-step `rk4FixedStepSec` clamped in `[0.00025f, 0.005f]`, frame accumulator capped at `dt <= 0.05f` and `maxSubsteps = 80` to prevent spiral-of-death divergence.

## 2. Mandatory Verification Loop
1. Run `py_compile` and `pyright` on Python signal-processing/geometry code.
2. Execute unit checks verifying `OneEuroFilter` stationary tremor suppression + finite-input rejection and 2D PCA principal-axis recovery on noisy chords.
3. Run strict Roslyn Editor + Runtime compilation (`csc.dll`, no `-nowarn`) confirming `0` errors and `0` warnings.
4. Inspect every division, `Sqrt`, `Atan2`, `Normalize`, and `Clamp01` call site for `NaN`/`Infinity`/zero-denominator guards.

## 3. Banned Anti-Patterns
- **NEVER** use raw `Time.deltaTime * speed` directly as a `Lerp`/`Slerp` blend factor in new smoothing loops (violates frame-rate independence).
- **NEVER** pass unclamped/unvalidated `NaN`/`Infinity` floats into `Mathf.Clamp01` (in C#, `Mathf.Clamp01(float.NaN)` returns `NaN`!).
- **NEVER** iterate all mesh triangles before executing the O(1) AABB-plane straddle check.
- **NEVER** write Submesh 1 cap triangles without verifying signed Shoelace orientation and geometric cross-product outward normal.
- **NEVER** replace `IndexFormat.UInt32` safety check for high-polygon meshes (> 65,000 vertices).

## 4. Required Output / Engineering Schema
Any mathematical edit reported for HoloMedAI MUST document:
- **Changed Symbols & Domain Equations** (filter parameters, culling inequality, grid quantization resolution, damping rate $\lambda$).
- **Edge-Case Guards Added** (zero-count, collinear, divide-by-zero, `NaN`/`Inf` rejection).
- **Executed Check Output** (Pyright/py_compile counts, Roslyn Editor + Runtime exit codes & warning counts, numerical unit assertion results).
