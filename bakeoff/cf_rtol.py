"""Quanto costa la tolleranza del conjugate gradient, e quanto cambia l'alpha.

Motivo per cui esiste. La profilazione a piena risoluzione (results/cf_alltiles_*)
dice che il costo di `cf` e' `ichol` + `cg` per il 76-89%, e che le iterazioni del
`cg` crescono con la dimensione del problema (13 -> 22 -> 45 -> 80 sulla scala
2/4/13,5/24 MP). Il `cg` di pymatting ha `rtol=1e-7` di default e `refine.py` non
gli passa nessun `cg_kwargs`, quindi quella tolleranza non e' mai stata scelta:
e' stata ereditata.

Un alpha salvato a 16 bit ha una quantizzazione di 1/65535 = 1,5e-5. Risolvere a
1e-7 significa lavorare ~150 volte piu' fine del passo piu' piccolo
rappresentabile. Questo script misura se e' lavoro sprecato: per ogni tolleranza
riporta il tempo, le iterazioni totali e **di quanto l'alpha si discosta da quello
di riferimento**, in unita' che si possono giudicare (passi a 8 e a 16 bit).

Non modifica `refine.py`: sostituisce a runtime `_cf_on_window` con una versione
che inoltra `cg_kwargs`, cosi' il percorso misurato resta quello di produzione,
tiling compreso.

    python cf_rtol.py --image input_bigres\\ppm_08_...png --model birefnet_matting
"""

from __future__ import annotations

import argparse
import json
import time
from pathlib import Path

import numpy as np

from removebg import metrics
from removebg import refine

# 1e-7 e' il default di pymatting: e' il riferimento contro cui si misura tutto.
REFERENCE_RTOL = 1e-7
DEFAULT_RTOLS = [1e-7, 1e-6, 1e-5, 1e-4, 1e-3, 1e-2]


def make_patched_cf_on_window(rtol: float, counter: dict, discard_threshold: float = 1e-4):
    """`refine._cf_on_window` con `cg_kwargs` iniettato e le iterazioni contate."""
    from pymatting import estimate_alpha_cf, ichol

    def precond(A):
        return ichol(A, discard_threshold=discard_threshold, shifts=refine._ICHOL_SHIFTS)

    def _cf_on_window(image, trimap, y0, y1, x0, x1):
        sub_image = np.ascontiguousarray(
            np.clip(image[y0:y1, x0:x1], 0.0, 1.0).astype(np.float64)
        )
        sub_trimap = np.ascontiguousarray(trimap[y0:y1, x0:x1].astype(np.float64) / 255.0)

        if not (np.any(sub_trimap >= 1.0) and np.any(sub_trimap <= 0.0)):
            raise ValueError("finestra senza vincoli FG/BG")

        iters = [0]

        def callback(A, x, b, norm_b, r, norm_r):
            iters[0] += 1

        alpha = estimate_alpha_cf(
            sub_image,
            sub_trimap,
            preconditioner=precond,
            cg_kwargs={"rtol": rtol, "callback": callback},
        ).astype(np.float32)

        counter["iters"] += iters[0]
        counter["windows"] += 1
        return alpha

    return _cf_on_window


def run_one(image, alpha_coarse, rtol: float, discard_threshold: float = 1e-4) -> dict:
    counter = {"iters": 0, "windows": 0}
    original = refine._cf_on_window
    refine._cf_on_window = make_patched_cf_on_window(rtol, counter, discard_threshold)
    try:
        t = time.perf_counter()
        result = refine.refine_alpha(image, alpha_coarse, method="cf")
        wall = time.perf_counter() - t
    finally:
        refine._cf_on_window = original

    return {
        "rtol": rtol,
        "alpha": result.alpha,
        "refine_s": result.timings["refine"],
        "wall_s": wall,
        "cg_iters": counter["iters"],
        "windows": counter["windows"],
        "band_fraction": result.band_fraction,
    }


