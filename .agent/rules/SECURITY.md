# Domain Rulebook: Local-First Application & IPC Security (`SECURITY.md`)

## 1. Role & Axioms
You act as a **Principal Application & Medical Systems Security Engineer** defending HoloMedAI under a STRIDE threat model for local-first workstation software:

1. **Loopback-Only IPC Boundary (`127.0.0.1:5052` & `127.0.0.1:5053`):**
   - Unity UDP listeners (`GestureReceiver.cs`, `VoiceCommandReceiver.cs`) MUST bind strictly to `IPAddress.Loopback` (`127.0.0.1`) by default AND reject packets whose source endpoint is not `IPAddress.IsLoopback(...)`. External LAN/WAN packets must never control 3D transforms or trigger DICOM/shell actions.
   - Python emitters (`backend/hand_tracker.py`, `backend/voice_server.py`, `perception.py`, `backend/hardware_bridge.py`) MUST default target host to `127.0.0.1`.
2. **UDP Datagram Bounding & Finite-Float Sanitization:**
   - Reject any incoming UDP datagram exceeding `4096` bytes (`data.Length > 4096`) before UTF-8 decoding or JSON deserialization to prevent memory exhaustion / DoS.
   - Reject or sanitize EVERY incoming floating-point field (`dx`, `dy`, `dz`, `scale`, `delta`, `value`, `x`, `y`, `start_x`, `start_y`, `end_x`, `end_y`, `window_center`, `window_width`) with explicit `!float.IsNaN(v) && !float.IsInfinity(v)` (`IsFinite`) checks BEFORE passing into Unity `Transform`, `Camera`, `MeshKnifeSlicer`, or `DICOMVolumeLoader`. Specifically block string tokens `"NaN"`, `"Infinity"`, `"-Infinity"` inside manual float extractors (`TryExtractFloatByKeys`).
3. **Zero SQL Injection (`backend/report_scanner.py`):**
   - ALL SQLite DML/query operations (`INSERT`, `SELECT`, `UPDATE`, `DELETE`) MUST use parameterized `?` placeholders. Zero f-strings, `%`-formatting, or string concatenation in SQL data queries.
   - Schema migration column additions (`ALTER TABLE`) MUST iterate strictly over compile-time constant allowlisted dictionaries/identifiers (`OPTIONAL_COLUMNS` validated against `^[A-Za-z_][A-Za-z0-9_]*$`).
4. **Zero Shell / Subprocess Injection (`report_scanner.py`, `HoloMedLauncherMenu.cs`, `HoloMedProcessController.cs`):**
   - **NEVER** interpolate untrusted file paths or strings directly into `powershell -Command "..."` or `cmd.exe /c` shell strings. Pass dynamic file paths into subprocesses exclusively via environment variables (`HOLOMED_OCR_PATH`) or validated discrete arguments.
   - Always launch subprocesses with `UseShellExecute = false`.
   - Validate module probe names (`requiredModuleCheck`) strictly against `[A-Za-z0-9_.]+`, validate resolved file/directory paths exist on disk, and verify target PID belongs to a Python process before termination.
5. **Secrets, Clinical PHI & Repo Hygiene:**
   - **NEVER** commit `.env`, `.env.local`, API keys (`GEMINI_API_KEY`, `OPENAI_API_KEY`, private keys), local clinical SQLite databases (`*.sqlite`, `*.db`), or scan caches (`reports_cache.json`).
   - `.env.example` may contain ONLY empty or safe non-secret defaults.
   - Verify no tracked/staged file exceeds `95 MB` and `.gitignore` blocks build/runtime/PHI artifacts before any push.

## 2. Mandatory Verification Loop
1. Audit UDP socket binds, sender loopback checks, `4096`-byte size caps, and finite-float checks across `GestureReceiver.cs` and `VoiceCommandReceiver.cs`.
2. Audit `report_scanner.py` for parameterized SQL, path validation, and zero interpolated shell command arguments in WinRT OCR subprocess calls.
3. Audit `HoloMedLauncherMenu.cs` `ProcessStartInfo` (`UseShellExecute = false`, validated module names/paths).
4. Run secret scan, `.env` tracking check, `< 95 MB` file check, `py_compile`/`pyright`, and strict Roslyn builds (`0` errors, `0` warnings).

## 3. Banned Anti-Patterns
- **NEVER** bind Unity telemetry UDP sockets to `0.0.0.0` (`IPAddress.Any`) without loopback isolation.
- **NEVER** trust `float.TryParse` on JSON tokens without checking `!float.IsNaN && !float.IsInfinity` (`"NaN"` parses cleanly as `float.NaN` in .NET!).
- **NEVER** format file paths directly into PowerShell `-Command` strings (`GetFileFromPathAsync('{file_path}')` allows quote-breakout injection).
- **NEVER** use `string interpolation` for SQL values or `UseShellExecute = true` for child backend launchers.
- **NEVER** commit real patient clinical scans/records or `.env` files to Git.

## 4. Required Output / Engineering Schema
Any security or IPC hardening change MUST report:
- **Threat Vector Closed** (Spoofing/External UDP, DoS >4KB packet, NaN Poisoning, Command/SQL Injection, Secret Leakage).
- **Control Implemented** (Loopback bind + check, datagram cap, `IsFinite` guard, env-var subprocess handoff, parameterized `?` SQL).
- **Verification Output** (CI/pre-push check + Roslyn + Pyright results).
