using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using HoloMedAI.Anatomy;
using HoloMedAI.Networking;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace HoloMedAI.EditorTools
{
    /// <summary>
    /// HoloMed AI - Zero-Clutter Editor Menu for Live Doctor-Student LAN & Cloud Classroom Sync
    /// File: Assets/Editor/HoloMedMultiplayerMenu.cs
    ///
    /// Menu Items under HoloMed/Multiplayer Sync/ and HoloMed/Classroom/:
    /// - Setup Multiplayer Sync on Heart (Edit Mode)
    /// - Start as Doctor (Host) / Join as Student / Localhost Test / Loopback Self-Test / Disconnect
    /// - Start Live Classroom Room (Generate Room Code) (Play Mode)
    /// - Join Classroom Room (From Clipboard Code) (Play Mode)
    /// - Stop Live Classroom (Edit or Play Mode)
    /// </summary>
    [InitializeOnLoad]
    public static class HoloMedMultiplayerMenu
    {
        private const string RelayPidSessionKey = "HoloMed_Classroom_Relay_PID";
        private static Process activeRelayProcess;

        static HoloMedMultiplayerMenu()
        {
            EditorApplication.quitting -= HandleEditorQuitting;
            EditorApplication.quitting += HandleEditorQuitting;
        }
        [MenuItem("HoloMed/Multiplayer Sync/Setup Multiplayer Sync on Heart", false, 40)]
        public static void SetupMultiplayerSyncOnHeart()
        {
            if (Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Exit Play Mode before running Setup Multiplayer Sync on Heart.");
                return;
            }

            GameObject heartObj = GameObject.Find("Heart");
            if (heartObj == null)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Could not find GameObject named 'Heart' in active scene.");
                return;
            }

            if (!heartObj.TryGetComponent<MeshKnifeSlicer>(out MeshKnifeSlicer slicer) || slicer == null)
            {
                slicer = Undo.AddComponent<MeshKnifeSlicer>(heartObj);
            }
            slicer.enabled = true;
            slicer.TargetModel = heartObj.transform;
            EditorUtility.SetDirty(slicer);

            if (!heartObj.TryGetComponent<SlicedPieceController>(out SlicedPieceController pieceCtrl) || pieceCtrl == null)
            {
                pieceCtrl = Undo.AddComponent<SlicedPieceController>(heartObj);
            }
            pieceCtrl.enabled = true;
            pieceCtrl.KnifeSlicer = slicer;
            EditorUtility.SetDirty(pieceCtrl);

            if (!heartObj.TryGetComponent<HoloMedBioPhysicsKernel>(out HoloMedBioPhysicsKernel bioKernel) || bioKernel == null)
            {
                bioKernel = Undo.AddComponent<HoloMedBioPhysicsKernel>(heartObj);
            }
            bioKernel.enabled = true;
            EditorUtility.SetDirty(bioKernel);

            if (!heartObj.TryGetComponent<NetworkHoloSync>(out NetworkHoloSync netSync) || netSync == null)
            {
                netSync = Undo.AddComponent<NetworkHoloSync>(heartObj);
            }
            netSync.enabled = true;
            netSync.WireSceneReferences(heartObj.transform, slicer, pieceCtrl, bioKernel);
            EditorUtility.SetDirty(netSync);

            EditorUtility.SetDirty(heartObj);
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());

            Debug.Log("<color=#00FFB4>[HoloMedMultiplayerMenu]</color> Attached and wired NetworkHoloSync, MeshKnifeSlicer, SlicedPieceController, and HoloMedBioPhysicsKernel on Heart.");
        }

        [MenuItem("HoloMed/Multiplayer Sync/Start as Doctor (Host)", false, 41)]
        public static void StartAsDoctorHost()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Start as Doctor (Host) runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            netSync?.StartDoctorHost();
        }

        [MenuItem("HoloMed/Multiplayer Sync/Join as Student (Auto-Discover LAN)", false, 42)]
        public static void JoinAsStudentAutoDiscover()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Join as Student (Auto-Discover LAN) runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            netSync?.StartStudentAutoDiscover();
        }

        [MenuItem("HoloMed/Multiplayer Sync/Connect to Localhost (127.0.0.1 Test)", false, 43)]
        public static void ConnectToLocalhostTest()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Connect to Localhost runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            netSync?.ConnectToHostIp("127.0.0.1");
        }

        [MenuItem("HoloMed/Multiplayer Sync/Run Loopback Sync Self-Test", false, 44)]
        public static void RunLoopbackSelfTestMenu()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Run Loopback Sync Self-Test runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            netSync?.StartLoopbackSelfTest();
        }

        [MenuItem("HoloMed/Multiplayer Sync/Disconnect Multiplayer", false, 45)]
        public static void DisconnectMultiplayer()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] Disconnect Multiplayer runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = UnityEngine.Object.FindAnyObjectByType<NetworkHoloSync>();
            if (netSync != null)
            {
                netSync.Disconnect();
            }
            else
            {
                Debug.LogWarning("[HoloMedMultiplayerMenu] No NetworkHoloSync component active in scene.");
            }
        }

        [MenuItem("HoloMed/Classroom/Start Live Classroom Room (Generate Room Code)", false, 60)]
        public static void StartLiveClassroomRoom()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedClassroom] Start Live Classroom Room runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            if (netSync == null) return;

            string relayUrl = netSync.ResolveDefaultRelayUrl();
            string roomCode = netSync.StartCloudClassroom(relayUrl, string.Empty, isTeacher: true);
            if (string.IsNullOrEmpty(roomCode)) return;

            string joinUrl = netSync.CurrentShareUrl;
            EditorGUIUtility.systemCopyBuffer = joinUrl;
            Debug.Log($"<color=#00F0FF>[HoloMedClassroom]</color> Cloud Room Ready -> Code: <b>{roomCode}</b> | Relay: {relayUrl} | Clickable Join Link (copied to clipboard): {joinUrl}");
        }

        [MenuItem("HoloMed/Classroom/Join Classroom Room (From Clipboard Code)", false, 61)]
        public static void JoinClassroomRoomFromClipboard()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedClassroom] Join Classroom Room runs in Play Mode.");
                return;
            }

            string rawClipboard = EditorGUIUtility.systemCopyBuffer ?? string.Empty;
            string roomCode = NetworkHoloSync.ExtractRoomCode(rawClipboard);
            if (string.IsNullOrEmpty(roomCode))
            {
                Debug.LogWarning("[HoloMedClassroom] Clipboard does not contain a valid 6-character Room Code or ?room=XXXXXX URL.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            if (netSync == null) return;

            string relayUrl = netSync.ResolveDefaultRelayUrl();
            netSync.StartCloudClassroom(relayUrl, roomCode, isTeacher: false);
            Debug.Log($"<color=#22D3EE>[HoloMedClassroom]</color> Joining Room <b>{roomCode}</b> via {relayUrl} as Student...");
        }

        [MenuItem("HoloMed/Classroom/Start Offline Local Classroom (No Internet)", false, 62)]
        public static void StartOfflineLocalClassroom()
        {
            if (!Application.isPlaying)
            {
                Debug.LogWarning("[HoloMedClassroom] Start Offline Local Classroom runs in Play Mode.");
                return;
            }

            NetworkHoloSync netSync = ResolveOrAttachSync();
            if (netSync == null) return;

            string relayUrl = NetworkHoloSync.DefaultLocalOfflineRelayUrl;
            if (IsLocalRelayUrl(relayUrl, out int port) && !IsLocalPortOpen(port))
            {
                if (!EnsureLocalPythonRelayRunning(port))
                {
                    Debug.LogError("[HoloMedClassroom] Failed to start local backend/classroom_relay.py.");
                    return;
                }
            }

            string roomCode = netSync.StartCloudClassroom(relayUrl, string.Empty, isTeacher: true);
            if (string.IsNullOrEmpty(roomCode)) return;

            string joinUrl = netSync.CurrentShareUrl;
            EditorGUIUtility.systemCopyBuffer = joinUrl;
            Debug.Log($"<color=#00F0FF>[HoloMedClassroom]</color> Offline Local Room Ready -> Code: <b>{roomCode}</b> | Local Relay: {relayUrl} | LAN Join Link (copied to clipboard): {joinUrl}");
        }

        [MenuItem("HoloMed/Classroom/Stop Live Classroom", false, 63)]
        public static void StopLiveClassroom()
        {
            NetworkHoloSync netSync = UnityEngine.Object.FindAnyObjectByType<NetworkHoloSync>();
            if (netSync != null)
            {
                netSync.Disconnect();
            }

            StopLocalRelayProcess();
            Debug.Log("<color=#FFAA00>[HoloMedClassroom]</color> Live Classroom stopped.");
        }

        private static NetworkHoloSync ResolveOrAttachSync()
        {
            NetworkHoloSync existing = NetworkHoloSync.Instance ?? UnityEngine.Object.FindAnyObjectByType<NetworkHoloSync>();
            if (existing != null)
            {
                existing.WireSceneReferences(existing.targetOrgan);
                return existing;
            }

            GameObject heartObj = GameObject.Find("Heart");
            if (heartObj == null)
            {
                MeshKnifeSlicer slicer = UnityEngine.Object.FindAnyObjectByType<MeshKnifeSlicer>();
                if (slicer != null) heartObj = slicer.gameObject;
            }
            if (heartObj == null)
            {
                Debug.LogError("[HoloMedMultiplayerMenu] Could not find Heart GameObject to attach NetworkHoloSync.");
                return null;
            }

            NetworkHoloSync added = heartObj.AddComponent<NetworkHoloSync>();
            added.WireSceneReferences(heartObj.transform);
            return added;
        }

        private static bool IsLocalRelayUrl(string relayUrl, out int port)
        {
            port = 8080;
            if (!Uri.TryCreate(relayUrl, UriKind.Absolute, out Uri uri)) return false;
            port = uri.Port > 0 ? uri.Port : (string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase) ? 443 : 8080);
            return string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) ||
                   string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLocalPortOpen(int port)
        {
            try
            {
                using (TcpClient tcp = new TcpClient())
                {
                    IAsyncResult ar = tcp.BeginConnect("127.0.0.1", port, null, null);
                    bool ok = ar.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(120));
                    if (ok && tcp.Connected)
                    {
                        tcp.EndConnect(ar);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool EnsureLocalPythonRelayRunning(int port)
        {
            string backendDir = ResolveBackendDirectory();
            if (string.IsNullOrEmpty(backendDir) || !Directory.Exists(backendDir))
            {
                Debug.LogError("[HoloMedClassroom] Could not locate HoloMedAI backend directory.");
                return false;
            }

            string fullBackendDir = Path.GetFullPath(backendDir);
            string scriptPath = Path.GetFullPath(Path.Combine(fullBackendDir, "classroom_relay.py"));
            if (!scriptPath.StartsWith(fullBackendDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(scriptPath))
            {
                Debug.LogError($"[HoloMedClassroom] classroom_relay.py not found at {scriptPath}");
                return false;
            }

            string pythonExe = ResolvePythonExecutable(fullBackendDir, out bool isPyLauncher);
            if (string.IsNullOrEmpty(pythonExe))
            {
                Debug.LogError("[HoloMedClassroom] No Python interpreter found to launch local classroom_relay.py.");
                return false;
            }

            string args = isPyLauncher
                ? $"-3 -u \"{scriptPath}\" --port {port}"
                : $"-u \"{scriptPath}\" --port {port}";

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = pythonExe,
                    Arguments = args,
                    WorkingDirectory = fullBackendDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
                psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

                Process proc = new Process { StartInfo = psi };
                if (!proc.Start())
                {
                    proc.Dispose();
                    return false;
                }
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                activeRelayProcess = proc;
                SessionState.SetInt(RelayPidSessionKey, proc.Id);

                for (int attempt = 0; attempt < 25; attempt++)
                {
                    if (IsLocalPortOpen(port))
                    {
                        Debug.Log($"<color=#22D3EE>[HoloMedClassroom]</color> Started local classroom relay (PID: {proc.Id}) on port {port}.");
                        return true;
                    }
                    Thread.Sleep(100);
                }
                return IsLocalPortOpen(port);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[HoloMedClassroom] Failed launching classroom_relay.py: {ex.Message}");
                return false;
            }
        }

        private static void StopLocalRelayProcess()
        {
            int pid = -1;
            if (activeRelayProcess != null)
            {
                try { if (!activeRelayProcess.HasExited) pid = activeRelayProcess.Id; } catch { }
            }
            if (pid <= 0)
            {
                pid = SessionState.GetInt(RelayPidSessionKey, -1);
            }

            if (pid > 0 && IsVerifiedPythonPid(pid) && Application.platform == RuntimePlatform.WindowsEditor)
            {
                try
                {
                    using (Process killer = new Process())
                    {
                        killer.StartInfo = new ProcessStartInfo
                        {
                            FileName = "taskkill",
                            Arguments = $"/PID {pid} /T /F",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        if (killer.Start()) killer.WaitForExit(2000);
                    }
                }
                catch { }
            }

            if (activeRelayProcess != null)
            {
                try
                {
                    if (!activeRelayProcess.HasExited) activeRelayProcess.Kill();
                }
                catch { }
                try { activeRelayProcess.Dispose(); } catch { }
                activeRelayProcess = null;
            }
            SessionState.EraseInt(RelayPidSessionKey);
        }

        private static bool IsVerifiedPythonPid(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    if (p.HasExited) return false;
                    return p.ProcessName.IndexOf("python", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void HandleEditorQuitting()
        {
            StopLocalRelayProcess();
        }

        private static string ResolveBackendDirectory()
        {
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            List<string> candidates = new List<string>
            {
                Path.Combine(projectRoot, "backend"),
                Path.GetFullPath(Path.Combine(projectRoot, "..", "backend")),
                Path.GetFullPath(Path.Combine(projectRoot, "..", "..", "backend"))
            };
            for (int i = 0; i < candidates.Count; i++)
            {
                if (File.Exists(Path.Combine(candidates[i], "classroom_relay.py")))
                {
                    return candidates[i];
                }
            }
            return string.Empty;
        }

        private static string ResolvePythonExecutable(string backendDir, out bool isPyLauncher)
        {
            isPyLauncher = false;
            List<string> candidates = new List<string>();
            DirectoryInfo repoParent = Directory.GetParent(backendDir);
            if (repoParent != null)
            {
                candidates.Add(Path.Combine(repoParent.FullName, ".venv", "Scripts", "python.exe"));
                candidates.Add(Path.Combine(repoParent.FullName, "venv", "Scripts", "python.exe"));
            }

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(appData))
            {
                candidates.Add(Path.Combine(appData, "uv", "python", "cpython-3.12-windows-x86_64-none", "python.exe"));
            }

            string pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] dirs = pathVar.Split(Path.PathSeparator);
            for (int i = 0; i < dirs.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(dirs[i])) continue;
                candidates.Add(Path.Combine(dirs[i].Trim(), "python.exe"));
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                if (File.Exists(candidates[i])) return candidates[i];
            }

            if (File.Exists(@"C:\Windows\py.exe"))
            {
                isPyLauncher = true;
                return @"C:\Windows\py.exe";
            }
            return string.Empty;
        }
    }
}
