using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

namespace HoloMedAI.Core
{
    /// <summary>
    /// HoloMed AI - External Python Subsystem Process Controller
    /// File: Assets/Scripts/HoloMedProcessController.cs
    ///
    /// Manages starting, stopping, and toggling external Python processes from Unity UI Buttons:
    /// 1. Hand Tracker process (e.g., backend/hand_tracker.py or perception.py streaming UDP 5052)
    /// 2. Voice / Ultron process (e.g., main.py --mode voice --port 5053 or voice.py)
    ///
    /// Ensures clean process-tree shutdown in OnDisable and OnApplicationQuit so no stray Python,
    /// OpenCV camera, or microphone processes remain active after Play Mode ends.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Core/HoloMed Process Controller")]
    public class HoloMedProcessController : MonoBehaviour
    {
        [Header("Python Environment & Working Directory")]
        [Tooltip("Path to Python executable (defaults to 'python' or auto-detected venv inside workingDirectory).")]
        [SerializeField] private string pythonExecutablePath = "python";

        [Tooltip("Working directory containing Python scripts (auto-resolves to HoloMedAI root if left empty).")]
        [SerializeField] private string workingDirectory = "";

        [Header("Process Script Arguments")]
        [Tooltip("Arguments passed to Python for the Hand Tracker process (UDP 5052).")]
        [SerializeField] private string handTrackerScriptArgs = "backend/hand_tracker.py";

        [Tooltip("Arguments passed to Python for the Voice / Ultron listener process.")]
        [SerializeField] private string voiceScriptArgs = "main.py --mode voice --port 5053";

        [Header("Console & Window Visibility")]
        [Tooltip("Keep console windows and OpenCV camera HUD visible during testing.")]
        [SerializeField] private bool showConsoleWindows = true;

        [Header("Optional UI Button & TMP Status References")]
        [Tooltip("Optional UI Button to toggle the Hand Tracker process.")]
        [SerializeField] private Button handTrackerButton = null;

        [Tooltip("Optional TMP_Text label on the Hand Tracker toggle button.")]
        [SerializeField] private TMP_Text handTrackerButtonText = null;

        [Tooltip("Optional TMP_Text status label displaying Hand Tracker process state.")]
        [SerializeField] private TMP_Text handTrackerStatusLabel = null;

        [Tooltip("Optional UI Button to toggle the Voice / Ultron process.")]
        [SerializeField] private Button voiceButton = null;

        [Tooltip("Optional TMP_Text label on the Voice toggle button.")]
        [SerializeField] private TMP_Text voiceButtonText = null;

        [Tooltip("Optional TMP_Text status label displaying Voice / Ultron process state.")]
        [SerializeField] private TMP_Text voiceStatusLabel = null;

        [Header("Status Display Formatting")]
        [SerializeField] private Color runningStatusColor = new Color(0.0f, 1.0f, 0.7f, 1.0f);
        [SerializeField] private Color stoppedStatusColor = new Color(1.0f, 0.35f, 0.45f, 1.0f);
        [SerializeField] private bool autoBindButtonsIfEmpty = true;

        // Public events for UI or coordinator hooks
        public event Action<bool> OnHandTrackerStateChanged;
        public event Action<bool> OnVoiceSystemStateChanged;

        private Process handTrackerProcess;
        private Process voiceProcess;
        private bool lastKnownHandTrackerRunning;
        private bool lastKnownVoiceRunning;
        private bool boundHandButtonRuntime;
        private bool boundVoiceButtonRuntime;

        private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();
        private static readonly MethodInfo KillProcessTreeMethod =
            typeof(Process).GetMethod("Kill", new[] { typeof(bool) });

        public string PythonExecutablePath
        {
            get => pythonExecutablePath;
            set => pythonExecutablePath = value;
        }

        public string WorkingDirectory
        {
            get => workingDirectory;
            set => workingDirectory = value;
        }

        public string HandTrackerScriptArgs
        {
            get => handTrackerScriptArgs;
            set => handTrackerScriptArgs = value;
        }

        public string VoiceScriptArgs
        {
            get => voiceScriptArgs;
            set => voiceScriptArgs = value;
        }

        public bool ShowConsoleWindows
        {
            get => showConsoleWindows;
            set => showConsoleWindows = value;
        }

