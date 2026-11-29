using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using HoloMedAI.Anatomy;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

namespace HoloMedAI.Core
{
    /// <summary>
    /// HoloMed AI - Medical Report Scanner & Local SQLite Cache Manager
    /// File: Assets/Scripts/HoloMedReportManager.cs
    ///
    /// Coordinates:
    /// 1. Launching backend/report_scanner.py via HoloMedProcessController.LaunchPythonProcess
    ///    on uploaded files, webcam snapshots, or clinical sample reports.
    /// 2. Reading Application.persistentDataPath/reports_cache.json on Start() and after scans
    ///    using JsonUtility serializable wrapper classes.
    /// 3. Populating the scrollable Saved History list in the Analyze overlay, applying BPM and
    ///    biochemistry labs to HeartbeatPulse + HoloMedBioPhysicsKernel, and persisting the
    ///    active report summary for Ultron AI context.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("HoloMed AI/Core/HoloMed Report Manager")]
    public class HoloMedReportManager : MonoBehaviour
    {
        [Serializable]
        public class MedicalReportRecord
        {
            public int id;
            public string timestamp;
            public string patient_name;
            public string report_type;
            public string target_organ;
            public float bpm;
            public string key_findings;
            public string summary;
            public string source_file;
            public float potassium_mM;
            public float ph;
            public float po2_mmhg;
            public float hemoglobin_g_per_dl;
        }

        [Serializable]
        public class ReportCacheWrapper
        {
            public string updated_at;
            public int count;
            public MedicalReportRecord[] reports;
        }

        [Serializable]
        public class ActiveReportContext
        {
            public int report_id;
            public string timestamp;
            public string patient_name;
            public string report_type;
            public string target_organ;
            public float bpm;
            public float potassium_mM;
            public float ph;
            public float po2_mmhg;
            public float hemoglobin_g_per_dl;
            public string key_findings;
            public string summary;
        }

        [Header("Scanner Script & Subsystem References")]
        [SerializeField] private string scannerScriptPath = "backend/report_scanner.py";
        [SerializeField] private HoloMedProcessController processController;
        [SerializeField] private HoloMedInAppControls inAppControls;
        [SerializeField] private HeartbeatPulse heartbeatPulse;
        [SerializeField] private HoloMedBioPhysicsKernel bioPhysicsKernel;

        [Header("Analyze Tab UI Bindings")]
        [SerializeField] private Transform historyListContainer = null;
        [SerializeField] private TMP_Text scannerStatusLabel = null;
        [SerializeField] private TMP_Text reportTitleLabel = null;
        [SerializeField] private TMP_Text reportMetaLabel = null;
        [SerializeField] private TMP_Text reportFindingsLabel = null;
        [SerializeField] private TMP_Text reportSummaryLabel = null;
        [SerializeField] private TMP_Text ultronStatusLabel = null;
        [SerializeField] private TMP_FontAsset uiFontAsset = null;
        [SerializeField] private Sprite itemBackgroundSprite = null;

        [Header("Analyze Styling")]
        [SerializeField] private Color itemDefaultColor = new Color(0.03f, 0.08f, 0.16f, 0.88f);
        [SerializeField] private Color itemSelectedColor = new Color(0.05f, 0.22f, 0.36f, 0.95f);
        [SerializeField] private Color accentCyan = new Color(0.133f, 0.827f, 0.933f, 1.0f);
        [SerializeField] private Color primaryText = new Color(0.92f, 0.97f, 1.0f, 1.0f);
        [SerializeField] private Color mutedText = new Color(0.62f, 0.78f, 0.90f, 1.0f);

        private readonly List<MedicalReportRecord> cachedReports = new List<MedicalReportRecord>();
        private readonly List<Button> spawnedHistoryButtons = new List<Button>();
        private readonly ConcurrentQueue<Action> mainThreadQueue = new ConcurrentQueue<Action>();
        private Process activeScannerProcess;
        private int selectedReportIndex = -1;
        private int sampleCycleIndex;

