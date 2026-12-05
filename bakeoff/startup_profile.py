"""Scompone il costo di avvio a freddo del motore: dove vanno i ~56 s?

Misura del 2026-08-06 (docs/FASE-2-WORKER-CLI.md §1): `import torch` 9,2 s, primo
`registry.load` 46,7 s, secondo `registry.load` nello stesso processo 1,3 s. Quella
misura non diceva *cosa* costasse nei 46,7 s. Qui ogni passo e' cronometrato a parte,
in un processo fresco per ogni ripetizione, perche' il costo che interessa e' proprio
quello che un processo caldo non paga piu'.

Passi, nell'ordine in cui li paga il motore:

  import_base          numpy + cv2 (servono comunque a refine.py)
  import_torch         import torch
  import_transformers  from transformers import AutoConfig, AutoModelForImageSegmentation
  config               AutoConfig.from_pretrained: risoluzione sull'hub + codice remoto
  model                AutoModelForImageSegmentation.from_pretrained con config gia' pronta:
                       costruzione del modello + pesi
  to_device            eval() + to(device) + precisione, come registry._load_transformers_seg
  infer_1, infer_2     (solo con --inference) prima e seconda inferenza su un input finto:
                       la differenza e' il costo di riscaldamento
  unload               del + gc; poi RSS del processo "vuoto", cioe' quanto costerebbe in
                       RAM un processo residente che tiene le librerie ma non il modello
  reload               config + model + to_device di nuovo nello stesso processo
  pymatting            import di pymatting + prima chiamata di estimate_foreground_ml e
                       ichol su input minuscoli: e' la compilazione JIT di numba, che
                       la misura di agosto non includeva

Ogni configurazione si ripete con e senza HF_HUB_OFFLINE=1, per sapere quanto dei
secondi va in richieste di rete verso HuggingFace.

Uso:
    python startup_profile.py                      # tutte le configurazioni, 3 ripetizioni
    python startup_profile.py --reps 1 --models birefnet_lite
    python startup_profile.py --cprofile birefnet_hr_matting   # chi costa dentro 'model'
"""

from __future__ import annotations

import argparse
import json
import os
import statistics
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
RESULTS = HERE / "results"

STAGES = [
    "import_base",
    "import_torch",
    "import_transformers",
    "config",
    "model",
    "to_device",
    "infer_1",
    "infer_2",
    "unload",
    "reload",
    "pymatting",
]


def _rss_gb() -> float:
    import psutil

    return psutil.Process().memory_info().rss / (1024**3)


