# GitHub Copilot Instructions — HoloMedAI

Follow [AGENTS.md](../AGENTS.md) and the five domain rulebooks under `../.agent/rules/` (`MATH.md`, `PHYSICS.md`, `CHEM.md`, `PSYCHOLOGY.md`, `SECURITY.md`) as the authoritative engineering guide for this repository.

## Mandatory Rules
- **Unity (`HoloMedAI/`):** Unity 6 URP (`6000.5.9f1`, `.NET Standard 2.1`). Never add unrequested Canvas/HUD GameObjects, never hand-edit `SampleScene.unity`, preserve namespaces and `[SerializeField]` names, and mirror every modified runtime `.cs` script into `frontend/`.
- **Shaders (`HoloMedAI/Assets/Shaders/*.shader`):** Keep all material properties wrapped in `CBUFFER_START(UnityPerMaterial) ... CBUFFER_END` for URP SRP Batcher compatibility.
- **Mesh Slicing & Piece Control:** Maintain O(1) AABB-vs-Plane culling, spatial integer-grid boundary welding, 2D Shoelace multi-loop cap triangulation, centered geometric pivots, `BoxCollider` raycasts (never `MeshCollider`), and exponential damping (`1 - Exp(-lambda * dt)`).
- **Python (`backend/`, `python/holomed/`):** Preserve `320x240` LUT inference (`_enhance_for_detection`), `VisionRunningMode.VIDEO`, `OneEuroFilter(min_cutoff=1.2, beta=0.06, d_cutoff=1.0)`, PCA chord fitting on `KNIFE_CUT`, zero-copy OpenCV drawing (`cv2.LINE_8`), and clean `pyright` / `py_compile` checks.
- **Git Safety:** Never commit `.env`, `.sqlite`/`.db`, `reports_cache.json`, Unity generated folders (`Library/`, `Temp/`, `Obj/`, `Logs/`, `UserSettings/`), or files `> 95 MB`.