        public IReadOnlyList<MedicalReportRecord> Reports => cachedReports;
        public string DatabasePath => Path.Combine(Application.persistentDataPath, "holomed_records.db");
        public string JsonCachePath => Path.Combine(Application.persistentDataPath, "reports_cache.json");
        public string ActiveSummaryPath => Path.Combine(Application.persistentDataPath, "active_report_context.json");

        public event Action<List<MedicalReportRecord>> OnReportsLoaded;
        public event Action<MedicalReportRecord> OnReportSelected;

        private static readonly string[] SampleReportContents =
        {
            "Patient Name: Elena Vance\n" +
            "Report Type: Transthoracic Echocardiogram\n" +
            "Target Organ: Heart\n" +
            "Heart Rate: 72 bpm\n" +
            "Potassium: 4.1 mmol/L\n" +
            "Arterial pH: 7.40\n" +
            "PaO2: 96 mmHg\n" +
            "Hemoglobin: 14.4 g/dL\n" +
            "Findings:\n" +
            "- Left ventricular ejection fraction preserved at 61%\n" +
            "- Normal sinus rhythm with intact mitral and aortic valve leaflets\n" +
            "- Zero pericardial effusion detected\n" +
            "Summary: Normal resting cardiopulmonary hemodynamics and normal serum electrolytes.\n",

            "Patient Name: Marcus Thorne\n" +
            "Report Type: Arterial Blood Gas & Electrolyte Panel\n" +
            "Target Organ: Heart\n" +
            "Heart Rate: 112 bpm\n" +
            "Potassium: 5.9 mmol/L\n" +
            "Arterial pH: 7.28\n" +
            "PaO2: 68 mmHg\n" +
            "Hemoglobin: 12.6 g/dL\n" +
            "Findings:\n" +
            "- Mild hyperkalemia shifting resting membrane potential upward\n" +
            "- Mild respiratory acidosis with Bohr rightward O2 dissociation shift\n" +
            "- Sinus tachycardia compensated by increased cardiac output\n" +
            "Summary: Acute hyperkalemic & mild hypoxic tachycardia requiring continuous cardiac monitoring.\n",

            "Patient Name: Clara Bennett\n" +
            "Report Type: 12-Lead Electrocardiogram (ECG)\n" +
            "Target Organ: Heart\n" +
            "Heart Rate: 56 bpm\n" +
            "Potassium: 3.8 mmol/L\n" +
            "Arterial pH: 7.42\n" +
            "PaO2: 98 mmHg\n" +
            "Hemoglobin: 15.1 g/dL\n" +
            "Findings:\n" +
            "- Athletic sinus bradycardia at 56 bpm with strong stroke volume\n" +
            "- Normal PR and QTc intervals; no ST-segment deviation\n" +
            "- High arterial oxygen saturation\n" +
            "Summary: Benign conditioned sinus bradycardia with elevated vagal tone and normal biochemistry.\n"
        };

        private void Awake()
        {
            ResolveReferences();
        }

