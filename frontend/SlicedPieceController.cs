using System;
using System.Collections.Generic;
using HoloMedAI.Gestures;
using UnityEngine;
using UnityEngine.InputSystem;

namespace HoloMedAI.Anatomy
{
    /// <summary>
    /// HoloMed AI - Independent Sliced Piece Selection, Manipulation, Isolation & Hand-Grab Controller
    /// File: Assets/Scripts/SlicedPieceController.cs
    ///
    /// Supports both Desktop (Mouse + Keyboard) and Hand-Gesture (UDP 5052) control over individual
    /// sliced heart pieces or the Whole Heart assembly when no piece is selected:
    /// - Left Click piece -> select piece; Left Click empty space -> deselect back to Whole Heart.
    /// - Left Drag (no Shift) -> rotate SelectedPiece around its centered pivot (or Whole Heart).
    /// - Right Drag -> pan/pull SelectedPiece in camera-aligned 3D space.
    /// - Mouse Scroll -> scale SelectedPiece [0.35x .. 2.5x] (or scale Whole Heart).
    /// - Tab -> cycle through sliced pieces -> Whole Heart.
    /// - H -> toggle Isolate Mode (show only SelectedPiece).
    /// - Esc -> deselect & unhide all pieces.
    /// - PIECE_GRAB / PIECE_DRAG / PIECE_RELEASE + ROTATE / ZOOM gesture routing.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Anatomy/Sliced Piece Controller")]
    public class SlicedPieceController : MonoBehaviour
    {
        public static SlicedPieceController Instance { get; private set; }

        [Header("Scene References")]
        [SerializeField] private MeshKnifeSlicer meshKnifeSlicer;
        [SerializeField] private Camera targetCamera = null;
        [SerializeField] private Transform wholeHeartTarget;

        [Header("Selection Visual Highlight (MaterialPropertyBlock)")]
        [SerializeField] private Color selectionTintColor = new Color(0.72f, 0.96f, 1.0f, 1.0f);
        [Range(0f, 0.6f)]
        [SerializeField] private float selectionTintStrength = 0.28f;
        [SerializeField] private Color selectionEmissionColor = new Color(0.06f, 0.42f, 0.52f, 1.0f);

        [Header("Manipulation Calibration")]
        [SerializeField] private float mouseRotateSpeed = 0.35f;
        [SerializeField] private float gestureRotateSpeed = 1.0f;
        [SerializeField] private float scrollScaleStep = 0.10f;
        [SerializeField] private float minPieceScale = 0.35f;
        [SerializeField] private float maxPieceScale = 2.50f;
        [SerializeField] private float minWholeScale = 0.25f;
        [SerializeField] private float maxWholeScale = 4.0f;
        [SerializeField] private float handDragSmoothSpeed = 24f;
        [SerializeField] private float mouseDragSmoothSpeed = 28f;
        [SerializeField] private float rotationSmoothSpeed = 22f;

        private Transform selectedPiece;
        private bool isIsolateMode;

        // Mouse drag tracking (Unity Input System + legacy fallback)
        private bool leftMouseTracking;
        private bool leftMouseDragged;
        private Vector2 leftMouseDownPos;
        private Vector2 leftMousePrevPos;
        private bool rightMouseDragging;
        private Vector2 rightMousePrevPos;
        private float rightDragDepth;
        private bool hasMouseDragTarget;
        private Vector3 mouseDragTargetWorldPos;

        // Smooth frame-rate-independent Quaternion SLERP rotation state
        private bool hasRotTarget;
        private Transform rotTargetTransform;
        private Quaternion targetWorldRotation = Quaternion.identity;

        // Single-hand pinch-grab state
        private bool handGrabActive;
        private float handGrabDepth;
        private Vector3 handGrabWorldOffset;
        private Vector3 handGrabTargetWorldPos;
        private bool hasHandGrabTarget;

        private MaterialPropertyBlock highlightBlock;
        private readonly Dictionary<Material, Color> cachedSlotBaseColors = new Dictionary<Material, Color>(8);

        public Transform SelectedPiece => selectedPiece;
        public GameObject SelectedPieceObject => selectedPiece != null ? selectedPiece.gameObject : null;
        public bool HasSelection => selectedPiece != null && selectedPiece.gameObject != null;
        public bool IsIsolateMode => isIsolateMode;
        public bool IsApplyingRemoteSync { get; set; }

