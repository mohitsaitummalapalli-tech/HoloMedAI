using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

namespace HoloMedAI.Core
{
    /// <summary>
    /// HoloMed AI - In-App UI Controls for Live Webcam Feed & Voice Assistant
    /// File: Assets/Scripts/HoloMedInAppControls.cs
    ///
    /// Allows users to:
    /// 1. Open/close a live webcam preview directly inside a Unity UI RawImage using WebCamTexture,
    ///    with aspect-ratio fitting, mirroring, orientation correction, and strict lock release on disable/quit.
    /// 2. Toggle the Voice Assistant process / UDP listener directly from Unity UI Buttons, updating optional
    ///    TMP_Text and Button labels.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Core/HoloMed In-App Controls")]
    public class HoloMedInAppControls : MonoBehaviour
    {
        [Header("Camera Preview (WebCamTexture -> RawImage)")]
        [Tooltip("Target UI RawImage where the live WebCamTexture preview is rendered.")]
        [SerializeField] private RawImage cameraPreviewImage;

        [Tooltip("Optional container GameObject shown/hidden alongside the camera state.")]
        [SerializeField] private GameObject cameraPreviewContainer = null;

        [Tooltip("Optional AspectRatioFitter used to preserve webcam proportions (auto-detected on cameraPreviewImage if null).")]
        [SerializeField] private AspectRatioFitter cameraAspectFitter;

        [Tooltip("Preferred webcam device index when no specific device name is provided.")]
        [SerializeField] private int cameraDeviceIndex = 0;

        [Tooltip("Optional exact webcam device name override.")]
        [SerializeField] private string requestedCameraName = "";

        [SerializeField] private int requestedWidth = 1280;
        [SerializeField] private int requestedHeight = 720;
        [SerializeField] private int requestedFPS = 30;

        [Tooltip("Mirror webcam preview horizontally for natural selfie/mirror feedback.")]
        [SerializeField] private bool mirrorCameraPreview = true;

        [Tooltip("Preserve camera aspect ratio using AspectRatioFitter or centered RawImage UV cropping.")]
        [SerializeField] private bool preserveAspectRatio = true;

        [Tooltip("Hide or disable the camera preview image when stopped.")]
        [SerializeField] private bool hidePreviewWhenStopped = true;

        [Header("Voice Assistant Integration")]
        [Tooltip("Optional HoloMedProcessController to share Voice process lifecycle (auto-detected if null).")]
        [SerializeField] private HoloMedProcessController processController;

        [Tooltip("Optional Unity VoiceCommandReceiver UDP listener on port 5053 (auto-detected if null).")]
        [SerializeField] private VoiceCommandReceiver voiceCommandReceiver;

        [Tooltip("Launch the external Python Voice Assistant process when no HoloMedProcessController handles it.")]
        [SerializeField] private bool launchVoiceProcess = true;

        [SerializeField] private string pythonExecutablePath = "python";
        [SerializeField] private string workingDirectory = "";
        [SerializeField] private string voiceAssistantScriptArgs = "main.py --mode voice --port 5053";

        [Tooltip("Show the Python Voice Assistant console window during execution.")]
        [SerializeField] private bool showVoiceConsoleWindow = false;

        [Header("Optional UI Button & TMP Status References")]
        [SerializeField] private Button cameraToggleButton = null;
        [SerializeField] private TMP_Text cameraButtonLabel = null;
        [SerializeField] private TMP_Text cameraStatusLabel = null;

        [SerializeField] private Button voiceToggleButton = null;
        [SerializeField] private TMP_Text voiceButtonLabel = null;
        [SerializeField] private TMP_Text voiceStatusLabel = null;

        [Header("UI Formatting & Behavior")]
        [SerializeField] private Color activeStatusColor = new Color(0.0f, 1.0f, 0.7f, 1.0f);
        [SerializeField] private Color inactiveStatusColor = new Color(1.0f, 0.35f, 0.45f, 1.0f);
        [SerializeField] private string voiceActiveStatusText = "Listening...";
        [SerializeField] private string voiceInactiveStatusText = "Standby (Click Voice)";
        [SerializeField] private bool autoBindButtonsIfEmpty = true;