def child(model_key: str, inference: bool, cprofile_out: str | None) -> dict:
    """Un processo fresco: misura ogni passo e stampa un JSON sull'ultima riga."""
    t_start = time.perf_counter()
    times: dict[str, float] = {}
    rss: dict[str, float] = {}

    def stage(name: str, fn):
        t = time.perf_counter()
        out = fn()
        times[name] = time.perf_counter() - t
        rss[name] = _rss_gb()
        return out

    def _import_base():
        import cv2  # noqa: F401
        import numpy  # noqa: F401

    stage("import_base", _import_base)
    rss["python_bare"] = rss["import_base"]

    torch = stage("import_torch", lambda: __import__("torch"))

    def _import_transformers():
        from transformers import AutoConfig, AutoModelForImageSegmentation

        return AutoConfig, AutoModelForImageSegmentation

    AutoConfig, AutoModel = stage("import_transformers", _import_transformers)

    from removebg import registry

    spec = registry.SPECS[model_key]
    device, half, reason = registry.pick_device()

    def _config():
        return AutoConfig.from_pretrained(spec.repo, revision=spec.revision, trust_remote_code=True)

    def _model(config):
        if cprofile_out is None:
            return AutoModel.from_pretrained(spec.repo, revision=spec.revision, config=config, trust_remote_code=True)
        import cProfile
        import pstats

        prof = cProfile.Profile()
        prof.enable()
        m = AutoModel.from_pretrained(spec.repo, revision=spec.revision, config=config, trust_remote_code=True)
        prof.disable()
        with open(cprofile_out, "w", encoding="utf-8") as fh:
            pstats.Stats(prof, stream=fh).sort_stats("cumulative").print_stats(60)
        return m

    def _to_device(m):
        # Stessa sequenza di registry._load_transformers_seg.
        m.eval().to(device)
        if half and device == "cuda":
            m.half()
        else:
            m.float()
        return m

    config = stage("config", _config)
    model = stage("model", lambda: _model(config))
    model = stage("to_device", lambda: _to_device(model))
    rss["with_model"] = _rss_gb()

    if inference:
        import numpy as np

        dtype = next(model.parameters()).dtype
        x = torch.from_numpy(
            np.random.default_rng(0).random((1, 3, spec.res, spec.res), dtype=np.float32)
        ).to(device, dtype)

        def _infer():
            with torch.no_grad():
                model(x)
            if device == "cuda":
                torch.cuda.synchronize()

        stage("infer_1", _infer)
        stage("infer_2", _infer)

    def _unload():
        nonlocal model, config
        import gc

        del model, config
        gc.collect()
        if device == "cuda":
            torch.cuda.empty_cache()

    stage("unload", _unload)
    rss["empty_process"] = rss["unload"]

    def _reload():
        c = _config()
        m = AutoModel.from_pretrained(spec.repo, revision=spec.revision, config=c, trust_remote_code=True)
        return _to_device(m)

    model = stage("reload", _reload)
    del model

    def _pymatting():
        import numpy as np
        from pymatting import estimate_foreground_ml, ichol
        import scipy.sparse

        rng = np.random.default_rng(0)
        img = rng.random((32, 32, 3))
        alpha = rng.random((32, 32))
        estimate_foreground_ml(img, alpha)
        a = scipy.sparse.random(64, 64, density=0.1, random_state=0, format="csr")
        ichol((a @ a.T + scipy.sparse.identity(64) * 64).tocsc())

    stage("pymatting", _pymatting)

    return {
        "model": model_key,
        "device": device,
        "half": half,
        "device_reason": reason,
        "hf_hub_offline": os.environ.get("HF_HUB_OFFLINE", ""),
        "inference": inference,
        "times_s": times,
        "rss_gb": rss,
        "in_process_total_s": time.perf_counter() - t_start,
    }


def run_child(model_key: str, offline: bool, inference: bool, cprofile_out: str | None = None) -> dict:
    env = dict(os.environ)
    env.pop("HF_HUB_OFFLINE", None)
    if offline:
        env["HF_HUB_OFFLINE"] = "1"
    cmd = [sys.executable, str(Path(__file__).resolve()), "--child", model_key]
    if inference:
        cmd.append("--inference")
    if cprofile_out:
        cmd += ["--cprofile-out", cprofile_out]
    t = time.perf_counter()
    proc = subprocess.run(cmd, cwd=HERE, env=env, capture_output=True, text=True)
    wall = time.perf_counter() - t
    if proc.returncode != 0:
        raise RuntimeError(f"figlio fallito ({model_key}, offline={offline}):\n{proc.stderr[-3000:]}")
    rec = json.loads(proc.stdout.strip().splitlines()[-1])
    # Il tempo dal lancio del processo all'uscita, compreso l'avvio dell'interprete
    # e lo spegnimento: e' quello che vedrebbe l'utente.
    rec["process_wall_s"] = wall
    return rec


def bare_python_s(reps: int) -> list[float]:
    out = []
    for _ in range(reps):
        t = time.perf_counter()
        subprocess.run([sys.executable, "-c", "pass"], check=True)
        out.append(time.perf_counter() - t)
    return out


def importtime_top(n: int = 25) -> list[tuple[str, float]]:
    """I moduli con il costo cumulativo piu' alto secondo `python -X importtime`."""
    code = (
        "import cv2, numpy; import torch; "
        "from transformers import AutoConfig, AutoModelForImageSegmentation; "
        "import pymatting"
    )
    proc = subprocess.run(
        [sys.executable, "-X", "importtime", "-c", code], capture_output=True, text=True, check=True
    )
    top_level = []
    for line in proc.stderr.splitlines():
        if not line.startswith("import time:") or "cumulative" in line:
            continue
        _, cum_us, name = line.split("|")
        # Formato: "import time: <self> | <cumulativo> | <rientro><modulo>". Il rientro
        # dice la profondita': il primo livello ha uno spazio solo, e i sottomoduli
        # sono gia' compresi nel suo cumulativo.
        if not name.startswith("  "):
            top_level.append((name.strip(), int(cum_us) / 1e6))
    return sorted(top_level, key=lambda r: -r[1])[:n]


