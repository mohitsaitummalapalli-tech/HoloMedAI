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

        public bool IsSplit => activePieces.Count > 0;
        public int ActivePieceCount => activePieces.Count;
        public bool IsMouseDragging => mouseDragActive;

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
        /// Smoothly rejoins all moved/rotated/scaled sliced halves back to their original anatomical transforms,
        /// frees runtime meshes, and restores the pristine uncut Heart mesh.
        /// </summary>
        public void ResetHeart()
        {
            ClearTrailAndCursorImmediate();
            pieceController?.ResetSelectionAndIsolation();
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

        private void CacheOriginalMeshes()
        {
            if (originalEntries.Count > 0) return;

            Transform root = TargetModel;
            if (root == null) return;

            foreach (MeshFilter mf in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf == null || mf.sharedMesh == null) continue;
                string objName = mf.gameObject.name;
                if (objName.StartsWith("SlicedPiecesRoot", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("SlicePlane", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("SliceHandle", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("HoloProjector", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("KnifeTrailLine", StringComparison.OrdinalIgnoreCase) ||
                    objName.StartsWith("KnifeFingertipCursor", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                if (mr == null) continue;

                originalEntries.Add(new OriginalMeshEntry
                {
                    filter = mf,
                    renderer = mr,
                    sharedMesh = mf.sharedMesh,
                    exteriorMaterial = mr.sharedMaterial
                });
            }
        }

        private void SpawnInitialPiecesFromOriginal()
        {
            for (int i = 0; i < originalEntries.Count; i++)
            {
                OriginalMeshEntry entry = originalEntries[i];
                if (entry.sharedMesh == null || !entry.sharedMesh.isReadable)
                {
                    Debug.LogError($"[MeshKnifeSlicer] Mesh '{entry.sharedMesh?.name}' is not Read/Write enabled! Run HoloMed -> Organ Slicer -> Setup Knife Slicer.");
                    continue;
                }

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
                    name: $"HeartPiece_{i}",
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
            }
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
            if (cutInteriorMaterial != null) return;
            Shader urpLit = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            cutInteriorMaterial = new Material(urpLit);
            cutInteriorMaterial.name = "HeartCutInterior_Runtime";
            Color deepCrimson = new Color(0.42f, 0.055f, 0.07f, 1f);
            if (cutInteriorMaterial.HasProperty("_BaseColor")) cutInteriorMaterial.SetColor("_BaseColor", deepCrimson);
            if (cutInteriorMaterial.HasProperty("_Color")) cutInteriorMaterial.SetColor("_Color", deepCrimson);
            if (cutInteriorMaterial.HasProperty("_Smoothness")) cutInteriorMaterial.SetFloat("_Smoothness", 0.35f);
            if (cutInteriorMaterial.HasProperty("_Metallic")) cutInteriorMaterial.SetFloat("_Metallic", 0.0f);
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

        /// <summary>
        /// Splits a mesh cleanly along (localPoint, localNormal) into positive and negative closed solid halves
        /// with Submesh 1 capped across stitched 2D contour loops.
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
            List<Vector3> boundarySegPoints = new List<Vector3>(1024);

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
                        // Determine which single vertex sits alone on one side (keeping cyclic winding Order A -> B -> C)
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

                        // Collect intersection segment on the cut plane for exterior shell triangles (sm == 0)
                        if (sm == 0)
                        {
                            Vector3 splitA = posVerts[isoIsPositive ? isoSide_A : oppSide_A];
                            Vector3 splitB = posVerts[isoIsPositive ? isoSide_B : oppSide_B];
                            if (Vector3.SqrMagnitude(splitB - splitA) > 1e-10f)
                            {
                                boundarySegPoints.Add(splitA);
                                boundarySegPoints.Add(splitB);
                            }
                        }
                    }
                }
            }

            if (posSub0.Count < minPieceTriangles * 3 || negSub0.Count < minPieceTriangles * 3)
            {
                return false;
            }

            // Cap cut hole solidly on Submesh 1 with outward normals and opposing windings
            BuildSolidCapsFromBoundarySegments(
                boundarySegPoints,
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
        /// Projects boundary segments onto the cut plane's 2D orthonormal basis, welds intersection vertices
        /// via spatial integer-grid hashing, stitches multi-loop contours (e.g. bilateral chambers) with exact
        /// 2D Shoelace signed area, and triangulates Submesh 1 caps with verified opposing outward windings.
        /// </summary>
        private static void BuildSolidCapsFromBoundarySegments(
            List<Vector3> segmentPairs,
            Vector3 planeOrigin,
            Vector3 planeNormal,
            List<Vector3> posVerts, List<Vector3> posNormals, List<Vector2> posUvs, List<int> posSub1,
            List<Vector3> negVerts, List<Vector3> negNormals, List<Vector2> negUvs, List<int> negSub1)
        {
            if (segmentPairs == null || segmentPairs.Count < 6) return;

            // Build 2D orthonormal basis (tangentU, tangentV) on cut plane
            Vector3 refAxis = Mathf.Abs(planeNormal.y) < 0.9f ? Vector3.up : Vector3.right;
            Vector3 tangentU = Vector3.Cross(refAxis, planeNormal).normalized;
            Vector3 tangentV = Vector3.Cross(planeNormal, tangentU).normalized;

            // Pre-compute planar extents for scale-adaptive integer-grid spatial hashing
            float rawMinU = float.MaxValue, rawMaxU = float.MinValue;
            float rawMinV = float.MaxValue, rawMaxV = float.MinValue;
            for (int i = 0; i < segmentPairs.Count; i++)
            {
                Vector3 rel = segmentPairs[i] - planeOrigin;
                float u = Vector3.Dot(rel, tangentU);
                float v = Vector3.Dot(rel, tangentV);
                if (u < rawMinU) rawMinU = u;
                if (u > rawMaxU) rawMaxU = u;
                if (v < rawMinV) rawMinV = v;
                if (v > rawMaxV) rawMaxV = v;
            }
            float sliceSpan = Mathf.Max(0.01f, Mathf.Max(rawMaxU - rawMinU, rawMaxV - rawMinV));
            float weldCell = Mathf.Max(1e-5f, sliceSpan * 1.5e-4f);
            float invWeldCell = 1f / weldCell;

            // Quantize and weld intersection vertices onto the cut plane via spatial integer-grid hashing
            Dictionary<Vector2Int, int> cellToId = new Dictionary<Vector2Int, int>(segmentPairs.Count);
            List<Vector2> pts2D = new List<Vector2>(segmentPairs.Count);
            List<Vector3> pts3D = new List<Vector3>(segmentPairs.Count);

            int GetPointId(Vector3 worldPt)
            {
                Vector3 rel = worldPt - planeOrigin;
                float u = Vector3.Dot(rel, tangentU);
                float v = Vector3.Dot(rel, tangentV);
                int qx = Mathf.RoundToInt(u * invWeldCell);
                int qy = Mathf.RoundToInt(v * invWeldCell);
                Vector2Int key = new Vector2Int(qx, qy);
                if (cellToId.TryGetValue(key, out int id)) return id;

                // Also check immediate 3x3 neighboring grid cells within weldCell radius to eliminate UV/boundary cracks
                for (int dx = -1; dx <= 1; dx++)
                {
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        if (cellToId.TryGetValue(new Vector2Int(qx + dx, qy + dy), out int neighborId))
                        {
                            Vector2 existing = pts2D[neighborId];
                            if ((existing.x - u) * (existing.x - u) + (existing.y - v) * (existing.y - v) <= weldCell * weldCell * 2.25f)
                            {
                                cellToId[key] = neighborId;
                                return neighborId;
                            }
                        }
                    }
                }

                id = pts2D.Count;
                cellToId[key] = id;
                Vector2 p2 = new Vector2(u, v);
                pts2D.Add(p2);
                pts3D.Add(planeOrigin + tangentU * u + tangentV * v);
                return id;
            }

            Dictionary<int, List<int>> adjacency = new Dictionary<int, List<int>>(segmentPairs.Count);
            void AddEdge(int a, int b)
            {
                if (a == b) return;
                if (!adjacency.TryGetValue(a, out List<int> listA))
                {
                    listA = new List<int>(2);
                    adjacency[a] = listA;
                }
                if (!listA.Contains(b)) listA.Add(b);
            }

            for (int i = 0; i + 1 < segmentPairs.Count; i += 2)
            {
                int idA = GetPointId(segmentPairs[i]);
                int idB = GetPointId(segmentPairs[i + 1]);
                AddEdge(idA, idB);
                AddEdge(idB, idA);
            }

            // Heal any isolated odd-degree boundary endpoints caused by mesh seam tolerances
            List<int> oddVertices = new List<int>(16);
            foreach (var kv in adjacency)
            {
                if ((kv.Value.Count & 1) == 1) oddVertices.Add(kv.Key);
            }
            if (oddVertices.Count >= 2)
            {
                float maxStitchSq = Mathf.Pow(Mathf.Max(weldCell * 8f, sliceSpan * 0.015f), 2f);
                bool[] paired = new bool[oddVertices.Count];
                for (int i = 0; i < oddVertices.Count; i++)
                {
                    if (paired[i]) continue;
                    int va = oddVertices[i];
                    int bestJ = -1;
                    float bestSq = maxStitchSq;
                    for (int j = i + 1; j < oddVertices.Count; j++)
                    {
                        if (paired[j]) continue;
                        int vb = oddVertices[j];
                        if (adjacency[va].Contains(vb)) continue;
                        float dSq = Vector2.SqrMagnitude(pts2D[va] - pts2D[vb]);
                        if (dSq < bestSq)
                        {
                            bestSq = dSq;
                            bestJ = j;
                        }
                    }
                    if (bestJ >= 0)
                    {
                        int vb = oddVertices[bestJ];
                        paired[i] = true;
                        paired[bestJ] = true;
                        AddEdge(va, vb);
                        AddEdge(vb, va);
                    }
                }
            }

            // Walk all disconnected closed contour loops (e.g. left & right ventricular chambers)
            HashSet<long> usedEdges = new HashSet<long>();
            List<List<int>> loops = new List<List<int>>();

            long MakeEdgeKey(int a, int b) => ((long)Mathf.Min(a, b) << 32) | (uint)Mathf.Max(a, b);
            float simplifyMinSq = Mathf.Pow(Mathf.Max(1e-5f, sliceSpan * 0.002f), 2f);
            float closeGapMaxSq = Mathf.Pow(Mathf.Max(weldCell * 8f, sliceSpan * 0.02f), 2f);

            foreach (var kv in adjacency)
            {
                int startNode = kv.Key;
                List<int> neighbors = kv.Value;
                for (int nIdx = 0; nIdx < neighbors.Count; nIdx++)
                {
                    int nextNode = neighbors[nIdx];
                    if (usedEdges.Contains(MakeEdgeKey(startNode, nextNode))) continue;

                    List<int> loop = new List<int>(64) { startNode };
                    int prev = startNode;
                    int curr = nextNode;
                    usedEdges.Add(MakeEdgeKey(startNode, nextNode));
                    bool closedCleanly = false;

                    int safety = 0;
                    while (curr != startNode && safety++ < 16384)
                    {
                        loop.Add(curr);
                        if (!adjacency.TryGetValue(curr, out List<int> adj) || adj.Count == 0) break;

                        int chosen = -1;
                        if (adj.Count == 2)
                        {
                            for (int k = 0; k < adj.Count; k++)
                            {
                                int cand = adj[k];
                                if (cand == prev) continue;
                                if (!usedEdges.Contains(MakeEdgeKey(curr, cand)))
                                {
                                    chosen = cand;
                                    break;
                                }
                            }
                        }
                        else
                        {
                            // At T-junction/multi-branch nodes, prefer continuing along minimum turning angle
                            Vector2 incomingDir = (pts2D[curr] - pts2D[prev]).normalized;
                            float bestAlign = -2f;
                            for (int k = 0; k < adj.Count; k++)
                            {
                                int cand = adj[k];
                                if (cand == prev) continue;
                                if (usedEdges.Contains(MakeEdgeKey(curr, cand))) continue;
                                Vector2 outDir = (pts2D[cand] - pts2D[curr]).normalized;
                                float align = Vector2.Dot(incomingDir, outDir);
                                if (cand == startNode && loop.Count >= 3) align += 0.25f;
                                if (align > bestAlign)
                                {
                                    bestAlign = align;
                                    chosen = cand;
                                }
                            }
                        }

                        if (chosen < 0)
                        {
                            for (int k = 0; k < adj.Count; k++)
                            {
                                if (adj[k] == startNode)
                                {
                                    chosen = startNode;
                                    break;
                                }
                            }
                            if (chosen < 0) break;
                        }

                        usedEdges.Add(MakeEdgeKey(curr, chosen));
                        prev = curr;
                        curr = chosen;
                    }

                    if (curr == startNode)
                    {
                        closedCleanly = true;
                    }
                    else if (loop.Count >= 3 && Vector2.SqrMagnitude(pts2D[loop[loop.Count - 1]] - pts2D[startNode]) <= closeGapMaxSq)
                    {
                        closedCleanly = true;
                    }

                    if (closedCleanly && loop.Count >= 3)
                    {
                        List<int> simplified = SimplifyLoopCollinear(loop, pts2D, simplifyMinSq, 384);
                        if (simplified.Count >= 3)
                        {
                            loops.Add(simplified);
                        }
                    }
                }
            }

            // Normalize planar UVs relative to loop bounds
            float spanU = Mathf.Max(0.01f, rawMaxU - rawMinU);
            float spanV = Mathf.Max(0.01f, rawMaxV - rawMinV);

            Vector3 posCapNormal = -planeNormal;
            Vector3 negCapNormal = planeNormal;
            float minLoopArea = sliceSpan * sliceSpan * 1e-6f;

            void EmitVerifiedTri(List<int> targetTris, List<Vector3> verts, int ia, int ib, int ic, Vector3 expectedNormal)
            {
                Vector3 cross = Vector3.Cross(verts[ib] - verts[ia], verts[ic] - verts[ia]);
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

            for (int l = 0; l < loops.Count; l++)
            {
                List<int> loopIds = loops[l];
                if (loopIds.Count < 3) continue;

                // Exact 2D Shoelace signed area per disconnected loop
                float signedArea = ComputeSignedArea2D(loopIds, pts2D);
                if (Mathf.Abs(signedArea) < minLoopArea) continue;

                // Ensure CCW order in (tangentU, tangentV) where cross(uAxis, vAxis) = +planeNormal
                if (signedArea < 0f)
                {
                    loopIds.Reverse();
                }

                // Append dedicated flat-normal cap vertices for both halves
                int n = loopIds.Count;
                int[] posIndices = new int[n];
                int[] negIndices = new int[n];
                Vector2[] loop2D = new Vector2[n];
                Vector3 centroid3D = Vector3.zero;
                Vector2 centroid2D = Vector2.zero;

                for (int i = 0; i < n; i++)
                {
                    int pid = loopIds[i];
                    Vector3 wp = pts3D[pid];
                    Vector2 p2 = pts2D[pid];
                    loop2D[i] = p2;
                    centroid3D += wp;
                    centroid2D += p2;

                    Vector2 uv = new Vector2((p2.x - rawMinU) / spanU, (p2.y - rawMinV) / spanV);

                    posIndices[i] = posVerts.Count;
                    posVerts.Add(wp);
                    posNormals.Add(posCapNormal);
                    posUvs.Add(uv);

                    negIndices[i] = negVerts.Count;
                    negVerts.Add(wp);
                    negNormals.Add(negCapNormal);
                    negUvs.Add(uv);
                }

                // Triangulate loop cleanly with Ear Clipping; fallback cleanly to Centroid Fan if self-intersecting/degenerate
                List<int> localTris = new List<int>((n - 2) * 3);
                if (!TryEarClipCCW(loop2D, localTris))
                {
                    localTris.Clear();
                    centroid3D /= n;
                    centroid2D /= n;
                    Vector2 cUv = new Vector2((centroid2D.x - rawMinU) / spanU, (centroid2D.y - rawMinV) / spanV);

                    int posCenterIdx = posVerts.Count;
                    posVerts.Add(centroid3D);
                    posNormals.Add(posCapNormal);
                    posUvs.Add(cUv);

                    int negCenterIdx = negVerts.Count;
                    negVerts.Add(centroid3D);
                    negNormals.Add(negCapNormal);
                    negUvs.Add(cUv);

                    for (int i = 0; i < n; i++)
                    {
                        int next = (i + 1) % n;
                        EmitVerifiedTri(posSub1, posVerts, posCenterIdx, posIndices[next], posIndices[i], posCapNormal);
                        EmitVerifiedTri(negSub1, negVerts, negCenterIdx, negIndices[i], negIndices[next], negCapNormal);
                    }
                    continue;
                }

                // Emit Ear-Clipped triangles with verified opposite outward normals for Positive vs Negative half
                for (int t = 0; t + 2 < localTris.Count; t += 3)
                {
                    int a = localTris[t];
                    int b = localTris[t + 1];
                    int c = localTris[t + 2];

                    EmitVerifiedTri(negSub1, negVerts, negIndices[a], negIndices[b], negIndices[c], negCapNormal);
                    EmitVerifiedTri(posSub1, posVerts, posIndices[a], posIndices[c], posIndices[b], posCapNormal);
                }
            }
        }

        private static List<int> SimplifyLoopCollinear(List<int> loop, List<Vector2> pts2D, float minSqDist, int maxVerts)
        {
            List<int> clean = new List<int>(loop.Count);
            for (int i = 0; i < loop.Count; i++)
            {
                int curr = loop[i];
                if (clean.Count == 0 || Vector2.SqrMagnitude(pts2D[curr] - pts2D[clean[clean.Count - 1]]) > minSqDist)
                {
                    clean.Add(curr);
                }
            }
            if (clean.Count > 2 && Vector2.SqrMagnitude(pts2D[clean[0]] - pts2D[clean[clean.Count - 1]]) <= minSqDist)
            {
                clean.RemoveAt(clean.Count - 1);
            }

            if (clean.Count <= maxVerts) return clean;

            int step = Mathf.Max(1, clean.Count / maxVerts);
            List<int> decimated = new List<int>(maxVerts + 2);
            for (int i = 0; i < clean.Count; i += step)
            {
                decimated.Add(clean[i]);
            }
            return decimated.Count >= 3 ? decimated : clean;
        }

        private static float ComputeSignedArea2D(List<int> loop, List<Vector2> pts2D)
        {
            float area = 0f;
            int n = loop.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = pts2D[loop[i]];
                Vector2 b = pts2D[loop[(i + 1) % n]];
                area += (a.x * b.y - b.x * a.y);
            }
            return area * 0.5f;
        }

        private static bool TryEarClipCCW(Vector2[] polygon, List<int> outTris)
        {
            int n = polygon.Length;
            if (n < 3) return false;
            if (n == 3)
            {
                outTris.Add(0); outTris.Add(1); outTris.Add(2);
                return true;
            }

            List<int> V = new List<int>(n);
            for (int i = 0; i < n; i++) V.Add(i);

            int maxIters = n * 3;
            int count = n;
            int nv = n;
            int v = nv - 1;

            while (nv > 2 && maxIters-- > 0)
            {
                if (count-- <= 0) return false;

                int u = v; if (nv <= u) u = 0;
                v = u + 1; if (nv <= v) v = 0;
                int w = v + 1; if (nv <= w) w = 0;

                if (IsValidEar(polygon, u, v, w, nv, V))
                {
                    outTris.Add(V[u]);
                    outTris.Add(V[v]);
                    outTris.Add(V[w]);
                    V.RemoveAt(v);
                    nv--;
                    count = 2 * nv;
                }
            }

            return outTris.Count >= (n - 2) * 3;
        }

        private static bool IsValidEar(Vector2[] poly, int u, int v, int w, int n, List<int> V)
        {
            Vector2 A = poly[V[u]];
            Vector2 B = poly[V[v]];
            Vector2 C = poly[V[w]];

            float cross = (B.x - A.x) * (C.y - A.y) - (B.y - A.y) * (C.x - A.x);
            if (cross <= 1e-8f) return false;

            for (int p = 0; p < n; p++)
            {
                if (p == u || p == v || p == w) continue;
                Vector2 P = poly[V[p]];
                if (PointInTriangle2D(P, A, B, C)) return false;
            }
            return true;
        }

        private static bool PointInTriangle2D(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float c1 = (c.x - b.x) * (p.y - b.y) - (c.y - b.y) * (p.x - b.x);
            float c2 = (a.x - c.x) * (p.y - c.y) - (a.y - c.y) * (p.x - c.x);
            float c3 = (b.x - a.x) * (p.y - a.y) - (b.y - a.y) * (p.x - a.x);
            return c1 >= -1e-7f && c2 >= -1e-7f && c3 >= -1e-7f;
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