        public bool IsHandTrackerRunning => IsProcessRunning(handTrackerProcess);
        public bool IsVoiceSystemRunning => IsProcessRunning(voiceProcess);

        private void Awake()
        {
            BindOptionalButtonListeners();
        }

        private void Start()
        {
            RefreshProcessStates(forceUiUpdate: true);
        }

        private void OnEnable()
        {
            BindOptionalButtonListeners();
            RefreshProcessStates(forceUiUpdate: true);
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
                    Debug.LogError($"[HoloMedProcessController] Main thread callback error: {ex.Message}");
                }
            }

            RefreshProcessStates(forceUiUpdate: false);
        }

        private void OnDisable()
        {
            UnbindOptionalButtonListeners();
            StopAllProcesses();
        }

        private void OnDestroy()
        {
            UnbindOptionalButtonListeners();
            StopAllProcesses();
        }

        private void OnApplicationQuit()
        {
            StopAllProcesses();
        }

        /// <summary>
        /// Toggles the Hand Tracker Python process on or off.
        /// </summary>
        public void ToggleHandTracker()
        {
            if (IsProcessRunning(handTrackerProcess))
            {
                StopHandTracker();
            }
            else
            {
                StartHandTracker();
            }
        }

        /// <summary>
        /// Launches the Hand Tracker Python process if not already running.
        /// </summary>
        public void StartHandTracker()
        {
            if (IsProcessRunning(handTrackerProcess))
            {
                Debug.LogWarning($"[HoloMedProcessController] Hand Tracker is already running (PID: {SafeGetPid(handTrackerProcess)}). Ignoring duplicate launch.");
                RefreshProcessStates(forceUiUpdate: true);
                return;
            }

            CleanupExitedHandle(ref handTrackerProcess);
            handTrackerProcess = StartManagedPythonProcess(
                label: "Hand Tracker",
                scriptArgs: handTrackerScriptArgs,
                onExitedCallback: () => mainThreadQueue.Enqueue(() =>
                {
                    CleanupExitedHandle(ref handTrackerProcess);
                    RefreshProcessStates(forceUiUpdate: true);
                })
            );

            RefreshProcessStates(forceUiUpdate: true);
        }

        /// <summary>
        /// Safely terminates the Hand Tracker Python process tree if running.
        /// </summary>
        public void StopHandTracker()
        {
            StopManagedProcess(ref handTrackerProcess, "Hand Tracker");
            RefreshProcessStates(forceUiUpdate: true);
        }

        /// <summary>
        /// Toggles the Voice / Ultron Python process on or off.
        /// </summary>
        public void ToggleVoiceSystem()
        {
            if (IsProcessRunning(voiceProcess))
            {
                StopVoiceSystem();
            }
            else
            {
                StartVoiceSystem();
            }
        }

        /// <summary>
        /// Launches the Voice / Ultron Python process if not already running.
        /// </summary>
        public void StartVoiceSystem()
        {
            if (IsProcessRunning(voiceProcess))
            {
                Debug.LogWarning($"[HoloMedProcessController] Voice / Ultron is already running (PID: {SafeGetPid(voiceProcess)}). Ignoring duplicate launch.");
                RefreshProcessStates(forceUiUpdate: true);
                return;
            }

            CleanupExitedHandle(ref voiceProcess);
            voiceProcess = StartManagedPythonProcess(
                label: "Voice / Ultron",
                scriptArgs: voiceScriptArgs,
                onExitedCallback: () => mainThreadQueue.Enqueue(() =>
                {
                    CleanupExitedHandle(ref voiceProcess);
                    RefreshProcessStates(forceUiUpdate: true);
                })
            );

            RefreshProcessStates(forceUiUpdate: true);
        }

        /// <summary>
        /// Safely terminates the Voice / Ultron Python process tree if running.
        /// </summary>
        public void StopVoiceSystem()
        {
            StopManagedProcess(ref voiceProcess, "Voice / Ultron");
            RefreshProcessStates(forceUiUpdate: true);
        }

        /// <summary>
        /// Safely kills all managed Python process trees and releases process handles.
        /// </summary>
        public void StopAllProcesses()
        {
            StopManagedProcess(ref handTrackerProcess, "Hand Tracker");
            StopManagedProcess(ref voiceProcess, "Voice / Ultron");
            RefreshProcessStates(forceUiUpdate: true);
        }

        private Process StartManagedPythonProcess(string label, string scriptArgs, Action onExitedCallback)
        {
            return LaunchPythonProcess(
                label,
                pythonExecutablePath,
                workingDirectory,
                scriptArgs,
                showConsoleWindows,
                mainThreadQueue,
                onExitedCallback
            );
        }

        /// <summary>
        /// Launches an external Python process using the active scene controller defaults (or auto-resolved workspace/venv).
        /// </summary>
        public static Process LaunchPythonProcess(
            string label,
            string scriptArgs,
            Action onExitedCallback = null,
            bool showConsole = false)
        {
            HoloMedProcessController activeController = FindAnyObjectByType<HoloMedProcessController>();
            string pyPath = activeController != null ? activeController.pythonExecutablePath : "python";
            string workDir = activeController != null ? activeController.workingDirectory : "";
            ConcurrentQueue<Action> queue = activeController != null ? activeController.mainThreadQueue : null;
            return LaunchPythonProcess(label, pyPath, workDir, scriptArgs, showConsole, queue, onExitedCallback);
        }

        public static Process LaunchPythonProcess(
            string label,
            string configuredPythonPath,
            string configuredWorkingDirectory,
            string scriptArgs,
            bool showConsole,
            ConcurrentQueue<Action> uiQueue,
            Action onExitedCallback)
        {
            if (string.IsNullOrWhiteSpace(scriptArgs))
            {
                Debug.LogError($"[HoloMedProcessController] Cannot start {label}: script arguments are empty.");
                return null;
            }

            string resolvedWorkDir = ResolveWorkingDirectoryPath(configuredWorkingDirectory);
            string resolvedPython = ResolvePythonExecutablePath(configuredPythonPath, resolvedWorkDir);
            string trimmedArgs = scriptArgs.Trim();

            try
            {
                ProcessStartInfo startInfo = new ProcessStartInfo
                {
                    FileName = resolvedPython,
                    Arguments = trimmedArgs,
                    WorkingDirectory = resolvedWorkDir,
                    UseShellExecute = false,
                    CreateNoWindow = !showConsole,
                    WindowStyle = showConsole ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = !showConsole,
                    RedirectStandardError = !showConsole
                };
                startInfo.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

                Process process = new Process
                {
                    StartInfo = startInfo,
                    EnableRaisingEvents = true
                };

                process.Exited += (sender, args) => onExitedCallback?.Invoke();

                if (!showConsole)
                {
                    process.OutputDataReceived += (sender, args) =>
                    {
                        if (!string.IsNullOrEmpty(args.Data))
                        {
                            string line = args.Data;
                            uiQueue?.Enqueue(() => Debug.Log($"[{label}] {line}"));
                        }
                    };
                    process.ErrorDataReceived += (sender, args) =>
                    {
                        if (!string.IsNullOrEmpty(args.Data))
                        {
                            string line = args.Data;
                            uiQueue?.Enqueue(() => Debug.LogWarning($"[{label}] {line}"));
                        }
                    };
                }

                if (!process.Start())
                {
                    Debug.LogError($"[HoloMedProcessController] Failed to launch {label} ({resolvedPython} {trimmedArgs}).");
                    process.Dispose();
                    return null;
                }

                if (!showConsole)
                {
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                }

                Debug.Log($"<color=#00FFB4>[HoloMedProcessController]</color> Started {label} (PID: {SafeGetPid(process)}) | Cmd: \"{resolvedPython}\" {trimmedArgs} | CWD: {resolvedWorkDir}");
                return process;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[HoloMedProcessController] Error launching {label} (Executable: '{resolvedPython}', CWD: '{resolvedWorkDir}'): {ex.Message}");
                return null;
            }
        }

        internal static void StopManagedProcess(ref Process processRef, string label)
        {
            Process target = processRef;
            processRef = null;
            if (target == null) return;

            try
            {
                if (!SafeHasExited(target))
                {
                    int pid = SafeGetPid(target);
                    KillProcessTreeWithFallback(target, pid, label);
                    Debug.Log($"<color=#FFAA00>[HoloMedProcessController]</color> Stopped {label} process tree (PID: {pid}).");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HoloMedProcessController] Exception while stopping {label}: {ex.Message}");
            }
            finally
            {
                try { target.Dispose(); } catch { }
            }
        }

        private static void KillProcessTreeWithFallback(Process target, int pid, string label)
        {
            bool treeKilled = false;

            // 1. Prefer Process.Kill(entireProcessTree: true) when supported by the runtime (.NET Core / .NET 5+)
            if (KillProcessTreeMethod != null)
            {
                try
                {
                    KillProcessTreeMethod.Invoke(target, new object[] { true });
                    treeKilled = SafeWaitForExit(target, 1500);
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[HoloMedProcessController] Kill(entireProcessTree: true) fallback triggered for {label}: {ex.InnerException?.Message ?? ex.Message}");
                }
            }

            // 2. Fallback: kill entire process tree via OS utility on Windows/Unix if needed
            if (!treeKilled && !SafeHasExited(target) && pid > 0)
            {
                if (IsWindowsPlatform())
                {
                    TryRunCommand("taskkill", $"/PID {pid} /T /F");
                }
                else
                {
                    TryRunCommand("pkill", $"-TERM -P {pid}");
                }
            }

            // 3. Final fallback: direct Process.Kill() if the root process is still alive
            if (!SafeHasExited(target))
            {
                try
                {
                    target.Kill();
                    SafeWaitForExit(target, 1500);
                }
                catch { }
            }
        }

        private static bool IsWindowsPlatform()
        {
            return Environment.OSVersion.Platform == PlatformID.Win32NT ||
                   Application.platform == RuntimePlatform.WindowsEditor ||
                   Application.platform == RuntimePlatform.WindowsPlayer;
        }

        private static void TryRunCommand(string fileName, string arguments)
        {
            try
            {
                using (Process helper = new Process())
                {
                    helper.StartInfo = new ProcessStartInfo
                    {
                        FileName = fileName,
                        Arguments = arguments,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    if (helper.Start())
                    {
                        helper.WaitForExit(2000);
                    }
                }
            }
            catch { }
        }

        internal static string ResolveWorkingDirectoryPath(string configuredWorkingDirectory)
        {
            string unityProjectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Environment.CurrentDirectory;

            if (!string.IsNullOrWhiteSpace(configuredWorkingDirectory))
            {
                string trimmed = configuredWorkingDirectory.Trim();
                string candidate = Path.IsPathRooted(trimmed)
                    ? Path.GetFullPath(trimmed)
                    : Path.GetFullPath(Path.Combine(unityProjectRoot, trimmed));

                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                Debug.LogWarning($"[HoloMedProcessController] Configured workingDirectory '{candidate}' does not exist; falling back to auto-detection.");
            }

            // Auto-detect HoloMedAI root directory containing main.py / backend/hand_tracker.py
            string parentDir = Directory.GetParent(unityProjectRoot)?.FullName;
            string grandParentDir = !string.IsNullOrEmpty(parentDir) ? Directory.GetParent(parentDir)?.FullName : null;

            string[] candidates = new[] { parentDir, unityProjectRoot, grandParentDir, Environment.CurrentDirectory };
            foreach (string dir in candidates)
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;

                if (File.Exists(Path.Combine(dir, "main.py")) ||
                    File.Exists(Path.Combine(dir, "backend", "hand_tracker.py")) ||
                    File.Exists(Path.Combine(dir, "perception.py")))
                {
                    return dir;
                }
            }

            return !string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir) ? parentDir : unityProjectRoot;
        }

        internal static string ResolvePythonExecutablePath(string configuredPythonPath, string resolvedWorkDir)
        {
            string configured = string.IsNullOrWhiteSpace(configuredPythonPath) ? "python" : configuredPythonPath.Trim();

            if (!string.Equals(configured, "python", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(configured, "python3", StringComparison.OrdinalIgnoreCase))
            {
                if (!Path.IsPathRooted(configured) && !string.IsNullOrEmpty(resolvedWorkDir))
                {
                    string combined = Path.GetFullPath(Path.Combine(resolvedWorkDir, configured));
                    if (File.Exists(combined)) return combined;
                }
                return configured;
            }

            // Prefer local virtual environment inside the workspace if present
            if (!string.IsNullOrEmpty(resolvedWorkDir))
            {
                string[] venvCandidates = IsWindowsPlatform()
                    ? new[]
                    {
                        Path.Combine(resolvedWorkDir, ".venv", "Scripts", "python.exe"),
                        Path.Combine(resolvedWorkDir, "venv", "Scripts", "python.exe")
                    }
                    : new[]
                    {
                        Path.Combine(resolvedWorkDir, ".venv", "bin", "python"),
                        Path.Combine(resolvedWorkDir, "venv", "bin", "python")
                    };

                foreach (string candidate in venvCandidates)
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return configured;
        }

        internal static bool IsProcessRunning(Process process)
        {
            return process != null && !SafeHasExited(process);
        }

        internal static bool SafeHasExited(Process process)
        {
            if (process == null) return true;
            try
            {
                return process.HasExited;
            }
            catch
            {
                return true;
            }
        }

        internal static bool SafeWaitForExit(Process process, int timeoutMs)
        {
            if (process == null) return true;
            try
            {
                return process.WaitForExit(timeoutMs);
            }
            catch
            {
                return SafeHasExited(process);
            }
        }

        internal static int SafeGetPid(Process process)
        {
            if (process == null) return -1;
            try
            {
                return process.Id;
            }
            catch
            {
                return -1;
            }
        }

        internal static void CleanupExitedHandle(ref Process processRef)
        {
            if (processRef != null && SafeHasExited(processRef))
            {
                try { processRef.Dispose(); } catch { }
                processRef = null;
            }
        }

        private void BindOptionalButtonListeners()
        {
            if (!autoBindButtonsIfEmpty) return;

            if (handTrackerButton != null && !boundHandButtonRuntime && handTrackerButton.onClick.GetPersistentEventCount() == 0)
            {
                handTrackerButton.onClick.AddListener(ToggleHandTracker);
                boundHandButtonRuntime = true;
            }

            if (voiceButton != null && !boundVoiceButtonRuntime && voiceButton.onClick.GetPersistentEventCount() == 0)
            {
                voiceButton.onClick.AddListener(ToggleVoiceSystem);
                boundVoiceButtonRuntime = true;
            }
        }

        private void UnbindOptionalButtonListeners()
        {
            if (handTrackerButton != null && boundHandButtonRuntime)
            {
                handTrackerButton.onClick.RemoveListener(ToggleHandTracker);
                boundHandButtonRuntime = false;
            }

            if (voiceButton != null && boundVoiceButtonRuntime)
            {
                voiceButton.onClick.RemoveListener(ToggleVoiceSystem);
                boundVoiceButtonRuntime = false;
            }
        }

        private void RefreshProcessStates(bool forceUiUpdate)
        {
            bool handRunning = IsProcessRunning(handTrackerProcess);
            if (!handRunning && handTrackerProcess != null)
            {
                CleanupExitedHandle(ref handTrackerProcess);
            }

            bool voiceRunning = IsProcessRunning(voiceProcess);
            if (!voiceRunning && voiceProcess != null)
            {
                CleanupExitedHandle(ref voiceProcess);
            }

            bool handChanged = handRunning != lastKnownHandTrackerRunning;
            bool voiceChanged = voiceRunning != lastKnownVoiceRunning;

            if (handChanged)
            {
                lastKnownHandTrackerRunning = handRunning;
                OnHandTrackerStateChanged?.Invoke(handRunning);
            }

            if (voiceChanged)
            {
                lastKnownVoiceRunning = voiceRunning;
                OnVoiceSystemStateChanged?.Invoke(voiceRunning);
            }

            if (forceUiUpdate || handChanged || voiceChanged)
            {
                UpdateUILabels(handRunning, voiceRunning);
            }
        }

        private void UpdateUILabels(bool handRunning, bool voiceRunning)
        {
            if (handTrackerStatusLabel != null)
            {
                handTrackerStatusLabel.text = handRunning ? "Hand Tracker: RUNNING" : "Hand Tracker: STOPPED";
                handTrackerStatusLabel.color = handRunning ? runningStatusColor : stoppedStatusColor;
            }

            if (handTrackerButtonText != null)
            {
                handTrackerButtonText.text = handRunning ? "Stop Hand Tracker" : "Start Hand Tracker";
            }

            if (voiceStatusLabel != null)
            {
                voiceStatusLabel.text = voiceRunning ? "Voice (Ultron): RUNNING" : "Voice (Ultron): STOPPED";
                voiceStatusLabel.color = voiceRunning ? runningStatusColor : stoppedStatusColor;
            }

            if (voiceButtonText != null)
            {
                voiceButtonText.text = voiceRunning ? "Stop Voice (Ultron)" : "Start Voice (Ultron)";
            }
        }
    }
}