        public event Action<bool> OnCameraStateChanged;
        public event Action<bool> OnVoiceAssistantStateChanged;

        private WebCamTexture webCamTexture;
        private Coroutine cameraAuthCoroutine;
        private bool isCameraActive;
        private string activeCameraDeviceName = string.Empty;

        private bool hasCachedPreviewDefaults;
        private Texture defaultPreviewTexture;
        private Color defaultPreviewColor = Color.white;
        private Rect defaultPreviewUvRect = new Rect(0f, 0f, 1f, 1f);
        private Vector3 defaultPreviewLocalEulerAngles = Vector3.zero;
        private bool defaultPreviewEnabled = true;

        private Process standaloneVoiceProcess;
        private bool voiceListenerOnlyActive;
        private bool lastKnownVoiceActive;
        private bool subscribedToProcessController;
        private bool boundCameraButtonRuntime;
        private bool boundVoiceButtonRuntime;

        private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();

        public RawImage CameraPreviewImage
        {
            get => cameraPreviewImage;
            set
            {
                if (cameraPreviewImage != value)
                {
                    ReleaseCameraResources();
                    hasCachedPreviewDefaults = false;
                    cameraPreviewImage = value;
                    CachePreviewDefaults();
                }
            }
        }

        public bool IsCameraActive => isCameraActive && webCamTexture != null && webCamTexture.isPlaying;

        public bool IsVoiceAssistantActive
        {
            get
            {
                if (launchVoiceProcess)
                {
                    if (processController != null)
                    {
                        return processController.IsVoiceSystemRunning;
                    }
                    return HoloMedProcessController.IsProcessRunning(standaloneVoiceProcess);
                }

                return voiceListenerOnlyActive && (voiceCommandReceiver == null || voiceCommandReceiver.enabled);
            }
        }

        public WebCamTexture ActiveWebCamTexture => webCamTexture;

        private void Awake()
        {
            ResolveReferences();
            CachePreviewDefaults();
            BindOptionalButtonListeners();
        }

        private void OnEnable()
        {
            ResolveReferences();
            BindOptionalButtonListeners();
            SubscribeToProcessController(true);
            RefreshVoiceState(forceUiUpdate: true);
            UpdateCameraUI(IsCameraActive);
        }

        private void Start()
        {
            if (hidePreviewWhenStopped && !IsCameraActive)
            {
                SetPreviewVisualActive(false);
            }
            UpdateAllUILabels();
        }

        private void Update()
        {
            while (mainThreadQueue.TryDequeue(out Action action))
            {
                try
                {
                    action?.Invoke();
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[HoloMedInAppControls] Main thread callback error: {ex.Message}");
                }
            }

            if (isCameraActive)
            {
                if (webCamTexture == null)
                {
                    SetCameraActive(false);
                }
                else
                {
                    ApplyCameraAspectAndMirroring();
                }
            }

            RefreshVoiceState(forceUiUpdate: false);
        }

        private void OnDisable()
        {
            SubscribeToProcessController(false);
            UnbindOptionalButtonListeners();
            ReleaseCameraResources();
            StopVoiceAssistantInternal(updateUi: false);
        }

        private void OnDestroy()
        {
            SubscribeToProcessController(false);
            UnbindOptionalButtonListeners();
            ReleaseCameraResources();
            StopVoiceAssistantInternal(updateUi: false);
        }

        private void OnApplicationQuit()
        {
            ReleaseCameraResources();
            StopVoiceAssistantInternal(updateUi: false);
        }

        /// <summary>
        /// Toggles the live webcam preview inside cameraPreviewImage.
        /// </summary>
        public void ToggleCameraPreview()
        {
            SetCameraActive(!IsCameraActive);
        }

        /// <summary>
        /// Explicitly starts or stops the WebCamTexture preview and releases camera hardware when false.
        /// </summary>
        public void SetCameraActive(bool active)
        {
            if (active)
            {
                StartCameraPreview();
            }
            else
            {
                StopCameraPreview();
            }
        }

