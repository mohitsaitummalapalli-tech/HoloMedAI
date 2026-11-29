"""
HoloMed AI - Medical Report Scanner & Local SQLite Storage Pipeline
File: backend/report_scanner.py

Extracts text from medical report images, PDFs, or structured text reports using
local libraries (pypdf / PyPDF2 / fitz / pdfplumber for PDFs; pytesseract / easyocr /
Windows OCR fallback for images), parses key clinical fields, persists records in
local SQLite (`medical_reports`), and exports a newest-first JSON cache for Unity.

CLI Usage:
    python backend/report_scanner.py --input "<image_or_pdf_path>" --db "<path_to_holomed_records.db>" --json-out "<path_to_reports_cache.json>"
    python backend/report_scanner.py --list --db "<path_to_holomed_records.db>" --json-out "<path_to_reports_cache.json>"
"""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import json
import math
import os
import re
import sqlite3
import subprocess
import sys
import tempfile
import urllib.request
from typing import Any, Dict, List, Optional


SCHEMA_SQL = """
CREATE TABLE IF NOT EXISTS medical_reports (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    timestamp TEXT NOT NULL,
    patient_name TEXT NOT NULL,
    report_type TEXT NOT NULL,
    target_organ TEXT NOT NULL,
    bpm REAL NOT NULL DEFAULT -1,
    key_findings TEXT NOT NULL,
    summary TEXT NOT NULL,
    source_file TEXT NOT NULL,
    potassium_mM REAL NOT NULL DEFAULT -1,
    ph REAL NOT NULL DEFAULT -1,
    po2_mmhg REAL NOT NULL DEFAULT -1,
    hemoglobin_g_per_dl REAL NOT NULL DEFAULT -1
);
"""

OPTIONAL_COLUMNS = {
    "potassium_mM": "REAL NOT NULL DEFAULT -1",
    "ph": "REAL NOT NULL DEFAULT -1",
    "po2_mmhg": "REAL NOT NULL DEFAULT -1",
    "hemoglobin_g_per_dl": "REAL NOT NULL DEFAULT -1",
}


def ensure_parent_dir(path: str) -> None:
    parent = os.path.dirname(os.path.abspath(path))
    if parent and not os.path.exists(parent):
        os.makedirs(parent, exist_ok=True)


def init_database(db_path: str) -> sqlite3.Connection:
    ensure_parent_dir(db_path)
    conn = sqlite3.connect(db_path, timeout=15.0)
    conn.row_factory = sqlite3.Row
    conn.execute(SCHEMA_SQL)

    existing_cols = {
        row["name"] for row in conn.execute("PRAGMA table_info(medical_reports)").fetchall()
    }
    for col_name, col_def in OPTIONAL_COLUMNS.items():
        if col_name not in existing_cols and re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", col_name):
            conn.execute(f"ALTER TABLE medical_reports ADD COLUMN {col_name} {col_def}")
    conn.commit()
    return conn


