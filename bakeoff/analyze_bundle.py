"""Analizza uno o piu' bundle di risultati e li confronta.

Serve a rileggere i bundle prodotti da collect_results.py su macchine diverse e
mettere i numeri uno accanto all'altro. Il confronto fra macchine e' il punto:
la qualita' deve essere identica (stessi pesi, stesse foto), i tempi no -- e se la
qualita' NON e' identica, e' un segnale che qualcosa dipende dall'hardware quando
non dovrebbe (per esempio la precisione fp16).

    python analyze_bundle.py incoming\\PC_B results
    python analyze_bundle.py --run out_final incoming\\PC_B results
"""

from __future__ import annotations

import argparse
import json
import sys
from collections import defaultdict
from pathlib import Path

METRIC_ORDER = ["band_mae", "sad", "grad", "conn"]


def load_results(root: Path) -> list[tuple[str, dict]]:
    """Trova i results-*.json sotto `root`, in results/ o nella radice."""
    found: list[tuple[str, dict]] = []
    for candidate in [root / "results", root]:
        if not candidate.is_dir():
            continue
        for path in sorted(candidate.glob("results-*.json")):
            try:
                payload = json.loads(path.read_text(encoding="utf-8"))
            except Exception as exc:  # noqa: BLE001
                print(f"  {path.name}: illeggibile ({exc})", file=sys.stderr)
                continue
            found.append((path.name, payload))
    return found


def summarize(payload: dict) -> dict[tuple[str, str], dict]:
    """Medie per (modello, refine) sui record validi."""
    groups: dict[tuple[str, str], list[dict]] = defaultdict(list)
    for r in payload.get("records", []):
        if "error" in r or not r.get("metrics"):
            continue
        groups[(r["model"], r["refine"])].append(r)

    out: dict[tuple[str, str], dict] = {}
    for key, items in groups.items():
        n = len(items)
        row = {"n": n}
        for m in METRIC_ORDER:
            vals = [i["metrics"][m] for i in items if m in i["metrics"]]
            if vals:
                row[m] = sum(vals) / len(vals)
        row["t_inference"] = sum(i["t_inference_s"] for i in items) / n
        row["t_refine"] = sum(i["t_refine_s"] for i in items) / n
        row["t_fg"] = sum(i["t_fg_s"] for i in items) / n
        row["t_total"] = sum(i["t_total_s"] for i in items) / n
        row["mp"] = sum(i["image_mp"] for i in items) / n
        row["peak_rss"] = max(i["peak_rss_gb"] for i in items)
        out[key] = row
    return out


def machine_line(payload: dict) -> str:
    m = payload.get("machine", {})
    bits = [m.get("hostname", "?")]
    if m.get("gpu"):
        bits.append(f"{m['gpu']} {m.get('gpu_vram_gb', '?')}GB {m.get('gpu_capability', '')}")
    bits.append(f"device={m.get('device', '?')} {m.get('dtype', '')}")
    bits.append(f"py{m.get('python', '?')} torch {m.get('torch', '?')}")
    return " | ".join(str(b) for b in bits)


def print_table(name: str, summary: dict[tuple[str, str], dict]) -> None:
    print(f"\n--- {name} ---")
    header = f"{'modello':<22} {'refine':<7} {'n':>3} {'MP':>5} {'bordoMAE':>9} {'SAD':>7} {'Grad':>7} {'infer':>8} {'refine':>7} {'fg':>6} {'TOT':>8} {'RSS':>6}"
    print(header)
    print("-" * len(header))
    for (model, refine), r in sorted(summary.items(), key=lambda kv: kv[1].get("band_mae", 9)):
        print(
            f"{model:<22} {refine:<7} {r['n']:>3} {r['mp']:>5.1f} "
            f"{r.get('band_mae', 0):>9.4f} {r.get('sad', 0):>7.1f} {r.get('grad', 0):>7.1f} "
            f"{r['t_inference']:>7.2f}s {r['t_refine']:>6.2f}s {r['t_fg']:>5.2f}s "
            f"{r['t_total']:>7.2f}s {r['peak_rss']:>5.1f}G"
        )


