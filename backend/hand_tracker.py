"""
HoloMed AI - Backend Module 1: MediaPipe Vision & Gesture Tracking
File: backend/hand_tracker.py

Features:
- Real-time hand landmark tracking via OpenCV and MediaPipe Tasks HandLandmarker.
- Landmark extraction (Thumb Tip, Index Tip, Palm Base, Wrist, etc.).
- Gesture calculations:
    * Single Hand Translation (X/Y delta) -> {"command": "ROTATE", "target": "HEART", "axis": "Y", "value": delta_x}
    * Pinch Gesture (Thumb-Index distance < threshold) -> {"command": "SELECT", "target": "NEAREST"}
    * Two-Hand Distance Delta -> {"command": "ZOOM", "value": zoom_factor}
- Continuous UDP streaming to 127.0.0.1:5052 with smoothing and rate limiting.
- Holographic Medical HUD overlay with FPS, gesture detection state, and tracking points.
"""

import cv2
import json
import math
import numpy as np
import socket
import sys
import threading
import time
from collections import deque
from pathlib import Path
from typing import Dict, Any, Optional, Tuple, List

try:
    from backend.gestures.utils import LandmarkSmoother, LandmarkIndex, GestureStateMachine
except ImportError:
    from gestures.utils import LandmarkSmoother, LandmarkIndex, GestureStateMachine

try:
    import mediapipe as mp
    from mediapipe.tasks import python
    from mediapipe.tasks.python import vision
except ImportError:
    print("[ERROR] MediaPipe Tasks is not installed. Run: pip install mediapipe opencv-python")
    sys.exit(1)


def is_fist(hand_landmarks) -> bool:
    """
    Checks if fingers are folded into a fist (clutch mechanism).
    Heuristic: Checks if the tips of the Index (8), Middle (12), Ring (16),
    and Pinky (20) fingers are closer to the wrist (0) or palm base than their
    respective lower PIP joints (6, 10, 14, 18).
    """
    if not hand_landmarks or len(hand_landmarks) < 21:
        return False

    wrist = hand_landmarks[0]
    wx = getattr(wrist, "x", wrist[0] if isinstance(wrist, (list, tuple)) else 0.0)
    wy = getattr(wrist, "y", wrist[1] if isinstance(wrist, (list, tuple)) else 0.0)
    wz = getattr(wrist, "z", wrist[2] if isinstance(wrist, (list, tuple)) and len(wrist) > 2 else 0.0)

    # (tip_index, pip_index) for Index, Middle, Ring, Pinky
    finger_pairs = ((8, 6), (12, 10), (16, 14), (20, 18))

    for tip_idx, pip_idx in finger_pairs:
        tip = hand_landmarks[tip_idx]
        pip = hand_landmarks[pip_idx]

        tx = getattr(tip, "x", tip[0] if isinstance(tip, (list, tuple)) else 0.0)
        ty = getattr(tip, "y", tip[1] if isinstance(tip, (list, tuple)) else 0.0)
        tz = getattr(tip, "z", tip[2] if isinstance(tip, (list, tuple)) and len(tip) > 2 else 0.0)

        px = getattr(pip, "x", pip[0] if isinstance(pip, (list, tuple)) else 0.0)
        py = getattr(pip, "y", pip[1] if isinstance(pip, (list, tuple)) else 0.0)
        pz = getattr(pip, "z", pip[2] if isinstance(pip, (list, tuple)) and len(pip) > 2 else 0.0)

        dist_tip_sq = (tx - wx) ** 2 + (ty - wy) ** 2 + (tz - wz) ** 2
        dist_pip_sq = (px - wx) ** 2 + (py - wy) ** 2 + (pz - wz) ** 2

        # If tip distance to wrist is >= PIP distance to wrist, finger is not curled into a fist
        if dist_tip_sq >= dist_pip_sq:
            return False

    return True


def is_pinching_2d(hand_landmarks, threshold: float = 0.045) -> bool:
    """Strict 2D Euclidean pinch check between Thumb Tip (4) and Index Tip (8) ignoring noisy depth Z."""
    if not hand_landmarks or len(hand_landmarks) < 9:
        return False

    thumb = hand_landmarks[4]
    index = hand_landmarks[8]

    tx = getattr(thumb, "x", thumb[0] if isinstance(thumb, (list, tuple)) else 0.0)
    ty = getattr(thumb, "y", thumb[1] if isinstance(thumb, (list, tuple)) else 0.0)
    ix = getattr(index, "x", index[0] if isinstance(index, (list, tuple)) else 0.0)
    iy = getattr(index, "y", index[1] if isinstance(index, (list, tuple)) else 0.0)

    return math.hypot(tx - ix, ty - iy) < threshold


DEFAULT_PINCH_THRESHOLD = 0.045


def is_pinching(hand_landmarks, threshold: float = DEFAULT_PINCH_THRESHOLD) -> bool:
    """
    Calculates 2D Euclidean distance between Thumb Tip (4) and Index Tip (8).
    Returns True if distance is strictly within threshold.
    """
    return is_pinching_2d(hand_landmarks, threshold)


def get_pinch_point(hand_landmarks) -> Tuple[float, float, float]:
    """Calculates the 3D midpoint between Thumb Tip (4) and Index Tip (8)."""
    thumb = hand_landmarks[4]
    index = hand_landmarks[8]

    tx = getattr(thumb, "x", thumb[0] if isinstance(thumb, (list, tuple)) else 0.0)
    ty = getattr(thumb, "y", thumb[1] if isinstance(thumb, (list, tuple)) else 0.0)
    tz = getattr(thumb, "z", thumb[2] if isinstance(thumb, (list, tuple)) and len(thumb) > 2 else 0.0)

    ix = getattr(index, "x", index[0] if isinstance(index, (list, tuple)) else 0.0)
    iy = getattr(index, "y", index[1] if isinstance(index, (list, tuple)) else 0.0)
    iz = getattr(index, "z", index[2] if isinstance(index, (list, tuple)) and len(index) > 2 else 0.0)

    return ((tx + ix) * 0.5, (ty + iy) * 0.5, (tz + iz) * 0.5)


def is_knife_posture(hand_landmarks, thumb_index_min_dist: float = 0.12) -> bool:
    """
    Strictly detects single-hand 'KNIFE_MODE' posture:
    - Index finger extended straight (tip clearly higher and farther from wrist than index PIP)
    - Middle, ring, and pinky fingers strictly curled closer to palm/below their PIP joints
      so 3-4 open fingers never trigger knife mode
    - Thumb NOT pinching with index tip
    """
    if not hand_landmarks or len(hand_landmarks) < 21:
        return False

    def _pt(idx: int) -> Tuple[float, float, float]:
        lm = hand_landmarks[idx]
        if isinstance(lm, (list, tuple)):
            return (float(lm[0]), float(lm[1]), float(lm[2]) if len(lm) > 2 else 0.0)
        return (float(getattr(lm, "x", 0.0)), float(getattr(lm, "y", 0.0)), float(getattr(lm, "z", 0.0)))

    def _dist2d(a: Tuple[float, float, float], b: Tuple[float, float, float]) -> float:
        return math.hypot(a[0] - b[0], a[1] - b[1])

    wrist = _pt(0)
    thumb_tip = _pt(4)
    idx_mcp, idx_pip, idx_tip = _pt(5), _pt(6), _pt(8)
    mid_mcp, mid_pip, mid_tip = _pt(9), _pt(10), _pt(12)
    rng_mcp, rng_pip, rng_tip = _pt(13), _pt(14), _pt(16)
    pnk_mcp, pnk_pip, pnk_tip = _pt(17), _pt(18), _pt(20)

    palm_center = (
        (wrist[0] + idx_mcp[0] + mid_mcp[0] + pnk_mcp[0]) * 0.25,
        (wrist[1] + idx_mcp[1] + mid_mcp[1] + pnk_mcp[1]) * 0.25,
        0.0,
    )
    palm_scale = max(0.025, _dist2d(wrist, mid_mcp))

    # 1. Must NOT be pinching with thumb
    if _dist2d(thumb_tip, idx_tip) <= thumb_index_min_dist:
        return False

    # 2. Index finger extended straight, elongated, and clearly above PIP/MCP
    d_idx_tip_wrist = _dist2d(wrist, idx_tip)
    d_idx_pip_wrist = _dist2d(wrist, idx_pip)
    d_idx_tip_mcp = _dist2d(idx_mcp, idx_tip)
    seg1_x, seg1_y = idx_pip[0] - idx_mcp[0], idx_pip[1] - idx_mcp[1]
    seg2_x, seg2_y = idx_tip[0] - idx_pip[0], idx_tip[1] - idx_pip[1]
    dot_straight = seg1_x * seg2_x + seg1_y * seg2_y

    if d_idx_tip_wrist <= d_idx_pip_wrist * 1.22 or d_idx_tip_mcp <= palm_scale * 0.76 or dot_straight <= 0.0:
        return False

    # Note: image Y=0 is top, so index tip must be above PIP & MCP
    if idx_tip[1] >= idx_pip[1] - palm_scale * 0.08 or idx_tip[1] >= idx_mcp[1]:
        return False

    # 3. Middle, ring, and pinky fingers MUST all be tightly folded toward palm / below PIP
    for mcp, pip, tip in (
        (mid_mcp, mid_pip, mid_tip),
        (rng_mcp, rng_pip, rng_tip),
        (pnk_mcp, pnk_pip, pnk_tip),
    ):
        d_tip_wrist = _dist2d(wrist, tip)
        d_pip_wrist = _dist2d(wrist, pip)
        curled_closer_than_pip = d_tip_wrist < d_pip_wrist * 0.96
        curled_below_pip = (tip[1] > pip[1] + palm_scale * 0.02) and (d_tip_wrist < d_pip_wrist * 1.03)
        if not (curled_closer_than_pip or curled_below_pip):
            return False
        if _dist2d(palm_center, tip) > max(palm_scale * 0.85, _dist2d(palm_center, mcp) * 1.18):
            return False
        if d_tip_wrist >= d_idx_tip_wrist * 0.72:
            return False

    return True