def compare(alpha: np.ndarray, ref: np.ndarray, band: np.ndarray) -> dict:
    d = np.abs(alpha.astype(np.float64) - ref.astype(np.float64))
    d_band = d[band] if band.any() else d.ravel()
    return {
        "max_abs": float(d.max()),
        "mean_abs_band": float(d_band.mean()),
        "px_over_8bit": int((d > 1 / 255).sum()),
        "px_over_16bit": int((d > 1 / 65535).sum()),
        "frac_band_over_8bit": float((d_band > 1 / 255).mean()),
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--image", type=Path, required=True)
    ap.add_argument("--model", default="birefnet_matting")
    ap.add_argument("--gt", type=Path, default=None, help="alpha ground-truth (stesso nome)")
    ap.add_argument("--cache", type=Path, default=Path("cache"))
    ap.add_argument("--rtols", default=",".join(str(r) for r in DEFAULT_RTOLS))
    ap.add_argument(
        "--discard-threshold",
        type=float,
        default=1e-4,
        help="parametro di ichol. 1e-4 e' il default di pymatting; 1e-3 e' l'ottimo misurato",
    )
    ap.add_argument("--out", type=Path, default=Path("results"))
    args = ap.parse_args()

    rtols = [float(r) for r in args.rtols.split(",")]
    if REFERENCE_RTOL not in rtols:
        rtols.insert(0, REFERENCE_RTOL)

    image, _, _ = refine.load_image(str(args.image))
    print(f"immagine {image.shape[1]}x{image.shape[0]} ({image.size / 3 / 1e6:.1f} MP)")

    key = args.cache / f"profile_alpha_{args.image.stem}_{args.model}_mp0.npy"
    if not key.exists():
        print(f"ERRORE: manca l'alpha grezzo in cache: {key}")
        print("Generalo con profile_cf.py sullo stesso --image e --model.")
        return 2
    alpha_coarse = np.load(key)
    print(f"alpha grezzo da cache: {key.name}  {alpha_coarse.shape}")

    gt = None
    if args.gt is not None:
        import cv2

        gt_path = args.gt / f"{args.image.stem}.png"
        if gt_path.exists():
            gt = cv2.imread(str(gt_path), cv2.IMREAD_UNCHANGED)
            if gt is not None and gt.ndim == 3:
                gt = gt[..., -1]
            print(f"ground-truth: {gt_path.name}")

    # Scaldare la JIT di numba: senza, la prima tolleranza della lista paga la
    # compilazione e sembra la piu' lenta. E' la trappola gia' vista sul profiler.
    print("warm-up JIT...", end="", flush=True)
    small = image[: min(400, image.shape[0]), : min(400, image.shape[1])]
    small_alpha = alpha_coarse[: max(1, alpha_coarse.shape[0] // 8), : max(1, alpha_coarse.shape[1] // 8)]
    try:
        refine.refine_alpha(small, small_alpha, method="cf")
    except Exception as exc:  # una finestra senza vincoli qui non e' un problema
        print(f" (saltato: {type(exc).__name__})", end="")
    print(" fatto")

    runs = []
    ref_alpha = None
    for rtol in rtols:
        print(f"\n--- rtol = {rtol:g} ---")
        r = run_one(image, alpha_coarse, rtol, args.discard_threshold)
        if ref_alpha is None:
            ref_alpha = r["alpha"]
        band = np.zeros(r["alpha"].shape, dtype=bool)
        band_px = refine._adaptive_band_px(alpha_coarse.shape[:2], image.shape[:2])
        import cv2

        tri = refine.build_trimap(alpha_coarse, band_px)
        tri_up = cv2.resize(tri, (image.shape[1], image.shape[0]), interpolation=cv2.INTER_NEAREST)
        band = tri_up == refine.TRIMAP_UNKNOWN

        row = {k: v for k, v in r.items() if k != "alpha"}
        row.update(compare(r["alpha"], ref_alpha, band))
        if gt is not None:
            row["band_mae"] = metrics.band_mae(r["alpha"], gt)
            row["grad"] = metrics.gradient_error(r["alpha"], gt)
            row["sad"] = metrics.sad(r["alpha"], gt)
        runs.append(row)
        print(
            f"    refine {row['refine_s']:.2f}s  iterazioni {row['cg_iters']} su "
            f"{row['windows']} finestre  max|delta| {row['max_abs']:.2e}  "
            f"px oltre 1/255: {row['px_over_8bit']}"
        )
        if gt is not None:
            print(f"    bordo-MAE {row['band_mae']:.6f}  Grad {row['grad']:.2f}  SAD {row['sad']:.2f}")

    ref = runs[0]
    print("\n" + "=" * 78)
    print(
        f"{'rtol':>8}{'refine s':>10}{'x rif':>7}{'iter':>7}{'x rif':>7}"
        f"{'max|d|':>10}{'px>1/255':>10}{'bordo-MAE':>11}"
    )
    for r in runs:
        bm = f"{r['band_mae']:.6f}" if "band_mae" in r else "-"
        print(
            f"{r['rtol']:>8.0e}{r['refine_s']:>10.2f}{r['refine_s'] / ref['refine_s']:>7.2f}"
            f"{r['cg_iters']:>7}{r['cg_iters'] / max(ref['cg_iters'], 1):>7.2f}"
            f"{r['max_abs']:>10.2e}{r['px_over_8bit']:>10}{bm:>11}"
        )

    args.out.mkdir(parents=True, exist_ok=True)
    out_path = args.out / f"cf_rtol_{args.image.stem}_{args.model}.json"
    out_path.write_text(
        json.dumps(
            {
                "image": args.image.stem,
                "model": args.model,
                "image_px": [int(image.shape[1]), int(image.shape[0])],
                "reference_rtol": REFERENCE_RTOL,
                "runs": runs,
            },
            indent=2,
        ),
        encoding="utf-8",
    )
    print(f"\nscritto {out_path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
