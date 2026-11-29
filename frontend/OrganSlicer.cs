using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// HoloMed AI - Physics-Based Slicing & Dissection Controller
/// File: Assets/OrganSlicer.cs
/// 
/// Phase 3: Clinical Realism
/// 
/// Responsibilities:
/// 1. Provides gated real-time cross-section slicing / dissection driven by UDP port 5052 hand-tracking data.
/// 2. Routes UDP 5052 depth and tilt deltas through Discrete Kalman Filters and unit-quaternion incremental rotation.
/// 3. Keeps a single SlicePlane Transform aligned cleanly with the heart model and drives Custom/CrossSectionHeart + Custom/CrossSectionCap.
/// 4. Provides keyboard & scroll controls (S, F, R, 1/2/3 presets, Up/Down Arrows, Shift+Scroll).
/// 5. Communicates surgical trauma to the VitalsSimulationManager.
/// </summary>
public class OrganSlicer : MonoBehaviour
{
    public enum SlicePlanePreset
    {
        Axial,
        Coronal,
        Sagittal
    }

    private const string CrossSectionShaderName = "Custom/CrossSectionHeart";
    private const string CrossSectionCapShaderName = "Custom/CrossSectionCap";
    private static readonly int SlicePlanePropertyId = Shader.PropertyToID("_SlicePlane");
    private static readonly int PlanePosPropertyId = Shader.PropertyToID("_PlanePos");
    private static readonly int PlaneNormalPropertyId = Shader.PropertyToID("_PlaneNormal");
    private static readonly int SliceEnabledPropertyId = Shader.PropertyToID("_SliceEnabled");
    private static readonly int FlipClipSidePropertyId = Shader.PropertyToID("_FlipClipSide");
    private static readonly int EdgeWidthPropertyId = Shader.PropertyToID("_EdgeWidth");
    private static readonly int CutEdgeWidthPropertyId = Shader.PropertyToID("_CutEdgeWidth");
    private static readonly int HeartCenterPropertyId = Shader.PropertyToID("_HeartCenter");
    private static readonly int HeartRadiusPropertyId = Shader.PropertyToID("_HeartRadius");
    private static readonly int BaseMapPropertyId = Shader.PropertyToID("_BaseMap");
    private static readonly int MainTexPropertyId = Shader.PropertyToID("_MainTex");
    private static readonly int BaseColorPropertyId = Shader.PropertyToID("_BaseColor");
    private static readonly int ColorPropertyId = Shader.PropertyToID("_Color");

    [Header("Target 3D Heart Model")]
    [Tooltip("Root Transform of the 3D Heart model (auto-detected if null).")]
    public Transform targetModel;

    [Header("Cross-Section Clipping Plane (Glass Sheet)")]
    [Tooltip("Visual and mathematical 'glass sheet' defining the cutting plane position and normal")]
    public Transform slicePlaneTransform;

    [Tooltip("Target heart Material using Custom/CrossSectionHeart (auto-detected if null)")]
    public Material targetMaterial;

    [Tooltip("Cross-section stencil cap material using Custom/CrossSectionCap on SlicePlane.")]
    public Material sliceCapMaterial;

    [Tooltip("Cached Custom/CrossSectionHeart shader reference for reliable runtime lookup")]
    [SerializeField] private Shader crossSectionShader;

    [Tooltip("Cached Custom/CrossSectionCap shader reference for reliable runtime lookup")]
    [SerializeField] private Shader crossSectionCapShader;

    [Header("Real-Time Hand Tracking Slicing Thresholds (UDP 5052)")]
    [Tooltip("Minimum depth movement required to update the slicing plane (suppresses micro-tremors).")]
    [Range(0.0005f, 0.05f)]
    public float sliceDepthThreshold = 0.003f;

    [Tooltip("Minimum angular rotation in degrees required to tilt/rotate the slicing plane.")]
    [Range(0.1f, 10.0f)]
    public float sliceAngleThreshold = 0.5f;

    [Tooltip("Sensitivity multiplier for slicing depth deltas streamed over UDP 5052.")]
    [Range(1f, 30f)]
    public float depthSensitivity = 8.0f;

    [Tooltip("Sensitivity multiplier for slicing angle deltas streamed over UDP 5052.")]
    [Range(0.5f, 10f)]
    public float angleSensitivity = 1.5f;

    [Tooltip("Smooth incoming UDP 5052 depth and angle deltas with Discrete Kalman Filters from HoloMedBioPhysicsKernel.")]
    public bool useKalmanFiltering = true;

    [Header("Manual Hotkey Sweep Calibration")]
    [Tooltip("Manual depth sweep speed (world units/sec) for Up/Down Arrow keys.")]
    [Range(0.1f, 3.0f)]
    public float manualDepthSweepSpeed = 0.65f;

    [Tooltip("Manual depth step per mouse wheel notch while holding Shift.")]
    [Range(0.005f, 0.2f)]
    public float scrollWheelDepthStep = 0.045f;

    [Tooltip("Width of glowing cyan intersection edge along the cross-section boundary.")]
    [Range(0.0005f, 0.04f)]
    public float cutEdgeWidth = 0.008f;

    [Header("Direction & Clip Side Controls")]
    [Tooltip("Invert incoming depth movement direction if the cut advances opposite to hand motion.")]
    public bool invertDepthDirection = false;

    [Tooltip("Invert incoming angle tilt direction if plane rotation moves opposite to hand motion.")]
    public bool invertAngleDirection = false;

    [Tooltip("Flip clip side / reverse _SlicePlane normal sign if the opposite half of the heart should be kept.")]
    public bool flipClipSide = false;

    [Header("Slice Travel Bounds & Clamping")]
    [Tooltip("Clamp slice plane travel cleanly to the heart model's projected bounds so the plane never drifts way outside.")]
    public bool clampToHeartBounds = true;

    [Tooltip("Margin beyond the heart mesh surface (world units) along the cutting normal when bounds clamping is enabled.")]
    [Range(0f, 0.5f)]
    public float heartBoundsPadding = 0.08f;

    [Tooltip("Minimum allowable cutting plane depth along the slicing plane normal.")]
    public float minSliceDepth = -1.5f;

    [Tooltip("Maximum allowable cutting plane depth along the slicing plane normal.")]
    public float maxSliceDepth = 1.5f;

    [Header("Current Slicing Telemetry")]
    [SerializeField] private float currentDepth = -1.5f;
    [SerializeField] private Vector3 currentPlaneEuler = Vector3.zero;

    [Header("Slicing Visual Components")]
    [Tooltip("Internal chamber / cutaway mesh revealed upon slicing")]
    public GameObject crossSectionCutaway;

    [Tooltip("Visual surgical cutting plane / laser indicator")]
    public GameObject slicePlaneIndicator;

    [Tooltip("Left dissected anatomical hemisphere/half (optional)")]
    public Transform leftHalf;

