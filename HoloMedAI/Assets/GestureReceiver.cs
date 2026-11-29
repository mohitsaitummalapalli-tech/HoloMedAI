using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

namespace HoloMedAI.Gestures
{
    /// <summary>
    /// HoloMed AI - Category 2: Gesture Subsystem & Command Bus
    /// File: GestureReceiver.cs
    /// 
    /// Architecture:
    /// External Computer Vision / MediaPipe Engine (Outside Unity):
    ///   Camera -> Landmark Detection -> Gesture Classification -> JSON Generation -> UDP (Port 5052)
    /// 
    /// Unity GestureReceiver (Inside Unity):
    ///   UDP Reception -> JSON Deserialization -> Validation -> Main-Thread Queue -> Command Router -> Subsystems
    [System.Serializable]
    public class GestureVector2Event : UnityEngine.Events.UnityEvent<float, float> { }

    [System.Serializable]
    public class GestureFloatEvent : UnityEngine.Events.UnityEvent<float> { }

    [DisallowMultipleComponent]
    public class GestureReceiver : MonoBehaviour
    {
        [Header("Target 3D Model")]
        [Tooltip("Assign the root Transform of your 3D Anatomical Organ (e.g. Heart)")]
        [SerializeField] private Transform targetModel;

        private const int MaxUdpDatagramBytes = 4096;

        [Header("Network Configuration")]
        [Tooltip("UDP Port matching external Python CV engine (Default: 5052)")]
        [SerializeField] private int udpPort = 5052;
        [Tooltip("Restrict incoming UDP control packets strictly to loopback (127.0.0.1 / ::1).")]
        [SerializeField] private bool loopbackOnly = true;

        [Header("Confidence & Validation")]
        [Tooltip("Minimum confidence threshold [0.0 - 1.0]. Packets below this threshold will be discarded.")]
        [Range(0.1f, 1.0f)]
        [SerializeField] private float minimumConfidence = 0.75f;

        [Header("Interaction Calibration")]
        [Tooltip("Pan / Translation speed multiplier.")]
        [SerializeField] private float moveSpeed = 1.0f;

        [Tooltip("Zoom / Scale speed multiplier.")]
        [SerializeField] private float zoomSpeed = 1.0f;

        [Tooltip("Rotation speed multiplier.")]
        [SerializeField] private float rotationSpeed = 1.0f;

        [Tooltip("Scale limits")]
        [SerializeField] private float minScale = 0.1f;
        [SerializeField] private float maxScale = 5.0f;

        [Header("Logging & Diagnostics")]
        [Tooltip("Configure verbosity level for console diagnostics")]
        [SerializeField] private GestureLogLevel logLevel = GestureLogLevel.INFO;

        [Header("Real-Time Slicing Calibration (UDP 5052)")]
        [Tooltip("Minimum depth movement required to update cross-section slicing plane (suppresses sensor jitter).")]
        [Range(0.0005f, 0.05f)]
        [SerializeField] private float sliceDepthThreshold = 0.003f;

        [Tooltip("Minimum angular rotation in degrees required to tilt/rotate the cross-section slicing plane.")]
        [Range(0.1f, 10.0f)]
        [SerializeField] private float sliceAngleThreshold = 0.5f;

        [Tooltip("Sensitivity multiplier for incoming slice depth movements.")]
        [Range(1f, 30f)]
        [SerializeField] private float sliceDepthSensitivity = 8.0f;

        [Tooltip("Sensitivity multiplier for incoming slice plane angle movements.")]
        [Range(0.5f, 10f)]
        [SerializeField] private float sliceAngleSensitivity = 1.5f;

        [Tooltip("Invert incoming slice depth movement if the cut moves opposite to hand motion.")]
        [SerializeField] private bool invertSliceDepth = false;

        [Tooltip("Invert incoming slice angle tilt if plane rotation moves opposite to hand motion.")]
        [SerializeField] private bool invertSliceAngle = false;

        [Tooltip("Flip clip side / plane normal sign if the opposite half of the heart is sliced away.")]
        [SerializeField] private bool flipSliceClipSide = false;

        [Tooltip("Automatically clamp slice travel bounds tightly around the heart model.")]
        [SerializeField] private bool clampSliceToHeartBounds = true;

        [Tooltip("Padding (world units) beyond the heart mesh surface along the cutting plane normal.")]
        [Range(0f, 0.5f)]
        [SerializeField] private float sliceBoundsPadding = 0.08f;

        public float SliceDepthThreshold
        {
            get => sliceDepthThreshold;
            set
            {
                sliceDepthThreshold = Mathf.Max(0.0001f, value);
                if (organSlicer != null) organSlicer.SliceDepthThreshold = sliceDepthThreshold;
            }
        }

        public float SliceAngleThreshold
        {
            get => sliceAngleThreshold;
            set
            {
                sliceAngleThreshold = Mathf.Max(0.01f, value);
                if (organSlicer != null) organSlicer.SliceAngleThreshold = sliceAngleThreshold;
            }
        }

        public float SliceDepthSensitivity
        {
            get => sliceDepthSensitivity;
            set
            {
                sliceDepthSensitivity = value;
                if (organSlicer != null) organSlicer.DepthSensitivity = value;
            }
        }

