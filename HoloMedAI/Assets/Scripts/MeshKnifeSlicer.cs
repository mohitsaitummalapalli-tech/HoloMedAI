using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

namespace HoloMedAI.Anatomy
{
    /// <summary>
    /// HoloMed AI - True "Tomato + Finger-as-Knife" Real-Time 3D Mesh Splitting Engine
    /// File: Assets/Scripts/MeshKnifeSlicer.cs
    ///
    /// Features:
    /// 1. Converts 2D normalized viewport swipes (KNIFE_CUT from UDP 5052 or Shift + Left Mouse Drag)
    ///    into an exact 3D world cutting plane passing through the Heart's center depth.
    /// 2. Splits intersecting triangles cleanly at edge intersections (interpolating position, normal, UV),
    ///    preserving indexed vertex sharing and IndexFormat.UInt32 for high-polygon anatomy meshes.
    /// 3. Builds solid capped cut faces on Submesh 1 by hashing boundary segments into closed 2D loops
    ///    triangulated with Ear Clipping + automatic Centroid Fan fallback and opposite half windings.
    /// 4. Smoothly eases separated halves apart along +normal / -normal over 0.35s, supports repeated cuts
    ///    up to maxPieces = 12, renders a glowing cyan surgical LineRenderer trail, and resets cleanly on 'R'.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Anatomy/Mesh Knife Slicer")]
    public class MeshKnifeSlicer : MonoBehaviour
    {
        private class OriginalMeshEntry
        {
            public MeshFilter filter;
            public MeshRenderer renderer;
            public Mesh sharedMesh;
            public Material exteriorMaterial;
        }

        private class ActivePiece
        {
            public GameObject gameObject;
            public MeshFilter filter;
            public MeshRenderer renderer;
            public BoxCollider collider;
            public Mesh runtimeMesh;
            public Material exteriorMaterial;
            public Vector3 restLocalPosition;
            public Quaternion restLocalRotation;
            public Vector3 restLocalScale;
            public Vector3 animStartLocalPos;
            public Vector3 animTargetLocalPos;
        }

        [Header("Target & Cut Materials")]
        [Tooltip("Root Transform of the Heart model (defaults to this Transform).")]
        [SerializeField] private Transform targetModel;

        [Tooltip("Solid myocardial interior material applied to Submesh 1 cut caps.")]
        [SerializeField] private Material cutInteriorMaterial;

        [Tooltip("Optional override camera for viewport-to-world knife projection (defaults to Camera.main).")]
        [SerializeField] private Camera targetCamera = null;

        [Header("Splitting & Physics Easing Settings")]
        [Tooltip("Maximum number of separated heart pieces allowed from repeated cuts.")]
        [Range(2, 24)]
        [SerializeField] private int maxPieces = 12;

        [Tooltip("Minimum bounds diagonal required to allow splitting a piece (prevents micro-slivers).")]
        [SerializeField] private float minPieceDiagonal = 0.14f;

        [Tooltip("Minimum triangle count required to split a piece.")]
        [SerializeField] private int minPieceTriangles = 24;

        [Tooltip("World-space separation distance applied along +normal and -normal on split.")]
        [Range(0.02f, 0.5f)]
        [SerializeField] private float separationDistance = 0.10f;

        [Tooltip("Duration in seconds for SmoothStep half separation.")]
        [Range(0.05f, 1.0f)]
        [SerializeField] private float separationDuration = 0.35f;

        [Header("Razor-Thin Surgical Cut Trail")]
        [SerializeField] private Color cutLineColor = new Color(0.133f, 0.90f, 1.0f, 1.0f);
        [SerializeField] private Color cutFlashColor = new Color(0.76f, 0.99f, 1.0f, 1.0f);
        [SerializeField] private float cutLineStartWidth = 0.008f;
        [SerializeField] private float cutLineEndWidth = 0.003f;
        [SerializeField] private float cutLineFadeDuration = 0.28f;
        [SerializeField] private int maxTrailPoints = 24;
        [SerializeField] private float trailWatchdogTimeout = 0.35f;
        [SerializeField] private float maxTrailJumpNormalized = 0.45f;

        [Header("Live Fingertip Cursor")]
        [SerializeField] private float cursorWorldDiameter = 0.032f;
        [SerializeField] private float cursorFollowSpeed = 28f;
        [SerializeField] private float cursorSwipeScaleMultiplier = 1.35f;
        [SerializeField] private Color cursorHoverColor = new Color(0.08f, 0.78f, 0.95f, 0.85f);
        [SerializeField] private Color cursorSwipeColor = new Color(0.72f, 0.99f, 1.0f, 1.0f);

        private readonly List<OriginalMeshEntry> originalEntries = new List<OriginalMeshEntry>();
        private readonly List<ActivePiece> activePieces = new List<ActivePiece>();
        private readonly List<Vector3> worldTrailPoints = new List<Vector3>();

        private Transform slicedPiecesRoot;
        private LineRenderer knifeLineRenderer;
        private Material knifeLineMaterial;
        private GameObject fingertipCursorObj;
        private Material fingertipCursorMaterial;
        private SlicedPieceController pieceController;

        private float separationAnimElapsed = 1f;
        private bool isAnimatingSeparation;
        private float trailFadeTimer;
        private bool isFadingTrail;
        private bool isCutFlashActive;
        private bool mouseDragActive;
        private Vector2 mouseStartTopDown;
        private Vector2 mouseLastTopDown;
        private Vector3 cursorTargetWorldPos;
        private bool cursorVisible;
        private bool cursorSwiping;
        private bool hasCursorTargetPos;
        private float lastTrailPacketTime;
        private bool knifeTrailWatchdogActive;
        private bool hasLastTrailNorm;
        private Vector2 lastTrailNormPos;
        private Coroutine resetCoroutine;
        private Material runtimeInteriorMaterial;
        private float lastViewportCutTime = -10f;
        private Vector4 lastViewportCutEndpoints;

        public bool IsSplit => activePieces.Count > 0;
        public int ActivePieceCount => activePieces.Count;
        public bool IsMouseDragging => mouseDragActive;
        public bool IsApplyingRemoteSync { get; set; }
        public bool IsKnifeCursorVisible => cursorVisible;
        public bool IsKnifeCursorSwiping => cursorSwiping;
        public Vector3 KnifeCursorWorldPosition => hasCursorTargetPos
            ? cursorTargetWorldPos
            : (fingertipCursorObj != null ? fingertipCursorObj.transform.position : TargetModel.position);

        public event Action<Vector3, Vector3> OnWorldSliceExecuted;
        public event Action OnHeartReset;

        public Material CutInteriorMaterial
        {
            get => cutInteriorMaterial;
            set => cutInteriorMaterial = value;
        }

        public Transform TargetModel
        {
            get => targetModel != null ? targetModel : transform;
            set => targetModel = value;
        }

        private void Awake()
        {
            if (targetModel == null) targetModel = transform;
            CacheOriginalMeshes();
            EnsureInteriorMaterial();
            EnsureKnifeLineRenderer();
            EnsureFingertipCursor();
            EnsurePieceController();
        }

        private void OnDisable()
        {
            ClearTrailAndCursorImmediate();
            CleanupRuntimeObjects(immediate: false);
        }

        private void OnDestroy()
        {
            ClearTrailAndCursorImmediate();
            CleanupRuntimeObjects(immediate: false);
            if (knifeLineMaterial != null)
            {
                Destroy(knifeLineMaterial);
                knifeLineMaterial = null;
            }
            if (fingertipCursorMaterial != null)
            {
                Destroy(fingertipCursorMaterial);
                fingertipCursorMaterial = null;
            }
            if (fingertipCursorObj != null)
            {
                Destroy(fingertipCursorObj);
                fingertipCursorObj = null;
            }
            if (runtimeInteriorMaterial != null)
            {
                Destroy(runtimeInteriorMaterial);
                runtimeInteriorMaterial = null;
            }
        }

        private void Update()
        {
            HandleKeyboardAndMouseInput();
            CheckTrailWatchdog();
            UpdateFingertipCursorTransform();
            UpdateSeparationAnimation();
            UpdateKnifeTrailFade();
        }

        /// <summary>
        /// Receives live 1-finger KNIFE_TRAIL coordinates (0..1, top-down image space) over UDP 5052.
        /// Displays the cyan fingertip dot while active=true and draws the cut line only while swiping=true.
        /// </summary>
        public void UpdateKnifeTrail(float normX, float normY, bool active, bool swiping = false)
        {
            EnsureKnifeLineRenderer();
            EnsureFingertipCursor();

            if (!active)
            {
                ClearTrailAndCursorImmediate(preserveCutFlash: true);
                return;
            }

            if (!IsFinite(normX) || !IsFinite(normY)) return;

            float cx = Mathf.Clamp01(normX);
            float cy = Mathf.Clamp01(normY);
            Vector2 currentNorm = new Vector2(cx, cy);

            lastTrailPacketTime = Time.unscaledTime;
            knifeTrailWatchdogActive = !mouseDragActive;

            Vector3 cursorWorld = ViewportTopDownToHeartDepthWorldPoint(cx, cy);
            cursorTargetWorldPos = cursorWorld;
            bool wasVisible = cursorVisible;
            cursorVisible = true;
            cursorSwiping = swiping;
            if (fingertipCursorObj != null)
            {
                if (!wasVisible || !hasCursorTargetPos)
                {
                    fingertipCursorObj.transform.position = cursorWorld;
                }
                UpdateFingertipCursorVisuals();
                if (!fingertipCursorObj.activeSelf)
                {
                    fingertipCursorObj.SetActive(true);
                }
            }
            hasCursorTargetPos = true;

            bool jumped = hasLastTrailNorm && Vector2.Distance(currentNorm, lastTrailNormPos) > maxTrailJumpNormalized;
            lastTrailNormPos = currentNorm;
            hasLastTrailNorm = true;

            if (jumped)
            {
                worldTrailPoints.Clear();
                isFadingTrail = false;
                isCutFlashActive = false;
                if (mouseDragActive)
                {
                    mouseStartTopDown = currentNorm;
                    mouseLastTopDown = currentNorm;
                }
                RefreshLineRenderer();
                return;
            }

            if (!swiping)
            {
                if (!isFadingTrail && worldTrailPoints.Count > 0)
                {
                    worldTrailPoints.Clear();
                    RefreshLineRenderer();
                }
                return;
            }

            if (worldTrailPoints.Count == 0 || Vector3.SqrMagnitude(cursorWorld - worldTrailPoints[worldTrailPoints.Count - 1]) > 1e-5f)
            {
                worldTrailPoints.Add(cursorWorld);
                if (worldTrailPoints.Count > maxTrailPoints)
                {
                    worldTrailPoints.RemoveAt(0);
                }
            }

            isFadingTrail = false;
            isCutFlashActive = false;
            trailFadeTimer = 0f;
            SetKnifeLineAlpha(1f);
            RefreshLineRenderer();
        }

        /// <summary>
        /// Converts a 2D top-down viewport swipe (0..1) into an exact 3D cutting plane passing through
        /// the Heart's center depth and physically splits any intersecting Heart pieces into solid capped halves.
        /// </summary>
        public bool SliceByViewportLine(float startX, float startY, float endX, float endY)
        {
            if (!IsFinite(startX) || !IsFinite(startY) || !IsFinite(endX) || !IsFinite(endY))
            {
                ClearTrailAndCursorImmediate();
                return false;
            }

            startX = Mathf.Clamp01(startX);
            startY = Mathf.Clamp01(startY);
            endX = Mathf.Clamp01(endX);
            endY = Mathf.Clamp01(endY);

            Camera cam = ResolveCamera();
            if (cam == null) return false;

            hasLastTrailNorm = false;
            knifeTrailWatchdogActive = false;

            float swipeLen = Mathf.Sqrt((endX - startX) * (endX - startX) + (endY - startY) * (endY - startY));
            if (swipeLen < 0.035f)
            {
                ClearTrailAndCursorImmediate();
                return false;
            }

            if (!IsApplyingRemoteSync)
            {
                Vector4 currentEndpoints = new Vector4(startX, startY, endX, endY);
                if ((Time.unscaledTime - lastViewportCutTime) < 0.20f &&
                    Vector4.Distance(currentEndpoints, lastViewportCutEndpoints) < 0.02f)
                {
                    return false;
                }
                lastViewportCutTime = Time.unscaledTime;
                lastViewportCutEndpoints = currentEndpoints;
            }

            Vector3 worldStart = ViewportTopDownToHeartDepthWorldPoint(startX, startY);
            Vector3 worldEnd = ViewportTopDownToHeartDepthWorldPoint(endX, endY);
            Vector3 swipeVector = worldEnd - worldStart;
            if (swipeVector.sqrMagnitude < 1e-6f) return false;

            Vector3 planeNormal = Vector3.Cross(swipeVector, cam.transform.forward).normalized;
            if (planeNormal.sqrMagnitude < 1e-6f) return false;

            Vector3 planePoint = (worldStart + worldEnd) * 0.5f;

            bool split = SliceByWorldPlane(planePoint, planeNormal);
            if (split)
            {
                ShowInstantCutLine(startX, startY, endX, endY);
                BeginTrailFade();
            }
            else if (!isFadingTrail)
            {
                worldTrailPoints.Clear();
                RefreshLineRenderer();
            }

            return split;
        }