def is_open_palm(hand_landmarks, min_extended_fingers: int = 4) -> bool:
    """
    Strictly verifies an unmistakable open palm (at least 4 fingers extended: Index, Middle, Ring, Pinky)
    so 2-3 finger transition poses between KNIFE_MODE and ROTATE never jerk the 3D Heart.
    """
    if not hand_landmarks or len(hand_landmarks) < 21:
        return False

    def _pt2(idx: int) -> Tuple[float, float]:
        lm = hand_landmarks[idx]
        if isinstance(lm, (list, tuple)):
            return (float(lm[0]), float(lm[1]))
        return (float(getattr(lm, "x", 0.0)), float(getattr(lm, "y", 0.0)))

    def _d2(a: Tuple[float, float], b: Tuple[float, float]) -> float:
        return math.hypot(a[0] - b[0], a[1] - b[1])

    wrist = _pt2(0)
    mid_mcp = _pt2(9)
    palm_scale = max(0.025, _d2(wrist, mid_mcp))

    extended_count = 0
    for mcp_idx, pip_idx, tip_idx in ((5, 6, 8), (9, 10, 12), (13, 14, 16), (17, 18, 20)):
        mcp = _pt2(mcp_idx)
        pip = _pt2(pip_idx)
        tip = _pt2(tip_idx)
        if _d2(wrist, tip) > _d2(wrist, pip) * 1.05 and _d2(mcp, tip) > palm_scale * 0.50:
            extended_count += 1

    return extended_count >= min_extended_fingers


class OneEuroFilter:
    """
    Adaptive 1-Euro low-pass filter (Casiez et al., CHI 2012).
    Suppresses stationary hover tremor at min_cutoff while raising dynamic cutoff
    proportionally to speed (beta) for near-zero-lag fast swipes and drags.
    """

    def __init__(self, min_cutoff: float = 1.2, beta: float = 0.06, d_cutoff: float = 1.0) -> None:
        self.min_cutoff = float(min_cutoff)
        self.beta = float(beta)
        self.d_cutoff = float(d_cutoff)
        self._x_prev: Optional[float] = None
        self._dx_prev: float = 0.0
        self._t_prev: Optional[float] = None

    @staticmethod
    def _smoothing_factor(dt: float, cutoff: float) -> float:
        tau = 1.0 / (2.0 * math.pi * max(1e-4, cutoff))
        return 1.0 / (1.0 + tau / dt)

    def reset(self) -> None:
        self._x_prev = None
        self._dx_prev = 0.0
        self._t_prev = None

    def filter(self, value: float, timestamp: float) -> float:
        x = float(value)
        t = float(timestamp)
        if not (math.isfinite(x) and math.isfinite(t)):
            return self._x_prev if self._x_prev is not None else 0.0
        if self._t_prev is None or self._x_prev is None:
            self._x_prev = x
            self._dx_prev = 0.0
            self._t_prev = t
            return x

        dt = t - self._t_prev
        if dt <= 1e-4:
            return self._x_prev
        if dt > 0.5:
            self._x_prev = x
            self._dx_prev = 0.0
            self._t_prev = t
            return x

        dx = (x - self._x_prev) / dt
        a_d = self._smoothing_factor(dt, self.d_cutoff)
        dx_hat = a_d * dx + (1.0 - a_d) * self._dx_prev

        cutoff = self.min_cutoff + self.beta * abs(dx_hat)
        a = self._smoothing_factor(dt, cutoff)
        x_hat = a * x + (1.0 - a) * self._x_prev

        self._x_prev = x_hat
        self._dx_prev = dx_hat
        self._t_prev = t
        return x_hat


class _ThreadedCameraGrabber:
    """
    Zero-queue background daemon camera reader.
    Locks webcam to 640x480 @ 30 FPS with BUFFERSIZE=1 (CAP_DSHOW on Windows)
    and keeps ONLY the latest captured frame to minimize glass-to-glass latency.
    """

    def __init__(self, camera_index: int = 0, width: int = 640, height: int = 480, fps: int = 30):
        self.camera_index = camera_index
        self.width = width
        self.height = height
        self.fps = fps
        self.cap: Optional[cv2.VideoCapture] = None
        self._lock = threading.Lock()
        self._stop_event = threading.Event()
        self._thread: Optional[threading.Thread] = None
        self._latest_frame: Optional[Any] = None
        self._latest_seq: int = 0
        self._read_seq: int = 0
        self.opened: bool = False
        self._open()

    def _open(self) -> None:
        if sys.platform.startswith("win") and hasattr(cv2, "CAP_DSHOW"):
            cap = cv2.VideoCapture(self.camera_index, cv2.CAP_DSHOW)
            if not cap.isOpened():
                cap.release()
                cap = cv2.VideoCapture(self.camera_index)
        else:
            cap = cv2.VideoCapture(self.camera_index)

        if not cap.isOpened():
            self.opened = False
            return

        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        try:
            cap.set(cv2.CAP_PROP_FOURCC, float(cv2.VideoWriter_fourcc(*"MJPG")))
        except Exception:
            pass
        cap.set(cv2.CAP_PROP_FRAME_WIDTH, float(self.width))
        cap.set(cv2.CAP_PROP_FRAME_HEIGHT, float(self.height))
        cap.set(cv2.CAP_PROP_FPS, float(self.fps))

        ret, first_frame = cap.read()
        if not ret or first_frame is None:
            cap.release()
            self.opened = False
            return

        self.cap = cap
        self._latest_frame = first_frame
        self._latest_seq = 1
        self.opened = True

        self._thread = threading.Thread(
            target=self._grab_loop,
            name="HoloMedCameraGrabber",
            daemon=True,
        )
        self._thread.start()

    def _grab_loop(self) -> None:
        while not self._stop_event.is_set() and self.cap is not None and self.cap.isOpened():
            ret, frame = self.cap.read()
            if ret and frame is not None:
                with self._lock:
                    self._latest_frame = frame
                    self._latest_seq += 1
            else:
                time.sleep(0.005)

    def read_latest(self, wait_timeout: float = 0.04) -> Tuple[bool, Optional[Any]]:
        if not self.opened:
            return False, None

        deadline = time.monotonic() + wait_timeout
        while True:
            with self._lock:
                if self._latest_frame is not None and self._latest_seq != self._read_seq:
                    self._read_seq = self._latest_seq
                    return True, self._latest_frame.copy()
            if time.monotonic() >= deadline:
                break
            time.sleep(0.002)

        with self._lock:
            if self._latest_frame is not None:
                return True, self._latest_frame.copy()
        return False, None

    def stop(self) -> None:
        self._stop_event.set()
        if self._thread is not None and self._thread.is_alive():
            self._thread.join(timeout=1.0)
        if self.cap is not None:
            try:
                if self.cap.isOpened():
                    self.cap.release()
            except Exception:
                pass
            self.cap = None
        self.opened = False