def _extract_text_from_pdf(file_path: str) -> str:
    # 1. Try pypdf / PyPDF2
    for mod_name in ("pypdf", "PyPDF2"):
        try:
            mod = __import__(mod_name)
            reader = mod.PdfReader(file_path)
            pages = [page.extract_text() or "" for page in reader.pages]
            joined = "\n".join(pages).strip()
            if joined:
                return joined
        except Exception:
            pass

    # 2. Try PyMuPDF (fitz)
    try:
        import fitz  # type: ignore

        doc = fitz.open(file_path)
        text_parts = []
        for page in doc:
            page_text = (page.get_text() or "").strip()
            if page_text:
                text_parts.append(page_text)
        if text_parts:
            return "\n".join(text_parts)

        # Render first page to image for OCR if scanned PDF
        if len(doc) > 0:
            pix = doc[0].get_pixmap(dpi=200)
            with tempfile.NamedTemporaryFile(suffix=".png", delete=False) as tmp:
                tmp_png = tmp.name
            try:
                pix.save(tmp_png)
                ocr_text = _extract_text_from_image(tmp_png)
                if ocr_text.strip():
                    return ocr_text
            finally:
                if os.path.exists(tmp_png):
                    os.remove(tmp_png)
    except Exception:
        pass

    # 3. Try pdfplumber
    try:
        import pdfplumber  # type: ignore

        with pdfplumber.open(file_path) as pdf:
            pages = [(p.extract_text() or "") for p in pdf.pages]
            joined = "\n".join(pages).strip()
            if joined:
                return joined
    except Exception:
        pass

    # 4. Lightweight PDF literal text fallback (uncompressed text blocks)
    try:
        with open(file_path, "rb") as f:
            raw = f.read().decode("latin-1", errors="ignore")
        literals = re.findall(r"\(([A-Za-z0-9 ,.;:/%+\-()]{4,})\)\s*Tj", raw)
        if literals:
            return "\n".join(literals)
    except Exception:
        pass

    return ""


def _extract_text_from_image(file_path: str) -> str:
    # 1. Try pytesseract + Pillow
    try:
        from PIL import Image  # type: ignore
        import pytesseract  # type: ignore

        img = Image.open(file_path)
        text = pytesseract.image_to_string(img)
        if text and text.strip():
            return text.strip()
    except Exception:
        pass

    # 2. Try EasyOCR
    try:
        import easyocr  # type: ignore

        reader = easyocr.Reader(["en"], gpu=False, verbose=False)
        lines = reader.readtext(file_path, detail=0)
        if lines:
            return "\n".join(str(x) for x in lines).strip()
    except Exception:
        pass

    # 3. Windows local WinRT OCR fallback via PowerShell (zero external pip deps on Win10/11)
    if sys.platform.startswith("win"):
        abs_ocr_path = os.path.realpath(file_path)
        ps_script = (
            "$ErrorActionPreference='Stop';"
            "$targetPath = $env:HOLOMED_OCR_PATH;"
            "if ([string]::IsNullOrWhiteSpace($targetPath) -or -not (Test-Path -LiteralPath $targetPath -PathType Leaf)) { throw 'Invalid OCR path'; };"
            "Add-Type -AssemblyName System.Runtime.WindowsRuntime;"
            "$null = [Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime];"
            "$null = [Windows.Graphics.Imaging.BitmapDecoder,Windows.Graphics.Imaging,ContentType=WindowsRuntime];"
            "$null = [Windows.Media.Ocr.OcrEngine,Windows.Media.Ocr,ContentType=WindowsRuntime];"
            "function Await($WinRtTask, $ResultType){"
            "$asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {$_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.IsGenericMethod})[0];"
            "$netTask = $asTask.MakeGenericMethod($ResultType).Invoke($null, @($WinRtTask));"
            "$netTask.Wait(-1) | Out-Null; return $netTask.Result };"
            "$file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($targetPath)) ([Windows.Storage.StorageFile]);"
            "$stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream]);"
            "$decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder]);"
            "$bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap]);"
            "$engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages();"
            "$res = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult]);"
            "Write-Output $res.Text"
        )
        try:
            proc_env = dict(os.environ)
            proc_env["HOLOMED_OCR_PATH"] = abs_ocr_path
            proc = subprocess.run(
                ["powershell", "-NoProfile", "-Command", ps_script],
                capture_output=True,
                text=True,
                timeout=12,
                check=False,
                env=proc_env,
            )
            if proc.returncode == 0 and proc.stdout.strip():
                return proc.stdout.strip()
        except Exception:
            pass

    return ""


def _validate_safe_input_path(file_path: str) -> str:
    if not file_path or "\x00" in file_path:
        raise ValueError("Invalid empty or malformed report file path.")
    resolved = os.path.realpath(file_path)
    if not os.path.isfile(resolved):
        raise FileNotFoundError(f"Report file not found: {file_path}")
    return resolved