        /// <summary>
        /// Toggles the Voice Assistant process / UDP listener on or off.
        /// </summary>
        public void ToggleVoiceAssistant()
        {
            SetVoiceAssistantActive(!IsVoiceAssistantActive);
        }

        /// <summary>
        /// Explicitly starts or stops the Voice Assistant process or listener.
        /// </summary>
        public void SetVoiceAssistantActive(bool active)
        {
            ResolveReferences();

            if (active)
            {
                if (IsVoiceAssistantActive)
                {
                    RefreshVoiceState(forceUiUpdate: true);
                    return;
                }

                if (voiceCommandReceiver != null && !voiceCommandReceiver.enabled)
                {
                    voiceCommandReceiver.enabled = true;
                }

                if (launchVoiceProcess)
                {
                    if (processController != null)
                    {
                        processController.StartVoiceSystem();
                    }
                    else
                    {
                        HoloMedProcessController.CleanupExitedHandle(ref standaloneVoiceProcess);
                        standaloneVoiceProcess = HoloMedProcessController.LaunchPythonProcess(
                            label: "Voice Assistant",
                            configuredPythonPath: pythonExecutablePath,
                            configuredWorkingDirectory: workingDirectory,
                            scriptArgs: voiceAssistantScriptArgs,
                            showConsole: showVoiceConsoleWindow,
                            uiQueue: mainThreadQueue,
                            onExitedCallback: () => mainThreadQueue.Enqueue(() =>
                            {
                                HoloMedProcessController.CleanupExitedHandle(ref standaloneVoiceProcess);
                                RefreshVoiceState(forceUiUpdate: true);
                            })
                        );
                    }
                }
                else
                {
                    voiceListenerOnlyActive = true;
                }
            }
            else
            {
                StopVoiceAssistantInternal(updateUi: false);
            }

            RefreshVoiceState(forceUiUpdate: true);
        }

        private void StartCameraPreview()
        {
            if (IsCameraActive)
            {
                UpdateCameraUI(true);
                return;
            }

            if (cameraPreviewImage == null)
            {
                cameraPreviewImage = GetComponentInChildren<RawImage>(true);
            }

            if (cameraPreviewImage == null)
            {
                Debug.LogWarning("[HoloMedInAppControls] Cannot start webcam preview: cameraPreviewImage (RawImage) is not assigned.");
                isCameraActive = false;
                UpdateCameraUI(false, "NO PREVIEW UI");
                OnCameraStateChanged?.Invoke(false);
                return;
            }

            CachePreviewDefaults();

            if (cameraAuthCoroutine != null)
            {
                StopCoroutine(cameraAuthCoroutine);
                cameraAuthCoroutine = null;
            }

            if (!Application.HasUserAuthorization(UserAuthorization.WebCam))
            {
                cameraAuthCoroutine = StartCoroutine(RequestCameraPermissionAndStart());
                return;
            }

            BeginWebCamPlayback();
        }

        private IEnumerator RequestCameraPermissionAndStart()
        {
            UpdateCameraUI(false, "REQUESTING ACCESS");
            yield return Application.RequestUserAuthorization(UserAuthorization.WebCam);
            cameraAuthCoroutine = null;

            if (!Application.HasUserAuthorization(UserAuthorization.WebCam))
            {
                Debug.LogWarning("[HoloMedInAppControls] Webcam permission denied by user.");
                isCameraActive = false;
                UpdateCameraUI(false, "PERMISSION DENIED");
                OnCameraStateChanged?.Invoke(false);
                yield break;
            }

            BeginWebCamPlayback();
        }