    [Tooltip("Right dissected anatomical hemisphere/half (optional)")]
    public Transform rightHalf;

    [Header("Surgical Trauma & Vitals Reference")]
    [Tooltip("Vitals Manager to trigger physiological trauma events upon slicing")]
    public VitalsSimulationManager vitalsManager;

    [Header("Slice Animation & Gating Settings")]
    public float separationDistance = 0.6f;
    public float sliceAnimDuration = 0.5f;
    [SerializeField] private bool isSlicingActive = false;
    public bool isSliced = false;

    // Events
    public static event Action<bool> OnSliceStateChanged;
    public static event Action<float> OnSliceDepthChanged;
    public static event Action<Vector3> OnSliceAngleChanged;

    private Vector3 leftInitialPos;
    private Vector3 rightInitialPos;
    private Vector3 initialPlanePos = new Vector3(0f, -0.5f, -1.5f);
    private Quaternion initialPlaneRot = Quaternion.identity;
    private float initialDepth = -1.5f;
    private Coroutine sliceAnimCoroutine;
    private Renderer heartRenderer;
    private readonly List<Renderer> heartRenderers = new List<Renderer>();
    private HoloMedAI.Anatomy.HeartbeatPulse heartbeatPulse;
    private Vector3 heartCenterLocalOffset = Vector3.zero;
    private bool hasHeartCenterOffset = false;
    private Vector3 heartLocalAxisX = Vector3.right * 0.35f;
    private Vector3 heartLocalAxisY = Vector3.up * 0.5f;
    private Vector3 heartLocalAxisZ = Vector3.forward * 0.35f;
    private bool hasHeartBounds = false;
    private Vector3 lastSyncedPlanePos = Vector3.zero;
    private Quaternion lastSyncedPlaneRot = Quaternion.identity;
    private Vector3 lastHeartAnchor = Vector3.zero;
    private bool hasSyncedPlaneState = false;
    private bool loggedMissingShaderWarning = false;
    private readonly HoloMedAI.Anatomy.HoloMedBioPhysicsKernel.ScalarKalmanFilter depthKalmanFilter =
        new HoloMedAI.Anatomy.HoloMedBioPhysicsKernel.ScalarKalmanFilter(0.001f, 0.04f, 0.015f);
    private readonly HoloMedAI.Anatomy.HoloMedBioPhysicsKernel.ScalarKalmanFilter angleKalmanFilter =
        new HoloMedAI.Anatomy.HoloMedBioPhysicsKernel.ScalarKalmanFilter(0.002f, 0.05f, 0.02f);

    public Transform TargetModel
    {
        get => ResolveTargetModel();
        set
        {
            targetModel = value;
            hasHeartCenterOffset = false;
            hasHeartBounds = false;
            heartRenderers.Clear();
            heartRenderer = null;
            FindTargetRenderers();
            CacheHeartCenterOffset();
        }
    }

    public float SliceDepthThreshold
    {
        get => sliceDepthThreshold;
        set => sliceDepthThreshold = Mathf.Max(0.0001f, value);
    }

    public float SliceAngleThreshold
    {
        get => sliceAngleThreshold;
        set => sliceAngleThreshold = Mathf.Max(0.01f, value);
    }

    public float DepthSensitivity
    {
        get => depthSensitivity;
        set => depthSensitivity = value;
    }

    public float AngleSensitivity
    {
        get => angleSensitivity;
        set => angleSensitivity = value;
    }

    public bool InvertDepthDirection
    {
        get => invertDepthDirection;
        set => invertDepthDirection = value;
    }

    public bool InvertAngleDirection
    {
        get => invertAngleDirection;
        set => invertAngleDirection = value;
    }

    public bool FlipClipSide
    {
        get => flipClipSide;
        set
        {
            if (flipClipSide != value)
            {
                flipClipSide = value;
                UpdateSlicePlaneShader();
            }
        }
    }

    public bool ClampToHeartBounds
    {
        get => clampToHeartBounds;
        set
        {
            if (clampToHeartBounds != value)
            {
                clampToHeartBounds = value;
                if (Application.isPlaying)
                {
                    AlignSlicePlaneWithHeart();
                    CacheSyncedPlaneState();
                }
                UpdateSlicePlaneShader();
            }
        }
    }

    public float HeartBoundsPadding
    {
        get => heartBoundsPadding;
        set
        {
            float clamped = Mathf.Max(0f, value);
            if (!Mathf.Approximately(heartBoundsPadding, clamped))
            {
                heartBoundsPadding = clamped;
                if (Application.isPlaying)
                {
                    AlignSlicePlaneWithHeart();
                    CacheSyncedPlaneState();
                }
                UpdateSlicePlaneShader();
            }
        }
    }

    public void ToggleFlipClipSide()
    {
        FlipClipSide = !flipClipSide;
    }

    public bool IsSlicingActive
    {
        get => isSlicingActive;
        set => SetSlicingActive(value);
    }

    public float CurrentDepth => currentDepth;
    public Vector3 CurrentPlaneEuler => currentPlaneEuler;
    public Vector4 CurrentSlicePlane { get; private set; } = new Vector4(0f, 0f, 1f, -1.5f);

    void Awake()
    {
        if (!enabled) return;

        if (vitalsManager == null)
        {
            vitalsManager = FindAnyObjectByType<VitalsSimulationManager>();
        }

        if (leftHalf != null) leftInitialPos = leftHalf.localPosition;
        if (rightHalf != null) rightInitialPos = rightHalf.localPosition;

        EnsureValidDepthBounds();
        ResolveTargetModel();
        FindTargetRenderers();
        CacheHeartCenterOffset();
        FindSlicePlane(createIfMissing: true);

        if (slicePlaneTransform != null)
        {
            initialPlanePos = slicePlaneTransform.position;
            initialPlaneRot = slicePlaneTransform.rotation;

            Vector3 anchor = GetHeartAnchorPosition();
            Vector3 normal = GetNormalizedPlaneForward(slicePlaneTransform);
            currentDepth = ClampDepthToBounds(Vector3.Dot(slicePlaneTransform.position - anchor, normal));
            initialDepth = currentDepth;
            currentPlaneEuler = slicePlaneTransform.localEulerAngles;

            AlignSlicePlaneWithHeart();
        }

        FindTargetMaterial();
        CacheSyncedPlaneState();
    }

#if UNITY_EDITOR
    private void OnValidate()
    {
        if (!enabled) return;

        heartBoundsPadding = Mathf.Max(0f, heartBoundsPadding);
        EnsureValidDepthBounds();
        ResolveTargetModel();
        FindTargetRenderers();
        FindSlicePlane(createIfMissing: false);
        FindTargetMaterial();
        if (crossSectionShader == null)
        {
            crossSectionShader = Shader.Find(CrossSectionShaderName);
        }
        if (vitalsManager == null) vitalsManager = FindAnyObjectByType<VitalsSimulationManager>();
        if (Application.isPlaying)
        {
            if (!hasHeartCenterOffset) CacheHeartCenterOffset();
            AlignSlicePlaneWithHeart();
            CacheSyncedPlaneState();
        }
        UpdateSlicePlaneShader();
    }

