"""La larghezza della banda: quanto costa, e quanto qualita' compra davvero.

Motivo per cui esiste. `CF-PROFILE.md` ha stabilito che il costo di `cf` e' il solver
(`ichol` + `cg` = 76-89%) e che cresce come ~incerti^1,7. Gli incerti sono i pixel
della banda del trimap, quindi la banda e' la leva piu' diretta sul costo — e non e'
mai stata scelta guardando il tempo. La regola in vigore era

    band = clip(2 + 2*log2(scale), 2, 12)

cioe' dedotta dall'incertezza di localizzazione del modello: ragionevole ma mai
verificata contro una misura. Questo sweep l'ha smentita e il default e' passato a una
banda fissa (`refine.BAND_PX`); la vecchia regola resta in
`refine._legacy_adaptive_band_px` ed e' quella che lo sweep marca come "regola legacy",
per poterla rimisurare se il test set non-ritratto dicesse il contrario.

Attenzione a cosa vuol dire "qualita'" qui. Il bake-off ha gia' stabilito che `cf`
*scambia* accuratezza media per nitidezza del bordo: bordo-MAE peggiora, Grad
migliora. Quindi una banda piu' stretta avvicina il risultato al baseline `none` e
**migliora** il bordo-MAE mentre **peggiora** il Grad. La domanda giusta non e' "quale
banda ha il bordo-MAE migliore" — sarebbe banda zero — ma **da che punto in poi
allargare la banda non compra piu' nitidezza**. Si guarda il Grad.

    python cf_band.py --image input_bigres\\ppm_08_...png --model birefnet_matting
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path

import cv2
import numpy as np

from removebg import metrics
from removebg import refine

DEFAULT_BANDS = [2, 3, 4, 5, 6, 8, 10, 12]


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--image", type=Path, required=True)
    ap.add_argument("--model", default="birefnet_matting")
    ap.add_argument("--gt", type=Path, default=Path("input_bigres/_gt"))
    ap.add_argument("--cache", type=Path, default=Path("cache"))
    ap.add_argument("--bands", default=",".join(str(b) for b in DEFAULT_BANDS))
    ap.add_argument("--out", type=Path, default=Path("results"))
    args = ap.parse_args()

    bands = [int(b) for b in args.bands.split(",")]

    image, _, _ = refine.load_image(str(args.image))
    key = args.cache / f"profile_alpha_{args.image.stem}_{args.model}_mp0.npy"
    if not key.exists():
        print(f"ERRORE: manca l'alpha grezzo in cache: {key}")
        return 2
    alpha_coarse = np.load(key)

    gt = cv2.imread(str(args.gt / f"{args.image.stem}.png"), cv2.IMREAD_UNCHANGED)
    if gt is None:
        print(f"ERRORE: ground-truth mancante in {args.gt}")
        return 2
    if gt.ndim == 3:
        gt = gt[..., -1]

    auto = refine._legacy_adaptive_band_px(alpha_coarse.shape[:2], image.shape[:2])
    scale = max(
        image.shape[0] / alpha_coarse.shape[0], image.shape[1] / alpha_coarse.shape[1]
    )
    print(
        f"{args.image.stem}  {args.model}\n"
        f"  nativo {image.shape[1]}x{image.shape[0]}, alpha {alpha_coarse.shape[1]}x{alpha_coarse.shape[0]}, "
        f"scale {scale:.2f}x  ->  band_px della vecchia regola adattiva = {auto}"
    )

    print("  warm-up JIT...", end="", flush=True)
    try:
        refine.refine_alpha(image[:400, :400], alpha_coarse[:128, :128], method="cf")
    except Exception:
        pass
    print(" fatto")

    # Il pavimento: nessun raffinamento. Serve a dire quanto vale `cf` a ogni banda.
    base = refine.refine_alpha(image, alpha_coarse, method="none")
    m0 = metrics.compute_all(base.alpha, gt)
    print(
        f"\n  none (baseline)            bordo-MAE {m0['band_mae']:.6f}  "
        f"Grad {m0['grad']:.2f}  SAD {m0['sad']:.2f}"
    )

    rows = [
        {
            "band_px": 0,
            "label": "none",
            "refine_s": base.timings["refine"],
            "band_fraction": base.band_fraction,
            **{k: m0[k] for k in ("band_mae", "grad", "sad", "conn")},
        }
    ]

    for b in bands:
        r = refine.refine_alpha(image, alpha_coarse, method="cf", band_px=b)
        m = metrics.compute_all(r.alpha, gt)
        n_unknown = int(round(r.band_fraction * image.shape[0] * image.shape[1]))
        row = {
            "band_px": b,
            "label": f"cf band={b}" + ("  <- regola legacy" if b == auto else ""),
            "refine_s": r.timings["refine"],
            "band_fraction": r.band_fraction,
            "n_unknown": n_unknown,
            **{k: m[k] for k in ("band_mae", "grad", "sad", "conn")},
        }
        rows.append(row)
        print(
            f"  cf band={b:<2}{'  <- regola legacy' if b == auto else '               '}"
            f"  {r.timings['refine']:>7.2f}s  banda {r.band_fraction * 100:>5.2f}%  "
            f"bordo-MAE {m['band_mae']:.6f}  Grad {m['grad']:.2f}  SAD {m['sad']:.2f}"
        )

    cf_rows = [r for r in rows if r["band_px"] > 0]
    best_grad = min(cf_rows, key=lambda r: r["grad"])
    # La banda piu' stretta che sta entro l'1% dal miglior Grad: oltre quella,
    # allargare compra rumore e paga secondi.
    knee = next(
        (r for r in cf_rows if r["grad"] <= best_grad["grad"] * 1.01), best_grad
    )

    print("\n" + "=" * 88)
    print(
        f"{'banda':>7}{'cf s':>9}{'x auto':>8}{'banda %':>9}{'bordo-MAE':>11}"
        f"{'Grad':>8}{'d Grad vs none':>16}"
    )
    auto_row = next((r for r in cf_rows if r["band_px"] == auto), None)
    for r in rows:
        tag = "none" if r["band_px"] == 0 else str(r["band_px"])
        ratio = r["refine_s"] / auto_row["refine_s"] if auto_row else float("nan")
        dg = (r["grad"] - m0["grad"]) / m0["grad"] * 100
        mark = "  <- regola legacy" if r["band_px"] == auto else ""
        mark = "  <- ginocchio" if r is knee and not mark else mark
        print(
            f"{tag:>7}{r['refine_s']:>9.2f}{ratio:>8.2f}{r['band_fraction'] * 100:>9.2f}"
            f"{r['band_mae']:>11.6f}{r['grad']:>8.2f}{dg:>15.1f}%{mark}"
        )

    print(
        f"\n  Grad migliore: banda {best_grad['band_px']} ({best_grad['grad']:.2f}) in "
        f"{best_grad['refine_s']:.2f}s"
    )
    print(
        f"  ginocchio (entro 1% dal migliore): banda {knee['band_px']} "
        f"({knee['grad']:.2f}) in {knee['refine_s']:.2f}s"
    )
    if auto_row:
        print(
            f"  regola legacy: banda {auto} ({auto_row['grad']:.2f}) in {auto_row['refine_s']:.2f}s"
            f"  ->  il ginocchio costa {knee['refine_s'] / auto_row['refine_s']:.2f}x l'automatico"
        )

    args.out.mkdir(parents=True, exist_ok=True)
    p = args.out / f"cf_band_{args.image.stem}_{args.model}.json"
    p.write_text(
        json.dumps(
            {
                "image": args.image.stem,
                "model": args.model,
                "image_px": [int(image.shape[1]), int(image.shape[0])],
                "alpha_px": [int(alpha_coarse.shape[1]), int(alpha_coarse.shape[0])],
                "scale": scale,
                "band_px_legacy": auto,
                "rows": rows,
            },
            indent=2,
        ),
        encoding="utf-8",
    )
    print(f"\nscritto {p}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
