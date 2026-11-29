## Summary

Describe the problem solved, mathematical/architectural changes, and any Unity or backend impacts.

## Pre-Merge Verification Checklist

- [ ] **Roslyn 0-Error / 0-Warning Build:** Verified Editor (`/define:UNITY_EDITOR`) and Runtime (`Editor/` excluded) compilation via Unity 6 `csc.dll` cleanly with 0 errors and 0 warnings.
- [ ] **Frontend Parity (`Assets/` <-> `frontend/`):** Mirrored all created/modified runtime C# scripts to `frontend/` and verified 0 diff mismatches.
- [ ] **Python Validation:** Verified `py_compile` across all `.py` files and `pyright --project pyrightconfig.json` report 0 errors.
- [ ] **Unity Play Mode Check:** Verified hand/mouse rotation, zoom, 1-finger knife slice + multi-loop solid cap closure, piece selection/drag/isolate, and `'R'` reset in Unity Play Mode.
- [ ] **Repo & Secret Hygiene:** Confirmed no `SampleScene.unity` hand edits, no unwanted Canvas/HUD objects, no committed `.env`/`.db`/caches, and no file `> 95 MB`.
