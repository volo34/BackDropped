"""Benchmark ONNX Runtime vs PyTorch, CPU vs DirectML.

Motivo: su questa macchina BiRefNet_lite (Swin-T, il modello PIU' LEGGERO) costa
15.5s per foto in PyTorch su CPU. Se quello e' il pavimento, Swin-L a 2048 costa
minuti e il profilo hardware MED non esiste. Prima di scegliere i modelli serve
sapere se il backend puo' cambiare l'ordine di grandezza.

DirectML e' testato perche' e' l'unico modo di usare la Quadro P620 senza
scaricare 2.5 GB di torch-CUDA, e perche' funziona anche sulla Intel UHD
integrata: due acceleratori in piu' da misurare a costo quasi zero.

    python bench_onnx.py
    python bench_onnx.py --repeat 5 --providers cpu,dml
"""

from __future__ import annotations

import argparse
import sys
import time

import numpy as np

from removebg import registry

# Export ufficiali di onnx-community. Il lite e' l'unico che vale benchmarkare
# per primo: se ONNX non aiuta sul piu' piccolo, non aiutera' sul piu' grande.
# Ogni repository ha il commit fissato (main al 2026-12-01).
ONNX_REPOS = {
    "birefnet_lite": ("onnx-community/BiRefNet_lite-ONNX", 1024),
    "birefnet_general": ("onnx-community/BiRefNet-ONNX", 1024),
}
ONNX_REVISIONS = {
    "onnx-community/BiRefNet_lite-ONNX": "de15b22ba131738a16dff04aab8bdf8dc32e3ac1",
    "onnx-community/BiRefNet-ONNX": "534d3c82d3bb8b2f0867db6dfbc3a525b8e42f67",
}

PROVIDER_MAP = {
    "cpu": "CPUExecutionProvider",
    "dml": "DmlExecutionProvider",
    "cuda": "CUDAExecutionProvider",
}


def synthetic_photo(h: int = 1200, w: int = 1800) -> np.ndarray:
    yy, xx = np.mgrid[0:h, 0:w]
    img = np.zeros((h, w, 3), dtype=np.float32)
    img[..., 2] = 0.55 + 0.35 * (1 - yy / h)
    img[..., 1] = 0.45 + 0.30 * (1 - yy / h)
    img[..., 0] = 0.35 + 0.25 * (1 - yy / h)
    cy, cx = h * 0.62, w * 0.5
    body = ((xx - cx) / (w * 0.13)) ** 2 + ((yy - cy) / (h * 0.30)) ** 2 <= 1.0
    head = ((xx - cx) / (w * 0.055)) ** 2 + ((yy - h * 0.26) / (h * 0.10)) ** 2 <= 1.0
    img[body | head] = np.array([0.18, 0.14, 0.12], dtype=np.float32)
    return img


def prepare_input(image: np.ndarray, res: int) -> np.ndarray:
    import cv2

    square = cv2.resize(image, (res, res), interpolation=cv2.INTER_AREA)
    normed = (square - registry.IMAGENET_MEAN) / registry.IMAGENET_STD
    return normed.transpose(2, 0, 1)[None].astype(np.float32)