def extract_report_text(file_path: str) -> str:
    safe_path = _validate_safe_input_path(file_path)

    ext = os.path.splitext(safe_path)[1].lower()
    if ext == ".pdf":
        return _extract_text_from_pdf(safe_path)
    if ext in (".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff"):
        return _extract_text_from_image(safe_path)

    with open(safe_path, "r", encoding="utf-8", errors="ignore") as f:
        return f.read().strip()


def _detect_target_organ(text_lower: str, filename_lower: str) -> str:
    combined = f"{text_lower} {filename_lower}"
    scores = {
        "Heart": sum(
            combined.count(k)
            for k in (
                "heart",
                "cardiac",
                "ventricle",
                "atrium",
                "aorta",
                "ecg",
                "ekg",
                "echocardiogram",
                "sinus",
                "ejection fraction",
                "myocard",
                "troponin",
                "bpm",
            )
        ),
        "Lungs": sum(
            combined.count(k)
            for k in ("lung", "pulmonary", "alveol", "bronch", "thoracic", "pleural", "spirometry")
        ),
        "Kidney": sum(
            combined.count(k)
            for k in ("kidney", "renal", "nephron", "creatinine", "egfr", "glomerular")
        ),
        "Brain": sum(
            combined.count(k)
            for k in ("brain", "cerebral", "neuro", "cortex", "cranial", "hippocamp")
        ),
    }
    best_organ = max(scores, key=lambda k: scores[k])
    return best_organ if scores[best_organ] > 0 else "Heart"


def _detect_report_type(text_lower: str, ext: str) -> str:
    if "echocardiogram" in text_lower or "lvef" in text_lower:
        return "Transthoracic Echocardiogram"
    if "electrocardiogram" in text_lower or "ecg" in text_lower or "ekg" in text_lower:
        return "12-Lead Electrocardiogram (ECG)"
    if "arterial blood gas" in text_lower or "abg" in text_lower or "pao2" in text_lower:
        return "Arterial Blood Gas & Electrolyte Panel"
    if "mri" in text_lower:
        return "Cardiac MRI Study"
    if "ct " in text_lower or "angiogram" in text_lower or "angiography" in text_lower:
        return "CT Angiography Report"
    if "electrolyte" in text_lower or "potassium" in text_lower or "metabolic" in text_lower:
        return "Serum Electrolyte & Cardiac Biomarker Panel"
    if ext in (".png", ".jpg", ".jpeg", ".bmp"):
        return "Scanned Clinical Capture"
    return "Clinical Cardiology Report"


def _extract_float(pattern: str, text: str, low: float, high: float) -> float:
    m = re.search(pattern, text, flags=re.IGNORECASE)
    if not m:
        return -1.0
    try:
        val = float(m.group(1))
        if math.isfinite(val) and low <= val <= high:
            return val
    except (ValueError, TypeError):
        pass
    return -1.0


def _try_llm_parse(raw_text: str) -> Optional[Dict[str, Any]]:
    api_key = os.environ.get("OPENAI_API_KEY", "").strip()
    if not api_key or os.environ.get("HOLOMED_USE_LLM", "0") != "1":
        return None

    prompt = (
        "Extract clinical fields as strict JSON object with keys: "
        "patient_name, report_type, target_organ (Heart|Lungs|Kidney|Brain), "
        "bpm (number or -1), key_findings, summary, potassium_mM (number or -1), "
        "ph (number or -1), po2_mmhg (number or -1), hemoglobin_g_per_dl (number or -1).\n\n"
        f"Report text:\n{raw_text[:3500]}"
    )
    body = json.dumps(
        {
            "model": os.environ.get("HOLOMED_LLM_MODEL", "gpt-4o-mini"),
            "messages": [{"role": "user", "content": prompt}],
            "response_format": {"type": "json_object"},
            "temperature": 0.1,
        }
    ).encode("utf-8")

    req = urllib.request.Request(
        "https://api.openai.com/v1/chat/completions",
        data=body,
        headers={
            "Authorization": f"Bearer {api_key}",
            "Content-Type": "application/json",
        },
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=8.0) as resp:
            payload = json.loads(resp.read().decode("utf-8"))
        content = payload["choices"][0]["message"]["content"]
        return json.loads(content)
    except Exception:
        return None


