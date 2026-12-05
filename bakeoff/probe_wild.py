"""La pipeline su soggetti mai provati: vetro, tulle, pelo, mosso.

Motivo per cui esiste. Tutto quello che sappiamo su `cf` e sulla larghezza della banda
viene da tre foto di PPM-100, tutte ritratti a fuoco con alpha ground-truth. Due limiti
dichiarati in CF-PROFILE.md:

  - le categorie difficili (vetro, tulle, reti, pelo animale) non sono mai state provate;
  - la banda 4 e' stata scelta per una **soglia misurata su una scena sintetica** con un
    bordo morbido su 12 px. La previsione e' che su soggetti *mossi o fuori fuoco* la
    banda conti davvero, mentre sui ritratti a fuoco no. E' falsificabile.

Qui non c'e' ground-truth, quindi **niente bordo-MAE, Grad, SAD o Conn**: sarebbe
inventarsi un riferimento. Si misura quello che si puo' misurare senza:

  - la frazione di banda, che e' cio' che determina il costo di `cf`;
  - il costo di `cf` a ogni larghezza di banda;
  - **quanto le bande differiscono FRA LORO** — se su una foto banda 2 e banda 4 danno
    lo stesso alpha, la scelta li' non conta; se differiscono molto, conta e va guardata.

Il giudizio di merito resta all'occhio, su `cf_band_crops.py`.

    python probe_wild.py --stage bands          # inferenza + frazione di banda (economico)
    python probe_wild.py --stage cf --bands 3,4 # aggiunge il costo e la divergenza di cf
"""

from __future__ import annotations

import argparse
import json
import time
from pathlib import Path

import cv2
import numpy as np

from removebg import refine
from removebg import registry


def coarse_alpha(image: np.ndarray, stem: str, model_key: str, cache: Path, model) -> np.ndarray:
    """Alpha grezzo, con la stessa cache di `profile_cf.py` cosi' gli altri
    strumenti (`cf_band.py`, `cf_band_crops.py`) la ritrovano."""
    key = cache / f"profile_alpha_{stem}_{model_key}_mp0.npy"
    if key.exists():
        return np.load(key)
    alpha, secs = model.predict(image)
    cache.mkdir(parents=True, exist_ok=True)
    np.save(key, alpha)
    print(f"    inferenza {secs:.1f}s -> {key.name}")
    return alpha


