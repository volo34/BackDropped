"""Quanta RAM chiede onnxruntime CPU per un export, al variare delle opzioni di sessione.

Il 2026-11-30 `export_onnx.py check` su `birefnet_hr_matting` fp32 a 2048 ha superato
i 29 GB di memoria privata su PC A (32 GB) ed e' stato interrotto da RamGuard. PyTorch
CPU sullo stesso modello si ferma a 12,4 GB. Un backend che chiede piu' RAM di quella
della macchina non e' un backend.

Ogni configurazione gira in un processo a se' (la memoria di onnxruntime non torna al
sistema dentro lo stesso processo), con RamGuard a 3 GB liberi e un campionatore della
memoria privata del processo ogni 0,1 s. Una sola inferenza sulla foto di
`export_onnx.py check`, confrontata con i logit PyTorch gia' in cache.

    python onnx_mem.py                                 # tutte le configurazioni
    python onnx_mem.py --one arena=0,pattern=0,opt=all # una sola, nel processo corrente
"""

from __future__ import annotations

import argparse
import json
import subprocess
import sys
import threading
import time
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
RESULTS = HERE / "results"

# I default (arena=1,pattern=1,opt=all) non si rilanciano: hanno superato i 29 GB e
# portato PC A a 1,9 GB liberi prima che RamGuard li fermasse.
CONFIGS = [
    "arena=0,pattern=1,opt=all",
    "arena=1,pattern=0,opt=all",
    "arena=0,pattern=0,opt=all",
    "arena=0,pattern=0,opt=basic",
]


class PeakPrivate:
    def __init__(self, interval: float = 0.1):
        import psutil

        self.proc = psutil.Process()
        self.peak = 0
        self.interval = interval
        self._stop = threading.Event()
        self._t = threading.Thread(target=self._run, daemon=True)

    def _run(self):
        while not self._stop.is_set():
            self.peak = max(self.peak, self.proc.memory_info().private)
            time.sleep(self.interval)

    def __enter__(self):
        self._t.start()
        return self

    def __exit__(self, *exc):
        self._stop.set()
        self._t.join()
        self.peak = max(self.peak, self.proc.memory_info().private)


def run_one(spec: str, model: str) -> dict:
    import onnxruntime as ort

    from export_onnx import DEFAULT_PHOTO, OUT_DIR, RamGuard, compare, model_input, onnx_path
    from removebg import refine, registry

    cfg = dict(kv.split("=") for kv in spec.split(","))
    rec: dict = {"config": spec, "model": model}
    res = registry.SPECS[model].res
    image, _, _ = refine.load_image(str(DEFAULT_PHOTO))
    tensor = model_input(image, res)
    ref = np.load(OUT_DIR / f"{model}_{DEFAULT_PHOTO.stem}_torch_logits.npy")

    opts = ort.SessionOptions()
    opts.enable_cpu_mem_arena = cfg["arena"] == "1"
    opts.enable_mem_pattern = cfg["pattern"] == "1"
    opts.graph_optimization_level = {
        "all": ort.GraphOptimizationLevel.ORT_ENABLE_ALL,
        "basic": ort.GraphOptimizationLevel.ORT_ENABLE_BASIC,
    }[cfg["opt"]]
    opts.log_severity_level = 3

    with RamGuard(), PeakPrivate() as mem:
        base = mem.proc.memory_info().private
        t = time.perf_counter()
        sess = ort.InferenceSession(str(onnx_path(model, "fp32")), opts, providers=["CPUExecutionProvider"])
        rec["session_s"] = round(time.perf_counter() - t, 2)
        after_session = mem.proc.memory_info().private
        name = sess.get_inputs()[0].name
        t = time.perf_counter()
        out = sess.run(None, {name: tensor})[0]
        rec["inference_s"] = round(time.perf_counter() - t, 2)
    gb = 1024**3
    rec["private_before_gb"] = round(base / gb, 2)
    rec["private_after_session_gb"] = round(after_session / gb, 2)
    rec["private_peak_gb"] = round(mem.peak / gb, 2)
    rec.update({k: v for k, v in compare(ref, out).items() if k.startswith("alpha_max") or k.endswith("_soft")})
    return rec


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--model", default="birefnet_hr_matting")
    ap.add_argument("--one")
    args = ap.parse_args()

    if args.one:
        print("RECORD " + json.dumps(run_one(args.one, args.model)), flush=True)
        return 0

    records = []
    for spec in CONFIGS:
        print(f"--- {spec}", flush=True)
        proc = subprocess.run([sys.executable, __file__, "--model", args.model, "--one", spec],
                              cwd=HERE, capture_output=True, text=True)
        lines = [ln for ln in proc.stdout.splitlines() if ln.startswith("RECORD ")]
        if lines:
            rec = json.loads(lines[-1][7:])
        else:
            tail = (proc.stdout + proc.stderr).strip().splitlines()[-3:]
            rec = {"config": spec, "model": args.model, "error": f"exit {proc.returncode}: {' | '.join(tail)}"}
        print("   ", rec, flush=True)
        records.append(rec)
        out = RESULTS / f"onnx_mem_{args.model}.json"
        out.write_text(json.dumps({"date": time.strftime("%Y-%m-%d %H:%M"), "records": records}, indent=1),
                       encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
