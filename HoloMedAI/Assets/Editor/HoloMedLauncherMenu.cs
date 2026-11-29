using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using HoloMedAI.Core;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace HoloMedAI.EditorTools
{
    /// <summary>
    /// HoloMed AI - One-Click Unity Editor Backend Launcher
    /// File: Assets/Editor/HoloMedLauncherMenu.cs
    ///
    /// Adds Unity Editor menu actions under HoloMed -> Launch Systems to start/stop:
    /// 1. MediaPipe Hand Tracker (backend/hand_tracker.py -> UDP 127.0.0.1:5052)
    /// 2. Ultron Voice Assistant (backend/voice_server.py -> UDP 127.0.0.1:5053)
    ///
    /// Persists active child PIDs in UnityEditor.SessionState so domain reloads when entering
    /// or exiting Play Mode preserve tracking and prevent duplicate launches.
    /// </summary>
    [InitializeOnLoad]
    public static class HoloMedLauncherMenu
    {
        private const string CameraPidSessionKey = "HoloMed_Launcher_Camera_PID";
        private const string UltronPidSessionKey = "HoloMed_Launcher_Ultron_PID";

        private const string HandTrackerScriptName = "hand_tracker.py";
        private const string UltronVoiceScriptName = "voice_server.py";

        private static readonly ConcurrentQueue<Action> MainThreadLogQueue = new ConcurrentQueue<Action>();
        private static Process activeCameraProcess;
        private static Process activeUltronProcess;

        static HoloMedLauncherMenu()
        {
            EditorApplication.update -= PumpMainThreadLogs;
            EditorApplication.update += PumpMainThreadLogs;

            EditorApplication.quitting -= HandleEditorQuitting;
            EditorApplication.quitting += HandleEditorQuitting;

            RehydrateProcessesFromSessionState();
        }

        [MenuItem("HoloMed/Launch Systems/Launch Camera (Hand Tracker)", false, 10)]
        public static void LaunchCameraHandTracker()
        {
            LaunchSubsystem(
                label: "Camera (Hand Tracker)",
                scriptFileName: HandTrackerScriptName,
                scriptArgs: $"-u \"{HandTrackerScriptName}\"",
                requiredModuleCheck: "cv2",
                sessionPidKey: CameraPidSessionKey,
                processSlot: ref activeCameraProcess
            );
        }

        [MenuItem("HoloMed/Launch Systems/Launch Ultron (Voice Assistant)", false, 11)]
        public static void LaunchUltronVoiceAssistant()
        {
            LaunchSubsystem(
                label: "Ultron (Voice Assistant)",
                scriptFileName: UltronVoiceScriptName,
                scriptArgs: $"-u \"{UltronVoiceScriptName}\"",
                requiredModuleCheck: "speech_recognition",
                sessionPidKey: UltronPidSessionKey,
                processSlot: ref activeUltronProcess
            );
        }

        [MenuItem("HoloMed/Launch Systems/Stop Camera", false, 30)]
        public static void StopCameraHandTracker()
        {
            StopSubsystem("Camera (Hand Tracker)", CameraPidSessionKey, ref activeCameraProcess);
        }

        [MenuItem("HoloMed/Launch Systems/Stop Ultron", false, 31)]
        public static void StopUltronVoiceAssistant()
        {
            StopSubsystem("Ultron (Voice Assistant)", UltronPidSessionKey, ref activeUltronProcess);
        }

        [MenuItem("HoloMed/Launch Systems/Stop All", false, 32)]
        public static void StopAllSystems()
        {
            StopSubsystem("Camera (Hand Tracker)", CameraPidSessionKey, ref activeCameraProcess);
            StopSubsystem("Ultron (Voice Assistant)", UltronPidSessionKey, ref activeUltronProcess);
        }

        private static void LaunchSubsystem(
            string label,
            string scriptFileName,
            string scriptArgs,
            string requiredModuleCheck,
            string sessionPidKey,
            ref Process processSlot)
        {
            RehydrateProcessSlot(sessionPidKey, ref processSlot);
            if (IsProcessAlive(processSlot, out int runningPid))
            {
                Debug.Log($"[HoloMedLauncher] {label} is already running (PID: {runningPid}). Skipping duplicate launch.");
                return;
            }

            string backendDir = ResolveBackendDirectory();
            if (string.IsNullOrEmpty(backendDir) || !Directory.Exists(backendDir))
            {
                Debug.LogError("[HoloMedLauncher] Could not locate HoloMedAI backend directory.");
                return;
            }

            string fullBackendDir = Path.GetFullPath(backendDir);
            string scriptPath = Path.GetFullPath(Path.Combine(fullBackendDir, scriptFileName));
            if (!scriptPath.StartsWith(fullBackendDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(scriptPath))
            {
                Debug.LogError($"[HoloMedLauncher] Entry script not found or invalid path: {scriptPath}");
                return;
            }

            string pythonExe = ResolvePythonExecutable(backendDir, requiredModuleCheck, out bool isPyLauncher);
            if (string.IsNullOrEmpty(pythonExe))
            {
                Debug.LogError($"[HoloMedLauncher] No working Python interpreter found for {label}. Install Python or create a .venv in HoloMedAI.");
                return;
            }

            string effectiveArgs = isPyLauncher ? $"-3 {scriptArgs}" : scriptArgs;

            try
            {
                ProcessStartInfo startInfo = new ProcessStartInfo
                {
                    FileName = pythonExe,
                    Arguments = effectiveArgs,
                    WorkingDirectory = backendDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                startInfo.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
                startInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

                Process proc = new Process
                {
                    StartInfo = startInfo,
                    EnableRaisingEvents = true
                };

                proc.OutputDataReceived += (sender, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        string msg = e.Data;
                        MainThreadLogQueue.Enqueue(() => Debug.Log($"[{label}] {msg}"));
                    }
                };

                proc.ErrorDataReceived += (sender, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        string msg = e.Data;
                        MainThreadLogQueue.Enqueue(() =>
                        {
                            if (msg.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                msg.IndexOf("traceback", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                msg.IndexOf("exception", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                msg.IndexOf("modulenotfounderror", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                msg.IndexOf("importerror", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                Debug.LogError($"[{label} STDERR] {msg}");
                            }
                            else
                            {
                                Debug.LogWarning($"[{label}] {msg}");
                            }
                        });
                    }
                };

                proc.Exited += (sender, e) =>
                {
                    int exitedPid = SafeGetPid(proc);
                    int exitCode = SafeGetExitCode(proc);
                    MainThreadLogQueue.Enqueue(() =>
                    {
                        if (SessionState.GetInt(sessionPidKey, -1) == exitedPid)
                        {
                            SessionState.EraseInt(sessionPidKey);
                        }
                        if (exitCode == 0)
                        {
                            Debug.Log($"[HoloMedLauncher] {label} exited cleanly (PID: {exitedPid}, Code: {exitCode}).");
                        }
                        else
                        {
                            Debug.LogWarning($"[HoloMedLauncher] {label} stopped (PID: {exitedPid}, ExitCode: {exitCode}).");
                        }
                    });
                };

                if (!proc.Start())
                {
                    Debug.LogError($"[HoloMedLauncher] Failed to start {label} ({pythonExe} {effectiveArgs}).");
                    proc.Dispose();
                    return;
                }

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                processSlot = proc;
                SessionState.SetInt(sessionPidKey, proc.Id);

                Debug.Log($"<color=#22D3EE>[HoloMedLauncher]</color> Launched {label} (PID: {proc.Id}) | Script: {scriptPath} | Python: {pythonExe}");
            }
            catch (Exception ex)
            {
                SessionState.EraseInt(sessionPidKey);
                Debug.LogError($"[HoloMedLauncher] Exception launching {label}: {ex.Message}");
            }
        }

        private static void StopSubsystem(string label, string sessionPidKey, ref Process processSlot)
        {
            RehydrateProcessSlot(sessionPidKey, ref processSlot);
            int pid = IsProcessAlive(processSlot, out int livePid) ? livePid : SessionState.GetInt(sessionPidKey, -1);

            if (pid <= 0)
            {
                SessionState.EraseInt(sessionPidKey);
                processSlot = null;
                Debug.Log($"[HoloMedLauncher] {label} is not currently running.");
                return;
            }

            TerminateProcessTree(pid, processSlot, label);
            processSlot = null;
            SessionState.EraseInt(sessionPidKey);
            Debug.Log($"<color=#FFAA00>[HoloMedLauncher]</color> Stopped {label} (PID: {pid}).");
        }

        private static void TerminateProcessTree(int pid, Process processSlot, string label)
        {
            bool verifiedPythonTarget = IsProcessAlive(processSlot, out _) || IsVerifiedPythonPid(pid);
            if (pid > 0 && verifiedPythonTarget && IsWindowsPlatform())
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
                        if (killer.Start())
                        {
                            killer.WaitForExit(2500);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[HoloMedLauncher] taskkill warning for {label} (PID {pid}): {ex.Message}");
                }
            }

            if (processSlot != null)
            {
                try
                {
                    if (!processSlot.HasExited)
                    {
                        processSlot.Kill();
                        processSlot.WaitForExit(1500);
                    }
                }
                catch { }
                finally
                {
                    try { processSlot.Dispose(); } catch { }
                }
            }
            else if (pid > 0)
            {
                try
                {
                    using (Process orphan = Process.GetProcessById(pid))
                    {
                        if (!orphan.HasExited && LooksLikePythonProcess(orphan))
                        {
                            orphan.Kill();
                            orphan.WaitForExit(1500);
                        }
                    }
                }
                catch { }
            }
        }

        private static void HandleEditorQuitting()
        {
            RehydrateProcessesFromSessionState();
            int camPid = SessionState.GetInt(CameraPidSessionKey, -1);
            int ultPid = SessionState.GetInt(UltronPidSessionKey, -1);

            if (camPid > 0)
            {
                TerminateProcessTree(camPid, activeCameraProcess, "Camera (Hand Tracker)");
                SessionState.EraseInt(CameraPidSessionKey);
                activeCameraProcess = null;
            }

            if (ultPid > 0)
            {
                TerminateProcessTree(ultPid, activeUltronProcess, "Ultron (Voice Assistant)");
                SessionState.EraseInt(UltronPidSessionKey);
                activeUltronProcess = null;
            }
        }

        private static void RehydrateProcessesFromSessionState()
        {
            RehydrateProcessSlot(CameraPidSessionKey, ref activeCameraProcess);
            RehydrateProcessSlot(UltronPidSessionKey, ref activeUltronProcess);
        }

        private static void RehydrateProcessSlot(string sessionPidKey, ref Process processSlot)
        {
            if (IsProcessAlive(processSlot, out _))
            {
                return;
            }

            processSlot = null;
            int storedPid = SessionState.GetInt(sessionPidKey, -1);
            if (storedPid <= 0)
            {
                return;
            }

            try
            {
                Process restored = Process.GetProcessById(storedPid);
                if (!restored.HasExited && LooksLikePythonProcess(restored))
                {
                    processSlot = restored;
                    return;
                }
                restored.Dispose();
            }
            catch
            {
                // Process already exited or PID invalid
            }

            SessionState.EraseInt(sessionPidKey);
        }

        private static bool IsProcessAlive(Process proc, out int pid)
        {
            pid = -1;
            if (proc == null) return false;
            try
            {
                if (proc.HasExited) return false;
                pid = proc.Id;
                return pid > 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsVerifiedPythonPid(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                using (Process target = Process.GetProcessById(pid))
                {
                    return !target.HasExited && LooksLikePythonProcess(target);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool LooksLikePythonProcess(Process proc)
        {
            try
            {
                string name = proc.ProcessName ?? string.Empty;
                return name.IndexOf("python", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       string.Equals(name, "py", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string ResolveBackendDirectory()
        {
            string unityProjectRoot = Directory.GetParent(Application.dataPath)?.FullName ?? Environment.CurrentDirectory;
            string repoRoot = Directory.GetParent(unityProjectRoot)?.FullName;
            string workspaceRoot = !string.IsNullOrEmpty(repoRoot) ? Directory.GetParent(repoRoot)?.FullName : null;

            string[] candidates =
            {
                !string.IsNullOrEmpty(repoRoot) ? Path.Combine(repoRoot, "backend") : null,
                !string.IsNullOrEmpty(workspaceRoot) ? Path.Combine(workspaceRoot, "backend") : null,
                Path.Combine(unityProjectRoot, "backend")
            };

            foreach (string dir in candidates)
            {
                if (!string.IsNullOrEmpty(dir) &&
                    Directory.Exists(dir) &&
                    File.Exists(Path.Combine(dir, HandTrackerScriptName)))
                {
                    return Path.GetFullPath(dir);
                }
            }

            foreach (string dir in candidates)
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    return Path.GetFullPath(dir);
                }
            }

            return null;
        }

        private static string ResolvePythonExecutable(string backendDir, string requiredModule, out bool isPyLauncher)
        {
            isPyLauncher = false;
            List<string> candidates = BuildOrderedPythonCandidates(backendDir);

            string firstWorkingFallback = null;
            bool firstWorkingIsPy = false;

            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (string.IsNullOrEmpty(candidate) || !File.Exists(candidate)) continue;

                bool candidateIsPy = string.Equals(Path.GetFileName(candidate), "py.exe", StringComparison.OrdinalIgnoreCase);
                if (!ProbePythonCandidate(candidate, candidateIsPy, requiredModule, out bool hasModule))
                {
                    continue;
                }

                if (hasModule)
                {
                    isPyLauncher = candidateIsPy;
                    return candidate;
                }

                if (firstWorkingFallback == null)
                {
                    firstWorkingFallback = candidate;
                    firstWorkingIsPy = candidateIsPy;
                }
            }

            if (firstWorkingFallback != null)
            {
                isPyLauncher = firstWorkingIsPy;
                return firstWorkingFallback;
            }

            return null;
        }

        private static List<string> BuildOrderedPythonCandidates(string backendDir)
        {
            List<string> list = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddCandidate(string path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                string normalized = path.Trim().Trim('"');
                try
                {
                    if (Path.IsPathRooted(normalized))
                    {
                        normalized = Path.GetFullPath(normalized);
                    }
                }
                catch { }
                if (seen.Add(normalized))
                {
                    list.Add(normalized);
                }
            }

            string projectRoot = Directory.GetParent(backendDir)?.FullName;
            string unityRoot = Directory.GetParent(Application.dataPath)?.FullName;
            string workspaceRoot = !string.IsNullOrEmpty(projectRoot) ? Directory.GetParent(projectRoot)?.FullName : null;

            // 1. Project virtual environments
            string[] venvBases = { projectRoot, unityRoot, workspaceRoot };
            foreach (string baseDir in venvBases)
            {
                if (string.IsNullOrEmpty(baseDir)) continue;
                AddCandidate(Path.Combine(baseDir, ".venv", "Scripts", "python.exe"));
                AddCandidate(Path.Combine(baseDir, "backend", ".venv", "Scripts", "python.exe"));
                AddCandidate(Path.Combine(baseDir, "venv", "Scripts", "python.exe"));
            }
            AddCandidate(Path.Combine(backendDir, ".venv", "Scripts", "python.exe"));
            AddCandidate(Path.Combine(backendDir, "venv", "Scripts", "python.exe"));

            // 2. Configured HoloMedProcessController.pythonExecutablePath in the scene
            HoloMedProcessController sceneCtrl = UnityEngine.Object.FindAnyObjectByType<HoloMedProcessController>();
            if (sceneCtrl != null && !string.IsNullOrWhiteSpace(sceneCtrl.PythonExecutablePath))
            {
                string configured = sceneCtrl.PythonExecutablePath.Trim();
                if (!string.Equals(configured, "python", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(configured, "python3", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Path.IsPathRooted(configured) && !string.IsNullOrEmpty(projectRoot))
                    {
                        AddCandidate(Path.Combine(projectRoot, configured));
                    }
                    AddCandidate(configured);
                }
            }

            // 3. Local uv Python installs under %APPDATA%\uv\python\
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(appData))
            {
                string uvPythonRoot = Path.Combine(appData, "uv", "python");
                if (Directory.Exists(uvPythonRoot))
                {
                    string[] uvDirs = Directory.GetDirectories(uvPythonRoot);
                    Array.Sort(uvDirs, CompareUvPythonDirectories);
                    foreach (string dir in uvDirs)
                    {
                        AddCandidate(Path.Combine(dir, "python.exe"));
                    }
                }
            }

            // 4. python.exe and py.exe on PATH
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] pathDirs = pathEnv.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string dir in pathDirs)
            {
                AddCandidate(Path.Combine(dir.Trim(), "python.exe"));
            }
            foreach (string dir in pathDirs)
            {
                AddCandidate(Path.Combine(dir.Trim(), "py.exe"));
            }

            return list;
        }

        private static int CompareUvPythonDirectories(string a, string b)
        {
            int scoreA = ScoreUvDirectoryName(Path.GetFileName(a));
            int scoreB = ScoreUvDirectoryName(Path.GetFileName(b));
            if (scoreA != scoreB) return scoreB.CompareTo(scoreA);
            return string.Compare(b, a, StringComparison.OrdinalIgnoreCase);
        }

        private static int ScoreUvDirectoryName(string folderName)
        {
            if (string.IsNullOrEmpty(folderName)) return 0;
            bool isPre = folderName.IndexOf("rc", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         folderName.IndexOf("a", StringComparison.OrdinalIgnoreCase) >= 0 && folderName.IndexOf("3.15", StringComparison.OrdinalIgnoreCase) >= 0;
            int score = isPre ? 0 : 100;
            if (folderName.IndexOf("3.12", StringComparison.OrdinalIgnoreCase) >= 0) score += 40;
            else if (folderName.IndexOf("3.11", StringComparison.OrdinalIgnoreCase) >= 0) score += 30;
            else if (folderName.IndexOf("3.10", StringComparison.OrdinalIgnoreCase) >= 0) score += 20;
            return score;
        }

        private static bool IsSafeModuleIdentifier(string moduleName)
        {
            if (string.IsNullOrEmpty(moduleName)) return false;
            for (int i = 0; i < moduleName.Length; i++)
            {
                char ch = moduleName[i];
                if (!char.IsLetterOrDigit(ch) && ch != '_' && ch != '.')
                {
                    return false;
                }
            }
            return true;
        }

        private static bool ProbePythonCandidate(string exePath, bool isPyLauncher, string requiredModule, out bool hasModule)
        {
            hasModule = false;
            try
            {
                if (!string.IsNullOrEmpty(requiredModule) && !IsSafeModuleIdentifier(requiredModule))
                {
                    return false;
                }
                string checkCode = string.IsNullOrEmpty(requiredModule)
                    ? "import sys; print('OK')"
                    : $"import importlib.util, sys; sys.stdout.write('MOD_OK' if importlib.util.find_spec('{requiredModule}') else 'MOD_MISSING')";

                string args = isPyLauncher ? $"-3 -c \"{checkCode}\"" : $"-c \"{checkCode}\"";

                using (Process probe = new Process())
                {
                    probe.StartInfo = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = args,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    if (!probe.Start()) return false;
                    if (!probe.WaitForExit(2000))
                    {
                        try { probe.Kill(); } catch { }
                        return false;
                    }
                    if (probe.ExitCode != 0) return false;

                    string output = probe.StandardOutput.ReadToEnd();
                    hasModule = output != null && output.IndexOf("MOD_OK", StringComparison.Ordinal) >= 0;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void PumpMainThreadLogs()
        {
            while (MainThreadLogQueue.TryDequeue(out Action logAction))
            {
                try
                {
                    logAction?.Invoke();
                }
                catch { }
            }
        }

        private static bool IsWindowsPlatform()
        {
            return Environment.OSVersion.Platform == PlatformID.Win32NT ||
                   Application.platform == RuntimePlatform.WindowsEditor;
        }

        private static int SafeGetPid(Process proc)
        {
            try { return proc != null ? proc.Id : -1; } catch { return -1; }
        }

        private static int SafeGetExitCode(Process proc)
        {
            try { return proc != null && proc.HasExited ? proc.ExitCode : -1; } catch { return -1; }
        }
    }
}
