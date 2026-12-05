"""Il compromesso fra costruire il precondizionatore e iterare il gradiente coniugato.

Motivo per cui esiste. A piena risoluzione, sul percorso di produzione (tiling
compreso), il costo di `cf` si divide cosi' (results/cf_alltiles_*, macchina scarica):

    ichol        36-47%
    cg           34-53%
    laplacian     7-20%
    sottomatrici  2-4%

`cf_rtol.py` ha gia' mostrato che allentare la tolleranza del `cg` compra poco:
tagliando il 58% delle iterazioni il tempo scende solo del 24%, perche' `ichol` e'
un costo fisso che non dipende dalla tolleranza. Il pavimento misurato e' ~15,6 s
su 25,3 s.

Quindi il bersaglio e' `ichol`. Ha un parametro mai toccato, `discard_threshold`
(default 1e-4): piu' alto = fattorizzazione piu' rada, piu' veloce da costruire, ma
piu' debole, quindi piu' iterazioni di `cg`. I due costi si scambiano il lavoro e
da qualche parte c'e' un ottimo. All'estremo c'e' `jacobi`, che costa quasi zero a
costruire ed e' il precondizionatore piu' debole possibile.

Questo script misura il compromesso end-to-end sul percorso reale, separando il
tempo di costruzione del precondizionatore da quello delle iterazioni.

    python cf_precond.py --image input_bigres\\ppm_08_...png --model birefnet_matting
"""

from __future__ import annotations

import argparse
import json
import time
from pathlib import Path

import numpy as np

from removebg import metrics
from removebg import refine

# (etichetta, costruttore) - il primo e' la configurazione attuale di refine.py
def build_configs():
    from pymatting import ichol, jacobi

    def mk_ichol(dt: float):
        return lambda A: ichol(A, discard_threshold=dt, shifts=refine._ICHOL_SHIFTS)

    return [
        ("ichol dt=1e-4 (attuale)", mk_ichol(1e-4)),
        ("ichol dt=1e-3", mk_ichol(1e-3)),
        ("ichol dt=1e-2", mk_ichol(1e-2)),
        ("ichol dt=1e-1", mk_ichol(1e-1)),
        ("jacobi", lambda A: jacobi(A)),
    ]


def make_patched(precond_factory, acc: dict):
    """`_cf_on_window` con precondizionatore scelto, tempi e iterazioni separati."""
    from pymatting import cf_laplacian, cg
    from pymatting.util.util import trimap_split

    def _cf_on_window(image, trimap, y0, y1, x0, x1):
        sub_image = np.ascontiguousarray(
            np.clip(image[y0:y1, x0:x1], 0.0, 1.0).astype(np.float64)
        )
        sub_trimap = np.ascontiguousarray(trimap[y0:y1, x0:x1].astype(np.float64) / 255.0)

        if not (np.any(sub_trimap >= 1.0) and np.any(sub_trimap <= 0.0)):
            raise ValueError("finestra senza vincoli FG/BG")

        # Ripete estimate_alpha_cf a mano solo per poter cronometrare gli stadi
        # separatamente. La sequenza e' identica a quella di pymatting.
        is_fg, is_bg, is_known, is_unknown = trimap_split(sub_trimap)

        t = time.perf_counter()
        L = cf_laplacian(sub_image, is_known=is_known)
        acc["laplacian"] += time.perf_counter() - t

        t = time.perf_counter()
        L_U = L[is_unknown, :][:, is_unknown]
        R = L[is_unknown, :][:, is_known]
        acc["submatrix"] += time.perf_counter() - t

        t = time.perf_counter()
        M = precond_factory(L_U)
        acc["precond"] += time.perf_counter() - t

        iters = [0]

        def callback(A, x, b, norm_b, r, norm_r):
            iters[0] += 1

        rhs = -R.dot(is_fg[is_known])
        t = time.perf_counter()
        x = sub_trimap.copy().ravel()
        x[is_unknown] = cg(L_U, rhs, M=M, callback=callback)
        acc["cg"] += time.perf_counter() - t

        acc["iters"] += iters[0]
        acc["windows"] += 1
        acc["nnz_LU"] += int(L_U.nnz)
        return np.clip(x, 0, 1).reshape(sub_trimap.shape).astype(np.float32)

    return _cf_on_window