        public float SliceAngleSensitivity
        {
            get => sliceAngleSensitivity;
            set
            {
                sliceAngleSensitivity = value;
                if (organSlicer != null) organSlicer.AngleSensitivity = value;
            }
        }

        public bool InvertSliceDepth
        {
            get => invertSliceDepth;
            set
            {
                invertSliceDepth = value;
                if (organSlicer != null) organSlicer.InvertDepthDirection = value;
            }
        }

        public bool InvertSliceAngle
        {
            get => invertSliceAngle;
            set
            {
                invertSliceAngle = value;
                if (organSlicer != null) organSlicer.InvertAngleDirection = value;
            }
        }

        public bool FlipSliceClipSide
        {
            get => flipSliceClipSide;
            set
            {
                flipSliceClipSide = value;
                if (organSlicer != null) organSlicer.FlipClipSide = value;
            }
        }

        public bool ClampSliceToHeartBounds
        {
            get => clampSliceToHeartBounds;
            set
            {
                clampSliceToHeartBounds = value;
                if (organSlicer != null) organSlicer.ClampToHeartBounds = value;
            }
        }

        public float SliceBoundsPadding
        {
            get => sliceBoundsPadding;
            set
            {
                sliceBoundsPadding = Mathf.Max(0f, value);
                if (organSlicer != null) organSlicer.HeartBoundsPadding = sliceBoundsPadding;
            }
        }

        private void SyncSlicerSettings()
        {
            if (organSlicer == null) return;
            organSlicer.SliceDepthThreshold = sliceDepthThreshold;
            organSlicer.SliceAngleThreshold = sliceAngleThreshold;
            organSlicer.DepthSensitivity = sliceDepthSensitivity;
            organSlicer.AngleSensitivity = sliceAngleSensitivity;
            organSlicer.InvertDepthDirection = invertSliceDepth;
            organSlicer.InvertAngleDirection = invertSliceAngle;
            organSlicer.FlipClipSide = flipSliceClipSide;
            organSlicer.ClampToHeartBounds = clampSliceToHeartBounds;
            organSlicer.HeartBoundsPadding = sliceBoundsPadding;
            if (targetModel != null && organSlicer.targetModel == null)
            {
                organSlicer.TargetModel = targetModel;
            }
        }

        [Header("Attached Subsystem Controllers (Optional Override)")]
        [SerializeField] private ModelManipulationController manipulationController;
        [SerializeField] private AnatomySelectionController anatomyController;
        [SerializeField] private NavigationController navigationController;
        [SerializeField] private GestureStateManager stateManager;
        [SerializeField] private ApplicationStateManager applicationStateManager;

        [Header("Category 1 Gesture Pipeline UnityEvents")]
        [SerializeField] private GestureVector2Event onRotate = new GestureVector2Event();
        [SerializeField] private GestureFloatEvent onZoom = new GestureFloatEvent();
        [SerializeField] private GestureVector2Event onPan = new GestureVector2Event();
        [SerializeField] private UnityEngine.Events.UnityEvent onSlice = new UnityEngine.Events.UnityEvent();
        [SerializeField] private UnityEngine.Events.UnityEvent onPinch = new UnityEngine.Events.UnityEvent();

        public GestureVector2Event OnRotateEvent => onRotate;
        public GestureFloatEvent OnZoomEvent => onZoom;
        public GestureVector2Event OnPanEvent => onPan;
        public UnityEngine.Events.UnityEvent OnSliceEvent => onSlice;
        public UnityEngine.Events.UnityEvent OnPinchEvent => onPinch;

        // C# Action delegates
        public Action<float, float> OnRotate;
        public Action<float> OnZoom;
        public Action<float, float> OnPan;
        public Action OnSlice;
        public Action OnPinch;

        [Header("Category 1 Direct Component References")]
        [SerializeField] private ModelManipulator modelManipulator;
        [SerializeField] private OrganSlicer organSlicer;
        [SerializeField] private HoloMedAI.Anatomy.MeshKnifeSlicer meshKnifeSlicer;
        [SerializeField] private HoloMedAI.Anatomy.SlicedPieceController slicedPieceController;
        [SerializeField] private ModelRotator modelRotator;

        public ModelManipulator Manipulator
        {
            get => modelManipulator;
            set => modelManipulator = value;
        }

        public OrganSlicer Slicer
        {
            get => organSlicer;
            set => organSlicer = value;
        }

        public HoloMedAI.Anatomy.MeshKnifeSlicer KnifeSlicer
        {
            get => meshKnifeSlicer;
            set => meshKnifeSlicer = value;
        }

        public HoloMedAI.Anatomy.SlicedPieceController PieceController
        {
            get => slicedPieceController;
            set => slicedPieceController = value;
        }

        public ModelRotator Rotator
        {
            get => modelRotator;
            set => modelRotator = value;
        }

        public void WireCategory1Pipeline(ModelManipulator manipulator, OrganSlicer slicer, ModelRotator rotator = null)
        {
            this.modelManipulator = manipulator;
            this.organSlicer = slicer;
            if (rotator != null) this.modelRotator = rotator;

            OnRotate = null;
            OnZoom = null;
            OnPan = null;
            OnSlice = null;
            OnPinch = null;

            if (this.modelRotator != null)
            {
                OnRotate += this.modelRotator.Rotate;
            }
            else if (manipulator != null)
            {
                OnRotate += manipulator.Rotate;
            }

            if (manipulator != null)
            {
                OnZoom += manipulator.Zoom;
                OnPan += manipulator.Move;
            }

            if (slicer != null)
            {
                SyncSlicerSettings();
                // Legacy OrganSlicer auto-trigger disabled: physical 3D cuts run via MeshKnifeSlicer (KNIFE_CUT / KNIFE_TRAIL).
            }
        }