def compare(runs: list[tuple[str, str, dict]]) -> None:
    """Confronta lo stesso run fra macchine diverse: tempi e qualita'."""
    if len(runs) < 2:
        return
    print("\n" + "=" * 100)
    print("CONFRONTO FRA MACCHINE")
    print("=" * 100)

    common = set(runs[0][2])
    for _, _, s in runs[1:]:
        common &= set(s)
    if not common:
        print("  nessuna combinazione in comune")
        return

    labels = [host for host, _, _ in runs]
    print(f"\n{'modello / refine':<30} " + " ".join(f"{l[:14]:>16}" for l in labels))
    print("-" * (30 + 17 * len(labels)))
    print("  tempo totale medio")
    for key in sorted(common, key=lambda k: (k[0], k[1])):
        cells = " ".join(f"{s[key]['t_total']:>15.2f}s" for _, _, s in runs)
        print(f"  {key[0]:<28} {key[1]:<0}" if False else f"  {key[0] + ' / ' + key[1]:<28}{cells}")
    print("\n  qualita' (bordo-MAE) -- deve essere identica: stessi pesi, stesse foto")
    for key in sorted(common, key=lambda k: (k[0], k[1])):
        vals = [s[key].get("band_mae", 0) for _, _, s in runs]
        spread = max(vals) - min(vals) if vals else 0
        flag = "  <-- DIVERGE" if spread > 0.002 else ""
        cells = " ".join(f"{v:>16.4f}" for v in vals)
        print(f"  {key[0] + ' / ' + key[1]:<28}{cells}{flag}")

    # Lo speedup e' la ragione per cui si fa questo confronto.
    base_host, _, base = runs[0]
    for host, _, s in runs[1:]:
        ratios = [base[k]["t_total"] / s[k]["t_total"] for k in common if s[k]["t_total"] > 0]
        if ratios:
            print(
                f"\n  {host} e' in media {sum(ratios) / len(ratios):.1f}x piu' veloce di {base_host} "
                f"(min {min(ratios):.1f}x, max {max(ratios):.1f}x)"
            )


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("roots", nargs="+", type=Path, help="cartelle dei bundle estratti")
    ap.add_argument("--run", default=None, help="filtra su un run (es. out_final, out_bigres)")
    args = ap.parse_args()

    per_run: dict[str, list[tuple[str, str, dict]]] = defaultdict(list)

    for root in args.roots:
        results = load_results(root)
        if not results:
            print(f"{root}: nessun results-*.json trovato", file=sys.stderr)
            continue
        for filename, payload in results:
            host = payload.get("machine", {}).get("hostname", root.name)
            # results-<host>-<run>.json ; i vecchi file non hanno il suffisso run
            stem = Path(filename).stem
            run = stem.split("-")[-1] if stem.count("-") >= 2 else "sconosciuto"
            if args.run and run != args.run:
                continue
            print(f"\n{'=' * 100}")
            print(f"{filename}   [{run}]")
            print(machine_line(payload))
            cfg = payload.get("config", {})
            print(
                f"config: {cfg.get('n_images')} foto, cap {cfg.get('max_pixels')} px, "
                f"fit {cfg.get('fit')}, fg-estimation {cfg.get('fg_estimation')}"
            )
            unavailable = payload.get("unavailable", {})
            if unavailable:
                for k, v in unavailable.items():
                    print(f"  NON DISPONIBILE {k}: {str(v)[:110]}")
            summary = summarize(payload)
            print_table(run, summary)
            per_run[run].append((host, filename, summary))

    for run, entries in per_run.items():
        if len(entries) > 1:
            print(f"\n\n### run: {run}")
            compare(entries)
    return 0


if __name__ == "__main__":
    sys.exit(main())