def run_one(image, alpha_coarse, label, factory) -> dict:
    acc = {k: 0.0 for k in ("laplacian", "submatrix", "precond", "cg")}
    acc.update({"iters": 0, "windows": 0, "nnz_LU": 0})
    original = refine._cf_on_window
    refine._cf_on_window = make_patched(factory, acc)
    try:
        result = refine.refine_alpha(image, alpha_coarse, method="cf")
    finally:
        refine._cf_on_window = original
    row = {"label": label, "refine_s": result.timings["refine"]}
    row.update(acc)
    return row, result.alpha


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--image", type=Path, required=True)
    ap.add_argument("--model", default="birefnet_matting")
    ap.add_argument("--gt", type=Path, default=None)
    ap.add_argument("--cache", type=Path, default=Path("cache"))
    ap.add_argument("--out", type=Path, default=Path("results"))
    args = ap.parse_args()

    image, _, _ = refine.load_image(str(args.image))
    key = args.cache / f"profile_alpha_{args.image.stem}_{args.model}_mp0.npy"
    if not key.exists():
        print(f"ERRORE: manca l'alpha grezzo in cache: {key}")
        return 2
    alpha_coarse = np.load(key)
    print(f"immagine {image.shape[1]}x{image.shape[0]}  alpha grezzo {alpha_coarse.shape}")

    gt = None
    if args.gt is not None:
        import cv2

        p = args.gt / f"{args.image.stem}.png"
        if p.exists():
            gt = cv2.imread(str(p), cv2.IMREAD_UNCHANGED)
            if gt is not None and gt.ndim == 3:
                gt = gt[..., -1]

    configs = build_configs()

    print("warm-up JIT...", end="", flush=True)
    try:
        refine.refine_alpha(image[:400, :400], alpha_coarse[:128, :128], method="cf")
    except Exception:
        pass
    print(" fatto")

    rows = []
    ref_alpha = None
    for label, factory in configs:
        print(f"\n--- {label} ---")
        try:
            row, alpha = run_one(image, alpha_coarse, label, factory)
        except Exception as exc:
            print(f"    FALLITO: {type(exc).__name__}: {exc}")
            rows.append({"label": label, "error": f"{type(exc).__name__}: {exc}"})
            continue
        if ref_alpha is None:
            ref_alpha = alpha
        d = np.abs(alpha.astype(np.float64) - ref_alpha.astype(np.float64))
        row["max_abs_vs_ref"] = float(d.max())
        row["px_over_8bit"] = int((d > 1 / 255).sum())
        if gt is not None:
            row["band_mae"] = metrics.band_mae(alpha, gt)
            row["grad"] = metrics.gradient_error(alpha, gt)
        rows.append(row)
        print(
            f"    refine {row['refine_s']:.2f}s = precond {row['precond']:.2f} + "
            f"cg {row['cg']:.2f} + lapl {row['laplacian']:.2f} + sub {row['submatrix']:.2f}"
        )
        print(
            f"    iterazioni {row['iters']} su {row['windows']} finestre   "
            f"max|delta| {row['max_abs_vs_ref']:.2e}"
            + (f"   bordo-MAE {row['band_mae']:.6f}" if gt is not None else "")
        )

    ok = [r for r in rows if "error" not in r]
    base = ok[0] if ok else None
    print("\n" + "=" * 92)
    print(
        f"{'configurazione':<26}{'refine s':>9}{'x base':>8}{'precond':>9}{'cg':>8}"
        f"{'iter':>7}{'max|d|':>10}{'bordo-MAE':>11}"
    )
    for r in rows:
        if "error" in r:
            print(f"{r['label']:<26}   {r['error']}")
            continue
        bm = f"{r['band_mae']:.6f}" if "band_mae" in r else "-"
        print(
            f"{r['label']:<26}{r['refine_s']:>9.2f}{r['refine_s'] / base['refine_s']:>8.2f}"
            f"{r['precond']:>9.2f}{r['cg']:>8.2f}{r['iters']:>7}"
            f"{r['max_abs_vs_ref']:>10.2e}{bm:>11}"
        )

    args.out.mkdir(parents=True, exist_ok=True)
    p = args.out / f"cf_precond_{args.image.stem}_{args.model}.json"
    p.write_text(
        json.dumps({"image": args.image.stem, "model": args.model, "runs": rows}, indent=2),
        encoding="utf-8",
    )
    print(f"\nscritto {p}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