def bench_onnx(
    model_key: str, provider_key: str, fp16: bool, tensor: np.ndarray, repeat: int
) -> tuple[float | None, str]:
    import onnxruntime as ort
    from huggingface_hub import hf_hub_download

    repo, _ = ONNX_REPOS[model_key]
    filename = "onnx/model_fp16.onnx" if fp16 else "onnx/model.onnx"
    try:
        path = hf_hub_download(repo_id=repo, filename=filename, revision=ONNX_REVISIONS[repo])
    except Exception as exc:  # noqa: BLE001
        return None, f"download fallito: {type(exc).__name__}: {exc}"

    provider = PROVIDER_MAP[provider_key]
    available = ort.get_available_providers()
    if provider not in available:
        return None, f"{provider} non disponibile (presenti: {available})"

    opts = ort.SessionOptions()
    opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    # I warning "Could not find a CPU kernel ... can't constant fold Sub" sono
    # innocui (constant folding parziale) ma sono centinaia e rendono illeggibile
    # l'output del benchmark.
    opts.log_severity_level = 3
    try:
        t = time.perf_counter()
        sess = ort.InferenceSession(path, opts, providers=[provider])
        load_s = time.perf_counter() - t
    except Exception as exc:  # noqa: BLE001
        return None, f"sessione fallita: {type(exc).__name__}: {exc}"

    # VERIFICA CHE IL PROVIDER SIA DAVVERO ATTIVO, non solo richiesto.
    #
    # onnxruntime accetta senza protestare un provider che poi non riesce a
    # istanziare, e ricade sulla CPU in silenzio. `get_available_providers()` non
    # basta a scoprirlo: elenca i provider COMPILATI nel pacchetto, non quelli
    # istanziabili su questa macchina. Succede davvero: onnxruntime-gpu 1.28
    # dichiara CUDAExecutionProvider ma la sua DLL cerca cublasLt64_13.dll (CUDA
    # 13), che con torch cu126 non c'e'.
    #
    # Senza questo controllo il benchmark riportava "onnx / cuda / fp32 -> 7.42s
    # OK" quando stava misurando la CPU -- e infatti quel numero era identico a
    # "onnx / cpu / fp32 -> 7.44s". Una misura che mente e' peggio di una mancante.
    actual = list(sess.get_providers())
    if not actual or actual[0] != provider:
        return None, (
            f"RICADUTA SILENZIOSA: richiesto {provider}, attivi {actual}. "
            f"Il provider e' compilato nel pacchetto ma non istanziabile su questa "
            f"macchina (dipendenze CUDA/cuDNN mancanti o incompatibili)."
        )

    # La dtype dell'input va LETTA dal grafo, non dedotta dal nome del file:
    # model_fp16.onnx tiene i pesi in fp16 ma mantiene l'ingresso in float32 con
    # un Cast iniziale. Assumere il contrario fa fallire tutto con
    # "Unexpected input data type".
    inp = sess.get_inputs()[0]
    input_name = inp.name
    dtype = np.float16 if "float16" in inp.type else np.float32
    feed_tensor = tensor.astype(dtype)

    timings = []
    try:
        for _ in range(repeat):
            t = time.perf_counter()
            outputs = sess.run(None, {input_name: feed_tensor})
            timings.append(time.perf_counter() - t)
    except Exception as exc:  # noqa: BLE001
        return None, f"inferenza fallita: {type(exc).__name__}: {exc}"

    # L'ultimo output e' la mappa finale. Verifichiamo che sia sensata: un
    # provider che restituisce zeri e' "veloce" ma inutile, ed e' un guasto che
    # si vede solo controllando.
    final = np.asarray(outputs[-1], dtype=np.float32)
    alpha = 1.0 / (1.0 + np.exp(-final.squeeze()))
    spread = float(alpha.max() - alpha.min())
    fg_frac = float((alpha > 0.5).mean())
    steady = min(timings[1:]) if len(timings) > 1 else timings[0]
    sanity = (
        "OK"
        if spread > 0.3
        else f"SOSPETTO (alpha piatto, spread {spread:.3f})"
    )
    detail = (
        f"load {load_s:.1f}s, warmup {timings[0]:.2f}s, steady {steady:.2f}s, "
        f"FG {fg_frac * 100:.1f}%, {sanity}"
    )
    return steady, detail


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--model", default="birefnet_lite", choices=list(ONNX_REPOS))
    ap.add_argument(
        "--providers",
        default="auto",
        help="auto = tutti quelli che onnxruntime dichiara disponibili. "
        "Sceglierne a mano rischia di misurare l'assenza di un provider invece "
        "della sua prestazione.",
    )
    ap.add_argument("--repeat", type=int, default=3)
    ap.add_argument("--torch-baseline", action="store_true", default=True)
    args = ap.parse_args()

    try:
        import onnxruntime as ort
    except ImportError:
        print("onnxruntime non installato: pip install onnxruntime-directml", file=sys.stderr)
        return 2

    available = ort.get_available_providers()
    print(f"onnxruntime {ort.__version__}")
    print(f"provider disponibili: {available}")
    if "CUDAExecutionProvider" not in available:
        # Va detto, perche' altrimenti si legge "DirectML e' lento" quando la
        # verita' e' "l'EP CUDA non era nemmeno installato". Errore commesso
        # davvero: sulla RTX 2070 era stato installato onnxruntime-directml.
        print(
            "  NOTA: CUDAExecutionProvider assente. Se questa macchina ha una GPU\n"
            "  NVIDIA, il confronto NON include l'EP CUDA. Serve onnxruntime-gpu\n"
            "  al posto di onnxruntime-directml (si escludono a vicenda)."
        )
    print()

    if args.providers == "auto":
        # Si prova solo quello che esiste davvero.
        wanted = [k for k, v in PROVIDER_MAP.items() if v in available]
    else:
        wanted = [p.strip() for p in args.providers.split(",") if p.strip()]

    image = synthetic_photo()
    _, res = ONNX_REPOS[args.model]
    tensor = prepare_input(image, res)
    print(f"modello: {args.model} @ {res}px, immagine {image.shape[1]}x{image.shape[0]}")
    print(f"ripetizioni: {args.repeat} (la prima e' warmup)\n")

    rows: list[tuple[str, float | None, str]] = []

    if args.torch_baseline:
        # Si misura PyTorch su OGNI configurazione che la macchina permette, non
        # solo su CPU: su una macchina CUDA il baseline vero e' torch+CUDA, e
        # confrontare ONNX con torch-su-CPU e' un confronto che non dice niente.
        torch_configs: list[tuple[str, str, bool]] = [("torch / cpu / fp32", "cpu", False)]
        try:
            import torch

            if torch.cuda.is_available():
                torch_configs.append(("torch / cuda / fp16", "cuda", True))
                torch_configs.append(("torch / cuda / fp32", "cuda", False))
        except ImportError:
            pass

        for label, device, half in torch_configs:
            print(f"--- {label} ---")
            try:
                model = registry.load(args.model, device=device, half=half)
                timings = []
                for _ in range(args.repeat):
                    _, secs = model.predict(image)
                    timings.append(secs)
                model.unload()
                steady = min(timings[1:]) if len(timings) > 1 else timings[0]
                detail = f"warmup {timings[0]:.2f}s, steady {steady:.2f}s"
                print(f"  {detail}\n")
                rows.append((label, steady, detail))
            except Exception as exc:  # noqa: BLE001
                print(f"  fallito: {type(exc).__name__}: {exc}\n")
                rows.append((label, None, f"{type(exc).__name__}: {exc}"))

    for provider_key in wanted:
        if provider_key not in PROVIDER_MAP:
            print(f"provider sconosciuto: {provider_key}")
            continue
        for fp16 in (False, True):
            label = f"onnx / {provider_key} / {'fp16' if fp16 else 'fp32'}"
            print(f"--- {label} ---")
            steady, detail = bench_onnx(args.model, provider_key, fp16, tensor, args.repeat)
            print(f"  {detail}\n")
            rows.append((label, steady, detail))

    print("=" * 78)
    print(f"{'configurazione':<28} {'steady s':>10}  {'vs cpu':>7}   note")
    print("-" * 78)
    ok_rows = [(n, s) for n, s, _ in rows if s is not None]
    best = min((s for _, s in ok_rows), default=None)
    # Riferimento esplicito: torch su CPU fp32. Il "vs cpu" va letto come "quante
    # volte piu' veloce del PyTorch su CPU di questa stessa macchina".
    baseline = next((s for n, s, _ in rows if n == "torch / cpu / fp32" and s), None)
    for name, steady, detail in rows:
        if steady is None:
            # Solo ASCII: questo output finisce in un log che PowerShell rilegge
            # come CP1252, e un em-dash si trasformerebbe in caratteri spuri.
            print(f"{name:<28} {'n/d':>10}  {'':>7}   {detail[:80]}")
        else:
            mark = "  <-- migliore" if steady == best else ""
            speedup = f"{baseline / steady:>6.1f}x" if baseline else ""
            print(f"{name:<28} {steady:>10.2f}  {speedup:>7}   {detail[:52]}{mark}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