        /// <summary>
        /// Physically splits all intersecting Heart pieces along the specified world-space plane.
        /// </summary>
        public bool SliceByWorldPlane(Vector3 worldPlanePoint, Vector3 worldPlaneNormal)
        {
            if (!IsFinite(worldPlanePoint) || !IsFinite(worldPlaneNormal) || worldPlaneNormal.sqrMagnitude < 1e-8f)
            {
                return false;
            }

            if (resetCoroutine != null)
            {
                StopCoroutine(resetCoroutine);
                resetCoroutine = null;
            }

            CacheOriginalMeshes();
            if (originalEntries.Count == 0)
            {
                Debug.LogWarning("[MeshKnifeSlicer] No readable Heart MeshFilter found to slice.");
                return false;
            }

            EnsureInteriorMaterial();
            EnsureSlicedPiecesRoot();
            EnsurePieceController();

            if (activePieces.Count == 0)
            {
                SpawnInitialPiecesFromOriginal();
            }

            if (activePieces.Count >= maxPieces)
            {
                Debug.Log($"[MeshKnifeSlicer] Reached maxPieces limit ({maxPieces}). Press 'R' to reset.");
                return false;
            }

            Vector3 unitWorldNormal = worldPlaneNormal.normalized;
            List<ActivePiece> nextPieces = new List<ActivePiece>(activePieces.Count + 4);
            bool anySplit = false;

            for (int i = 0; i < activePieces.Count; i++)
            {
                ActivePiece piece = activePieces[i];
                if (piece == null || piece.runtimeMesh == null || piece.filter == null) continue;

                bool canAddAnotherPiece = (nextPieces.Count + (activePieces.Count - i) + 1) <= maxPieces;
                if (!canAddAnotherPiece ||
                    piece.runtimeMesh.vertexCount < 4 ||
                    piece.renderer == null ||
                    !piece.renderer.enabled ||
                    piece.renderer.bounds.size.magnitude < minPieceDiagonal ||
                    !WorldBoundsStraddlesPlane(piece.renderer.bounds, worldPlanePoint, unitWorldNormal))
                {
                    nextPieces.Add(piece);
                    continue;
                }

                Transform pt = piece.gameObject.transform;
                Vector3 localPoint = pt.InverseTransformPoint(worldPlanePoint);
                Vector3 localNormal = pt.localToWorldMatrix.transpose.MultiplyVector(unitWorldNormal).normalized;
                if (localNormal.sqrMagnitude < 1e-6f)
                {
                    localNormal = pt.InverseTransformDirection(unitWorldNormal).normalized;
                }

                if (!MeshStraddlesPlane(piece.runtimeMesh, localPoint, localNormal))
                {
                    nextPieces.Add(piece);
                    continue;
                }

                if (SplitMeshSolid(
                    piece.runtimeMesh,
                    localPoint,
                    localNormal,
                    out Mesh posMesh,
                    out Mesh negMesh))
                {
                    Vector3 posLocalCenter = RecenterMeshVertices(posMesh);
                    Vector3 negLocalCenter = RecenterMeshVertices(negMesh);

                    Vector3 worldDeltaInRoot = slicedPiecesRoot.InverseTransformDirection(unitWorldNormal * separationDistance);

                    Vector3 posCurrLocalPos = pt.localPosition + pt.localRotation * Vector3.Scale(pt.localScale, posLocalCenter);
                    Vector3 posRestLocalPos = piece.restLocalPosition + piece.restLocalRotation * Vector3.Scale(piece.restLocalScale, posLocalCenter);

                    Vector3 negCurrLocalPos = pt.localPosition + pt.localRotation * Vector3.Scale(pt.localScale, negLocalCenter);
                    Vector3 negRestLocalPos = piece.restLocalPosition + piece.restLocalRotation * Vector3.Scale(piece.restLocalScale, negLocalCenter);

                    ActivePiece posPiece = CreateRuntimePiece(
                        name: $"{piece.gameObject.name}_P",
                        mesh: posMesh,
                        exteriorMat: piece.exteriorMaterial,
                        restLocalPos: posRestLocalPos,
                        restLocalRot: piece.restLocalRotation,
                        restLocalScale: piece.restLocalScale,
                        currLocalPos: posCurrLocalPos,
                        currLocalRot: pt.localRotation,
                        currLocalScale: pt.localScale,
                        targetLocalPos: posCurrLocalPos + worldDeltaInRoot);

                    ActivePiece negPiece = CreateRuntimePiece(
                        name: $"{piece.gameObject.name}_N",
                        mesh: negMesh,
                        exteriorMat: piece.exteriorMaterial,
                        restLocalPos: negRestLocalPos,
                        restLocalRot: piece.restLocalRotation,
                        restLocalScale: piece.restLocalScale,
                        currLocalPos: negCurrLocalPos,
                        currLocalRot: pt.localRotation,
                        currLocalScale: pt.localScale,
                        targetLocalPos: negCurrLocalPos - worldDeltaInRoot);

                    nextPieces.Add(posPiece);
                    nextPieces.Add(negPiece);

                    DestroyPiece(piece);
                    anySplit = true;
                }
                else
                {
                    nextPieces.Add(piece);
                }
            }

            if (anySplit)
            {
                SetOriginalRenderersVisible(false);
                activePieces.Clear();
                activePieces.AddRange(nextPieces);
                separationAnimElapsed = 0f;
                isAnimatingSeparation = true;
                NotifyPieceController();
                if (!IsApplyingRemoteSync)
                {
                    OnWorldSliceExecuted?.Invoke(worldPlanePoint, unitWorldNormal);
                }
                Debug.Log($"<color=#22D3EE>[MeshKnifeSlicer]</color> Physical cut completed -> {activePieces.Count} solid piece(s). Press R to reset.");
            }
            else if (activePieces.Count > 0 && originalEntries[0].renderer != null && originalEntries[0].renderer.enabled)
            {
                // Revert temporary clone if first swipe missed the heart volume cleanly
                CleanupRuntimeObjects(immediate: false);
                SetOriginalRenderersVisible(true);
                NotifyPieceController();
            }

            return anySplit;
        }

        /// <summary>
        /// Applies an authoritative remote slice plane received over LAN sync without echoing local slice events.
        /// </summary>
        public bool ApplyRemoteSliceWorldPlane(Vector3 worldPlanePoint, Vector3 worldPlaneNormal, bool immediateSeparation = false)
        {
            bool prev = IsApplyingRemoteSync;
            IsApplyingRemoteSync = true;
            try
            {
                bool split = SliceByWorldPlane(worldPlanePoint, worldPlaneNormal);
                if (split && immediateSeparation)
                {
                    FinishSeparationImmediate();
                }
                return split;
            }
            finally
            {
                IsApplyingRemoteSync = prev;
            }
        }

        /// <summary>
        /// Immediately completes any pending SmoothStep half-separation animation.
        /// </summary>
        public void FinishSeparationImmediate()
        {
            if (!isAnimatingSeparation && separationAnimElapsed >= 1f) return;

            isAnimatingSeparation = false;
            separationAnimElapsed = 1f;
            for (int i = 0; i < activePieces.Count; i++)
            {
                ActivePiece p = activePieces[i];
                if (p == null || p.gameObject == null) continue;
                p.gameObject.transform.localPosition = p.animTargetLocalPos;
            }
        }

        /// <summary>
        /// Applies an authoritative remote heart reset without echoing OnHeartReset.
        /// </summary>
        public void ApplyRemoteResetHeart(bool immediate = false)
        {
            bool prev = IsApplyingRemoteSync;
            IsApplyingRemoteSync = true;
            try
            {
                if (immediate)
                {
                    if (resetCoroutine != null)
                    {
                        StopCoroutine(resetCoroutine);
                        resetCoroutine = null;
                    }
                    isAnimatingSeparation = false;
                    ClearTrailAndCursorImmediate();
                    pieceController?.ResetSelectionAndIsolation();
                    CleanupRuntimeObjects(immediate: false);
                    SetOriginalRenderersVisible(true);
                    NotifyPieceController();
                }
                else
                {
                    ResetHeart();
                }
            }
            finally
            {
                IsApplyingRemoteSync = prev;
            }
        }

        /// <summary>
        /// Applies smoothly interpolated or snapped remote local transforms to currently active sliced pieces.
        /// </summary>
        public void ApplyRemotePieceTransform(int pieceIndex, Vector3 localPosition, Quaternion localRotation, Vector3 localScale, float lerpAlpha)
        {
            if (pieceIndex < 0 || pieceIndex >= activePieces.Count) return;
            ActivePiece piece = activePieces[pieceIndex];
            if (piece == null || piece.gameObject == null) return;
            if (!IsFinite(localPosition) || !IsFinite(localRotation) || !IsFinite(localScale)) return;

            Transform tr = piece.gameObject.transform;
            Quaternion safeRot = NormalizeSafe(localRotation);
            Vector3 safeScale = new Vector3(
                Mathf.Clamp(localScale.x, 0.05f, 20f),
                Mathf.Clamp(localScale.y, 0.05f, 20f),
                Mathf.Clamp(localScale.z, 0.05f, 20f));

            if (isAnimatingSeparation)
            {
                isAnimatingSeparation = false;
                separationAnimElapsed = 1f;
            }

            if (lerpAlpha >= 0.999f)
            {
                tr.localPosition = localPosition;
                tr.localRotation = safeRot;
                tr.localScale = safeScale;
            }
            else
            {
                float a = Mathf.Clamp01(lerpAlpha);
                tr.localPosition = Vector3.Lerp(tr.localPosition, localPosition, a);
                tr.localRotation = Quaternion.Normalize(Quaternion.Slerp(tr.localRotation, safeRot, a));
                tr.localScale = Vector3.Lerp(tr.localScale, safeScale, a);
            }
        }

        /// <summary>
        /// Smoothly rejoins all moved/rotated/scaled sliced halves back to their original anatomical transforms,
        /// frees runtime meshes, and restores the pristine uncut Heart mesh.
        /// </summary>
        public void ResetHeart()
        {
            ClearTrailAndCursorImmediate();
            pieceController?.ResetSelectionAndIsolation();
            if (!IsApplyingRemoteSync)
            {
                OnHeartReset?.Invoke();
            }
            if (activePieces.Count == 0)
            {
                SetOriginalRenderersVisible(true);
                return;
            }

            if (resetCoroutine != null)
            {
                StopCoroutine(resetCoroutine);
            }
            resetCoroutine = StartCoroutine(AnimateResetAndRestoreRoutine());
        }

        private IEnumerator AnimateResetAndRestoreRoutine()
        {
            isAnimatingSeparation = false;
            int count = activePieces.Count;
            Vector3[] startPos = new Vector3[count];
            Quaternion[] startRot = new Quaternion[count];
            Vector3[] startScale = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                ActivePiece p = activePieces[i];
                if (p != null && p.gameObject != null)
                {
                    startPos[i] = p.gameObject.transform.localPosition;
                    startRot[i] = p.gameObject.transform.localRotation;
                    startScale[i] = p.gameObject.transform.localScale;
                }
            }

