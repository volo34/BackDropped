"""Verifica che i modelli si carichino e producano un alpha sensato.

Separato da test_refine.py perche' scarica pesi da HuggingFace (da 180 MB a ~1 GB
per modello) e va lanciato consapevolmente. Serve a scoprire i problemi di
compatibilita' PRIMA di far preparare un test set di 25 foto: il codice remoto di
BiRefNet e' scritto per transformers 4.x e qui girano le 5.x.

    python test_models.py                      # solo birefnet_lite (il piu' leggero)
    python test_models.py --models default
    python test_models.py --models all
"""

from __future__ import annotations

import argparse
import sys
import time

import numpy as np

from removebg import refine
from removebg import registry


def synthetic_photo(h: int = 1200, w: int = 1800) -> np.ndarray:
    """Una scena con un soggetto chiaro: serve a verificare che il modello
    produca un alpha *strutturato*, non che sia accurato. Rumore casuale non
    andrebbe bene: un modello sano ci restituirebbe alpha vuoto e non
    distingueremmo 'modello rotto' da 'niente da segmentare'."""
    yy, xx = np.mgrid[0:h, 0:w]
    img = np.zeros((h, w, 3), dtype=np.float32)
    # Cielo a gradiente
    img[..., 2] = 0.55 + 0.35 * (1 - yy / h)
    img[..., 1] = 0.45 + 0.30 * (1 - yy / h)
    img[..., 0] = 0.35 + 0.25 * (1 - yy / h)
    # Un "soggetto": ellisse scura centrale con una testa
    cy, cx = h * 0.62, w * 0.5
    body = ((xx - cx) / (w * 0.13)) ** 2 + ((yy - cy) / (h * 0.30)) ** 2 <= 1.0
    head = ((xx - cx) / (w * 0.055)) ** 2 + ((yy - h * 0.26) / (h * 0.10)) ** 2 <= 1.0
    subject = body | head
    img[subject] = np.array([0.18, 0.14, 0.12], dtype=np.float32)
    return img


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--models", default="birefnet_lite")
    ap.add_argument("--device", default="auto", choices=["auto", "cpu", "cuda"])
    ap.add_argument(
        "--repeat",
        type=int,
        default=1,
        help="inferenze ripetute: la prima include il warmup, le successive sono lo "
        "steady-state — cioe' quello che conta, dato che il prodotto usa un worker "
        "persistente che tiene il modello caldo",
    )
    ap.add_argument("--threads", type=int, default=0, help="torch.set_num_threads (0 = default)")
    args = ap.parse_args()

    if args.threads > 0:
        import torch

        torch.set_num_threads(args.threads)

    if args.models == "default":
        keys = list(registry.DEFAULT_MODELS)
    elif args.models == "all":
        keys = list(registry.SPECS)
    else:
        keys = [k.strip() for k in args.models.split(",") if k.strip()]

    if args.device == "auto":
        device, half, why = registry.pick_device()
    else:
        device, half, why = args.device, args.device == "cuda", "forzato"
    print(f"Device: {device} (half={half}) — {why}\n")

    image = synthetic_photo()
    print(f"Immagine di prova: {image.shape[1]}x{image.shape[0]}\n")

    results: list[tuple[str, bool, str]] = []
    for key in keys:
        spec = registry.SPECS[key]
        print(f"--- {key} ({spec.repo}, {spec.res}px) ---")
        t = time.perf_counter()
        try:
            model = registry.load(key, device=device, half=half)
        except registry.ModelUnavailable as exc:
            print(f"  NON DISPONIBILE: {exc}\n")
            results.append((key, False, str(exc)))
            continue
        except Exception as exc:  # noqa: BLE001
            import traceback

            traceback.print_exc(limit=6)
            results.append((key, False, f"{type(exc).__name__}: {exc}"))
            print()
            continue
        load_s = time.perf_counter() - t
        print(f"  caricato in {load_s:.1f}s ({model.dtype})")

        timings: list[float] = []
        try:
            for run in range(max(args.repeat, 1)):
                alpha, infer_s = model.predict(image)
                timings.append(infer_s)
                label = "warmup" if run == 0 and args.repeat > 1 else f"run {run + 1}"
                print(f"  {label}: {infer_s:.2f}s")
        except Exception as exc:  # noqa: BLE001
            import traceback

            traceback.print_exc(limit=6)
            results.append((key, False, f"inferenza: {type(exc).__name__}: {exc}"))
            model.unload()
            print()
            continue

        steady = min(timings[1:]) if len(timings) > 1 else timings[0]
        infer_s = steady

        problems = []
        if alpha.ndim != 2:
            problems.append(f"alpha non 2D: {alpha.shape}")
        if not np.isfinite(alpha).all():
            problems.append("contiene NaN/inf")
        spread = float(alpha.max() - alpha.min())
        if spread < 0.3:
            problems.append(f"alpha piatto (spread {spread:.3f}): probabile modello rotto")
        soft = float(((alpha > 0.05) & (alpha < 0.95)).mean())

        print(
            f"  alpha {alpha.shape[1]}x{alpha.shape[0]} "
            f"range [{alpha.min():.3f}, {alpha.max():.3f}] "
            f"copertura FG {float((alpha > 0.5).mean()) * 100:.1f}% "
            f"banda morbida {soft * 100:.2f}% "
            f"in {infer_s:.2f}s"
        )

        # La pipeline completa deve girare sull'alpha vero del modello, non solo
        # su quello sintetico dei test unitari.
        try:
            t = time.perf_counter()
            result = refine.refine_alpha(image, alpha, method="guided")
            fg = refine.estimate_foreground(image, result.alpha)
            pipe_s = time.perf_counter() - t
            print(
                f"  pipeline refine+fg: {pipe_s:.2f}s, banda "
                f"{result.band_fraction * 100:.2f}%, fg range "
                f"[{fg.min():.3f}, {fg.max():.3f}]"
            )
        except Exception as exc:  # noqa: BLE001
            problems.append(f"pipeline: {type(exc).__name__}: {exc}")

        model.unload()
        if problems:
            for p in problems:
                print(f"  PROBLEMA: {p}")
            results.append((key, False, "; ".join(problems)))
        else:
            detail = f"{load_s:.1f}s load, {infer_s:.2f}s inferenza"
            if len(timings) > 1:
                detail += f" (warmup {timings[0]:.2f}s, steady min {steady:.2f}s)"
            results.append((key, True, detail))
        print()

    print("=" * 64)
    for key, ok, detail in results:
        print(f"  [{'ok  ' if ok else 'FAIL'}] {key} — {detail}")
    n_ok = sum(1 for _, ok, _ in results if ok)
    print(f"\n{n_ok}/{len(results)} modelli funzionanti")
    return 0 if n_ok > 0 else 1


if __name__ == "__main__":
    sys.exit(main())
