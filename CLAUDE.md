# HoloMedAI — Claude Code Guide

Read [AGENTS.md](./AGENTS.md) and all five domain rulebooks in `.agent/rules/` first:
- [.agent/rules/MATH.md](./.agent/rules/MATH.md)
- [.agent/rules/PHYSICS.md](./.agent/rules/PHYSICS.md)
- [.agent/rules/CHEM.md](./.agent/rules/CHEM.md)
- [.agent/rules/PSYCHOLOGY.md](./.agent/rules/PSYCHOLOGY.md)
- [.agent/rules/SECURITY.md](./.agent/rules/SECURITY.md)

## Quick Constraints
- Never add Unity Canvas/HUD UI GameObjects or hand-edit `HoloMedAI/Assets/Scenes/SampleScene.unity`.
- Preserve namespaces and `[SerializeField]` names; mirror all modified runtime scripts from `HoloMedAI/Assets/` and `HoloMedAI/Assets/Scripts/` into `frontend/`.
- Never commit `.env`, `.sqlite`/`.db`, `reports_cache.json`, `Library/`, `Temp/`, or any file `> 95 MB`.

## Required Verification Before Commit/Push (PowerShell)
```powershell
# 1. Verify Python compilation & Pyright diagnostics
python -c "import os, py_compile; [py_compile.compile(os.path.join(d,f), doraise=True) for r in ('backend','python','main.py','perception.py') if os.path.exists(r) for d,_,fs in (os.walk(r) if os.path.isdir(r) else [(os.path.dirname(r) or '.', [], [os.path.basename(r)])]) for f in fs if f.endswith('.py') and '__pycache__' not in d]"
pyright --project pyrightconfig.json

# 2. Verify Roslyn Editor + Runtime C# compilation (0 errors, 0 warnings)
# Compile HoloMedAI/Assets/**/*.cs (excluding TutorialInfo/) against Unity 6
# netstandard.dll, NetStandard shims, Managed/UnityEngine/*.dll, Managed/UnityEditor/*.dll,
# and Library/ScriptAssemblies/*.dll (excluding Assembly-CSharp*.dll) with csc.dll
# for both /define:UNITY_EDITOR and Runtime (excluding Editor/).

# 3. Verify Assets <-> frontend parity on all modified runtime scripts
# Compare-Object (Get-Content HoloMedAI/Assets/<Script>.cs) (Get-Content frontend/<Script>.cs)
```
