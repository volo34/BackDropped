"""Si puo' prevedere il costo di `cf` PRIMA di pagarlo?

Motivo per cui esiste. Su foto vere `cf` costa da 1,2 s a 222 s (CF-PROFILE.md §9).
Per un menu contestuale di Explorer non e' accettabile scoprirlo a lavoro iniziato. La
politica proposta in STATO.md §7 — guardia di budget, o tempo stimato mostrato prima di
partire — regge solo se il costo e' prevedibile da grandezze **calcolabili senza
risolvere niente**: il trimap costa meno di un secondo e da li' si conoscono gia' il
numero di pixel incerti, il numero di finestre e la loro area totale.

Il criterio non e' "quanto e' bello l'R2". Per una guardia conta soprattutto **non
sottostimare**: promettere 10 s e prenderne 200 e' molto peggio che promettere 60 s e
prenderne 30. Quindi si riporta anche il fattore di sottostima peggiore.

    python cf_cost_model.py
"""

from __future__ import annotations

import argparse
import glob
import json
import math
from pathlib import Path

import numpy as np


def load_points(results: Path) -> list[dict]:
    """Punti (predittori, costo) da tutti i JSON che li contengono."""
    points = []
    for f in sorted(glob.glob(str(results / "wild_cf_*.json"))):
        d = json.load(open(f, encoding="utf-8"))
        for r in d["rows"]:
            for band, e in r["bands"].items():
                if "cf_s" not in e or not e.get("n_unknown"):
                    continue
                points.append(
                    {
                        "image": r["image"],
                        "band_px": int(band),
                        "model": r.get("model", d.get("model", "?")),
                        "image_mp": r["image_mp"],
                        "n_unknown": e["n_unknown"],
                        "total_window_px": e.get("total_window_px", 0),
                        "n_tiles": e.get("n_tiles", 0),
                        "bbox_px": e.get("bbox_px", 0),
                        "cf_s": e["cf_s"],
                        "source": "wild",
                    }
                )
    return points


def fit_power(x: np.ndarray, y: np.ndarray) -> tuple[float, float]:
    """y ~ a * x^p, ai minimi quadrati in scala logaritmica."""
    lx, ly = np.log(x), np.log(y)
    p, la = np.polyfit(lx, ly, 1)
    return float(math.exp(la)), float(p)


def fit_two(x1: np.ndarray, x2: np.ndarray, y: np.ndarray) -> tuple[float, float, float]:
    """y ~ a * x1^p * x2^q."""
    A = np.column_stack([np.log(x1), np.log(x2), np.ones(len(y))])
    coef, *_ = np.linalg.lstsq(A, np.log(y), rcond=None)
    return float(math.exp(coef[2])), float(coef[0]), float(coef[1])


def report(name: str, pred: np.ndarray, y: np.ndarray) -> dict:
    rel = pred / y
    r2 = 1 - float(np.sum((np.log(pred) - np.log(y)) ** 2) / np.sum((np.log(y) - np.log(y).mean()) ** 2))
    worst_under = float(rel.min())  # < 1 = ha sottostimato
    worst_over = float(rel.max())
    print(
        f"  {name:<44} R2(log) {r2:>6.3f}   err mediano {np.median(np.abs(rel - 1)) * 100:>5.1f}%"
        f"   sottostima peggiore {1 / worst_under:>5.2f}x   sovrastima peggiore {worst_over:>5.2f}x"
    )
    return {"name": name, "r2_log": r2, "worst_under": worst_under, "worst_over": worst_over}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--results", type=Path, default=Path("results"))
    ap.add_argument("--out", type=Path, default=Path("results/cf_cost_model.json"))
    args = ap.parse_args()

    pts = load_points(args.results)
    if len(pts) < 5:
        print(f"ERRORE: solo {len(pts)} punti, servono i JSON di probe_wild.py --stage cf")
        return 2

    y = np.array([p["cf_s"] for p in pts], dtype=float)
    unk = np.array([p["n_unknown"] for p in pts], dtype=float)
    win = np.array([max(p["total_window_px"], 1) for p in pts], dtype=float)
    tiles = np.array([max(p["n_tiles"], 1) for p in pts], dtype=float)

    print(f"{len(pts)} punti, costo da {y.min():.1f}s a {y.max():.1f}s ({y.max() / y.min():.0f}x)\n")
    print("Modelli candidati, tutti con predittori noti PRIMA di risolvere:")

    models = []
    a, p = fit_power(unk, y)
    models.append((report(f"a * incerti^p            (a={a:.3e}, p={p:.2f})", a * unk**p, y), a * unk**p))
    a, p = fit_power(win, y)
    models.append((report(f"a * area_finestre^p      (a={a:.3e}, p={p:.2f})", a * win**p, y), a * win**p))
    a, p, q = fit_two(unk, win, y)
    pred = a * unk**p * win**q
    models.append((report(f"a * incerti^p * area^q   (p={p:.2f}, q={q:.2f})", pred, y), pred))
    a, p, q = fit_two(unk, tiles, y)
    pred2 = a * unk**p * tiles**q
    models.append((report(f"a * incerti^p * finestre^q (p={p:.2f}, q={q:.2f})", pred2, y), pred2))

    best = max(models, key=lambda m: m[0]["r2_log"])
    print(f"\nMigliore per R2: {best[0]['name'].split('(')[0].strip()}")

    print("\nPunto per punto, col modello migliore:")
    print(f"  {'foto':<30}{'banda':>6}{'incerti':>10}{'area':>9}{'reale':>9}{'stima':>9}{'rapp':>7}")
    order = np.argsort(-y)
    for i in order:
        print(
            f"  {pts[i]['image'][3:33]:<30}{pts[i]['band_px']:>6}{unk[i] / 1e6:>9.2f}M"
            f"{win[i] / 1e6:>8.1f}M{y[i]:>9.1f}{best[1][i]:>9.1f}{best[1][i] / y[i]:>7.2f}"
        )

    args.out.write_text(
        json.dumps({"n_points": len(pts), "models": [m[0] for m in models], "points": pts}, indent=2),
        encoding="utf-8",
    )
    print(f"\nscritto {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
