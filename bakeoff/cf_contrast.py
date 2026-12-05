"""Il contrasto locale nella banda spiega il costo che la geometria non spiega?

Motivo per cui esiste. `cf_cost_model.py` mostra che il costo di `cf` non e' prevedibile
dalla geometria: il miglior modello (incerti^0,93 x area^0,25) sottostima di 3,15x
proprio il caso peggiore. Due foto con lo stesso numero di incerti costano 16,5 s e
213,5 s.

L'ipotesi: conta il **condizionamento** del sistema, non la sua dimensione. Il
Laplaciano di Levin costruisce, per ogni finestra 3x3, l'inversa della covarianza dei
colori regolarizzata con `epsilon`. Dove l'immagine e' localmente piatta la covarianza
e' quasi singolare, `epsilon` domina, e il sistema diventa mal condizionato: il gradiente
coniugato ci mette molte piu' iterazioni. Capelli controluce su un cielo sfumato sono
esattamente quel caso; una rete metallica contro il bokeh e' l'opposto.

Se l'ipotesi regge, il contrasto locale medio nella banda — che si calcola con un box
filter, cioe' **senza risolvere niente** — deve correlare col costo per pixel incerto.
Se non regge, il costo non e' prevedibile e la politica di STATO.md §7 deve essere un
lavoro **interrompibile con barra di avanzamento**, non una stima a priori.

    python cf_contrast.py
"""

from __future__ import annotations

import argparse
import glob
import json
import math
from pathlib import Path

import cv2
import numpy as np

from removebg import refine


def band_contrast(image: np.ndarray, band: np.ndarray) -> dict:
    """Statistiche di contrasto locale sui soli pixel della banda.

    `sigma` e' la deviazione standard locale 3x3 media sui canali: la grandezza che
    entra nella covarianza del Laplaciano. `eps_ratio` e' la frazione di pixel in cui
    quella varianza e' sotto l'epsilon di pymatting (1e-7), cioe' dove il sistema e'
    retto solo dalla regolarizzazione.
    """
    g = image.astype(np.float32)
    k = (3, 3)
    mean = cv2.boxFilter(g, -1, k, normalize=True)
    mean_sq = cv2.boxFilter(g * g, -1, k, normalize=True)
    var = np.clip(mean_sq - mean * mean, 0, None).mean(axis=2)  # media sui 3 canali
    v = var[band]
    if v.size == 0:
        return {"sigma_mean": float("nan"), "eps_ratio": float("nan")}
    return {
        "sigma_mean": float(np.sqrt(v).mean()),
        "sigma_median": float(np.sqrt(np.median(v))),
        "eps_ratio": float((v < 1e-7).mean()),
    }


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--results", type=Path, default=Path("results"))
    ap.add_argument("--input", type=Path, default=Path("input"))
    ap.add_argument("--cache", type=Path, default=Path("cache"))
    ap.add_argument("--out", type=Path, default=Path("results/cf_contrast.json"))
    args = ap.parse_args()

    rows = []
    for f in sorted(glob.glob(str(args.results / "wild_cf_*.json"))):
        d = json.load(open(f, encoding="utf-8"))
        model = d.get("model", "birefnet_matting")
        for r in d["rows"]:
            stem = r["image"]
            src = next(iter(args.input.glob(f"{stem}.*")), None)
            key = args.cache / f"profile_alpha_{stem}_{model}_mp0.npy"
            if src is None or not key.exists():
                print(f"  salto {stem}: manca sorgente o alpha in cache")
                continue
            image, _, _ = refine.load_image(str(src))
            alpha = np.load(key)
            for band_s, e in r["bands"].items():
                if "cf_s" not in e:
                    continue
                tri = refine.build_trimap(alpha, int(band_s))
                tri_up = cv2.resize(
                    tri, (image.shape[1], image.shape[0]), interpolation=cv2.INTER_NEAREST
                )
                band = tri_up == refine.TRIMAP_UNKNOWN
                c = band_contrast(image, band)
                rows.append(
                    {
                        "image": stem,
                        "band_px": int(band_s),
                        "n_unknown": e["n_unknown"],
                        "total_window_px": e.get("total_window_px", 0),
                        "cf_s": e["cf_s"],
                        "s_per_munknown": e["cf_s"] / (e["n_unknown"] / 1e6),
                        **c,
                    }
                )
                print(
                    f"  {stem[3:33]:<30} sigma {c['sigma_mean']:.4f}  "
                    f"sotto-eps {c['eps_ratio'] * 100:>5.2f}%  "
                    f"s/Mpx-inc {rows[-1]['s_per_munknown']:>6.1f}"
                )

    if len(rows) < 5:
        print("ERRORE: troppi pochi punti")
        return 2

    y = np.array([r["s_per_munknown"] for r in rows])
    sig = np.array([r["sigma_mean"] for r in rows])
    unk = np.array([r["n_unknown"] for r in rows], dtype=float)
    win = np.array([max(r["total_window_px"], 1) for r in rows], dtype=float)

    def corr(a, b):
        return float(np.corrcoef(np.log(a), np.log(b))[0, 1])

    print("\nCorrelazione (log-log) col costo per Mpx-incerto:")
    print(f"  contrasto locale medio nella banda   r = {corr(sig, y):>6.3f}")
    print(f"  numero di incerti                    r = {corr(unk, y):>6.3f}")
    print(f"  area delle finestre                  r = {corr(win, y):>6.3f}")

    # Modello completo: costo totale ~ a * incerti^p * area^q * sigma^s
    A = np.column_stack([np.log(unk), np.log(win), np.log(sig), np.ones(len(rows))])
    tot = np.array([r["cf_s"] for r in rows])
    coef, *_ = np.linalg.lstsq(A, np.log(tot), rcond=None)
    pred = math.exp(coef[3]) * unk ** coef[0] * win ** coef[1] * sig ** coef[2]
    rel = pred / tot
    r2 = 1 - float(
        np.sum((np.log(pred) - np.log(tot)) ** 2) / np.sum((np.log(tot) - np.log(tot).mean()) ** 2)
    )
    print(
        f"\n  a * incerti^{coef[0]:.2f} * area^{coef[1]:.2f} * contrasto^{coef[2]:.2f}"
        f"   R2(log) {r2:.3f}   sottostima peggiore {1 / rel.min():.2f}x"
        f"   sovrastima peggiore {rel.max():.2f}x"
    )
    print(f"\n  {'foto':<30}{'contrasto':>11}{'reale':>9}{'stima':>9}{'rapp':>7}")
    for i in np.argsort(-tot):
        print(
            f"  {rows[i]['image'][3:33]:<30}{sig[i]:>11.4f}{tot[i]:>9.1f}{pred[i]:>9.1f}{pred[i] / tot[i]:>7.2f}"
        )

    args.out.write_text(json.dumps({"rows": rows}, indent=2), encoding="utf-8")
    print(f"\nscritto {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