        private void BeginWebCamPlayback()
        {
            WebCamDevice[] devices = WebCamTexture.devices;
            if (devices == null || devices.Length == 0)
            {
                Debug.LogWarning("[HoloMedInAppControls] No webcam devices detected.");
                isCameraActive = false;
                UpdateCameraUI(false, "NO WEBCAM FOUND");
                OnCameraStateChanged?.Invoke(false);
                return;
            }

            WebCamDevice selectedDevice = SelectCameraDevice(devices);
            activeCameraDeviceName = selectedDevice.name;

            ReleaseWebCamTextureOnly();

            try
            {
                int w = Mathf.Max(64, requestedWidth);
                int h = Mathf.Max(64, requestedHeight);
                int fps = Mathf.Max(1, requestedFPS);

                webCamTexture = new WebCamTexture(activeCameraDeviceName, w, h, fps);
                cameraPreviewImage.texture = webCamTexture;
                cameraPreviewImage.color = Color.white;
                SetPreviewVisualActive(true);

                webCamTexture.Play();
                isCameraActive = true;
                ApplyCameraAspectAndMirroring();

                Debug.Log($"<color=#00FFB4>[HoloMedInAppControls]</color> Webcam started: '{activeCameraDeviceName}' ({w}x{h} @ {fps}fps).");
                UpdateCameraUI(true);
                OnCameraStateChanged?.Invoke(true);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[HoloMedInAppControls] Failed to start webcam '{activeCameraDeviceName}': {ex.Message}");
                ReleaseCameraResources();
                UpdateCameraUI(false, "CAMERA ERROR");
                OnCameraStateChanged?.Invoke(false);
            }
        }