        public void WireCategory1Pipeline(ModelManipulator manipulator, OrganSlicer slicer)
        {
            WireCategory1Pipeline(manipulator, slicer, modelRotator);
        }

        // Thread-Safe Datagram Queue
        private readonly ConcurrentQueue<string> packetQueue = new ConcurrentQueue<string>();
        private Thread udpThread;
        private UdpClient udpClient;
        private volatile bool isListening = false;

        // Command Router
        private GestureCommandRouter commandRouter;

        public Transform TargetModel
        {
            get => targetModel != null ? targetModel : (targetModel = GameObject.Find("Heart")?.transform ?? transform);
            set => targetModel = value;
        }

        private void AutoResolveReferences(bool includeSceneLookup)
        {
            if (targetModel == null)
            {
                GameObject heartObj = GameObject.Find("Heart");
                targetModel = heartObj != null ? heartObj.transform : transform;
            }
            if (modelRotator == null)
            {
                modelRotator = GetComponent<ModelRotator>() ??
                               (targetModel != null ? targetModel.GetComponent<ModelRotator>() : null) ??
                               (includeSceneLookup ? ModelRotator.Instance : null);
            }
            if (modelManipulator == null)
            {
                modelManipulator = GetComponent<ModelManipulator>() ??
                                   (targetModel != null ? targetModel.GetComponent<ModelManipulator>() : null);
            }
            if (organSlicer == null)
            {
                organSlicer = GetComponent<OrganSlicer>() ??
                              (targetModel != null ? targetModel.GetComponent<OrganSlicer>() : null) ??
                              (includeSceneLookup ? FindAnyObjectByType<OrganSlicer>() : null);
            }
            if (meshKnifeSlicer == null)
            {
                meshKnifeSlicer = GetComponent<HoloMedAI.Anatomy.MeshKnifeSlicer>() ??
                                  (targetModel != null ? targetModel.GetComponent<HoloMedAI.Anatomy.MeshKnifeSlicer>() : null) ??
                                  (includeSceneLookup ? FindAnyObjectByType<HoloMedAI.Anatomy.MeshKnifeSlicer>() : null);
            }
            if (slicedPieceController == null)
            {
                slicedPieceController = GetComponent<HoloMedAI.Anatomy.SlicedPieceController>() ??
                                        (targetModel != null ? targetModel.GetComponent<HoloMedAI.Anatomy.SlicedPieceController>() : null) ??
                                        (includeSceneLookup ? FindAnyObjectByType<HoloMedAI.Anatomy.SlicedPieceController>() : null);
            }

            SyncSlicerSettings();

            if (commandRouter != null)
            {
                commandRouter.MinimumConfidence = minimumConfidence;
                commandRouter.LogLevel = logLevel;
            }
        }

        private HoloMedAI.Anatomy.MeshKnifeSlicer ResolveMeshKnifeSlicer()
        {
            if (meshKnifeSlicer == null)
            {
                meshKnifeSlicer = GetComponent<HoloMedAI.Anatomy.MeshKnifeSlicer>() ??
                                  (targetModel != null ? targetModel.GetComponent<HoloMedAI.Anatomy.MeshKnifeSlicer>() : null) ??
                                  FindAnyObjectByType<HoloMedAI.Anatomy.MeshKnifeSlicer>();
            }
            return meshKnifeSlicer;
        }

        private HoloMedAI.Anatomy.SlicedPieceController ResolvePieceController()
        {
            if (slicedPieceController == null)
            {
                slicedPieceController = GetComponent<HoloMedAI.Anatomy.SlicedPieceController>() ??
                                        (targetModel != null ? targetModel.GetComponent<HoloMedAI.Anatomy.SlicedPieceController>() : null) ??
                                        FindAnyObjectByType<HoloMedAI.Anatomy.SlicedPieceController>();
            }
            return slicedPieceController;
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            AutoResolveReferences(includeSceneLookup: false);
        }

        private void Reset()
        {
            AutoResolveReferences(includeSceneLookup: false);
        }
#endif
        public int UdpPort => udpPort;
        public float MinimumConfidence => minimumConfidence;
        public GestureLogLevel LogLevel => logLevel;

        private void Awake()
        {
            AutoResolveReferences(includeSceneLookup: true);

            // Auto-locate or attach required controllers
            if (manipulationController == null)
            {
                manipulationController = GetComponent<ModelManipulationController>() ?? gameObject.AddComponent<ModelManipulationController>();
            }
            manipulationController.TargetModel = targetModel;

            if (anatomyController == null)
            {
                anatomyController = GetComponent<AnatomySelectionController>() ?? gameObject.AddComponent<AnatomySelectionController>();
            }

            if (navigationController == null)
            {
                navigationController = GetComponent<NavigationController>() ?? gameObject.AddComponent<NavigationController>();
            }

            if (stateManager == null)
            {
                stateManager = GetComponent<GestureStateManager>() ?? gameObject.AddComponent<GestureStateManager>();
            }

            if (applicationStateManager == null)
            {
                applicationStateManager = GetComponent<ApplicationStateManager>() ?? gameObject.AddComponent<ApplicationStateManager>();
            }

            // Auto-wire Category 1 components
            WireCategory1Pipeline(modelManipulator, organSlicer, modelRotator);

            // Initialize centralized Command Router
            commandRouter = new GestureCommandRouter(
                anatomyController,
                manipulationController,
                navigationController,
                stateManager,
                applicationStateManager,
                minimumConfidence,
                logLevel
            );
        }