def parse_medical_report(raw_text: str, source_file: str) -> Dict[str, Any]:
    normalized_text = re.sub(r"\r\n?", "\n", raw_text or "").strip()
    llm_data = _try_llm_parse(normalized_text) if normalized_text else None

    file_basename = os.path.basename(source_file)
    ext = os.path.splitext(file_basename)[1].lower()
    text_lower = normalized_text.lower()

    if not normalized_text:
        normalized_text = (
            f"Captured clinical snapshot ({file_basename}). "
            "No printed text extracted locally; default baseline cardiology template applied."
        )
        text_lower = normalized_text.lower()

    # Patient Name
    patient_name = "Anonymous Patient"
    name_match = re.search(
        r"(?:Patient(?:\s*Name)?|Subject|Name)\s*[:\-]\s*([A-Za-z][A-Za-z .,'\-]{1,48})",
        normalized_text,
        flags=re.IGNORECASE,
    )
    if name_match:
        candidate = name_match.group(1).split("\n")[0].strip(" ,.;|")
        candidate = re.split(r"\b(?:Age|DOB|Sex|ID|Date|MRN)\b", candidate, maxsplit=1)[0].strip(" ,.;|")
        if candidate:
            patient_name = candidate

    # Organ & Report Type
    target_organ = _detect_target_organ(text_lower, file_basename.lower())
    report_type = _detect_report_type(text_lower, ext)

    # Biometrics & Lab Electrophysiology Values
    bpm = _extract_float(
        r"(?:Heart\s*Rate|HR|Pulse|Ventricular\s*Rate)\s*[:=\-]?\s*(\d{2,3}(?:\.\d+)?)\s*(?:bpm|/min)?",
        normalized_text,
        25.0,
        250.0,
    )
    if bpm < 0:
        bpm = _extract_float(r"\b(\d{2,3}(?:\.\d+)?)\s*bpm\b", normalized_text, 25.0, 250.0)

    potassium_mM = _extract_float(
        r"(?:Potassium|Serum\s*K\+?|K\+)\s*[:=\-]?\s*(\d+(?:\.\d+)?)\s*(?:mmol/L|mEq/L|mM)?",
        normalized_text,
        1.5,
        10.0,
    )
    ph = _extract_float(
        r"(?:Arterial\s*)?\bpH\s*[:=\-]?\s*(\d\.\d{1,2})\b",
        normalized_text,
        6.8,
        7.8,
    )
    po2_mmhg = _extract_float(
        r"(?:PaO2|pO2|PO2)\s*[:=\-]?\s*(\d{2,3}(?:\.\d+)?)\s*(?:mmHg)?",
        normalized_text,
        10.0,
        600.0,
    )
    hemoglobin_g_per_dl = _extract_float(
        r"(?:Hemoglobin|Hgb|Hb)\s*[:=\-]?\s*(\d{1,2}(?:\.\d+)?)\s*(?:g/dL|g/dl)?",
        normalized_text,
        3.0,
        24.0,
    )

    # Key Findings
    findings_lines: List[str] = []
    findings_block = re.search(
        r"(?:Key\s*Findings|Findings|Impression|Conclusion|Interpretation)\s*[:\-]\s*(.+?)(?=\n(?:Summary|Plan|Recommendation|Signature)\s*[:\-]|\Z)",
        normalized_text,
        flags=re.IGNORECASE | re.DOTALL,
    )
    if findings_block:
        for line in findings_block.group(1).splitlines():
            clean = re.sub(r"^[\-\*\u2022\d.)\s]+", "", line).strip()
            if len(clean) >= 4:
                findings_lines.append(clean)

    if not findings_lines:
        metric_patterns = [
            (r"Blood\s*Pressure|BP", r"(?:Blood\s*Pressure|BP)\s*[:=\-]?\s*\d{2,3}/\d{2,3}\s*(?:mmHg)?"),
            (r"LVEF|Ejection\s*Fraction", r"(?:LVEF|Ejection\s*Fraction)\s*[:=\-]?\s*\d{2,3}%?"),
            (r"SpO2|O2\s*Sat", r"(?:SpO2|Oxygen\s*Saturation|O2\s*Sat)\s*[:=\-]?\s*\d{2,3}(?:\.\d+)?%?"),
            (r"Rhythm|Sinus", r"(?:Normal\s+Sinus\s+Rhythm|Sinus\s+Tachycardia|Sinus\s+Bradycardia|Atrial\s+Fibrillation)"),
        ]
        for _, pat in metric_patterns:
            m = re.search(pat, normalized_text, flags=re.IGNORECASE)
            if m:
                findings_lines.append(m.group(0).strip())

        if bpm > 0:
            findings_lines.insert(0, f"Heart Rate {bpm:.0f} bpm")
        if potassium_mM > 0:
            findings_lines.append(f"Serum K+ {potassium_mM:.1f} mmol/L")
        if ph > 0:
            findings_lines.append(f"Arterial pH {ph:.2f}")
        if po2_mmhg > 0:
            findings_lines.append(f"PaO2 {po2_mmhg:.0f} mmHg")

    if not findings_lines:
        sentences = [s.strip() for s in re.split(r"[.\n]+", normalized_text) if len(s.strip()) > 6]
        findings_lines = sentences[:3] if sentences else ["Routine clinical screening recorded"]

    key_findings = "; ".join(findings_lines)[:420]

    # Summary
    summary_match = re.search(
        r"(?:Summary|Impression|Clinical\s*Note)\s*[:\-]\s*(.+?)(?=\n[A-Z][A-Za-z ]+\s*:|\Z)",
        normalized_text,
        flags=re.IGNORECASE | re.DOTALL,
    )
    if summary_match:
        summary = re.sub(r"\s+", " ", summary_match.group(1)).strip()[:400]
    else:
        bpm_note = f"HR {bpm:.0f} bpm" if bpm > 0 else "HR unavailable"
        summary = f"{report_type} ({target_organ}) for {patient_name}: {bpm_note}. {key_findings}"[:400]

    record = {
        "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC"),
        "patient_name": patient_name,
        "report_type": report_type,
        "target_organ": target_organ,
        "bpm": round(bpm, 1) if bpm > 0 else -1.0,
        "key_findings": key_findings,
        "summary": summary,
        "source_file": os.path.abspath(source_file) if os.path.exists(source_file) else file_basename,
        "potassium_mM": round(potassium_mM, 2) if potassium_mM > 0 else -1.0,
        "ph": round(ph, 2) if ph > 0 else -1.0,
        "po2_mmhg": round(po2_mmhg, 1) if po2_mmhg > 0 else -1.0,
        "hemoglobin_g_per_dl": round(hemoglobin_g_per_dl, 1) if hemoglobin_g_per_dl > 0 else -1.0,
    }

    if isinstance(llm_data, dict):
        for k in ("patient_name", "report_type", "target_organ", "key_findings", "summary"):
            val = llm_data.get(k)
            if isinstance(val, str) and val.strip():
                record[k] = val.strip()[:420]
        llm_bounds = {
            "bpm": (25.0, 250.0),
            "potassium_mM": (1.5, 10.0),
            "ph": (6.8, 7.8),
            "po2_mmhg": (10.0, 600.0),
            "hemoglobin_g_per_dl": (3.0, 24.0),
        }
        for k, (low, high) in llm_bounds.items():
            val = llm_data.get(k)
            try:
                if val is not None:
                    fval = float(val)
                    if math.isfinite(fval) and low <= fval <= high:
                        record[k] = fval
            except (TypeError, ValueError):
                pass

    return record