        private WebCamDevice SelectCameraDevice(WebCamDevice[] devices)
        {
            if (!string.IsNullOrWhiteSpace(requestedCameraName))
            {
                string trimmedName = requestedCameraName.Trim();
                for (int i = 0; i < devices.Length; i++)
                {
                    if (string.Equals(devices[i].name, trimmedName, StringComparison.OrdinalIgnoreCase) ||
                        devices[i].name.IndexOf(trimmedName, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return devices[i];
                    }
                }
            }

            int clampedIdx = Mathf.Clamp(cameraDeviceIndex, 0, devices.Length - 1);
            return devices[clampedIdx];
        }

        private void StopCameraPreview()
        {
            bool wasActive = isCameraActive || webCamTexture != null;
            ReleaseCameraResources();
            UpdateCameraUI(false);

            if (wasActive)
            {
                Debug.Log("<color=#FFAA00>[HoloMedInAppControls]</color> Webcam stopped and released.");
                OnCameraStateChanged?.Invoke(false);
            }
        }

        private void ReleaseCameraResources()
        {
            if (cameraAuthCoroutine != null)
            {
                StopCoroutine(cameraAuthCoroutine);
                cameraAuthCoroutine = null;
            }

            ReleaseWebCamTextureOnly();
            isCameraActive = false;
            activeCameraDeviceName = string.Empty;

            if (cameraPreviewImage != null)
            {
                if (hasCachedPreviewDefaults)
                {
                    cameraPreviewImage.texture = defaultPreviewTexture;
                    cameraPreviewImage.color = defaultPreviewColor;
                    cameraPreviewImage.uvRect = defaultPreviewUvRect;
                    cameraPreviewImage.rectTransform.localEulerAngles = defaultPreviewLocalEulerAngles;
                }
                else
                {
                    cameraPreviewImage.texture = null;
                    cameraPreviewImage.uvRect = new Rect(0f, 0f, 1f, 1f);
                    cameraPreviewImage.rectTransform.localEulerAngles = Vector3.zero;
                }

                if (hidePreviewWhenStopped)
                {
                    SetPreviewVisualActive(false);
                }
            }
        }

        private void ReleaseWebCamTextureOnly()
        {
            if (webCamTexture == null) return;

            try
            {
                if (webCamTexture.isPlaying)
                {
                    webCamTexture.Stop();
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HoloMedInAppControls] Error stopping WebCamTexture: {ex.Message}");
            }

            if (cameraPreviewImage != null && cameraPreviewImage.texture == webCamTexture)
            {
                cameraPreviewImage.texture = hasCachedPreviewDefaults ? defaultPreviewTexture : null;
            }

            if (Application.isPlaying)
            {
                Destroy(webCamTexture);
            }
            else
            {
                DestroyImmediate(webCamTexture);
            }

            webCamTexture = null;
        }

        private void ApplyCameraAspectAndMirroring()
        {
            if (cameraPreviewImage == null || webCamTexture == null) return;

            int rotAngle = webCamTexture.videoRotationAngle;
            bool flipY = webCamTexture.videoVerticallyMirrored;
            cameraPreviewImage.rectTransform.localEulerAngles = new Vector3(0f, 0f, -rotAngle);

            float uX = mirrorCameraPreview ? 1f : 0f;
            float uW = mirrorCameraPreview ? -1f : 1f;
            float uY = flipY ? 1f : 0f;
            float uH = flipY ? -1f : 1f;

            if (preserveAspectRatio && webCamTexture.width > 16 && webCamTexture.height > 16)
            {
                float videoAspect = (float)webCamTexture.width / webCamTexture.height;

                if (cameraAspectFitter == null)
                {
                    cameraAspectFitter = cameraPreviewImage.GetComponent<AspectRatioFitter>();
                }

                if (cameraAspectFitter != null)
                {
                    cameraAspectFitter.aspectRatio = videoAspect;
                }
                else
                {
                    // Center-crop UVs if no AspectRatioFitter is attached so preview never stretches
                    Rect rect = cameraPreviewImage.rectTransform.rect;
                    if (rect.width > 1f && rect.height > 1f)
                    {
                        float rectAspect = rect.width / rect.height;

                        float spanU = 1f;
                        float spanV = 1f;
                        if (videoAspect > rectAspect)
                        {
                            spanU = Mathf.Clamp01(rectAspect / videoAspect);
                        }
                        else if (rectAspect > videoAspect)
                        {
                            spanV = Mathf.Clamp01(videoAspect / rectAspect);
                        }

                        float uOffset = (1f - spanU) * 0.5f;
                        float vOffset = (1f - spanV) * 0.5f;

                        uX = mirrorCameraPreview ? (1f - uOffset) : uOffset;
                        uW = mirrorCameraPreview ? -spanU : spanU;
                        uY = flipY ? (1f - vOffset) : vOffset;
                        uH = flipY ? -spanV : spanV;
                    }
                }
            }

            cameraPreviewImage.uvRect = new Rect(uX, uY, uW, uH);
        }

        private void CachePreviewDefaults()
        {
            if (hasCachedPreviewDefaults || cameraPreviewImage == null) return;

            defaultPreviewTexture = cameraPreviewImage.texture;
            defaultPreviewColor = cameraPreviewImage.color;
            defaultPreviewUvRect = cameraPreviewImage.uvRect;
            defaultPreviewLocalEulerAngles = cameraPreviewImage.rectTransform.localEulerAngles;
            defaultPreviewEnabled = cameraPreviewImage.enabled;
            hasCachedPreviewDefaults = true;
        }

        private void SetPreviewVisualActive(bool visible)
        {
            if (cameraPreviewContainer != null && !transform.IsChildOf(cameraPreviewContainer.transform))
            {
                cameraPreviewContainer.SetActive(visible);
            }

            if (cameraPreviewImage != null)
            {
                if (visible)
                {
                    if (!cameraPreviewImage.gameObject.activeSelf && !transform.IsChildOf(cameraPreviewImage.transform))
                    {
                        cameraPreviewImage.gameObject.SetActive(true);
                    }
                    cameraPreviewImage.enabled = true;
                }
                else
                {
                    // Avoid deactivating self if HoloMedInAppControls sits on the RawImage GameObject
                    if (cameraPreviewContainer == null && !transform.IsChildOf(cameraPreviewImage.transform))
                    {
                        cameraPreviewImage.gameObject.SetActive(false);
                    }
                    else
                    {
                        cameraPreviewImage.enabled = hasCachedPreviewDefaults ? (defaultPreviewTexture != null && defaultPreviewEnabled) : false;
                    }
                }
            }
        }

        private void StopVoiceAssistantInternal(bool updateUi)
        {
            voiceListenerOnlyActive = false;

            if (processController != null)
            {
                processController.StopVoiceSystem();
            }

            HoloMedProcessController.StopManagedProcess(ref standaloneVoiceProcess, "Voice Assistant");

            if (updateUi)
            {
                RefreshVoiceState(forceUiUpdate: true);
            }
        }

        private void ResolveReferences()
        {
            if (processController == null)
            {
                processController = GetComponent<HoloMedProcessController>() ?? FindAnyObjectByType<HoloMedProcessController>();
            }

            if (voiceCommandReceiver == null)
            {
                voiceCommandReceiver = GetComponent<VoiceCommandReceiver>() ?? FindAnyObjectByType<VoiceCommandReceiver>();
            }

            if (cameraPreviewImage != null && cameraAspectFitter == null)
            {
                cameraAspectFitter = cameraPreviewImage.GetComponent<AspectRatioFitter>();
            }
        }

        private void SubscribeToProcessController(bool subscribe)
        {
            if (processController == null) return;

            if (subscribe && !subscribedToProcessController)
            {
                processController.OnVoiceSystemStateChanged += HandleExternalVoiceStateChanged;
                subscribedToProcessController = true;
            }
            else if (!subscribe && subscribedToProcessController)
            {
                processController.OnVoiceSystemStateChanged -= HandleExternalVoiceStateChanged;
                subscribedToProcessController = false;
            }
        }

        private void HandleExternalVoiceStateChanged(bool running)
        {
            RefreshVoiceState(forceUiUpdate: true);
        }

        private void BindOptionalButtonListeners()
        {
            if (!autoBindButtonsIfEmpty) return;

            if (cameraToggleButton != null && !boundCameraButtonRuntime && cameraToggleButton.onClick.GetPersistentEventCount() == 0)
            {
                cameraToggleButton.onClick.AddListener(ToggleCameraPreview);
                boundCameraButtonRuntime = true;
            }

            if (voiceToggleButton != null && !boundVoiceButtonRuntime && voiceToggleButton.onClick.GetPersistentEventCount() == 0)
            {
                voiceToggleButton.onClick.AddListener(ToggleVoiceAssistant);
                boundVoiceButtonRuntime = true;
            }
        }

        private void UnbindOptionalButtonListeners()
        {
            if (cameraToggleButton != null && boundCameraButtonRuntime)
            {
                cameraToggleButton.onClick.RemoveListener(ToggleCameraPreview);
                boundCameraButtonRuntime = false;
            }

            if (voiceToggleButton != null && boundVoiceButtonRuntime)
            {
                voiceToggleButton.onClick.RemoveListener(ToggleVoiceAssistant);
                boundVoiceButtonRuntime = false;
            }
        }

        private void RefreshVoiceState(bool forceUiUpdate)
        {
            if (standaloneVoiceProcess != null && !HoloMedProcessController.IsProcessRunning(standaloneVoiceProcess))
            {
                HoloMedProcessController.CleanupExitedHandle(ref standaloneVoiceProcess);
            }

            bool voiceActive = IsVoiceAssistantActive;
            bool changed = voiceActive != lastKnownVoiceActive;

            if (changed)
            {
                lastKnownVoiceActive = voiceActive;
                OnVoiceAssistantStateChanged?.Invoke(voiceActive);
            }

            if (forceUiUpdate || changed)
            {
                UpdateVoiceUI(voiceActive);
            }
        }

        private void UpdateAllUILabels()
        {
            UpdateCameraUI(IsCameraActive);
            UpdateVoiceUI(IsVoiceAssistantActive);
        }

        private void UpdateCameraUI(bool active, string customStatus = null)
        {
            if (cameraStatusLabel != null)
            {
                string stateText = !string.IsNullOrEmpty(customStatus) ? customStatus : (active ? "ACTIVE" : "OFF");
                cameraStatusLabel.text = $"Camera: {stateText}";
                cameraStatusLabel.color = active ? activeStatusColor : inactiveStatusColor;
            }

            if (cameraButtonLabel != null)
            {
                cameraButtonLabel.text = active ? "Close Camera" : "Open Camera";
            }
        }

        private void UpdateVoiceUI(bool active)
        {
            if (voiceStatusLabel != null)
            {
                voiceStatusLabel.text = active ? voiceActiveStatusText : voiceInactiveStatusText;
                voiceStatusLabel.color = active ? activeStatusColor : inactiveStatusColor;
            }

            if (voiceButtonLabel != null)
            {
                voiceButtonLabel.text = active ? "Stop Voice Assistant" : "Start Voice Assistant";
            }
        }
    }
}
