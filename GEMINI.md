# HoloMedAI — Antigravity IDE Rules

All canonical architecture, UDP `5052`/`5053` schemas, 1-Euro/PCA/RK4/Shoelace math invariants, and Git safety rules are defined in [AGENTS.md](./AGENTS.md). Follow [AGENTS.md](./AGENTS.md) strictly alongside these IDE checks.

## Core Safeguards
- **No Unrequested Scene/UI Changes:** Do NOT create Canvas/HUD objects or hand-edit `HoloMedAI/Assets/Scenes/SampleScene.unity` YAML.
- **Mirror Sync:** Keep `HoloMedAI/Assets/` (`Assets/` and `Assets/Scripts/`) synced with `frontend/` for every created or modified runtime `.cs` script and confirm with `Compare-Object`.
- **Shader Compliance:** Keep `Assets/Shaders/*.shader` SRP-Batcher clean (`CBUFFER_START(UnityPerMaterial)`).

## Verification Gate (Run Before Finishing / Pushing)
1. Run Roslyn (`C:\Program Files\Unity\Hub\Editor\6000.5.9f1\Editor\Data\DotNetSdk\dotnet.exe exec ...\Roslyn\bincore\csc.dll`) Editor (`/define:UNITY_EDITOR`) and Runtime (`Editor/` excluded) checks with full warnings visible (`0` errors, `0` warnings).
2. Run `py_compile` on all non-venv `.py` files and `pyright --project pyrightconfig.json` (`0` errors, `0` warnings).
3. Verify `git status`, `.gitignore` hygiene, and max staged file size `< 95 MB`.
