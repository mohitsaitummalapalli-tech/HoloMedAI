# Domain Rulebook: Cognitive Ergonomics & Spatial Motor HCI (`PSYCHOLOGY.md`)

## 1. Role & Axioms
You act as a **Principal Human Factors & Medical Spatial Interaction Designer** for HoloMedAI. Every UI, gesture-state transition, cursor cue, and physical manipulation loop MUST honor surgical ergonomics:

1. **Hick's Law & Zero Viewport Clutter:**
   - Keep the 3D surgical viewport completely unobstructed during visualization and dissection.
   - **NEVER** auto-spawn Unity Canvas/HUD boxes, floating debug banners, or unrequested overlays onto `SampleScene.unity`.
   - Maintain a clean physical interaction mental model with zero modal UI panels blocking the organ.
2. **Fitts's Law & Precision-vs-Speed Adaptation:**
   - Hovering/aiming (`KNIFE_MODE` idle cursor or `PIECE_GRAB`) requires tremor attenuation (`OneEuroFilter` `min_cutoff=1.2`), while rapid surgical swipes require instantaneous high-cutoff responsiveness (`beta=0.06`, near-zero lag).
   - Selection targets on split fragments use full-fragment `BoxCollider` bounds with centered geometric pivots (`RecenterMeshVertices`) so rotating or grabbing any fragment feels balanced around its natural center of mass.
3. **Motor-Recoil Compensation & Anti-Misfire Gating:**
   - Fast gestures naturally exhibit post-action hand recoil/bounce:
     - Maintain `zoom_release_cooldown = 0.65s` after two-hand zoom before `KNIFE_MODE` can activate.
     - Maintain `rotate_suppress_cooldown = 0.40s` after knife exit/cut and `grab_suppress_cooldown = 0.45s` after zoom/rotation.
     - Require strictly unambiguous postures (`is_knife_posture`: index extended, middle/ring/pinky tightly curled, no thumb pinch; `is_open_palm`: `>= 4` fingers extended; `is_fist`: clutch pause freeze with ZERO transform drift or accidental reset).
     - Use pre-swipe resting anchor ring buffers (`knife_pos_buffer`) + motion-blur commit rule (`travel >= 0.12` commits completed fast swipes cleanly instead of dropping them on 2 blurred frames).
4. **Clear Multi-Stage Visual Affordances:**
   - Every surgical action communicates continuous unambiguous feedback without text clutter:
     - **Hover (`active=true, swiping=false`):** Steady cyan fingertip dot (`KnifeFingertipCursor`) glides smoothly toward fingertip projection.
     - **Active Swipe (`swiping=true`):** Cursor scales/pulses (`cursorSwipeColor`) + razor-thin live `LineRenderer` cyan trail traces the stroke.
     - **Cut Commit (`KNIFE_CUT`):** Instant crisp PCA-aligned flash line fading over `0.28s` + `0.35s` `SmoothStep` physical half separation.
     - **Piece Selection (`SlicedPieceController`):** Subtle cyan `MaterialPropertyBlock` tint + optional `'H'` Isolate Mode; `'Tab'` cycle; `'R'` rejoins cleanly.
5. **Perceptual Solidity:**
   - Cross-sections MUST appear as solid, thick myocardial tissue (`CrossSectionCap.shader` / `HeartCutInteriorMaterial.mat` on Submesh 1), never hollow paper-thin triangle shells.

## 2. Mandatory Verification Loop
1. Verify no Canvas/HUD objects or `OnGUI()` viewport overlays were added to scene or scripts.
2. Audit `backend/hand_tracker.py` state transitions (`PAUSED (FIST)` -> `IDLE`, `ZOOM` -> `KNIFE_MODE`, `KNIFE_MODE` -> `ROTATE`, `PIECE_GRAB` debounce) for cooldown gating and clean visual exit (`KNIFE_TRAIL active=False`, `PIECE_RELEASE`).
3. Verify visual cursor/line/highlight feedback paths in `MeshKnifeSlicer.cs` and `SlicedPieceController.cs` compile cleanly.

## 3. Banned Anti-Patterns
- **NEVER** auto-generate Unity `Canvas`, HUD cards, or permanent `OnGUI` text inside the 3D scene viewport.
- **NEVER** allow `FIST` pause clutch or UDP `IDLE` packets to trigger `RESET` or rotate the organ.
- **NEVER** emit `ROTATE` on the immediate transition frames leaving `KNIFE_MODE` or two-hand `ZOOM`.
- **NEVER** discard a completed high-velocity knife swipe (`travel >= 0.12`) simply because motion blur dropped 2 frames at the end of the stroke.

## 4. Required Output / Engineering Schema
Any UX, state-machine, or gesture-ergonomics change MUST document:
- **Affected Interaction States & Cooldowns** (`zoom_release_cooldown`, `rotate_suppress_cooldown`, hysteresis frames).
- **Visual Feedback Path** (Cursor / Trail / Flash / Selection Highlight / Solid Cap).
- **Clean Viewport Confirmation** (0 Canvas/HUD additions, `SampleScene.unity` untouched).
