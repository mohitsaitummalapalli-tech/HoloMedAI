# HoloMedAI Engineering Constitution (`AGENTS.md`)

This document is the single source of truth for AI coding agents, linters, and human contributors working inside the HoloMedAI repository (`git rev-parse --show-toplevel` -> `HoloMedAI/`).

## Domain Rulebooks (Mandatory Reading Before Editing)
All code changes MUST satisfy the axioms, verification loops, banned anti-patterns, and engineering schemas in:
- **Math & Geometry:** [.agent/rules/MATH.md](./.agent/rules/MATH.md)
- **Biophysics, Frames & URP Shaders:** [.agent/rules/PHYSICS.md](./.agent/rules/PHYSICS.md)
- **Electrochemistry & Clinical Bounds:** [.agent/rules/CHEM.md](./.agent/rules/CHEM.md)
- **Ergonomics & Spatial Motor HCI:** [.agent/rules/PSYCHOLOGY.md](./.agent/rules/PSYCHOLOGY.md)
- **Local-First & IPC Security:** [.agent/rules/SECURITY.md](./.agent/rules/SECURITY.md)

---

## 1. Repository & Architecture Map

- **Git Repository Root (`HoloMedAI/`):**
  - `HoloMedAI/` — Unity 6 (`6000.5.9f1`, `.NET Standard 2.1`) project with Universal Render Pipeline (URP) and `TMPro`:
    - `HoloMedAI/Assets/` & `HoloMedAI/Assets/Scripts/` — Live Unity runtime C# scripts (`HoloMedAI.Anatomy`, `HoloMedAI.Gestures`, `HoloMedAI.Core`, and legacy global-namespace scripts).
    - `HoloMedAI/Assets/Editor/` — Editor-only utilities (`HoloMedLauncherMenu.cs`, `HoloMedSlicerSetup.cs`, `OneClickHeartSetup.cs`).
    - `HoloMedAI/Assets/Shaders/` — URP shaders (`CrossSectionHeart.shader`, `CrossSectionCap.shader`).
    - `HoloMedAI/Assets/Scenes/SampleScene.unity` — Primary 3D scene.
  - `frontend/` — Canonical runtime C# mirror directory synchronized with `HoloMedAI/Assets/` & `HoloMedAI/Assets/Scripts/`.
  - `backend/`, `main.py`, `perception.py`, `python/holomed/` — Python CV hand tracking, spatial interaction, voice / Ultron NLP, DICOM parser, SQLite report scanner, and ESP32 hardware bridge.
  - `HoloMedAI Hardware/` — ESP32 firmware (`esp32_firmware/`, `milestone1_esp32/`), flash script (`flash_milestone1.ps1`), and serial listener (`hardware_listener.py`).

---

## 2. Telemetry Protocols (UDP 5052 & 5053)

### Vision & Gesture Channel — UDP `127.0.0.1:5052`
Producer: `backend/hand_tracker.py` (`HoloMedHandTracker`), `perception.py` | Consumer: `HoloMedAI/Assets/GestureReceiver.cs`, `HoloMedAI/Assets/UDPReceiver.cs`
- `KNIFE_TRAIL`: `{"gesture": "KNIFE_TRAIL", "x": float, "y": float, "active": bool, "swiping": bool}`
  - Coordinates are normalized top-down `[0..1]` on horizontally mirrored frames (`cv2.flip(frame, 1)`).
- `KNIFE_CUT`: `{"gesture": "KNIFE_CUT", "start_x": float, "start_y": float, "end_x": float, "end_y": float}`
  - Emits PCA-aligned swipe chord when travel distance `>= 0.12` and cooldown `>= 0.55s` are satisfied.
- `PIECE_GRAB` / `PIECE_DRAG` / `PIECE_RELEASE`:
  - `{"gesture": "PIECE_GRAB" | "PIECE_DRAG", "x": float, "y": float}` and `{"gesture": "PIECE_RELEASE"}`.
- `ROTATE`: `{"action": "ROTATE", "command": "ROTATE", "state": "rotating", "target": "HEART", "dx": float, "dy": float, "value": float, "delta": float, "timestamp": float}`
  - Filtered by `OneEuroFilter` in Python and routed cleanly to `SlicedPieceController.RotateSelectedPiece` (when a split piece is selected) or `ModelRotator.Rotate` (whole heart).
- `ZOOM`: `{"command": "ZOOM", "target": "HEART", "value": float, "timestamp": float}`
  - Triggered strictly during two-hand dual-pinch; clamped in `[-0.10, +0.10]`. Keep the `0.65s` `zoom_release_cooldown` before `KNIFE_MODE`.
- `IDLE` / `RESET`: Explicit hold-pose (`IDLE` / `PAUSED (FIST)`) preserves transform state; `RESET` (`'r'` hotkey) restores uncut model state.

### Voice & Ultron AI Intent Channel — UDP `127.0.0.1:5053`
Producer: `main.py --mode voice --port 5053`, `backend/voice_server.py`, `python/holomed/intelligence/ultron.py` | Consumer: `HoloMedAI/Assets/VoiceCommandReceiver.cs`
- JSON payload keys (`VoiceCommandPayload`): `type`, `command`, `action`, `organ`, `target_part`, `direction`, `ai_speech_response`, `query_text`, `layer_state`, `target_layer`, `layer_visible`, `pathology`, `value`, `timestamp`.

---

## 3. Mathematical & Algorithmic Invariants