    private void Reset()
    {
        EnsureValidDepthBounds();
        ResolveTargetModel();
        FindTargetRenderers();
        FindSlicePlane(createIfMissing: false);
        FindTargetMaterial();
        crossSectionShader = Shader.Find(CrossSectionShaderName);
        if (vitalsManager == null) vitalsManager = FindAnyObjectByType<VitalsSimulationManager>();
    }
#endif

    void Start()
    {
        ResolveTargetModel();
        FindTargetRenderers();
        if (!hasHeartCenterOffset) CacheHeartCenterOffset();
        FindSlicePlane(createIfMissing: true);
        EnsureSliceCapSetup();
        FindTargetMaterial();

        isSliced = isSlicingActive;
        if (!isSlicingActive)
        {
            GetEffectiveDepthBounds(out float minD, out float maxD);
            currentDepth = ClampDepthToBounds(flipClipSide ? maxD : minD);
        }

        AlignSlicePlaneWithHeart();
        UpdateSliceCapVisibility();
        UpdateSlicePlaneShader();
        CacheSyncedPlaneState();
    }

    void Update()
    {
        HandleKeyboardAndScrollShortcuts();
    }

    private void HandleKeyboardAndScrollShortcuts()
    {
        if (WasKeyPressedThisFrame(Key.S, KeyCode.S))
        {
            ToggleSlice();
        }
        else if (WasKeyPressedThisFrame(Key.F, KeyCode.F))
        {
            ToggleFlipClipSide();
        }
        else if (WasKeyPressedThisFrame(Key.R, KeyCode.R))
        {
            ResetSlice();
        }
        else if (WasKeyPressedThisFrame(Key.Digit1, KeyCode.Alpha1))
        {
            ApplyPlanePreset(SlicePlanePreset.Axial);
        }
        else if (WasKeyPressedThisFrame(Key.Digit2, KeyCode.Alpha2))
        {
            ApplyPlanePreset(SlicePlanePreset.Coronal);
        }
        else if (WasKeyPressedThisFrame(Key.Digit3, KeyCode.Alpha3))
        {
            ApplyPlanePreset(SlicePlanePreset.Sagittal);
        }

        float manualDepthDelta = 0f;
        if (IsKeyHeld(Key.UpArrow, KeyCode.UpArrow))
        {
            manualDepthDelta += manualDepthSweepSpeed * Time.deltaTime;
        }
        if (IsKeyHeld(Key.DownArrow, KeyCode.DownArrow))
        {
            manualDepthDelta -= manualDepthSweepSpeed * Time.deltaTime;
        }

        bool shiftHeld = IsKeyHeld(Key.LeftShift, KeyCode.LeftShift) || IsKeyHeld(Key.RightShift, KeyCode.RightShift);
        if (shiftHeld)
        {
            float scrollDelta = GetMouseScrollY();
            if (Mathf.Abs(scrollDelta) > 0.01f)
            {
                manualDepthDelta += Mathf.Sign(scrollDelta) * scrollWheelDepthStep;
            }
        }

        if (!Mathf.Approximately(manualDepthDelta, 0f))
        {
            if (!isSlicingActive)
            {
                SetSlicingActive(true, recenterIfOutside: false);
            }
            SetSliceDepth(currentDepth + manualDepthDelta);
        }
    }

    private static bool WasKeyPressedThisFrame(Key inputKey, KeyCode legacyKey)
    {
        Keyboard kb = Keyboard.current;
        if (kb != null)
        {
            return kb[inputKey].wasPressedThisFrame;
        }
        try { return Input.GetKeyDown(legacyKey); }
        catch { return false; }
    }

    private static bool IsKeyHeld(Key inputKey, KeyCode legacyKey)
    {
        Keyboard kb = Keyboard.current;
        if (kb != null)
        {
            return kb[inputKey].isPressed;
        }
        try { return Input.GetKey(legacyKey); }
        catch { return false; }
    }

    private static float GetMouseScrollY()
    {
        Mouse mouse = Mouse.current;
        if (mouse != null)
        {
            return mouse.scroll.ReadValue().y;
        }
        try { return Input.mouseScrollDelta.y; }
        catch { return 0f; }
    }

    void LateUpdate()
    {
        FindSlicePlane(createIfMissing: false);
        if (slicePlaneTransform == null) return;

        // Re-sync if an external system (e.g. Scene gizmo or VirtualSlicingController) modified SlicePlane
        if (SyncFromExternalTransformIfChanged())
        {
            AlignSlicePlaneWithHeart();
            UpdateSlicePlaneShader();
            CacheSyncedPlaneState();
            return;
        }

        // Re-align SlicePlane cleanly if the Heart moved, rotated, or zoomed
        Vector3 currentAnchor = GetHeartAnchorPosition();
        if (!hasSyncedPlaneState || Vector3.SqrMagnitude(currentAnchor - lastHeartAnchor) > 1e-8f)
        {
            AlignSlicePlaneWithHeart();
            UpdateSlicePlaneShader();
            CacheSyncedPlaneState();
            return;
        }

        UpdateSlicePlaneShader();
    }

    private void EnsureValidDepthBounds()
    {
        if (minSliceDepth > maxSliceDepth)
        {
            float tmp = minSliceDepth;
            minSliceDepth = maxSliceDepth;
            maxSliceDepth = tmp;
        }
    }

    private Transform ResolveTargetModel()
    {
        if (targetModel != null) return targetModel;

        if (gameObject.name.IndexOf("Heart", StringComparison.OrdinalIgnoreCase) >= 0 ||
            transform.Find("Human Heart") != null)
        {
            targetModel = transform;
        }
        else
        {
            GameObject heartObj = GameObject.Find("Heart") ?? GameObject.Find("Human Heart");
            targetModel = heartObj != null ? heartObj.transform : transform;
        }

        return targetModel;
    }

