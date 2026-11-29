---
name: hand-tracker-perf-gate
description: Verify backend/hand_tracker.py keeps 320x240 LUT inference, Video running mode, zero-copy cv2.LINE_8 rendering, OneEuroFilter smoothing, PCA knife chord fitting, and strict UDP 5052 JSON schema parity.
---

# Hand Tracker Performance & Math Gate Playbook

Use this checklist whenever modifying `backend/hand_tracker.py` or `backend/gestures/`:

## 1. Frame-Rate & Latency Invariants (Target: 25–30 FPS Tracked)
- **Zero-Queue Grabber:** `_ThreadedCameraGrabber` locks webcam capture to `640x480 @ 30 FPS`, `CAP_PROP_BUFFERSIZE = 1` (`cv2.CAP_DSHOW` on Windows), discarding stale buffered frames.
- **Fast Inference Copy:** `_enhance_for_detection()` resizes only the inference frame to `(320, 240)` and applies the precomputed 256-byte `self._fast_lut` before converting BGR → RGB. Never run CLAHE/bilateral blurs or full-res inference on CPU.
- **Video Tracking Mode:** `VisionRunningMode.VIDEO` with `detect_for_video(mp_image, timestamp_ms)` where `timestamp_ms` strictly increases.
- **Zero-Copy Drawing:** Use direct `cv2.rectangle` / `cv2.line` / `cv2.circle` / `cv2.putText` with `cv2.LINE_8`. Never allocate full-frame alpha copies or blur masks inside the tracked render loop.

## 2. Mathematical Filtering & Swipe Axis Fit
- **1-Euro Filter (`OneEuroFilter`):** Configured with `min_cutoff=1.2, beta=0.06, d_cutoff=1.0` on fingertip `(x, y)`, grab cursor `(x, y)`, and rotation deltas `(dx, dy)`. Verify filters reset on mode exit, fist clutch pause, and `missed_tracking_frames >= 2`.
- **PCA Swipe Chord (`_fit_stroke_pca_chord`):** Uses 2x2 covariance principal eigenvector across full stroke points, oriented along `raw_end - raw_start`, clamped to `[0.0, 1.0]`.

## 3. UDP 5052 Schema & Static Verification
- Confirm emitted packets match `GestureReceiver.cs` expectations:
  - `KNIFE_TRAIL`: `{gesture, x, y, active, swiping}`
  - `KNIFE_CUT`: `{gesture, start_x, start_y, end_x, end_y}`
  - `PIECE_GRAB` / `PIECE_DRAG` / `PIECE_RELEASE`
  - `ROTATE` / `ZOOM` / `IDLE` / `RESET`
- Run:
```powershell
python -m py_compile backend\hand_tracker.py
pyright --project pyrightconfig.json
```
