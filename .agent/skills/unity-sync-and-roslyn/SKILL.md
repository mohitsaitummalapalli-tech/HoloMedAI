---
name: unity-sync-and-roslyn
description: Mirror modified Unity runtime C# scripts to frontend/, verify 0 diff mismatches, and compile both Editor and Runtime configurations via Unity 6 Roslyn csc.dll with 0 errors and 0 warnings.
---

# Unity Sync & Roslyn Verification Playbook

Follow these exact steps whenever any `.cs` file in `HoloMedAI/Assets/` or `HoloMedAI/Assets/Scripts/` is created or modified:

## 1. Mirror Runtime Scripts to `frontend/`
- Editor-only scripts under `HoloMedAI/Assets/Editor/` stay in `Assets/Editor/` only.
- Copy every created or modified runtime script from `HoloMedAI/Assets/` or `HoloMedAI/Assets/Scripts/` to `frontend/<FileName>.cs`:
```powershell
Copy-Item "HoloMedAI\Assets\Scripts\<File>.cs" "frontend\<File>.cs" -Force
Compare-Object (Get-Content "HoloMedAI\Assets\Scripts\<File>.cs") (Get-Content "frontend\<File>.cs")
```
- Confirm `Compare-Object` returns empty (0 mismatches).

## 2. Run Strict Roslyn Editor & Runtime Compilation
Locate Unity 6 (`6000.5.9f1`) Roslyn toolchain (`dotnet.exe` + `csc.dll` under `Editor\Data\DotNetSdk`):
- References:
  - `Editor\Data\NetStandard\ref\2.1.0\netstandard.dll`
  - `Editor\Data\NetStandard\compat\2.1.0\shims\netstandard\*.dll`
  - `Editor\Data\Managed\UnityEngine\*.dll`
  - `Editor\Data\Managed\UnityEditor\*.dll`
  - `HoloMedAI\Library\ScriptAssemblies\*.dll` (excluding `Assembly-CSharp*.dll`)
- Sources:
  - All `*.cs` under `HoloMedAI\Assets\` excluding `TutorialInfo\`
  - Editor pass: include `Editor\` with `/define:UNITY_EDITOR`
  - Runtime pass: exclude `Editor\` without `UNITY_EDITOR`
  - Frontend mirror pass (`frontend\*.cs`) without `UNITY_EDITOR`
- Invoke without `-nowarn`:
```powershell
& $dotnet exec $csc /noconfig "@ed_strict.rsp"
& $dotnet exec $csc /noconfig "@rt_strict.rsp"
& $dotnet exec $csc /noconfig "@fe_strict.rsp"
```
- All three passes MUST exit `0` with `0` errors and `0` warnings.
