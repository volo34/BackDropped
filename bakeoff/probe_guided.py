"""Diagnostica: scelta del raggio del guided filter, misurata su due scene opposte.

Il guided filter ha un compromesso intrinseco:
  - su bordi MORBIDI (capelli, sfocature) un raggio grande aiuta, perche' il filtro
    deve vedere attraverso la banda incerta per ricostruire il bordo;
  - su strutture SOTTILI E NETTE (fili, reti, rami) un raggio grande le erode,
    perche' la finestra del filtro e' piu' larga della struttura stessa.

Serve un raggio che non peggiori nessuno dei due casi rispetto al baseline `none`.
Questo script lo cerca misurando, invece di indovinarlo.

    python probe_guided.py
"""

from __future__ import annotations

import cv2
import numpy as np

from removebg import refine
from test_refine import _coarse, _synthetic_scene, _thin_structures_scene

SCENES = {
    "disco morbido (capelli/sfocature)": _synthetic_scene,
    "fili sottili (reti/rami/gioielli)": _thin_structures_scene,
}
RADII = (1, 2, 3, 4, 6, 8, 12)


def evaluate(scene_fn, radius: int | None) -> dict:
    image, alpha_true = scene_fn()
    coarse = _coarse(alpha_true, 4 if "synthetic" in scene_fn.__name__ else 2)
    true_mass = float((alpha_true >= 0.5).sum())

    band = refine._adaptive_band_px(coarse.shape[:2], alpha_true.shape[:2])
    trimap = refine.build_trimap(coarse, band)
    trimap_up = cv2.resize(
        trimap, (image.shape[1], image.shape[0]), interpolation=cv2.INTER_NEAREST
    )
    alpha_up = np.clip(
        cv2.resize(coarse, (image.shape[1], image.shape[0]), interpolation=cv2.INTER_CUBIC), 0, 1
    ).astype(np.float32)
    unknown = trimap_up == refine.TRIMAP_UNKNOWN

    if radius is None:
        alpha = alpha_up.copy()
    else:
        alpha = refine._refine_band_guided(image, alpha_up, unknown, radius)
    alpha[trimap_up == refine.TRIMAP_FG] = 1.0
    alpha[trimap_up == refine.TRIMAP_BG] = 0.0

    solid = (alpha >= 0.5).astype(np.uint8)
    filled = cv2.morphologyEx(
        solid, cv2.MORPH_CLOSE, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (5, 5))
    )
    return {
        "mae": float(np.abs(alpha - alpha_true).mean()),
        "band_mae": float(
            np.abs(alpha - alpha_true)[unknown].mean() if unknown.any() else 0.0
        ),
        "mass": float(solid.sum()) / true_mass,
        "holes": float(((filled > 0) & (solid == 0)).sum()) / true_mass,
        "band": band,
    }


def main() -> None:
    for name, fn in SCENES.items():
        print(f"\n=== {name} ===")
        base = evaluate(fn, None)
        print(
            f"  band_px={base['band']}   baseline 'none': MAE {base['mae']:.4f}  "
            f"bordo-MAE {base['band_mae']:.4f}  massa {base['mass'] * 100:.1f}%"
        )
        print(f"  {'raggio':>7} {'MAE':>8} {'bordo-MAE':>10} {'massa':>8} {'buchi':>7}  verdetto")
        for radius in RADII:
            r = evaluate(fn, radius)
            better = r["band_mae"] < base["band_mae"]
            safe = 0.90 <= r["mass"] <= 1.10 and r["holes"] < 0.01
            verdict = (
                "migliora, sicuro" if better and safe
                else "migliora ma danneggia" if better
                else "sicuro ma non migliora" if safe
                else "peggiora"
            )
            print(
                f"  {radius:>7} {r['mae']:>8.4f} {r['band_mae']:>10.4f} "
                f"{r['mass'] * 100:>7.1f}% {r['holes'] * 100:>6.2f}%  {verdict}"
            )


if __name__ == "__main__":
    main()
