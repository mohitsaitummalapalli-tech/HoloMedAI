using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HoloMedAI.Anatomy;
using HoloMedAI.Gestures;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace HoloMedAI.Networking
{
    /// <summary>
    /// HoloMed AI - Live Dual-Channel LAN Doctor-Student Multiplayer Synchronizer
    /// File: Assets/NetworkHoloSync.cs
    ///
    /// Architecture:
    /// 1. Roles: Offline, DoctorHost (authoritative presenter), StudentClient (synced observer).
    /// 2. Channel 1 (TCP 5060): Reliable ordered delivery for SLICE_PLANE, RESET_HEART, PIECE_STATE,
    ///    VITALS_SYNC, and multi-packet late-joiner REQUEST_SNAPSHOT state catchup.
    /// 3. Channel 2 (UDP 5061): High-rate 30 Hz transform & 3D Doctor laser pointer streaming.
    /// 4. LAN Discovery (UDP 5062): 1.0s Host beacon ("HOLOMED_HOST|v1|<MachineName>|<TcpPort>|<UdpPort>")
    ///    with Student auto-discovery, direct IP connect, and automatic reconnect.
    /// 5. Security & Math (SECURITY.md / MATH.md): <= 4096-byte packet caps, strict loopback + RFC1918
    ///    subnet filtering, IsFinite/Quaternion.Normalize guards, and exp(-18*dt) smoothing.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Networking/Network Holo Sync")]
    public class NetworkHoloSync : MonoBehaviour
    {
        public enum SyncRole
        {
            Offline = 0,
            DoctorHost = 1,
            StudentClient = 2
        }

        [Serializable]
        private struct PiecePose
        {
            public Vector3 pos;
            public Quaternion rot;
            public Vector3 scl;
        }

        [Serializable]
        private class WirePacket
        {
            public string t;       // Message type tag
            public string cid;     // Sender ID
            public string cname;   // Sender display name
            public int seq;        // Sequence number
            public long tsTicks;   // Stopwatch timestamp ticks for RTT measurement
            public int udpPort;    // Ephemeral UDP receive port announced by StudentClient

            // Transform payload
            public int idx;        // Piece start index (-1 for Whole Heart)
            public Vector3 pos;
            public Quaternion rot;
            public Vector3 scl;

            // Slice plane (world space)
            public Vector3 pPt;
            public Vector3 pNorm;
            public bool imm;

            // Selection / Isolation
            public int sel;
            public bool iso;

            // Physiology / Vitals
            public float bpm;
            public float k;
            public float ph;
            public float po2;
            public float hb;
            public string path;

            // 3D Doctor Laser Pointer (Heart-local space)
            public bool lpOn;
            public bool lpSw;
            public Vector3 lpPos;

            // Chunked active piece poses
            public PiecePose[] pcs;
        }

        private struct SliceHistoryRecord
        {
            public Vector3 heartLocalPoint;
            public Vector3 heartLocalNormal;
            public Vector3 worldPoint;
            public Vector3 worldNormal;
        }

        private sealed class IncomingPacket
        {
            public string json;
            public IPAddress senderIp;
            public int senderPort;
            public bool fromTcp;
            public StudentPeerSession sourcePeer;
        }

        private sealed class StudentPeerSession
        {
            public readonly TcpClient tcpClient;
            public readonly NetworkStream stream;
            public readonly IPAddress remoteIp;
            public readonly ConcurrentQueue<byte[]> sendQueue = new ConcurrentQueue<byte[]>();
            public readonly AutoResetEvent sendSignal = new AutoResetEvent(false);
            public string clientId = string.Empty;
            public int udpListenPort;
            public volatile bool alive = true;
            public Thread readerThread;
            public Thread writerThread;

            public StudentPeerSession(TcpClient client, NetworkStream netStream, IPAddress ip, int defaultUdpPort)
            {
                tcpClient = client;
                stream = netStream;
                remoteIp = ip;
                udpListenPort = defaultUdpPort;
            }

            public void EnqueueFrame(byte[] newlineTerminatedUtf8)
            {
                if (!alive || newlineTerminatedUtf8 == null) return;
                if (sendQueue.Count >= 512)
                {
                    sendQueue.TryDequeue(out _);
                }
                sendQueue.Enqueue(newlineTerminatedUtf8);
                try { sendSignal.Set(); } catch { }
            }

            public void Close()
            {
                alive = false;
                try { sendSignal.Set(); } catch { }
                try { stream.Close(); } catch { }
                try { tcpClient.Close(); } catch { }
                try { sendSignal.Dispose(); } catch { }
            }
        }

        private sealed class DiscoveredHostInfo
        {
            public string ip;
            public string machineName;
            public int tcpPort;
            public int udpPort;
        }

        private struct RemotePieceTarget
        {
            public bool valid;
            public Vector3 localPosition;
            public Quaternion localRotation;
            public Vector3 localScale;
        }

        public const int MaxPacketBytes = 4096;
        public const int MaxCloudPacketBytes = 16384;
        private const int MaxPiecesPerUdpChunk = 8;
        private const string DiscoveryHeader = "HOLOMED_HOST";
        private const string DiscoveryVersion = "v1";
        private const string DefaultCloudRelayUrl = "wss://holomedai.onrender.com";
        private const string DefaultCloudWebUrl = "https://holomedai-web-companion.vercel.app";
        private const string DefaultLocalRelayUrl = "ws://127.0.0.1:8080";
        private const string RoomCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        public static string DefaultLocalOfflineRelayUrl => DefaultLocalRelayUrl;

        [Serializable]
        private class CloudJoinOutbound
        {
            public string type;
            public string room;
            public string role;
            public string name;
            public string clientType;
        }

        [Serializable]
        private class CloudSliceOutbound
        {
            public string type;
            public float[] point;
            public float[] normal;
        }

        [Serializable]
        private class CloudTransformOutbound
        {
            public string type;
            public float[] rotation;
            public float zoom;
            public float[] position;
        }

        [Serializable]
        private class CloudLaserOutbound
        {
            public string type;
            public bool active;
            public float[] point;
            public bool swiping;
        }

        [Serializable]
        private class CloudVitalsOutbound
        {
            public string type;
            public float bpm;
            public float k;
            public float ph;
            public float po2;
            public float hb;
        }

        [Serializable]
        private class CloudTypeOnlyOutbound
        {
            public string type;
        }

        [Serializable]
        private class CloudPassScalpelOutbound
        {
            public string type;
            public string targetClientId;
        }

        [Serializable]
        private class CloudSliceRecord
        {
            public float[] point = null;
            public float[] normal = null;
        }

        [Serializable]
        private class CloudLaserPayload
        {
            public bool active = false;
            public float[] point = null;
            public bool swiping = false;
        }

        [Serializable]
        private class CloudRoomSnapshot
        {
            public CloudSliceRecord[] sliceHistory = null;
            public float[] heartRotation = null;
            public float heartZoom = 0f;
            public float[] heartPosition = null;
            public float bpm = 0f;
            public float potassium = 0f;
            public float ph = 0f;
            public float po2 = 0f;
            public float hb = 0f;
            public CloudLaserPayload laserPoint = null;
        }

        [Serializable]
        private class CloudParticipantInfo
        {
            public string id = null;
            public string name = null;
            public string role = null;
            public string label = null;
            public string clientType = null;
            public bool isPresenter = false;
        }

        [Serializable]
        private class CloudInboundMsg
        {
            public string type = null;
            public string room = null;
            public string clientId = null;
            public string role = null;
            public string label = null;
            public string presenterId = null;
            public string senderId = null;
            public string code = null;
            public string message = null;
            public CloudParticipantInfo[] participants = null;
            public CloudRoomSnapshot state = null;
            public float[] point = null;
            public float[] normal = null;
            public float[] rotation = null;
            public float zoom = 0f;
            public float[] position = null;
            public bool active = false;
            public bool swiping = false;
            public float bpm = 0f;
            public float k = 0f;
            public float ph = 0f;
            public float po2 = 0f;
            public float hb = 0f;
        }

        public static NetworkHoloSync Instance { get; private set; }

        [Header("Multiplayer Role & Ports")]
        [SerializeField] private SyncRole initialRole = SyncRole.Offline;
        [SerializeField] private int tcpPort = 5060;
        [SerializeField] private int udpStatePort = 5061;
        [SerializeField] private int udpDiscoveryPort = 5062;
        [SerializeField] private string localClientName = "HoloMed Surgeon";

        [Header("Scene Subsystems")]
        public Transform targetOrgan;
        public MeshKnifeSlicer meshKnifeSlicer;
        public SlicedPieceController slicedPieceController;
        public HoloMedBioPhysicsKernel bioPhysicsKernel;
        public HeartbeatPulse heartbeatPulse;
        public ModelRotator modelRotator;
        public OrganStateManager organStateManager;
        public OrganSlicer organSlicer;

        [Header("Sync Calibration & Laser Pointer")]
        [Range(10f, 60f)]
        [SerializeField] private float sendRateHz = 30f;
        [Range(4f, 40f)]
        [SerializeField] private float studentLerpLambda = 18f;
        [SerializeField] private float discoveryBroadcastIntervalSec = 1.0f;
        [SerializeField] private float reconnectIntervalSec = 2.0f;
        [SerializeField] private float laserInactivityTimeoutSec = 0.25f;
        [SerializeField] private float laserWorldDiameter = 0.026f;
        [SerializeField] private Color laserHoverColor = new Color(0.05f, 0.94f, 1.0f, 1.0f);
        [SerializeField] private Color laserActiveColor = new Color(1.0f, 0.72f, 0.12f, 1.0f);

        [Header("Live Status (Read-Only)")]
        [SerializeField] private SyncRole currentRole = SyncRole.Offline;
        [SerializeField] private bool isConnected = false;
        [SerializeField] private string connectedHostIp = string.Empty;
        [SerializeField] private int connectedStudentsCount = 0;
        [SerializeField] private int totalPacketsSent = 0;
        [SerializeField] private int totalPacketsReceived = 0;
        [SerializeField] private float lastLoopbackRttMs = 0f;

        private string localClientId = string.Empty;
        private SyncRole desiredRole = SyncRole.Offline;
        private string pinnedHostIp = string.Empty;
        private int activeHostTcpPort = 5060;
        private int activeHostUdpPort = 5061;
        private string lastAuthoritativeHostId = string.Empty;
        private int lastUdpSeqReceived = -1;

        // Doctor Host sockets & threads
        private volatile bool hostActive = false;
        private TcpListener tcpListener;
        private Thread tcpAcceptThread;
        private UdpClient hostUdpSocket;
        private Thread hostUdpThread;
        private UdpClient discoveryBroadcaster;
        private readonly object peersLock = new object();
        private readonly List<StudentPeerSession> connectedPeers = new List<StudentPeerSession>();
        private readonly List<SliceHistoryRecord> sliceHistory = new List<SliceHistoryRecord>();

        // Student Client sockets & threads
        private volatile bool clientActive = false;
        private TcpClient studentTcpClient;
        private NetworkStream studentTcpStream;
        private UdpClient studentUdpSocket;
        private int studentLocalUdpPort = 0;
        private Thread studentTcpReadThread;
        private Thread studentUdpReadThread;
        private UdpClient discoveryListener;
        private Thread discoveryListenThread;
        private volatile bool studentTcpConnected = false;
        private readonly object studentSendLock = new object();

        // Thread-safe main-thread marshalling queues
        private readonly ConcurrentQueue<IncomingPacket> incomingQueue = new ConcurrentQueue<IncomingPacket>();
        private readonly ConcurrentQueue<DiscoveredHostInfo> discoveredHostQueue = new ConcurrentQueue<DiscoveredHostInfo>();
        private readonly ConcurrentQueue<string> logQueue = new ConcurrentQueue<string>();

        // Timing & outbound change detection
        private float nextUdpSendTime = 0f;
        private float nextDiscoveryTime = 0f;
        private float nextReconnectTime = 0f;
        private long lastSecurityWarnTicks = 0L;
        private int outboundUdpSeq = 0;
        private float lastSentBpm = -1f;
        private float lastSentK = -1f;
        private float lastSentPh = -1f;
        private float lastSentPo2 = -1f;
        private float lastSentHb = -1f;
        private string lastSentPathology = string.Empty;
        private bool wasDoctorLaserActive = false;
        private bool wasDoctorLaserSwiping = false;
        private Vector3 lastDoctorLaserLocal = Vector3.zero;

        // Student smooth interpolation state
        private bool hasRemoteHeartTarget = false;
        private Vector3 remoteHeartLocalPos = Vector3.zero;
        private Quaternion remoteHeartLocalRot = Quaternion.identity;
        private Vector3 remoteHeartLocalScale = Vector3.one;
        private readonly List<RemotePieceTarget> remotePieceTargets = new List<RemotePieceTarget>();

        // Remote Doctor 3D laser pointer sphere (Student side)
        private GameObject remoteLaserDotObj;
        private Material remoteLaserDotMat;
        private bool remoteLaserVisible = false;
        private bool remoteLaserSwiping = false;
        private Vector3 remoteLaserTargetLocal = Vector3.zero;
        private float lastRemoteLaserPacketTime = -10f;

        // Loopback self-test state
        private volatile bool loopbackTestRunning = false;
        private volatile bool pendingTeardownAfterLoopback = false;

        // Cloud / LAN WebSocket Classroom state
        [Header("Cloud Classroom Sync (WebSocket)")]
        [SerializeField] private string configuredRelayUrl = string.Empty;
        [SerializeField] private string activeRoomCode = string.Empty;
        [SerializeField] private string activeRelayUrl = string.Empty;
        [SerializeField] private bool wsConnected = false;
        [SerializeField] private bool wsIsPresenter = false;
        [SerializeField] private string wsParticipantLabel = string.Empty;
        [SerializeField] private int classroomParticipantCount = 0;

        private volatile bool wsActive = false;
        private ClientWebSocket webSocket;
        private CancellationTokenSource wsCts;
        private readonly SemaphoreSlim wsSendSignal = new SemaphoreSlim(0);
        private readonly ConcurrentQueue<string> wsOutboundQueue = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<string> wsIncomingQueue = new ConcurrentQueue<string>();
        private string wsClientId = string.Empty;
        private string wsRoleLabel = "Student";
        private string wsPresenterId = string.Empty;
        private float nextCloudTransformSendTime = 0f;
        private bool hasCloudRemoteTransform = false;
        private Quaternion cloudTargetHeartRot = Quaternion.identity;
        private float cloudTargetHeartZoom = 1f;
        private Vector3 cloudTargetHeartPos = Vector3.zero;
        private Vector3 heartRestCenterLocal = new Vector3(0f, 0.49f, 0f);
        private Vector3 baseHeartRestLocalPos = new Vector3(0f, -0.5f, 0f);

        private bool hooksSubscribed = false;

        public SyncRole Role => currentRole;
        public SyncRole CurrentRole => currentRole;
        public bool IsHost => currentRole == SyncRole.DoctorHost;
        public bool IsClient => currentRole == SyncRole.StudentClient;
        public bool IsConnected => currentRole == SyncRole.DoctorHost ? connectedStudentsCount > 0 : (isConnected || wsConnected);
        public string ConnectedHostAddress => connectedHostIp;
        public int ConnectedStudentsCount => connectedStudentsCount;
        public int PacketsSent => totalPacketsSent;
        public int PacketsReceived => totalPacketsReceived;
        public float LastRttMs => lastLoopbackRttMs;
        public string CurrentRoomCode => activeRoomCode;
        public string CurrentRelayUrl => activeRelayUrl;
        public string CurrentShareUrl => BuildJoinUrl(activeRelayUrl, activeRoomCode);
        public bool IsClassroomActive => wsActive;
        public bool IsClassroomConnected => wsConnected;
        public bool IsClassroomPresenter => wsIsPresenter;
        public string CurrentParticipantLabel => wsParticipantLabel;
        public int ClassroomParticipantCount => classroomParticipantCount;

        /// <summary>
        /// Assigns core Heart subsystem references from Editor setup scripts or runtime bootstrap.
        /// </summary>
        public void WireSceneReferences(
            Transform organRoot,
            MeshKnifeSlicer slicer = null,
            SlicedPieceController pieceCtrl = null,
            HoloMedBioPhysicsKernel bioKernel = null)
        {
            if (organRoot != null) targetOrgan = organRoot;
            if (slicer != null) meshKnifeSlicer = slicer;
            if (pieceCtrl != null) slicedPieceController = pieceCtrl;
            if (bioKernel != null) bioPhysicsKernel = bioKernel;
            ResolveSceneReferences();
        }

        private void Awake()
        {
            if (Instance == null)
            {
                Instance = this;
            }
            else if (Instance != this)
            {
                Debug.LogWarning("[NetworkHoloSync] Duplicate NetworkHoloSync detected; preserving primary instance.");
            }

            localClientId = "HM-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            ResolveSceneReferences();
        }

        private void Start()
        {
            SubscribeSubsystemHooks();
            if (initialRole == SyncRole.DoctorHost)
            {
                StartDoctorHost();
            }
            else if (initialRole == SyncRole.StudentClient)
            {
                StartStudentAutoDiscover();
            }
        }

        private void OnEnable()
        {
            ResolveSceneReferences();
            SubscribeSubsystemHooks();
        }

        private void OnDisable()
        {
            UnsubscribeSubsystemHooks();
            StopAllNetworking(resetRoleToOffline: true);
        }

        private void OnDestroy()
        {
            UnsubscribeSubsystemHooks();
            StopAllNetworking(resetRoleToOffline: true);
            CleanupRemoteLaserDot();
            if (Instance == this)
            {
                Instance = null;
            }
        }

        private void OnApplicationQuit()
        {
            StopAllNetworking(resetRoleToOffline: true);
        }

        /// <summary>
        /// Starts authoritative Doctor Host mode on TCP 5060, UDP 5061, and LAN Beacon UDP 5062.
        /// </summary>
        public void StartDoctorHost()
        {
            ResolveSceneReferences();
            SubscribeSubsystemHooks();
            StopAllNetworking(resetRoleToOffline: false);

            desiredRole = SyncRole.DoctorHost;
            currentRole = SyncRole.DoctorHost;
            pinnedHostIp = string.Empty;
            connectedHostIp = "0.0.0.0";
            isConnected = true;
            connectedStudentsCount = 0;
            sliceHistory.Clear();
            HideRemoteLaserDot();
            ResetStudentInterpolationState();

            try
            {
                tcpListener = new TcpListener(IPAddress.Any, tcpPort);
                tcpListener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                tcpListener.Start();

                hostUdpSocket = new UdpClient();
                hostUdpSocket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                hostUdpSocket.EnableBroadcast = true;
                hostUdpSocket.Client.Bind(new IPEndPoint(IPAddress.Any, udpStatePort));

                discoveryBroadcaster = new UdpClient();
                discoveryBroadcaster.EnableBroadcast = true;

                hostActive = true;

                tcpAcceptThread = new Thread(HostTcpAcceptLoop)
                {
                    IsBackground = true,
                    Name = "HoloMed_HostTcpAccept"
                };
                tcpAcceptThread.Start();

                hostUdpThread = new Thread(HostUdpReceiveLoop)
                {
                    IsBackground = true,
                    Name = "HoloMed_HostUdpState"
                };
                hostUdpThread.Start();

                nextDiscoveryTime = 0f;
                nextUdpSendTime = 0f;
                CaptureBaselineVitalsSnapshot();

                Debug.Log($"<color=#00FFB4>[NetworkHoloSync]</color> Started as Doctor (Host) | TCP:{tcpPort} | UDP:{udpStatePort} | Beacon:{udpDiscoveryPort} | ID:{localClientId}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[NetworkHoloSync] Failed to start Doctor Host: {ex.Message}");
                StopAllNetworking(resetRoleToOffline: true);
            }
        }

        /// <summary>
        /// Starts Student Client mode listening on UDP 5062 for LAN Doctor beacons and auto-connecting.
        /// </summary>
        public void StartStudentAutoDiscover()
        {
            ResolveSceneReferences();
            SubscribeSubsystemHooks();
            StopAllNetworking(resetRoleToOffline: false);

            desiredRole = SyncRole.StudentClient;
            currentRole = SyncRole.StudentClient;
            pinnedHostIp = string.Empty;
            connectedHostIp = string.Empty;
            activeHostTcpPort = tcpPort;
            activeHostUdpPort = udpStatePort;
            isConnected = false;
            lastAuthoritativeHostId = string.Empty;
            lastUdpSeqReceived = -1;
            ResetStudentInterpolationState();
            HideRemoteLaserDot();

            if (!InitializeStudentSockets())
            {
                StopAllNetworking(resetRoleToOffline: true);
                return;
            }

            StartDiscoveryListenerSocket();
            nextReconnectTime = Time.unscaledTime;

            Debug.Log($"<color=#22D3EE>[NetworkHoloSync]</color> Joined as Student (Auto-Discover LAN) | Listening Beacon UDP:{udpDiscoveryPort} | Client UDP:{studentLocalUdpPort}");
        }

        /// <summary>
        /// Connects Student Client directly to a specific RFC1918 LAN IP or 127.0.0.1 loopback host.
        /// </summary>
        public bool ConnectToHostIp(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
            {
                Debug.LogWarning("[NetworkHoloSync] ConnectToHostIp rejected empty address.");
                return false;
            }

            string trimmed = ip.Trim();
            if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = "127.0.0.1";
            }

            if (!IPAddress.TryParse(trimmed, out IPAddress parsed) || !IsPrivateOrLoopbackAddress(parsed))
            {
                Debug.LogError($"[NetworkHoloSync] Security Block: Refusing non-private/public IP '{ip}'. Allowed: loopback or RFC1918 LAN (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16).");
                return false;
            }

            ResolveSceneReferences();
            SubscribeSubsystemHooks();
            StopAllNetworking(resetRoleToOffline: false);

            desiredRole = SyncRole.StudentClient;
            currentRole = SyncRole.StudentClient;
            pinnedHostIp = parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4().ToString() : parsed.ToString();
            connectedHostIp = pinnedHostIp;
            activeHostTcpPort = tcpPort;
            activeHostUdpPort = udpStatePort;
            isConnected = false;
            lastAuthoritativeHostId = string.Empty;
            lastUdpSeqReceived = -1;
            ResetStudentInterpolationState();
            HideRemoteLaserDot();

            if (!InitializeStudentSockets())
            {
                StopAllNetworking(resetRoleToOffline: true);
                return false;
            }

            bool connected = TryEstablishStudentTcpConnection(pinnedHostIp, activeHostTcpPort);
            if (!connected)
            {
                nextReconnectTime = Time.unscaledTime + reconnectIntervalSec;
                Debug.LogWarning($"[NetworkHoloSync] Waiting for Doctor Host at {pinnedHostIp}:{activeHostTcpPort} (auto-retry every {reconnectIntervalSec:F1}s)...");
            }
            return connected;
        }

        /// <summary>
        /// Disconnects all sockets and returns NetworkHoloSync cleanly to Offline mode.
        /// </summary>
        public void Disconnect()
        {
            StopAllNetworking(resetRoleToOffline: true);
            HideRemoteLaserDot();
            ResetStudentInterpolationState();
            Debug.Log("<color=#FFAA00>[NetworkHoloSync]</color> Disconnected (Role -> Offline).");
        }

        /// <summary>
        /// Connects Unity 6 Studio to a local or cloud WebSocket Classroom room as Teacher or Student.
        /// </summary>
        public string StartCloudClassroom(string relayWsUrl, string roomCode, bool isTeacher)
        {
            ResolveSceneReferences();
            SubscribeSubsystemHooks();
            StopAllNetworking(resetRoleToOffline: false);

            string resolvedRelay = string.IsNullOrWhiteSpace(relayWsUrl) ? ResolveDefaultRelayUrl() : relayWsUrl.Trim();
            if (!Uri.TryCreate(resolvedRelay, UriKind.Absolute, out Uri wsUri) ||
                (!string.Equals(wsUri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(wsUri.Scheme, "wss", StringComparison.OrdinalIgnoreCase)))
            {
                Debug.LogError($"[NetworkHoloSync] Invalid WebSocket relay URL '{resolvedRelay}'. Must start with ws:// or wss://.");
                return string.Empty;
            }

            string normalizedRoom = ExtractRoomCode(roomCode);
            if (string.IsNullOrEmpty(normalizedRoom))
            {
                if (!isTeacher)
                {
                    Debug.LogError("[NetworkHoloSync] Cannot join classroom without a valid 6-character alphanumeric Room Code.");
                    return string.Empty;
                }
                normalizedRoom = GenerateRoomCode();
            }

            heartRestCenterLocal = ComputeHeartRestCenterLocal();
            if (targetOrgan != null)
            {
                baseHeartRestLocalPos = targetOrgan.localPosition;
            }

            desiredRole = isTeacher ? SyncRole.DoctorHost : SyncRole.StudentClient;
            currentRole = desiredRole;
            activeRelayUrl = resolvedRelay;
            activeRoomCode = normalizedRoom;
            wsIsPresenter = isTeacher;
            wsRoleLabel = isTeacher ? "Teacher" : "Student";
            wsParticipantLabel = wsRoleLabel;
            wsConnected = false;
            hasCloudRemoteTransform = false;
            classroomParticipantCount = 0;
            HideRemoteLaserDot();
            ResetStudentInterpolationState();
            CaptureBaselineVitalsSnapshot();

            while (wsOutboundQueue.TryDequeue(out _)) { }
            while (wsIncomingQueue.TryDequeue(out _)) { }

            wsCts = new CancellationTokenSource();
            wsActive = true;
            CancellationToken ct = wsCts.Token;

            _ = Task.Run(() => RunCloudClassroomSessionAsync(wsUri, normalizedRoom, isTeacher, ct));

            string shareUrl = BuildJoinUrl(resolvedRelay, normalizedRoom);
            Debug.Log($"<color=#00F0FF>[HoloMed Classroom]</color> Connecting to {resolvedRelay} | Room: <b>{normalizedRoom}</b> | Role: {wsRoleLabel} | Share URL: {shareUrl}");
            return normalizedRoom;
        }

        /// <summary>
        /// Transfers or reclaims interactive Scalpel (slicing authority) to the specified room participant ID.
        /// </summary>
        public void PassScalpel(string targetClientId)
        {
            if (!wsActive || !wsConnected || string.IsNullOrWhiteSpace(targetClientId)) return;
            EnqueueCloudMessage(new CloudPassScalpelOutbound
            {
                type = "PASS_SCALPEL",
                targetClientId = targetClientId.Trim()
            });
        }

        /// <summary>
        /// Resolves the WebSocket relay URL from Inspector config, HOLOMED_RELAY_URL env var, .env file, or production Render default.
        /// </summary>
        public string ResolveDefaultRelayUrl()
        {
            if (!string.IsNullOrWhiteSpace(configuredRelayUrl)) return configuredRelayUrl.Trim();
            string envUrl = Environment.GetEnvironmentVariable("HOLOMED_RELAY_URL");
            if (!string.IsNullOrWhiteSpace(envUrl)) return envUrl.Trim();

            string dotEnvUrl = ReadDotEnvValue("HOLOMED_RELAY_URL");
            if (!string.IsNullOrWhiteSpace(dotEnvUrl)) return dotEnvUrl;
            return DefaultCloudRelayUrl;
        }

        /// <summary>
        /// Resolves the companion Web URL from HOLOMED_WEB_URL env var, .env file, or production Vercel default.
        /// </summary>
        public static string ResolveDefaultWebUrl()
        {
            string envUrl = Environment.GetEnvironmentVariable("HOLOMED_WEB_URL");
            if (!string.IsNullOrWhiteSpace(envUrl)) return envUrl.Trim();

            string dotEnvUrl = ReadDotEnvValue("HOLOMED_WEB_URL");
            if (!string.IsNullOrWhiteSpace(dotEnvUrl)) return dotEnvUrl;
            return DefaultCloudWebUrl;
        }

        public static string GenerateRoomCode()
        {
            byte[] rngBytes = new byte[6];
            using (System.Security.Cryptography.RandomNumberGenerator rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(rngBytes);
            }
            char[] chars = new char[6];
            for (int i = 0; i < 6; i++)
            {
                chars[i] = RoomCodeAlphabet[rngBytes[i] % RoomCodeAlphabet.Length];
            }
            return new string(chars);
        }

        public static string ExtractRoomCode(string rawInput)
        {
            if (string.IsNullOrWhiteSpace(rawInput)) return string.Empty;
            string candidate = rawInput.Trim();

            int roomParamIdx = candidate.IndexOf("room=", StringComparison.OrdinalIgnoreCase);
            if (roomParamIdx >= 0)
            {
                string tail = candidate.Substring(roomParamIdx + 5);
                int amp = tail.IndexOf('&');
                if (amp >= 0) tail = tail.Substring(0, amp);
                candidate = tail.Trim();
            }

            candidate = candidate.ToUpperInvariant();
            if (candidate.Length != 6) return string.Empty;
            for (int i = 0; i < 6; i++)
            {
                char ch = candidate[i];
                bool isAlphaNum = (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9');
                if (!isAlphaNum) return string.Empty;
            }
            return candidate;
        }

        public static string BuildJoinUrl(string relayWsUrl, string roomCode)
        {
            if (string.IsNullOrEmpty(roomCode)) return string.Empty;

            if (Uri.TryCreate(string.IsNullOrWhiteSpace(relayWsUrl) ? DefaultCloudRelayUrl : relayWsUrl, UriKind.Absolute, out Uri uri) &&
                (string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) ||
                 string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)))
            {
                string lanIp = ResolvePrimaryLanIPv4();
                string offlineHost = !string.IsNullOrEmpty(lanIp) ? lanIp : uri.Host;
                string portPart = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
                return $"http://{offlineHost}{portPart}/?room={roomCode}";
            }

            string webBase = ResolveDefaultWebUrl().Trim().TrimEnd('/');
            string sep = webBase.Contains("?") ? "&" : "?";
            return $"{webBase}{sep}room={roomCode}";
        }

        /// <summary>
        /// Legacy compatibility wrapper preserving existing API callers.
        /// </summary>
        public void StartNetworkServices()
        {
            if (currentRole == SyncRole.Offline)
            {
                StartDoctorHost();
            }
        }

        /// <summary>
        /// Spawns a local loopback handshake client against 127.0.0.1, verifies TCP snapshot +
        /// UDP transform packet delivery + RTT latency, and verifies RFC1918 & 4096-byte guards.
        /// </summary>
        public void StartLoopbackSelfTest()
        {
            if (loopbackTestRunning)
            {
                Debug.LogWarning("[NetworkHoloSync] Loopback Self-Test already in progress.");
                return;
            }

            bool startedTemporaryHost = currentRole != SyncRole.DoctorHost;
            if (startedTemporaryHost)
            {
                StartDoctorHost();
            }

            if (!hostActive)
            {
                Debug.LogError("[NetworkHoloSync] Loopback Self-Test aborted: could not bind Doctor Host on 127.0.0.1.");
                return;
            }

            loopbackTestRunning = true;
            Thread testThread = new Thread(() => RunLoopbackSelfTestWorker(startedTemporaryHost))
            {
                IsBackground = true,
                Name = "HoloMed_LoopbackSelfTest"
            };
            testThread.Start();
        }

        /// <summary>
        /// Returns true ONLY for loopback (127.0.0.0/8, ::1) or private RFC1918 LAN IPv4 subnets
        /// (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16). Rejects all public IP addresses.
        /// </summary>
        public static bool IsPrivateOrLoopbackAddress(IPAddress address)
        {
            if (address == null) return false;
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (IPAddress.IsLoopback(address)) return true;

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                if (b.Length != 4) return false;
                if (b[0] == 10) return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                if (b[0] == 192 && b[1] == 168) return true;
                return false;
            }

            return false;
        }

        private void Update()
        {
            if (pendingTeardownAfterLoopback)
            {
                pendingTeardownAfterLoopback = false;
                if (currentRole == SyncRole.DoctorHost)
                {
                    StopAllNetworking(resetRoleToOffline: true);
                }
            }

            DrainLogQueue();
            DrainDiscoveredHosts();
            DrainIncomingPackets();
            DrainIncomingWsMessages();

            if (wsActive)
            {
                UpdateClassroom();
            }
            else if (currentRole == SyncRole.DoctorHost && hostActive)
            {
                UpdateDoctorHost();
            }
            else if (currentRole == SyncRole.StudentClient && clientActive)
            {
                UpdateStudentClient();
            }
        }

        private void UpdateDoctorHost()
        {
            lock (peersLock)
            {
                for (int i = connectedPeers.Count - 1; i >= 0; i--)
                {
                    if (!connectedPeers[i].alive)
                    {
                        connectedPeers.RemoveAt(i);
                    }
                }
                connectedStudentsCount = connectedPeers.Count;
                isConnected = true;
            }

            // 1. Periodic LAN discovery beacon every 1.0s on UDP 5062
            if (Time.unscaledTime >= nextDiscoveryTime)
            {
                BroadcastDiscoveryBeacon();
                nextDiscoveryTime = Time.unscaledTime + Mathf.Max(0.25f, discoveryBroadcastIntervalSec);
            }

            // 2. Detect Inspector / external vitals & pathology changes and sync over TCP
            PollVitalsAndPathologyChanges();

            // 3. Stream high-rate 30 Hz transforms + 3D Doctor laser pointer over UDP
            bool laserImmediateChanged = SampleDoctorLaserPointer(out bool laserActive, out bool laserSwiping, out Vector3 laserLocalPos);
            if (Time.unscaledTime >= nextUdpSendTime)
            {
                BroadcastDoctorUdpTransformFrame(laserActive, laserSwiping, laserLocalPos);
                nextUdpSendTime = Time.unscaledTime + (1f / Mathf.Clamp(sendRateHz, 10f, 60f));
            }
            else if (laserImmediateChanged)
            {
                BroadcastDoctorLaserPacket(laserActive, laserSwiping, laserLocalPos);
            }
        }

        private void UpdateStudentClient()
        {
            // Auto-reconnect TCP if dropped
            if (!studentTcpConnected && !string.IsNullOrEmpty(pinnedHostIp) && Time.unscaledTime >= nextReconnectTime)
            {
                TryEstablishStudentTcpConnection(pinnedHostIp, activeHostTcpPort);
                nextReconnectTime = Time.unscaledTime + Mathf.Max(0.5f, reconnectIntervalSec);
            }

            isConnected = studentTcpConnected;
            float dt = Time.deltaTime;
            float safeDt = (IsFinite(dt) && dt > 0f) ? Mathf.Min(dt, 0.1f) : 0f;
            float alpha = safeDt > 0f ? (1f - Mathf.Exp(-Mathf.Max(1f, studentLerpLambda) * safeDt)) : 0f;

            // Smooth whole-heart transform interpolation (exp(-18*dt))
            if (hasRemoteHeartTarget && targetOrgan != null && safeDt > 0f)
            {
                targetOrgan.localPosition = Vector3.Lerp(targetOrgan.localPosition, remoteHeartLocalPos, alpha);
                targetOrgan.localRotation = Quaternion.Normalize(Quaternion.Slerp(targetOrgan.localRotation, remoteHeartLocalRot, alpha));
                targetOrgan.localScale = Vector3.Lerp(targetOrgan.localScale, remoteHeartLocalScale, alpha);
                modelRotator?.SyncTargetToTransform();
            }

            // Smooth individual sliced piece transform interpolation
            if (meshKnifeSlicer != null && meshKnifeSlicer.IsSplit && safeDt > 0f)
            {
                int count = Mathf.Min(remotePieceTargets.Count, meshKnifeSlicer.ActivePieceCount);
                for (int i = 0; i < count; i++)
                {
                    RemotePieceTarget rt = remotePieceTargets[i];
                    if (!rt.valid) continue;
                    meshKnifeSlicer.ApplyRemotePieceTransform(i, rt.localPosition, rt.localRotation, rt.localScale, alpha);
                }
            }

            // Smooth remote Doctor 3D laser dot + auto-hide after 0.25s inactivity
            UpdateRemoteLaserDotVisual(safeDt);
        }

        #region Subsystem Hooks & Snapshot Helpers

        private void ResolveSceneReferences()
        {
            if (targetOrgan == null)
            {
                GameObject heartObj = GameObject.Find("Heart");
                targetOrgan = heartObj != null ? heartObj.transform : transform;
            }
            if (meshKnifeSlicer == null && targetOrgan != null)
            {
                meshKnifeSlicer = targetOrgan.GetComponent<MeshKnifeSlicer>() ?? FindAnyObjectByType<MeshKnifeSlicer>();
            }
            if (slicedPieceController == null && targetOrgan != null)
            {
                slicedPieceController = targetOrgan.GetComponent<SlicedPieceController>() ?? FindAnyObjectByType<SlicedPieceController>();
            }
            if (bioPhysicsKernel == null && targetOrgan != null)
            {
                bioPhysicsKernel = targetOrgan.GetComponent<HoloMedBioPhysicsKernel>() ?? FindAnyObjectByType<HoloMedBioPhysicsKernel>();
            }
            if (heartbeatPulse == null && targetOrgan != null)
            {
                heartbeatPulse = targetOrgan.GetComponent<HeartbeatPulse>() ?? FindAnyObjectByType<HeartbeatPulse>();
            }
            if (modelRotator == null && targetOrgan != null)
            {
                modelRotator = targetOrgan.GetComponent<ModelRotator>() ?? FindAnyObjectByType<ModelRotator>();
            }
            if (organStateManager == null && targetOrgan != null)
            {
                organStateManager = targetOrgan.GetComponent<OrganStateManager>();
            }
            if (organSlicer == null && targetOrgan != null)
            {
                organSlicer = targetOrgan.GetComponent<OrganSlicer>();
            }
        }

        private void SubscribeSubsystemHooks()
        {
            if (hooksSubscribed) return;

            if (meshKnifeSlicer != null)
            {
                meshKnifeSlicer.OnWorldSliceExecuted += HandleLocalWorldSliceExecuted;
                meshKnifeSlicer.OnHeartReset += HandleLocalHeartReset;
            }
            if (slicedPieceController != null)
            {
                slicedPieceController.OnSelectionOrIsolationChanged += HandleLocalSelectionOrIsolationChanged;
            }
            if (bioPhysicsKernel != null)
            {
                bioPhysicsKernel.OnVitalsChanged += HandleLocalVitalsChanged;
            }

            hooksSubscribed = true;
        }

        private void UnsubscribeSubsystemHooks()
        {
            if (!hooksSubscribed) return;

            if (meshKnifeSlicer != null)
            {
                meshKnifeSlicer.OnWorldSliceExecuted -= HandleLocalWorldSliceExecuted;
                meshKnifeSlicer.OnHeartReset -= HandleLocalHeartReset;
            }
            if (slicedPieceController != null)
            {
                slicedPieceController.OnSelectionOrIsolationChanged -= HandleLocalSelectionOrIsolationChanged;
            }
            if (bioPhysicsKernel != null)
            {
                bioPhysicsKernel.OnVitalsChanged -= HandleLocalVitalsChanged;
            }

            hooksSubscribed = false;
        }

        private void HandleLocalWorldSliceExecuted(Vector3 worldPoint, Vector3 worldNormal)
        {
            if (!IsFinite(worldPoint) || !IsFinite(worldNormal) || worldNormal.sqrMagnitude < 1e-8f) return;

            if (wsActive && wsConnected && wsIsPresenter)
            {
                EnqueueCloudMessage(new CloudSliceOutbound
                {
                    type = "SLICE_PLANE",
                    point = ToCanonicalPointArray(worldPoint),
                    normal = ToCanonicalNormalArray(worldNormal)
                });
            }

            if (currentRole != SyncRole.DoctorHost || !hostActive) return;

            Vector3 unitNormal = worldNormal.normalized;
            Vector3 localPt = targetOrgan != null ? targetOrgan.InverseTransformPoint(worldPoint) : worldPoint;
            Vector3 localNorm = targetOrgan != null ? targetOrgan.InverseTransformDirection(unitNormal).normalized : unitNormal;
            if (localNorm.sqrMagnitude < 1e-8f) localNorm = unitNormal;

            sliceHistory.Add(new SliceHistoryRecord
            {
                heartLocalPoint = localPt,
                heartLocalNormal = localNorm,
                worldPoint = worldPoint,
                worldNormal = unitNormal
            });

            WirePacket pkt = BuildHeartTransformPacket("SLICE_PLANE");
            pkt.pPt = worldPoint;
            pkt.pNorm = unitNormal;
            pkt.imm = false;
            BroadcastTcpToAllStudents(pkt);
        }

        private void HandleLocalHeartReset()
        {
            if (wsActive && wsConnected && wsIsPresenter)
            {
                EnqueueCloudMessage(new CloudTypeOnlyOutbound { type = "RESET_HEART" });
            }

            if (currentRole != SyncRole.DoctorHost || !hostActive) return;

            sliceHistory.Clear();
            WirePacket pkt = BuildHeartTransformPacket("RESET_HEART");
            pkt.imm = false;
            BroadcastTcpToAllStudents(pkt);
        }

        private void HandleLocalSelectionOrIsolationChanged(int selectedIdx, bool isIsolated)
        {
            if (currentRole != SyncRole.DoctorHost || !hostActive) return;

            WirePacket pkt = new WirePacket
            {
                t = "PIECE_STATE",
                cid = localClientId,
                sel = selectedIdx,
                iso = isIsolated
            };
            BroadcastTcpToAllStudents(pkt);
        }

        private void HandleLocalVitalsChanged()
        {
            if (wsActive && wsConnected && wsIsPresenter)
            {
                EnqueueCloudMessage(BuildCloudVitalsOutbound());
                CaptureBaselineVitalsSnapshot();
            }

            if (currentRole != SyncRole.DoctorHost || !hostActive) return;
            BroadcastCurrentVitalsTcp();
        }

        private void CaptureBaselineVitalsSnapshot()
        {
            if (bioPhysicsKernel != null)
            {
                lastSentBpm = bioPhysicsKernel.TargetHeartRateBPM;
                lastSentK = bioPhysicsKernel.PotassiumOutMm;
                lastSentPh = bioPhysicsKernel.ArterialPH;
                lastSentPo2 = bioPhysicsKernel.ArterialPO2MmHg;
                lastSentHb = bioPhysicsKernel.HemoglobinGPerDl;
            }
            if (organStateManager != null)
            {
                lastSentPathology = organStateManager.currentPathology ?? string.Empty;
            }
        }

        private void PollVitalsAndPathologyChanges()
        {
            bool changed = false;
            if (bioPhysicsKernel != null)
            {
                if (Mathf.Abs(bioPhysicsKernel.TargetHeartRateBPM - lastSentBpm) > 0.05f ||
                    Mathf.Abs(bioPhysicsKernel.PotassiumOutMm - lastSentK) > 0.02f ||
                    Mathf.Abs(bioPhysicsKernel.ArterialPH - lastSentPh) > 0.005f ||
                    Mathf.Abs(bioPhysicsKernel.ArterialPO2MmHg - lastSentPo2) > 0.25f ||
                    Mathf.Abs(bioPhysicsKernel.HemoglobinGPerDl - lastSentHb) > 0.05f)
                {
                    changed = true;
                }
            }

            if (organStateManager != null)
            {
                string currPath = organStateManager.currentPathology ?? string.Empty;
                if (!string.Equals(currPath, lastSentPathology, StringComparison.Ordinal))
                {
                    changed = true;
                }
            }

            if (changed)
            {
                if (wsActive && wsConnected && wsIsPresenter)
                {
                    EnqueueCloudMessage(BuildCloudVitalsOutbound());
                }
                if (currentRole == SyncRole.DoctorHost && hostActive)
                {
                    BroadcastCurrentVitalsTcp();
                }
                else
                {
                    CaptureBaselineVitalsSnapshot();
                }
            }
        }

        private void BroadcastCurrentVitalsTcp()
        {
            WirePacket pkt = BuildVitalsPacket();
            BroadcastTcpToAllStudents(pkt);
            CaptureBaselineVitalsSnapshot();
        }

        private WirePacket BuildVitalsPacket()
        {
            return new WirePacket
            {
                t = "VITALS_SYNC",
                cid = localClientId,
                bpm = bioPhysicsKernel != null ? bioPhysicsKernel.TargetHeartRateBPM : 72f,
                k = bioPhysicsKernel != null ? bioPhysicsKernel.PotassiumOutMm : 4.0f,
                ph = bioPhysicsKernel != null ? bioPhysicsKernel.ArterialPH : 7.40f,
                po2 = bioPhysicsKernel != null ? bioPhysicsKernel.ArterialPO2MmHg : 95.0f,
                hb = bioPhysicsKernel != null ? bioPhysicsKernel.HemoglobinGPerDl : 14.5f,
                path = organStateManager != null ? (organStateManager.currentPathology ?? "HEALTHY") : string.Empty
            };
        }

        private WirePacket BuildHeartTransformPacket(string tag)
        {
            Transform tr = targetOrgan != null ? targetOrgan : transform;
            return new WirePacket
            {
                t = tag,
                cid = localClientId,
                cname = localClientName,
                pos = tr.localPosition,
                rot = Quaternion.Normalize(tr.localRotation),
                scl = tr.localScale
            };
        }

        private void SendFullSnapshotToPeer(StudentPeerSession peer)
        {
            if (peer == null || !peer.alive) return;

            // 1. Clear Student state immediately so slice replay starts from clean uncut geometry
            WirePacket resetPkt = BuildHeartTransformPacket("RESET_HEART");
            resetPkt.imm = true;
            SendTcpPacketToPeer(peer, resetPkt);

            // 2. Align Heart local transform immediately before world slice conversion
            SendTcpPacketToPeer(peer, BuildHeartTransformPacket("HEART_TRANSFORM"));

            // 3. Replay every historical cut plane cleanly (in current world space after aligning Heart)
            for (int i = 0; i < sliceHistory.Count; i++)
            {
                SliceHistoryRecord rec = sliceHistory[i];
                Vector3 wp = targetOrgan != null ? targetOrgan.TransformPoint(rec.heartLocalPoint) : rec.worldPoint;
                Vector3 wn = targetOrgan != null ? targetOrgan.TransformDirection(rec.heartLocalNormal).normalized : rec.worldNormal;
                if (wn.sqrMagnitude < 1e-8f) wn = rec.worldNormal;

                SendTcpPacketToPeer(peer, new WirePacket
                {
                    t = "SLICE_PLANE",
                    cid = localClientId,
                    pPt = wp,
                    pNorm = wn,
                    imm = true
                });
            }

            // 4. Send current piece poses in bounded chunks (always well under 4096 bytes)
            if (meshKnifeSlicer != null && meshKnifeSlicer.IsSplit)
            {
                List<GameObject> pieces = meshKnifeSlicer.GetActivePieceGameObjects();
                for (int offset = 0; offset < pieces.Count; offset += MaxPiecesPerUdpChunk)
                {
                    int batchCount = Mathf.Min(MaxPiecesPerUdpChunk, pieces.Count - offset);
                    PiecePose[] poses = new PiecePose[batchCount];
                    for (int j = 0; j < batchCount; j++)
                    {
                        Transform pt = pieces[offset + j] != null ? pieces[offset + j].transform : null;
                        poses[j] = pt != null
                            ? new PiecePose { pos = pt.localPosition, rot = Quaternion.Normalize(pt.localRotation), scl = pt.localScale }
                            : new PiecePose { pos = Vector3.zero, rot = Quaternion.identity, scl = Vector3.one };
                    }
                    SendTcpPacketToPeer(peer, new WirePacket
                    {
                        t = "PIECE_BATCH",
                        cid = localClientId,
                        idx = offset,
                        imm = true,
                        pcs = poses
                    });
                }
            }

            // 5. Send piece selection, isolation, vitals, and end marker
            SendTcpPacketToPeer(peer, new WirePacket
            {
                t = "PIECE_STATE",
                cid = localClientId,
                sel = slicedPieceController != null ? slicedPieceController.GetSelectedPieceIndex() : -1,
                iso = slicedPieceController != null && slicedPieceController.IsIsolateMode
            });
            SendTcpPacketToPeer(peer, BuildVitalsPacket());
            SendTcpPacketToPeer(peer, new WirePacket { t = "SNAPSHOT_END", cid = localClientId });
        }

        #endregion

        #region Outbound Doctor Networking

        private void BroadcastTcpToAllStudents(WirePacket packet)
        {
            byte[] frame = SerializeTcpLine(packet);
            if (frame == null) return;

            lock (peersLock)
            {
                if (connectedPeers.Count == 0) return;
                for (int i = 0; i < connectedPeers.Count; i++)
                {
                    StudentPeerSession p = connectedPeers[i];
                    if (p.alive)
                    {
                        p.EnqueueFrame(frame);
                        totalPacketsSent++;
                    }
                }
            }
        }

        private void SendTcpPacketToPeer(StudentPeerSession peer, WirePacket packet)
        {
            if (peer == null || !peer.alive) return;
            byte[] frame = SerializeTcpLine(packet);
            if (frame == null) return;
            peer.EnqueueFrame(frame);
            totalPacketsSent++;
        }

        private byte[] SerializeTcpLine(WirePacket packet)
        {
            if (packet == null) return null;
            string json = JsonUtility.ToJson(packet) + "\n";
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            if (bytes.Length > MaxPacketBytes)
            {
                Debug.LogWarning($"[NetworkHoloSync] Skipped oversized TCP packet ({bytes.Length} > {MaxPacketBytes} bytes).");
                return null;
            }
            return bytes;
        }

        private void BroadcastDoctorUdpTransformFrame(bool laserActive, bool laserSwiping, Vector3 laserLocalPos)
        {
            if (!hostActive || hostUdpSocket == null) return;

            List<IPEndPoint> targets = CollectStudentUdpTargets();
            if (targets.Count == 0) return;

            List<GameObject> pieces = (meshKnifeSlicer != null && meshKnifeSlicer.IsSplit)
                ? meshKnifeSlicer.GetActivePieceGameObjects()
                : null;

            int totalPieces = pieces != null ? pieces.Count : 0;
            int firstBatch = Mathf.Min(MaxPiecesPerUdpChunk, totalPieces);
            outboundUdpSeq++;

            WirePacket headerPkt = BuildHeartTransformPacket("TRANSFORM_FRAME");
            headerPkt.seq = outboundUdpSeq;
            headerPkt.idx = 0;
            headerPkt.lpOn = laserActive;
            headerPkt.lpSw = laserSwiping;
            headerPkt.lpPos = laserLocalPos;
            headerPkt.pcs = BuildPiecePoseArray(pieces, 0, firstBatch);

            SendUdpToTargets(headerPkt, targets);

            for (int offset = firstBatch; offset < totalPieces; offset += MaxPiecesPerUdpChunk)
            {
                int batchCount = Mathf.Min(MaxPiecesPerUdpChunk, totalPieces - offset);
                WirePacket chunkPkt = new WirePacket
                {
                    t = "PIECE_BATCH",
                    cid = localClientId,
                    seq = outboundUdpSeq,
                    idx = offset,
                    pcs = BuildPiecePoseArray(pieces, offset, batchCount)
                };
                SendUdpToTargets(chunkPkt, targets);
            }
        }

        private void BroadcastDoctorLaserPacket(bool laserActive, bool laserSwiping, Vector3 laserLocalPos)
        {
            if (!hostActive || hostUdpSocket == null) return;
            List<IPEndPoint> targets = CollectStudentUdpTargets();
            if (targets.Count == 0) return;

            outboundUdpSeq++;
            WirePacket pkt = new WirePacket
            {
                t = "LASER_POINTER",
                cid = localClientId,
                seq = outboundUdpSeq,
                lpOn = laserActive,
                lpSw = laserSwiping,
                lpPos = laserLocalPos
            };
            SendUdpToTargets(pkt, targets);
        }

        private void SendUdpToTargets(WirePacket pkt, List<IPEndPoint> targets)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(pkt));
            if (bytes.Length > MaxPacketBytes)
            {
                Debug.LogWarning($"[NetworkHoloSync] Skipped oversized UDP datagram ({bytes.Length} > {MaxPacketBytes} bytes).");
                return;
            }

            for (int i = 0; i < targets.Count; i++)
            {
                try
                {
                    hostUdpSocket.Send(bytes, bytes.Length, targets[i]);
                    totalPacketsSent++;
                }
                catch { }
            }
        }

        private static PiecePose[] BuildPiecePoseArray(List<GameObject> pieces, int offset, int count)
        {
            if (pieces == null || count <= 0) return null;
            PiecePose[] arr = new PiecePose[count];
            for (int i = 0; i < count; i++)
            {
                GameObject go = pieces[offset + i];
                if (go != null)
                {
                    Transform t = go.transform;
                    arr[i] = new PiecePose
                    {
                        pos = t.localPosition,
                        rot = Quaternion.Normalize(t.localRotation),
                        scl = t.localScale
                    };
                }
                else
                {
                    arr[i] = new PiecePose { pos = Vector3.zero, rot = Quaternion.identity, scl = Vector3.one };
                }
            }
            return arr;
        }

        private List<IPEndPoint> CollectStudentUdpTargets()
        {
            List<IPEndPoint> endpoints = new List<IPEndPoint>(4);
            lock (peersLock)
            {
                for (int i = 0; i < connectedPeers.Count; i++)
                {
                    StudentPeerSession p = connectedPeers[i];
                    if (!p.alive || !IsPrivateOrLoopbackAddress(p.remoteIp)) continue;
                    int port = p.udpListenPort > 0 ? p.udpListenPort : udpStatePort;
                    bool duplicate = false;
                    for (int k = 0; k < endpoints.Count; k++)
                    {
                        if (endpoints[k].Address.Equals(p.remoteIp) && endpoints[k].Port == port)
                        {
                            duplicate = true;
                            break;
                        }
                    }
                    if (!duplicate)
                    {
                        endpoints.Add(new IPEndPoint(p.remoteIp, port));
                    }
                }
            }
            return endpoints;
        }

        private void BroadcastDiscoveryBeacon()
        {
            if (!hostActive || discoveryBroadcaster == null) return;

            string safeName = SanitizeToken(Environment.MachineName, "HoloMedHost");
            string payload = string.Format(
                CultureInfo.InvariantCulture,
                "{0}|{1}|{2}|{3}|{4}",
                DiscoveryHeader,
                DiscoveryVersion,
                safeName,
                tcpPort,
                udpStatePort);
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            if (bytes.Length > MaxPacketBytes) return;

            try
            {
                discoveryBroadcaster.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Broadcast, udpDiscoveryPort));
            }
            catch { }

            // Directed broadcast per active private RFC1918 NIC handles multi-adapter Windows setups cleanly
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    IPInterfaceProperties ipProps = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in ipProps.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (!IsPrivateOrLoopbackAddress(ua.Address)) continue;
                        if (ua.IPv4Mask == null) continue;

                        byte[] addrBytes = ua.Address.GetAddressBytes();
                        byte[] maskBytes = ua.IPv4Mask.GetAddressBytes();
                        byte[] bcastBytes = new byte[4];
                        for (int b = 0; b < 4; b++)
                        {
                            bcastBytes[b] = (byte)(addrBytes[b] | ~maskBytes[b]);
                        }
                        IPAddress directedBcast = new IPAddress(bcastBytes);
                        discoveryBroadcaster.Send(bytes, bytes.Length, new IPEndPoint(directedBcast, udpDiscoveryPort));
                    }
                }
            }
            catch { }
        }

        #endregion

        #region Student Socket Setup & Reconnect

        private bool InitializeStudentSockets()
        {
            try
            {
                studentUdpSocket = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
                studentLocalUdpPort = ((IPEndPoint)studentUdpSocket.Client.LocalEndPoint).Port;
                clientActive = true;

                studentUdpReadThread = new Thread(StudentUdpReceiveLoop)
                {
                    IsBackground = true,
                    Name = "HoloMed_StudentUdpRecv"
                };
                studentUdpReadThread.Start();
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[NetworkHoloSync] Failed to bind Student UDP socket: {ex.Message}");
                return false;
            }
        }

        private void StartDiscoveryListenerSocket()
        {
            try
            {
                discoveryListener = new UdpClient();
                discoveryListener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                discoveryListener.EnableBroadcast = true;
                discoveryListener.Client.Bind(new IPEndPoint(IPAddress.Any, udpDiscoveryPort));

                discoveryListenThread = new Thread(DiscoveryListenLoop)
                {
                    IsBackground = true,
                    Name = "HoloMed_LanDiscovery"
                };
                discoveryListenThread.Start();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[NetworkHoloSync] LAN discovery bind warning on port {udpDiscoveryPort}: {ex.Message}");
            }
        }

        private bool TryEstablishStudentTcpConnection(string hostIp, int targetTcpPort)
        {
            CloseStudentTcpOnly();

            if (!IPAddress.TryParse(hostIp, out IPAddress parsedHost) || !IsPrivateOrLoopbackAddress(parsedHost))
            {
                return false;
            }

            try
            {
                TcpClient client = new TcpClient();
                IAsyncResult ar = client.BeginConnect(parsedHost, targetTcpPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(350)))
                {
                    try { client.Close(); } catch { }
                    return false;
                }
                client.EndConnect(ar);
                client.NoDelay = true;

                NetworkStream stream = client.GetStream();
                studentTcpClient = client;
                studentTcpStream = stream;
                studentTcpConnected = true;
                connectedHostIp = hostIp;
                isConnected = true;

                studentTcpReadThread = new Thread(() => StudentTcpReceiveLoop(client, stream, parsedHost))
                {
                    IsBackground = true,
                    Name = "HoloMed_StudentTcpRecv"
                };
                studentTcpReadThread.Start();

                SendStudentTcpPacket(new WirePacket
                {
                    t = "HELLO",
                    cid = localClientId,
                    cname = localClientName,
                    udpPort = studentLocalUdpPort
                });
                SendStudentTcpPacket(new WirePacket
                {
                    t = "REQUEST_SNAPSHOT",
                    cid = localClientId
                });
                SendStudentUdpRegister(parsedHost);

                Debug.Log($"<color=#00FFB4>[NetworkHoloSync]</color> Connected to Doctor Host {hostIp}:{targetTcpPort} (UDP:{studentLocalUdpPort}) -> requested full snapshot.");
                return true;
            }
            catch
            {
                CloseStudentTcpOnly();
                return false;
            }
        }

        private void SendStudentTcpPacket(WirePacket packet)
        {
            if (!studentTcpConnected || studentTcpStream == null) return;
            byte[] frame = SerializeTcpLine(packet);
            if (frame == null) return;
            try
            {
                lock (studentSendLock)
                {
                    if (studentTcpStream != null)
                    {
                        studentTcpStream.Write(frame, 0, frame.Length);
                        studentTcpStream.Flush();
                        totalPacketsSent++;
                    }
                }
            }
            catch
            {
                studentTcpConnected = false;
                isConnected = false;
            }
        }

        private void SendStudentUdpRegister(IPAddress hostAddr)
        {
            if (!clientActive || studentUdpSocket == null || !IsPrivateOrLoopbackAddress(hostAddr)) return;
            try
            {
                WirePacket reg = new WirePacket
                {
                    t = "HELLO",
                    cid = localClientId,
                    udpPort = studentLocalUdpPort
                };
                byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(reg));
                if (bytes.Length <= MaxPacketBytes)
                {
                    studentUdpSocket.Send(bytes, bytes.Length, new IPEndPoint(hostAddr, activeHostUdpPort));
                    totalPacketsSent++;
                }
            }
            catch { }
        }

        #endregion

        #region Background Worker Loops (Strictly Marshalled, <= 4096 Bytes, RFC1918 Filtered)

        private void HostTcpAcceptLoop()
        {
            while (hostActive && tcpListener != null)
            {
                try
                {
                    TcpClient client = tcpListener.AcceptTcpClient();
                    IPEndPoint remoteEp = client.Client.RemoteEndPoint as IPEndPoint;
                    IPAddress remoteIp = remoteEp != null ? remoteEp.Address : null;

                    if (!IsPrivateOrLoopbackAddress(remoteIp))
                    {
                        EnqueueThrottledSecurityLog($"[NetworkHoloSync] Security Block: Rejected non-private TCP connection from {remoteIp}.");
                        try { client.Close(); } catch { }
                        continue;
                    }

                    client.NoDelay = true;
                    IPAddress normalizedIp = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;
                    StudentPeerSession peer = new StudentPeerSession(client, client.GetStream(), normalizedIp, udpStatePort);

                    lock (peersLock)
                    {
                        connectedPeers.Add(peer);
                    }

                    peer.readerThread = new Thread(() => HostPeerReadLoop(peer))
                    {
                        IsBackground = true,
                        Name = "HoloMed_HostPeerRead"
                    };
                    peer.writerThread = new Thread(() => HostPeerWriteLoop(peer))
                    {
                        IsBackground = true,
                        Name = "HoloMed_HostPeerWrite"
                    };
                    peer.readerThread.Start();
                    peer.writerThread.Start();
                }
                catch (SocketException)
                {
                    if (!hostActive) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (hostActive) logQueue.Enqueue($"[NetworkHoloSync] TCP Accept warning: {ex.Message}");
                }
            }
        }

        private void HostPeerReadLoop(StudentPeerSession peer)
        {
            byte[] lineBuf = new byte[MaxPacketBytes + 1];
            int lineLen = 0;

            try
            {
                while (hostActive && peer.alive)
                {
                    int b = peer.stream.ReadByte();
                    if (b < 0) break;

                    if (b == '\n')
                    {
                        if (lineLen > 0)
                        {
                            string json = Encoding.UTF8.GetString(lineBuf, 0, lineLen);
                            lineLen = 0;
                            incomingQueue.Enqueue(new IncomingPacket
                            {
                                json = json,
                                senderIp = peer.remoteIp,
                                senderPort = peer.udpListenPort,
                                fromTcp = true,
                                sourcePeer = peer
                            });
                        }
                        continue;
                    }

                    if (b == '\r') continue;

                    if (lineLen >= MaxPacketBytes)
                    {
                        EnqueueThrottledSecurityLog($"[NetworkHoloSync] Security Block: Dropped TCP peer {peer.remoteIp} exceeding {MaxPacketBytes}-byte frame cap.");
                        break;
                    }

                    lineBuf[lineLen++] = (byte)b;
                }
            }
            catch { }
            finally
            {
                peer.Close();
            }
        }

        private void HostPeerWriteLoop(StudentPeerSession peer)
        {
            try
            {
                while (hostActive && peer.alive)
                {
                    while (peer.sendQueue.TryDequeue(out byte[] frame))
                    {
                        if (!hostActive || !peer.alive) break;
                        peer.stream.Write(frame, 0, frame.Length);
                    }
                    peer.stream.Flush();
                    peer.sendSignal.WaitOne(50);
                }
            }
            catch
            {
                peer.Close();
            }
        }

        private void HostUdpReceiveLoop()
        {
            IPEndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
            while (hostActive && hostUdpSocket != null)
            {
                try
                {
                    byte[] raw = hostUdpSocket.Receive(ref remoteEp);
                    if (raw == null || raw.Length == 0) continue;

                    if (raw.Length > MaxPacketBytes)
                    {
                        EnqueueThrottledSecurityLog($"[NetworkHoloSync] Security Block: Dropped oversized UDP datagram ({raw.Length} bytes) from {remoteEp.Address}.");
                        continue;
                    }
                    if (!IsPrivateOrLoopbackAddress(remoteEp.Address))
                    {
                        EnqueueThrottledSecurityLog($"[NetworkHoloSync] Security Block: Dropped UDP datagram from public IP {remoteEp.Address}.");
                        continue;
                    }

                    string json = Encoding.UTF8.GetString(raw);
                    incomingQueue.Enqueue(new IncomingPacket
                    {
                        json = json,
                        senderIp = remoteEp.Address.IsIPv4MappedToIPv6 ? remoteEp.Address.MapToIPv4() : remoteEp.Address,
                        senderPort = remoteEp.Port,
                        fromTcp = false
                    });
                }
                catch (SocketException)
                {
                    if (!hostActive) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch { }
            }
        }

        private void StudentTcpReceiveLoop(TcpClient client, NetworkStream stream, IPAddress expectedHost)
        {
            byte[] lineBuf = new byte[MaxPacketBytes + 1];
            int lineLen = 0;

            try
            {
                while (clientActive && studentTcpConnected && ReferenceEquals(studentTcpClient, client))
                {
                    int b = stream.ReadByte();
                    if (b < 0) break;

                    if (b == '\n')
                    {
                        if (lineLen > 0)
                        {
                            string json = Encoding.UTF8.GetString(lineBuf, 0, lineLen);
                            lineLen = 0;
                            incomingQueue.Enqueue(new IncomingPacket
                            {
                                json = json,
                                senderIp = expectedHost,
                                senderPort = activeHostTcpPort,
                                fromTcp = true
                            });
                        }
                        continue;
                    }

                    if (b == '\r') continue;

                    if (lineLen >= MaxPacketBytes)
                    {
                        EnqueueThrottledSecurityLog($"[NetworkHoloSync] Security Block: Dropped oversized TCP message (> {MaxPacketBytes} bytes) from host.");
                        break;
                    }

                    lineBuf[lineLen++] = (byte)b;
                }
            }
            catch { }
            finally
            {
                if (ReferenceEquals(studentTcpClient, client))
                {
                    studentTcpConnected = false;
                }
            }
        }

        private void StudentUdpReceiveLoop()
        {
            IPEndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
            while (clientActive && studentUdpSocket != null)
            {
                try
                {
                    byte[] raw = studentUdpSocket.Receive(ref remoteEp);
                    if (raw == null || raw.Length == 0) continue;

                    if (raw.Length > MaxPacketBytes)
                    {
                        EnqueueThrottledSecurityLog($"[NetworkHoloSync] Security Block: Rejected UDP datagram > {MaxPacketBytes} bytes from {remoteEp.Address}.");
                        continue;
                    }
                    if (!IsPrivateOrLoopbackAddress(remoteEp.Address))
                    {
                        EnqueueThrottledSecurityLog($"[NetworkHoloSync] Security Block: Rejected UDP datagram from non-private IP {remoteEp.Address}.");
                        continue;
                    }

                    string json = Encoding.UTF8.GetString(raw);
                    incomingQueue.Enqueue(new IncomingPacket
                    {
                        json = json,
                        senderIp = remoteEp.Address.IsIPv4MappedToIPv6 ? remoteEp.Address.MapToIPv4() : remoteEp.Address,
                        senderPort = remoteEp.Port,
                        fromTcp = false
                    });
                }
                catch (SocketException)
                {
                    if (!clientActive) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch { }
            }
        }

        private void DiscoveryListenLoop()
        {
            IPEndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);
            while (clientActive && discoveryListener != null)
            {
                try
                {
                    byte[] raw = discoveryListener.Receive(ref remoteEp);
                    if (raw == null || raw.Length == 0 || raw.Length > MaxPacketBytes) continue;
                    if (!IsPrivateOrLoopbackAddress(remoteEp.Address)) continue;

                    string msg = Encoding.UTF8.GetString(raw).Trim();
                    string[] parts = msg.Split('|');
                    if (parts.Length != 5) continue;
                    if (!string.Equals(parts[0], DiscoveryHeader, StringComparison.Ordinal)) continue;
                    if (!string.Equals(parts[1], DiscoveryVersion, StringComparison.Ordinal)) continue;
                    if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hTcp) || hTcp < 1 || hTcp > 65535) continue;
                    if (!int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int hUdp) || hUdp < 1 || hUdp > 65535) continue;

                    IPAddress hostIp = remoteEp.Address.IsIPv4MappedToIPv6 ? remoteEp.Address.MapToIPv4() : remoteEp.Address;
                    discoveredHostQueue.Enqueue(new DiscoveredHostInfo
                    {
                        ip = hostIp.ToString(),
                        machineName = parts[2],
                        tcpPort = hTcp,
                        udpPort = hUdp
                    });
                }
                catch (SocketException)
                {
                    if (!clientActive) break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch { }
            }
        }

        #endregion

        #region Main-Thread Packet Processing

        private void DrainLogQueue()
        {
            while (logQueue.TryDequeue(out string msg))
            {
                Debug.LogWarning(msg);
            }
        }

        private void EnqueueThrottledSecurityLog(string msg)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            long prevTicks = Interlocked.Read(ref lastSecurityWarnTicks);
            if (prevTicks != 0L && (nowTicks - prevTicks) < (Stopwatch.Frequency * 2L)) return;

            Interlocked.Exchange(ref lastSecurityWarnTicks, nowTicks);
            if (logQueue.Count < 4)
            {
                logQueue.Enqueue(msg);
            }
        }

        private void DrainDiscoveredHosts()
        {
            while (discoveredHostQueue.TryDequeue(out DiscoveredHostInfo info))
            {
                if (desiredRole != SyncRole.StudentClient || currentRole != SyncRole.StudentClient || !clientActive)
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(pinnedHostIp) && !string.Equals(pinnedHostIp, info.ip, StringComparison.Ordinal))
                {
                    continue;
                }
                if (studentTcpConnected) continue;

                pinnedHostIp = info.ip;
                activeHostTcpPort = info.tcpPort;
                activeHostUdpPort = info.udpPort;
                if (TryEstablishStudentTcpConnection(info.ip, info.tcpPort))
                {
                    Debug.Log($"<color=#00FFB4>[NetworkHoloSync]</color> Auto-discovered Doctor Host '{info.machineName}' at {info.ip}:{info.tcpPort}");
                }
            }
        }

        private void DrainIncomingPackets()
        {
            int maxPerFrame = 256;
            while (maxPerFrame-- > 0 && incomingQueue.TryDequeue(out IncomingPacket raw))
            {
                if (string.IsNullOrEmpty(raw.json) || Encoding.UTF8.GetByteCount(raw.json) > MaxPacketBytes)
                {
                    continue;
                }

                WirePacket pkt;
                try
                {
                    pkt = JsonUtility.FromJson<WirePacket>(raw.json);
                }
                catch
                {
                    continue;
                }

                if (pkt == null || string.IsNullOrEmpty(pkt.t)) continue;
                totalPacketsReceived++;

                if (currentRole == SyncRole.DoctorHost)
                {
                    HandleDoctorIncomingPacket(pkt, raw);
                }
                else if (currentRole == SyncRole.StudentClient)
                {
                    if (string.Equals(pkt.cid, localClientId, StringComparison.Ordinal)) continue;
                    HandleStudentIncomingPacket(pkt);
                }
            }
        }

        private void HandleDoctorIncomingPacket(WirePacket pkt, IncomingPacket raw)
        {
            switch (pkt.t)
            {
                case "HELLO":
                {
                    if (raw.sourcePeer != null)
                    {
                        raw.sourcePeer.clientId = pkt.cid ?? string.Empty;
                        if (pkt.udpPort > 0 && pkt.udpPort <= 65535)
                        {
                            raw.sourcePeer.udpListenPort = pkt.udpPort;
                        }
                    }
                    else if (!raw.fromTcp && pkt.udpPort > 0 && pkt.udpPort <= 65535)
                    {
                        lock (peersLock)
                        {
                            for (int i = 0; i < connectedPeers.Count; i++)
                            {
                                if (string.Equals(connectedPeers[i].clientId, pkt.cid, StringComparison.Ordinal) ||
                                    connectedPeers[i].remoteIp.Equals(raw.senderIp))
                                {
                                    connectedPeers[i].udpListenPort = pkt.udpPort;
                                }
                            }
                        }
                    }
                    break;
                }

                case "REQUEST_SNAPSHOT":
                {
                    if (raw.sourcePeer != null)
                    {
                        SendFullSnapshotToPeer(raw.sourcePeer);
                    }
                    break;
                }

                case "PING":
                {
                    WirePacket pong = new WirePacket
                    {
                        t = "PONG",
                        cid = localClientId,
                        tsTicks = pkt.tsTicks
                    };
                    if (raw.fromTcp && raw.sourcePeer != null)
                    {
                        SendTcpPacketToPeer(raw.sourcePeer, pong);
                    }
                    else if (!raw.fromTcp && hostUdpSocket != null && IsPrivateOrLoopbackAddress(raw.senderIp))
                    {
                        int replyPort = (pkt.udpPort > 0 && pkt.udpPort <= 65535) ? pkt.udpPort : raw.senderPort;
                        byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(pong));
                        if (bytes.Length <= MaxPacketBytes)
                        {
                            try
                            {
                                hostUdpSocket.Send(bytes, bytes.Length, new IPEndPoint(raw.senderIp, replyPort));
                                totalPacketsSent++;
                            }
                            catch { }
                        }
                    }
                    break;
                }
            }
        }

        private void HandleStudentIncomingPacket(WirePacket pkt)
        {
            switch (pkt.t)
            {
                case "HEART_TRANSFORM":
                {
                    ApplyIncomingHeartPose(pkt, snapImmediately: true);
                    break;
                }

                case "TRANSFORM_FRAME":
                {
                    if (!AcceptUdpSequence(pkt)) return;
                    ApplyIncomingHeartPose(pkt, snapImmediately: false);
                    ApplyIncomingPieceBatchTargets(pkt);
                    ApplyIncomingLaserPacket(pkt);
                    break;
                }

                case "PIECE_BATCH":
                {
                    if (!pkt.imm && !AcceptUdpSequence(pkt)) return;
                    ApplyIncomingPieceBatchTargets(pkt);
                    break;
                }

                case "LASER_POINTER":
                {
                    if (!AcceptUdpSequence(pkt)) return;
                    ApplyIncomingLaserPacket(pkt);
                    break;
                }

                case "SLICE_PLANE":
                {
                    if (!pkt.imm)
                    {
                        ApplyIncomingHeartPose(pkt, snapImmediately: true);
                    }
                    if (meshKnifeSlicer != null && IsFinite(pkt.pPt) && IsFinite(pkt.pNorm) && pkt.pNorm.sqrMagnitude > 1e-8f)
                    {
                        meshKnifeSlicer.ApplyRemoteSliceWorldPlane(pkt.pPt, pkt.pNorm.normalized, immediateSeparation: pkt.imm);
                        EnsureRemotePieceTargetCapacity(meshKnifeSlicer.ActivePieceCount);
                    }
                    break;
                }

                case "RESET_HEART":
                {
                    ResetStudentInterpolationState();
                    meshKnifeSlicer?.ApplyRemoteResetHeart(immediate: pkt.imm);
                    break;
                }

                case "PIECE_STATE":
                {
                    slicedPieceController?.ApplyRemoteSelectionAndIsolation(pkt.sel, pkt.iso);
                    break;
                }

                case "VITALS_SYNC":
                {
                    ApplyIncomingVitals(pkt);
                    break;
                }

                case "SNAPSHOT_END":
                {
                    Debug.Log("<color=#00FFB4>[NetworkHoloSync]</color> Late-joiner state snapshot applied.");
                    break;
                }
            }
        }

        private bool AcceptUdpSequence(WirePacket pkt)
        {
            if (!string.Equals(lastAuthoritativeHostId, pkt.cid, StringComparison.Ordinal))
            {
                lastAuthoritativeHostId = pkt.cid ?? string.Empty;
                lastUdpSeqReceived = pkt.seq;
                return true;
            }
            if (pkt.seq <= lastUdpSeqReceived)
            {
                return false;
            }
            lastUdpSeqReceived = pkt.seq;
            return true;
        }

        private void ApplyIncomingHeartPose(WirePacket pkt, bool snapImmediately)
        {
            if (!IsFinite(pkt.pos) || !IsFinite(pkt.rot) || !IsFinite(pkt.scl)) return;

            Quaternion safeRot = NormalizeSafe(pkt.rot);
            Vector3 safeScale = ClampPositiveScale(pkt.scl, 0.05f, 20f);

            remoteHeartLocalPos = pkt.pos;
            remoteHeartLocalRot = safeRot;
            remoteHeartLocalScale = safeScale;
            hasRemoteHeartTarget = true;

            if (snapImmediately && targetOrgan != null)
            {
                targetOrgan.localPosition = remoteHeartLocalPos;
                targetOrgan.localRotation = remoteHeartLocalRot;
                targetOrgan.localScale = remoteHeartLocalScale;
                modelRotator?.SyncTargetToTransform();
            }
        }

        private void ApplyIncomingPieceBatchTargets(WirePacket pkt)
        {
            if (pkt.pcs == null || pkt.pcs.Length == 0 || pkt.idx < 0) return;

            int required = pkt.idx + pkt.pcs.Length;
            EnsureRemotePieceTargetCapacity(required);

            for (int i = 0; i < pkt.pcs.Length; i++)
            {
                PiecePose pose = pkt.pcs[i];
                if (!IsFinite(pose.pos) || !IsFinite(pose.rot) || !IsFinite(pose.scl)) continue;

                int pieceIdx = pkt.idx + i;
                Quaternion safeRot = NormalizeSafe(pose.rot);
                Vector3 safeScale = ClampPositiveScale(pose.scl, 0.05f, 20f);

                remotePieceTargets[pieceIdx] = new RemotePieceTarget
                {
                    valid = true,
                    localPosition = pose.pos,
                    localRotation = safeRot,
                    localScale = safeScale
                };

                if (pkt.imm && meshKnifeSlicer != null)
                {
                    meshKnifeSlicer.ApplyRemotePieceTransform(pieceIdx, pose.pos, safeRot, safeScale, 1.0f);
                }
            }
        }

        private void ApplyIncomingVitals(WirePacket pkt)
        {
            float safeBpm = (IsFinite(pkt.bpm) && pkt.bpm > 0f) ? Mathf.Clamp(pkt.bpm, 30f, 220f) : -1f;
            float safeK = (IsFinite(pkt.k) && pkt.k > 0f) ? Mathf.Clamp(pkt.k, 1.5f, 10.0f) : -1f;
            float safePh = (IsFinite(pkt.ph) && pkt.ph > 0f) ? Mathf.Clamp(pkt.ph, 6.8f, 7.8f) : -1f;
            float safePo2 = (IsFinite(pkt.po2) && pkt.po2 > 0f) ? Mathf.Clamp(pkt.po2, 10f, 600f) : -1f;
            float safeHb = (IsFinite(pkt.hb) && pkt.hb > 0f) ? Mathf.Clamp(pkt.hb, 3f, 24f) : -1f;

            if (bioPhysicsKernel != null)
            {
                bioPhysicsKernel.ApplyRemoteVitals(safeBpm, safeK, safePh, safePo2, safeHb);
            }
            if (heartbeatPulse != null && safeBpm > 0f)
            {
                heartbeatPulse.SetBPM(safeBpm / Mathf.Max(0.1f, heartbeatPulse.speed));
            }
            if (organStateManager != null && !string.IsNullOrEmpty(pkt.path))
            {
                if (!string.Equals(organStateManager.currentPathology, pkt.path, StringComparison.Ordinal))
                {
                    organStateManager.SetPathologyState(pkt.path);
                }
            }
        }

        #endregion

        #region 3D Doctor Laser Pointer

        private bool SampleDoctorLaserPointer(out bool active, out bool swiping, out Vector3 localPos)
        {
            active = false;
            swiping = false;
            localPos = lastDoctorLaserLocal;

            Transform root = targetOrgan != null ? targetOrgan : transform;

            if (meshKnifeSlicer != null && meshKnifeSlicer.IsKnifeCursorVisible)
            {
                Vector3 wp = meshKnifeSlicer.KnifeCursorWorldPosition;
                if (IsFinite(wp))
                {
                    active = true;
                    swiping = meshKnifeSlicer.IsKnifeCursorSwiping;
                    localPos = root.InverseTransformPoint(wp);
                }
            }
            else if (IsAltHeld() && TryRaycastAltPointerOnHeart(root, out Vector3 hitWorld))
            {
                active = true;
                swiping = IsMouseLeftHeld();
                localPos = root.InverseTransformPoint(hitWorld);
            }

            bool stateTransition = (active != wasDoctorLaserActive) || (swiping != wasDoctorLaserSwiping);
            wasDoctorLaserActive = active;
            wasDoctorLaserSwiping = swiping;
            if (active) lastDoctorLaserLocal = localPos;
            return stateTransition;
        }

        private bool TryRaycastAltPointerOnHeart(Transform heartRoot, out Vector3 hitWorld)
        {
            hitWorld = Vector3.zero;
            Camera cam = Camera.main;
            if (cam == null || heartRoot == null) return false;

            Vector2 screenPos = GetMouseScreenPosition();
            Ray ray = cam.ScreenPointToRay(new Vector3(screenPos.x, screenPos.y, 0f));

            RaycastHit[] hits = Physics.RaycastAll(ray, 100f);
            float bestDist = float.MaxValue;
            bool foundColliderHit = false;
            for (int i = 0; i < hits.Length; i++)
            {
                RaycastHit h = hits[i];
                if (h.collider == null) continue;
                Transform ht = h.collider.transform;
                bool onHeart = ht == heartRoot || ht.IsChildOf(heartRoot) ||
                               (meshKnifeSlicer != null && meshKnifeSlicer.TryGetSlicedPieceRoot(ht, out _));
                if (onHeart && h.distance < bestDist)
                {
                    bestDist = h.distance;
                    hitWorld = h.point;
                    foundColliderHit = true;
                }
            }
            if (foundColliderHit) return true;

            // Fallback onto Heart's bounding volume when uncut Heart uses mesh renderers without MeshCollider
            Bounds b = ComputeHeartWorldBounds(heartRoot);
            if (b.IntersectRay(ray, out float enterDist))
            {
                hitWorld = ray.GetPoint(enterDist);
                return true;
            }
            return false;
        }

        private void ApplyIncomingLaserPacket(WirePacket pkt)
        {
            if (!pkt.lpOn || !IsFinite(pkt.lpPos))
            {
                remoteLaserVisible = false;
                return;
            }

            bool wasHidden = !remoteLaserVisible || remoteLaserDotObj == null || !remoteLaserDotObj.activeSelf;
            remoteLaserTargetLocal = pkt.lpPos;
            remoteLaserSwiping = pkt.lpSw;
            remoteLaserVisible = true;
            lastRemoteLaserPacketTime = Time.unscaledTime;

            EnsureRemoteLaserDot();
            if (remoteLaserDotObj != null && wasHidden)
            {
                remoteLaserDotObj.transform.localPosition = remoteLaserTargetLocal;
                remoteLaserDotObj.SetActive(true);
            }
        }

        private void UpdateRemoteLaserDotVisual(float safeDt)
        {
            if (remoteLaserVisible && (Time.unscaledTime - lastRemoteLaserPacketTime) > laserInactivityTimeoutSec)
            {
                remoteLaserVisible = false;
            }

            if (!remoteLaserVisible)
            {
                HideRemoteLaserDot();
                return;
            }

            EnsureRemoteLaserDot();
            if (remoteLaserDotObj == null) return;

            if (!remoteLaserDotObj.activeSelf)
            {
                remoteLaserDotObj.SetActive(true);
            }

            float lerpAlpha = safeDt > 0f ? (1f - Mathf.Exp(-24f * safeDt)) : 1f;
            remoteLaserDotObj.transform.localPosition = Vector3.Lerp(
                remoteLaserDotObj.transform.localPosition,
                remoteLaserTargetLocal,
                lerpAlpha);

            float pulse = remoteLaserSwiping ? (1.28f + 0.08f * Mathf.Sin(Time.unscaledTime * 16f)) : 1f;
            float worldDiam = Mathf.Max(0.005f, laserWorldDiameter) * pulse;
            Transform parent = remoteLaserDotObj.transform.parent;
            if (parent == null)
            {
                remoteLaserDotObj.transform.localScale = Vector3.one * worldDiam;
            }
            else
            {
                Vector3 ps = parent.lossyScale;
                remoteLaserDotObj.transform.localScale = new Vector3(
                    worldDiam / Mathf.Max(1e-4f, Mathf.Abs(ps.x)),
                    worldDiam / Mathf.Max(1e-4f, Mathf.Abs(ps.y)),
                    worldDiam / Mathf.Max(1e-4f, Mathf.Abs(ps.z)));
            }

            if (remoteLaserDotMat != null)
            {
                Color c = remoteLaserSwiping ? laserActiveColor : laserHoverColor;
                if (remoteLaserDotMat.HasProperty("_BaseColor")) remoteLaserDotMat.SetColor("_BaseColor", c);
                if (remoteLaserDotMat.HasProperty("_Color")) remoteLaserDotMat.SetColor("_Color", c);
            }
        }

        private void EnsureRemoteLaserDot()
        {
            if (remoteLaserDotObj != null) return;

            Transform parent = targetOrgan != null ? targetOrgan : transform;
            remoteLaserDotObj = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            remoteLaserDotObj.name = "RemoteDoctorLaserPointer";
            remoteLaserDotObj.transform.SetParent(parent, false);

            if (remoteLaserDotObj.TryGetComponent<Collider>(out Collider col) && col != null)
            {
                Destroy(col);
            }

            if (remoteLaserDotObj.TryGetComponent<MeshRenderer>(out MeshRenderer mr) && mr != null)
            {
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                Shader unlit = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color") ?? Shader.Find("Standard");
                if (unlit != null)
                {
                    remoteLaserDotMat = new Material(unlit) { name = "RemoteDoctorLaserPointer_Mat" };
                    if (remoteLaserDotMat.HasProperty("_BaseColor")) remoteLaserDotMat.SetColor("_BaseColor", laserHoverColor);
                    if (remoteLaserDotMat.HasProperty("_Color")) remoteLaserDotMat.SetColor("_Color", laserHoverColor);
                    mr.sharedMaterial = remoteLaserDotMat;
                }
            }

            remoteLaserDotObj.SetActive(false);
        }

        private void HideRemoteLaserDot()
        {
            remoteLaserVisible = false;
            if (remoteLaserDotObj != null && remoteLaserDotObj.activeSelf)
            {
                remoteLaserDotObj.SetActive(false);
            }
        }

        private void CleanupRemoteLaserDot()
        {
            if (remoteLaserDotMat != null)
            {
                Destroy(remoteLaserDotMat);
                remoteLaserDotMat = null;
            }
            if (remoteLaserDotObj != null)
            {
                Destroy(remoteLaserDotObj);
                remoteLaserDotObj = null;
            }
        }

        #endregion

        #region Loopback Self-Test Worker

        private void RunLoopbackSelfTestWorker(bool restoreOfflineWhenDone)
        {
            TcpClient testTcp = null;
            NetworkStream testStream = null;
            UdpClient testUdp = null;

            try
            {
                testUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                testUdp.Client.ReceiveTimeout = 1200;
                int testUdpPort = ((IPEndPoint)testUdp.Client.LocalEndPoint).Port;

                Stopwatch tcpSw = Stopwatch.StartNew();
                testTcp = new TcpClient();
                testTcp.Connect(IPAddress.Loopback, tcpPort);
                testTcp.NoDelay = true;
                testTcp.ReceiveTimeout = 1200;
                testStream = testTcp.GetStream();

                // 1. Handshake + TCP PING/PONG RTT + Snapshot verification
                byte[] helloBytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(new WirePacket
                {
                    t = "HELLO",
                    cid = "HM-SELFTEST",
                    cname = "LoopbackSelfTest",
                    udpPort = testUdpPort
                }) + "\n");
                testStream.Write(helloBytes, 0, helloBytes.Length);

                byte[] pingBytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(new WirePacket
                {
                    t = "PING",
                    cid = "HM-SELFTEST",
                    tsTicks = Stopwatch.GetTimestamp()
                }) + "\n");
                testStream.Write(pingBytes, 0, pingBytes.Length);

                byte[] snapReq = Encoding.UTF8.GetBytes(JsonUtility.ToJson(new WirePacket
                {
                    t = "REQUEST_SNAPSHOT",
                    cid = "HM-SELFTEST"
                }) + "\n");
                testStream.Write(snapReq, 0, snapReq.Length);
                testStream.Flush();

                bool gotPong = false;
                bool gotSnapshotEnd = false;
                int tcpBytesChecked = 0;

                using (StreamReader reader = new StreamReader(testStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 2048, leaveOpen: true))
                {
                    for (int guard = 0; guard < 64 && !(gotPong && gotSnapshotEnd); guard++)
                    {
                        string line = reader.ReadLine();
                        if (string.IsNullOrEmpty(line)) break;
                        tcpBytesChecked = Encoding.UTF8.GetByteCount(line);
                        if (tcpBytesChecked > MaxPacketBytes)
                        {
                            throw new InvalidOperationException($"Loopback snapshot frame exceeded {MaxPacketBytes} bytes ({tcpBytesChecked}).");
                        }
                        WirePacket p = JsonUtility.FromJson<WirePacket>(line);
                        if (p == null) continue;
                        if (p.t == "PONG") gotPong = true;
                        else if (p.t == "SNAPSHOT_END") gotSnapshotEnd = true;
                    }
                }
                tcpSw.Stop();

                // 2. UDP PING/PONG + TRANSFORM_FRAME verification
                Stopwatch udpSw = Stopwatch.StartNew();
                byte[] udpPing = Encoding.UTF8.GetBytes(JsonUtility.ToJson(new WirePacket
                {
                    t = "PING",
                    cid = "HM-SELFTEST",
                    udpPort = testUdpPort,
                    tsTicks = Stopwatch.GetTimestamp()
                }));
                testUdp.Send(udpPing, udpPing.Length, new IPEndPoint(IPAddress.Loopback, udpStatePort));

                bool gotUdpPong = false;
                bool gotUdpTransform = false;
                IPEndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                for (int guard = 0; guard < 20 && !(gotUdpPong && gotUdpTransform); guard++)
                {
                    byte[] raw = testUdp.Receive(ref sender);
                    if (raw.Length > MaxPacketBytes)
                    {
                        throw new InvalidOperationException($"Loopback UDP datagram exceeded {MaxPacketBytes} bytes.");
                    }
                    WirePacket p = JsonUtility.FromJson<WirePacket>(Encoding.UTF8.GetString(raw));
                    if (p == null) continue;
                    if (p.t == "PONG") gotUdpPong = true;
                    else if (p.t == "TRANSFORM_FRAME") gotUdpTransform = true;
                }
                udpSw.Stop();

                // 3. Verify Security IP allowlist invariants
                bool guardsOk = IsPrivateOrLoopbackAddress(IPAddress.Loopback) &&
                                IsPrivateOrLoopbackAddress(IPAddress.IPv6Loopback) &&
                                IsPrivateOrLoopbackAddress(IPAddress.Parse("10.12.0.5")) &&
                                IsPrivateOrLoopbackAddress(IPAddress.Parse("172.16.4.2")) &&
                                IsPrivateOrLoopbackAddress(IPAddress.Parse("192.168.1.42")) &&
                                !IsPrivateOrLoopbackAddress(IPAddress.Parse("8.8.8.8"));

                double tcpMs = tcpSw.Elapsed.TotalMilliseconds;
                double udpMs = udpSw.Elapsed.TotalMilliseconds;
                lastLoopbackRttMs = (float)Math.Max(tcpMs, udpMs);

                if (gotPong && gotSnapshotEnd && gotUdpPong && gotUdpTransform && guardsOk)
                {
                    logQueue.Enqueue(string.Format(
                        CultureInfo.InvariantCulture,
                        "<color=#00FFB4>[NetworkHoloSync]</color> Loopback Self-Test PASSED (127.0.0.1) | TCP RTT: {0:F2} ms | UDP RTT: {1:F2} ms | Snapshot + TRANSFORM_FRAME verified | RFC1918 & {2}B guards OK.",
                        tcpMs,
                        udpMs,
                        MaxPacketBytes));
                }
                else
                {
                    logQueue.Enqueue($"[NetworkHoloSync] Loopback Self-Test PARTIAL | pong={gotPong}, snap={gotSnapshotEnd}, udpPong={gotUdpPong}, udpFrame={gotUdpTransform}, guards={guardsOk}");
                }
            }
            catch (Exception ex)
            {
                logQueue.Enqueue($"[NetworkHoloSync] Loopback Self-Test FAILED: {ex.Message}");
            }
            finally
            {
                try { testStream?.Close(); } catch { }
                try { testTcp?.Close(); } catch { }
                try { testUdp?.Close(); } catch { }
                loopbackTestRunning = false;
                if (restoreOfflineWhenDone)
                {
                    pendingTeardownAfterLoopback = true;
                }
            }
        }

        #endregion

        #region Teardown & Math Utilities

        private void StopAllNetworking(bool resetRoleToOffline)
        {
            hostActive = false;
            clientActive = false;
            studentTcpConnected = false;

            if (tcpListener != null)
            {
                try { tcpListener.Stop(); } catch { }
                tcpListener = null;
            }
            if (hostUdpSocket != null)
            {
                try { hostUdpSocket.Close(); } catch { }
                hostUdpSocket = null;
            }
            if (discoveryBroadcaster != null)
            {
                try { discoveryBroadcaster.Close(); } catch { }
                discoveryBroadcaster = null;
            }

            lock (peersLock)
            {
                for (int i = 0; i < connectedPeers.Count; i++)
                {
                    connectedPeers[i].Close();
                }
                connectedPeers.Clear();
            }

            CloseStudentTcpOnly();

            if (studentUdpSocket != null)
            {
                try { studentUdpSocket.Close(); } catch { }
                studentUdpSocket = null;
            }
            if (discoveryListener != null)
            {
                try { discoveryListener.Close(); } catch { }
                discoveryListener = null;
            }

            JoinAndClearThread(ref tcpAcceptThread);
            JoinAndClearThread(ref hostUdpThread);
            JoinAndClearThread(ref studentUdpReadThread);
            JoinAndClearThread(ref discoveryListenThread);

            StopCloudClassroomInternal();

            connectedStudentsCount = 0;
            isConnected = false;
            if (resetRoleToOffline)
            {
                desiredRole = SyncRole.Offline;
                currentRole = SyncRole.Offline;
                connectedHostIp = string.Empty;
                pinnedHostIp = string.Empty;
                activeRoomCode = string.Empty;
                activeRelayUrl = string.Empty;
            }
        }

        #region Cloud WebSocket Classroom Transport & Canonical Transforms

        private async Task RunCloudClassroomSessionAsync(Uri wsUri, string roomCode, bool isTeacher, CancellationToken ct)
        {
            int attempt = 0;
            while (wsActive && !ct.IsCancellationRequested)
            {
                ClientWebSocket ws = new ClientWebSocket();
                webSocket = ws;

                try
                {
                    ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                }
                catch { }

                try
                {
                    if (attempt == 0)
                    {
                        logQueue.Enqueue($"[HoloMed Classroom] Connecting to Cloud Relay ({wsUri.Host})...");
                    }
                    else
                    {
                        logQueue.Enqueue($"[HoloMed Classroom] Reconnecting to Cloud Relay (attempt {attempt + 1})...");
                    }

                    await ws.ConnectAsync(wsUri, ct);
                    wsConnected = true;
                    attempt = 0;
                    logQueue.Enqueue($"[HoloMed Classroom] Connected to {wsUri.Host} | Room: {roomCode}");

                    EnqueueCloudMessage(new CloudJoinOutbound
                    {
                        type = "JOIN_ROOM",
                        room = roomCode,
                        role = isTeacher ? "teacher" : "student",
                        name = string.IsNullOrWhiteSpace(localClientName) ? "Unity Studio" : localClientName,
                        clientType = "unity"
                    });

                    Task sendTask = WsSendLoopAsync(ws, ct);
                    Task recvTask = WsReceiveLoopAsync(ws, ct);
                    await Task.WhenAll(sendTask, recvTask);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logQueue.Enqueue($"[HoloMed Classroom] Cloud Relay notice: {ex.Message}");
                }
                finally
                {
                    wsConnected = false;
                    try { ws.Dispose(); } catch { }
                    if (ReferenceEquals(webSocket, ws)) webSocket = null;
                }

                if (!wsActive || ct.IsCancellationRequested) break;

                attempt++;
                int backoffMs = Math.Min(8000, (int)(1500 * Math.Pow(1.45, Math.Min(attempt - 1, 5))));
                try
                {
                    await Task.Delay(backoffMs, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task WsSendLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open && wsActive)
            {
                try
                {
                    await wsSendSignal.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                while (wsOutboundQueue.TryDequeue(out string json))
                {
                    if (ct.IsCancellationRequested || ws.State != WebSocketState.Open) break;
                    byte[] payload = Encoding.UTF8.GetBytes(json);
                    if (payload.Length > MaxCloudPacketBytes) continue;

                    await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, endOfMessage: true, ct);
                    Interlocked.Increment(ref totalPacketsSent);
                }
            }
        }

        private async Task WsReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            byte[] chunkBuf = new byte[4096];
            using (MemoryStream ms = new MemoryStream(4096))
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open && wsActive)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(new ArraySegment<byte>(chunkBuf), ct);
                        if (res.MessageType == WebSocketMessageType.Close)
                        {
                            return;
                        }
                        if (ms.Length + res.Count > MaxCloudPacketBytes)
                        {
                            try
                            {
                                await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Exceeds 16KB cap", CancellationToken.None);
                            }
                            catch { }
                            EnqueueThrottledSecurityLog($"[HoloMed Classroom] Security Block: Dropped frame exceeding {MaxCloudPacketBytes} bytes.");
                            return;
                        }
                        ms.Write(chunkBuf, 0, res.Count);
                    }
                    while (!res.EndOfMessage);

                    if (res.MessageType != WebSocketMessageType.Text || ms.Length == 0) continue;

                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    if (wsIncomingQueue.Count < 512)
                    {
                        wsIncomingQueue.Enqueue(json);
                    }
                }
            }
        }

        private void EnqueueCloudMessage(object dto)
        {
            if (!wsActive || dto == null) return;
            string json = JsonUtility.ToJson(dto);
            if (Encoding.UTF8.GetByteCount(json) > MaxCloudPacketBytes) return;

            if (wsOutboundQueue.Count >= 256)
            {
                wsOutboundQueue.TryDequeue(out _);
            }
            wsOutboundQueue.Enqueue(json);
            try { wsSendSignal.Release(); } catch { }
        }

        private void StopCloudClassroomInternal()
        {
            wsActive = false;
            wsConnected = false;
            wsIsPresenter = false;
            hasCloudRemoteTransform = false;
            classroomParticipantCount = 0;

            CancellationTokenSource cts = wsCts;
            wsCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }

            ClientWebSocket ws = webSocket;
            webSocket = null;
            if (ws != null)
            {
                try { ws.Abort(); } catch { }
                try { ws.Dispose(); } catch { }
            }
        }

        private void UpdateClassroom()
        {
            isConnected = wsConnected;

            if (wsConnected && wsIsPresenter)
            {
                PollVitalsAndPathologyChanges();

                bool laserTransition = SampleDoctorLaserPointer(out bool laserActive, out bool laserSwiping, out Vector3 laserLocalInOrgan);
                if (Time.unscaledTime >= nextCloudTransformSendTime)
                {
                    nextCloudTransformSendTime = Time.unscaledTime + (1f / Mathf.Clamp(sendRateHz, 10f, 30f));
                    Transform tr = targetOrgan != null ? targetOrgan : transform;
                    Quaternion q = Quaternion.Normalize(tr.localRotation);
                    float avgScale = Mathf.Clamp((tr.localScale.x + tr.localScale.y + tr.localScale.z) / 3f, 0.25f, 4.0f);

                    EnqueueCloudMessage(new CloudTransformOutbound
                    {
                        type = "HEART_TRANSFORM",
                        rotation = new[] { q.x, -q.y, -q.z, q.w },
                        zoom = avgScale,
                        position = new[] { -(tr.localPosition.x - baseHeartRestLocalPos.x), tr.localPosition.y - baseHeartRestLocalPos.y, tr.localPosition.z - baseHeartRestLocalPos.z }
                    });

                    if (laserActive)
                    {
                        Vector3 worldLaser = tr.TransformPoint(laserLocalInOrgan);
                        EnqueueCloudMessage(new CloudLaserOutbound
                        {
                            type = "LASER_POINT",
                            active = true,
                            swiping = laserSwiping,
                            point = ToCanonicalPointArray(worldLaser)
                        });
                    }
                }
                else if (laserTransition)
                {
                    Transform tr = targetOrgan != null ? targetOrgan : transform;
                    Vector3 worldLaser = laserActive ? tr.TransformPoint(laserLocalInOrgan) : Vector3.zero;
                    EnqueueCloudMessage(new CloudLaserOutbound
                    {
                        type = "LASER_POINT",
                        active = laserActive,
                        swiping = laserSwiping,
                        point = laserActive ? ToCanonicalPointArray(worldLaser) : new[] { 0f, 0f, 0f }
                    });
                }
            }
            else if (wsConnected && !wsIsPresenter)
            {
                float dt = Time.deltaTime;
                float safeDt = (IsFinite(dt) && dt > 0f) ? Mathf.Min(dt, 0.1f) : 0f;
                float alpha = safeDt > 0f ? (1f - Mathf.Exp(-Mathf.Max(1f, studentLerpLambda) * safeDt)) : 0f;

                if (hasCloudRemoteTransform && targetOrgan != null && safeDt > 0f)
                {
                    targetOrgan.localRotation = Quaternion.Normalize(Quaternion.Slerp(targetOrgan.localRotation, cloudTargetHeartRot, alpha));
                    targetOrgan.localScale = Vector3.Lerp(targetOrgan.localScale, Vector3.one * cloudTargetHeartZoom, alpha);
                    targetOrgan.localPosition = Vector3.Lerp(targetOrgan.localPosition, baseHeartRestLocalPos + cloudTargetHeartPos, alpha);
                    modelRotator?.SyncTargetToTransform();
                }

                UpdateRemoteLaserDotVisual(safeDt);
            }
        }

        private void DrainIncomingWsMessages()
        {
            int maxPerFrame = 64;
            while (maxPerFrame-- > 0 && wsIncomingQueue.TryDequeue(out string json))
            {
                if (string.IsNullOrEmpty(json) || Encoding.UTF8.GetByteCount(json) > MaxCloudPacketBytes) continue;

                CloudInboundMsg msg;
                try
                {
                    msg = JsonUtility.FromJson<CloudInboundMsg>(json);
                }
                catch
                {
                    continue;
                }

                if (msg == null || string.IsNullOrEmpty(msg.type)) continue;
                totalPacketsReceived++;
                HandleCloudInboundMessage(msg);
            }
        }

        private void HandleCloudInboundMessage(CloudInboundMsg msg)
        {
            string msgType = msg.type.ToUpperInvariant();
            switch (msgType)
            {
                case "ERROR":
                    Debug.LogWarning($"[HoloMed Classroom] Relay error ({msg.code}): {msg.message}");
                    break;

                case "ROOM_STATE":
                    activeRoomCode = string.IsNullOrEmpty(msg.room) ? activeRoomCode : msg.room;
                    wsClientId = msg.clientId ?? string.Empty;
                    wsRoleLabel = msg.role ?? wsRoleLabel;
                    wsParticipantLabel = msg.label ?? wsRoleLabel;
                    wsPresenterId = msg.presenterId ?? string.Empty;
                    wsIsPresenter = !string.IsNullOrEmpty(wsClientId) &&
                                    (string.Equals(wsPresenterId, wsClientId, StringComparison.Ordinal) ||
                                     string.Equals(wsRoleLabel, "Teacher", StringComparison.OrdinalIgnoreCase));
                    classroomParticipantCount = msg.participants != null ? msg.participants.Length : 1;

                    if (msg.state != null)
                    {
                        ApplyCloudSnapshot(msg.state);
                    }
                    Debug.Log($"<color=#00FFB4>[HoloMed Classroom]</color> Joined Room <b>{activeRoomCode}</b> as {wsParticipantLabel} (Presenter={wsIsPresenter})");
                    break;

                case "PARTICIPANTS_UPDATED":
                case "SCALPEL_PASSED":
                    wsPresenterId = msg.presenterId ?? wsPresenterId;
                    wsIsPresenter = !string.IsNullOrEmpty(wsClientId) &&
                                    (string.Equals(wsPresenterId, wsClientId, StringComparison.Ordinal) ||
                                     string.Equals(wsRoleLabel, "Teacher", StringComparison.OrdinalIgnoreCase));
                    if (msg.participants != null) classroomParticipantCount = msg.participants.Length;
                    break;

                case "SLICE_PLANE":
                    if (IsFiniteArray3(msg.point) && IsFiniteArray3(msg.normal))
                    {
                        Vector3 wp = FromCanonicalPointArray(msg.point);
                        Vector3 wn = FromCanonicalNormalArray(msg.normal);
                        if (wn.sqrMagnitude > 1e-8f)
                        {
                            meshKnifeSlicer?.ApplyRemoteSliceWorldPlane(wp, wn, immediateSeparation: false);
                        }
                    }
                    break;

                case "RESET_HEART":
                    meshKnifeSlicer?.ApplyRemoteResetHeart(immediate: false);
                    HideRemoteLaserDot();
                    break;

                case "HEART_TRANSFORM":
                    if (IsFiniteQuatArray(msg.rotation))
                    {
                        cloudTargetHeartRot = FromCanonicalQuaternionArray(msg.rotation);
                        hasCloudRemoteTransform = true;
                    }
                    if (IsFinite(msg.zoom) && msg.zoom > 0f)
                    {
                        cloudTargetHeartZoom = Mathf.Clamp(msg.zoom, 0.25f, 4.0f);
                        hasCloudRemoteTransform = true;
                    }
                    if (IsFiniteArray3(msg.position))
                    {
                        cloudTargetHeartPos = new Vector3(-msg.position[0], msg.position[1], msg.position[2]);
                        hasCloudRemoteTransform = true;
                    }
                    break;

                case "LASER_POINT":
                    if (!msg.active || !IsFiniteArray3(msg.point))
                    {
                        remoteLaserVisible = false;
                    }
                    else
                    {
                        Transform root = targetOrgan != null ? targetOrgan : transform;
                        Vector3 wp = FromCanonicalPointArray(msg.point);
                        remoteLaserTargetLocal = root.InverseTransformPoint(wp);
                        remoteLaserSwiping = msg.swiping;
                        remoteLaserVisible = true;
                        lastRemoteLaserPacketTime = Time.unscaledTime;
                        EnsureRemoteLaserDot();
                        if (remoteLaserDotObj != null && !remoteLaserDotObj.activeSelf)
                        {
                            remoteLaserDotObj.transform.localPosition = remoteLaserTargetLocal;
                            remoteLaserDotObj.SetActive(true);
                        }
                    }
                    break;

                case "VITALS_SYNC":
                    ApplyIncomingVitals(new WirePacket
                    {
                        bpm = msg.bpm,
                        k = msg.k,
                        ph = msg.ph,
                        po2 = msg.po2,
                        hb = msg.hb
                    });
                    break;
            }
        }

        private void ApplyCloudSnapshot(CloudRoomSnapshot snap)
        {
            meshKnifeSlicer?.ApplyRemoteResetHeart(immediate: true);

            if (IsFiniteQuatArray(snap.heartRotation))
            {
                cloudTargetHeartRot = FromCanonicalQuaternionArray(snap.heartRotation);
                if (targetOrgan != null) targetOrgan.localRotation = cloudTargetHeartRot;
                hasCloudRemoteTransform = true;
            }
            if (IsFinite(snap.heartZoom) && snap.heartZoom > 0f)
            {
                cloudTargetHeartZoom = Mathf.Clamp(snap.heartZoom, 0.25f, 4.0f);
                if (targetOrgan != null) targetOrgan.localScale = Vector3.one * cloudTargetHeartZoom;
                hasCloudRemoteTransform = true;
            }
            if (IsFiniteArray3(snap.heartPosition))
            {
                cloudTargetHeartPos = new Vector3(-snap.heartPosition[0], snap.heartPosition[1], snap.heartPosition[2]);
                if (targetOrgan != null) targetOrgan.localPosition = baseHeartRestLocalPos + cloudTargetHeartPos;
            }
            modelRotator?.SyncTargetToTransform();

            if (snap.sliceHistory != null && meshKnifeSlicer != null)
            {
                for (int i = 0; i < snap.sliceHistory.Length; i++)
                {
                    CloudSliceRecord rec = snap.sliceHistory[i];
                    if (rec == null || !IsFiniteArray3(rec.point) || !IsFiniteArray3(rec.normal)) continue;
                    Vector3 wp = FromCanonicalPointArray(rec.point);
                    Vector3 wn = FromCanonicalNormalArray(rec.normal);
                    if (wn.sqrMagnitude > 1e-8f)
                    {
                        meshKnifeSlicer.ApplyRemoteSliceWorldPlane(wp, wn, immediateSeparation: true);
                    }
                }
            }

            if (IsFinite(snap.bpm) && snap.bpm > 0f)
            {
                ApplyIncomingVitals(new WirePacket
                {
                    bpm = snap.bpm,
                    k = snap.potassium,
                    ph = snap.ph,
                    po2 = snap.po2,
                    hb = snap.hb
                });
            }
        }

        private CloudVitalsOutbound BuildCloudVitalsOutbound()
        {
            return new CloudVitalsOutbound
            {
                type = "VITALS_SYNC",
                bpm = bioPhysicsKernel != null ? bioPhysicsKernel.TargetHeartRateBPM : 72f,
                k = bioPhysicsKernel != null ? bioPhysicsKernel.PotassiumOutMm : 4.0f,
                ph = bioPhysicsKernel != null ? bioPhysicsKernel.ArterialPH : 7.40f,
                po2 = bioPhysicsKernel != null ? bioPhysicsKernel.ArterialPO2MmHg : 95.0f,
                hb = bioPhysicsKernel != null ? bioPhysicsKernel.HemoglobinGPerDl : 14.5f
            };
        }

        private Vector3 ComputeHeartRestCenterLocal()
        {
            Transform root = targetOrgan != null ? targetOrgan : transform;
            Transform child = root.Find("Human Heart");
            if (child != null && child.TryGetComponent<MeshFilter>(out MeshFilter mf) && mf != null && mf.sharedMesh != null)
            {
                Vector3 meshCenter = mf.sharedMesh.bounds.center;
                Vector3 worldCenter = child.TransformPoint(meshCenter);
                return root.InverseTransformPoint(worldCenter);
            }
            return new Vector3(0f, 0.49f, 0f);
        }

        private float[] ToCanonicalPointArray(Vector3 worldPoint)
        {
            Transform root = targetOrgan != null ? targetOrgan : transform;
            Vector3 localInHeart = root.InverseTransformPoint(worldPoint) - heartRestCenterLocal;
            return new[] { -localInHeart.x, localInHeart.y, localInHeart.z };
        }

        private float[] ToCanonicalNormalArray(Vector3 worldNormal)
        {
            Transform root = targetOrgan != null ? targetOrgan : transform;
            Vector3 localNormal = root.localToWorldMatrix.transpose.MultiplyVector(worldNormal.normalized).normalized;
            if (localNormal.sqrMagnitude < 1e-8f) localNormal = root.InverseTransformDirection(worldNormal).normalized;
            Vector3 rh = new Vector3(-localNormal.x, localNormal.y, localNormal.z).normalized;
            return new[] { rh.x, rh.y, rh.z };
        }

        private Vector3 FromCanonicalPointArray(float[] arr)
        {
            Transform root = targetOrgan != null ? targetOrgan : transform;
            Vector3 localPt = new Vector3(-arr[0], arr[1], arr[2]) + heartRestCenterLocal;
            return root.TransformPoint(localPt);
        }

        private Vector3 FromCanonicalNormalArray(float[] arr)
        {
            Transform root = targetOrgan != null ? targetOrgan : transform;
            Vector3 localNorm = new Vector3(-arr[0], arr[1], arr[2]).normalized;
            if (localNorm.sqrMagnitude < 1e-8f) return Vector3.up;
            Vector3 worldNorm = root.worldToLocalMatrix.transpose.MultiplyVector(localNorm).normalized;
            return worldNorm.sqrMagnitude > 1e-8f ? worldNorm : root.TransformDirection(localNorm).normalized;
        }

        private static Quaternion FromCanonicalQuaternionArray(float[] arr)
        {
            Quaternion q = new Quaternion(arr[0], -arr[1], -arr[2], arr[3]);
            return IsFinite(q) ? Quaternion.Normalize(q) : Quaternion.identity;
        }

        private static bool IsFiniteArray3(float[] arr)
        {
            return arr != null && arr.Length == 3 && IsFinite(arr[0]) && IsFinite(arr[1]) && IsFinite(arr[2]);
        }

        private static bool IsFiniteQuatArray(float[] arr)
        {
            if (arr == null || arr.Length != 4) return false;
            if (!IsFinite(arr[0]) || !IsFinite(arr[1]) || !IsFinite(arr[2]) || !IsFinite(arr[3])) return false;
            float sq = arr[0] * arr[0] + arr[1] * arr[1] + arr[2] * arr[2] + arr[3] * arr[3];
            return IsFinite(sq) && sq > 1e-8f;
        }

        private static string ReadDotEnvValue(string key)
        {
            try
            {
                string dir = Directory.GetCurrentDirectory();
                for (int depth = 0; depth < 4 && !string.IsNullOrEmpty(dir); depth++)
                {
                    string envPath = Path.Combine(dir, ".env");
                    if (File.Exists(envPath))
                    {
                        string[] lines = File.ReadAllLines(envPath);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            string line = lines[i].Trim();
                            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                            int eq = line.IndexOf('=');
                            if (eq <= 0) continue;
                            string k = line.Substring(0, eq).Trim();
                            if (string.Equals(k, key, StringComparison.Ordinal))
                            {
                                return line.Substring(eq + 1).Trim().Trim('"', '\'');
                            }
                        }
                    }
                    DirectoryInfo parent = Directory.GetParent(dir);
                    dir = parent != null ? parent.FullName : null;
                }
            }
            catch { }
            return string.Empty;
        }

        private static string ResolvePrimaryLanIPv4()
        {
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IsPrivateOrLoopbackAddress(ua.Address) && !IPAddress.IsLoopback(ua.Address))
                        {
                            return ua.Address.ToString();
                        }
                    }
                }
            }
            catch { }
            return string.Empty;
        }

        #endregion

        private static void JoinAndClearThread(ref Thread thread)
        {
            if (thread == null) return;
            try
            {
                if (thread.IsAlive && thread != Thread.CurrentThread)
                {
                    thread.Join(25);
                }
            }
            catch { }
            thread = null;
        }

        private void CloseStudentTcpOnly()
        {
            studentTcpConnected = false;
            if (studentTcpStream != null)
            {
                try { studentTcpStream.Close(); } catch { }
                studentTcpStream = null;
            }
            if (studentTcpClient != null)
            {
                try { studentTcpClient.Close(); } catch { }
                studentTcpClient = null;
            }
            JoinAndClearThread(ref studentTcpReadThread);
        }

        private void ResetStudentInterpolationState()
        {
            hasRemoteHeartTarget = false;
            remotePieceTargets.Clear();
        }

        private void EnsureRemotePieceTargetCapacity(int count)
        {
            while (remotePieceTargets.Count < count)
            {
                remotePieceTargets.Add(default);
            }
        }

        private static Bounds ComputeHeartWorldBounds(Transform heartRoot)
        {
            Renderer[] renderers = heartRoot.GetComponentsInChildren<Renderer>(false);
            Bounds combined = default;
            bool hasBounds = false;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || !r.enabled) continue;
                if (!hasBounds)
                {
                    combined = r.bounds;
                    hasBounds = true;
                }
                else
                {
                    combined.Encapsulate(r.bounds);
                }
            }
            return hasBounds ? combined : new Bounds(heartRoot.position, Vector3.one * 0.6f);
        }

        private static bool IsAltHeld()
        {
            Keyboard kb = Keyboard.current;
            if (kb != null) return kb[Key.LeftAlt].isPressed || kb[Key.RightAlt].isPressed;
            try { return Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt); }
            catch { return false; }
        }

        private static bool IsMouseLeftHeld()
        {
            Mouse mouse = Mouse.current;
            if (mouse != null) return mouse.leftButton.isPressed;
            try { return Input.GetMouseButton(0); }
            catch { return false; }
        }

        private static Vector2 GetMouseScreenPosition()
        {
            Mouse mouse = Mouse.current;
            if (mouse != null) return mouse.position.ReadValue();
            try { return Input.mousePosition; }
            catch { return Vector2.zero; }
        }

        private static bool IsFinite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        private static bool IsFinite(Vector3 v) => IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z);

        private static bool IsFinite(Quaternion q) =>
            IsFinite(q.x) && IsFinite(q.y) && IsFinite(q.z) && IsFinite(q.w) &&
            (q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w) > 1e-8f;

        private static Quaternion NormalizeSafe(Quaternion q)
        {
            return IsFinite(q) ? Quaternion.Normalize(q) : Quaternion.identity;
        }

        private static Vector3 ClampPositiveScale(Vector3 s, float minVal, float maxVal)
        {
            return new Vector3(
                Mathf.Clamp(s.x, minVal, maxVal),
                Mathf.Clamp(s.y, minVal, maxVal),
                Mathf.Clamp(s.z, minVal, maxVal));
        }

        private static string SanitizeToken(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            string cleaned = value.Replace("|", "_").Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();
            return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
        }

        #endregion
    }
}