def summarize(records: list[dict]) -> None:
    groups: dict[tuple[str, bool], list[dict]] = {}
    for r in records:
        groups.setdefault((r["model"], r["hf_hub_offline"] == "1"), []).append(r)
    for (model, offline), recs in groups.items():
        print(f"\n== {model}  HF_HUB_OFFLINE={'1' if offline else '0'}  ({len(recs)} ripetizioni)")
        for st in STAGES + ["in_process_total_s", "process_wall_s"]:
            vals = [
                r["times_s"][st] if st in r["times_s"] else r.get(st)
                for r in recs
                if st in r["times_s"] or st in r
            ]
            vals = [v for v in vals if v is not None]
            if not vals:
                continue
            print(
                f"  {st:22s} mediana {statistics.median(vals):7.2f} s"
                f"   min {min(vals):7.2f}   max {max(vals):7.2f}"
            )
        rss = recs[0]["rss_gb"]
        print(
            "  RSS (GB): dopo import_base {:.2f}, con modello {:.2f}, processo vuoto dopo unload {:.2f}".format(
                rss["python_bare"], rss["with_model"], rss["empty_process"]
            )
        )


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--child", help=argparse.SUPPRESS)
    ap.add_argument("--inference", action="store_true", help=argparse.SUPPRESS)
    ap.add_argument("--cprofile-out", help=argparse.SUPPRESS)
    ap.add_argument("--models", nargs="+", default=["birefnet_hr_matting", "birefnet_lite"])
    ap.add_argument("--reps", type=int, default=3)
    ap.add_argument("--cprofile", metavar="MODEL", help="profila 'model' (from_pretrained) per quel modello")
    ap.add_argument("--skip-inference", action="store_true",
                    help="nessuna inferenza: su CPU hr_matting costa 138 s a colpo e la prima "
                    "non e' piu' lenta della seconda (misurato), quindi non serve ripeterla")
    args = ap.parse_args()

    if args.child:
        rec = child(args.child, args.inference, args.cprofile_out)
        print(json.dumps(rec))
        return 0

    RESULTS.mkdir(exist_ok=True)

    if args.cprofile:
        out = RESULTS / f"startup_cprofile_{args.cprofile}.txt"
        run_child(args.cprofile, offline=True, inference=False, cprofile_out=str(out))
        print(f"profilo in {out}")
        return 0

    bare = bare_python_s(3)
    print(f"python -c pass: {[round(b, 2) for b in bare]} s")
    imports = importtime_top()
    print("moduli piu' costosi all'import (cumulativo):")
    for name, s in imports:
        print(f"  {s:7.2f} s  {name}")

    records = []
    for model_key in args.models:
        for offline in (False, True):
            for rep in range(args.reps):
                # L'inferenza solo alla prima ripetizione: su CPU costa quanto tutto
                # il resto e non cambia fra una ripetizione e l'altra.
                inference = rep == 0 and not args.skip_inference
                print(f"... {model_key} offline={offline} rip. {rep + 1}/{args.reps}", flush=True)
                rec = run_child(model_key, offline, inference)
                rec["rep"] = rep
                records.append(rec)
                print(
                    f"    processo {rec['process_wall_s']:.1f} s, "
                    + ", ".join(f"{k} {v:.1f}" for k, v in rec["times_s"].items()),
                    flush=True,
                )

    summarize(records)
    out = RESULTS / "startup_profile.json"
    out.write_text(
        json.dumps(
            {
                "date": time.strftime("%Y-%m-%d %H:%M"),
                "python_bare_s": bare,
                "importtime_top": imports,
                "records": records,
            },
            indent=2,
        ),
        encoding="utf-8",
    )
    print(f"\nrisultati in {out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