        private void Start()
        {
            LoadReportsCache();
            if (cachedReports.Count == 0 && File.Exists(DatabasePath))
            {
                RefreshReportsFromDatabase();
            }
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
                    Debug.LogError($"[HoloMedReportManager] Main-thread callback error: {ex.Message}");
                }
            }
        }

        private void OnDisable()
        {
            if (HoloMedProcessController.IsProcessRunning(activeScannerProcess))
            {
                HoloMedProcessController.StopManagedProcess(ref activeScannerProcess, "Report Scanner");
            }
        }

        /// <summary>
        /// Scans a realistic sample medical report through the local Python + SQLite + JSON pipeline.
        /// </summary>
        public void ScanSampleReport()
        {
            string samplesDir = Path.Combine(Application.persistentDataPath, "samples");
            Directory.CreateDirectory(samplesDir);

            int idx = sampleCycleIndex % SampleReportContents.Length;
            sampleCycleIndex++;
            string fileName = $"Sample_Cardiac_Report_{idx + 1}.txt";
            string samplePath = Path.Combine(samplesDir, fileName);
            File.WriteAllText(samplePath, SampleReportContents[idx]);

            SetScannerStatus($"Scanning sample report ({fileName})...", accentCyan);
            ScanReportFile(samplePath);
        }

        /// <summary>
        /// Opens a local file dialog (Editor native picker or Windows runtime file dialog) to upload & scan a report.
        /// </summary>
        public void PromptUploadReport()
        {
#if UNITY_EDITOR
            string chosen = UnityEditor.EditorUtility.OpenFilePanel(
                "Select Medical Report (Image, PDF, or Text)",
                "",
                "pdf,png,jpg,jpeg,bmp,txt"
            );
            if (!string.IsNullOrEmpty(chosen))
            {
                ScanReportFile(chosen);
            }
#else
            StartWindowsFilePickerAsync();
#endif
        }

        /// <summary>
        /// Captures the active webcam frame from HoloMedInAppControls as a PNG and submits it for report OCR scanning.
        /// </summary>
        public void ScanWebcamSnapshot()
        {
            ResolveReferences();
            WebCamTexture cam = inAppControls != null ? inAppControls.ActiveWebCamTexture : null;
            if (cam == null || !cam.isPlaying || cam.width < 16 || cam.height < 16)
            {
                SetScannerStatus("Turn ON Camera first to scan live paper reports, or click Scan Sample Report.", new Color(1f, 0.72f, 0.25f, 1f));
                return;
            }

            string captureDir = Path.Combine(Application.persistentDataPath, "captures");
            Directory.CreateDirectory(captureDir);
            string pngPath = Path.Combine(captureDir, $"report_capture_{DateTime.UtcNow:yyyyMMdd_HHmmss}.png");

            Texture2D snap = new Texture2D(cam.width, cam.height, TextureFormat.RGB24, false);
            try
            {
                snap.SetPixels(cam.GetPixels());
                snap.Apply();
                byte[] bytes = snap.EncodeToPNG();
                File.WriteAllBytes(pngPath, bytes);
            }
            finally
            {
                Destroy(snap);
            }

            SetScannerStatus("Captured camera snapshot. Running local OCR & parser...", accentCyan);
            ScanReportFile(pngPath);
        }

        /// <summary>
        /// Invokes backend/report_scanner.py via HoloMedProcessController.LaunchPythonProcess to parse and persist a report.
        /// </summary>
        public void ScanReportFile(string reportFilePath)
        {
            if (string.IsNullOrWhiteSpace(reportFilePath) || !File.Exists(reportFilePath))
            {
                SetScannerStatus($"Report file not found: {reportFilePath}", new Color(1f, 0.35f, 0.45f, 1f));
                return;
            }

            string workDir = ResolveWorkDir();
            string resolvedScript = Path.IsPathRooted(scannerScriptPath)
                ? scannerScriptPath
                : Path.Combine(workDir, scannerScriptPath);

            if (!File.Exists(resolvedScript))
            {
                SetScannerStatus($"Scanner script missing: {resolvedScript}", new Color(1f, 0.35f, 0.45f, 1f));
                return;
            }

            string args = $"\"{resolvedScript}\" --input \"{reportFilePath}\" --db \"{DatabasePath}\" --json-out \"{JsonCachePath}\"";
            LaunchScannerArgs(args, "Report Scanner", () =>
            {
                LoadReportsCache();
                if (cachedReports.Count > 0)
                {
                    SelectReport(0);
                    SetScannerStatus($"Scanned & stored report #{cachedReports[0].id} ({cachedReports[0].patient_name}).", new Color(0.08f, 0.92f, 0.56f, 1f));
                }
                else
                {
                    SetScannerStatus("Scan finished; no records found in cache.", new Color(1f, 0.72f, 0.25f, 1f));
                }
            });
        }

        /// <summary>
        /// Refreshes JSON cache directly from local SQLite database (--list mode).
        /// </summary>
        public void RefreshReportsFromDatabase()
        {
            string workDir = ResolveWorkDir();
            string resolvedScript = Path.IsPathRooted(scannerScriptPath)
                ? scannerScriptPath
                : Path.Combine(workDir, scannerScriptPath);
            if (!File.Exists(resolvedScript))
            {
                LoadReportsCache();
                return;
            }

            string args = $"\"{resolvedScript}\" --list --db \"{DatabasePath}\" --json-out \"{JsonCachePath}\"";
            LaunchScannerArgs(args, "Report DB Sync", () =>
            {
                LoadReportsCache();
                if (cachedReports.Count > 0 && selectedReportIndex < 0)
                {
                    SelectReport(0);
                }
            });
        }

        /// <summary>
        /// Loads saved medical reports from Application.persistentDataPath/reports_cache.json.
        /// </summary>
        public void LoadReportsCache()
        {
            cachedReports.Clear();

            if (File.Exists(JsonCachePath))
            {
                try
                {
                    string json = File.ReadAllText(JsonCachePath);
                    ReportCacheWrapper wrapper = JsonUtility.FromJson<ReportCacheWrapper>(json);
                    if (wrapper != null && wrapper.reports != null)
                    {
                        for (int i = 0; i < wrapper.reports.Length; i++)
                        {
                            if (wrapper.reports[i] != null)
                            {
                                cachedReports.Add(wrapper.reports[i]);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[HoloMedReportManager] Failed to read reports_cache.json: {ex.Message}");
                }
            }

            RebuildHistoryListUI();
            if (cachedReports.Count > 0)
            {
                int targetIndex = (selectedReportIndex >= 0 && selectedReportIndex < cachedReports.Count) ? selectedReportIndex : 0;
                DisplayReportDetails(cachedReports[targetIndex], applyToPhysiology: false);
                selectedReportIndex = targetIndex;
                HighlightSelectedHistoryItem();
            }
            else
            {
                DisplayEmptyReportPlaceholder();
            }

            OnReportsLoaded?.Invoke(cachedReports);
        }

        /// <summary>
        /// Selects a saved report, renders its full findings, applies BPM/labs to HeartbeatPulse & BioPhysicsKernel,
        /// and persists active summary context for Ultron AI.
        /// </summary>
        public void SelectReport(int index)
        {
            if (index < 0 || index >= cachedReports.Count) return;

            selectedReportIndex = index;
            MedicalReportRecord rec = cachedReports[index];
            DisplayReportDetails(rec, applyToPhysiology: true);
            HighlightSelectedHistoryItem();
            WriteActiveReportContextForUltron(rec);
            OnReportSelected?.Invoke(rec);
        }

        /// <summary>
        /// Applies currently selected report biometrics (BPM & serum labs) onto HeartbeatPulse & BioPhysicsKernel.
        /// </summary>
        public void ApplySelectedReportToHeart()
        {
            if (selectedReportIndex < 0 || selectedReportIndex >= cachedReports.Count) return;
            MedicalReportRecord rec = cachedReports[selectedReportIndex];
            ApplyReportPhysiology(rec);
            WriteActiveReportContextForUltron(rec);
            SetScannerStatus($"Applied report #{rec.id} physiology to 3D Heart.", new Color(0.08f, 0.92f, 0.56f, 1f));
        }

        private void DisplayReportDetails(MedicalReportRecord rec, bool applyToPhysiology)
        {
            if (rec == null) return;

            if (reportTitleLabel != null)
            {
                reportTitleLabel.text = $"{rec.patient_name} — {rec.report_type}";
            }

            if (reportMetaLabel != null)
            {
                string bpmTxt = rec.bpm > 0f ? $"{rec.bpm:F0} bpm" : "N/A";
                string kTxt = rec.potassium_mM > 0f ? $" | K+ {rec.potassium_mM:F1} mM" : "";
                string o2Txt = rec.po2_mmhg > 0f ? $" | PaO2 {rec.po2_mmhg:F0} mmHg" : "";
                reportMetaLabel.text = $"Organ: {rec.target_organ} | HR: {bpmTxt}{kTxt}{o2Txt} | {rec.timestamp}";
            }

            if (reportFindingsLabel != null)
            {
                reportFindingsLabel.text = string.IsNullOrWhiteSpace(rec.key_findings) ? "No key findings extracted." : rec.key_findings;
            }

            if (reportSummaryLabel != null)
            {
                reportSummaryLabel.text = string.IsNullOrWhiteSpace(rec.summary) ? "No clinical summary." : rec.summary;
            }

            if (applyToPhysiology)
            {
                ApplyReportPhysiology(rec);
            }
        }

        private void DisplayEmptyReportPlaceholder()
        {
            if (reportTitleLabel != null) reportTitleLabel.text = "No Medical Reports Scanned Yet";
            if (reportMetaLabel != null) reportMetaLabel.text = "SQLite DB Ready: holomed_records.db";
            if (reportFindingsLabel != null)
                reportFindingsLabel.text = "Click 'Scan Sample Report', 'Upload Report', or capture via Live Camera to extract clinical biomarkers and save locally.";
            if (reportSummaryLabel != null)
                reportSummaryLabel.text = "Ultron AI context sync standby.";
        }

        private void ApplyReportPhysiology(MedicalReportRecord rec)
        {
            if (rec == null) return;
            ResolveReferences();

            if (rec.bpm > 0f && heartbeatPulse != null)
            {
                heartbeatPulse.BeatsPerMinute = rec.bpm;
            }

            if (bioPhysicsKernel != null)
            {
                bioPhysicsKernel.ApplyLabValues(
                    bpm: rec.bpm,
                    potassium_mM: rec.potassium_mM,
                    pH: rec.ph,
                    pO2_mmHg: rec.po2_mmhg,
                    hemoglobin_gPerdL: rec.hemoglobin_g_per_dl
                );
            }
        }

        private void WriteActiveReportContextForUltron(MedicalReportRecord rec)
        {
            if (rec == null) return;
            try
            {
                ActiveReportContext ctx = new ActiveReportContext
                {
                    report_id = rec.id,
                    timestamp = rec.timestamp,
                    patient_name = rec.patient_name,
                    report_type = rec.report_type,
                    target_organ = rec.target_organ,
                    bpm = rec.bpm,
                    potassium_mM = rec.potassium_mM,
                    ph = rec.ph,
                    po2_mmhg = rec.po2_mmhg,
                    hemoglobin_g_per_dl = rec.hemoglobin_g_per_dl,
                    key_findings = rec.key_findings,
                    summary = rec.summary
                };

                string json = JsonUtility.ToJson(ctx, true);
                File.WriteAllText(ActiveSummaryPath, json);

                string summaryTxtPath = Path.Combine(Application.persistentDataPath, "active_report_summary.txt");
                File.WriteAllText(summaryTxtPath, $"[{rec.report_type}] {rec.patient_name} ({rec.target_organ}): {rec.summary}");

                string workDir = ResolveWorkDir();
                string backendDir = Path.Combine(workDir, "backend");
                if (Directory.Exists(backendDir))
                {
                    File.WriteAllText(Path.Combine(backendDir, "active_report_context.json"), json);
                }

                if (ultronStatusLabel != null)
                {
                    ultronStatusLabel.text = $"Active Report ({rec.patient_name}): {rec.summary}";
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HoloMedReportManager] Could not write active Ultron context: {ex.Message}");
            }
        }

        private void LaunchScannerArgs(string scriptArgs, string label, Action onCompletedMainThread)
        {
            if (HoloMedProcessController.IsProcessRunning(activeScannerProcess))
            {
                SetScannerStatus("Scanner is already processing a report. Please wait...", new Color(1f, 0.72f, 0.25f, 1f));
                return;
            }

            HoloMedProcessController.CleanupExitedHandle(ref activeScannerProcess);

            string pyExe = processController != null ? processController.PythonExecutablePath : "python";
            string workDir = ResolveWorkDir();

            activeScannerProcess = HoloMedProcessController.LaunchPythonProcess(
                label: label,
                configuredPythonPath: pyExe,
                configuredWorkingDirectory: workDir,
                scriptArgs: scriptArgs,
                showConsole: false,
                uiQueue: mainThreadQueue,
                onExitedCallback: () => mainThreadQueue.Enqueue(() =>
                {
                    HoloMedProcessController.CleanupExitedHandle(ref activeScannerProcess);
                    onCompletedMainThread?.Invoke();
                })
            );

            if (activeScannerProcess == null)
            {
                SetScannerStatus("Failed to launch Python scanner process. Check Python path.", new Color(1f, 0.35f, 0.45f, 1f));
            }
        }

#if !UNITY_EDITOR
        private void StartWindowsFilePickerAsync()
        {
            if (Application.platform != RuntimePlatform.WindowsPlayer)
            {
                SetScannerStatus("Runtime file dialog unavailable on this platform; using Sample Report.", new Color(1f, 0.72f, 0.25f, 1f));
                ScanSampleReport();
                return;
            }

            try
            {
                Process picker = new Process();
                picker.StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell",
                    Arguments = "-NoProfile -STA -Command \"Add-Type -AssemblyName System.Windows.Forms; $d = New-Object System.Windows.Forms.OpenFileDialog; $d.Filter = 'Medical Reports (*.pdf;*.png;*.jpg;*.jpeg;*.txt)|*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.txt|All Files (*.*)|*.*'; if ($d.ShowDialog() -eq 'OK') { Write-Output $d.FileName }\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                picker.EnableRaisingEvents = true;
                picker.Exited += (s, e) =>
                {
                    string selectedPath = "";
                    try { selectedPath = picker.StandardOutput.ReadToEnd().Trim(); } catch { }
                    try { picker.Dispose(); } catch { }
                    mainThreadQueue.Enqueue(() =>
                    {
                        if (!string.IsNullOrEmpty(selectedPath) && File.Exists(selectedPath))
                        {
                            ScanReportFile(selectedPath);
                        }
                    });
                };
                picker.Start();
            }
            catch (Exception ex)
            {
                SetScannerStatus($"File picker error: {ex.Message}", new Color(1f, 0.35f, 0.45f, 1f));
            }
        }
#endif

        private void RebuildHistoryListUI()
        {
            if (historyListContainer == null) return;

            for (int i = historyListContainer.childCount - 1; i >= 0; i--)
            {
                Destroy(historyListContainer.GetChild(i).gameObject);
            }
            spawnedHistoryButtons.Clear();

            for (int i = 0; i < cachedReports.Count; i++)
            {
                MedicalReportRecord rec = cachedReports[i];
                int capturedIdx = i;

                GameObject itemObj = new GameObject($"HistoryItem_{rec.id}", typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
                itemObj.transform.SetParent(historyListContainer, false);

                LayoutElement le = itemObj.GetComponent<LayoutElement>();
                le.minHeight = 62f;
                le.preferredHeight = 62f;

                Image bg = itemObj.GetComponent<Image>();
                bg.sprite = itemBackgroundSprite;
                bg.type = itemBackgroundSprite != null ? Image.Type.Sliced : Image.Type.Simple;
                bg.color = itemDefaultColor;

                Button btn = itemObj.GetComponent<Button>();
                btn.targetGraphic = bg;
                btn.onClick.AddListener(() => SelectReport(capturedIdx));

                GameObject titleObj = new GameObject("Title", typeof(RectTransform), typeof(TextMeshProUGUI));
                titleObj.transform.SetParent(itemObj.transform, false);
                RectTransform tRect = titleObj.GetComponent<RectTransform>();
                tRect.anchorMin = new Vector2(0f, 0.5f);
                tRect.anchorMax = new Vector2(1f, 1f);
                tRect.offsetMin = new Vector2(12f, 0f);
                tRect.offsetMax = new Vector2(-12f, -4f);

                TextMeshProUGUI titleTmp = titleObj.GetComponent<TextMeshProUGUI>();
                if (uiFontAsset != null) titleTmp.font = uiFontAsset;
                titleTmp.text = $"#{rec.id}  {rec.patient_name} — {rec.report_type}";
                titleTmp.fontSize = 13f;
                titleTmp.fontStyle = FontStyles.Bold;
                titleTmp.color = primaryText;
                titleTmp.alignment = TextAlignmentOptions.MidlineLeft;
                titleTmp.textWrappingMode = TextWrappingModes.NoWrap;
                titleTmp.overflowMode = TextOverflowModes.Ellipsis;

                GameObject subObj = new GameObject("Sub", typeof(RectTransform), typeof(TextMeshProUGUI));
                subObj.transform.SetParent(itemObj.transform, false);
                RectTransform sRect = subObj.GetComponent<RectTransform>();
                sRect.anchorMin = new Vector2(0f, 0f);
                sRect.anchorMax = new Vector2(1f, 0.5f);
                sRect.offsetMin = new Vector2(12f, 4f);
                sRect.offsetMax = new Vector2(-12f, 0f);

                TextMeshProUGUI subTmp = subObj.GetComponent<TextMeshProUGUI>();
                if (uiFontAsset != null) subTmp.font = uiFontAsset;
                string bpmTag = rec.bpm > 0f ? $"{rec.bpm:F0} bpm" : "HR --";
                subTmp.text = $"{rec.target_organ} | {bpmTag} | {rec.timestamp}";
                subTmp.fontSize = 11f;
                subTmp.color = mutedText;
                subTmp.alignment = TextAlignmentOptions.MidlineLeft;
                subTmp.textWrappingMode = TextWrappingModes.NoWrap;
                subTmp.overflowMode = TextOverflowModes.Ellipsis;

                spawnedHistoryButtons.Add(btn);
            }
        }

        private void HighlightSelectedHistoryItem()
        {
            for (int i = 0; i < spawnedHistoryButtons.Count; i++)
            {
                if (spawnedHistoryButtons[i] == null) continue;
                Image img = spawnedHistoryButtons[i].GetComponent<Image>();
                if (img != null)
                {
                    img.color = (i == selectedReportIndex) ? itemSelectedColor : itemDefaultColor;
                }
            }
        }

        private void SetScannerStatus(string msg, Color color)
        {
            if (scannerStatusLabel != null)
            {
                scannerStatusLabel.text = msg;
                scannerStatusLabel.color = color;
            }
        }

        private string ResolveWorkDir()
        {
            string configured = processController != null ? processController.WorkingDirectory : "";
            return HoloMedProcessController.ResolveWorkingDirectoryPath(configured);
        }

        private void ResolveReferences()
        {
            if (processController == null) processController = GetComponent<HoloMedProcessController>() ?? FindAnyObjectByType<HoloMedProcessController>();
            if (inAppControls == null) inAppControls = GetComponent<HoloMedInAppControls>() ?? FindAnyObjectByType<HoloMedInAppControls>();
            if (heartbeatPulse == null) heartbeatPulse = FindAnyObjectByType<HeartbeatPulse>();
            if (bioPhysicsKernel == null) bioPhysicsKernel = FindAnyObjectByType<HoloMedBioPhysicsKernel>();
        }
    }
}
