"""Come scala ogni stadio: esponenti misurati, non aggettivi.

Su tutte le finestre misurate (tile + finestre uniche) fa un fit log-log
    tempo = a * x^b
per ogni stadio, una volta contro l'AREA della finestra e una volta contro il
NUMERO DI INCERTI. Il confronto degli R^2 dice quale delle due variabili spiega
lo stadio; l'esponente dice se il costo e' lineare o peggio.

    python cf_scaling.py
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path

import numpy as np

STAGES = ["prep", "split", "laplacian", "submatrix_LU", "submatrix_R", "ichol", "rhs", "cg"]


def fit(x: np.ndarray, y: np.ndarray) -> tuple[float, float, float]:
    """log y = log a + b log x. Torna (b, R^2, a)."""
    ok = (x > 0) & (y > 0)
    if ok.sum() < 3:
        return float("nan"), float("nan"), float("nan")
    lx, ly = np.log(x[ok]), np.log(y[ok])
    b, la = np.polyfit(lx, ly, 1)
    pred = la + b * lx
    ss_res = float(np.sum((ly - pred) ** 2))
    ss_tot = float(np.sum((ly - ly.mean()) ** 2))
    return float(b), (1.0 - ss_res / ss_tot if ss_tot > 0 else float("nan")), float(np.exp(la))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--dir", type=Path, default=Path("results"))
    args = ap.parse_args()

    wins: list[dict] = []
    for pattern in ("cf_profile_*.json", "cf_alltiles_*.json"):
        for p in sorted(args.dir.glob(pattern)):
            r = json.loads(p.read_text())
            cand = list(r.get("tiles_measured", []))
            w = r.get("whole_window") or {}
            if w.get("stages"):
                cand.append(w)
            for c in cand:
                if c.get("stages") and c.get("n") and c.get("n_unknown"):
                    wins.append(c)

    if len(wins) < 5:
        print("troppe poche finestre")
        return 1

    n = np.array([w["n"] for w in wins], dtype=float)
    nu = np.array([w["n_unknown"] for w in wins], dtype=float)
    tot = np.array([w["total_s"] for w in wins], dtype=float)

    print(f"finestre misurate: {len(wins)}")
    print(f"  area finestra   : {n.min() / 1e6:.3f} .. {n.max() / 1e6:.3f} Mpx "
          f"({n.max() / n.min():.1f}x)")
    print(f"  incerti         : {nu.min():.0f} .. {nu.max():.0f} "
          f"({nu.max() / nu.min():.1f}x)")
    print(f"  frazione incerta: {(nu / n).min() * 100:.2f}% .. {(nu / n).max() * 100:.2f}%")

    print("\n" + "=" * 84)
    print("ESPONENTE b e R^2 del fit  tempo = a * x^b   -- x = area, poi x = incerti")
    print("=" * 84)
    print(f"{'stadio':<15}{'b(area)':>9}{'R2(area)':>10}{'b(incerti)':>12}"
          f"{'R2(incerti)':>13}{'spiegato da':>14}")
    print("-" * 84)
    rows = []
    for s in STAGES + ["_total"]:
        y = tot if s == "_total" else np.array(
            [w["stages"].get(s, 0.0) for w in wins], dtype=float
        )
        ba, ra, _ = fit(n, y)
        bu, ru, _ = fit(nu, y)
        if np.isnan(ra) or np.isnan(ru):
            continue
        which = "AREA" if ra > ru + 0.05 else ("INCERTI" if ru > ra + 0.05 else "ambiguo")
        label = "TOTALE" if s == "_total" else s
        print(f"{label:<15}{ba:>9.2f}{ra:>10.3f}{bu:>12.2f}{ru:>13.3f}{which:>14}")
        rows.append((label, ba, ra, bu, ru, which))

    # Quota del tempo per stadio, sommata su tutte le finestre: la fotografia
    # aggregata, indipendente da come sono raggruppate le finestre.
    print("\n" + "=" * 84)
    print("QUOTA AGGREGATA su tutte le finestre misurate")
    print("=" * 84)
    grand = float(sum(sum(w["stages"].values()) for w in wins))
    for s in STAGES:
        v = float(sum(w["stages"].get(s, 0.0) for w in wins))
        print(f"  {s:<16}{v:>9.2f}s{v / grand * 100:>8.1f}%")
    print(f"  {'TOTALE':<16}{grand:>9.2f}s")

    ic = float(sum(w["stages"].get("ichol", 0.0) for w in wins))
    cg = float(sum(w["stages"].get("cg", 0.0) for w in wins))
    lap = float(sum(w["stages"].get("laplacian", 0.0) for w in wins))
    print(f"\n  ichol + cg (il solve precondizionato, guidato dagli INCERTI): "
          f"{(ic + cg) / grand * 100:.1f}%")
    print(f"  laplacian (guidato dall'AREA della finestra)                : "
          f"{lap / grand * 100:.1f}%")

    # Il costo per iterazione di CG e' dominato dall'applicazione del
    # precondizionatore ichol, non dal matvec: vale la pena vedere il rapporto.
    it = np.array([w.get("cg_iters", 0) for w in wins], dtype=float)
    cgs = np.array([w["stages"].get("cg", 0.0) for w in wins], dtype=float)
    ok = it > 0
    print(f"\n  iterazioni CG: min {it[ok].min():.0f} mediana {np.median(it[ok]):.0f} "
          f"max {it[ok].max():.0f}")
    ms_per_it = cgs[ok] / it[ok] * 1e3
    print(f"  ms per iterazione di CG: min {ms_per_it.min():.2f} "
          f"mediana {np.median(ms_per_it):.2f} max {ms_per_it.max():.2f}")
    b, r2, _ = fit(nu[ok], cgs[ok] / it[ok])
    print(f"  fit (s per iterazione) vs incerti: b={b:.2f}, R2={r2:.3f}  "
          f"[b~1 => ogni iterazione costa proporzionalmente agli incerti]")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