def tiling_geometry(unknown: np.ndarray) -> dict:
    """Quante finestre risolverebbe `_refine_band_closed_form`, e quanto sono grandi.

    Tutto calcolabile dal trimap, cioe' **prima** di risolvere qualunque sistema:
    e' il requisito per poter stimare il costo prima di pagarlo (STATO.md §7).
    """
    ys, xs = np.where(unknown)
    if ys.size == 0:
        return {"n_tiles": 0, "total_window_px": 0, "bbox_px": 0, "n_unknown": 0}
    h, w = unknown.shape
    pad = 8
    by0, by1 = max(int(ys.min()) - pad, 0), min(int(ys.max()) + pad + 1, h)
    bx0, bx1 = max(int(xs.min()) - pad, 0), min(int(xs.max()) + pad + 1, w)
    bbox_px = (by1 - by0) * (bx1 - bx0)

    if ys.size <= refine.CF_MAX_UNKNOWN:
        # Regime a finestra unica: una sola finestra, il bounding box.
        return {
            "n_tiles": 1,
            "total_window_px": int(bbox_px),
            "bbox_px": int(bbox_px),
            "n_unknown": int(ys.size),
            "tiling": False,
        }

    n_tiles = 0
    total = 0
    for ty in range(by0, by1, refine.CF_TILE):
        for tx in range(bx0, bx1, refine.CF_TILE):
            iy1, ix1 = min(ty + refine.CF_TILE, by1), min(tx + refine.CF_TILE, bx1)
            if not np.any(unknown[ty:iy1, tx:ix1]):
                continue
            cy0, cx0 = max(ty - refine.CF_TILE_CONTEXT, 0), max(tx - refine.CF_TILE_CONTEXT, 0)
            cy1 = min(iy1 + refine.CF_TILE_CONTEXT, h)
            cx1 = min(ix1 + refine.CF_TILE_CONTEXT, w)
            n_tiles += 1
            total += (cy1 - cy0) * (cx1 - cx0)
    return {
        "n_tiles": n_tiles,
        "total_window_px": int(total),
        "bbox_px": int(bbox_px),
        "n_unknown": int(ys.size),
        "tiling": True,
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", type=Path, default=Path("input"))
    ap.add_argument("--glob", default="px_*.jpg")
    ap.add_argument("--model", default="birefnet_matting")
    ap.add_argument("--cache", type=Path, default=Path("cache"))
    ap.add_argument("--stage", default="bands", choices=["bands", "cf"])
    ap.add_argument("--bands", default="2,3,4,6")
    ap.add_argument("--out", type=Path, default=Path("results"))
    args = ap.parse_args()

    bands = [int(b) for b in args.bands.split(",")]
    paths = sorted(args.input.glob(args.glob))
    if not paths:
        print(f"ERRORE: nessuna foto in {args.input.resolve()} con {args.glob}")
        return 2

    model = registry.load(args.model, device="cpu")
    print(f"modello {args.model} su cpu, {len(paths)} foto, bande {bands}\n")

    rows = []
    for p in paths:
        image, _, _ = refine.load_image(str(p))
        h, w = image.shape[:2]
        print(f"{p.stem}  {w}x{h}  {h * w / 1e6:.1f} MP")
        alpha = coarse_alpha(image, p.stem, args.model, args.cache, model)

        # Quanto e' gia' morbido l'alpha grezzo: e' la grandezza da cui una regola
        # sensata dovrebbe derivare la banda, e non e' mai stata guardata su
        # soggetti difficili.
        soft = (alpha > 0.05) & (alpha < 0.95)
        binary = (alpha >= 0.5).astype(np.uint8)
        perim = int((cv2.dilate(binary, np.ones((3, 3), np.uint8)) - binary).sum())
        thickness = soft.sum() / perim if perim else float("nan")
        empty = float(binary.mean())
        print(
            f"    alpha grezzo: morbido {soft.mean() * 100:.2f}%, "
            f"soggetto {empty * 100:.1f}% dei pixel, spessore bordo ~{thickness:.1f} px"
        )

        row = {
            "image": p.stem,
            "image_px": [w, h],
            "image_mp": h * w / 1e6,
            "model": args.model,
            "coarse_soft_frac": float(soft.mean()),
            "coarse_subject_frac": empty,
            "coarse_edge_thickness_px": float(thickness),
            "bands": {},
        }

        ref_alpha = None
        for b in bands:
            tri = refine.build_trimap(alpha, b)
            tri_up = cv2.resize(tri, (w, h), interpolation=cv2.INTER_NEAREST)
            unknown = tri_up == refine.TRIMAP_UNKNOWN
            frac = float(unknown.mean())
            entry = {"band_fraction": frac}
            entry.update(tiling_geometry(unknown))

            if args.stage == "cf":
                t = time.perf_counter()
                r = refine.refine_alpha(image, alpha, method="cf", band_px=b)
                entry["cf_s"] = r.timings["refine"]
                entry["wall_s"] = time.perf_counter() - t
                if ref_alpha is None:
                    ref_alpha = r.alpha
                d = np.abs(r.alpha.astype(np.float64) - ref_alpha.astype(np.float64))
                entry["max_abs_vs_first"] = float(d.max())
                entry["px_over_8bit_vs_first"] = int((d > 1 / 255).sum())
                print(
                    f"    banda {b:<2} banda {frac * 100:>5.2f}%  cf {entry['cf_s']:>7.2f}s  "
                    f"max|d| vs banda {bands[0]} {entry['max_abs_vs_first']:.2e}  "
                    f"px>1/255 {entry['px_over_8bit_vs_first']}"
                )
            else:
                print(
                    f"    banda {b:<2} incerta {frac * 100:>5.2f}%  ({entry['n_unknown'] / 1e6:.2f} M px)  "
                    f"{entry['n_tiles']:>3} finestre, area {entry['total_window_px'] / 1e6:>6.2f} Mpx"
                )
            row["bands"][str(b)] = entry
        rows.append(row)
        print()

    model.unload()

    print("=" * 96)
    hdr = f"{'foto':<28}{'MP':>5}{'morbido%':>10}{'spess':>7}" + "".join(
        f"{'b' + str(b) + ' %':>9}" for b in bands
    )
    if args.stage == "cf":
        hdr += "".join(f"{'b' + str(b) + ' s':>9}" for b in bands)
    print(hdr)
    for r in rows:
        line = (
            f"{r['image'][3:31]:<28}{r['image_mp']:>5.1f}"
            f"{r['coarse_soft_frac'] * 100:>10.2f}{r['coarse_edge_thickness_px']:>7.1f}"
        )
        line += "".join(f"{r['bands'][str(b)]['band_fraction'] * 100:>9.2f}" for b in bands)
        if args.stage == "cf":
            line += "".join(f"{r['bands'][str(b)].get('cf_s', 0):>9.2f}" for b in bands)
        print(line)

    args.out.mkdir(parents=True, exist_ok=True)
    p = args.out / f"wild_{args.stage}_{args.model}.json"
    p.write_text(json.dumps({"model": args.model, "rows": rows}, indent=2), encoding="utf-8")
    print(f"\nscritto {p}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
