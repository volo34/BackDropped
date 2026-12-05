"""Il costo di `cf` segue gli incerti o l'area delle finestre? Sei punti dati.

`results/results-PC_A-out_bigres.json` e' un run su QUESTA macchina, su CPU,
sulle tre foto di `input_bigres` a piena risoluzione, e registra lo stadio `refine`
isolato in `t_refine_stages_s`. Poiche' `cf` gira solo su CPU quei sei tempi sono
verita' di riferimento gia' misurata.

Il tempo NON segue i megapixel: la foto da 24 MP e' la piu' veloce. Segue
grossolanamente gli incerti, ma con dispersione. Questo script calcola la
geometria del tiling (numero di tile e somma delle aree delle finestre) e
confronta la DISPERSIONE di due normalizzazioni:

    s / Mpx incerto        <- se il costo e' degli incerti, e' costante
    s / Mpx di finestra    <- se il costo e' dell'area, e' costante

Quella con la dispersione minore identifica la variabile che comanda. Non
richiede di rieseguire `cf`: la geometria si ricava dall'alpha grezzo.

Controllo di validita': `band_fraction` ricalcolato deve coincidere con quello
registrato nel JSON. Se non coincide sto misurando un trimap diverso da quello
del run di riferimento e il confronto non vale niente.

    python cf_geometry.py
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path
from types import SimpleNamespace

import cv2
import numpy as np

import profile_cf
from removebg import refine

IMAGES = [
    "ppm_00_13179159164_1a4ae8d085_o",
    "ppm_04_27378578609_9fb95e6d18_o",
    "ppm_08_49020513826_d8fffe604d_o",
]
MODELS = ["birefnet_matting", "birefnet_hr_matting"]


def geometry(img_path: Path, model: str) -> dict:
    """Geometria del tiling a piena risoluzione, come la vedrebbe refine.py."""
    image, _, _ = refine.load_image(str(img_path))
    ih, iw = image.shape[:2]

    args = SimpleNamespace(
        image=img_path, model=model, max_pixels=0, cache=Path("cache/profile_alpha.npy")
    )
    alpha_coarse = profile_cf.load_alpha(args, image)

    band_px = refine._adaptive_band_px(alpha_coarse.shape[:2], (ih, iw))
    trimap_coarse = refine.build_trimap(alpha_coarse, band_px)
    trimap_up = cv2.resize(trimap_coarse, (iw, ih), interpolation=cv2.INTER_NEAREST)
    unknown = trimap_up == refine.TRIMAP_UNKNOWN
    n_unknown = int(unknown.sum())

    ys, xs = np.where(unknown)
    pad = 8
    by0, by1 = max(int(ys.min()) - pad, 0), min(int(ys.max()) + pad + 1, ih)
    bx0, bx1 = max(int(xs.min()) - pad, 0), min(int(xs.max()) + pad + 1, iw)

    all_tiles = profile_cf.enumerate_tiles(
        (ih, iw), unknown, trimap_up, by0, by1, bx0, bx1
    )
    # Solo i tile che refine.py risolve davvero: quelli senza FG o BG certo nella
    # finestra vengono saltati e costano zero. Includerli falsa la correlazione.
    tiles = [t for t in all_tiles if t["solvable"]]
    tiling_active = n_unknown > refine.CF_MAX_UNKNOWN
    # Se il tiling NON e' attivo refine.py risolve il bounding box in un colpo:
    # la finestra e' una sola e la sua area e' quella del bbox.
    if tiling_active:
        total_window_px = sum(t["window_px"] for t in tiles)
        n_solved = len(tiles)
    else:
        total_window_px = (by1 - by0) * (bx1 - bx0)
        n_solved = 1
    return {
        "image": img_path.stem,
        "model": model,
        "image_mp": iw * ih / 1e6,
        "band_px": band_px,
        "band_fraction": float(unknown.mean()),
        "n_unknown": n_unknown,
        "tiling_active": tiling_active,
        "n_tiles_enumerated": len(all_tiles),
        "n_tiles_skipped_no_constraints": len(all_tiles) - len(tiles),
        "n_tiles": n_solved,
        "total_window_px": total_window_px,
        "total_window_px_enumerated": sum(t["window_px"] for t in all_tiles),
        "bbox_px": (by1 - by0) * (bx1 - bx0),
        "mean_window_px": float(np.mean([t["window_px"] for t in tiles])) if tiles else 0.0,
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--src", type=Path, default=Path("input_bigres"))
    ap.add_argument(
        "--ref", type=Path, default=Path("results/results-PC_A-out_bigres.json")
    )
    ap.add_argument("--out", type=Path, default=Path("results/cf_geometry.json"))
    args = ap.parse_args()

    ref = json.loads(args.ref.read_text())
    print(f"riferimento: {args.ref.name} su {ref['machine']['hostname']} "
          f"({ref['machine']['device']}), max_pixels={ref['config']['max_pixels']}")

    truth: dict[tuple[str, str], dict] = {}
    for r in ref["records"]:
        if r["refine"] == "cf":
            truth[(r["image"], r["model"])] = r

    rows = []
    for model in MODELS:
        for stem in IMAGES:
            p = args.src / f"{stem}.png"
            if not p.exists():
                print(f"MANCA {p}")
                continue
            g = geometry(p, model)
            t = truth.get((stem, model))
            if t is None:
                print(f"nessun record cf di riferimento per {stem}/{model}")
                continue
            g["ref_band_fraction"] = t["band_fraction"]
            g["ref_refine_s"] = t["t_refine_stages_s"]["refine"]
            g["ref_t_refine_s"] = t["t_refine_s"]
            g["ref_peak_rss_gb"] = t.get("peak_rss_gb")
            g["band_fraction_matches"] = (
                abs(round(g["band_fraction"], 5) - t["band_fraction"]) <= 1e-5
            )
            g["s_per_mpx_unknown"] = g["ref_refine_s"] / (g["n_unknown"] / 1e6)
            g["s_per_mpx_window"] = g["ref_refine_s"] / (g["total_window_px"] / 1e6)
            g["s_per_tile"] = g["ref_refine_s"] / max(g["n_tiles"], 1)
            rows.append(g)
            print(f"  {stem[:6]}/{model:<20} band {g['band_fraction']:.5f} vs "
                  f"riferimento {t['band_fraction']:.5f} "
                  f"{'OK' if g['band_fraction_matches'] else '*** DIVERSO ***'}")

    if not rows:
        return 1

    print("\n=== VALIDITA': il trimap ricalcolato e' quello del run di riferimento? ===")
    all_match = all(r["band_fraction_matches"] for r in rows)
    print(f"  band_fraction coincide su {sum(r['band_fraction_matches'] for r in rows)}"
          f"/{len(rows)} configurazioni -> "
          f"{'confronto VALIDO' if all_match else 'confronto NON valido'}")

    print("\n=== GEOMETRIA E TEMPI DI RIFERIMENTO ===")
    hdr = (f"{'foto':<7}{'modello':<21}{'MP':>6}{'band%':>7}{'incMpx':>8}{'enum':>6}"
           f"{'salt':>6}{'risol':>6}{'areaMpx':>9}{'ridond':>8}{'refine_s':>9}")
    print(hdr)
    print("-" * len(hdr))
    for r in rows:
        print(f"{r['image'][:6]:<7}{r['model']:<21}{r['image_mp']:>6.1f}"
              f"{r['band_fraction'] * 100:>7.2f}{r['n_unknown'] / 1e6:>8.3f}"
              f"{r['n_tiles_enumerated']:>6}{r['n_tiles_skipped_no_constraints']:>6}"
              f"{r['n_tiles']:>6}{r['total_window_px'] / 1e6:>9.3f}"
              f"{r['total_window_px'] / max(r['bbox_px'], 1):>8.2f}"
              f"{r['ref_refine_s']:>9.2f}")

    print("\n=== LA DOMANDA: quale normalizzazione e' costante? ===")
    hdr2 = (f"{'foto':<7}{'modello':<21}{'s/Mpx-incerto':>15}{'s/Mpx-finestra':>16}"
            f"{'s/tile':>9}")
    print(hdr2)
    print("-" * len(hdr2))
    for r in rows:
        print(f"{r['image'][:6]:<7}{r['model']:<21}{r['s_per_mpx_unknown']:>15.2f}"
              f"{r['s_per_mpx_window']:>16.3f}{r['s_per_tile']:>9.3f}")

    def spread(key: str, subset: list[dict]) -> tuple[float, float, float]:
        v = np.array([r[key] for r in subset])
        return float(v.min()), float(v.max()), float(v.max() / v.min())

    print("\n  dispersione (max/min): piu' bassa = variabile che comanda")
    for label, subset in (
        ("tutte le 6 configurazioni", rows),
        ("solo birefnet_matting", [r for r in rows if r["model"] == "birefnet_matting"]),
        ("solo birefnet_hr_matting", [r for r in rows if r["model"] == "birefnet_hr_matting"]),
    ):
        if len(subset) < 2:
            continue
        print(f"\n  {label} (n={len(subset)}):")
        for key, name in (
            ("s_per_mpx_unknown", "s / Mpx incerto"),
            ("s_per_mpx_window", "s / Mpx di finestra"),
            ("s_per_tile", "s / tile"),
        ):
            lo, hi, sp = spread(key, subset)
            cv = float(np.std([r[key] for r in subset]) / np.mean([r[key] for r in subset]))
            print(f"    {name:<22} {lo:>9.3f} .. {hi:>9.3f}   spread {sp:>5.2f}x   CV {cv * 100:>5.1f}%")

    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.write_text(json.dumps(rows, indent=1, default=float))
    print(f"\nscritto {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
