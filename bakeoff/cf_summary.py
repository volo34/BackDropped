"""Aggrega i record JSON di profile_cf.py nelle tabelle del report.

Non misura niente: rilegge results/cf_profile_*.json e results/cf_alltiles_*.json
e li mette in forma leggibile. Tenuto separato dalla misura di proposito, cosi'
si puo' ricomporre la tabella senza rieseguire nulla.

    python cf_summary.py
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path

import numpy as np

STAGES = ["prep", "split", "laplacian", "submatrix_LU", "submatrix_R", "ichol", "rhs", "cg"]
MODEL_SHORT = {"birefnet_matting": "matting", "birefnet_hr_matting": "hr_matting"}


def attribution(rec: dict) -> tuple[dict[str, float], str, int]:
    """Tempo per stadio nel regime che refine.py ha davvero percorso.

    Con il tiling attivo la popolazione sono i tile misurati; senza tiling
    refine.py risolve il bounding box in un colpo, quindi l'attribuzione giusta
    e' quella della finestra unica. Mescolare i due regimi darebbe percentuali
    che non corrispondono a nessuna esecuzione reale.
    """
    if rec.get("tiling_active"):
        tiles = [t for t in rec.get("tiles_measured", []) if not t.get("skipped_no_constraints")]
        if not tiles:
            return {}, "tiling (nessun tile misurato)", 0
        agg = {s: float(sum(t["stages"].get(s, 0.0) for t in tiles)) for s in STAGES}
        n_meas = len(tiles)
        complete = n_meas >= rec.get("n_tiles", 0)
        return agg, ("tiling, tutti i tile" if complete else f"tiling, {n_meas} tile campione"), n_meas
    whole = rec.get("whole_window") or {}
    if not whole.get("stages"):
        return {}, "finestra unica (non misurata)", 0
    return {s: float(whole["stages"].get(s, 0.0)) for s in STAGES}, "finestra unica", 1


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--dir", type=Path, default=Path("results"))
    args = ap.parse_args()

    recs = []
    for pattern in ("cf_profile_*.json", "cf_alltiles_*.json"):
        for p in sorted(args.dir.glob(pattern)):
            r = json.loads(p.read_text())
            r["_file"] = p.name
            r["_alltiles"] = p.name.startswith("cf_alltiles")
            recs.append(r)
    if not recs:
        print("nessun record")
        return 1

    def key(r):
        return (r["model"], r["image"], -(r["max_pixels"] or 10**9), r["_alltiles"])

    recs.sort(key=key)

    print("=" * 118)
    print("SCALA DI RISOLUZIONI -- tempo reale di cf e geometria")
    print("=" * 118)
    hdr = (f"{'modello':<11}{'foto':<7}{'cap':>5}{'MP':>6}{'bnd':>4}{'band%':>7}"
           f"{'incMpx':>8}{'regime':>8}{'tile':>5}{'salt':>5}{'areaMpx':>8}"
           f"{'reale_s':>9}{'s/Mpxinc':>9}{'picco_GB':>9}")
    print(hdr)
    print("-" * len(hdr))
    for r in recs:
        if r["_alltiles"]:
            continue
        reg = "TILING" if r.get("tiling_active") else "unica"
        real = r.get("real_refine_s")
        e2e = r.get("endtoend") or {}
        print(f"{MODEL_SHORT.get(r['model'], r['model']):<11}{r['image'][:6]:<7}"
              f"{(r['max_pixels'] // 10**6) if r['max_pixels'] else 0:>5}"
              f"{r['image_mp']:>6.2f}{r['band_px']:>4}{r['band_fraction'] * 100:>7.3f}"
              f"{r['n_unknown'] / 1e6:>8.3f}{reg:>8}{r.get('n_tiles', 0):>5}"
              f"{r.get('n_tiles_skipped_no_constraints', 0):>5}"
              f"{r.get('total_window_px', 0) / 1e6:>8.3f}"
              f"{(real if real else float('nan')):>9.2f}"
              f"{(r.get('s_per_mpx_unknown') or float('nan')):>9.2f}"
              f"{(e2e.get('peak_gb') or float('nan')):>9.2f}")

    print("\n" + "=" * 118)
    print("ATTRIBUZIONE PER STADIO (percentuale del tempo attribuito, nel regime reale)")
    print("=" * 118)
    hdr2 = (f"{'modello':<11}{'foto':<7}{'cap':>5}{'base':<26}"
            + "".join(f"{s[:9]:>10}" for s in STAGES) + f"{'somma_s':>9}{'copert':>8}")
    print(hdr2)
    print("-" * len(hdr2))
    for r in recs:
        agg, basis, _ = attribution(r)
        if not agg:
            continue
        tot = sum(agg.values())
        if tot <= 0:
            continue
        real = r.get("real_refine_s")
        cov = (tot / real) if real else float("nan")
        print(f"{MODEL_SHORT.get(r['model'], r['model']):<11}{r['image'][:6]:<7}"
              f"{(r['max_pixels'] // 10**6) if r['max_pixels'] else 0:>5}{basis:<26}"
              + "".join(f"{agg[s] / tot * 100:>10.1f}" for s in STAGES)
              + f"{tot:>9.2f}{cov:>8.2f}")

    print("\n  'copert' = somma degli stadi / tempo reale dello stadio refine.")
    print("  Il resto e' contorno di refine.py che scala con l'AREA DELL'IMMAGINE, non")
    print("  con la finestra: due maschere booleane a piena risoluzione")
    print("  (alpha[trimap_up == TRIMAP_FG] = 1.0 e la gemella BG), il np.clip finale,")
    print("  np.where(unknown), out = alpha_up.copy() e le copie interne di pymatting.")

    print("\n" + "=" * 118)
    print("STIMA CONTRO REALTA' (solo dove refine.py ha fatto tiling)")
    print("=" * 118)
    hdr3 = (f"{'modello':<11}{'foto':<7}{'cap':>5}{'tile':>5}{'misurati':>9}"
            f"{'reale_s':>9}{'tilexN_s':>10}{'rapporto':>9}{'perArea_s':>11}{'rapporto':>9}")
    print(hdr3)
    print("-" * len(hdr3))
    for r in recs:
        if not r.get("tiling_active") or not r.get("real_refine_s"):
            continue
        n_meas = len([t for t in r.get("tiles_measured", [])
                      if not t.get("skipped_no_constraints")])
        print(f"{MODEL_SHORT.get(r['model'], r['model']):<11}{r['image'][:6]:<7}"
              f"{(r['max_pixels'] // 10**6) if r['max_pixels'] else 0:>5}"
              f"{r.get('n_tiles', 0):>5}{n_meas:>9}{r['real_refine_s']:>9.2f}"
              f"{r.get('est_naive_s', float('nan')):>10.2f}"
              f"{r.get('est_naive_over_real', float('nan')):>9.3f}"
              f"{r.get('est_by_area_s', float('nan')):>11.2f}"
              f"{r.get('est_by_area_over_real', float('nan')):>9.3f}")

    print("\n" + "=" * 118)
    print("FINESTRA UNICA CONTRO TILING, e costo del JIT")
    print("=" * 118)
    hdr4 = (f"{'modello':<11}{'foto':<7}{'cap':>5}{'bboxMpx':>9}{'prev_GB':>9}"
            f"{'unica_s':>9}{'picco_GB':>9}{'reale_s':>9}{'esito':<34}{'JIT_1/2':>8}")
    print(hdr4)
    print("-" * len(hdr4))
    for r in recs:
        if r["_alltiles"]:
            continue
        w = r.get("whole_window") or {}
        if w.get("skipped"):
            esito = "saltata per previsione allocazione"
        elif w.get("memory_error"):
            esito = "MemoryError"
        elif w.get("error"):
            esito = w["error"][:33]
        elif w.get("skipped_no_constraints"):
            esito = "senza vincoli FG/BG"
        else:
            esito = "misurata"
        jit = (r.get("jit_check") or {}).get("ratio", float("nan"))
        print(f"{MODEL_SHORT.get(r['model'], r['model']):<11}{r['image'][:6]:<7}"
              f"{(r['max_pixels'] // 10**6) if r['max_pixels'] else 0:>5}"
              f"{r.get('bbox_px', 0) / 1e6:>9.3f}"
              f"{(w.get('predicted_gb') or w.get('predicted_alloc_gb') or float('nan')):>9.2f}"
              f"{(w.get('total_s') or float('nan')):>9.2f}"
              f"{(w.get('peak_gb') or float('nan')):>9.2f}"
              f"{(r.get('real_refine_s') or float('nan')):>9.2f}{esito:<34}{jit:>8.3f}")

    print("\n" + "=" * 118)
    print("CG e ICHOL: iterazioni e shift accettato (su tutte le finestre misurate)")
    print("=" * 118)
    its, shifts, ratios = [], set(), []
    for r in recs:
        wins = list(r.get("tiles_measured", []))
        if r.get("whole_window", {}).get("stages"):
            wins.append(r["whole_window"])
        jc = r.get("jit_check") or {}
        for w in wins:
            if w.get("cg_iters"):
                its.append(w["cg_iters"])
            if w.get("ichol_shift_used") is not None:
                shifts.add(w["ichol_shift_used"])
            if w.get("nnz_over_25n") is not None:
                ratios.append(w["nnz_over_25n"])
        if jc.get("ratio"):
            pass
    if its:
        a = np.array(its)
        print(f"  finestre con CG misurato    : {len(a)}")
        print(f"  iterazioni CG               : min {a.min()}  mediana {int(np.median(a))}  "
              f"max {a.max()}  (maxiter di default = 10000)")
    if ratios:
        b = np.array(ratios)
        print(f"  L.nnz / (25*n)              : min {b.min():.6f}  max {b.max():.6f}  "
              f"su {len(b)} finestre")
    print(f"  shift ichol accettati        : {sorted(shifts)}  "
          f"(la lista provata parte da 1e-3)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
