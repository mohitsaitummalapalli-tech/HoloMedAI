---
name: safe-git-release
description: Perform safe pre-push auditing for HoloMedAI: verify true git toplevel, .gitignore hygiene, <95 MB file size limit, clean untracking of ignored caches via git rm --cached, and zero-error compile/lint gates before pushing to origin main without --force.
---

# Safe Git Release Playbook

Execute in strict order before committing and pushing:

## 1. Repository Root & Ignore Audit
1. Confirm true Git root via `git rev-parse --show-toplevel` and remote via `git remote -v`.
2. Ensure `.gitignore` covers:
   - Unity generated directories/files (`[Ll]ibrary/`, `[Tt]emp/`, `[Oo]bj/`, `[Ll]ogs/`, `[Mm]emoryCaptures/`, `[Uu]ser[Ss]ettings/`, `.vs/`, `*.csproj`, `*.sln`, `*.user`, `*.pdb`, `*.mdb`)
   - Python caches & envs (`__pycache__/`, `*.py[cod]`, `.venv/`, `venv/`)
   - Secrets & local runtime files (`.env`, `.env.local`, `*.sqlite`, `*.db`, `reports_cache.json`, `task-*.log`, `output.txt`)
3. If any tracked file matches an ignored pattern, untrack it safely without deleting local files:
   `git rm --cached <path>`

## 2. Verification & Size Gates (Must Pass Before Commit/Push)
1. Confirm Roslyn Editor + Runtime + `frontend/` C# builds pass with `0` errors and `0` warnings.
2. Confirm `py_compile` and `pyright` exit `0` across all Python modules.
3. Confirm `Assets/` <-> `frontend/` mirror parity (`0` mismatches).
4. Inspect `git status --short -uall` and check every staged file size is strictly `< 95 MB`. If any file is `>= 95 MB`, STOP and report its exact path instead of pushing.

## 3. Commit & Push
- `git add -A`
- `git commit -m "<clear engineering summary>"`
- `git push origin main` (NEVER use `--force` or `--force-with-lease` unless explicitly instructed by the user).