        public event Action<int, bool> OnSelectionOrIsolationChanged;

        public MeshKnifeSlicer KnifeSlicer
        {
            get => meshKnifeSlicer;
            set => meshKnifeSlicer = value;
        }

        private void Awake()
        {
            if (Instance == null)
            {
                Instance = this;
            }
            ResolveReferences();
            highlightBlock = new MaterialPropertyBlock();
        }

        private void OnDisable()
        {
            handGrabActive = false;
            hasHandGrabTarget = false;
            rightMouseDragging = false;
            hasMouseDragTarget = false;
            hasRotTarget = false;
            rotTargetTransform = null;
            ClearAllHighlights();
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void ResolveReferences()
        {
            if (wholeHeartTarget == null)
            {
                GameObject heart = GameObject.Find("Heart");
                wholeHeartTarget = heart != null ? heart.transform : transform;
            }
            if (meshKnifeSlicer == null)
            {
                meshKnifeSlicer = GetComponent<MeshKnifeSlicer>()
                                  ?? (wholeHeartTarget != null ? wholeHeartTarget.GetComponent<MeshKnifeSlicer>() : null)
                                  ?? FindAnyObjectByType<MeshKnifeSlicer>();
            }
        }

        private void Update()
        {
            if (selectedPiece != null && (meshKnifeSlicer == null || !meshKnifeSlicer.IsSplit))
            {
                selectedPiece = null;
                isIsolateMode = false;
                handGrabActive = false;
                hasHandGrabTarget = false;
                rightMouseDragging = false;
                hasMouseDragTarget = false;
                hasRotTarget = false;
                rotTargetTransform = null;
            }

            HandleKeyboardInput();
            HandleMouseInput();
            UpdatePieceTransformSmoothing();
        }

        /// <summary>
        /// Called by MeshKnifeSlicer whenever pieces are split, replaced, or restored.
        /// Ensures stale destroyed references and invalid isolate states are cleaned up immediately.
        /// </summary>
        public void OnPiecesChanged(IReadOnlyList<GameObject> activePieces)
        {
            if (activePieces == null || activePieces.Count == 0)
            {
                selectedPiece = null;
                isIsolateMode = false;
                handGrabActive = false;
                hasHandGrabTarget = false;
                rightMouseDragging = false;
                hasMouseDragTarget = false;
                hasRotTarget = false;
                rotTargetTransform = null;
                cachedSlotBaseColors.Clear();
                return;
            }

            if (selectedPiece != null)
            {
                bool stillValid = false;
                for (int i = 0; i < activePieces.Count; i++)
                {
                    if (activePieces[i] != null && activePieces[i].transform == selectedPiece)
                    {
                        stillValid = true;
                        break;
                    }
                }
                if (!stillValid)
                {
                    selectedPiece = null;
                    handGrabActive = false;
                    hasHandGrabTarget = false;
                    rightMouseDragging = false;
                    hasMouseDragTarget = false;
                    if (rotTargetTransform != ResolveWholeHeartTarget())
                    {
                        hasRotTarget = false;
                        rotTargetTransform = null;
                    }
                    if (isIsolateMode)
                    {
                        isIsolateMode = false;
                    }
                    if (!IsApplyingRemoteSync)
                    {
                        OnSelectionOrIsolationChanged?.Invoke(-1, false);
                    }
                }
            }

            ApplyPieceVisibilityAndHighlight();
        }

        /// <summary>
        /// Clears any selected piece and exits Isolate Mode, showing all active pieces.
        /// </summary>
        public void ResetSelectionAndIsolation()
        {
            bool changed = selectedPiece != null || isIsolateMode;
            handGrabActive = false;
            hasHandGrabTarget = false;
            rightMouseDragging = false;
            hasMouseDragTarget = false;
            hasRotTarget = false;
            rotTargetTransform = null;
            isIsolateMode = false;
            ClearPieceHighlight(selectedPiece);
            selectedPiece = null;
            ApplyPieceVisibilityAndHighlight();
            if (changed && !IsApplyingRemoteSync)
            {
                OnSelectionOrIsolationChanged?.Invoke(-1, false);
            }
        }

        /// <summary>
        /// Returns the active piece index [0..N-1], or -1 when Whole Heart is active.
        /// </summary>
        public int GetSelectedPieceIndex()
        {
            if (selectedPiece == null || meshKnifeSlicer == null || !meshKnifeSlicer.IsSplit) return -1;
            List<GameObject> pieces = meshKnifeSlicer.GetActivePieceGameObjects();
            for (int i = 0; i < pieces.Count; i++)
            {
                if (pieces[i] != null && pieces[i].transform == selectedPiece)
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// Applies authoritative remote selection and isolation state without echoing network events.
        /// </summary>
        public void ApplyRemoteSelectionAndIsolation(int pieceIndex, bool isolateMode)
        {
            bool prev = IsApplyingRemoteSync;
            IsApplyingRemoteSync = true;
            try
            {
                Transform target = null;
                if (pieceIndex >= 0 && meshKnifeSlicer != null && meshKnifeSlicer.IsSplit)
                {
                    List<GameObject> pieces = meshKnifeSlicer.GetActivePieceGameObjects();
                    if (pieceIndex < pieces.Count && pieces[pieceIndex] != null)
                    {
                        target = pieces[pieceIndex].transform;
                    }
                }

                ClearInterpolationTargets();
                ClearPieceHighlight(selectedPiece);
                selectedPiece = target;
                isIsolateMode = (selectedPiece != null) && isolateMode;
                ApplyPieceVisibilityAndHighlight();
            }
            finally
            {
                IsApplyingRemoteSync = prev;
            }
        }

        /// <summary>
        /// Cancels pending local drag and SLERP rotation smoothing targets.
        /// </summary>
        public void ClearInterpolationTargets()
        {
            handGrabActive = false;
            hasHandGrabTarget = false;
            rightMouseDragging = false;
            hasMouseDragTarget = false;
            hasRotTarget = false;
            rotTargetTransform = null;
        }

        /// <summary>
        /// Selects a specific sliced piece Transform, or passes null to select the Whole Heart assembly.
        /// </summary>
        public void SelectPiece(Transform pieceTransform, bool logSelection = true)
        {
            Transform validated = null;
            if (pieceTransform != null && meshKnifeSlicer != null &&
                meshKnifeSlicer.TryGetSlicedPieceRoot(pieceTransform, out Transform pieceRoot))
            {
                validated = pieceRoot;
            }

            if (selectedPiece == validated) return;

            rightMouseDragging = false;
            hasMouseDragTarget = false;
            hasRotTarget = false;
            rotTargetTransform = null;
            ClearPieceHighlight(selectedPiece);
            selectedPiece = validated;

            if (selectedPiece == null && isIsolateMode)
            {
                isIsolateMode = false;
            }

            ApplyPieceVisibilityAndHighlight();
            if (!IsApplyingRemoteSync)
            {
                OnSelectionOrIsolationChanged?.Invoke(GetSelectedPieceIndex(), isIsolateMode);
            }

            if (logSelection)
            {
                string label = selectedPiece != null ? selectedPiece.name : "Whole Heart";
                Debug.Log($"<color=#22D3EE>[SlicedPieceController]</color> Active target -> {label}");
            }
        }

        public void CycleSelection()
        {
            if (meshKnifeSlicer == null || !meshKnifeSlicer.IsSplit)
            {
                if (selectedPiece != null) SelectPiece(null);
                else Debug.Log("<color=#22D3EE>[SlicedPieceController]</color> Active target -> Whole Heart");
                return;
            }

            List<GameObject> pieces = meshKnifeSlicer.GetActivePieceGameObjects();
            if (pieces.Count == 0)
            {
                SelectPiece(null);
                return;
            }

            int currentIdx = -1;
            if (selectedPiece != null)
            {
                for (int i = 0; i < pieces.Count; i++)
                {
                    if (pieces[i] != null && pieces[i].transform == selectedPiece)
                    {
                        currentIdx = i;
                        break;
                    }
                }
            }

            int nextIdx = currentIdx + 1;
            if (nextIdx >= pieces.Count)
            {
                SelectPiece(null);
            }
            else
            {
                SelectPiece(pieces[nextIdx].transform);
            }
        }

        public void ToggleIsolateMode()
        {
            if (meshKnifeSlicer == null || !meshKnifeSlicer.IsSplit)
            {
                isIsolateMode = false;
                return;
            }

            if (!isIsolateMode)
            {
                if (selectedPiece == null)
                {
                    List<GameObject> pieces = meshKnifeSlicer.GetActivePieceGameObjects();
                    if (pieces.Count > 0 && pieces[0] != null)
                    {
                        SelectPiece(pieces[0].transform, logSelection: false);
                    }
                    else
                    {
                        return;
                    }
                }

                isIsolateMode = true;
                ApplyPieceVisibilityAndHighlight();
                if (!IsApplyingRemoteSync)
                {
                    OnSelectionOrIsolationChanged?.Invoke(GetSelectedPieceIndex(), true);
                }
                Debug.Log($"<color=#22D3EE>[SlicedPieceController]</color> Isolate Mode ON -> {selectedPiece.name}");
            }
            else
            {
                isIsolateMode = false;
                ApplyPieceVisibilityAndHighlight();
                if (!IsApplyingRemoteSync)
                {
                    OnSelectionOrIsolationChanged?.Invoke(GetSelectedPieceIndex(), false);
                }
                Debug.Log("<color=#22D3EE>[SlicedPieceController]</color> Isolate Mode OFF (showing all pieces).");
            }
        }

        /// <summary>
        /// UDP 5052 PIECE_GRAB: Raycasts from Main Camera through viewport (x, 1 - y).
        /// Selects and begins dragging hit piece, or deselects to Whole Heart if empty space.
        /// </summary>
        public void GrabPieceAtViewport(float normX, float normY)
        {
            if (!IsFinite(normX) || !IsFinite(normY)) return;
            Camera cam = ResolveCamera();
            if (cam == null) return;

            float vx = Mathf.Clamp01(normX);
            float vy = 1f - Mathf.Clamp01(normY);

            if (TryRaycastPieceViewport(cam, vx, vy, out Transform hitPieceRoot, out Vector3 hitPoint))
            {
                SelectPiece(hitPieceRoot);
                if (selectedPiece != null)
                {
                    handGrabDepth = Mathf.Max(0.2f, Vector3.Dot(selectedPiece.position - cam.transform.position, cam.transform.forward));
                    Vector3 rayAtDepth = cam.ViewportToWorldPoint(new Vector3(vx, vy, handGrabDepth));
                    handGrabWorldOffset = selectedPiece.position - rayAtDepth;
                    handGrabTargetWorldPos = selectedPiece.position;
                    handGrabActive = true;
                    hasHandGrabTarget = true;
                }
            }
            else
            {
                handGrabActive = false;
                hasHandGrabTarget = false;
                SelectPiece(null);
            }
        }

        /// <summary>
        /// UDP 5052 PIECE_DRAG: Smoothly moves grabbed piece in camera plane at its active depth.
        /// </summary>
        public void DragGrabbedPieceToViewport(float normX, float normY)
        {
            if (!handGrabActive || selectedPiece == null || !IsFinite(normX) || !IsFinite(normY)) return;

            Camera cam = ResolveCamera();
            if (cam == null) return;

            float vx = Mathf.Clamp01(normX);
            float vy = 1f - Mathf.Clamp01(normY);
            Vector3 pointerWorld = cam.ViewportToWorldPoint(new Vector3(vx, vy, handGrabDepth));
            handGrabTargetWorldPos = pointerWorld + handGrabWorldOffset;
            hasHandGrabTarget = true;
        }

        /// <summary>
        /// UDP 5052 PIECE_RELEASE: Drops piece cleanly in place while preserving selection.
        /// </summary>
        public void ReleaseGrabbedPiece()
        {
            handGrabActive = false;
            hasHandGrabTarget = false;
        }

        /// <summary>
        /// Rotates SelectedPiece independently around its centered geometric pivot in camera space.
        /// </summary>
        public void RotateSelectedPiece(float dx, float dy)
        {
            if (!HasSelection) return;
            if (float.IsNaN(dx) || float.IsInfinity(dx)) dx = 0f;
            if (float.IsNaN(dy) || float.IsInfinity(dy)) dy = 0f;

            QueueCameraSpaceRotation(selectedPiece, -dx * gestureRotateSpeed, dy * gestureRotateSpeed);
        }

        /// <summary>
        /// Uniformly scales SelectedPiece independently within safe anatomical bounds [0.35x .. 2.5x].
        /// </summary>
        public void ScaleSelectedPiece(float delta, float speed = 1f)
        {
            if (!HasSelection) return;
            if (!IsFinite(delta) || !IsFinite(speed)) return;

            Vector3 newScale = selectedPiece.localScale + Vector3.one * (delta * speed);
            float clamped = Mathf.Clamp(newScale.x, minPieceScale, maxPieceScale);
            selectedPiece.localScale = Vector3.one * clamped;
        }

        private void HandleKeyboardInput()
        {
            if (WasKeyPressedThisFrame(Key.Tab, KeyCode.Tab))
            {
                CycleSelection();
            }

            if (WasKeyPressedThisFrame(Key.H, KeyCode.H))
            {
                ToggleIsolateMode();
            }

            if (WasKeyPressedThisFrame(Key.Escape, KeyCode.Escape))
            {
                ResetSelectionAndIsolation();
                Debug.Log("<color=#22D3EE>[SlicedPieceController]</color> Selection & Isolate cleared -> Whole Heart");
            }
        }

        private void HandleMouseInput()
        {
            Camera cam = ResolveCamera();
            if (cam == null) return;

            Vector2 pointerPx = GetMouseScreenPosition();
            bool shiftHeld = IsKeyHeld(Key.LeftShift, KeyCode.LeftShift) || IsKeyHeld(Key.RightShift, KeyCode.RightShift);
            bool knifeDragging = meshKnifeSlicer != null && meshKnifeSlicer.IsMouseDragging;

            // Left button: click to select/deselect, drag (without Shift) to rotate SelectedPiece or Whole Heart
            if (!shiftHeld && !knifeDragging)
            {
                if (WasMousePressedThisFrame(0))
                {
                    leftMouseTracking = true;
                    leftMouseDragged = false;
                    leftMouseDownPos = pointerPx;
                    leftMousePrevPos = pointerPx;
                }
                else if (leftMouseTracking && IsMouseHeld(0))
                {
                    Vector2 delta = pointerPx - leftMousePrevPos;
                    if (!leftMouseDragged && Vector2.Distance(pointerPx, leftMouseDownPos) > 4f)
                    {
                        leftMouseDragged = true;
                    }

                    if (leftMouseDragged && delta.sqrMagnitude > 1e-4f)
                    {
                        float yawDeg = -delta.x * mouseRotateSpeed;
                        float pitchDeg = delta.y * mouseRotateSpeed;

                        if (HasSelection)
                        {
                            QueueCameraSpaceRotation(selectedPiece, yawDeg, pitchDeg);
                        }
                        else
                        {
                            Transform wholeTarget = ResolveWholeHeartTarget();
                            if (wholeTarget != null)
                            {
                                QueueCameraSpaceRotation(wholeTarget, yawDeg, pitchDeg);
                            }
                        }
                    }

                    leftMousePrevPos = pointerPx;
                }
                else if (leftMouseTracking && (WasMouseReleasedThisFrame(0) || !IsMouseHeld(0)))
                {
                    if (!leftMouseDragged)
                    {
                        if (TryRaycastPieceScreen(cam, pointerPx, out Transform hitPieceRoot))
                        {
                            SelectPiece(hitPieceRoot);
                        }
                        else
                        {
                            SelectPiece(null);
                        }
                    }

                    leftMouseTracking = false;
                    leftMouseDragged = false;
                }
            }
            else if (leftMouseTracking)
            {
                leftMouseTracking = false;
                leftMouseDragged = false;
            }

            // Right drag: pan SelectedPiece freely in camera-aligned 3D space
            if (WasMousePressedThisFrame(1))
            {
                if (!HasSelection && TryRaycastPieceScreen(cam, pointerPx, out Transform hitPieceRoot))
                {
                    SelectPiece(hitPieceRoot);
                }

                if (HasSelection)
                {
                    rightMouseDragging = true;
                    rightMousePrevPos = pointerPx;
                    rightDragDepth = Mathf.Max(0.2f, Vector3.Dot(selectedPiece.position - cam.transform.position, cam.transform.forward));
                    mouseDragTargetWorldPos = selectedPiece.position;
                    hasMouseDragTarget = true;
                }
            }
            else if (rightMouseDragging && IsMouseHeld(1) && HasSelection)
            {
                Vector3 prevWorld = cam.ScreenToWorldPoint(new Vector3(rightMousePrevPos.x, rightMousePrevPos.y, rightDragDepth));
                Vector3 currWorld = cam.ScreenToWorldPoint(new Vector3(pointerPx.x, pointerPx.y, rightDragDepth));
                if (!hasMouseDragTarget)
                {
                    mouseDragTargetWorldPos = selectedPiece.position;
                }
                mouseDragTargetWorldPos += (currWorld - prevWorld);
                hasMouseDragTarget = true;
                rightMousePrevPos = pointerPx;
            }
            else if (rightMouseDragging && (WasMouseReleasedThisFrame(1) || !IsMouseHeld(1)))
            {
                rightMouseDragging = false;
            }

            // Scroll wheel: scale SelectedPiece [0.35x .. 2.5x] or Whole Heart when none selected
            float scrollY = GetMouseScrollY();
            if (Mathf.Abs(scrollY) > 0.01f && !shiftHeld)
            {
                float step = Mathf.Sign(scrollY) * scrollScaleStep;
                if (HasSelection)
                {
                    float next = Mathf.Clamp(selectedPiece.localScale.x + step, minPieceScale, maxPieceScale);
                    selectedPiece.localScale = Vector3.one * next;
                }
                else
                {
                    Transform wholeTarget = ResolveWholeHeartTarget();
                    if (wholeTarget != null)
                    {
                        float next = Mathf.Clamp(wholeTarget.localScale.x + step, minWholeScale, maxWholeScale);
                        wholeTarget.localScale = Vector3.one * next;
                    }
                }
            }
        }

        private void UpdatePieceTransformSmoothing()
        {
            // 1. Frame-rate-independent exponential 3D drag damping (hand pinch-grab & right-mouse pan)
            if (selectedPiece != null)
            {
                if (handGrabActive && hasHandGrabTarget)
                {
                    float dragAlpha = 1f - Mathf.Exp(-Mathf.Max(1f, handDragSmoothSpeed) * Time.deltaTime);
                    selectedPiece.position = Vector3.Lerp(selectedPiece.position, handGrabTargetWorldPos, dragAlpha);
                }
                else if (hasMouseDragTarget)
                {
                    float dragAlpha = 1f - Mathf.Exp(-Mathf.Max(1f, mouseDragSmoothSpeed) * Time.deltaTime);
                    selectedPiece.position = Vector3.Lerp(selectedPiece.position, mouseDragTargetWorldPos, dragAlpha);
                    if (!rightMouseDragging && Vector3.SqrMagnitude(selectedPiece.position - mouseDragTargetWorldPos) < 1e-8f)
                    {
                        selectedPiece.position = mouseDragTargetWorldPos;
                        hasMouseDragTarget = false;
                    }
                }
            }
            else
            {
                hasMouseDragTarget = false;
            }

            // 2. Frame-rate-independent exponential Quaternion SLERP rotation damping (hand & mouse)
            if (hasRotTarget && rotTargetTransform != null)
            {
                if (!IsFinite(targetWorldRotation))
                {
                    hasRotTarget = false;
                }
                else
                {
                    float rotAlpha = 1f - Mathf.Exp(-Mathf.Max(1f, rotationSmoothSpeed) * Time.deltaTime);
                    rotTargetTransform.rotation = Quaternion.Normalize(
                        Quaternion.Slerp(rotTargetTransform.rotation, targetWorldRotation, rotAlpha)
                    );

                    if (rotTargetTransform == ResolveWholeHeartTarget())
                    {
                        ModelRotator rotator = rotTargetTransform.GetComponent<ModelRotator>() ?? ModelRotator.Instance;
                        rotator?.SyncTargetToTransform();
                    }

                    if (Quaternion.Angle(rotTargetTransform.rotation, targetWorldRotation) < 0.02f)
                    {
                        rotTargetTransform.rotation = Quaternion.Normalize(targetWorldRotation);
                        hasRotTarget = false;
                    }
                }
            }
        }

        private void QueueCameraSpaceRotation(Transform target, float yawDeg, float pitchDeg)
        {
            if (target == null || !IsFinite(yawDeg) || !IsFinite(pitchDeg)) return;
            Camera cam = ResolveCamera();
            Vector3 upAxis = cam != null ? cam.transform.up : Vector3.up;
            Vector3 rightAxis = cam != null ? cam.transform.right : Vector3.right;

            if (!hasRotTarget || rotTargetTransform != target)
            {
                rotTargetTransform = target;
                targetWorldRotation = Quaternion.Normalize(target.rotation);
                hasRotTarget = true;
            }

            Quaternion deltaRot = Quaternion.AngleAxis(yawDeg, upAxis) * Quaternion.AngleAxis(pitchDeg, rightAxis);
            targetWorldRotation = Quaternion.Normalize(deltaRot * targetWorldRotation);
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static bool IsFinite(Quaternion q) => IsFinite(q.x) && IsFinite(q.y) && IsFinite(q.z) && IsFinite(q.w);

        private void ApplyPieceVisibilityAndHighlight()
        {
            if (meshKnifeSlicer == null) return;
            List<GameObject> pieces = meshKnifeSlicer.GetActivePieceGameObjects();

            for (int i = 0; i < pieces.Count; i++)
            {
                GameObject pieceObj = pieces[i];
                if (pieceObj == null) continue;

                bool isSelected = selectedPiece != null && pieceObj.transform == selectedPiece;
                bool visible = !isIsolateMode || isSelected || selectedPiece == null;

                if (pieceObj.TryGetComponent<MeshRenderer>(out MeshRenderer mr) && mr != null)
                {
                    mr.enabled = visible;
                    if (isSelected) ApplyHighlight(mr);
                    else ClearRendererHighlight(mr);
                }

                if (pieceObj.TryGetComponent<Collider>(out Collider col) && col != null)
                {
                    col.enabled = visible;
                }
            }
        }

        private void ApplyHighlight(MeshRenderer mr)
        {
            if (mr == null) return;
            if (highlightBlock == null) highlightBlock = new MaterialPropertyBlock();

            Material[] mats = mr.sharedMaterials;
            for (int slot = 0; slot < mats.Length; slot++)
            {
                Material m = mats[slot];
                if (m == null) continue;

                Color origBase = GetOrCacheBaseColor(m);
                Color tinted = Color.Lerp(origBase, selectionTintColor, selectionTintStrength);

                highlightBlock.Clear();
                if (m.HasProperty("_BaseColor")) highlightBlock.SetColor("_BaseColor", tinted);
                if (m.HasProperty("_Color")) highlightBlock.SetColor("_Color", tinted);
                if (m.HasProperty("_EmissionColor")) highlightBlock.SetColor("_EmissionColor", selectionEmissionColor);
                mr.SetPropertyBlock(highlightBlock, slot);
            }
        }

        private Color GetOrCacheBaseColor(Material mat)
        {
            if (cachedSlotBaseColors.TryGetValue(mat, out Color cached)) return cached;

            Color c = Color.white;
            if (mat.HasProperty("_BaseColor")) c = mat.GetColor("_BaseColor");
            else if (mat.HasProperty("_Color")) c = mat.GetColor("_Color");
            cachedSlotBaseColors[mat] = c;
            return c;
        }

        private void ClearPieceHighlight(Transform piece)
        {
            if (piece == null) return;
            if (piece.TryGetComponent<MeshRenderer>(out MeshRenderer mr))
            {
                ClearRendererHighlight(mr);
            }
        }

        private static void ClearRendererHighlight(MeshRenderer mr)
        {
            if (mr == null) return;
            int count = mr.sharedMaterials != null ? mr.sharedMaterials.Length : 1;
            for (int slot = 0; slot < count; slot++)
            {
                mr.SetPropertyBlock(null, slot);
            }
            mr.SetPropertyBlock(null);
        }

        private void ClearAllHighlights()
        {
            if (meshKnifeSlicer == null) return;
            List<GameObject> pieces = meshKnifeSlicer.GetActivePieceGameObjects();
            for (int i = 0; i < pieces.Count; i++)
            {
                if (pieces[i] != null && pieces[i].TryGetComponent<MeshRenderer>(out MeshRenderer mr))
                {
                    ClearRendererHighlight(mr);
                }
            }
        }

        private bool TryRaycastPieceScreen(Camera cam, Vector2 screenPos, out Transform pieceRoot)
        {
            pieceRoot = null;
            if (meshKnifeSlicer == null || !meshKnifeSlicer.IsSplit) return false;
            return TryRaycastFromRay(cam.ScreenPointToRay(screenPos), out pieceRoot, out _);
        }

        private bool TryRaycastPieceViewport(Camera cam, float vx, float vy, out Transform pieceRoot, out Vector3 hitPoint)
        {
            pieceRoot = null;
            hitPoint = Vector3.zero;
            if (meshKnifeSlicer == null || !meshKnifeSlicer.IsSplit) return false;
            return TryRaycastFromRay(cam.ViewportPointToRay(new Vector3(vx, vy, 0f)), out pieceRoot, out hitPoint);
        }

        private bool TryRaycastFromRay(Ray ray, out Transform pieceRoot, out Vector3 hitPoint)
        {
            pieceRoot = null;
            hitPoint = Vector3.zero;

            RaycastHit[] hits = Physics.RaycastAll(ray, 100f);
            if (hits == null || hits.Length == 0) return false;

            float bestDist = float.MaxValue;
            for (int i = 0; i < hits.Length; i++)
            {
                RaycastHit h = hits[i];
                if (h.collider == null) continue;
                if (meshKnifeSlicer.TryGetSlicedPieceRoot(h.collider.transform, out Transform candidateRoot))
                {
                    if (h.distance < bestDist)
                    {
                        bestDist = h.distance;
                        pieceRoot = candidateRoot;
                        hitPoint = h.point;
                    }
                }
            }

            return pieceRoot != null;
        }

        private Transform ResolveWholeHeartTarget()
        {
            if (wholeHeartTarget != null) return wholeHeartTarget;
            if (meshKnifeSlicer != null) return meshKnifeSlicer.TargetModel;
            return transform;
        }

        private Camera ResolveCamera()
        {
            return targetCamera != null ? targetCamera : Camera.main;
        }

        private static bool WasKeyPressedThisFrame(Key inputKey, KeyCode legacyKey)
        {
            Keyboard kb = Keyboard.current;
            if (kb != null) return kb[inputKey].wasPressedThisFrame;
            try { return Input.GetKeyDown(legacyKey); }
            catch { return false; }
        }

        private static bool IsKeyHeld(Key inputKey, KeyCode legacyKey)
        {
            Keyboard kb = Keyboard.current;
            if (kb != null) return kb[inputKey].isPressed;
            try { return Input.GetKey(legacyKey); }
            catch { return false; }
        }

        private static bool WasMousePressedThisFrame(int button)
        {
            Mouse mouse = Mouse.current;
            if (mouse != null)
            {
                return button == 0 ? mouse.leftButton.wasPressedThisFrame : mouse.rightButton.wasPressedThisFrame;
            }
            try { return Input.GetMouseButtonDown(button); }
            catch { return false; }
        }

        private static bool IsMouseHeld(int button)
        {
            Mouse mouse = Mouse.current;
            if (mouse != null)
            {
                return button == 0 ? mouse.leftButton.isPressed : mouse.rightButton.isPressed;
            }
            try { return Input.GetMouseButton(button); }
            catch { return false; }
        }

        private static bool WasMouseReleasedThisFrame(int button)
        {
            Mouse mouse = Mouse.current;
            if (mouse != null)
            {
                return button == 0 ? mouse.leftButton.wasReleasedThisFrame : mouse.rightButton.wasReleasedThisFrame;
            }
            try { return Input.GetMouseButtonUp(button); }
            catch { return false; }
        }

        private static Vector2 GetMouseScreenPosition()
        {
            Mouse mouse = Mouse.current;
            if (mouse != null) return mouse.position.ReadValue();
            try { return Input.mousePosition; }
            catch { return Vector2.zero; }
        }

        private static float GetMouseScrollY()
        {
            Mouse mouse = Mouse.current;
            if (mouse != null) return mouse.scroll.ReadValue().y;
            try { return Input.mouseScrollDelta.y; }
            catch { return 0f; }
        }
    }
}