    private void FindTargetRenderers()
    {
        heartRenderers.Clear();
        heartRenderer = null;

        Transform root = ResolveTargetModel();
        if (root == null) return;

        heartbeatPulse = root.GetComponent<HoloMedAI.Anatomy.HeartbeatPulse>() ??
                         root.GetComponentInChildren<HoloMedAI.Anatomy.HeartbeatPulse>(true);

        Renderer[] candidateRenderers = root.GetComponentsInChildren<Renderer>(true);
        foreach (Renderer r in candidateRenderers)
        {
            if (r == null || r is ParticleSystemRenderer) continue;

            string rName = r.gameObject.name;
            if (rName.StartsWith("SliceHandle", StringComparison.OrdinalIgnoreCase) ||
                rName.StartsWith("SlicePlane", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (slicePlaneTransform != null && r.transform.IsChildOf(slicePlaneTransform))
            {
                continue;
            }

            heartRenderers.Add(r);
            if (heartRenderer == null || string.Equals(rName, "Human Heart", StringComparison.OrdinalIgnoreCase))
            {
                heartRenderer = r;
            }
        }
    }

    private void CacheHeartCenterOffset()
    {
        Transform root = ResolveTargetModel();
        if (root == null)
        {
            heartCenterLocalOffset = Vector3.zero;
            hasHeartCenterOffset = false;
            hasHeartBounds = false;
            return;
        }

        if (heartRenderer == null)
        {
            FindTargetRenderers();
        }

        if (heartRenderer != null)
        {
            MeshFilter mf = heartRenderer.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                Bounds meshBounds = mf.sharedMesh.bounds;
                Vector3 meshCenter = meshBounds.center;
                Vector3 meshExtents = meshBounds.extents;

                if (heartRenderer.transform == root)
                {
                    heartCenterLocalOffset = meshCenter;
                    heartLocalAxisX = new Vector3(meshExtents.x, 0f, 0f);
                    heartLocalAxisY = new Vector3(0f, meshExtents.y, 0f);
                    heartLocalAxisZ = new Vector3(0f, 0f, meshExtents.z);
                }
                else
                {
                    Vector3 savedScale = heartRenderer.transform.localScale;
                    bool adjustedScale = false;
                    if (heartbeatPulse != null &&
                        heartbeatPulse.TargetTransform == heartRenderer.transform &&
                        heartbeatPulse.BaseScale != Vector3.zero &&
                        savedScale != heartbeatPulse.BaseScale)
                    {
                        heartRenderer.transform.localScale = heartbeatPulse.BaseScale;
                        adjustedScale = true;
                    }

                    Vector3 worldCenter = heartRenderer.transform.TransformPoint(meshCenter);
                    heartCenterLocalOffset = root.InverseTransformPoint(worldCenter);
                    heartLocalAxisX = root.InverseTransformVector(heartRenderer.transform.TransformVector(new Vector3(meshExtents.x, 0f, 0f)));
                    heartLocalAxisY = root.InverseTransformVector(heartRenderer.transform.TransformVector(new Vector3(0f, meshExtents.y, 0f)));
                    heartLocalAxisZ = root.InverseTransformVector(heartRenderer.transform.TransformVector(new Vector3(0f, 0f, meshExtents.z)));

                    if (adjustedScale)
                    {
                        heartRenderer.transform.localScale = savedScale;
                    }
                }

                hasHeartCenterOffset = true;
                hasHeartBounds = true;
                return;
            }

            Bounds worldBounds = heartRenderer.bounds;
            heartCenterLocalOffset = root.InverseTransformPoint(worldBounds.center);
            Vector3 worldExt = worldBounds.extents;
            heartLocalAxisX = root.InverseTransformVector(new Vector3(worldExt.x, 0f, 0f));
            heartLocalAxisY = root.InverseTransformVector(new Vector3(0f, worldExt.y, 0f));
            heartLocalAxisZ = root.InverseTransformVector(new Vector3(0f, 0f, worldExt.z));
            hasHeartCenterOffset = true;
            hasHeartBounds = true;
            return;
        }

        heartCenterLocalOffset = Vector3.zero;
        hasHeartCenterOffset = false;
        hasHeartBounds = false;
    }

    private float GetProjectedHeartHalfExtent(Vector3 worldNormal)
    {
        Transform root = ResolveTargetModel();
        if (root == null || !hasHeartBounds) return 0f;

        Vector3 worldAxisX;
        Vector3 worldAxisY;
        Vector3 worldAxisZ;

        if (heartbeatPulse != null && heartbeatPulse.TargetTransform == root && heartbeatPulse.BaseScale != Vector3.zero)
        {
            worldAxisX = root.rotation * Vector3.Scale(heartLocalAxisX, heartbeatPulse.BaseScale);
            worldAxisY = root.rotation * Vector3.Scale(heartLocalAxisY, heartbeatPulse.BaseScale);
            worldAxisZ = root.rotation * Vector3.Scale(heartLocalAxisZ, heartbeatPulse.BaseScale);
        }
        else
        {
            worldAxisX = root.TransformVector(heartLocalAxisX);
            worldAxisY = root.TransformVector(heartLocalAxisY);
            worldAxisZ = root.TransformVector(heartLocalAxisZ);
        }

        return Mathf.Abs(Vector3.Dot(worldNormal, worldAxisX)) +
               Mathf.Abs(Vector3.Dot(worldNormal, worldAxisY)) +
               Mathf.Abs(Vector3.Dot(worldNormal, worldAxisZ));
    }

    /// <summary>
    /// Computes effective travel depth bounds, clamping tightly around the heart model when clampToHeartBounds is enabled.
    /// </summary>
    public void GetEffectiveDepthBounds(out float effectiveMin, out float effectiveMax)
    {
        EnsureValidDepthBounds();
        effectiveMin = minSliceDepth;
        effectiveMax = maxSliceDepth;

        if (!clampToHeartBounds) return;
        if (!hasHeartBounds) CacheHeartCenterOffset();
        if (!hasHeartBounds) return;

        Vector3 normal = GetNormalizedPlaneForward(slicePlaneTransform);
        float halfExtent = GetProjectedHeartHalfExtent(normal);
        if (halfExtent <= 1e-5f) return;

        float maxRadius = halfExtent + Mathf.Max(0f, heartBoundsPadding);
        float clampedMin = Mathf.Max(minSliceDepth, -maxRadius);
        float clampedMax = Mathf.Min(maxSliceDepth, maxRadius);

        if (clampedMin <= clampedMax)
        {
            effectiveMin = clampedMin;
            effectiveMax = clampedMax;
        }
    }

    private float ClampDepthToBounds(float depth)
    {
        GetEffectiveDepthBounds(out float minD, out float maxD);
        return Mathf.Clamp(depth, minD, maxD);
    }

    private Vector3 GetHeartAnchorPosition()
    {
        Transform root = ResolveTargetModel();
        if (root == null) return Vector3.zero;

        if (!hasHeartCenterOffset)
        {
            CacheHeartCenterOffset();
        }

        if (heartbeatPulse != null && heartbeatPulse.TargetTransform == root && heartbeatPulse.BaseScale != Vector3.zero)
        {
            return root.position + (root.rotation * Vector3.Scale(heartCenterLocalOffset, heartbeatPulse.BaseScale));
        }

        return root.TransformPoint(heartCenterLocalOffset);
    }

    private static Vector3 GetNormalizedPlaneForward(Transform planeTransform)
    {
        if (planeTransform == null) return Vector3.forward;
        Vector3 forward = planeTransform.forward;
        return forward.sqrMagnitude > 1e-6f ? forward.normalized : Vector3.forward;
    }

    private void FindSlicePlane(bool createIfMissing = false)
    {
        if (slicePlaneTransform != null) return;

        Transform localPlane = transform.Find("SlicePlane");
        if (localPlane != null)
        {
            slicePlaneTransform = localPlane;
            return;
        }

        GameObject planeObj = GameObject.Find("SlicePlane");
        if (planeObj != null)
        {
            slicePlaneTransform = planeObj.transform;
            return;
        }

        if (createIfMissing && Application.isPlaying)
        {
            GameObject createdPlane = GameObject.CreatePrimitive(PrimitiveType.Quad);
            createdPlane.name = "SlicePlane";
            Collider col = createdPlane.GetComponent<Collider>();
            if (col != null) Destroy(col);
            Vector3 anchor = GetHeartAnchorPosition();
            createdPlane.transform.position = anchor + (Vector3.forward * ClampDepthToBounds(currentDepth));
            createdPlane.transform.rotation = Quaternion.identity;
            createdPlane.transform.localScale = new Vector3(1.8f, 1.8f, 1f);
            slicePlaneTransform = createdPlane.transform;
            EnsureSliceCapSetup();
            UpdateSliceCapVisibility();
        }
    }

    public void EnsureSliceCapSetup()
    {
        if (slicePlaneTransform == null) return;

        MeshRenderer capRenderer = slicePlaneTransform.GetComponent<MeshRenderer>();
        MeshFilter capFilter = slicePlaneTransform.GetComponent<MeshFilter>();
        if (capFilter == null && Application.isPlaying)
        {
            GameObject tempQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            Mesh quadMesh = tempQuad.GetComponent<MeshFilter>().sharedMesh;
            Destroy(tempQuad);
            capFilter = slicePlaneTransform.gameObject.AddComponent<MeshFilter>();
            capFilter.sharedMesh = quadMesh;
        }
        if (capRenderer == null && Application.isPlaying)
        {
            capRenderer = slicePlaneTransform.gameObject.AddComponent<MeshRenderer>();
        }

        if (slicePlaneTransform.localScale.x < 1.5f || slicePlaneTransform.localScale.y < 1.5f)
        {
            slicePlaneTransform.localScale = new Vector3(1.8f, 1.8f, 1f);
        }

        if (capRenderer != null)
        {
            capRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            capRenderer.receiveShadows = false;
            if (crossSectionCapShader == null)
            {
                crossSectionCapShader = Shader.Find(CrossSectionCapShaderName);
            }

            Material capMat = sliceCapMaterial != null
                ? sliceCapMaterial
                : (Application.isPlaying ? capRenderer.material : capRenderer.sharedMaterial);

            if ((capMat == null || capMat.shader == null || capMat.shader.name != CrossSectionCapShaderName) && crossSectionCapShader != null)
            {
                capMat = new Material(crossSectionCapShader);
                capMat.name = "CrossSectionCapMaterial";
                sliceCapMaterial = capMat;
            }

            if (capMat != null)
            {
                sliceCapMaterial = capMat;
                capRenderer.sharedMaterial = capMat;
            }
        }
    }

    private void UpdateSliceCapVisibility()
    {
        if (slicePlaneTransform == null) return;
        MeshRenderer capRenderer = slicePlaneTransform.GetComponent<MeshRenderer>();
        if (capRenderer != null)
        {
            capRenderer.enabled = isSlicingActive;
        }
    }

    private void AlignSlicePlaneWithHeart()
    {
        if (slicePlaneTransform == null) return;

        currentDepth = ClampDepthToBounds(currentDepth);

        Vector3 heartAnchor = GetHeartAnchorPosition();
        Vector3 normal = GetNormalizedPlaneForward(slicePlaneTransform);
        slicePlaneTransform.position = heartAnchor + (normal * currentDepth);
    }

    private bool SyncFromExternalTransformIfChanged()
    {
        if (!hasSyncedPlaneState || slicePlaneTransform == null) return false;

        bool posChanged = Vector3.SqrMagnitude(slicePlaneTransform.position - lastSyncedPlanePos) > 1e-6f;
        bool rotChanged = Quaternion.Angle(slicePlaneTransform.rotation, lastSyncedPlaneRot) > 0.01f;
        if (!posChanged && !rotChanged) return false;

        Vector3 anchor = GetHeartAnchorPosition();
        Vector3 normal = GetNormalizedPlaneForward(slicePlaneTransform);
        currentDepth = ClampDepthToBounds(Vector3.Dot(slicePlaneTransform.position - anchor, normal));
        currentPlaneEuler = slicePlaneTransform.localEulerAngles;
        return true;
    }

    private void CacheSyncedPlaneState()
    {
        if (slicePlaneTransform == null) return;
        lastSyncedPlanePos = slicePlaneTransform.position;
        lastSyncedPlaneRot = slicePlaneTransform.rotation;
        lastHeartAnchor = GetHeartAnchorPosition();
        hasSyncedPlaneState = true;
    }

    private void FindTargetMaterial()
    {
        if (heartRenderer == null)
        {
            FindTargetRenderers();
        }

        if (heartRenderer != null)
        {
            Material rendererMat = Application.isPlaying ? heartRenderer.material : heartRenderer.sharedMaterial;
            if (targetMaterial == null || (Application.isPlaying && targetMaterial != rendererMat))
            {
                targetMaterial = rendererMat;
            }
        }
    }

    private Shader ResolveCrossSectionShader()
    {
        if (crossSectionShader != null && crossSectionShader.name == CrossSectionShaderName)
        {
            return crossSectionShader;
        }

        Shader found = Shader.Find(CrossSectionShaderName);
        if (found != null)
        {
            crossSectionShader = found;
            return crossSectionShader;
        }

        if (!loggedMissingShaderWarning)
        {
            loggedMissingShaderWarning = true;
            Debug.LogWarning($"[OrganSlicer] Shader '{CrossSectionShaderName}' could not be located.");
        }

        return null;
    }

    private static void ApplyCrossSectionShaderToMaterial(Material mat, Shader crossShader)
    {
        if (mat == null || crossShader == null) return;

        bool alreadyUsingCrossShader = mat.shader == crossShader ||
                                       (mat.shader != null && mat.shader.name == CrossSectionShaderName);
        if (alreadyUsingCrossShader && mat.HasProperty(SlicePlanePropertyId))
        {
            return;
        }

        Texture preservedTex = mat.HasProperty(BaseMapPropertyId) ? mat.GetTexture(BaseMapPropertyId) : null;
        if (preservedTex == null && mat.HasProperty(MainTexPropertyId))
        {
            preservedTex = mat.GetTexture(MainTexPropertyId);
        }
        if (preservedTex == null)
        {
            preservedTex = mat.mainTexture;
        }

        bool hasColor = mat.HasProperty(BaseColorPropertyId) || mat.HasProperty(ColorPropertyId);
        Color preservedColor = mat.HasProperty(BaseColorPropertyId)
            ? mat.GetColor(BaseColorPropertyId)
            : (mat.HasProperty(ColorPropertyId) ? mat.GetColor(ColorPropertyId) : Color.white);

        mat.shader = crossShader;

        if (preservedTex != null && mat.HasProperty(BaseMapPropertyId))
        {
            mat.SetTexture(BaseMapPropertyId, preservedTex);
        }
        if (hasColor && mat.HasProperty(BaseColorPropertyId))
        {
            mat.SetColor(BaseColorPropertyId, preservedColor);
        }
    }

    /// <summary>
    /// Ensures the target material has the slicing shader Custom/CrossSectionHeart when real-time dissection occurs.
    /// </summary>
    public void EnsureSliceShader()
    {
        FindTargetMaterial();
        Shader crossShader = ResolveCrossSectionShader();
        if (crossShader == null) return;

        ApplyCrossSectionShaderToMaterial(targetMaterial, crossShader);

        for (int i = 0; i < heartRenderers.Count; i++)
        {
            Renderer r = heartRenderers[i];
            if (r == null) continue;

            Material[] mats = Application.isPlaying ? r.materials : r.sharedMaterials;
            if (mats == null) continue;

            for (int m = 0; m < mats.Length; m++)
            {
                ApplyCrossSectionShaderToMaterial(mats[m], crossShader);
            }
        }
    }

    /// <summary>
    /// Calculates the plane equation (Vector4) from slicePlaneTransform and updates the shader material.
    /// Plane equation: dot(worldPos, normal) - distance >= 0
    /// </summary>
    public void UpdateSlicePlaneShader()
    {
        FindSlicePlane(createIfMissing: false);
        if (slicePlaneTransform == null) return;

        if (targetMaterial == null)
        {
            FindTargetMaterial();
        }
        else if (Application.isPlaying && heartRenderer != null && heartRenderer.sharedMaterial != null && targetMaterial != heartRenderer.sharedMaterial)
        {
            // Keep synced if another subsystem (e.g. OrganStateManager) swapped renderer materials at runtime
            targetMaterial = heartRenderer.sharedMaterial;
        }

        // Plane normal (XYZ) and plane distance (W); shader applies _FlipClipSide sign uniformly
        Vector3 heartAnchor = GetHeartAnchorPosition();
        Vector3 planeForward = GetNormalizedPlaneForward(slicePlaneTransform);
        Vector3 clipNormal = flipClipSide ? -planeForward : planeForward;
        Vector3 planePos = slicePlaneTransform.position;
        float distance = Vector3.Dot(clipNormal, planePos);
        Vector4 planeVector = new Vector4(clipNormal.x, clipNormal.y, clipNormal.z, distance);
        Vector4 planePosVec = new Vector4(planePos.x, planePos.y, planePos.z, 0f);
        Vector4 planeNormVec = new Vector4(planeForward.x, planeForward.y, planeForward.z, 0f);
        Vector4 heartCenterVec = new Vector4(heartAnchor.x, heartAnchor.y, heartAnchor.z, 0f);
        float sliceFlag = isSlicingActive ? 1f : 0f;
        float flipFlag = flipClipSide ? 1f : 0f;
        float approxRadius = Mathf.Max(0.35f, GetProjectedHeartHalfExtent(planeForward));
        CurrentSlicePlane = planeVector;

        if (targetMaterial != null)
        {
            ApplyPropertiesToMaterial(targetMaterial, planeVector, planePosVec, planeNormVec, heartCenterVec, approxRadius, sliceFlag, flipFlag);
        }

        for (int i = 0; i < heartRenderers.Count; i++)
        {
            Renderer r = heartRenderers[i];
            if (r == null) continue;

            Material[] mats = r.sharedMaterials;
            if (mats == null) continue;

            for (int m = 0; m < mats.Length; m++)
            {
                Material mat = mats[m];
                if (mat != null && mat != targetMaterial)
                {
                    ApplyPropertiesToMaterial(mat, planeVector, planePosVec, planeNormVec, heartCenterVec, approxRadius, sliceFlag, flipFlag);
                }
            }
        }

        if (sliceCapMaterial != null)
        {
            ApplyPropertiesToMaterial(sliceCapMaterial, planeVector, planePosVec, planeNormVec, heartCenterVec, approxRadius, sliceFlag, flipFlag);
        }

        Shader.SetGlobalVector(SlicePlanePropertyId, planeVector);
        Shader.SetGlobalVector(PlanePosPropertyId, planePosVec);
        Shader.SetGlobalVector(PlaneNormalPropertyId, planeNormVec);
        Shader.SetGlobalVector(HeartCenterPropertyId, heartCenterVec);
        Shader.SetGlobalFloat(HeartRadiusPropertyId, approxRadius);
        Shader.SetGlobalFloat(SliceEnabledPropertyId, sliceFlag);
        Shader.SetGlobalFloat(FlipClipSidePropertyId, flipFlag);
        Shader.SetGlobalFloat(EdgeWidthPropertyId, cutEdgeWidth);
        Shader.SetGlobalFloat(CutEdgeWidthPropertyId, cutEdgeWidth);
    }

    private void ApplyPropertiesToMaterial(
        Material mat,
        Vector4 slicePlane,
        Vector4 planePos,
        Vector4 planeNormal,
        Vector4 heartCenter,
        float heartRadius,
        float sliceFlag,
        float flipFlag)
    {
        if (mat == null) return;
        if (mat.HasProperty(SlicePlanePropertyId)) mat.SetVector(SlicePlanePropertyId, slicePlane);
        if (mat.HasProperty(PlanePosPropertyId)) mat.SetVector(PlanePosPropertyId, planePos);
        if (mat.HasProperty(PlaneNormalPropertyId)) mat.SetVector(PlaneNormalPropertyId, planeNormal);
        if (mat.HasProperty(HeartCenterPropertyId)) mat.SetVector(HeartCenterPropertyId, heartCenter);
        if (mat.HasProperty(HeartRadiusPropertyId)) mat.SetFloat(HeartRadiusPropertyId, heartRadius);
        if (mat.HasProperty(SliceEnabledPropertyId)) mat.SetFloat(SliceEnabledPropertyId, sliceFlag);
        if (mat.HasProperty(FlipClipSidePropertyId)) mat.SetFloat(FlipClipSidePropertyId, flipFlag);
        if (mat.HasProperty(EdgeWidthPropertyId)) mat.SetFloat(EdgeWidthPropertyId, cutEdgeWidth);
        if (mat.HasProperty(CutEdgeWidthPropertyId)) mat.SetFloat(CutEdgeWidthPropertyId, cutEdgeWidth);
    }

    /// <summary>
    /// Synchronizes OrganSlicer's tracked depth/orientation after an external transform edit and updates _SlicePlane.
    /// </summary>
    public void SyncFromSlicePlaneTransform()
    {
        FindSlicePlane(createIfMissing: false);
        if (slicePlaneTransform == null) return;

        Vector3 anchor = GetHeartAnchorPosition();
        Vector3 normal = GetNormalizedPlaneForward(slicePlaneTransform);
        currentDepth = ClampDepthToBounds(Vector3.Dot(slicePlaneTransform.position - anchor, normal));
        currentPlaneEuler = slicePlaneTransform.localEulerAngles;
        AlignSlicePlaneWithHeart();
        UpdateSlicePlaneShader();
        CacheSyncedPlaneState();
    }

    /// <summary>
    /// Updates slicing depth in real time from UDP hand-tracking data, filtered against sliceDepthThreshold.
    /// </summary>
    /// <param name="depthDelta">Depth delta movement along the slicing axis</param>
    public void UpdateSliceDepth(float depthDelta)
    {
        UpdateSliceRealtime(depthDelta, 0f);
    }

    /// <summary>
    /// Updates slicing plane orientation in real time from UDP hand-tracking data, filtered against sliceAngleThreshold.
    /// </summary>
    /// <param name="pitchDelta">Rotation around X axis</param>
    /// <param name="yawDelta">Rotation around Y axis</param>
    /// <param name="rollDelta">Rotation around Z axis</param>
    public void UpdateSliceAngle(float pitchDelta, float yawDelta = 0f, float rollDelta = 0f)
    {
        if (!isSlicingActive) return;

        pitchDelta = SanitizeFloat(pitchDelta);
        yawDelta = SanitizeFloat(yawDelta);
        rollDelta = SanitizeFloat(rollDelta);

        float maxDelta = Mathf.Max(Mathf.Abs(pitchDelta), Mathf.Abs(yawDelta), Mathf.Abs(rollDelta));
        if (maxDelta < sliceAngleThreshold) return;

        float angleSign = invertAngleDirection ? -1f : 1f;
        Vector3 eulerDelta = new Vector3(pitchDelta, yawDelta, rollDelta) * (angleSensitivity * angleSign);
        ApplySliceTransform(false, 0f, true, eulerDelta);
    }

    /// <summary>
    /// Unified real-time handler for combined depth and angle tracking streamed over UDP port 5052.
    /// Gated strictly by IsSlicingActive so normal rotation and pinch-zoom never accidentally slice.
    /// </summary>
    public void UpdateSliceRealtime(float depthDelta, float angleDelta = 0f, Vector3 angleAxes = default)
    {
        if (!isSlicingActive) return;

        depthDelta = SanitizeFloat(depthDelta);
        angleDelta = SanitizeFloat(angleDelta);
        angleAxes = new Vector3(SanitizeFloat(angleAxes.x), SanitizeFloat(angleAxes.y), SanitizeFloat(angleAxes.z));

        bool hasAxesVector = angleAxes.sqrMagnitude > 1e-8f;
        bool isUnitAxisWithScalarAngle = hasAxesVector &&
                                         !Mathf.Approximately(angleDelta, 0f) &&
                                         Mathf.Approximately(angleAxes.sqrMagnitude, 1f);

        bool hasDepth = Mathf.Abs(depthDelta) >= sliceDepthThreshold;
        bool hasAngle;
        if (!hasAxesVector || isUnitAxisWithScalarAngle)
        {
            hasAngle = Mathf.Abs(angleDelta) >= sliceAngleThreshold;
        }
        else
        {
            float maxAxis = Mathf.Max(Mathf.Abs(angleAxes.x), Mathf.Abs(angleAxes.y), Mathf.Abs(angleAxes.z));
            hasAngle = (maxAxis >= sliceAngleThreshold) || (angleAxes.sqrMagnitude >= (sliceAngleThreshold * sliceAngleThreshold));
        }

        if (!hasDepth && !hasAngle) return;

        float effectiveDepthDelta = invertDepthDirection ? -depthDelta : depthDelta;
        float angleSign = invertAngleDirection ? -1f : 1f;

        if (useKalmanFiltering)
        {
            float dt = Mathf.Clamp(Time.deltaTime, 0.005f, 0.05f);
            if (hasDepth) effectiveDepthDelta = depthKalmanFilter.FilterDelta(effectiveDepthDelta, dt);
            if (hasAngle) angleDelta = angleKalmanFilter.FilterDelta(angleDelta, dt);
        }

        Vector3 eulerDelta = Vector3.zero;
        if (hasAngle)
        {
            if (isUnitAxisWithScalarAngle)
            {
                eulerDelta = angleAxes.normalized * (angleDelta * angleSensitivity * angleSign);
            }
            else if (hasAxesVector)
            {
                eulerDelta = angleAxes * (angleSensitivity * angleSign);
            }
            else
            {
                eulerDelta = new Vector3(0f, angleDelta * angleSensitivity * angleSign, 0f);
            }
        }

        ApplySliceTransform(hasDepth, effectiveDepthDelta, hasAngle, eulerDelta);
    }

    private void ApplySliceTransform(bool applyDepth, float depthDelta, bool applyAngle, Vector3 eulerDelta)
    {
        FindSlicePlane(createIfMissing: true);
        if (slicePlaneTransform == null) return;

        EnsureValidDepthBounds();
        SyncFromExternalTransformIfChanged();

        if (applyAngle)
        {
            Quaternion deltaRot = Quaternion.Normalize(Quaternion.Euler(eulerDelta));
            slicePlaneTransform.rotation = Quaternion.Normalize(slicePlaneTransform.rotation * deltaRot);
            currentPlaneEuler = slicePlaneTransform.localEulerAngles;
        }

        if (applyDepth)
        {
            currentDepth = ClampDepthToBounds(currentDepth + (depthDelta * depthSensitivity));
        }

        AlignSlicePlaneWithHeart();
        EnsureSliceShader();
        UpdateSlicePlaneShader();
        CacheSyncedPlaneState();

        if (applyDepth) OnSliceDepthChanged?.Invoke(currentDepth);
        if (applyAngle) OnSliceAngleChanged?.Invoke(currentPlaneEuler);
    }

    private static float SanitizeFloat(float value)
    {
        return (float.IsNaN(value) || float.IsInfinity(value)) ? 0f : value;
    }

    /// <summary>
    /// Directly sets absolute slice plane depth.
    /// </summary>
    public void SetSliceDepth(float absoluteDepth)
    {
        absoluteDepth = SanitizeFloat(absoluteDepth);
        FindSlicePlane(createIfMissing: true);
        if (slicePlaneTransform == null) return;

        currentDepth = ClampDepthToBounds(absoluteDepth);
        AlignSlicePlaneWithHeart();

        EnsureSliceShader();
        UpdateSlicePlaneShader();
        CacheSyncedPlaneState();
        OnSliceDepthChanged?.Invoke(currentDepth);
    }

    /// <summary>
    /// Applies a standard anatomical cutting plane preset (Axial = 1, Coronal = 2, Sagittal = 3) centered on the heart.
    /// </summary>
    public void ApplyPlanePreset(SlicePlanePreset preset)
    {
        FindSlicePlane(createIfMissing: true);
        EnsureSliceCapSetup();
        if (slicePlaneTransform == null) return;

        Quaternion targetRot = Quaternion.identity;
        switch (preset)
        {
            case SlicePlanePreset.Axial:
                targetRot = Quaternion.LookRotation(Vector3.up, Vector3.forward);
                break;
            case SlicePlanePreset.Coronal:
                targetRot = Quaternion.identity;
                break;
            case SlicePlanePreset.Sagittal:
                targetRot = Quaternion.LookRotation(Vector3.right, Vector3.up);
                break;
        }

        slicePlaneTransform.rotation = Quaternion.Normalize(targetRot);
        currentPlaneEuler = slicePlaneTransform.localEulerAngles;
        currentDepth = 0f;

        if (!isSlicingActive)
        {
            SetSlicingActive(true, recenterIfOutside: false);
        }
        else
        {
            AlignSlicePlaneWithHeart();
            EnsureSliceShader();
            UpdateSlicePlaneShader();
            CacheSyncedPlaneState();
        }
        Debug.Log($"<color=#22D3EE>[OrganSlicer]</color> Applied {preset} slice preset (Depth: 0.00).");
    }

    /// <summary>
    /// Explicitly activates or deactivates Slice Mode, gating UDP 5052 updates and Solid Stencil Cap rendering.
    /// </summary>
    public void SetSlicingActive(bool active, bool recenterIfOutside = true)
    {
        if (!active)
        {
            ResetSlice();
            return;
        }

        isSlicingActive = true;
        isSliced = true;
        depthKalmanFilter.Reset();
        angleKalmanFilter.Reset();

        FindSlicePlane(createIfMissing: true);
        EnsureSliceCapSetup();

        if (recenterIfOutside)
        {
            GetEffectiveDepthBounds(out float minD, out float maxD);
            if (currentDepth <= minD + 0.04f || currentDepth >= maxD - 0.04f)
            {
                currentDepth = 0f;
            }
        }

        EnsureSliceShader();
        AlignSlicePlaneWithHeart();
        UpdateSliceCapVisibility();
        UpdateSlicePlaneShader();
        CacheSyncedPlaneState();

        OnSliceStateChanged?.Invoke(true);
        Debug.Log("<color=#22D3EE>[OrganSlicer]</color> Slice Mode ENABLED (press S to toggle, 1/2/3 presets, F flip, R reset, Up/Down sweep).");
    }

    /// <summary>
    /// Executes surgical dissection, animates halves, and triggers patient vitals trauma.
    /// </summary>
    public void ExecuteSlice()
    {
        SetSlicingActive(true, recenterIfOutside: true);

        // 1. Reveal internal cross-section cutaway
        if (crossSectionCutaway != null)
        {
            crossSectionCutaway.SetActive(true);
        }

        // 2. Show cutting plane laser momentarily
        if (slicePlaneIndicator != null)
        {
            slicePlaneIndicator.SetActive(true);
            StartCoroutine(HidePlaneAfterDelay(1.2f));
        }

        // 3. Animate dissected halves parting
        if (leftHalf != null && rightHalf != null)
        {
            if (sliceAnimCoroutine != null) StopCoroutine(sliceAnimCoroutine);
            sliceAnimCoroutine = StartCoroutine(AnimateHalvesSeparation(true));
        }

        // 4. Trigger Patient Vitals Trauma Spike
        if (vitalsManager != null)
        {
            vitalsManager.TriggerTraumaSpike("Surgical Cardiac Incision / Dissection", 1.25f);
        }
    }

    /// <summary>
    /// Restores organ back into unified whole and turns Slice Mode OFF cleanly.
    /// </summary>
    public void ResetSlice()
    {
        isSlicingActive = false;
        isSliced = false;

        if (crossSectionCutaway != null)
        {
            crossSectionCutaway.SetActive(false);
        }

        if (slicePlaneIndicator != null)
        {
            slicePlaneIndicator.SetActive(false);
        }

        if (leftHalf != null && rightHalf != null)
        {
            if (sliceAnimCoroutine != null) StopCoroutine(sliceAnimCoroutine);
            sliceAnimCoroutine = StartCoroutine(AnimateHalvesSeparation(false));
        }

        FindSlicePlane(createIfMissing: false);
        depthKalmanFilter.Reset();
        angleKalmanFilter.Reset();
        if (slicePlaneTransform != null)
        {
            slicePlaneTransform.rotation = Quaternion.Normalize(initialPlaneRot);
            currentPlaneEuler = slicePlaneTransform.localEulerAngles;
            GetEffectiveDepthBounds(out float minD, out float maxD);
            currentDepth = ClampDepthToBounds(flipClipSide ? maxD : minD);
            AlignSlicePlaneWithHeart();
        }

        UpdateSliceCapVisibility();
        UpdateSlicePlaneShader();
        CacheSyncedPlaneState();

        OnSliceStateChanged?.Invoke(false);
        Debug.Log("<color=#00FFB4>[OrganSlicer]</color> Slice reset cleanly to full uncut heart.");
    }

    /// <summary>
    /// Toggles between active cross-section slicing and full uncut organ.
    /// </summary>
    public void ToggleSlice()
    {
        if (isSlicingActive)
        {
            ResetSlice();
        }
        else
        {
            SetSlicingActive(true, recenterIfOutside: true);
        }
    }

    private IEnumerator AnimateHalvesSeparation(bool separate)
    {
        float elapsed = 0f;
        Vector3 leftStart = leftHalf.localPosition;
        Vector3 rightStart = rightHalf.localPosition;

        Vector3 leftTarget = separate ? (leftInitialPos + Vector3.left * separationDistance) : leftInitialPos;
        Vector3 rightTarget = separate ? (rightInitialPos + Vector3.right * separationDistance) : rightInitialPos;

        while (elapsed < sliceAnimDuration)
        {
            elapsed += Time.deltaTime;
            float t = Mathf.SmoothStep(0f, 1f, elapsed / sliceAnimDuration);
            leftHalf.localPosition = Vector3.Lerp(leftStart, leftTarget, t);
            rightHalf.localPosition = Vector3.Lerp(rightStart, rightTarget, t);
            yield return null;
        }

        leftHalf.localPosition = leftTarget;
        rightHalf.localPosition = rightTarget;
        sliceAnimCoroutine = null;
    }

    private IEnumerator HidePlaneAfterDelay(float delay)
    {
        yield return new WaitForSeconds(delay);
        if (slicePlaneIndicator != null) slicePlaneIndicator.SetActive(false);
    }
}