            const float rejoinDuration = 0.24f;
            float elapsed = 0f;
            while (elapsed < rejoinDuration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(elapsed / rejoinDuration));
                for (int i = 0; i < count; i++)
                {
                    ActivePiece p = activePieces[i];
                    if (p == null || p.gameObject == null) continue;
                    Transform tr = p.gameObject.transform;
                    tr.localPosition = Vector3.Lerp(startPos[i], p.restLocalPosition, t);
                    tr.localRotation = Quaternion.Slerp(startRot[i], p.restLocalRotation, t);
                    tr.localScale = Vector3.Lerp(startScale[i], p.restLocalScale, t);
                }
                yield return null;
            }

            CleanupRuntimeObjects(immediate: false);
            SetOriginalRenderersVisible(true);
            NotifyPieceController();
            BeginTrailFade();
            resetCoroutine = null;
            Debug.Log("<color=#00FFB4>[MeshKnifeSlicer]</color> Heart restored to full uncut state.");
        }

        private void HandleKeyboardAndMouseInput()
        {
            if (WasKeyPressedThisFrame(Key.R, KeyCode.R))
            {
                ResetHeart();
            }

            bool shiftHeld = IsKeyHeld(Key.LeftShift, KeyCode.LeftShift) || IsKeyHeld(Key.RightShift, KeyCode.RightShift);
            bool mousePressedThisFrame = WasMouseLeftPressedThisFrame();
            bool mouseHeld = IsMouseLeftHeld();
            bool mouseReleasedThisFrame = WasMouseLeftReleasedThisFrame();

            Vector2 pointerTopDown = GetMouseTopDownNormalized();

            if (shiftHeld && mousePressedThisFrame)
            {
                mouseDragActive = true;
                mouseStartTopDown = pointerTopDown;
                mouseLastTopDown = pointerTopDown;
                worldTrailPoints.Clear();
                hasLastTrailNorm = false;
                UpdateKnifeTrail(pointerTopDown.x, pointerTopDown.y, true, true);
            }
            else if (mouseDragActive && mouseHeld)
            {
                mouseLastTopDown = pointerTopDown;
                UpdateKnifeTrail(pointerTopDown.x, pointerTopDown.y, true, true);
            }
            else if (mouseDragActive && (mouseReleasedThisFrame || !mouseHeld))
            {
                mouseDragActive = false;
                HideFingertipCursor();
                Vector2 endPt = pointerTopDown.sqrMagnitude > 0f ? pointerTopDown : mouseLastTopDown;
                SliceByViewportLine(mouseStartTopDown.x, mouseStartTopDown.y, endPt.x, endPt.y);
            }
        }

        private void CheckTrailWatchdog()
        {
            if (mouseDragActive || !knifeTrailWatchdogActive) return;

            if (Time.unscaledTime - lastTrailPacketTime >= trailWatchdogTimeout)
            {
                ClearTrailAndCursorImmediate();
            }
        }

        private void UpdateFingertipCursorTransform()
        {
            if (!cursorVisible || fingertipCursorObj == null || !fingertipCursorObj.activeSelf) return;

            float t = 1f - Mathf.Exp(-Mathf.Max(1f, cursorFollowSpeed) * Time.deltaTime);
            fingertipCursorObj.transform.position = Vector3.Lerp(fingertipCursorObj.transform.position, cursorTargetWorldPos, t);
            UpdateFingertipCursorVisuals();
        }

        private void UpdateFingertipCursorVisuals()
        {
            if (fingertipCursorObj == null) return;

            float pulse = cursorSwiping
                ? cursorSwipeScaleMultiplier + Mathf.Sin(Time.unscaledTime * 18f) * 0.08f
                : 1f;
            float worldDiameter = cursorWorldDiameter * pulse;

            Transform parent = fingertipCursorObj.transform.parent;
            if (parent == null)
            {
                fingertipCursorObj.transform.localScale = Vector3.one * worldDiameter;
            }
            else
            {
                Vector3 ps = parent.lossyScale;
                fingertipCursorObj.transform.localScale = new Vector3(
                    worldDiameter / Mathf.Max(1e-4f, Mathf.Abs(ps.x)),
                    worldDiameter / Mathf.Max(1e-4f, Mathf.Abs(ps.y)),
                    worldDiameter / Mathf.Max(1e-4f, Mathf.Abs(ps.z))
                );
            }

            if (fingertipCursorMaterial != null)
            {
                Color c = cursorSwiping ? cursorSwipeColor : cursorHoverColor;
                if (fingertipCursorMaterial.HasProperty("_BaseColor")) fingertipCursorMaterial.SetColor("_BaseColor", c);
                if (fingertipCursorMaterial.HasProperty("_Color")) fingertipCursorMaterial.SetColor("_Color", c);
            }
        }

        private void ClearTrailAndCursorImmediate(bool preserveCutFlash = false)
        {
            knifeTrailWatchdogActive = false;
            hasLastTrailNorm = false;

            if (!(preserveCutFlash && isCutFlashActive && isFadingTrail))
            {
                isFadingTrail = false;
                isCutFlashActive = false;
                trailFadeTimer = 0f;
                worldTrailPoints.Clear();

                if (knifeLineRenderer != null)
                {
                    knifeLineRenderer.positionCount = 0;
                    knifeLineRenderer.enabled = false;
                }
            }

            HideFingertipCursor();
        }

        private void HideFingertipCursor()
        {
            cursorVisible = false;
            cursorSwiping = false;
            hasCursorTargetPos = false;
            if (fingertipCursorObj != null && fingertipCursorObj.activeSelf)
            {
                fingertipCursorObj.SetActive(false);
            }
        }

        private void UpdateSeparationAnimation()
        {
            if (!isAnimatingSeparation) return;

            separationAnimElapsed += Time.deltaTime;
            float u = separationDuration > 1e-4f ? Mathf.Clamp01(separationAnimElapsed / separationDuration) : 1f;
            float eased = Mathf.SmoothStep(0f, 1f, u);

            for (int i = 0; i < activePieces.Count; i++)
            {
                ActivePiece p = activePieces[i];
                if (p == null || p.gameObject == null) continue;
                p.gameObject.transform.localPosition = Vector3.Lerp(p.animStartLocalPos, p.animTargetLocalPos, eased);
            }

            if (u >= 1f)
            {
                isAnimatingSeparation = false;
            }
        }

        private void UpdateKnifeTrailFade()
        {
            if (!isFadingTrail || knifeLineRenderer == null) return;

            trailFadeTimer += Time.deltaTime;
            float u = cutLineFadeDuration > 1e-4f ? Mathf.Clamp01(trailFadeTimer / cutLineFadeDuration) : 1f;
            float alpha = 1f - u;
            SetKnifeLineAlpha(alpha);

            if (u >= 1f)
            {
                isFadingTrail = false;
                isCutFlashActive = false;
                worldTrailPoints.Clear();
                knifeLineRenderer.positionCount = 0;
                knifeLineRenderer.enabled = false;
            }
        }

        private void ShowInstantCutLine(float x0, float y0, float x1, float y1)
        {
            EnsureKnifeLineRenderer();
            worldTrailPoints.Clear();
            worldTrailPoints.Add(ViewportTopDownToHeartDepthWorldPoint(x0, y0));
            worldTrailPoints.Add(ViewportTopDownToHeartDepthWorldPoint(x1, y1));
            isCutFlashActive = true;
            SetKnifeLineAlpha(1f);
            RefreshLineRenderer();
        }

        private void BeginTrailFade()
        {
            if (worldTrailPoints.Count == 0 && knifeLineRenderer != null)
            {
                knifeLineRenderer.enabled = false;
                return;
            }
            isFadingTrail = true;
            trailFadeTimer = 0f;
        }

        private void RefreshLineRenderer()
        {
            if (knifeLineRenderer == null) return;
            knifeLineRenderer.enabled = worldTrailPoints.Count > 0;
            knifeLineRenderer.positionCount = worldTrailPoints.Count;
            if (worldTrailPoints.Count > 0)
            {
                knifeLineRenderer.SetPositions(worldTrailPoints.ToArray());
            }
        }

        private void SetKnifeLineAlpha(float alpha)
        {
            if (knifeLineRenderer == null) return;
            Color c = isCutFlashActive ? cutFlashColor : cutLineColor;
            c.a = Mathf.Clamp01(alpha);
            knifeLineRenderer.startColor = c;
            knifeLineRenderer.endColor = isCutFlashActive ? c : new Color(c.r, c.g, c.b, c.a * 0.65f);
            if (knifeLineMaterial != null && knifeLineMaterial.HasProperty("_BaseColor"))
            {
                knifeLineMaterial.SetColor("_BaseColor", c);
            }
        }

        private Vector3 ViewportTopDownToHeartDepthWorldPoint(float normX, float normY)
        {
            Camera cam = ResolveCamera();
            if (cam == null) return Vector3.zero;
            Bounds bounds = ComputeActiveWorldBounds();
            float depthToHeart = Mathf.Max(0.2f, Vector3.Dot(bounds.center - cam.transform.position, cam.transform.forward));
            return cam.ViewportToWorldPoint(new Vector3(Mathf.Clamp01(normX), 1f - Mathf.Clamp01(normY), depthToHeart));
        }

        private static bool IsIgnoredHelperOrProceduralTransform(Transform candidate, Transform stopRoot)
        {
            Transform curr = candidate;
            while (curr != null)
            {
                string objName = curr.name;
                if (objName.StartsWith("ExplodedParts_Procedural", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("SlicedPiecesRoot", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("SlicePlane", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("SliceHandle", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("HoloProjector", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("KnifeTrailLine", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("KnifeFingertipCursor", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("RemoteDoctorLaserPointer", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("HeartPiece", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                if (curr == stopRoot) break;
                curr = curr.parent;
            }
            return false;
        }

        private void CacheOriginalMeshes()
        {
            if (originalEntries.Count > 0) return;

            Transform root = TargetModel;
            if (root == null) return;

            List<OriginalMeshEntry> activeEntries = new List<OriginalMeshEntry>(4);
            List<OriginalMeshEntry> fallbackEntries = new List<OriginalMeshEntry>(4);

            foreach (MeshFilter mf in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf == null || mf.sharedMesh == null) continue;
                if (IsIgnoredHelperOrProceduralTransform(mf.transform, root)) continue;

                MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                if (mr == null) continue;

                OriginalMeshEntry entry = new OriginalMeshEntry
                {
                    filter = mf,
                    renderer = mr,
                    sharedMesh = mf.sharedMesh,
                    exteriorMaterial = mr.sharedMaterial
                };

                if (mf.gameObject.activeInHierarchy && mr.enabled)
                {
                    activeEntries.Add(entry);
                }
                else
                {
                    fallbackEntries.Add(entry);
                }
            }

            List<OriginalMeshEntry> chosen = activeEntries.Count > 0 ? activeEntries : fallbackEntries;
            originalEntries.AddRange(chosen);
        }

        private void SpawnInitialPiecesFromOriginal()
        {
            List<OriginalMeshEntry> validEntries = new List<OriginalMeshEntry>(originalEntries.Count);
            for (int i = 0; i < originalEntries.Count; i++)
            {
                OriginalMeshEntry entry = originalEntries[i];
                if (entry.sharedMesh == null || !entry.sharedMesh.isReadable)
                {
                    Debug.LogError($"[MeshKnifeSlicer] Mesh '{entry.sharedMesh?.name}' is not Read/Write enabled! Run HoloMed -> Organ Slicer -> Setup Knife Slicer.");
                    continue;
                }
                validEntries.Add(entry);
            }

            if (validEntries.Count == 0) return;

            // Enforce 1 unified root piece even if multiple child MeshFilters exist, guaranteeing 1 cut = max 2 pieces
            if (validEntries.Count == 1)
            {
                OriginalMeshEntry entry = validEntries[0];
                Mesh clone = Instantiate(entry.sharedMesh);
                clone.name = $"{entry.sharedMesh.name}_Piece";

                Vector3 centerOffset = RecenterMeshVertices(clone);

                Vector3 localPosInRoot = slicedPiecesRoot.InverseTransformPoint(entry.filter.transform.position);
                Quaternion localRotInRoot = Quaternion.Inverse(slicedPiecesRoot.rotation) * entry.filter.transform.rotation;
                Vector3 localScaleInRoot = entry.filter.transform.lossyScale;
                Vector3 parentLossy = slicedPiecesRoot.lossyScale;
                localScaleInRoot = new Vector3(
                    Mathf.Abs(parentLossy.x) > 1e-5f ? localScaleInRoot.x / parentLossy.x : 1f,
                    Mathf.Abs(parentLossy.y) > 1e-5f ? localScaleInRoot.y / parentLossy.y : 1f,
                    Mathf.Abs(parentLossy.z) > 1e-5f ? localScaleInRoot.z / parentLossy.z : 1f
                );

                Vector3 centeredPos = localPosInRoot + localRotInRoot * Vector3.Scale(localScaleInRoot, centerOffset);

                ActivePiece piece = CreateRuntimePiece(
                    name: "HeartPiece",
                    mesh: clone,
                    exteriorMat: entry.exteriorMaterial,
                    restLocalPos: centeredPos,
                    restLocalRot: localRotInRoot,
                    restLocalScale: localScaleInRoot,
                    currLocalPos: centeredPos,
                    currLocalRot: localRotInRoot,
                    currLocalScale: localScaleInRoot,
                    targetLocalPos: centeredPos);

                activePieces.Add(piece);
                return;
            }

            Mesh unifiedMesh = BuildUnifiedMeshInRootSpace(validEntries, slicedPiecesRoot);
            Vector3 unifiedCenter = RecenterMeshVertices(unifiedMesh);
            ActivePiece unifiedPiece = CreateRuntimePiece(
                name: "HeartPiece",
                mesh: unifiedMesh,
                exteriorMat: validEntries[0].exteriorMaterial,
                restLocalPos: unifiedCenter,
                restLocalRot: Quaternion.identity,
                restLocalScale: Vector3.one,
                currLocalPos: unifiedCenter,
                currLocalRot: Quaternion.identity,
                currLocalScale: Vector3.one,
                targetLocalPos: unifiedCenter);
            activePieces.Add(unifiedPiece);
        }

        private static Mesh BuildUnifiedMeshInRootSpace(List<OriginalMeshEntry> entries, Transform rootSpace)
        {
            List<Vector3> verts = new List<Vector3>(65536);
            List<Vector3> norms = new List<Vector3>(65536);
            List<Vector2> uvs = new List<Vector2>(65536);
            List<int> tris = new List<int>(131072);

            Matrix4x4 worldToRoot = rootSpace.worldToLocalMatrix;
            for (int e = 0; e < entries.Count; e++)
            {
                OriginalMeshEntry entry = entries[e];
                Mesh src = entry.sharedMesh;
                Matrix4x4 toRoot = worldToRoot * entry.filter.transform.localToWorldMatrix;
                Matrix4x4 normToRoot = toRoot.inverse.transpose;

                Vector3[] sVerts = src.vertices;
                Vector3[] sNorms = src.normals;
                Vector2[] sUvs = src.uv;
                bool hasNorm = sNorms != null && sNorms.Length == sVerts.Length;
                bool hasUv = sUvs != null && sUvs.Length == sVerts.Length;
                int baseOffset = verts.Count;

                for (int i = 0; i < sVerts.Length; i++)
                {
                    verts.Add(toRoot.MultiplyPoint3x4(sVerts[i]));
                    Vector3 n = hasNorm ? normToRoot.MultiplyVector(sNorms[i]).normalized : Vector3.up;
                    norms.Add(n.sqrMagnitude > 1e-8f ? n : Vector3.up);
                    uvs.Add(hasUv ? sUvs[i] : Vector2.zero);
                }

                for (int sm = 0; sm < src.subMeshCount; sm++)
                {
                    int[] smTris = src.GetTriangles(sm);
                    for (int t = 0; t < smTris.Length; t++)
                    {
                        tris.Add(baseOffset + smTris[t]);
                    }
                }
            }

            Mesh unified = new Mesh();
            unified.name = "HeartUnified_Piece";
            unified.indexFormat = verts.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            unified.SetVertices(verts);
            unified.SetNormals(norms);
            unified.SetUVs(0, uvs);
            unified.SetIndices(tris, MeshTopology.Triangles, 0);
            unified.RecalculateBounds();
            return unified;
        }

        private ActivePiece CreateRuntimePiece(
            string name,
            Mesh mesh,
            Material exteriorMat,
            Vector3 restLocalPos,
            Quaternion restLocalRot,
            Vector3 restLocalScale,
            Vector3 currLocalPos,
            Quaternion currLocalRot,
            Vector3 currLocalScale,
            Vector3 targetLocalPos)
        {
            GameObject go = new GameObject(name);
            go.transform.SetParent(slicedPiecesRoot, false);
            go.transform.localPosition = currLocalPos;
            go.transform.localRotation = currLocalRot;
            go.transform.localScale = currLocalScale;

            MeshFilter mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;

            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            if (mesh.subMeshCount > 1 && cutInteriorMaterial != null)
            {
                mr.sharedMaterials = new[] { exteriorMat, cutInteriorMaterial };
            }
            else if (exteriorMat != null)
            {
                mr.sharedMaterials = new[] { exteriorMat };
            }

            // Lightweight BoxCollider for instant zero-lag raycast piece selection (never MeshCollider)
            BoxCollider boxCol = go.AddComponent<BoxCollider>();
            Bounds meshBounds = mesh.bounds;
            boxCol.center = meshBounds.center;
            boxCol.size = Vector3.Max(meshBounds.size, Vector3.one * 0.02f);

            return new ActivePiece
            {
                gameObject = go,
                filter = mf,
                renderer = mr,
                collider = boxCol,
                runtimeMesh = mesh,
                exteriorMaterial = exteriorMat,
                restLocalPosition = restLocalPos,
                restLocalRotation = restLocalRot,
                restLocalScale = restLocalScale,
                animStartLocalPos = currLocalPos,
                animTargetLocalPos = targetLocalPos
            };
        }

        private static Vector3 RecenterMeshVertices(Mesh mesh)
        {
            if (mesh == null) return Vector3.zero;
            mesh.RecalculateBounds();
            Vector3 center = mesh.bounds.center;
            if (center.sqrMagnitude <= 1e-10f) return Vector3.zero;

            Vector3[] verts = mesh.vertices;
            for (int i = 0; i < verts.Length; i++)
            {
                verts[i] -= center;
            }
            mesh.vertices = verts;
            mesh.RecalculateBounds();
            return center;
        }

        public List<GameObject> GetActivePieceGameObjects()
        {
            List<GameObject> list = new List<GameObject>(activePieces.Count);
            for (int i = 0; i < activePieces.Count; i++)
            {
                if (activePieces[i] != null && activePieces[i].gameObject != null)
                {
                    list.Add(activePieces[i].gameObject);
                }
            }
            return list;
        }

        public bool TryGetSlicedPieceRoot(Transform candidate, out Transform pieceRoot)
        {
            pieceRoot = null;
            if (candidate == null || activePieces.Count == 0) return false;

            for (int i = 0; i < activePieces.Count; i++)
            {
                ActivePiece p = activePieces[i];
                if (p == null || p.gameObject == null) continue;
                Transform pt = p.gameObject.transform;
                if (candidate == pt || candidate.IsChildOf(pt))
                {
                    pieceRoot = pt;
                    return true;
                }
            }
            return false;
        }

        private void EnsurePieceController()
        {
            if (pieceController == null && TargetModel != null)
            {
                pieceController = TargetModel.GetComponent<SlicedPieceController>()
                                  ?? GetComponent<SlicedPieceController>()
                                  ?? TargetModel.gameObject.AddComponent<SlicedPieceController>();
            }
            if (pieceController != null)
            {
                pieceController.KnifeSlicer = this;
            }
        }

        private void NotifyPieceController()
        {
            EnsurePieceController();
            pieceController?.OnPiecesChanged(GetActivePieceGameObjects());
        }

        private void EnsureSlicedPiecesRoot()
        {
            if (slicedPiecesRoot != null) return;
            GameObject rootObj = new GameObject("SlicedPiecesRoot");
            rootObj.transform.SetParent(TargetModel, false);
            rootObj.transform.localPosition = Vector3.zero;
            rootObj.transform.localRotation = Quaternion.identity;
            rootObj.transform.localScale = Vector3.one;
            slicedPiecesRoot = rootObj.transform;
        }

        private void CleanupRuntimeObjects(bool immediate)
        {
            for (int i = 0; i < activePieces.Count; i++)
            {
                DestroyPiece(activePieces[i], immediate);
            }
            activePieces.Clear();

            if (slicedPiecesRoot != null)
            {
                if (immediate) DestroyImmediate(slicedPiecesRoot.gameObject);
                else Destroy(slicedPiecesRoot.gameObject);
                slicedPiecesRoot = null;
            }
        }

        private static void DestroyPiece(ActivePiece piece, bool immediate = false)
        {
            if (piece == null) return;
            if (piece.runtimeMesh != null)
            {
                if (immediate) DestroyImmediate(piece.runtimeMesh);
                else Destroy(piece.runtimeMesh);
                piece.runtimeMesh = null;
            }
            if (piece.gameObject != null)
            {
                if (immediate) DestroyImmediate(piece.gameObject);
                else Destroy(piece.gameObject);
                piece.gameObject = null;
            }
        }

        private void SetOriginalRenderersVisible(bool visible)
        {
            for (int i = 0; i < originalEntries.Count; i++)
            {
                if (originalEntries[i].renderer != null)
                {
                    originalEntries[i].renderer.enabled = visible;
                }
            }
        }

        private void EnsureInteriorMaterial()
        {
            if (cutInteriorMaterial == null)
            {
                Shader urpLit = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
                runtimeInteriorMaterial = new Material(urpLit);
                runtimeInteriorMaterial.name = "HeartCutInterior_Runtime";
                ApplyWarmDoubleSidedSettings(runtimeInteriorMaterial);
                cutInteriorMaterial = runtimeInteriorMaterial;
                return;
            }

            if (Application.isPlaying && runtimeInteriorMaterial == null &&
                cutInteriorMaterial.HasProperty("_Cull") && cutInteriorMaterial.GetFloat("_Cull") > 0.5f)
            {
                runtimeInteriorMaterial = new Material(cutInteriorMaterial);
                runtimeInteriorMaterial.name = $"{cutInteriorMaterial.name}_DoubleSidedRuntime";
                ApplyWarmDoubleSidedSettings(runtimeInteriorMaterial);
                cutInteriorMaterial = runtimeInteriorMaterial;
            }
        }

        private static void ApplyWarmDoubleSidedSettings(Material mat)
        {
            if (mat == null) return;
            Color warmCrimson = new Color(0.56f, 0.08f, 0.10f, 1f);
            Color warmSubsurfaceGlow = new Color(0.18f, 0.025f, 0.032f, 1f);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", warmCrimson);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", warmCrimson);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0.35f);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0.0f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0.0f);
            if (mat.HasProperty("_EmissionColor"))
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", warmSubsurfaceGlow);
            }
        }

        private void EnsureKnifeLineRenderer()
        {
            if (knifeLineRenderer != null) return;
            GameObject lineObj = new GameObject("KnifeTrailLine", typeof(LineRenderer));
            lineObj.transform.SetParent(TargetModel, false);

            knifeLineRenderer = lineObj.GetComponent<LineRenderer>();
            knifeLineRenderer.useWorldSpace = true;
            knifeLineRenderer.startWidth = cutLineStartWidth;
            knifeLineRenderer.endWidth = cutLineEndWidth;
            knifeLineRenderer.numCapVertices = 4;
            knifeLineRenderer.numCornerVertices = 4;
            knifeLineRenderer.shadowCastingMode = ShadowCastingMode.Off;
            knifeLineRenderer.receiveShadows = false;
            knifeLineRenderer.enabled = false;

            Shader lineShader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Sprites/Default");
            if (lineShader != null)
            {
                knifeLineMaterial = new Material(lineShader);
                if (knifeLineMaterial.HasProperty("_BaseColor")) knifeLineMaterial.SetColor("_BaseColor", cutLineColor);
                knifeLineRenderer.sharedMaterial = knifeLineMaterial;
            }
            SetKnifeLineAlpha(1f);
        }

        private void EnsureFingertipCursor()
        {
            if (fingertipCursorObj != null) return;

            fingertipCursorObj = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            fingertipCursorObj.name = "KnifeFingertipCursor";
            fingertipCursorObj.transform.SetParent(TargetModel, false);

            if (fingertipCursorObj.TryGetComponent<Collider>(out Collider col) && col != null)
            {
                col.enabled = false;
                Destroy(col);
            }

            MeshRenderer mr = fingertipCursorObj.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;

                Shader unlit = Shader.Find("Universal Render Pipeline/Unlit")
                               ?? Shader.Find("Unlit/Color")
                               ?? Shader.Find("Sprites/Default");
                if (unlit != null)
                {
                    fingertipCursorMaterial = new Material(unlit);
                    fingertipCursorMaterial.name = "KnifeFingertipCursor_Mat";
                    if (fingertipCursorMaterial.HasProperty("_BaseColor")) fingertipCursorMaterial.SetColor("_BaseColor", cursorHoverColor);
                    if (fingertipCursorMaterial.HasProperty("_Color")) fingertipCursorMaterial.SetColor("_Color", cursorHoverColor);
                    mr.sharedMaterial = fingertipCursorMaterial;
                }
            }

            UpdateFingertipCursorVisuals();
            fingertipCursorObj.SetActive(false);
        }

        private Bounds ComputeActiveWorldBounds()
        {
            bool hasBounds = false;
            Bounds combined = new Bounds(TargetModel.position, Vector3.one * 0.5f);

            if (activePieces.Count > 0)
            {
                for (int i = 0; i < activePieces.Count; i++)
                {
                    MeshRenderer mr = activePieces[i].renderer;
                    if (mr == null) continue;
                    if (!hasBounds) { combined = mr.bounds; hasBounds = true; }
                    else combined.Encapsulate(mr.bounds);
                }
            }
            else
            {
                for (int i = 0; i < originalEntries.Count; i++)
                {
                    MeshRenderer mr = originalEntries[i].renderer;
                    if (mr == null) continue;
                    if (!hasBounds) { combined = mr.bounds; hasBounds = true; }
                    else combined.Encapsulate(mr.bounds);
                }
            }

            return combined;
        }

        private Camera ResolveCamera()
        {
            return targetCamera != null ? targetCamera : Camera.main;
        }

        private static bool WorldBoundsStraddlesPlane(Bounds worldBounds, Vector3 worldPoint, Vector3 unitWorldNormal)
        {
            Vector3 c = worldBounds.center;
            Vector3 e = worldBounds.extents;
            float centerDist = Vector3.Dot(c - worldPoint, unitWorldNormal);
            float projectedExtent = Mathf.Abs(unitWorldNormal.x * e.x) + Mathf.Abs(unitWorldNormal.y * e.y) + Mathf.Abs(unitWorldNormal.z * e.z);
            return (centerDist - projectedExtent) < -1e-4f && (centerDist + projectedExtent) > 1e-4f;
        }

        private static bool MeshStraddlesPlane(Mesh mesh, Vector3 localPoint, Vector3 localNormal)
        {
            Bounds b = mesh.bounds;
            Vector3 c = b.center;
            Vector3 e = b.extents;
            float centerDist = Vector3.Dot(c - localPoint, localNormal);
            float projectedExtent = Mathf.Abs(localNormal.x * e.x) + Mathf.Abs(localNormal.y * e.y) + Mathf.Abs(localNormal.z * e.z);
            return (centerDist - projectedExtent) < -1e-4f && (centerDist + projectedExtent) > 1e-4f;
        }

        private readonly struct BoundarySegment
        {
            public readonly int splitIdA;
            public readonly int splitIdB;
            public readonly Vector3 posA;
            public readonly Vector3 posB;

            public BoundarySegment(int a, int b, Vector3 pa, Vector3 pb)
            {
                splitIdA = a;
                splitIdB = b;
                posA = pa;
                posB = pb;
            }
        }

        private struct CapLoopInfo
        {
            public List<Vector2> pts;
            public float signedArea;
            public float absArea;
            public int depth;
            public int parentIndex;
        }

        /// <summary>
        /// Splits a mesh cleanly along (localPoint, localNormal) into at most TWO unified solid halves
        /// (positive and negative, never splitting disconnected islands) with Submesh 1 capped across
        /// topological directed contours and bridged inner-chamber holes.
        /// </summary>
        private bool SplitMeshSolid(
            Mesh sourceMesh,
            Vector3 localPoint,
            Vector3 localNormal,
            out Mesh positiveMesh,
            out Mesh negativeMesh)
        {
            positiveMesh = null;
            negativeMesh = null;

            if (sourceMesh == null || sourceMesh.subMeshCount == 0 || !MeshStraddlesPlane(sourceMesh, localPoint, localNormal))
            {
                return false;
            }

            Vector3[] srcVerts = sourceMesh.vertices;
            Vector3[] srcNormals = sourceMesh.normals;
            Vector2[] srcUvs = sourceMesh.uv;
            int vertCount = srcVerts.Length;
            if (vertCount == 0) return false;

            bool hasNormals = srcNormals != null && srcNormals.Length == vertCount;
            bool hasUvs = srcUvs != null && srcUvs.Length == vertCount;

            float[] signedDistances = new float[vertCount];
            int[] posVertMap = new int[vertCount];
            int[] negVertMap = new int[vertCount];
            bool anyPos = false;
            bool anyNeg = false;

            for (int i = 0; i < vertCount; i++)
            {
                float d = Vector3.Dot(srcVerts[i] - localPoint, localNormal);
                // Symbolic perturbation keeps every vertex strictly off d == 0 so cut edges remain non-degenerate
                if (Mathf.Abs(d) < 1e-6f) d = 1e-5f;
                signedDistances[i] = d;
                posVertMap[i] = -1;
                negVertMap[i] = -1;
                if (d >= 0f) anyPos = true;
                else anyNeg = true;
            }

            if (!anyPos || !anyNeg) return false;

            int estCap = Mathf.Max(128, vertCount / 2);
            List<Vector3> posVerts = new List<Vector3>(estCap);
            List<Vector3> posNormals = new List<Vector3>(estCap);
            List<Vector2> posUvs = new List<Vector2>(estCap);
            List<int> posSub0 = new List<int>(estCap * 2);
            List<int> posSub1 = new List<int>(estCap / 4);

            List<Vector3> negVerts = new List<Vector3>(estCap);
            List<Vector3> negNormals = new List<Vector3>(estCap);
            List<Vector2> negUvs = new List<Vector2>(estCap);
            List<int> negSub0 = new List<int>(estCap * 2);
            List<int> negSub1 = new List<int>(estCap / 4);

            // Cache edge intersections across shared edges so boundary loops connect by integer ID in O(E)
            Dictionary<long, int> posEdgeVertCache = new Dictionary<long, int>(1024);
            Dictionary<long, int> negEdgeVertCache = new Dictionary<long, int>(1024);
            List<BoundarySegment> boundarySegments = new List<BoundarySegment>(2048);

            int CopyOriginalVert(int srcIdx, bool toPositive)
            {
                int[] map = toPositive ? posVertMap : negVertMap;
                if (map[srcIdx] >= 0) return map[srcIdx];

                List<Vector3> vList = toPositive ? posVerts : negVerts;
                List<Vector3> nList = toPositive ? posNormals : negNormals;
                List<Vector2> uvList = toPositive ? posUvs : negUvs;

                int newIdx = vList.Count;
                vList.Add(srcVerts[srcIdx]);
                nList.Add(hasNormals ? srcNormals[srcIdx] : Vector3.up);
                uvList.Add(hasUvs ? srcUvs[srcIdx] : Vector2.zero);
                map[srcIdx] = newIdx;
                return newIdx;
            }

            int GetOrCreateEdgeSplitVert(int idxA, int idxB, float t, bool toPositive)
            {
                int minI = idxA < idxB ? idxA : idxB;
                int maxI = idxA < idxB ? idxB : idxA;
                long key = ((long)minI << 32) | (uint)maxI;

                Dictionary<long, int> cache = toPositive ? posEdgeVertCache : negEdgeVertCache;
                if (cache.TryGetValue(key, out int cachedIdx)) return cachedIdx;

                List<Vector3> vList = toPositive ? posVerts : negVerts;
                List<Vector3> nList = toPositive ? posNormals : negNormals;
                List<Vector2> uvList = toPositive ? posUvs : negUvs;

                Vector3 pos = Vector3.LerpUnclamped(srcVerts[idxA], srcVerts[idxB], t);
                Vector3 norm = hasNormals
                    ? Vector3.SlerpUnclamped(srcNormals[idxA], srcNormals[idxB], t).normalized
                    : localNormal;
                if (norm.sqrMagnitude < 1e-6f) norm = localNormal;
                Vector2 uv = hasUvs ? Vector2.LerpUnclamped(srcUvs[idxA], srcUvs[idxB], t) : Vector2.zero;

                int newIdx = vList.Count;
                vList.Add(pos);
                nList.Add(norm);
                uvList.Add(uv);
                cache[key] = newIdx;
                return newIdx;
            }

            int subMeshCount = sourceMesh.subMeshCount;
            for (int sm = 0; sm < subMeshCount; sm++)
            {
                int[] tris = sourceMesh.GetTriangles(sm);
                List<int> posTargetTris = sm == 0 ? posSub0 : posSub1;
                List<int> negTargetTris = sm == 0 ? negSub0 : negSub1;

                for (int i = 0; i < tris.Length; i += 3)
                {
                    int i0 = tris[i];
                    int i1 = tris[i + 1];
                    int i2 = tris[i + 2];

                    float d0 = signedDistances[i0];
                    float d1 = signedDistances[i1];
                    float d2 = signedDistances[i2];

                    bool p0 = d0 >= 0f;
                    bool p1 = d1 >= 0f;
                    bool p2 = d2 >= 0f;

                    if (p0 && p1 && p2)
                    {
                        posTargetTris.Add(CopyOriginalVert(i0, true));
                        posTargetTris.Add(CopyOriginalVert(i1, true));
                        posTargetTris.Add(CopyOriginalVert(i2, true));
                    }
                    else if (!p0 && !p1 && !p2)
                    {
                        negTargetTris.Add(CopyOriginalVert(i0, false));
                        negTargetTris.Add(CopyOriginalVert(i1, false));
                        negTargetTris.Add(CopyOriginalVert(i2, false));
                    }
                    else
                    {
                        // Determine which single vertex sits alone on one side (keeping cyclic winding A -> B -> C)
                        int iso, o1, o2;
                        float dIso, dO1, dO2;
                        bool isoIsPositive;

                        if (p0 != p1 && p0 != p2)
                        {
                            iso = i0; o1 = i1; o2 = i2;
                            dIso = d0; dO1 = d1; dO2 = d2;
                            isoIsPositive = p0;
                        }
                        else if (p1 != p0 && p1 != p2)
                        {
                            iso = i1; o1 = i2; o2 = i0;
                            dIso = d1; dO1 = d2; dO2 = d0;
                            isoIsPositive = p1;
                        }
                        else
                        {
                            iso = i2; o1 = i0; o2 = i1;
                            dIso = d2; dO1 = d0; dO2 = d1;
                            isoIsPositive = p2;
                        }

                        float tA = SafeIntersectRatio(dIso, dO1);
                        float tB = SafeIntersectRatio(dIso, dO2);

                        int isoSide_Iso = CopyOriginalVert(iso, isoIsPositive);
                        int isoSide_A = GetOrCreateEdgeSplitVert(iso, o1, tA, isoIsPositive);
                        int isoSide_B = GetOrCreateEdgeSplitVert(iso, o2, tB, isoIsPositive);

                        List<int> isoTriTarget = isoIsPositive ? posTargetTris : negTargetTris;
                        isoTriTarget.Add(isoSide_Iso);
                        isoTriTarget.Add(isoSide_A);
                        isoTriTarget.Add(isoSide_B);

                        bool oppPositive = !isoIsPositive;
                        int oppSide_O1 = CopyOriginalVert(o1, oppPositive);
                        int oppSide_O2 = CopyOriginalVert(o2, oppPositive);
                        int oppSide_A = GetOrCreateEdgeSplitVert(iso, o1, tA, oppPositive);
                        int oppSide_B = GetOrCreateEdgeSplitVert(iso, o2, tB, oppPositive);

                        List<int> oppTriTarget = oppPositive ? posTargetTris : negTargetTris;
                        oppTriTarget.Add(oppSide_O1);
                        oppTriTarget.Add(oppSide_O2);
                        oppTriTarget.Add(oppSide_B);

                        oppTriTarget.Add(oppSide_O1);
                        oppTriTarget.Add(oppSide_B);
                        oppTriTarget.Add(oppSide_A);

                        // Collect oriented boundary segment across ALL submeshes (exterior + previous cut caps)
                        int posSplitA = isoIsPositive ? isoSide_A : oppSide_A;
                        int posSplitB = isoIsPositive ? isoSide_B : oppSide_B;
                        Vector3 pA = posVerts[posSplitA];
                        Vector3 pB = posVerts[posSplitB];
                        if (posSplitA != posSplitB && Vector3.SqrMagnitude(pB - pA) > 1e-12f)
                        {
                            boundarySegments.Add(isoIsPositive
                                ? new BoundarySegment(posSplitA, posSplitB, pA, pB)
                                : new BoundarySegment(posSplitB, posSplitA, pB, pA));
                        }
                    }
                }
            }

            int posTotalTris = posSub0.Count + posSub1.Count;
            int negTotalTris = negSub0.Count + negSub1.Count;
            int minTriIndices = Mathf.Max(1, minPieceTriangles) * 3;
            if (posSub0.Count == 0 || negSub0.Count == 0 || posTotalTris < minTriIndices || negTotalTris < minTriIndices)
            {
                return false;
            }

            // Cap cut hole solidly on Submesh 1 with outward normals and opposing windings
            BuildSolidCapsFromBoundarySegments(
                boundarySegments,
                localPoint,
                localNormal,
                posVerts, posNormals, posUvs, posSub1,
                negVerts, negNormals, negUvs, negSub1);

            positiveMesh = BuildRuntimeMesh($"{sourceMesh.name}_Pos", posVerts, posNormals, posUvs, posSub0, posSub1);
            negativeMesh = BuildRuntimeMesh($"{sourceMesh.name}_Neg", negVerts, negNormals, negUvs, negSub0, negSub1);
            return true;
        }

        private static float SafeIntersectRatio(float d0, float d1)
        {
            float denom = d0 - d1;
            if (Mathf.Abs(denom) < 1e-7f) return 0.5f;
            return Mathf.Clamp01(d0 / denom);
        }

        private static Mesh BuildRuntimeMesh(
            string meshName,
            List<Vector3> verts,
            List<Vector3> normals,
            List<Vector2> uvs,
            List<int> sub0,
            List<int> sub1)
        {
            Mesh m = new Mesh();
            m.name = meshName;
            m.indexFormat = verts.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            m.SetVertices(verts);
            m.SetNormals(normals);
            m.SetUVs(0, uvs);

            if (sub1 != null && sub1.Count >= 3)
            {
                m.subMeshCount = 2;
                m.SetIndices(sub0, MeshTopology.Triangles, 0);
                m.SetIndices(sub1, MeshTopology.Triangles, 1);
            }
            else
            {
                m.subMeshCount = 1;
                m.SetIndices(sub0, MeshTopology.Triangles, 0);
            }

            m.RecalculateBounds();
            return m;
        }

        /// <summary>
        /// Traces exact directed topological contours on the cutting plane, bridges only unbalanced open seams
        /// (without welding distinct adjacent folds), simplifies via Closed Ramer-Douglas-Peucker, merges inner
        /// chamber hole contours into outer walls via mutual-visibility bridges, and triangulates Submesh 1 caps
        /// with consistent outward normals (+/- planeNormal) so no dark un-capped crescent appears.
        /// </summary>
        private static void BuildSolidCapsFromBoundarySegments(
            List<BoundarySegment> segments,
            Vector3 planeOrigin,
            Vector3 planeNormal,
            List<Vector3> posVerts, List<Vector3> posNormals, List<Vector2> posUvs, List<int> posSub1,
            List<Vector3> negVerts, List<Vector3> negNormals, List<Vector2> negUvs, List<int> negSub1)
        {
            if (segments == null || segments.Count < 3) return;

            // Build 2D orthonormal basis (tangentU, tangentV) on cut plane
            Vector3 refAxis = Mathf.Abs(planeNormal.y) < 0.9f ? Vector3.up : Vector3.right;
            Vector3 tangentU = Vector3.Cross(refAxis, planeNormal).normalized;
            Vector3 tangentV = Vector3.Cross(planeNormal, tangentU).normalized;

            Dictionary<int, int> splitIdToNode = new Dictionary<int, int>(segments.Count);
            List<Vector2> nodePts2D = new List<Vector2>(segments.Count);

            float rawMinU = float.MaxValue, rawMaxU = float.MinValue;
            float rawMinV = float.MaxValue, rawMaxV = float.MinValue;

            int GetOrAddNode(int splitId, Vector3 pt3D)
            {
                if (splitIdToNode.TryGetValue(splitId, out int existing)) return existing;

                Vector3 rel = pt3D - planeOrigin;
                float u = Vector3.Dot(rel, tangentU);
                float v = Vector3.Dot(rel, tangentV);
                if (u < rawMinU) rawMinU = u;
                if (u > rawMaxU) rawMaxU = u;
                if (v < rawMinV) rawMinV = v;
                if (v > rawMaxV) rawMaxV = v;

                int nodeId = nodePts2D.Count;
                splitIdToNode[splitId] = nodeId;
                nodePts2D.Add(new Vector2(u, v));
                return nodeId;
            }

            List<int> edgeFrom = new List<int>(segments.Count + 16);
            List<int> edgeTo = new List<int>(segments.Count + 16);
            for (int i = 0; i < segments.Count; i++)
            {
                BoundarySegment seg = segments[i];
                int nA = GetOrAddNode(seg.splitIdA, seg.posA);
                int nB = GetOrAddNode(seg.splitIdB, seg.posB);
                if (nA != nB)
                {
                    edgeFrom.Add(nA);
                    edgeTo.Add(nB);
                }
            }

            int nodeCount = nodePts2D.Count;
            if (nodeCount < 3 || edgeFrom.Count < 3) return;

            float sliceSpan = Mathf.Max(0.01f, Mathf.Max(rawMaxU - rawMinU, rawMaxV - rawMinV));
            int[] inDeg = new int[nodeCount];
            int[] outDeg = new int[nodeCount];
            for (int e = 0; e < edgeFrom.Count; e++)
            {
                outDeg[edgeFrom[e]]++;
                inDeg[edgeTo[e]]++;
            }

            // Weld ONLY unbalanced nodes (open mesh seams or Submesh 0 <-> Submesh 1 transitions on re-cuts)
            // so already-closed manifold contours never collide across narrow creases.
            int[] nodeRep = new int[nodeCount];
            for (int i = 0; i < nodeCount; i++) nodeRep[i] = i;

            int FindRep(int x)
            {
                while (nodeRep[x] != x)
                {
                    nodeRep[x] = nodeRep[nodeRep[x]];
                    x = nodeRep[x];
                }
                return x;
            }

            List<int> unbalancedNodes = new List<int>(64);
            for (int i = 0; i < nodeCount; i++)
            {
                if (inDeg[i] != outDeg[i]) unbalancedNodes.Add(i);
            }

            if (unbalancedNodes.Count >= 2)
            {
                float weldTol = Mathf.Max(1e-5f, sliceSpan * 2.5e-4f);
                float weldTolSq = weldTol * weldTol;
                float invWeld = 1f / weldTol;
                Dictionary<Vector2Int, List<int>> unbalGrid = new Dictionary<Vector2Int, List<int>>(unbalancedNodes.Count);

                for (int i = 0; i < unbalancedNodes.Count; i++)
                {
                    int nid = unbalancedNodes[i];
                    Vector2 p = nodePts2D[nid];
                    Vector2Int cell = new Vector2Int(Mathf.RoundToInt(p.x * invWeld), Mathf.RoundToInt(p.y * invWeld));
                    int mergedInto = -1;

                    for (int dx = -1; dx <= 1 && mergedInto < 0; dx++)
                    {
                        for (int dy = -1; dy <= 1 && mergedInto < 0; dy++)
                        {
                            if (!unbalGrid.TryGetValue(new Vector2Int(cell.x + dx, cell.y + dy), out List<int> bucket)) continue;
                            for (int b = 0; b < bucket.Count; b++)
                            {
                                int cand = bucket[b];
                                if (Vector2.SqrMagnitude(nodePts2D[cand] - p) <= weldTolSq)
                                {
                                    mergedInto = FindRep(cand);
                                    break;
                                }
                            }
                        }
                    }

                    if (mergedInto >= 0)
                    {
                        nodeRep[nid] = mergedInto;
                    }
                    else
                    {
                        if (!unbalGrid.TryGetValue(cell, out List<int> bucket))
                        {
                            bucket = new List<int>(2);
                            unbalGrid[cell] = bucket;
                        }
                        bucket.Add(nid);
                    }
                }

                for (int e = 0; e < edgeFrom.Count; e++)
                {
                    edgeFrom[e] = FindRep(edgeFrom[e]);
                    edgeTo[e] = FindRep(edgeTo[e]);
                }
            }

            // Recompute active degrees after seam welding and bridge any remaining open-edge deficits
            Array.Clear(inDeg, 0, nodeCount);
            Array.Clear(outDeg, 0, nodeCount);
            for (int e = 0; e < edgeFrom.Count; e++)
            {
                if (edgeFrom[e] == edgeTo[e]) continue;
                outDeg[edgeFrom[e]]++;
                inDeg[edgeTo[e]]++;
            }

            List<int> needOutgoing = new List<int>(16); // nodes where a path stopped prematurely (in > out)
            List<int> needIncoming = new List<int>(16); // nodes where a path began (out > in)
            for (int i = 0; i < nodeCount; i++)
            {
                int diff = inDeg[i] - outDeg[i];
                for (int k = 0; k < diff; k++) needOutgoing.Add(i);
                for (int k = 0; k < -diff; k++) needIncoming.Add(i);
            }

            if (needOutgoing.Count > 0 && needIncoming.Count > 0)
            {
                float maxGapSq = Mathf.Pow(Mathf.Max(sliceSpan * 0.03f, 2e-3f), 2f);
                bool[] usedHead = new bool[needIncoming.Count];
                for (int i = 0; i < needOutgoing.Count; i++)
                {
                    int tailNode = needOutgoing[i];
                    int bestH = -1;
                    float bestSq = maxGapSq;
                    for (int j = 0; j < needIncoming.Count; j++)
                    {
                        if (usedHead[j]) continue;
                        int headNode = needIncoming[j];
                        if (headNode == tailNode) continue;
                        float dSq = Vector2.SqrMagnitude(nodePts2D[tailNode] - nodePts2D[headNode]);
                        if (dSq < bestSq)
                        {
                            bestSq = dSq;
                            bestH = j;
                        }
                    }
                    if (bestH >= 0)
                    {
                        usedHead[bestH] = true;
                        int headNode = needIncoming[bestH];
                        edgeFrom.Add(tailNode);
                        edgeTo.Add(headNode);
                        outDeg[tailNode]++;
                        inDeg[headNode]++;
                    }
                }
            }

            // Build directed outgoing adjacency and strip any residual dead-end spurs iteratively
            int totalEdges = edgeFrom.Count;
            bool[] edgeActive = new bool[totalEdges];
            List<int>[] outEdges = new List<int>[nodeCount];
            List<int>[] inEdges = new List<int>[nodeCount];
            Array.Clear(inDeg, 0, nodeCount);
            Array.Clear(outDeg, 0, nodeCount);

            for (int e = 0; e < totalEdges; e++)
            {
                int u = edgeFrom[e];
                int v = edgeTo[e];
                if (u == v) continue;
                edgeActive[e] = true;
                (outEdges[u] ??= new List<int>(2)).Add(e);
                (inEdges[v] ??= new List<int>(2)).Add(e);
                outDeg[u]++;
                inDeg[v]++;
            }

            Queue<int> deadNodes = new Queue<int>(32);
            for (int i = 0; i < nodeCount; i++)
            {
                if ((inDeg[i] == 0) != (outDeg[i] == 0))
                {
                    deadNodes.Enqueue(i);
                }
            }
            while (deadNodes.Count > 0)
            {
                int n = deadNodes.Dequeue();
                if (inDeg[n] == 0 && outEdges[n] != null)
                {
                    for (int k = 0; k < outEdges[n].Count; k++)
                    {
                        int e = outEdges[n][k];
                        if (!edgeActive[e]) continue;
                        edgeActive[e] = false;
                        outDeg[n]--;
                        int dest = edgeTo[e];
                        inDeg[dest]--;
                        if (inDeg[dest] == 0 && outDeg[dest] > 0) deadNodes.Enqueue(dest);
                    }
                }
                if (outDeg[n] == 0 && inEdges[n] != null)
                {
                    for (int k = 0; k < inEdges[n].Count; k++)
                    {
                        int e = inEdges[n][k];
                        if (!edgeActive[e]) continue;
                        edgeActive[e] = false;
                        inDeg[n]--;
                        int src = edgeFrom[e];
                        outDeg[src]--;
                        if (outDeg[src] == 0 && inDeg[src] > 0) deadNodes.Enqueue(src);
                    }
                }
            }

            // Walk all closed directed cycles (decomposing Eulerian multi-branch junctions cleanly by sharpest left turn)
            float rdpEps = Mathf.Max(1e-5f, sliceSpan * 8e-4f);
            float minLoopArea = sliceSpan * sliceSpan * 1e-6f;
            List<CapLoopInfo> rawLoops = new List<CapLoopInfo>(16);

            for (int startEdge = 0; startEdge < totalEdges; startEdge++)
            {
                if (!edgeActive[startEdge]) continue;

                int startNode = edgeFrom[startEdge];
                int prevNode = startNode;
                int currNode = edgeTo[startEdge];
                edgeActive[startEdge] = false;

                List<Vector2> poly = new List<Vector2>(128) { nodePts2D[startNode] };
                int safety = 0;

                while (currNode != startNode && safety++ < 32768)
                {
                    poly.Add(nodePts2D[currNode]);
                    List<int> cands = outEdges[currNode];
                    if (cands == null || cands.Count == 0) break;

                    int chosenEdge = -1;
                    if (cands.Count == 1)
                    {
                        if (edgeActive[cands[0]]) chosenEdge = cands[0];
                    }
                    else
                    {
                        Vector2 backDir = (nodePts2D[prevNode] - nodePts2D[currNode]).normalized;
                        float bestScore = float.MaxValue;
                        for (int k = 0; k < cands.Count; k++)
                        {
                            int ce = cands[k];
                            if (!edgeActive[ce]) continue;
                            int nextNode = edgeTo[ce];
                            Vector2 outDir = (nodePts2D[nextNode] - nodePts2D[currNode]).normalized;
                            float angle = Mathf.Atan2(backDir.x * outDir.y - backDir.y * outDir.x, Vector2.Dot(backDir, outDir));
                            if (angle <= 0f) angle += Mathf.PI * 2f;
                            if (angle < bestScore)
                            {
                                bestScore = angle;
                                chosenEdge = ce;
                            }
                        }
                    }

                    if (chosenEdge < 0) break;
                    edgeActive[chosenEdge] = false;
                    prevNode = currNode;
                    currNode = edgeTo[chosenEdge];
                }

                if (currNode == startNode && poly.Count >= 3)
                {
                    List<Vector2> simplified = SimplifyClosedLoopRDP(poly, rdpEps, maxVerts: 720);
                    if (simplified.Count >= 3)
                    {
                        float area = ComputeSignedArea2D(simplified);
                        float absArea = Mathf.Abs(area);
                        if (absArea >= minLoopArea)
                        {
                            rawLoops.Add(new CapLoopInfo
                            {
                                pts = simplified,
                                signedArea = area,
                                absArea = absArea,
                                depth = 0,
                                parentIndex = -1
                            });
                        }
                    }
                }
            }

            if (rawLoops.Count == 0) return;

            // Compute Even-Odd containment depth so inner chamber holes (depth % 2 == 1) bridge into outer walls
            for (int i = 0; i < rawLoops.Count; i++)
            {
                CapLoopInfo ci = rawLoops[i];
                Vector2 probe = ComputeLoopTestPoint(ci.pts);
                int depth = 0;
                int smallestParent = -1;
                float smallestParentArea = float.MaxValue;

                for (int j = 0; j < rawLoops.Count; j++)
                {
                    if (i == j) continue;
                    if (rawLoops[j].absArea <= ci.absArea) continue;
                    if (IsPointInPolygon2D(probe, rawLoops[j].pts))
                    {
                        depth++;
                        if (rawLoops[j].absArea < smallestParentArea)
                        {
                            smallestParentArea = rawLoops[j].absArea;
                            smallestParent = j;
                        }
                    }
                }

                ci.depth = depth;
                ci.parentIndex = smallestParent;
                rawLoops[i] = ci;
            }

            float spanU = Mathf.Max(0.01f, rawMaxU - rawMinU);
            float spanV = Mathf.Max(0.01f, rawMaxV - rawMinV);

            Vector3 posCapNormal = -planeNormal;
            Vector3 negCapNormal = planeNormal;

            void EmitVerifiedTri(List<int> targetTris, List<Vector3> verts, int ia, int ib, int ic, Vector3 expectedNormal)
            {
                Vector3 cross = Vector3.Cross(verts[ib] - verts[ia], verts[ic] - verts[ia]);
                if (Vector3.SqrMagnitude(cross) <= 1e-16f) return;

                if (Vector3.Dot(cross, expectedNormal) >= 0f)
                {
                    targetTris.Add(ia);
                    targetTris.Add(ib);
                    targetTris.Add(ic);
                }
                else
                {
                    targetTris.Add(ia);
                    targetTris.Add(ic);
                    targetTris.Add(ib);
                }
            }

            List<Vector2> childHoleScratch = new List<Vector2>();
            for (int i = 0; i < rawLoops.Count; i++)
            {
                if ((rawLoops[i].depth & 1) != 0) continue; // Only start from solid regions (depth 0, 2, ...)

                List<Vector2> outerCCW = new List<Vector2>(rawLoops[i].pts);
                if (rawLoops[i].signedArea < 0f) outerCCW.Reverse();

                List<List<Vector2>> holeLoopsCW = null;
                for (int c = 0; c < rawLoops.Count; c++)
                {
                    if (rawLoops[c].depth == rawLoops[i].depth + 1 && rawLoops[c].parentIndex == i)
                    {
                        childHoleScratch.Clear();
                        childHoleScratch.AddRange(rawLoops[c].pts);
                        if (rawLoops[c].signedArea > 0f) childHoleScratch.Reverse();
                        (holeLoopsCW ??= new List<List<Vector2>>(4)).Add(new List<Vector2>(childHoleScratch));
                    }
                }

                List<Vector2> mergedPoly = (holeLoopsCW != null && holeLoopsCW.Count > 0)
                    ? BridgeHolesIntoOuterPolygon(outerCCW, holeLoopsCW)
                    : outerCCW;

                if (mergedPoly.Count < 3) continue;

                int n = mergedPoly.Count;
                int[] posIndices = new int[n];
                int[] negIndices = new int[n];
                Vector2[] poly2D = new Vector2[n];

                for (int k = 0; k < n; k++)
                {
                    Vector2 p2 = mergedPoly[k];
                    poly2D[k] = p2;
                    Vector3 wp = planeOrigin + tangentU * p2.x + tangentV * p2.y;
                    Vector2 uv = new Vector2((p2.x - rawMinU) / spanU, (p2.y - rawMinV) / spanV);

                    posIndices[k] = posVerts.Count;
                    posVerts.Add(wp);
                    posNormals.Add(posCapNormal);
                    posUvs.Add(uv);

                    negIndices[k] = negVerts.Count;
                    negVerts.Add(wp);
                    negNormals.Add(negCapNormal);
                    negUvs.Add(uv);
                }

                List<int> localTris = new List<int>(Mathf.Max(3, (n - 2) * 3));
                TryEarClipCCW(poly2D, sliceSpan, localTris);

                for (int t = 0; t + 2 < localTris.Count; t += 3)
                {
                    int a = localTris[t];
                    int b = localTris[t + 1];
                    int cIdx = localTris[t + 2];
                    EmitVerifiedTri(negSub1, negVerts, negIndices[a], negIndices[b], negIndices[cIdx], negCapNormal);
                    EmitVerifiedTri(posSub1, posVerts, posIndices[a], posIndices[cIdx], posIndices[b], posCapNormal);
                }
            }
        }

        private static List<Vector2> SimplifyClosedLoopRDP(List<Vector2> poly, float eps, int maxVerts)
        {
            if (poly == null || poly.Count <= 4) return poly ?? new List<Vector2>();

            float minSq = (eps * 0.25f) * (eps * 0.25f);
            List<Vector2> cleaned = new List<Vector2>(poly.Count);
            for (int i = 0; i < poly.Count; i++)
            {
                Vector2 p = poly[i];
                if (cleaned.Count == 0 || Vector2.SqrMagnitude(p - cleaned[cleaned.Count - 1]) > minSq)
                {
                    cleaned.Add(p);
                }
            }
            if (cleaned.Count > 2 && Vector2.SqrMagnitude(cleaned[0] - cleaned[cleaned.Count - 1]) <= minSq)
            {
                cleaned.RemoveAt(cleaned.Count - 1);
            }
            if (cleaned.Count <= 4) return cleaned;

            int bestAntipodal = 0;
            float bestDistSq = -1f;
            Vector2 p0 = cleaned[0];
            for (int i = 1; i < cleaned.Count; i++)
            {
                float dSq = Vector2.SqrMagnitude(cleaned[i] - p0);
                if (dSq > bestDistSq)
                {
                    bestDistSq = dSq;
                    bestAntipodal = i;
                }
            }
            if (bestAntipodal <= 0 || bestAntipodal >= cleaned.Count - 1)
            {
                bestAntipodal = cleaned.Count / 2;
            }

            List<Vector2> chain1 = new List<Vector2>(bestAntipodal + 1);
            for (int i = 0; i <= bestAntipodal; i++) chain1.Add(cleaned[i]);

            List<Vector2> chain2 = new List<Vector2>(cleaned.Count - bestAntipodal + 1);
            for (int i = bestAntipodal; i < cleaned.Count; i++) chain2.Add(cleaned[i]);
            chain2.Add(cleaned[0]);

            float tol = eps;
            List<Vector2> result = cleaned;
            for (int pass = 0; pass < 6; pass++)
            {
                List<Vector2> s1 = RunOpenRDP(chain1, tol);
                List<Vector2> s2 = RunOpenRDP(chain2, tol);
                List<Vector2> combined = new List<Vector2>(s1.Count + s2.Count);
                for (int i = 0; i < s1.Count - 1; i++) combined.Add(s1[i]);
                for (int i = 0; i < s2.Count - 1; i++) combined.Add(s2[i]);

                if (combined.Count >= 3)
                {
                    result = combined;
                    if (result.Count <= maxVerts) break;
                }
                tol *= 1.6f;
            }

            return result;
        }

        private static List<Vector2> RunOpenRDP(List<Vector2> chain, float tol)
        {
            int n = chain.Count;
            if (n <= 2) return new List<Vector2>(chain);

            bool[] keep = new bool[n];
            keep[0] = true;
            keep[n - 1] = true;

            Stack<Vector2Int> stack = new Stack<Vector2Int>(32);
            stack.Push(new Vector2Int(0, n - 1));

            while (stack.Count > 0)
            {
                Vector2Int seg = stack.Pop();
                int s = seg.x;
                int e = seg.y;
                if (e - s <= 1) continue;

                Vector2 a = chain[s];
                Vector2 b = chain[e];
                float dx = b.x - a.x;
                float dy = b.y - a.y;
                float lenSq = dx * dx + dy * dy;
                float invLen = lenSq > 1e-20f ? 1f / Mathf.Sqrt(lenSq) : 0f;

                float maxDist = -1f;
                int maxIdx = -1;
                for (int k = s + 1; k < e; k++)
                {
                    Vector2 p = chain[k];
                    float dist = invLen > 0f
                        ? Mathf.Abs((p.x - a.x) * dy - (p.y - a.y) * dx) * invLen
                        : Vector2.Distance(p, a);
                    if (dist > maxDist)
                    {
                        maxDist = dist;
                        maxIdx = k;
                    }
                }

                if (maxDist > tol && maxIdx > s && maxIdx < e)
                {
                    keep[maxIdx] = true;
                    stack.Push(new Vector2Int(s, maxIdx));
                    stack.Push(new Vector2Int(maxIdx, e));
                }
            }

            List<Vector2> output = new List<Vector2>(n);
            for (int i = 0; i < n; i++)
            {
                if (keep[i]) output.Add(chain[i]);
            }
            return output;
        }

        private static List<Vector2> BridgeHolesIntoOuterPolygon(List<Vector2> outerCCW, List<List<Vector2>> holesCW)
        {
            List<Vector2> poly = new List<Vector2>(outerCCW);
            List<int> holeOrder = new List<int>(holesCW.Count);
            float[] holeMaxU = new float[holesCW.Count];
            int[] holeMaxIdx = new int[holesCW.Count];

            for (int h = 0; h < holesCW.Count; h++)
            {
                holeOrder.Add(h);
                List<Vector2> hl = holesCW[h];
                float bestU = float.MinValue;
                int bestIdx = 0;
                for (int i = 0; i < hl.Count; i++)
                {
                    if (hl[i].x > bestU)
                    {
                        bestU = hl[i].x;
                        bestIdx = i;
                    }
                }
                holeMaxU[h] = bestU;
                holeMaxIdx[h] = bestIdx;
            }

            holeOrder.Sort((a, b) => holeMaxU[b].CompareTo(holeMaxU[a]));

            for (int hi = 0; hi < holeOrder.Count; hi++)
            {
                int hIdx = holeOrder[hi];
                List<Vector2> hole = holesCW[hIdx];
                if (hole.Count < 3) continue;

                int mIdx = holeMaxIdx[hIdx];
                Vector2 m = hole[mIdx];

                // Cast horizontal +U ray from rightmost hole vertex M to nearest edge of current polygon
                float bestX = float.MaxValue;
                int bestEdge = -1;
                for (int i = 0; i < poly.Count; i++)
                {
                    Vector2 a = poly[i];
                    Vector2 b = poly[(i + 1) % poly.Count];
                    if ((a.y <= m.y && b.y > m.y) || (b.y <= m.y && a.y > m.y))
                    {
                        float denom = b.y - a.y;
                        if (Mathf.Abs(denom) > 1e-12f)
                        {
                            float ix = a.x + (m.y - a.y) * (b.x - a.x) / denom;
                            if (ix >= m.x - 1e-7f && ix < bestX)
                            {
                                bestX = ix;
                                bestEdge = i;
                            }
                        }
                    }
                }

                int pIdx;
                if (bestEdge < 0)
                {
                    float nearestSq = float.MaxValue;
                    pIdx = 0;
                    for (int i = 0; i < poly.Count; i++)
                    {
                        float dSq = Vector2.SqrMagnitude(poly[i] - m);
                        if (dSq < nearestSq)
                        {
                            nearestSq = dSq;
                            pIdx = i;
                        }
                    }
                }
                else
                {
                    Vector2 a = poly[bestEdge];
                    int nextEdgeIdx = (bestEdge + 1) % poly.Count;
                    Vector2 b = poly[nextEdgeIdx];
                    int candIdx = a.x >= b.x ? bestEdge : nextEdgeIdx;
                    Vector2 r = poly[candIdx];
                    Vector2 hitI = new Vector2(bestX, m.y);

                    int bestQ = -1;
                    float bestScore = float.MaxValue;
                    for (int qi = 0; qi < poly.Count; qi++)
                    {
                        if (qi == candIdx) continue;
                        Vector2 q = poly[qi];
                        if (q.x < m.x - 1e-7f) continue;

                        if (IsPointInsideTriangleUnsorted2D(q, m, hitI, r))
                        {
                            float len = Vector2.Distance(q, m);
                            float sinScore = len > 1e-8f ? Mathf.Abs(q.y - m.y) / len : 0f;
                            if (sinScore < bestScore)
                            {
                                bestScore = sinScore;
                                bestQ = qi;
                            }
                        }
                    }
                    pIdx = bestQ >= 0 ? bestQ : candIdx;
                }

                List<Vector2> spliced = new List<Vector2>(poly.Count + hole.Count + 2);
                for (int k = 0; k <= pIdx; k++) spliced.Add(poly[k]);
                for (int k = 0; k < hole.Count; k++) spliced.Add(hole[(mIdx + k) % hole.Count]);
                spliced.Add(hole[mIdx]);
                spliced.Add(poly[pIdx]);
                for (int k = pIdx + 1; k < poly.Count; k++) spliced.Add(poly[k]);
                poly = spliced;
            }

            return poly;
        }

        private static bool IsPointInsideTriangleUnsorted2D(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = (p.x - c.x) * (a.y - c.y) - (a.x - c.x) * (p.y - c.y);
            float d2 = (p.x - a.x) * (b.y - a.y) - (b.x - a.x) * (p.y - a.y);
            float d3 = (p.x - b.x) * (c.y - b.y) - (c.x - b.x) * (p.y - b.y);
            bool hasNeg = d1 < -1e-7f || d2 < -1e-7f || d3 < -1e-7f;
            bool hasPos = d1 > 1e-7f || d2 > 1e-7f || d3 > 1e-7f;
            return !(hasNeg && hasPos);
        }

        private static Vector2 ComputeLoopTestPoint(List<Vector2> loop)
        {
            if (loop == null || loop.Count == 0) return Vector2.zero;
            if (loop.Count < 3) return loop[0];

            // Pick a midpoint strictly inside a small non-degenerate ear when available, else vertex 0
            for (int i = 0; i < loop.Count; i++)
            {
                Vector2 a = loop[i];
                Vector2 b = loop[(i + 1) % loop.Count];
                Vector2 c = loop[(i + 2) % loop.Count];
                if ((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x) > 1e-10f)
                {
                    Vector2 mid = (a + b + c) * (1f / 3f);
                    if (IsPointInPolygon2D(mid, loop)) return mid;
                }
            }
            return loop[0];
        }

        private static bool IsPointInPolygon2D(Vector2 p, List<Vector2> poly)
        {
            bool inside = false;
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = poly[i];
                Vector2 b = poly[(i + 1) % n];
                bool crossesY = (a.y > p.y) != (b.y > p.y);
                if (crossesY)
                {
                    float intersectX = (b.x - a.x) * (p.y - a.y) / (b.y - a.y) + a.x;
                    if (p.x < intersectX) inside = !inside;
                }
            }
            return inside;
        }

        private static float ComputeSignedArea2D(List<Vector2> loop)
        {
            float area = 0f;
            int n = loop.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = loop[i];
                Vector2 b = loop[(i + 1) % n];
                area += (a.x * b.y - b.x * a.y);
            }
            return area * 0.5f;
        }

        private static bool TryEarClipCCW(Vector2[] polygon, float sliceSpan, List<int> outTris)
        {
            int n = polygon.Length;
            if (n < 3) return false;
            if (n == 3)
            {
                outTris.Add(0); outTris.Add(1); outTris.Add(2);
                return true;
            }

            List<int> vList = new List<int>(n);
            for (int i = 0; i < n; i++) vList.Add(i);

            float areaEps = (sliceSpan * 1e-7f) * (sliceSpan * 1e-7f);
            float relaxedAreaEps = -areaEps;
            float pipEps = -sliceSpan * 1e-8f;
            float sharedVertSq = (sliceSpan * 1e-8f) * (sliceSpan * 1e-8f);

            for (int pass = 0; pass < 2 && vList.Count > 2; pass++)
            {
                float crossFloor = pass == 0 ? areaEps : relaxedAreaEps;
                int nv = vList.Count;
                int count = 2 * nv;
                int maxIters = nv * 4;
                int v = nv - 1;

                while (nv > 2 && maxIters-- > 0)
                {
                    if (count-- <= 0) break;

                    int u = v; if (nv <= u) u = 0;
                    v = u + 1; if (nv <= v) v = 0;
                    int w = v + 1; if (nv <= w) w = 0;

                    if (IsValidEar(polygon, u, v, w, nv, vList, crossFloor, pipEps, sharedVertSq))
                    {
                        outTris.Add(vList[u]);
                        outTris.Add(vList[v]);
                        outTris.Add(vList[w]);
                        vList.RemoveAt(v);
                        nv--;
                        count = 2 * nv;
                    }
                }
            }

            // Pass 3 safety closure only if pathological self-intersection left >= 3 residual vertices
            if (vList.Count >= 3)
            {
                for (int i = 1; i + 1 < vList.Count; i++)
                {
                    outTris.Add(vList[0]);
                    outTris.Add(vList[i]);
                    outTris.Add(vList[i + 1]);
                }
                return false;
            }

            return true;
        }

        private static bool IsValidEar(
            Vector2[] poly,
            int u,
            int v,
            int w,
            int n,
            List<int> vList,
            float crossFloor,
            float pipEps,
            float sharedVertSq)
        {
            Vector2 a = poly[vList[u]];
            Vector2 b = poly[vList[v]];
            Vector2 c = poly[vList[w]];

            float cross = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
            if (cross <= crossFloor) return false;

            for (int p = 0; p < n; p++)
            {
                if (p == u || p == v || p == w) continue;
                Vector2 pt = poly[vList[p]];
                if (Vector2.SqrMagnitude(pt - a) <= sharedVertSq ||
                    Vector2.SqrMagnitude(pt - b) <= sharedVertSq ||
                    Vector2.SqrMagnitude(pt - c) <= sharedVertSq)
                {
                    continue;
                }
                if (PointInTriangle2D(pt, a, b, c, pipEps)) return false;
            }
            return true;
        }

        private static bool PointInTriangle2D(Vector2 p, Vector2 a, Vector2 b, Vector2 c, float eps)
        {
            float c1 = (c.x - b.x) * (p.y - b.y) - (c.y - b.y) * (p.x - b.x);
            float c2 = (a.x - c.x) * (p.y - c.y) - (a.y - c.y) * (p.x - c.x);
            float c3 = (b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x);
            return c1 >= eps && c2 >= eps && c3 >= eps;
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

        private static bool WasMouseLeftPressedThisFrame()
        {
            Mouse mouse = Mouse.current;
            if (mouse != null) return mouse.leftButton.wasPressedThisFrame;
            try { return Input.GetMouseButtonDown(0); }
            catch { return false; }
        }

        private static bool IsMouseLeftHeld()
        {
            Mouse mouse = Mouse.current;
            if (mouse != null) return mouse.leftButton.isPressed;
            try { return Input.GetMouseButton(0); }
            catch { return false; }
        }

        private static bool WasMouseLeftReleasedThisFrame()
        {
            Mouse mouse = Mouse.current;
            if (mouse != null) return mouse.leftButton.wasReleasedThisFrame;
            try { return Input.GetMouseButtonUp(0); }
            catch { return false; }
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsFinite(Vector3 v) => IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z);

        private static bool IsFinite(Quaternion q) =>
            IsFinite(q.x) && IsFinite(q.y) && IsFinite(q.z) && IsFinite(q.w) &&
            (q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w) > 1e-8f;

        private static Quaternion NormalizeSafe(Quaternion q)
        {
            if (!IsFinite(q)) return Quaternion.identity;
            return Quaternion.Normalize(q);
        }

        private static Vector2 GetMouseTopDownNormalized()
        {
            Vector2 px;
            Mouse mouse = Mouse.current;
            if (mouse != null)
            {
                px = mouse.position.ReadValue();
            }
            else
            {
                try { px = Input.mousePosition; }
                catch { px = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f); }
            }

            float w = Mathf.Max(1f, Screen.width);
            float h = Mathf.Max(1f, Screen.height);
            return new Vector2(Mathf.Clamp01(px.x / w), 1f - Mathf.Clamp01(px.y / h));
        }
    }
}
