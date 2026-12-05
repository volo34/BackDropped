"""Raccoglie i risultati di un run in un bundle compatto da rianalizzare.

Serve a far girare il bake-off su un'altra macchina e riportare indietro
qualcosa di piccolo ma sufficiente per giudicare: i numeri, i log, la
configurazione hardware, e un campione mirato di crop 1:1 sui bordi critici.

Le anteprime a schermo intero NON vanno nel bundle (sono decine di MB e non si
giudica su quelle). I crop 1:1 sì: sono quelli che mostrano la differenza vera, e
pesano poco.

    python collect_results.py --out bundle
"""

from __future__ import annotations

import argparse
import json
import platform
import socket
import shutil
import sys
import zipfile
from pathlib import Path

# Quali crop includere: solo per queste combinazioni, e solo su magenta (lo sfondo
# diagnostico) piu' bianco. Includere tutto moltiplicherebbe il peso senza
# aggiungere capacita' di giudizio.
CROP_MODELS_PRIORITY = [
    "birefnet_hr_matting",
    "birefnet_matting",
    "rmbg2",
    "ben2",
    "birefnet_hr",
    "birefnet_lite",
]
CROP_REFINES = ["none", "cf"]
CROP_BACKGROUNDS = ["magenta", "white"]
MAX_CROPS = 48


def machine_info() -> dict:
    info: dict = {
        "hostname": socket.gethostname(),
        "platform": platform.platform(),
        "processor": platform.processor(),
        "python": platform.python_version(),
    }
    try:
        import psutil

        info["cpu_cores"] = psutil.cpu_count(logical=False)
        info["cpu_threads"] = psutil.cpu_count(logical=True)
        info["ram_gb"] = round(psutil.virtual_memory().total / (1024**3), 1)
    except Exception:  # noqa: BLE001
        pass
    try:
        import torch

        info["torch"] = torch.__version__
        info["cuda_available"] = torch.cuda.is_available()
        if torch.cuda.is_available():
            props = torch.cuda.get_device_properties(0)
            info["gpu"] = props.name
            info["gpu_vram_gb"] = round(props.total_memory / (1024**3), 1)
            info["gpu_capability"] = f"sm_{props.major}{props.minor}"
    except Exception:  # noqa: BLE001
        info["torch"] = None
    try:
        import onnxruntime as ort

        info["onnxruntime"] = ort.__version__
        info["ort_providers"] = ort.get_available_providers()
    except Exception:  # noqa: BLE001
        info["onnxruntime"] = None
    return info


def pick_crops(out_dirs: list[Path], limit: int) -> list[tuple[Path, str]]:
    """Sceglie i crop da includere, dando priorita' ai modelli migliori.

    Restituisce (percorso, nome nel bundle).
    """
    chosen: list[tuple[Path, str]] = []
    for out_dir in out_dirs:
        if not out_dir.is_dir():
            continue
        for photo_dir in sorted(p for p in out_dir.iterdir() if p.is_dir()):
            for model in CROP_MODELS_PRIORITY:
                for refine in CROP_REFINES:
                    combo = photo_dir / f"{model}__{refine}"
                    if not combo.is_dir():
                        continue
                    for bg in CROP_BACKGROUNDS:
                        # Solo il primo crop per combinazione: e' quello con piu'
                        # pixel semitrasparenti, cioe' il piu' informativo.
                        src = combo / f"crop0_{bg}.png"
                        if src.exists() and len(chosen) < limit:
                            name = f"crops/{out_dir.name}/{photo_dir.name}/{model}__{refine}_{bg}.png"
                            chosen.append((src, name))
    return chosen


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", type=Path, default=None, help="default: bakeoff-results-<host>.zip")
    ap.add_argument("--results", type=Path, default=Path("results"))
    ap.add_argument(
        "--out-dirs",
        default="out_final,out_bigres",
        help="cartelle di output da cui prendere i crop",
    )
    ap.add_argument("--max-crops", type=int, default=MAX_CROPS)
    args = ap.parse_args()

    host = socket.gethostname().replace(" ", "_")
    bundle_path = args.out or Path(f"bakeoff-results-{host}.zip")

    info = machine_info()
    out_dirs = [Path(d.strip()) for d in args.out_dirs.split(",") if d.strip()]

    manifest: dict = {"machine": info, "contents": {}}
    files: list[tuple[Path, str]] = []

    # 1. I JSON dei risultati: sono il contenuto principale.
    json_files = sorted(args.results.glob("*.json")) if args.results.is_dir() else []
    for path in json_files:
        files.append((path, f"results/{path.name}"))
    manifest["contents"]["results_json"] = [p.name for p in json_files]

    # 2. I documenti di findings, se presenti (utili a chi rianalizza).
    md_files = sorted(args.results.glob("*.md")) if args.results.is_dir() else []
    for path in md_files:
        files.append((path, f"results/{path.name}"))

    # 3. I log: contengono i tempi per stadio e gli errori con lo stack.
    log_files = sorted(Path(".").glob("*.log"))
    for path in log_files:
        files.append((path, f"logs/{path.name}"))
    manifest["contents"]["logs"] = [p.name for p in log_files]

    # 4. I crop 1:1: il campione visivo.
    crops = pick_crops(out_dirs, args.max_crops)
    files.extend(crops)
    manifest["contents"]["crops"] = len(crops)

    if not json_files and not log_files:
        print(
            "ERRORE: nessun risultato trovato. Hai lanciato run_bakeoff.py prima?",
            file=sys.stderr,
        )
        return 2

    total_bytes = sum(p.stat().st_size for p, _ in files if p.exists())
    with zipfile.ZipFile(bundle_path, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        zf.writestr("manifest.json", json.dumps(manifest, indent=2))
        for path, name in files:
            if path.exists():
                zf.write(path, name)

    size_mb = bundle_path.stat().st_size / 1e6
    print(f"\nBundle: {bundle_path.resolve()}  ({size_mb:.1f} MB, {len(files)} file)")
    print(f"  {len(json_files)} JSON di risultati")
    print(f"  {len(log_files)} log")
    print(f"  {len(crops)} crop 1:1")
    print(f"  (non compressi: {total_bytes / 1e6:.1f} MB)")
    print("\nMacchina rilevata:")
    for key in ("hostname", "processor", "cpu_cores", "ram_gb", "gpu", "gpu_vram_gb",
                "gpu_capability", "torch", "cuda_available", "ort_providers"):
        if key in info:
            print(f"  {key}: {info[key]}")
    print(f"\nManda questo file: {bundle_path.name}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