class HoloMedHandTracker:
    is_fist = staticmethod(is_fist)
    is_pinching = staticmethod(is_pinching)
    get_pinch_point = staticmethod(get_pinch_point)
    # Landmark indices defined by the MediaPipe Hand Landmarker task.
    WRIST = 0
    THUMB_TIP = 4
    INDEX_FINGER_MCP = 5
    INDEX_FINGER_TIP = 8
    MIDDLE_FINGER_MCP = 9
    HAND_CONNECTIONS = (
        (0, 1), (1, 2), (2, 3), (3, 4),
        (0, 5), (5, 6), (6, 7), (7, 8),
        (5, 9), (9, 10), (10, 11), (11, 12),
        (9, 13), (13, 14), (14, 15), (15, 16),
        (13, 17), (0, 17), (17, 18), (18, 19), (19, 20),
    )

    def __init__(
        self,
        udp_ip: str = "127.0.0.1",
        udp_port: int = 5052,
        camera_index: int = 0,
        max_num_hands: int = 2,
        min_detection_confidence: float = 0.42,
        min_tracking_confidence: float = 0.42,
        model_path: Optional[str] = None,
        min_presence_confidence: float = 0.42,
    ):
        self.udp_ip = udp_ip
        self.udp_port = udp_port
        self.camera_index = camera_index

        # MediaPipe Tasks setup with automatic model download if missing
        default_model_path = Path(__file__).resolve().parent / "models" / "hand_landmarker.task"
        self.model_path = Path(model_path) if model_path else default_model_path
        if not self.model_path.is_file():
            self._download_model()

        options = vision.HandLandmarkerOptions(
            base_options=python.BaseOptions(model_asset_path=str(self.model_path)),
            running_mode=vision.RunningMode.VIDEO,
            num_hands=max_num_hands,
            min_hand_detection_confidence=min_detection_confidence,
            min_hand_presence_confidence=min_presence_confidence,
            min_tracking_confidence=min_tracking_confidence,
        )
        self.hand_landmarker = vision.HandLandmarker.create_from_options(options)
        # Precomputed 256-byte fast gamma/contrast lookup table for backlit hand visibility (< 0.2ms on 320x240)
        self._fast_lut = np.array(
            [min(255, max(0, int((((i / 255.0) ** 0.72) * 1.08) * 255.0))) for i in range(256)],
            dtype=np.uint8,
        )
        self.inf_ms: float = 0.0

        # Network setup
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        print(f"[HoloMed Vision] UDP Stream configured for {self.udp_ip}:{self.udp_port}")

        # Display & Presentation Settings
        self.show_overlay: bool = True

        # Gesture Tracking State
        self.prev_hand_pos: Optional[Tuple[float, float]] = None
        self.prev_two_hand_dist: Optional[float] = None
        self.prev_pinch_depth: Optional[float] = None  # Depth proxy for single-hand pinch slice
        self.last_two_hand_zoom_time: float = 0.0
        self.zoom_release_cooldown: float = 0.65  # Prevent accidental trigger right after two-hand zoom
        self.pinch_active: bool = False

        # Knife-Swipe Mode ("KNIFE_MODE") tracking state
        self.knife_active: bool = False
        self.knife_smooth_x: Optional[float] = None
        self.knife_smooth_y: Optional[float] = None
        self.knife_prev_pos: Optional[Tuple[float, float, float]] = None  # (x, y, t)
        self.knife_rest_anchor: Optional[Tuple[float, float]] = None
        self.knife_pos_buffer: deque = deque(maxlen=4)
        self.knife_stroke_active: bool = False
        self.knife_stroke_start: Optional[Tuple[float, float]] = None
        self.knife_stroke_end: Optional[Tuple[float, float]] = None
        self.knife_low_vel_frames: int = 0
        self.knife_last_cut_time: float = 0.0
        self.last_knife_exit_or_cut_time: float = 0.0
        self.rotate_suppress_cooldown: float = 0.40
        self.knife_cooldown: float = 0.55
        self.knife_min_travel: float = 0.12
        self.knife_start_velocity: float = 0.22
        self.knife_start_displacement: float = 0.045
        self.knife_stop_velocity: float = 0.12
        self.knife_max_step_jump: float = 0.45
        self.missed_tracking_frames: int = 0
        self.knife_trail_points: List[Tuple[float, float]] = []
        self.knife_stroke_points: List[Tuple[float, float]] = []
        self._knife_filter_x = OneEuroFilter(min_cutoff=1.2, beta=0.06, d_cutoff=1.0)
        self._knife_filter_y = OneEuroFilter(min_cutoff=1.2, beta=0.06, d_cutoff=1.0)

        # Single-hand Pinch-Grab ("PIECE_GRAB" / "PIECE_DRAG" / "PIECE_RELEASE") tracking state
        self.grab_piece_active: bool = False
        self.grab_unpinch_frames: int = 0
        self.grab_smooth_x: Optional[float] = None
        self.grab_smooth_y: Optional[float] = None
        self.grab_last_sent_pos: Optional[Tuple[float, float]] = None
        self._grab_filter_x = OneEuroFilter(min_cutoff=1.2, beta=0.06, d_cutoff=1.0)
        self._grab_filter_y = OneEuroFilter(min_cutoff=1.2, beta=0.06, d_cutoff=1.0)
        self.last_grab_release_time: float = 0.0
        self.last_rotate_time: float = 0.0
        self.grab_suppress_cooldown: float = 0.45

        self.pinch_cooldown: float = 0.0
        self.last_sent_time: float = 0.0
        self.send_interval: float = 0.033  # ~30 Hz UDP send rate
        self._last_timestamp_ms: int = 0

        # Sensitivity, Dead-Zone & 1-Euro Filtering Parameters
        self.rotation_sensitivity: float = 2.5
        self.rotation_deadzone: float = 0.0035  # Soft-knee Euclidean dead-zone for micro-tremor suppression
        self.rot_lerp_alpha: float = 0.45       # Preserved tuning attribute
        self.rot_decay_factor: float = 0.75     # Preserved tuning attribute
        self.max_rot_delta: float = 0.08        # Maximum per-frame displacement clamp against tracking spikes
        self.smooth_dx: float = 0.0             # 1-Euro filtered X displacement
        self.smooth_dy: float = 0.0             # 1-Euro filtered Y displacement
        self._rot_filter_dx = OneEuroFilter(min_cutoff=1.2, beta=0.06, d_cutoff=1.0)
        self._rot_filter_dy = OneEuroFilter(min_cutoff=1.2, beta=0.06, d_cutoff=1.0)

        self.prev_palm_pos: Optional[Tuple[float, float, float]] = None
        self.prev_palm_roll: Optional[float] = None

        self.pinch_threshold: float = 0.045         # Strict 2D pinch entry distance
        self.pinch_release_threshold: float = 0.09  # Loose pinch guard for knife posture exclusion
        self.two_hand_pinch_threshold: float = 0.085
        self.zoom_sensitivity: float = 3.0
        self.slice_sensitivity: float = 0.05   # Sensitivity for single-hand pinch slice depth gesture
        self.zoom_deadzone: float = 0.006      # Zoom distance delta dead-zone
        self.slice_deadzone: float = 0.003      # Slice depth delta dead-zone

        # Landmark Smoothing (Enforces EMA alpha=0.65 for Landmark 0 [wrist], Landmark 4 [thumb tip], & Landmark 8 [index tip])
        self.smoothers = [
            LandmarkSmoother(alpha=0.60, landmark_alphas={LandmarkIndex.WRIST: 0.65, LandmarkIndex.THUMB_TIP: 0.65, LandmarkIndex.INDEX_FINGER_TIP: 0.65}),
            LandmarkSmoother(alpha=0.60, landmark_alphas={LandmarkIndex.WRIST: 0.65, LandmarkIndex.THUMB_TIP: 0.65, LandmarkIndex.INDEX_FINGER_TIP: 0.65}),
        ]

        # Temporal Stability Hysteresis State Machine: 2-frame ROTATE, 3-frame KNIFE_MODE, 4-frame PIECE_GRAB
        self.state_machine = GestureStateMachine(
            stability_threshold=5,
            initial_state="IDLE",
            state_thresholds={"ROTATE": 2, "KNIFE_MODE": 3, "PIECE_GRAB": 4},
            release_thresholds={"ROTATE": 6},
        )

        # Performance Monitoring
        self.fps: float = 0.0
        self.prev_frame_time: float = time.time()

    def _download_model(self) -> None:
        """Downloads the official Google MediaPipe Hand Landmarker model if not present."""
        self.model_path.parent.mkdir(parents=True, exist_ok=True)
        url = "https://storage.googleapis.com/mediapipe-models/hand_landmarker/hand_landmarker/float16/1/hand_landmarker.task"
        print(f"[HoloMed Vision] Downloading Hand Landmarker model to {self.model_path}...")
        try:
            import urllib.request
            urllib.request.urlretrieve(url, str(self.model_path))
            print(f"[HoloMed Vision] Download completed ({self.model_path.stat().st_size} bytes).")
        except Exception as e:
            raise FileNotFoundError(
                f"Could not download hand_landmarker.task: {e}. "
                f"Please manually place the file at {self.model_path}"
            )

    def send_command(self, payload: Dict[str, Any]) -> None:
        """Helper to serialize and transmit JSON payload over UDP."""
        try:
            message = json.dumps(payload).encode("utf-8")
            self.sock.sendto(message, (self.udp_ip, self.udp_port))
        except Exception as e:
            print(f"[HoloMed Vision] UDP Send Error: {e}")

    @staticmethod
    def calculate_distance(p1: Any, p2: Any) -> float:
        """Euclidean distance between two normalized 3D/2D landmarks."""
        dx = p1.x - p2.x
        dy = p1.y - p2.y
        dz = getattr(p1, "z", 0.0) - getattr(p2, "z", 0.0)
        return math.sqrt(dx * dx + dy * dy + dz * dz)

    def process_gestures(self, multi_hand_landmarks: list, frame_w: int, frame_h: int) -> Dict[str, Any]:
        """Calculates rotation, pinch, and zoom gestures with fist clutch pause & 5-frame stability hysteresis."""
        current_time = time.time()
        status_info = {
            "gesture": "IDLE",
            "pinch": False,
            "two_hands": len(multi_hand_landmarks) >= 2,
            "rotation_delta": 0.0,
            "zoom_factor": 1.0,
            "paused": False,
        }

        # 1. Apply EMA Landmark Smoothing (alpha=0.65 for Landmark 0 [wrist] & Landmark 8 [index tip])
        smoothed_hands = []
        for i, hand_lms in enumerate(multi_hand_landmarks):
            sm = self.smoothers[i % len(self.smoothers)]
            smoothed_hands.append(sm.smooth(hand_lms))

        # 2. Check Fist (clutch/pause) state for each hand (check both raw and smoothed for instant response)
        hand_fist_states = [
            is_fist(multi_hand_landmarks[i]) or is_fist(smoothed_hands[i])
            for i in range(len(multi_hand_landmarks))
        ]
        status_info["hand_fist_states"] = hand_fist_states

        for i, is_closed in enumerate(hand_fist_states):
            if is_closed and i < len(self.smoothers):
                self.smoothers[i].reset()

        active_hands = [h for i, h in enumerate(smoothed_hands) if not hand_fist_states[i]]
        paused_hands = [h for i, h in enumerate(smoothed_hands) if hand_fist_states[i]]
        status_info["two_hands"] = len(active_hands) >= 2

        # Case A: All visible hands are fists -> Tag state as PAUSED, ignore coordinates, emit IDLE payload
        if len(smoothed_hands) > 0 and len(active_hands) == 0:
            self._exit_knife_mode(current_time, emit_cut=False)
            self._release_grab_piece(current_time)
            self.prev_two_hand_dist = None
            self.prev_hand_pos = None
            self.prev_palm_pos = None
            self.prev_palm_roll = None
            self.smooth_dx = 0.0
            self.smooth_dy = 0.0
            self._rot_filter_dx.reset()
            self._rot_filter_dy.reset()

            if self.pinch_active:
                self.send_command({
                    "action": "sys.input.interact",
                    "command": "sys.input.interact",
                    "state": "released",
                    "target": "Heart",
                    "dx": 0.0,
                    "dy": 0.0,
                    "timestamp": current_time,
                })
                self.pinch_active = False

            idle_payload = {
                "action": "IDLE",
                "command": "IDLE",
                "state": "idle",
                "target": "HEART",
                "dx": 0.0,
                "dy": 0.0,
                "timestamp": current_time,
            }
            if current_time - self.last_sent_time >= self.send_interval:
                self.send_command(idle_payload)
                self.last_sent_time = current_time

            self.state_machine.reset("PAUSED (FIST)")
            status_info["gesture"] = "PAUSED (FIST)"
            status_info["paused"] = True
            return status_info

        raw_candidate = "IDLE"
        zoom_val = 0.0
        rot_x = 0.0
        rot_y = 0.0
        single_pinching = False

        # Case 1: Two Active Hands Detected -> Two-Hand Pinch and Pull Zoom Control
        if len(active_hands) >= 2:
            self.last_two_hand_zoom_time = current_time
            self.prev_pinch_depth = None
            hand1 = active_hands[0]
            hand2 = active_hands[1]
            hand1_pinching = is_pinching_2d(hand1, self.two_hand_pinch_threshold)
            hand2_pinching = is_pinching_2d(hand2, self.two_hand_pinch_threshold)
            both_pinching = hand1_pinching and hand2_pinching
            status_info["two_hand_pinch"] = both_pinching

            # To trigger ZOOM, BOTH visible hands must be in a pinching state
            if both_pinching:
                p1 = get_pinch_point(hand1)
                p2 = get_pinch_point(hand2)
                current_dist = math.hypot(p1[0] - p2[0], p1[1] - p2[1])

                raw_candidate = "ZOOM"
                if self.prev_two_hand_dist is not None:
                    dist_delta = current_dist - self.prev_two_hand_dist
                    if abs(dist_delta) > self.zoom_deadzone:
                        raw_zoom = dist_delta * self.zoom_sensitivity * 10.0
                        zoom_val = round(max(-0.10, min(0.10, raw_zoom)), 4)

                self.prev_two_hand_dist = current_dist
            else:
                self.prev_two_hand_dist = None
            self.prev_hand_pos = None
            self.prev_palm_pos = None
            self.prev_palm_roll = None
            self.smooth_dx = 0.0
            self.smooth_dy = 0.0
            self._rot_filter_dx.reset()
            self._rot_filter_dy.reset()

        # Case 2: Exactly One Active Hand Tracking (Fist hand explicitly ignored)
        elif len(active_hands) == 1:
            self.prev_two_hand_dist = None
            self.prev_pinch_depth = None
            landmarks = active_hands[0]
            if len(landmarks) > max(self.THUMB_TIP, self.INDEX_FINGER_TIP, self.INDEX_FINGER_MCP, self.MIDDLE_FINGER_MCP):
                in_zoom_cooldown = (current_time - self.last_two_hand_zoom_time) < self.zoom_release_cooldown
                knife_posture = (not in_zoom_cooldown) and is_knife_posture(landmarks, self.pinch_release_threshold)

                if knife_posture:
                    # Strictly isolated KNIFE_MODE (resets rotation smoother so hand never spins heart)
                    self.smooth_dx = 0.0
                    self.smooth_dy = 0.0
                    self._rot_filter_dx.reset()
                    self._rot_filter_dy.reset()
                    self.prev_palm_pos = None
                    self.prev_palm_roll = None

                    # Frame is already horizontally mirrored (cv2.flip(frame, 1)), so X=0..1 maps Left->Right identically in Unity
                    tip = landmarks[self.INDEX_FINGER_TIP]
                    raw_x = max(0.0, min(1.0, float(getattr(tip, "x", 0.5))))
                    raw_y = max(0.0, min(1.0, float(getattr(tip, "y", 0.5))))

                    self.knife_smooth_x = max(0.0, min(1.0, self._knife_filter_x.filter(raw_x, current_time)))
                    self.knife_smooth_y = max(0.0, min(1.0, self._knife_filter_y.filter(raw_y, current_time)))

                    status_info["knife_x"] = self.knife_smooth_x
                    status_info["knife_y"] = self.knife_smooth_y
                    raw_candidate = "KNIFE_MODE"
                else:
                    raw_pinching = is_pinching_2d(landmarks, self.pinch_threshold)
                    in_grab_cooldown = (
                        (current_time - self.last_two_hand_zoom_time) < self.grab_suppress_cooldown
                        or (current_time - self.last_rotate_time) < self.grab_suppress_cooldown
                    )
                    in_rotate_cooldown = (
                        (current_time - self.last_knife_exit_or_cut_time) < self.rotate_suppress_cooldown
                        or (current_time - self.last_grab_release_time) < 0.25
                    )

                    open_palm_rotate = (not self.grab_piece_active) and (not raw_pinching) and (not in_rotate_cooldown) and is_open_palm(landmarks, min_extended_fingers=4)

                    # Debounce pinch exit: require 3 consecutive un-pinched frames before PIECE_RELEASE
                    hold_pinch_active = False
                    if self.grab_piece_active:
                        if raw_pinching:
                            self.grab_unpinch_frames = 0
                            hold_pinch_active = True
                        else:
                            self.grab_unpinch_frames += 1
                            if self.grab_unpinch_frames < 3:
                                hold_pinch_active = True
                            else:
                                self.grab_unpinch_frames = 0
                                hold_pinch_active = False
                    else:
                        self.grab_unpinch_frames = 0
                        hold_pinch_active = (not in_grab_cooldown) and (not is_open_palm(landmarks, min_extended_fingers=4)) and raw_pinching

                    single_pinching = hold_pinch_active
                    status_info["pinch"] = raw_pinching

                    if single_pinching:
                        # Single-hand Pinch-Grab mode: keep last smoothed point steady while waiting out un-pinch debounce
                        self.smooth_dx = 0.0
                        self.smooth_dy = 0.0
                        self._rot_filter_dx.reset()
                        self._rot_filter_dy.reset()
                        self.prev_palm_pos = None
                        self.prev_palm_roll = None

                        if raw_pinching or self.grab_smooth_x is None or self.grab_smooth_y is None:
                            px, py, _ = get_pinch_point(landmarks)
                            raw_gx = max(0.0, min(1.0, float(px)))
                            raw_gy = max(0.0, min(1.0, float(py)))

                            self.grab_smooth_x = max(0.0, min(1.0, self._grab_filter_x.filter(raw_gx, current_time)))
                            self.grab_smooth_y = max(0.0, min(1.0, self._grab_filter_y.filter(raw_gy, current_time)))

                        status_info["grab_x"] = self.grab_smooth_x
                        status_info["grab_y"] = self.grab_smooth_y
                        raw_candidate = "PIECE_GRAB"
                    elif open_palm_rotate:
                        # --- ANATOMICAL PALM CENTROID & WRIST ORIENTATION TRACKING ---
                        wrist = landmarks[self.WRIST]
                        index_mcp = landmarks[self.INDEX_FINGER_MCP]
                        middle_mcp = landmarks[self.MIDDLE_FINGER_MCP]
                        pinky_mcp = landmarks[17] if len(landmarks) > 17 else index_mcp

                        wx = getattr(wrist, "x", 0.0)
                        wy = getattr(wrist, "y", 0.0)
                        wz = getattr(wrist, "z", 0.0)

                        imx = getattr(index_mcp, "x", 0.0)
                        imy = getattr(index_mcp, "y", 0.0)
                        imz = getattr(index_mcp, "z", 0.0)

                        mmx = getattr(middle_mcp, "x", 0.0)
                        mmy = getattr(middle_mcp, "y", 0.0)
                        mmz = getattr(middle_mcp, "z", 0.0)

                        pmx = getattr(pinky_mcp, "x", 0.0)
                        pmy = getattr(pinky_mcp, "y", 0.0)
                        pmz = getattr(pinky_mcp, "z", 0.0)

                        # 1. Anatomical palm centroid (stable anchor combining wrist and MCP knuckles)
                        current_palm_x = (wx + imx + mmx + pmx) * 0.25
                        current_palm_y = (wy + imy + mmy + pmy) * 0.25
                        current_palm_z = (wz + imz + mmz + pmz) * 0.25

                        # 2. Palm orientation: roll angle across knuckles (pinky MCP to index MCP)
                        dx_knuckles = imx - pmx
                        dy_knuckles = imy - pmy
                        current_palm_roll = math.atan2(dy_knuckles, dx_knuckles)

                        target_dx = 0.0
                        target_dy = 0.0
                        has_prev_palm = self.prev_palm_pos is not None and self.prev_palm_roll is not None

                        if self.prev_palm_pos is not None and self.prev_palm_roll is not None:
                            d_pos_x = current_palm_x - self.prev_palm_pos[0]
                            d_pos_y = current_palm_y - self.prev_palm_pos[1]

                            d_roll = current_palm_roll - self.prev_palm_roll
                            if d_roll > math.pi:
                                d_roll -= 2.0 * math.pi
                            elif d_roll < -math.pi:
                                d_roll += 2.0 * math.pi

                            raw_dx = d_pos_x + (d_roll * 0.04)
                            raw_dy = d_pos_y

                            raw_dx = max(-self.max_rot_delta, min(self.max_rot_delta, raw_dx))
                            raw_dy = max(-self.max_rot_delta, min(self.max_rot_delta, raw_dy))

                            euclidean_dist = math.hypot(raw_dx, raw_dy)
                            if euclidean_dist > self.rotation_deadzone:
                                ramp = (euclidean_dist - self.rotation_deadzone) / euclidean_dist
                                target_dx = raw_dx * ramp
                                target_dy = raw_dy * ramp
                            else:
                                target_dx = 0.0
                                target_dy = 0.0

                        self.prev_palm_pos = (current_palm_x, current_palm_y, current_palm_z)
                        self.prev_palm_roll = current_palm_roll
                        self.prev_hand_pos = (current_palm_x, current_palm_y)

                        # --- 1-EURO ADAPTIVE FILTER ON ROTATION DELTAS ---
                        if not has_prev_palm:
                            self._rot_filter_dx.reset()
                            self._rot_filter_dy.reset()
                            self.smooth_dx = 0.0
                            self.smooth_dy = 0.0
                        else:
                            self.smooth_dx = self._rot_filter_dx.filter(target_dx, current_time)
                            self.smooth_dy = self._rot_filter_dy.filter(target_dy, current_time)
                            if target_dx == 0.0 and abs(self.smooth_dx) < 1e-4:
                                self.smooth_dx = 0.0
                            if target_dy == 0.0 and abs(self.smooth_dy) < 1e-4:
                                self.smooth_dy = 0.0

                        rot_y = round(self.smooth_dx * self.rotation_sensitivity * 100, 2)
                        rot_x = round(-self.smooth_dy * self.rotation_sensitivity * 100, 2)

                        if abs(rot_y) > 0.005 or abs(rot_x) > 0.005:
                            raw_candidate = "ROTATE"
                    else:
                        # Single-hand pinch without knife posture does not trigger old slicing or spin jumps
                        self.smooth_dx = 0.0
                        self.smooth_dy = 0.0
                        self._rot_filter_dx.reset()
                        self._rot_filter_dy.reset()
                        self.prev_palm_pos = None
                        self.prev_palm_roll = None

        else:
            self.prev_two_hand_dist = None
            self.prev_hand_pos = None
            self.prev_palm_pos = None
            self.prev_palm_roll = None
            self.prev_pinch_depth = None
            self.smooth_dx = 0.0
            self.smooth_dy = 0.0
            self._rot_filter_dx.reset()
            self._rot_filter_dy.reset()

        # Exit KNIFE_MODE immediately (zero hysteresis lag) when leaving knife posture
        if raw_candidate != "KNIFE_MODE" and (
            self.knife_active or self.knife_stroke_active or self.state_machine.current_state == "KNIFE_MODE"
        ):
            self._exit_knife_mode(current_time, emit_cut=True)
            self.state_machine.reset(raw_candidate)

        # Exit PIECE_GRAB immediately when pinch opens, 2nd hand enters, or switching posture
        if raw_candidate != "PIECE_GRAB" and (
            self.grab_piece_active or self.state_machine.current_state == "PIECE_GRAB"
        ):
            self._release_grab_piece(current_time)
            self.state_machine.reset(raw_candidate)

        # 3. Enforce temporal stability threshold
        confirmed_gesture = self.state_machine.update(raw_candidate)

        # 4. Dispatch confirmed gesture commands
        if confirmed_gesture == "ZOOM":
            if abs(zoom_val) > 0.001:
                payload = {
                    "command": "ZOOM",
                    "target": "HEART",
                    "value": zoom_val,
                    "timestamp": current_time,
                }
                if current_time - self.last_sent_time >= self.send_interval:
                    self.send_command(payload)
                    self.last_sent_time = current_time

            status_info["gesture"] = "TWO-HAND PINCH ZOOM"
            if abs(zoom_val) > 0.001:
                status_info["gesture"] = f"TWO-HAND PINCH ZOOM ({'+' if zoom_val > 0 else ''}{zoom_val:.2f})"
            status_info["zoom_factor"] = zoom_val

        elif confirmed_gesture == "KNIFE_MODE":
            kx = status_info.get("knife_x", self.knife_smooth_x if self.knife_smooth_x is not None else 0.5)
            ky = status_info.get("knife_y", self.knife_smooth_y if self.knife_smooth_y is not None else 0.5)
            self._update_knife_swipe(kx, ky, current_time)
            status_info["gesture"] = "KNIFE SLICE"
            status_info["rotation_delta"] = 0.0

        elif confirmed_gesture == "PIECE_GRAB":
            gx = status_info.get("grab_x", self.grab_smooth_x if self.grab_smooth_x is not None else 0.5)
            gy = status_info.get("grab_y", self.grab_smooth_y if self.grab_smooth_y is not None else 0.5)
            self._update_grab_piece(gx, gy, current_time)
            status_info["gesture"] = "GRAB PIECE"
            status_info["grab_piece"] = True
            status_info["rotation_delta"] = 0.0

        elif confirmed_gesture == "ROTATE" and (abs(rot_y) > 0.001 or abs(rot_x) > 0.001):
            self.last_rotate_time = current_time
            if self.pinch_active:
                self.pinch_active = False

            payload = {
                "action": "ROTATE",
                "command": "ROTATE",
                "state": "rotating",
                "target": "HEART",
                "dx": rot_y,
                "dy": rot_x,
                "value": rot_y,
                "delta": rot_y,
                "timestamp": current_time,
            }
            if current_time - self.last_sent_time >= self.send_interval:
                self.send_command(payload)
                self.last_sent_time = current_time

            status_info["gesture"] = f"ROTATE (dY: {rot_y:+.1f}, dX: {rot_x:+.1f})"
            status_info["rotation_delta"] = rot_y

        else:
            if self.state_machine.current_state == "ROTATE" or confirmed_gesture == "ROTATE":
                self.last_rotate_time = current_time
            if self.knife_active or self.knife_stroke_active:
                self._exit_knife_mode(current_time, emit_cut=False)
            if confirmed_gesture != "SLICING" and self.pinch_active:
                self.pinch_active = False
            status_info["gesture"] = confirmed_gesture

        return status_info

    def _update_knife_swipe(self, kx: float, ky: float, current_time: float) -> None:
        """Tracks smooth 1-finger knife cursor/swipe with resting anchor + velocity trigger and emits KNIFE_TRAIL/KNIFE_CUT."""
        if not (math.isfinite(kx) and math.isfinite(ky) and math.isfinite(current_time)):
            return
        self.knife_active = True

        tip_speed = 0.0
        step_dist = 0.0
        if self.knife_prev_pos is not None:
            px, py, pt = self.knife_prev_pos
            dt = max(0.005, current_time - pt)
            step_dist = math.hypot(kx - px, ky - py)
            tip_speed = step_dist / dt
        self.knife_prev_pos = (kx, ky, current_time)

        # Reject only massive teleport glitches (> 0.45) so fast real swipes never abort mid-cut
        if step_dist > self.knife_max_step_jump:
            self._reset_knife_stroke_only()
            self.knife_pos_buffer.clear()
            self.knife_rest_anchor = (kx, ky)
            self.knife_prev_pos = (kx, ky, current_time)
            tip_speed = 0.0

        self.knife_pos_buffer.append((kx, ky))
        if self.knife_rest_anchor is None:
            self.knife_rest_anchor = (kx, ky)

        in_cooldown = (current_time - self.knife_last_cut_time) < self.knife_cooldown
        if not self.knife_stroke_active:
            self.knife_trail_points.clear()
            self.knife_stroke_points.clear()
            if tip_speed < 0.06:
                rx, ry = self.knife_rest_anchor
                self.knife_rest_anchor = (rx * 0.8 + kx * 0.2, ry * 0.8 + ky * 0.2)

            anchor_disp = math.hypot(kx - self.knife_rest_anchor[0], ky - self.knife_rest_anchor[1])
            if not in_cooldown and (tip_speed >= self.knife_start_velocity or anchor_disp >= self.knife_start_displacement):
                self.knife_stroke_active = True
                anchor_idx = max(0, len(self.knife_pos_buffer) - 3)
                buf_anchor = self.knife_pos_buffer[anchor_idx]
                self.knife_stroke_start = self.knife_rest_anchor if anchor_disp >= self.knife_start_displacement else buf_anchor
                self.knife_stroke_end = (kx, ky)
                self.knife_low_vel_frames = 0
                buf_list = list(self.knife_pos_buffer)
                self.knife_trail_points.append(self.knife_stroke_start)
                self.knife_trail_points.extend(buf_list[anchor_idx:])
                self.knife_stroke_points.append(self.knife_stroke_start)
                self.knife_stroke_points.extend(buf_list[anchor_idx:])
        else:
            self.knife_stroke_end = (kx, ky)
            self.knife_stroke_points.append((kx, ky))
            self.knife_trail_points.append((kx, ky))
            if len(self.knife_trail_points) > 18:
                self.knife_trail_points.pop(0)
            if tip_speed < self.knife_stop_velocity:
                self.knife_low_vel_frames += 1
                if self.knife_low_vel_frames >= 2:
                    self._commit_or_discard_knife_stroke(current_time)
                    self.knife_rest_anchor = (kx, ky)
            else:
                self.knife_low_vel_frames = 0

        self.send_command({
            "gesture": "KNIFE_TRAIL",
            "x": round(kx, 4),
            "y": round(ky, 4),
            "active": True,
            "swiping": bool(self.knife_stroke_active),
        })
        self.last_sent_time = current_time

    def _reset_knife_stroke_only(self) -> None:
        """Discards any in-progress swipe stroke and preview points without emitting a cut."""
        self.knife_stroke_active = False
        self.knife_stroke_start = None
        self.knife_stroke_end = None
        self.knife_low_vel_frames = 0
        self.knife_trail_points.clear()
        self.knife_stroke_points.clear()

    @staticmethod
    def _fit_stroke_pca_chord(
        stroke_points: List[Tuple[float, float]],
        raw_start: Tuple[float, float],
        raw_end: Tuple[float, float],
    ) -> Tuple[float, float, float, float]:
        """
        Total-least-squares (2x2 covariance PCA) line fit across stroke points.
        Projects stroke extent onto the principal eigenvector oriented with raw_start -> raw_end
        so tremor perpendicular to the swipe axis does not tilt the emitted cut plane.
        """
        if not (
            math.isfinite(raw_start[0])
            and math.isfinite(raw_start[1])
            and math.isfinite(raw_end[0])
            and math.isfinite(raw_end[1])
        ):
            return 0.5, 0.5, 0.5, 0.5

        rx = raw_end[0] - raw_start[0]
        ry = raw_end[1] - raw_start[1]
        finite_pts = [
            (float(px), float(py))
            for (px, py) in stroke_points
            if math.isfinite(px) and math.isfinite(py)
        ]
        pts = finite_pts if len(finite_pts) >= 3 else [raw_start, raw_end]
        n = float(len(pts))
        mx = sum(p[0] for p in pts) / n
        my = sum(p[1] for p in pts) / n

        cxx = sum((p[0] - mx) ** 2 for p in pts) / n
        cyy = sum((p[1] - my) ** 2 for p in pts) / n
        cxy = sum((p[0] - mx) * (p[1] - my) for p in pts) / n

        if cxx + cyy <= 1e-9:
            return raw_start[0], raw_start[1], raw_end[0], raw_end[1]

        diff = cxx - cyy
        disc = math.hypot(diff, 2.0 * cxy)
        if abs(cxy) > 1e-12:
            if diff >= 0.0:
                vx = 0.5 * (diff + disc)
                vy = cxy
            else:
                vx = cxy
                vy = 0.5 * (-diff + disc)
        else:
            vx, vy = (1.0, 0.0) if cxx >= cyy else (0.0, 1.0)

        vnorm = math.hypot(vx, vy)
        if vnorm <= 1e-12:
            return raw_start[0], raw_start[1], raw_end[0], raw_end[1]
        vx /= vnorm
        vy /= vnorm

        if (rx * vx + ry * vy) < 0.0:
            vx = -vx
            vy = -vy

        t_min = float("inf")
        t_max = float("-inf")
        for px, py in pts:
            t_proj = (px - mx) * vx + (py - my) * vy
            if t_proj < t_min:
                t_min = t_proj
            if t_proj > t_max:
                t_max = t_proj

        sx = max(0.0, min(1.0, mx + t_min * vx))
        sy = max(0.0, min(1.0, my + t_min * vy))
        ex = max(0.0, min(1.0, mx + t_max * vx))
        ey = max(0.0, min(1.0, my + t_max * vy))
        return sx, sy, ex, ey

    def _commit_or_discard_knife_stroke(self, current_time: float, min_commit_travel: Optional[float] = None) -> None:
        """Commits KNIFE_CUT from PCA-fitted swipe chord if travel >= min_commit_travel; otherwise discards cleanly."""
        if not self.knife_stroke_active or self.knife_stroke_start is None or self.knife_stroke_end is None:
            self._reset_knife_stroke_only()
            return

        threshold = self.knife_min_travel if min_commit_travel is None else min_commit_travel
        sx, sy, ex, ey = self._fit_stroke_pca_chord(self.knife_stroke_points, self.knife_stroke_start, self.knife_stroke_end)
        travel = math.hypot(ex - sx, ey - sy)

        if travel >= threshold:
            self._try_emit_knife_cut(current_time, min_travel=threshold)
        else:
            self._reset_knife_stroke_only()

    def _exit_knife_mode(self, current_time: float, emit_cut: bool = True) -> None:
        """Commits qualifying swipe or discards short noise, then IMMEDIATELY emits active=False to clear Unity."""
        was_knife = self.knife_active or self.knife_stroke_active
        if emit_cut and self.knife_stroke_active:
            self._commit_or_discard_knife_stroke(current_time, min_commit_travel=self.knife_min_travel)
        else:
            self._reset_knife_stroke_only()

        if was_knife:
            self.last_knife_exit_or_cut_time = current_time

        if self.knife_active:
            lx = self.knife_smooth_x if self.knife_smooth_x is not None else 0.5
            ly = self.knife_smooth_y if self.knife_smooth_y is not None else 0.5
            self.send_command({
                "gesture": "KNIFE_TRAIL",
                "x": round(lx, 4),
                "y": round(ly, 4),
                "active": False,
                "swiping": False,
            })

        self.knife_active = False
        self.knife_smooth_x = None
        self.knife_smooth_y = None
        self._knife_filter_x.reset()
        self._knife_filter_y.reset()
        self.knife_prev_pos = None
        self.knife_rest_anchor = None
        self.knife_low_vel_frames = 0
        self.knife_pos_buffer.clear()
        self.knife_trail_points.clear()
        self.knife_stroke_points.clear()

    def _try_emit_knife_cut(self, current_time: float, min_travel: Optional[float] = None) -> None:
        """Emits ONE crisp PCA-aligned KNIFE_CUT packet if swipe travel distance and cooldown requirements are met."""
        if not self.knife_stroke_active or self.knife_stroke_start is None or self.knife_stroke_end is None:
            self._reset_knife_stroke_only()
            return

        x0, y0, x1, y1 = self._fit_stroke_pca_chord(self.knife_stroke_points, self.knife_stroke_start, self.knife_stroke_end)
        travel = math.hypot(x1 - x0, y1 - y0)
        threshold = self.knife_min_travel if min_travel is None else min_travel

        self._reset_knife_stroke_only()

        if travel >= threshold and (current_time - self.knife_last_cut_time) >= self.knife_cooldown:
            self.knife_last_cut_time = current_time
            self.last_knife_exit_or_cut_time = current_time
            payload = {
                "gesture": "KNIFE_CUT",
                "start_x": round(x0, 4),
                "start_y": round(y0, 4),
                "end_x": round(x1, 4),
                "end_y": round(y1, 4),
            }
            self.send_command(payload)
            print(f"[HoloMed Vision] >> KNIFE_CUT ({x0:.2f},{y0:.2f}) -> ({x1:.2f},{y1:.2f}) dist={travel:.2f}")

    def _update_grab_piece(self, gx: float, gy: float, current_time: float) -> None:
        """Streams PIECE_GRAB on pinch onset and PIECE_DRAG while holding & moving a single-hand pinch."""
        if not (math.isfinite(gx) and math.isfinite(gy) and math.isfinite(current_time)):
            return
        if not self.grab_piece_active:
            self.grab_piece_active = True
            self.grab_last_sent_pos = (gx, gy)
            self.send_command({
                "gesture": "PIECE_GRAB",
                "x": round(gx, 4),
                "y": round(gy, 4),
            })
            self.last_sent_time = current_time
            print(f"[HoloMed Vision] >> PIECE_GRAB ({gx:.2f},{gy:.2f})")
            return

        moved = (
            self.grab_last_sent_pos is None
            or math.hypot(gx - self.grab_last_sent_pos[0], gy - self.grab_last_sent_pos[1]) > 0.0015
        )
        if moved or (current_time - self.last_sent_time) >= self.send_interval:
            self.grab_last_sent_pos = (gx, gy)
            self.send_command({
                "gesture": "PIECE_DRAG",
                "x": round(gx, 4),
                "y": round(gy, 4),
            })
            self.last_sent_time = current_time

    def _release_grab_piece(self, current_time: float) -> None:
        """Emits PIECE_RELEASE immediately when single-hand pinch opens or is interrupted."""
        if self.grab_piece_active:
            self.send_command({"gesture": "PIECE_RELEASE"})
            self.last_grab_release_time = current_time
            print("[HoloMed Vision] >> PIECE_RELEASE")
        self.grab_piece_active = False
        self.grab_unpinch_frames = 0
        self.grab_smooth_x = None
        self.grab_smooth_y = None
        self._grab_filter_x.reset()
        self._grab_filter_y.reset()
        self.grab_last_sent_pos = None

    def draw_landmarks(self, frame: np.ndarray, landmarks: list, is_paused: bool = False) -> None:
        """Fast direct skeleton drawing (< 0.5ms) with zero blur/glow buffers."""
        height, width, _ = frame.shape
        points = [(int(point.x * width), int(point.y * height)) for point in landmarks]
        line_color = (0, 255, 255)
        point_color = (0, 230, 255)
        for start, end in self.HAND_CONNECTIONS:
            if start < len(points) and end < len(points):
                cv2.line(frame, points[start], points[end], line_color, 2, cv2.LINE_8)
        for point in points:
            cv2.circle(frame, point, 3, point_color, -1, cv2.LINE_8)
        if is_paused and len(points) > 0:
            wrist_pt = points[0]
            cv2.putText(
                frame,
                "PAUSED (FIST)",
                (max(10, wrist_pt[0] - 50), max(25, wrist_pt[1] - 15)),
                cv2.FONT_HERSHEY_SIMPLEX,
                0.55,
                (0, 255, 255),
                2,
                cv2.LINE_8,
            )

    def draw_hud(self, frame: np.ndarray, status: Dict[str, Any], sim_mode: bool = False) -> None:
        """Fast zero-copy holographic HUD overlay (< 0.5ms) showing FPS, inference ms, and live knife/grab visuals."""
        h, w, _ = frame.shape

        # Fast opaque-dark header/footer rectangles directly on frame (no full-frame copy/addWeighted)
        cv2.rectangle(frame, (0, 0), (w, 72), (16, 24, 34), -1)
        cv2.rectangle(frame, (0, h - 40), (w, h), (16, 24, 34), -1)

        title_suffix = " [SIM]" if sim_mode else ""
        cv2.putText(
            frame,
            f"HOLOMED AI | NEURAL HAND TRACKER{title_suffix}",
            (16, 28),
            cv2.FONT_HERSHEY_SIMPLEX,
            0.60,
            (0, 230, 255),
            2,
            cv2.LINE_8,
        )

        fps_inf_text = f"FPS: {int(round(self.fps))} | INF: {int(round(self.inf_ms))}ms"
        cv2.putText(
            frame,
            fps_inf_text,
            (max(16, w - 235), 28),
            cv2.FONT_HERSHEY_SIMPLEX,
            0.56,
            (0, 255, 170),
            2,
            cv2.LINE_8,
        )

        # Active Gesture Status
        gesture = status.get("gesture", "SEARCHING HANDS")
        is_paused = status.get("paused", False) or "PAUSED" in gesture

        if is_paused:
            gesture_label = "PAUSED (FIST)"
            status_color = (0, 255, 255)
        elif "TWO-HAND PINCH ZOOM" in gesture or status.get("two_hand_pinch") or gesture == "ZOOM":
            zoom_val = status.get("zoom_factor", 0.0)
            if abs(zoom_val) > 0.001:
                gesture_label = f"GESTURE: TWO-HAND PINCH ZOOM ({'+' if zoom_val > 0 else ''}{zoom_val:.2f})"
            else:
                gesture_label = "GESTURE: TWO-HAND PINCH ZOOM"
            status_color = (0, 255, 255)
        elif "SLICING" in gesture or gesture == "KNIFE SLICE":
            gesture_label = "GESTURE: KNIFE SLICE (SWIPING)" if self.knife_stroke_active else "GESTURE: KNIFE SLICE"
            status_color = (255, 230, 0)
            if len(self.knife_trail_points) >= 2:
                pts = [(int(px * w), int(py * h)) for (px, py) in self.knife_trail_points]
                for k in range(1, len(pts)):
                    cv2.line(frame, pts[k - 1], pts[k], (255, 245, 80), 3, cv2.LINE_8)
                cv2.circle(frame, pts[-1], 6, (255, 255, 200), -1, cv2.LINE_8)
            elif self.knife_smooth_x is not None and self.knife_smooth_y is not None:
                cv2.circle(
                    frame,
                    (int(self.knife_smooth_x * w), int(self.knife_smooth_y * h)),
                    6,
                    (255, 230, 0),
                    -1,
                    cv2.LINE_8,
                )
        elif gesture == "GRAB PIECE" or status.get("grab_piece"):
            gesture_label = "GESTURE: GRAB PIECE"
            status_color = (100, 255, 220)
            if self.grab_smooth_x is not None and self.grab_smooth_y is not None:
                gx_px = int(self.grab_smooth_x * w)
                gy_px = int(self.grab_smooth_y * h)
                cv2.circle(frame, (gx_px, gy_px), 9, (100, 255, 220), 2, cv2.LINE_8)
                cv2.circle(frame, (gx_px, gy_px), 4, (255, 255, 255), -1, cv2.LINE_8)
        elif gesture.startswith("ROTATE"):
            gesture_label = f"GESTURE: {gesture}"
            status_color = (0, 255, 100)
        elif gesture == "SEARCHING HANDS":
            gesture_label = "GESTURE: SEARCHING HANDS"
            status_color = (160, 180, 200)
        elif gesture == "IDLE":
            gesture_label = "GESTURE: IDLE"
            status_color = (180, 180, 180)
        else:
            gesture_label = f"GESTURE: {gesture}"
            status_color = (180, 180, 180)

        cv2.putText(
            frame,
            gesture_label,
            (16, 56),
            cv2.FONT_HERSHEY_SIMPLEX,
            0.52,
            status_color,
            2,
            cv2.LINE_8,
        )

        bottom_status = f"UDP {self.udp_ip}:{self.udp_port} [ACTIVE] | 'Q' Quit | 'H' Overlay | 'R' Reset"
        cv2.putText(
            frame,
            bottom_status,
            (16, h - 14),
            cv2.FONT_HERSHEY_SIMPLEX,
            0.44,
            (200, 230, 255),
            1,
            cv2.LINE_8,
        )

    def _generate_simulation_frame(self, t: float) -> Tuple[np.ndarray, Dict[str, Any]]:
        """Generates a dynamic medical simulation animation when no physical webcam is attached."""
        w, h = 640, 480
        frame = np.zeros((h, w, 3), dtype=np.uint8)

        # Background grid effect
        for x in range(0, w, 40):
            cv2.line(frame, (x, 0), (x, h), (15, 25, 35), 1)
        for y in range(0, h, 40):
            cv2.line(frame, (0, y), (w, y), (15, 25, 35), 1)

        # Animated holographic hand path
        cx = int(w / 2 + math.sin(t * 1.5) * 120)
        cy = int(h / 2 + math.cos(t * 2.0) * 80)

        # Simulate hand landmarks and pulses
        cv2.circle(frame, (cx, cy), 18, (0, 220, 255), 2, cv2.LINE_AA)
        cv2.circle(frame, (cx, cy), 6, (0, 255, 180), -1, cv2.LINE_AA)
        
        # Fingers
        finger_angles = [-0.6, -0.3, 0.0, 0.3, 0.6]
        for angle in finger_angles:
            fx = int(cx + math.sin(angle + t * 0.5) * 50)
            fy = int(cy - math.cos(angle) * 60)
            cv2.line(frame, (cx, cy), (fx, fy), (0, 180, 240), 2, cv2.LINE_AA)
            cv2.circle(frame, (fx, fy), 4, (255, 255, 255), -1, cv2.LINE_AA)

        # Periodic simulated rotation/pinch/fist
        phase = int(t) % 8
        if phase in [0, 1]:
            gesture_name = f"ROTATING (+{abs(math.sin(t))*25:.1f} deg)"
            status = {"gesture": gesture_name, "pinch": False, "paused": False}
            if time.time() - self.last_sent_time >= 0.5:
                self.send_command({"command": "ROTATE", "target": "HEART", "axis": "Y", "value": 5.0})
                self.last_sent_time = time.time()
        elif phase in [2, 3]:
            gesture_name = "PINCH / SELECT (NEAREST)"
            status = {"gesture": gesture_name, "pinch": True, "paused": False}
            cv2.circle(frame, (cx, cy), 30, (0, 255, 100), 2, cv2.LINE_AA)
        elif phase in [4, 5]:
            gesture_name = "PAUSED (FIST)"
            status = {"gesture": gesture_name, "pinch": False, "paused": True}
            cv2.circle(frame, (cx, cy), 25, (0, 255, 255), 2, cv2.LINE_AA)
            cv2.putText(frame, "PAUSED (FIST)", (cx - 50, cy - 35), cv2.FONT_HERSHEY_SIMPLEX, 0.55, (0, 255, 255), 2)
            if time.time() - self.last_sent_time >= 0.5:
                self.send_command({"action": "IDLE", "command": "IDLE", "state": "idle", "target": "HEART", "dx": 0.0, "dy": 0.0, "timestamp": time.time()})
                self.last_sent_time = time.time()
        else:
            status = {"gesture": "TRACKING ACTIVE", "pinch": False, "paused": False}

        return frame, status

    def _enhance_for_detection(self, bgr_frame: np.ndarray) -> np.ndarray:
        """Downscales inference copy to 320x240 and applies precomputed 256-byte LUT contrast lift (< 0.2ms)."""
        small = cv2.resize(bgr_frame, (320, 240), interpolation=cv2.INTER_LINEAR)
        boosted = cv2.LUT(small, self._fast_lut)
        return cv2.cvtColor(boosted, cv2.COLOR_BGR2RGB)

    def run(self) -> None:
        """Main capture and vision processing loop."""
        grabber = _ThreadedCameraGrabber(self.camera_index, width=640, height=480, fps=30)
        has_camera = grabber.opened

        if not has_camera:
            print(f"[HoloMed Vision] Note: Physical camera index {self.camera_index} not accessible.")
            print("[HoloMed Vision] Launching Holographic Vision Engine in Simulation / Visual Preview Mode.")

        print("[HoloMed Vision] Hand Tracking initialized. Opening GUI preview window...")

        start_sim_time = time.time()

        try:
            while True:
                if has_camera:
                    success, frame = grabber.read_latest()
                    if not success or frame is None:
                        time.sleep(0.01)
                        continue

                    # Mirror frame for natural interactive movement
                    frame = cv2.flip(frame, 1)
                    h, w, _ = frame.shape

                    # Fast 320x240 LUT-enhanced RGB copy for MediaPipe VIDEO tracking
                    inf_start = time.perf_counter()
                    rgb_frame = self._enhance_for_detection(frame)
                    mp_image = mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb_frame)

                    # Ensure strictly monotonically increasing timestamp
                    timestamp_ms = int(time.monotonic() * 1000)
                    if timestamp_ms <= self._last_timestamp_ms:
                        timestamp_ms = self._last_timestamp_ms + 1
                    self._last_timestamp_ms = timestamp_ms

                    results = self.hand_landmarker.detect_for_video(mp_image, timestamp_ms)
                    raw_inf_ms = (time.perf_counter() - inf_start) * 1000.0
                    self.inf_ms = raw_inf_ms if self.inf_ms <= 0.0 else (self.inf_ms * 0.75 + raw_inf_ms * 0.25)

                    # Process Landmarks & Gestures
                    status: Dict[str, Any] = {"gesture": "SEARCHING HANDS", "pinch": False, "paused": False}
                    if results.hand_landmarks:
                        self.missed_tracking_frames = 0
                        status = self.process_gestures(results.hand_landmarks, w, h)
                        if self.show_overlay:
                            fist_states = status.get("hand_fist_states", [])
                            for i, hand_landmarks in enumerate(results.hand_landmarks):
                                hand_is_paused = fist_states[i] if i < len(fist_states) else False
                                self.draw_landmarks(frame, hand_landmarks, is_paused=hand_is_paused)
                    else:
                        self.missed_tracking_frames += 1
                        if self.grab_piece_active and self.missed_tracking_frames >= 3:
                            self._release_grab_piece(time.time())
                        # Immediately emit KNIFE_TRAIL active=False on hand loss; reset stroke & filters after >=2 missed frames
                        if self.knife_active:
                            lx = self.knife_smooth_x if self.knife_smooth_x is not None else 0.5
                            ly = self.knife_smooth_y if self.knife_smooth_y is not None else 0.5
                            self.send_command({
                                "gesture": "KNIFE_TRAIL",
                                "x": round(lx, 4),
                                "y": round(ly, 4),
                                "active": False,
                                "swiping": False,
                            })
                            self.knife_active = False
                            self.knife_trail_points.clear()

                        if self.missed_tracking_frames >= 2:
                            # Motion-blur commit rule: commit valid swipe (>= 0.12) using last tracked point before clearing
                            if self.knife_stroke_active:
                                self._commit_or_discard_knife_stroke(time.time(), min_commit_travel=0.12)
                            self._reset_knife_stroke_only()
                            self.knife_smooth_x = None
                            self.knife_smooth_y = None
                            self._knife_filter_x.reset()
                            self._knife_filter_y.reset()
                            self.knife_prev_pos = None
                            self.knife_pos_buffer.clear()
                            for sm in self.smoothers:
                                sm.reset()
                            self.state_machine.reset("SEARCHING HANDS")

                        self.prev_hand_pos = None
                        self.prev_palm_pos = None
                        self.prev_palm_roll = None
                        self.prev_two_hand_dist = None
                        self.smooth_dx = 0.0
                        self.smooth_dy = 0.0
                        self._rot_filter_dx.reset()
                        self._rot_filter_dy.reset()
                        if self.pinch_active:
                            self.send_command({
                                "action": "sys.input.interact",
                                "command": "sys.input.interact",
                                "state": "released",
                                "target": "Heart",
                                "dx": 0.0,
                                "dy": 0.0,
                                "timestamp": time.time(),
                            })
                            self.pinch_active = False

                    # Calculate smoothed Framerate
                    curr_time = time.time()
                    inst_fps = 1.0 / max(curr_time - self.prev_frame_time, 0.0001)
                    self.fps = inst_fps if self.fps <= 0.0 else (self.fps * 0.8 + inst_fps * 0.2)
                    self.prev_frame_time = curr_time

                    # Draw Medical HUD
                    self.draw_hud(frame, status, sim_mode=False)

                else:
                    # Simulation mode with interactive graphic HUD
                    sim_elapsed = time.time() - start_sim_time
                    frame, status = self._generate_simulation_frame(sim_elapsed)

                    curr_time = time.time()
                    self.fps = 1.0 / max(curr_time - self.prev_frame_time, 0.0001)
                    self.prev_frame_time = curr_time

                    self.draw_hud(frame, status, sim_mode=True)
                    time.sleep(0.03)

                # Show preview window
                cv2.imshow("HOLOMED AI | NEURAL HAND TRACKER", frame)

                key = cv2.waitKey(1) & 0xFF
                if key in (ord("q"), ord("Q"), 27):  # 'q', 'Q' or ESC (27)
                    print("[HoloMed Vision] Exiting vision loop (clean shutdown).")
                    break
                elif key == ord("h"):
                    self.show_overlay = not self.show_overlay
                    print(f"[HoloMed Vision] Presentation Overlay: {'ENABLED' if self.show_overlay else 'HIDDEN'}")
                elif key in (ord("r"), ord("R")):
                    reset_payload = {
                        "action": "RESET",
                        "command": "RESET",
                        "target": "HEART",
                        "timestamp": time.time(),
                    }
                    self.send_command(reset_payload)
                    print("[HoloMed Vision] >> Manual Reset Triggered ('r' key)")

        except KeyboardInterrupt:
            print("\n[HoloMed Vision] Stopped by user.")
        finally:
            grabber.stop()
            cv2.destroyAllWindows()
            try:
                self.sock.close()
            except Exception:
                pass
            try:
                self.hand_landmarker.close()
            except Exception:
                pass
            print("[HoloMed Vision] Cleaned up vision resources.")


if __name__ == "__main__":
    tracker = HoloMedHandTracker()
    tracker.run()
