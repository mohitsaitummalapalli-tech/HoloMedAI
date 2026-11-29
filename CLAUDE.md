# HoloMedAI Workspace Rules

## Architecture & Pipeline
- **Unity Project (`HoloMedAI/`):** Unity 6 (`6000.5.9f1`, `.NET Standard 2.1`) with Universal Render Pipeline (URP), `Custom/CrossSectionHeart` shader, and Unity UI / TextMeshPro (`TMPro`).
- **Python Backend (`backend/`, `main.py`, `perception.py`, `python/holomed/`):**
  - **Hand Tracking (UDP `5052`):** OpenCV + MediaPipe hand tracker (`backend/hand_tracker.py`, `perception.py`, `main.py --mode vision`) received on the Unity side by `GestureReceiver.cs`.
  - **Voice / Ultron (UDP `5053`):** Voice listener and AI intent pipeline (`main.py --mode voice --port 5053`, `backend/voice_server.py`, `backend/voice_assistant.py`) received by `VoiceCommandReceiver.cs`.
  - **Process & In-App UI Controls:** `HoloMedProcessController` and `HoloMedInAppControls` (`HoloMedAI.Core`) manage external Python subprocesses and `WebCamTexture` / Voice UI controls cleanly, releasing locks and killing process trees on `OnDisable` and `OnApplicationQuit`.

## Code & Sync Rules
- **Mirror Sync:** Keep `HoloMedAI/Assets/` (`Assets/` and `Assets/Scripts/`) synced with `frontend/` whenever any mirrored C# script is created or modified, and verify parity with `Compare-Object`.
- **Namespaces:** Preserve existing namespaces across scripts (`HoloMedAI.Anatomy`, `HoloMedAI.Gestures`, `HoloMedAI.Core`, `HoloMedAI`, and global namespace where already used such as `OrganSlicer`, `VoiceCommandReceiver`, `OrganStateManager`, `OneClickHeartSetup`).
- **Scoped Edits:** Avoid unrelated refactors; preserve existing comments, docstrings, and Inspector-serialized field names.
- **Material/Shader Flow:** `OneClickHeartSetup.cs` initializes `HeartMaterial.mat` with `Universal Render Pipeline/Lit` and `Heart_Diffuse.png`; `OrganSlicer` transitions the runtime renderer material instance to `Custom/CrossSectionHeart` when slicing begins.

## Verification
- After C# edits, sync modified files to `frontend/` and run Roslyn (`csc.dll`) compilation checks against Unity 6 `netstandard.dll`, `UnityEngine/*.dll`, and `Library/ScriptAssemblies/*.dll` (excluding `Assembly-CSharp*.dll` and `TutorialInfo/`) for both `/define:UNITY_EDITOR` and Runtime (`Editor/` excluded) configurations, confirming 0 compile errors.