def insert_report(conn: sqlite3.Connection, record: Dict[str, Any]) -> int:
    cursor = conn.execute(
        """
        INSERT INTO medical_reports (
            timestamp, patient_name, report_type, target_organ, bpm,
            key_findings, summary, source_file, potassium_mM, ph, po2_mmhg, hemoglobin_g_per_dl
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        """,
        (
            record["timestamp"],
            record["patient_name"],
            record["report_type"],
            record["target_organ"],
            record["bpm"],
            record["key_findings"],
            record["summary"],
            record["source_file"],
            record["potassium_mM"],
            record["ph"],
            record["po2_mmhg"],
            record["hemoglobin_g_per_dl"],
        ),
    )
    conn.commit()
    return int(cursor.lastrowid or 0)


def fetch_all_reports(conn: sqlite3.Connection) -> List[Dict[str, Any]]:
    rows = conn.execute(
        """
        SELECT id, timestamp, patient_name, report_type, target_organ, bpm,
               key_findings, summary, source_file,
               potassium_mM, ph, po2_mmhg, hemoglobin_g_per_dl
        FROM medical_reports
        ORDER BY id DESC
        """
    ).fetchall()
    return [dict(row) for row in rows]


def write_json_cache(reports: List[Dict[str, Any]], json_out_path: str) -> None:
    ensure_parent_dir(json_out_path)
    payload = {
        "updated_at": datetime.now(timezone.utc).strftime("%Y-%m-%d %H:%M:%S UTC"),
        "count": len(reports),
        "reports": reports,
    }
    tmp_path = f"{json_out_path}.tmp"
    with open(tmp_path, "w", encoding="utf-8") as f:
        json.dump(payload, f, indent=2, ensure_ascii=False)
    os.replace(tmp_path, json_out_path)


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="HoloMed AI Medical Report Scanner & Local SQLite Storage Pipeline"
    )
    parser.add_argument(
        "--input",
        dest="input_path",
        default="",
        help="Path to medical report image, PDF, or clinical text file to scan.",
    )
    parser.add_argument(
        "--db",
        dest="db_path",
        default="holomed_records.db",
        help="Path to SQLite database file (holomed_records.db).",
    )
    parser.add_argument(
        "--json-out",
        dest="json_out",
        default="reports_cache.json",
        help="Output path for the ordered JSON cache for Unity.",
    )
    parser.add_argument(
        "--list",
        action="store_true",
        help="Refresh JSON cache from existing SQLite records without scanning a new file.",
    )
    return parser


def main(argv: Optional[List[str]] = None) -> int:
    parser = build_arg_parser()
    args = parser.parse_args(argv)

    if not args.list and not args.input_path:
        parser.error("Provide --input <file> or --list.")

    conn = init_database(args.db_path)
    try:
        scanned_id: Optional[int] = None
        if not args.list and args.input_path:
            raw_text = extract_report_text(args.input_path)
            parsed = parse_medical_report(raw_text, args.input_path)
            scanned_id = insert_report(conn, parsed)

        reports = fetch_all_reports(conn)
        write_json_cache(reports, args.json_out)

        result_summary = {
            "status": "ok",
            "mode": "list" if args.list else "scan",
            "inserted_id": scanned_id,
            "total_reports": len(reports),
            "json_out": os.path.abspath(args.json_out),
            "db": os.path.abspath(args.db_path),
        }
        print(json.dumps(result_summary, ensure_ascii=False))
        return 0
    finally:
        conn.close()


if __name__ == "__main__":
    raise SystemExit(main())
