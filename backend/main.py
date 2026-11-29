"""
HoloMed AI - Backend Module Entry Point
File: backend/main.py
"""

import importlib.util
import os
import sys

_ROOT_DIR = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
if _ROOT_DIR not in sys.path:
    sys.path.insert(0, _ROOT_DIR)


def _run_app_main() -> None:
    app_main_path = os.path.join(_ROOT_DIR, "main.py")
    spec = importlib.util.spec_from_file_location("_holomed_app_main", app_main_path)
    if spec is None or spec.loader is None:
        raise ImportError(f"Unable to load entry point module: {app_main_path}")
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    entry = getattr(mod, "main", None)
    if not callable(entry):
        raise RuntimeError(f"Entry point 'main' is not callable in {app_main_path}")
    entry()


if __name__ == "__main__":
    _run_app_main()