        private void OnEnable()
        {
            AutoResolveReferences(includeSceneLookup: true);
            WireCategory1Pipeline(modelManipulator, organSlicer, modelRotator);
        }

        private void Start()
        {
            StartUDPListener();
        }



        /// <summary>
        /// Starts the background UDP listener thread.
        /// </summary>
        public void StartUDPListener()
        {
            if (isListening) return;

            try
            {
                udpClient = new UdpClient();
                udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                IPAddress bindAddress = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
                udpClient.Client.Bind(new IPEndPoint(bindAddress, udpPort));

                isListening = true;
                udpThread = new Thread(new ThreadStart(UDPListenWorker))
                {
                    IsBackground = true,
                    Name = "HoloMedAI_Gesture_UDP_Worker"
                };
                udpThread.Start();

                Log(GestureLogLevel.INFO, $"Listening for external CV gesture stream on {bindAddress}:{udpPort}. Target: '{targetModel.name}'");
            }
            catch (Exception ex)
            {
                Log(GestureLogLevel.ERROR, $"Failed to bind UDP port {udpPort}: {ex.Message}");
            }
        }

        /// <summary>
        /// Background worker thread: captures UDP datagrams and enqueues them for main thread execution.
        /// </summary>
        private void UDPListenWorker()
        {
            IPEndPoint remoteEndPoint = new IPEndPoint(IPAddress.Any, 0);

            while (isListening)
            {
                try
                {
                    byte[] data = udpClient.Receive(ref remoteEndPoint);
                    if (loopbackOnly && (remoteEndPoint == null || !IPAddress.IsLoopback(remoteEndPoint.Address)))
                    {
                        continue;
                    }
                    if (data != null && data.Length > 0 && data.Length <= MaxUdpDatagramBytes)
                    {
                        string rawJson = Encoding.UTF8.GetString(data);
                        packetQueue.Enqueue(rawJson);
                    }
                }
                catch (SocketException)
                {
                    // Socket closed / application stopped
                    break;
                }
                catch (Exception)
                {
                    if (isListening)
                    {
                        // Safe logging on error
                    }
                }
            }
        }

        // Thread-Safe Main Thread Action Queue
        private static readonly ConcurrentQueue<Action> _executionQueue = new ConcurrentQueue<Action>();

        /// <summary>
        /// Unity Main Thread Update: safely dequeues and deserializes packets, routing them to subsystems.
        /// </summary>
        private void Update()
        {
            // Reset transform explicitly bound to the 'r' key
            if (Input.GetKeyDown(KeyCode.R))
            {
                if (modelManipulator != null)
                {
                    modelManipulator.ResetTransform();
                }
                else
                {
                    Transform target = targetModel ?? (GameObject.Find("Heart")?.transform ?? transform);
                    target?.GetComponent<ModelManipulator>()?.ResetTransform();
                }
            }

            // Execute queued main thread actions
            while (_executionQueue.TryDequeue(out Action action))
            {
                try
                {
                    action?.Invoke();
                }
                catch (Exception ex)
                {
                    Log(GestureLogLevel.ERROR, $"ExecutionQueue error: {ex.Message}");
                }
            }

            // Process queued packets
            while (packetQueue.TryDequeue(out string rawPayload))
            {
                if (string.IsNullOrEmpty(rawPayload)) continue;

                if (logLevel == GestureLogLevel.DEBUG)
                {
                    Log(GestureLogLevel.DEBUG, $"RX Raw: {rawPayload}");
                }

                ProcessIncomingPayload(rawPayload);
            }
        }

