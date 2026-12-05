"""Cronometra un lotto del motore, come lo vedra' l'app C#: dal lancio all'uscita.

Lancia `python -m removebg` come processo figlio con stdin collegato a una pipe (la
condizione reale, quella che aveva fatto emergere il blocco di STATO.md §4 trappola
16), legge gli eventi e li data rispetto al lancio. Le foto vengono copiate in una
cartella temporanea: il motore scrive i cutout accanto agli originali, e non devono
finire in input_*/.

Separa i tempi in tre parti:

  avvio      dal lancio del processo a `model_ready`: e' il costo che un processo
             residente risparmierebbe
  foto       da `file_start` a `file_done`, con gli stadi del motore
  chiusura   da `done` all'uscita del processo

    python time_batch.py --preset veloce --n 1 --reps 3
    python time_batch.py --preset veloce --n 10
    python time_batch.py --preset normale --n 3 --backend onnx

Registra anche il picco di memoria privata del motore, campionato da fuori ogni 0,2 s.
"""

from __future__ import annotations

import argparse
import json
import shutil
import statistics
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
RESULTS = HERE / "results"


def _sample_peak(pid: int, stop: threading.Event, box: list[int]) -> None:
    import psutil

    # Il python.exe di un venv su Windows e' un lanciatore: l'interprete vero e' suo
    # figlio, quindi si somma l'albero dei processi.
    try:
        root = psutil.Process(pid)
    except psutil.Error:
        return
    while not stop.is_set():
        total = 0
        try:
            for proc in [root, *root.children(recursive=True)]:
                total += proc.memory_info().private
        except psutil.Error:
            pass
        box[0] = max(box[0], total)
        time.sleep(0.2)


def run_batch(photos: list[Path], preset: str, backend: str = "auto") -> dict:
    with tempfile.TemporaryDirectory() as tmp:
        work = []
        for p in photos:
            dst = Path(tmp) / p.name
            shutil.copy(p, dst)
            work.append(dst)

        cmd = [sys.executable, "-m", "removebg", "--preset", preset, "--backend", backend, *map(str, work)]
        events = []
        t0 = time.perf_counter()
        proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                stderr=subprocess.DEVNULL, text=True, encoding="ascii")
        assert proc.stdout is not None
        peak, stop = [0], threading.Event()
        sampler = threading.Thread(target=_sample_peak, args=(proc.pid, stop, peak), daemon=True)
        sampler.start()
        for line in proc.stdout:
            ev = json.loads(line)
            ev["t"] = time.perf_counter() - t0
            events.append(ev)
        proc.stdin.close()
        code = proc.wait()
        wall = time.perf_counter() - t0
        stop.set()
        sampler.join()

    by = {e["event"]: e for e in events}
    files = [e for e in events if e["event"] == "file_done"]
    failed = [e for e in events if e["event"] in ("file_error", "file_cancelled")]
    return {
        "preset": preset,
        "model": by["start"]["model"],
        "device": by["start"]["device"],
        "backend": by["start"].get("backend"),
        "backend_reason": by["start"].get("backend_reason"),
        "peak_private_gb": round(peak[0] / 1024**3, 2),
        "hf_offline": by["start"]["hf_offline"],
        "n_files": len(photos),
        "exit_code": code,
        "failed": [{"path": Path(e["path"]).name, "event": e["event"], "message": e.get("message")} for e in failed],
        "wall_s": wall,
        "startup_s": by["model_ready"]["t"],
        "model_load_s": by["model_ready"]["seconds"],
        "shutdown_s": wall - by["done"]["t"],
        "files": [
            {"name": Path(e["path"]).name, "seconds": e["seconds"], "stages": e["stages"]}
            for e in files
        ],
    }


def describe(rec: dict) -> None:
    per_file = [f["seconds"] for f in rec["files"]]
    print(f"  processo intero {rec['wall_s']:6.1f} s | avvio fino a model_ready {rec['startup_s']:5.1f} s "
          f"(di cui modello {rec['model_load_s']:.1f}) | foto {sum(per_file):6.1f} s | "
          f"chiusura {rec['shutdown_s']:.1f} s | uscita {rec['exit_code']} | "
          f"{rec['backend']} | picco {rec['peak_private_gb']:.1f} GB")
    if rec["failed"]:
        print(f"  NON RIUSCITI: {rec['failed']}")
    for f in rec["files"]:
        st = " ".join(f"{k} {v:.1f}" for k, v in f["stages"].items())
        print(f"    {f['name'][:34]:34s} {f['seconds']:6.1f} s   {st}")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--preset", default="veloce")
    ap.add_argument("--input", type=Path, default=HERE / "input_ppm100")
    ap.add_argument("--n", type=int, default=1, help="quante foto per lotto (le prime N in ordine di nome)")
    ap.add_argument("--first", default=None, help="per --n 1: quale foto usare (nome file)")
    ap.add_argument("--reps", type=int, default=1)
    ap.add_argument("--backend", choices=["auto", "torch", "onnx"], default="auto")
    args = ap.parse_args()

    photos = sorted(p for p in args.input.iterdir() if p.suffix.lower() in (".png", ".jpg", ".jpeg"))
    if args.first:
        photos = [p for p in photos if p.name == args.first]
    photos = photos[: args.n]
    if len(photos) < args.n:
        print(f"ERRORE: servono {args.n} foto in {args.input}, ce ne sono {len(photos)}")
        return 2

    records = []
    for rep in range(args.reps):
        print(f"... lotto da {len(photos)} foto, preset {args.preset}, ripetizione {rep + 1}/{args.reps}", flush=True)
        rec = run_batch(photos, args.preset, args.backend)
        rec["rep"] = rep
        records.append(rec)
        describe(rec)

    if args.reps > 1:
        walls = [r["wall_s"] for r in records]
        starts = [r["startup_s"] for r in records]
        print(f"\n  processo intero: mediana {statistics.median(walls):.1f} s (min {min(walls):.1f}, max {max(walls):.1f})")
        print(f"  avvio:           mediana {statistics.median(starts):.1f} s (min {min(starts):.1f}, max {max(starts):.1f})")

    RESULTS.mkdir(exist_ok=True)
    suffix = "" if args.backend == "auto" else f"_{args.backend}"
    out = RESULTS / f"batch_timing_{args.preset}_n{len(photos)}{suffix}.json"
    out.write_text(json.dumps({"date": time.strftime("%Y-%m-%d %H:%M"), "records": records}, indent=2),
                   encoding="utf-8")
    print(f"\nrisultati in {out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