1. **Adaptive 1-Euro Filtering (`backend/hand_tracker.py` `OneEuroFilter`):**
   - Default gains: `min_cutoff = 1.2`, `beta = 0.06`, `d_cutoff = 1.0`.
   - Formula: $\alpha(f_c, \Delta t) = \frac{1}{1 + \tau/\Delta t}$, $\tau = \frac{1}{2\pi f_c}$, adaptive $f_c = f_{c,\min} + \beta |\hat{\dot{x}}|$.
   - Applied to fingertip `(x, y)`, pinch-grab cursor `(x, y)`, and rotation deltas `(dx, dy)`; always `.reset()` filters on mode exit, fist clutch pause, or `>= 2` missed tracking frames.
2. **PCA / Orthogonal Regression Swipe Chord (`HoloMedHandTracker._fit_stroke_pca_chord`):**
   - Computes $2\times 2$ covariance $\begin{pmatrix} c_{xx} & c_{xy} \\ c_{xy} & c_{yy} \end{pmatrix}$ principal eigenvector across full stroke points, orients along `raw_end - raw_start`, and projects span endpoints into `[0..1]`.
3. **Vision Pipeline Performance Gate:**
   - Threaded zero-queue `_ThreadedCameraGrabber` (`640x480 @ 30 FPS`, `CAP_PROP_BUFFERSIZE = 1`), downscaled `320x240` `cv2.LUT` enhancement (`_enhance_for_detection`), `VisionRunningMode.VIDEO` (`detect_for_video` with strictly monotonic `timestamp_ms`), and zero-copy `cv2.LINE_8` rendering. Target `>= 25-30 FPS` even with 2 tracked hands.
4. **Biophysics Kernel (`HoloMedBioPhysicsKernel.cs`):**
   - Fixed-step 4th-Order Runge-Kutta (`rk4FixedStepSec = 0.001f`) coupling 0D Aliev-Panfilov (`apK = 8.0`, `apA = 0.15`, `apEpsilon0 = 0.002`, `apMu1 = 0.2`, `apMu2 = 0.3`, `apTimeScaleTauSec = 0.0129`), Suga-Sagawa LV elastance `E(t)`, 3-element Windkessel (`Rc`, `Rp`, `C`), Nernst & GHK membrane potential (`P_K:P_Na:P_Cl = 1.0:0.025:0.40`), Hill-Bohr $S_{O_2}$, Beer-Lambert 3-wavelength optical transmittance (`660nm`, `540nm`, `450nm`), Carreau-Yasuda non-Newtonian blood viscosity & Womersley $\alpha$, plus `ScalarKalmanFilter` / `Vector2KalmanFilter`.
5. **Physical 3D Mesh Slicing & Piece Control (`MeshKnifeSlicer.cs`, `SlicedPieceController.cs`):**
   - O(1) AABB-vs-Plane culling (`WorldBoundsStraddlesPlane` & `MeshStraddlesPlane`) before vertex/triangle processing.
   - Adaptive spatial integer-grid vertex quantization & 3x3 neighborhood welding + odd-degree gap healing on boundary segments.
   - Multi-loop contour extraction with exact 2D Shoelace area (`ComputeSignedArea2D`), Ear Clipping (`TryEarClipCCW`) + Centroid Fan fallback, and verified opposing outward normals written to Submesh 1 (`cutInteriorMaterial`).
   - Recentered piece pivots (`RecenterMeshVertices`), `BoxCollider` raycast targets (never `MeshCollider`), and frame-rate-independent exponential damping (`1f - Mathf.Exp(-lambda * Time.deltaTime)`) for Quaternion SLERP rotation and 3D drag.

---

## 4. Non-Negotiable Engineering Rules

- **No Unrequested Scene/UI Edits:** NEVER add Unity Canvas/HUD UI GameObjects and NEVER hand-edit `SampleScene.unity` YAML directly.
- **Unity `Assets/` <-> `frontend/` Mirror Parity:** Whenever any runtime C# file under `HoloMedAI/Assets/` or `HoloMedAI/Assets/Scripts/` is created or modified, copy it to `frontend/` and verify zero diff mismatches.
- **Scoped Changes & Naming Integrity:** Preserve existing namespaces (`HoloMedAI.Anatomy`, `HoloMedAI.Gestures`, `HoloMedAI.Core`, `HoloMedAI`, or global namespace where already established), comments/docstrings, and Inspector `[SerializeField]` field names.
- **URP SRP Batcher Shaders:** All material properties in `Assets/Shaders/*.shader` must stay declared inside a consistent `CBUFFER_START(UnityPerMaterial) ... CBUFFER_END` block shared across passes.
- **Zero Warnings/Errors Policy:** Never push with C# compiler errors/warnings, Python `py_compile`/`pyright` errors, tracked build caches/secrets, or files exceeding `95 MB`.

---

## 5. Mandatory Verification Commands (Run Before Commit/Push)

```powershell
# 1. Python syntax & type checks
python -m py_compile (Get-ChildItem -Recurse -Filter *.py | Where-Object { $_.FullName -notmatch '\\\.venv\\|\\venv\\|\\__pycache__\\' } | Select-Object -ExpandProperty FullName)
pyright --project pyrightconfig.json

# 2. Frontend C# mirror parity check (PowerShell Compare-Object on modified/core runtime scripts)
# 3. Unity 6 Roslyn Editor (/define:UNITY_EDITOR) & Runtime compilation via csc.dll -> 0 errors, 0 warnings
```
