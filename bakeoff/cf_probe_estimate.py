"""Stimare il costo di `cf` risolvendo qualche tile invece che indovinandolo.

Motivo per cui esiste. Due strade sono gia' state chiuse:

  - la **geometria** (incerti, area delle finestre, numero di tile) sottostima di 3,15x
    il caso peggiore -- `cf_cost_model.py`;
  - il **contrasto locale** nella banda non correla col costo (r = -0,14) e non migliora
    il modello -- `cf_contrast.py`.

Resta l'unica stima che usa il solver stesso: risolvere K tile veri, misurarli, e
scalare per il numero totale. Su PPM-100 l'estrapolazione da **un** tile sbagliava di
0,71x e 2,05x (CF-PROFILE.md §3), che e' gia' meglio del 3,15x della geometria; da piu'
tile scelti bene dovrebbe stringere.

Il costo della stima e' K tile su N, quindi K/N del lavoro totale: si paga qualcosa per
sapere quanto si pagherebbe. Va misurato anche quello.

    python cf_probe_estimate.py --k 3
"""

from __future__ import annotations

import argparse
import glob
import json
import time
from pathlib import Path

import cv2
import numpy as np

from removebg import refine


def enumerate_tiles(unknown: np.ndarray) -> tuple[list[tuple[int, int, int, int]], tuple]:
    """Le stesse finestre che risolverebbe `_refine_band_closed_form`."""
    ys, xs = np.where(unknown)
    h, w = unknown.shape
    pad = 8
    by0, by1 = max(int(ys.min()) - pad, 0), min(int(ys.max()) + pad + 1, h)
    bx0, bx1 = max(int(xs.min()) - pad, 0), min(int(xs.max()) + pad + 1, w)
    if ys.size <= refine.CF_MAX_UNKNOWN:
        return [(by0, by1, bx0, bx1)], (by0, by1, bx0, bx1)
    tiles = []
    for ty in range(by0, by1, refine.CF_TILE):
        for tx in range(bx0, bx1, refine.CF_TILE):
            iy1, ix1 = min(ty + refine.CF_TILE, by1), min(tx + refine.CF_TILE, bx1)
            if not np.any(unknown[ty:iy1, tx:ix1]):
                continue
            cy0, cx0 = max(ty - refine.CF_TILE_CONTEXT, 0), max(tx - refine.CF_TILE_CONTEXT, 0)
            cy1 = min(iy1 + refine.CF_TILE_CONTEXT, h)
            cx1 = min(ix1 + refine.CF_TILE_CONTEXT, w)
            tiles.append((cy0, cy1, cx0, cx1))
    return tiles, (by0, by1, bx0, bx1)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--k", type=int, default=3, help="quanti tile risolvere per stimare")
    ap.add_argument("--results", type=Path, default=Path("results"))
    ap.add_argument("--input", type=Path, default=Path("input"))
    ap.add_argument("--cache", type=Path, default=Path("cache"))
    ap.add_argument("--band", type=int, default=4)
    ap.add_argument("--out", type=Path, default=Path("results/cf_probe_estimate.json"))
    args = ap.parse_args()

    truth = {}
    for f in sorted(glob.glob(str(args.results / "wild_cf_*.json"))):
        d = json.load(open(f, encoding="utf-8"))
        model = d.get("model", "birefnet_matting")
        for r in d["rows"]:
            e = r["bands"].get(str(args.band))
            if e and "cf_s" in e:
                truth[r["image"]] = (e["cf_s"], model)

    rows = []
    for stem, (real_s, model) in truth.items():
        src = next(iter(args.input.glob(f"{stem}.*")), None)
        key = args.cache / f"profile_alpha_{stem}_{model}_mp0.npy"
        if src is None or not key.exists():
            continue
        image, _, _ = refine.load_image(str(src))
        alpha = np.load(key)
        tri = cv2.resize(
            refine.build_trimap(alpha, args.band),
            (image.shape[1], image.shape[0]),
            interpolation=cv2.INTER_NEAREST,
        )
        unknown = tri == refine.TRIMAP_UNKNOWN
        tiles, _ = enumerate_tiles(unknown)
        n = len(tiles)

        # I tile NON sono equivalenti: molti sono quasi vuoti e alcuni non hanno
        # nemmeno vincoli FG/BG (il solver li salta). Sceglierli in ordine raster
        # significa cronometrare finestre che non fanno lavoro -- e' il difetto della
        # prima versione di questa sonda, che stimava 0,2 s su un lavoro da 93 s.
        # Quindi: si scelgono per quantili del numero di incerti, e si estrapola
        # sugli **incerti** invece che sul conteggio dei tile.
        # Un tile senza NESSUN pixel certo di FG o di BG e' indeterminato: il solver
        # lo salta e costa zero. Sono anche i tile con PIU' incerti, quindi sceglierli
        # come sonda significa cronometrare esattamente il lavoro che non si fara'.
        # E' il difetto che stimava 0,2 s su 93 s reali sul tulle. La solvibilita' si
        # controlla sul trimap, senza risolvere.
        loads = np.zeros(n)
        for j, (y0, y1, x0, x1) in enumerate(tiles):
            sub = tri[y0:y1, x0:x1]
            if np.any(sub == refine.TRIMAP_FG) and np.any(sub == refine.TRIMAP_BG):
                loads[j] = float(unknown[y0:y1, x0:x1].sum())
        solvable = np.flatnonzero(loads > 0)
        if solvable.size == 0:
            print(f"  {stem[3:33]:<30} nessun tile risolvibile: cf non fa nulla")
            continue
        total_load = float(loads.sum())
        order = solvable[np.argsort(loads[solvable])]
        m = order.size
        k = min(args.k, m)
        idx = sorted({int(order[int(round(q * (m - 1)))]) for q in np.linspace(0.35, 1.0, k)})

        probe_s = 0.0
        probed_load = 0.0
        for i in idx:
            y0, y1, x0, x1 = tiles[i]
            t = time.perf_counter()
            try:
                refine._cf_on_window(image, tri, y0, y1, x0, x1)
            except Exception:
                pass
            probe_s += time.perf_counter() - t
            probed_load += loads[i]

        est = probe_s / probed_load * total_load if probed_load > 0 else float("nan")
        rows.append(
            {
                "image": stem,
                "n_tiles": n,
                "k": len(idx),
                "probe_s": probe_s,
                "estimate_s": est,
                "real_s": real_s,
                "ratio": est / real_s,
                "probe_cost_frac": probe_s / real_s,
            }
        )
        print(
            f"  {stem[3:33]:<30} {n:>3} tile, sonda {len(idx)}  "
            f"stima {est:>7.1f}s  reale {real_s:>7.1f}s  rapporto {est / real_s:>5.2f}  "
            f"(sonda costata {probe_s:>5.1f}s = {probe_s / real_s * 100:>4.1f}%)"
        )

    if not rows:
        print("ERRORE: nessun punto")
        return 2

    r = np.array([x["ratio"] for x in rows])
    print(
        f"\n  K = {args.k}:  rapporto stima/reale da {r.min():.2f}x a {r.max():.2f}x"
        f"   mediano {np.median(r):.2f}x"
        f"   sottostima peggiore {1 / r.min():.2f}x"
    )
    print(
        f"  costo della sonda: {np.median([x['probe_cost_frac'] for x in rows]) * 100:.1f}% "
        f"del lavoro totale (mediano), {max(x['probe_s'] for x in rows):.1f}s nel caso peggiore"
    )

    args.out.write_text(json.dumps({"k": args.k, "rows": rows}, indent=2), encoding="utf-8")
    print(f"\nscritto {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