        /// <summary>
        /// Deserializes JSON safely and submits the command to the router.
        /// </summary>
        private void ProcessIncomingPayload(string rawJson)
        {
            if (string.IsNullOrEmpty(rawJson) || rawJson.Length > MaxUdpDatagramBytes)
            {
                return;
            }
            string trimmed = rawJson.Trim();
            if (!trimmed.StartsWith("{") || !trimmed.EndsWith("}"))
            {
                // Fallback for simple string commands like "RESET" or "SELECT"
                CoreGestureCommand plainCmd = new CoreGestureCommand
                {
                    command = trimmed.ToUpperInvariant(),
                    confidence = 1.0f
                };
                commandRouter.RouteCommand(plainCmd);
                return;
            }

            try
            {
                CoreGestureCommand parsedCommand = JsonUtility.FromJson<CoreGestureCommand>(trimmed);
                if (parsedCommand == null)
                {
                    Log(GestureLogLevel.WARNING, $"Failed to parse command from JSON: {trimmed}");
                    return;
                }

                if (string.IsNullOrEmpty(parsedCommand.command) && !string.IsNullOrEmpty(parsedCommand.action))
                {
                    parsedCommand.command = parsedCommand.action;
                }
                if (string.IsNullOrEmpty(parsedCommand.command) && !string.IsNullOrEmpty(parsedCommand.gesture))
                {
                    parsedCommand.command = parsedCommand.gesture;
                }

                if (string.IsNullOrEmpty(parsedCommand.command))
                {
                    Log(GestureLogLevel.WARNING, $"Failed to parse command from JSON: {trimmed}");
                    return;
                }

                if (parsedCommand.confidence < minimumConfidence)
                {
                    Log(GestureLogLevel.DEBUG, $"Discarded low-confidence command '{parsedCommand.command}' ({parsedCommand.confidence:F2} < {minimumConfidence:F2}).");
                    return;
                }

                string cmd = parsedCommand.command.Trim();

                // 0a. True 3D Finger-as-Knife trail & swipe slice (UDP 5052 KNIFE_TRAIL / KNIFE_CUT)
                if (cmd.Equals("KNIFE_TRAIL", StringComparison.OrdinalIgnoreCase))
                {
                    float trailX = parsedCommand.x;
                    float trailY = parsedCommand.y;
                    bool trailActive = parsedCommand.active;
                    bool trailSwiping = parsedCommand.swiping;
                    if (trailActive && (!IsFinite(trailX) || !IsFinite(trailY))) return;
                    _executionQueue.Enqueue(() =>
                    {
                        HoloMedAI.Anatomy.MeshKnifeSlicer slicer = ResolveMeshKnifeSlicer();
                        slicer?.UpdateKnifeTrail(trailX, trailY, trailActive, trailSwiping);
                    });
                    return;
                }

                if (cmd.Equals("KNIFE_CUT", StringComparison.OrdinalIgnoreCase))
                {
                    float startX = parsedCommand.start_x;
                    float startY = parsedCommand.start_y;
                    float endX = parsedCommand.end_x;
                    float endY = parsedCommand.end_y;
                    if (!IsFinite(startX) || !IsFinite(startY) || !IsFinite(endX) || !IsFinite(endY)) return;
                    _executionQueue.Enqueue(() =>
                    {
                        HoloMedAI.Anatomy.MeshKnifeSlicer slicer = ResolveMeshKnifeSlicer();
                        slicer?.SliceByViewportLine(startX, startY, endX, endY);
                    });
                    return;
                }

                // 0b. Single-hand Pinch-Grab manipulation on sliced pieces (UDP 5052 PIECE_GRAB / PIECE_DRAG / PIECE_RELEASE)
                if (cmd.Equals("PIECE_GRAB", StringComparison.OrdinalIgnoreCase))
                {
                    float gx = parsedCommand.x;
                    float gy = parsedCommand.y;
                    if (!IsFinite(gx) || !IsFinite(gy)) return;
                    _executionQueue.Enqueue(() =>
                    {
                        ResolvePieceController()?.GrabPieceAtViewport(gx, gy);
                    });
                    return;
                }

                if (cmd.Equals("PIECE_DRAG", StringComparison.OrdinalIgnoreCase))
                {
                    float gx = parsedCommand.x;
                    float gy = parsedCommand.y;
                    if (!IsFinite(gx) || !IsFinite(gy)) return;
                    _executionQueue.Enqueue(() =>
                    {
                        ResolvePieceController()?.DragGrabbedPieceToViewport(gx, gy);
                    });
                    return;
                }

                if (cmd.Equals("PIECE_RELEASE", StringComparison.OrdinalIgnoreCase))
                {
                    _executionQueue.Enqueue(() =>
                    {
                        ResolvePieceController()?.ReleaseGrabbedPiece();
                    });
                    return;
                }

                // 0. IDLE / PAUSED payload handling - Freeze model in place, retain current state (NEVER reset)
                if (cmd.Equals("IDLE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("PAUSED", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("PAUSED (FIST)", StringComparison.OrdinalIgnoreCase))
                {
                    // Explicitly do NOT reset transform. Retain current position, rotation, and scale.
                    return;
                }

                // If state is explicitly idle, ignore without resetting transform
                if (!string.IsNullOrEmpty(parsedCommand.state) &&
                    parsedCommand.state.Equals("idle", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                // Explicit RESET command (triggered ONLY via 'r' key in Python CV preview)
                if (cmd.Equals("RESET", StringComparison.OrdinalIgnoreCase))
                {
                    _executionQueue.Enqueue(() =>
                    {
                        if (modelRotator != null)
                        {
                            modelRotator.ResetRotation();
                        }

                        ExplodedViewController.Instance?.ResetAll();
                        VirtualSlicingController.Instance?.ResetSlicing();
                        ResolvePieceController()?.ResetSelectionAndIsolation();
                        ResolveMeshKnifeSlicer()?.ResetHeart();

                        if (modelManipulator != null)
                        {
                            modelManipulator.ResetTransform();
                        }
                        else
                        {
                            Transform target = targetModel ?? (GameObject.Find("Heart")?.transform ?? transform);
                            if (target != null)
                            {
                                ModelRotator targetRot = target.GetComponent<ModelRotator>() ?? ModelRotator.Instance;
                                if (targetRot != null) targetRot.ResetRotation();

                                ModelManipulator manip = target.GetComponent<ModelManipulator>();
                                if (manip != null)
                                {
                                    manip.ResetTransform();
                                }
                                else
                                {
                                    ModelManipulationController manipCtrl = target.GetComponent<ModelManipulationController>();
                                    if (manipCtrl != null) manipCtrl.ResetTransform();
                                }
                            }
                        }
                    });
                    commandRouter.RouteCommand(parsedCommand);
                    return;
                }

                // 1. ROTATION (sys.input.interact, ROTATE, PINCH_DRAG, DRAG)
                if (cmd.Equals("sys.input.interact", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("INTERACT", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("ROTATE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("ROTATE_MODEL", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("PINCH_DRAG", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("DRAG", StringComparison.OrdinalIgnoreCase))
                {
                    float dx = parsedCommand.payload != null && parsedCommand.payload.dx != 0f ? parsedCommand.payload.dx : parsedCommand.dx;
                    float dy = parsedCommand.payload != null && parsedCommand.payload.dy != 0f ? parsedCommand.payload.dy : parsedCommand.dy;
                    if (Mathf.Approximately(dx, 0f) && Mathf.Approximately(dy, 0f))
                    {
                        ExtractDeltas(trimmed, out dx, out dy);
                    }
                    // Zero or non-finite delta -> freeze in place, do not rotate
                    if (!IsFinite(dx) || !IsFinite(dy) || (Mathf.Approximately(dx, 0f) && Mathf.Approximately(dy, 0f)))
                    {
                        return;
                    }

                    _executionQueue.Enqueue(() =>
                    {
                        HoloMedAI.Anatomy.SlicedPieceController pieceCtrl = ResolvePieceController();
                        if (pieceCtrl != null && pieceCtrl.HasSelection)
                        {
                            pieceCtrl.RotateSelectedPiece(dx, dy);
                            return;
                        }

                        onRotate?.Invoke(dx, dy);
                        OnRotate?.Invoke(dx, dy);

                        if (OnRotate == null && (onRotate == null || onRotate.GetPersistentEventCount() == 0))
                        {
                            if (modelRotator != null)
                            {
                                modelRotator.Rotate(dx, dy);
                            }
                            else if (modelManipulator != null)
                            {
                                modelManipulator.Rotate(dx, dy);
                            }
                            else
                            {
                                Transform target = targetModel ?? (GameObject.Find("Heart")?.transform ?? transform);
                                if (target != null)
                                {
                                    ModelRotator targetRot = target.GetComponent<ModelRotator>() ?? ModelRotator.Instance;
                                    if (targetRot != null)
                                    {
                                        targetRot.Rotate(dx, dy);
                                    }
                                    else
                                    {
                                        Debug.Log($"[HoloMed] Rotating Heart dx:{dx} dy:{dy}");
                                        target.Rotate(Vector3.up, -dx * rotationSpeed, Space.World);
                                        target.Rotate(Vector3.right, dy * rotationSpeed, Space.World);
                                    }
                                }
                            }
                        }
                    });
                    return;
                }

                // 2. ZOOM (Scaling)
                if (cmd.Equals("ZOOM", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("TWO-HAND ZOOM", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("TWO_HAND_ZOOM", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("ZOOM_MODEL", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SCALE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("ZOOM_SPREAD", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("ZOOM_CLOSE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("TWO_HAND_SCALE_UP", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("TWO_HAND_SCALE_DOWN", StringComparison.OrdinalIgnoreCase))
                {
                    float delta = 0f;
                    if (parsedCommand.payload != null)
                    {
                        if (parsedCommand.payload.dz != 0f) delta = parsedCommand.payload.dz;
                        else if (parsedCommand.payload.scale != 0f) delta = parsedCommand.payload.scale;
                        else if (parsedCommand.payload.delta != 0f) delta = parsedCommand.payload.delta;
                        else if (parsedCommand.payload.distanceDelta != 0f) delta = parsedCommand.payload.distanceDelta;
                        else if (parsedCommand.payload.value != 0f) delta = parsedCommand.payload.value;
                        else if (parsedCommand.payload.zoomFactor > 0f) delta = (parsedCommand.payload.zoomFactor - 1.0f) * 0.1f;
                    }
                    if (Mathf.Approximately(delta, 0f))
                    {
                        if (parsedCommand.dz != 0f) delta = parsedCommand.dz;
                        else if (parsedCommand.scale != 0f) delta = parsedCommand.scale;
                        else if (parsedCommand.delta != 0f) delta = parsedCommand.delta;
                        else if (parsedCommand.distanceDelta != 0f) delta = parsedCommand.distanceDelta;
                        else if (parsedCommand.value != 0f) delta = parsedCommand.value;
                    }

                    if (Mathf.Approximately(delta, 0f))
                    {
                        ExtractZoomDelta(trimmed, out delta);
                    }

                    if (cmd.Equals("ZOOM_SPREAD", StringComparison.OrdinalIgnoreCase) || cmd.Equals("TWO_HAND_SCALE_UP", StringComparison.OrdinalIgnoreCase))
                    {
                        if (Mathf.Approximately(delta, 0f)) delta = 0.05f;
                    }
                    else if (cmd.Equals("ZOOM_CLOSE", StringComparison.OrdinalIgnoreCase) || cmd.Equals("TWO_HAND_SCALE_DOWN", StringComparison.OrdinalIgnoreCase))
                    {
                        if (Mathf.Approximately(delta, 0f)) delta = -0.05f;
                    }
                    if (!IsFinite(delta)) return;

                    _executionQueue.Enqueue(() =>
                    {
                        HoloMedAI.Anatomy.SlicedPieceController pieceCtrl = ResolvePieceController();
                        if (pieceCtrl != null && pieceCtrl.HasSelection)
                        {
                            pieceCtrl.ScaleSelectedPiece(delta, zoomSpeed);
                            return;
                        }

                        onZoom?.Invoke(delta);
                        OnZoom?.Invoke(delta);

                        if (OnZoom == null && (onZoom == null || onZoom.GetPersistentEventCount() == 0))
                        {
                            if (modelManipulator != null)
                            {
                                modelManipulator.Zoom(delta);
                            }
                            else
                            {
                                Transform target = targetModel ?? (GameObject.Find("Heart")?.transform ?? transform);
                                if (target != null)
                                {
                                    Debug.Log($"[HoloMed] Zooming Heart delta:{delta}");
                                    Vector3 newScale = target.localScale + (Vector3.one * delta * zoomSpeed);
                                    target.localScale = Vector3.Max(Vector3.one * minScale, Vector3.Min(newScale, Vector3.one * maxScale));
                                }
                            }
                        }
                    });
                    return;
                }

                // 3. MOVE (Translation/Pan)
                if (cmd.Equals("MOVE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("PAN", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("TRANSLATE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("MOVE_MODEL", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("sys.input.move", StringComparison.OrdinalIgnoreCase))
                {
                    float dx = parsedCommand.payload != null && parsedCommand.payload.dx != 0f ? parsedCommand.payload.dx : parsedCommand.dx;
                    float dy = parsedCommand.payload != null && parsedCommand.payload.dy != 0f ? parsedCommand.payload.dy : parsedCommand.dy;
                    if (Mathf.Approximately(dx, 0f) && Mathf.Approximately(dy, 0f))
                    {
                        ExtractDeltas(trimmed, out dx, out dy);
                    }
                    if (!IsFinite(dx) || !IsFinite(dy)) return;

                    _executionQueue.Enqueue(() =>
                    {
                        onPan?.Invoke(dx, dy);
                        OnPan?.Invoke(dx, dy);

                        if (OnPan == null && (onPan == null || onPan.GetPersistentEventCount() == 0))
                        {
                            if (modelManipulator != null)
                            {
                                modelManipulator.Move(dx, dy);
                            }
                            else
                            {
                                Transform target = targetModel ?? (GameObject.Find("Heart")?.transform ?? transform);
                                if (target != null)
                                {
                                    Debug.Log($"[HoloMed] Moving Heart dx:{dx} dy:{dy}");
                                    target.Translate(new Vector3(dx * moveSpeed, -dy * moveSpeed, 0), Space.World);
                                }
                            }
                        }
                    });
                    return;
                }

                // 4. SLICE (Old shader-clipping UDP auto-triggers disabled in favor of physical MeshKnifeSlicer)
                if (cmd.Equals("SLICE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SLICING", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("CUT", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SECTION", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SECTION_VIEW", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("CROSS_SECTION", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("DISSECT", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("TOGGLE_SLICE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("ENABLE_SLICE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("DISABLE_SLICE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SLICE_MODE_ON", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SLICE_MODE_OFF", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SLICE_DEPTH", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("CUT_DEPTH", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SLICE_CORONAL", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SLICE_SAGITTAL", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SLICE_AXIAL", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("INVERT_SLICE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("RESET_SLICE", StringComparison.OrdinalIgnoreCase))
                {
                    if (cmd.Equals("RESET_SLICE", StringComparison.OrdinalIgnoreCase) ||
                        cmd.Equals("DISABLE_SLICE", StringComparison.OrdinalIgnoreCase) ||
                        cmd.Equals("SLICE_MODE_OFF", StringComparison.OrdinalIgnoreCase))
                    {
                        _executionQueue.Enqueue(() =>
                        {
                            ResolveMeshKnifeSlicer()?.ResetHeart();
                            if (organSlicer != null && organSlicer.enabled) organSlicer.ResetSlice();
                        });
                    }
                    else
                    {
                        Log(GestureLogLevel.DEBUG, $"Ignored legacy shader-slice UDP trigger '{cmd}'; use KNIFE_TRAIL / KNIFE_CUT with MeshKnifeSlicer.");
                    }
                    return;
                }

                // 5. PINCH (Pinch UI/selection trigger — does NOT trigger OrganSlicer cutting)
                if (cmd.Equals("PINCH", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("PINCH_TRIGGER", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("PINCH_CLICK", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("PINCH_SLICE", StringComparison.OrdinalIgnoreCase))
                {
                    _executionQueue.Enqueue(() =>
                    {
                        Debug.Log("[HoloMed] Pinch trigger executed");
                        onPinch?.Invoke();
                        OnPinch?.Invoke();
                    });
                    return;
                }

                // 6. EXPLODE (Phase 2: Exploded Anatomical Layer View)
                if (cmd.Equals("EXPLODE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("EXPLODED_VIEW", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("LAYER_EXPAND", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("SEPARATE_LAYERS", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("COLLAPSE", StringComparison.OrdinalIgnoreCase) ||
                    cmd.Equals("COLLAPSE_VIEW", StringComparison.OrdinalIgnoreCase))
                {
                    bool shouldCollapse = cmd.StartsWith("COLLAPSE", StringComparison.OrdinalIgnoreCase);
                    float progress = -1f;
                    if (parsedCommand.payload != null && IsFinite(parsedCommand.payload.value) && parsedCommand.payload.value > 0f) progress = parsedCommand.payload.value;
                    else if (IsFinite(parsedCommand.value) && parsedCommand.value > 0f) progress = parsedCommand.value;

                    _executionQueue.Enqueue(() =>
                    {
                        ExplodedViewController explodedCtrl = ExplodedViewController.Instance ?? (targetModel != null ? targetModel.GetComponent<ExplodedViewController>() : null);
                        if (explodedCtrl != null)
                        {
                            if (shouldCollapse)
                            {
                                explodedCtrl.Collapse();
                            }
                            else if (progress >= 0f)
                            {
                                explodedCtrl.SetExplosionProgress(progress);
                            }
                            else
                            {
                                explodedCtrl.ToggleExplode();
                            }
                        }
                    });
                    return;
                }

                commandRouter.RouteCommand(parsedCommand);
            }
            catch (Exception ex)
            {
                Log(GestureLogLevel.ERROR, $"JSON Deserialization exception: {ex.Message} | Payload: {trimmed}");
            }
        }

        private void ExtractDeltas(string json, out float dx, out float dy)
        {
            TryExtractFloatByKeys(json, new[] { "dx" }, out dx);
            TryExtractFloatByKeys(json, new[] { "dy" }, out dy);
        }

        private void ExtractZoomDelta(string json, out float delta)
        {
            TryExtractFloatByKeys(json, new[] { "dz", "scale", "delta", "value", "dist_delta", "distanceDelta" }, out delta);
        }

        private void ExtractSliceDeltas(string json, out float depthDelta, out float angleDelta, out bool hasExplicitSliceKey)
        {
            bool foundDepth = TryExtractFloatByKeys(
                json,
                new[] { "depthDelta", "depth_delta", "slice_delta", "slice_depth", "depth", "dz", "delta" },
                out depthDelta
            );

            bool foundAngle = TryExtractFloatByKeys(
                json,
                new[] { "angleDelta", "angle_delta", "slice_angle", "angle", "roll", "pitch", "yaw" },
                out angleDelta
            );

            hasExplicitSliceKey = foundDepth || foundAngle;
        }

        private static bool TryExtractFloatByKeys(string json, string[] keyNames, out float value)
        {
            value = 0f;
            bool matchedAnyKey = false;
            if (string.IsNullOrEmpty(json) || keyNames == null) return false;

            try
            {
                for (int k = 0; k < keyNames.Length; k++)
                {
                    string quotedKey = $"\"{keyNames[k]}\"";
                    int searchFrom = 0;
                    while (searchFrom < json.Length)
                    {
                        int keyIdx = json.IndexOf(quotedKey, searchFrom, StringComparison.OrdinalIgnoreCase);
                        if (keyIdx < 0) break;

                        int cursor = keyIdx + quotedKey.Length;
                        while (cursor < json.Length && char.IsWhiteSpace(json[cursor])) cursor++;

                        if (cursor < json.Length && json[cursor] == ':')
                        {
                            cursor++;
                            while (cursor < json.Length && char.IsWhiteSpace(json[cursor])) cursor++;

                            int end = cursor;
                            while (end < json.Length && json[end] != ',' && json[end] != '}' && json[end] != ']' && !char.IsWhiteSpace(json[end]))
                            {
                                end++;
                            }

                            if (end > cursor)
                            {
                                string token = json.Substring(cursor, end - cursor).Trim();
                                if (float.TryParse(token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsed) && IsFinite(parsed))
                                {
                                    matchedAnyKey = true;
                                    if (!Mathf.Approximately(parsed, 0f))
                                    {
                                        value = parsed;
                                        return true;
                                    }
                                    value = parsed;
                                }
                            }
                        }

                        searchFrom = cursor;
                    }
                }
            }
            catch { }

            return matchedAnyKey;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private void StopUDPListener()
        {
            isListening = false;

            if (udpClient != null)
            {
                try { udpClient.Close(); } catch { }
                udpClient = null;
            }

            if (udpThread != null && udpThread.IsAlive)
            {
                try { udpThread.Abort(); } catch { }
                udpThread = null;
            }

            Log(GestureLogLevel.INFO, "UDP Listener stopped cleanly.");
        }

        private void Log(GestureLogLevel level, string message)
        {
            if (logLevel == GestureLogLevel.NONE || level > logLevel) return;

            switch (level)
            {
                case GestureLogLevel.ERROR:
                    Debug.LogError($"<color=#FF3366>[HoloMed AI Receiver]</color> {message}");
                    break;
                case GestureLogLevel.WARNING:
                    Debug.LogWarning($"<color=#FFAA00>[HoloMed AI Receiver]</color> {message}");
                    break;
                case GestureLogLevel.INFO:
                case GestureLogLevel.DEBUG:
                    Debug.Log($"<color=#00FFB4>[HoloMed AI Receiver]</color> {message}");
                    break;
            }
        }

        private void OnDisable() => StopUDPListener();
        private void OnDestroy() => StopUDPListener();
        private void OnApplicationQuit() => StopUDPListener();
    }
}
