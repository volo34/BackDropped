"""Genera il contact sheet HTML del bake-off.

Il report e' lo strumento di giudizio, non un abbellimento. E' costruito attorno a
due idee:

1. **Composizione su magenta.** Un cutout guardato su sfondo a scacchiera sembra
   sempre buono. Composto su magenta puro, ogni residuo di alone o di colore non
   decontaminato diventa una frangia visibile. Bianco e nero servono a beccare gli
   errori nell'altro verso (bordo scuro su fondo chiaro e viceversa).

2. **Crop a risoluzione nativa 1:1.** Guardare l'immagine intera rimpicciolita non
   dice niente sulla qualita' del bordo. Le finestre mostrate sono quelle con piu'
   pixel semitrasparenti, cioe' esattamente dove i modelli si differenziano, e sono
   le STESSE per tutti i modelli sulla stessa foto, cosi' il confronto e' onesto.

Uso: python report.py [out_dir]
"""

from __future__ import annotations

import html
import json
import sys
from collections import defaultdict
from pathlib import Path

BACKGROUNDS = ["magenta", "white", "black"]

CSS = """
:root { color-scheme: dark; }
* { box-sizing: border-box; }
body { margin: 0; padding: 24px; background: #14161a; color: #e6e8eb;
       font: 14px/1.5 "Segoe UI", system-ui, sans-serif; }
h1 { font-size: 22px; margin: 0 0 4px; }
h2 { font-size: 18px; margin: 40px 0 4px; padding-top: 16px; border-top: 1px solid #2a2e35; }
h3 { font-size: 14px; margin: 20px 0 8px; color: #9aa3ad; font-weight: 600;
     text-transform: uppercase; letter-spacing: .06em; }
.sub { color: #9aa3ad; margin: 0 0 20px; }
a { color: #7cc4ff; }
table { border-collapse: collapse; margin: 12px 0 24px; font-size: 13px; }
th, td { padding: 6px 12px; text-align: left; border-bottom: 1px solid #2a2e35; }
th { color: #9aa3ad; font-weight: 600; }
td.num { text-align: right; font-variant-numeric: tabular-nums; }
.best { color: #7ee787; font-weight: 600; }
.warn { color: #ffa657; }
.err  { color: #ff7b72; }
.grid { display: grid; gap: 12px; grid-template-columns: repeat(auto-fill, minmax(300px, 1fr)); }
.card { background: #1b1f26; border: 1px solid #2a2e35; border-radius: 8px; overflow: hidden; }
.card > .label { padding: 6px 10px; font-size: 12px; color: #9aa3ad;
                 border-bottom: 1px solid #2a2e35; display: flex; justify-content: space-between; }
.card img { display: block; width: 100%; height: auto; }
.crops { display: grid; gap: 8px; grid-template-columns: repeat(auto-fill, minmax(240px, 1fr)); }
.crop { background: #1b1f26; border: 1px solid #2a2e35; border-radius: 6px; overflow: hidden; }
.crop img { display: block; width: 100%; height: auto; image-rendering: pixelated; }
.crop .label { padding: 4px 8px; font-size: 11px; color: #9aa3ad; }
.bgpick { margin: 12px 0; }
.bgpick button { background: #22262e; color: #e6e8eb; border: 1px solid #2a2e35;
                 padding: 6px 14px; border-radius: 6px; cursor: pointer; font: inherit; }
.bgpick button.on { background: #7cc4ff; color: #14161a; border-color: #7cc4ff; }
.note { background: #1b1f26; border-left: 3px solid #7cc4ff; padding: 12px 16px;
        border-radius: 0 6px 6px 0; margin: 16px 0; }
details { margin: 8px 0; }
summary { cursor: pointer; color: #9aa3ad; }
"""

JS = """
function pickBg(bg) {
  document.querySelectorAll('[data-bg]').forEach(el => {
    el.style.display = el.dataset.bg === bg ? '' : 'none';
  });
  document.querySelectorAll('.bgpick button').forEach(b => {
    b.classList.toggle('on', b.dataset.bg === bg);
  });
  localStorage.setItem('bakeoffBg', bg);
}
window.addEventListener('DOMContentLoaded', () => {
  pickBg(localStorage.getItem('bakeoffBg') || 'magenta');
});
"""


def esc(value: object) -> str:
    return html.escape(str(value))


def machine_table(machine: dict) -> str:
    rows = "".join(
        f"<tr><th>{esc(k)}</th><td>{esc(v)}</td></tr>"
        for k, v in machine.items()
        if v is not None
    )
    return f"<table>{rows}</table>"


def timing_table(records: list[dict]) -> str:
    """Tempi medi per combinazione, ordinati dal piu' veloce."""
    ok = [r for r in records if "error" not in r]
    if not ok:
        return "<p class='err'>Nessuna combinazione riuscita.</p>"

    grouped: dict[tuple[str, str], list[dict]] = defaultdict(list)
    for r in ok:
        grouped[(r["model"], r["refine"])].append(r)

    rows = []
    for (model, method), items in grouped.items():
        n = len(items)
        rows.append(
            {
                "model": model,
                "refine": method,
                "n": n,
                "license": items[0].get("model_license", ""),
                "res": items[0].get("model_res", ""),
                "infer": sum(i["t_inference_s"] for i in items) / n,
                "refine_s": sum(i["t_refine_s"] for i in items) / n,
                "fg": sum(i["t_fg_s"] for i in items) / n,
                "total": sum(i["t_total_s"] for i in items) / n,
                "band": sum(i["band_fraction"] for i in items) / n * 100,
                "mp": sum(i["image_mp"] for i in items) / n,
                "peak": max(i["peak_rss_gb"] for i in items),
            }
        )
    rows.sort(key=lambda r: r["total"])
    fastest = rows[0]["total"] if rows else 0

    body = "".join(
        f"<tr>"
        f"<td>{esc(r['model'])}</td><td>{esc(r['refine'])}</td>"
        f"<td class='num'>{r['n']}</td>"
        f"<td class='num'>{r['mp']:.1f}</td>"
        f"<td class='num'>{r['infer']:.2f}</td>"
        f"<td class='num'>{r['refine_s']:.2f}</td>"
        f"<td class='num'>{r['fg']:.2f}</td>"
        f"<td class='num {'best' if r['total'] == fastest else ''}'>{r['total']:.2f}</td>"
        f"<td class='num'>{r['band']:.2f}%</td>"
        f"<td class='num'>{r['peak']:.1f}</td>"
        f"<td>{esc(r['license'])}</td>"
        f"</tr>"
        for r in rows
    )
    return (
        "<table><thead><tr>"
        "<th>modello</th><th>refine</th><th>n</th><th>MP medi</th>"
        "<th>inferenza s</th><th>refine s</th><th>fg-est s</th><th>TOTALE s</th>"
        "<th>banda</th><th>RSS picco GB</th><th>licenza</th>"
        "</tr></thead><tbody>" + body + "</tbody></table>"
    )


def metrics_table(records: list[dict]) -> str:
    """Classifica quantitativa, se esiste un ground-truth.

    Ordinata per **MAE sul bordo**, non per MAE globale: il MAE globale e'
    dominato dalle grandi aree piatte dove ogni modello e' perfetto, quindi
    ordinare per quello mette in cima il modello con il soggetto piu' compatto,
    non quello con i bordi migliori.
    """
    from removebg import metrics as metrics_mod

    scored = [r for r in records if "error" not in r and r.get("metrics")]
    if not scored:
        return ""

    grouped: dict[tuple[str, str], list[dict]] = defaultdict(list)
    for r in scored:
        grouped[(r["model"], r["refine"])].append(r)

    keys = list(metrics_mod.METRIC_META)
    rows = []
    for (model, method), items in grouped.items():
        row = {"model": model, "refine": method, "n": len(items)}
        for k in keys:
            row[k] = sum(i["metrics"][k] for i in items) / len(items)
        rows.append(row)
    rows.sort(key=lambda r: r["band_mae"])

    # Il migliore per ciascuna metrica, rispettando il verso di ognuna.
    best = {}
    for k in keys:
        _, lower_better = metrics_mod.METRIC_META[k]
        best[k] = min(r[k] for r in rows) if lower_better else max(r[k] for r in rows)

    header = "".join(
        f"<th>{esc(metrics_mod.METRIC_META[k][0])}</th>" for k in keys
    )
    body = []
    for r in rows:
        cells = "".join(
            f"<td class='num {'best' if abs(r[k] - best[k]) < 1e-9 else ''}'>"
            f"{r[k]:.4f}</td>"
            if k in ("mae", "band_mae", "iou")
            else f"<td class='num {'best' if abs(r[k] - best[k]) < 1e-9 else ''}'>{r[k]:.2f}</td>"
            for k in keys
        )
        body.append(
            f"<tr><td>{esc(r['model'])}</td><td>{esc(r['refine'])}</td>"
            f"<td class='num'>{r['n']}</td>{cells}</tr>"
        )

    return (
        "<h2>Classifica quantitativa (vs ground-truth)</h2>"
        "<p class='sub'>Ordinata per <b>MAE sul bordo</b>: il MAE globale e' dominato "
        "dalle grandi aree piatte dove ogni modello e' perfetto, quindi ordinare per "
        "quello premierebbe il soggetto piu' compatto, non il bordo migliore. "
        "Tutte le metriche sono \"piu' basso e' meglio\" tranne IoU. "
        "<b>I numeri non sostituiscono i crop 1:1</b>: un modello puo' vincere sulla "
        "media e perdere esattamente sulle foto che ti interessano.</p>"
        "<table><thead><tr><th>modello</th><th>refine</th><th>n</th>"
        + header
        + "</tr></thead><tbody>"
        + "".join(body)
        + "</tbody></table>"
    )


def error_section(records: list[dict], unavailable: dict[str, str]) -> str:
    errors = [r for r in records if "error" in r]
    if not errors and not unavailable:
        return ""
    parts = ["<h2>Problemi</h2>"]
    if unavailable:
        parts.append("<h3>Modelli non caricati</h3><table>")
        for key, why in unavailable.items():
            parts.append(f"<tr><th>{esc(key)}</th><td class='err'>{esc(why)}</td></tr>")
        parts.append("</table>")
    if errors:
        parts.append("<h3>Combinazioni fallite</h3><table>")
        for r in errors:
            parts.append(
                f"<tr><th>{esc(r['model'])} / {esc(r.get('refine'))}</th>"
                f"<td>{esc(r['image'])}</td>"
                f"<td class='err'>{esc(r['error'])}</td></tr>"
            )
        parts.append("</table>")
    return "".join(parts)


def image_section(out_dir: Path, stem: str, records: list[dict]) -> str:
    combos = sorted({(r["model"], r["refine"]) for r in records if "error" not in r})
    if not combos:
        return ""

    parts = [f"<h2>{esc(stem)}</h2>"]
    first = records[0]
    parts.append(
        f"<p class='sub'>{first['image_px'][0]}x{first['image_px'][1]} "
        f"({first['image_mp']} MP)"
        + (" <span class='warn'>[ridotta da --max-pixels]</span>" if first.get("image_capped") else "")
        + "</p>"
    )

    original = out_dir / stem / "_original.jpg"
    if original.exists():
        parts.append(
            f"<div class='grid'><div class='card'><div class='label'><span>originale</span></div>"
            f"<img src='{esc(stem)}/_original.jpg' loading='lazy'></div></div>"
        )

    parts.append("<h3>Composizione a schermo intero</h3>")
    parts.append("<div class='grid'>")
    for model, method in combos:
        combo = f"{model}__{method}"
        rec = next(
            (r for r in records if r["model"] == model and r["refine"] == method), None
        )
        secs = f"{rec['t_total_s']:.1f}s" if rec else ""
        for bg in BACKGROUNDS:
            img = out_dir / stem / combo / f"on_{bg}.jpg"
            if not img.exists():
                continue
            parts.append(
                f"<div class='card' data-bg='{bg}'>"
                f"<div class='label'><span>{esc(model)} / {esc(method)}</span>"
                f"<span>{esc(secs)}</span></div>"
                f"<img src='{esc(stem)}/{esc(combo)}/on_{bg}.jpg' loading='lazy'></div>"
            )
    parts.append("</div>")

    # Crop a risoluzione nativa: e' qui che si decide.
    crop_boxes = records[0].get("crops") or []
    for idx, box in enumerate(crop_boxes):
        parts.append(
            f"<h3>Bordo critico #{idx + 1} — 1:1 a risoluzione nativa "
            f"(x={box[0]}, y={box[1]}, {box[2]}x{box[3]} px)</h3>"
        )
        parts.append("<div class='crops'>")
        for model, method in combos:
            combo = f"{model}__{method}"
            for bg in BACKGROUNDS:
                img = out_dir / stem / combo / f"crop{idx}_{bg}.png"
                if not img.exists():
                    continue
                parts.append(
                    f"<div class='crop' data-bg='{bg}'>"
                    f"<img src='{esc(stem)}/{esc(combo)}/crop{idx}_{bg}.png' loading='lazy'>"
                    f"<div class='label'>{esc(model)} / {esc(method)}</div></div>"
                )
        parts.append("</div>")

    parts.append("<details><summary>Maschere alpha</summary><div class='grid'>")
    for model, method in combos:
        combo = f"{model}__{method}"
        img = out_dir / stem / combo / "alpha.jpg"
        if not img.exists():
            continue
        parts.append(
            f"<div class='card'><div class='label'><span>{esc(model)} / {esc(method)}</span></div>"
            f"<img src='{esc(stem)}/{esc(combo)}/alpha.jpg' loading='lazy'></div>"
        )
    parts.append("</div></details>")
    return "".join(parts)


def main() -> int:
    out_dir = Path(sys.argv[1]) if len(sys.argv) > 1 else Path("out")
    results_path = out_dir / "results.json"
    if not results_path.exists():
        print(f"ERRORE: {results_path} non trovato. Lancia prima run_bakeoff.py", file=sys.stderr)
        return 2

    payload = json.loads(results_path.read_text(encoding="utf-8"))
    records = payload["records"]
    machine = payload["machine"]
    config = payload["config"]

    by_image: dict[str, list[dict]] = defaultdict(list)
    for r in records:
        by_image[r["image"]].append(r)

    fg_on = config.get("fg_estimation", True)
    parts = [
        "<!doctype html><html lang='it'><head><meta charset='utf-8'>",
        "<meta name='viewport' content='width=device-width, initial-scale=1'>",
        "<title>Bake-off rimozione sfondo</title>",
        f"<style>{CSS}</style></head><body>",
        "<h1>Bake-off rimozione sfondo</h1>",
        f"<p class='sub'>{len(by_image)} foto, "
        f"{len({(r['model'], r['refine']) for r in records if 'error' not in r})} combinazioni, "
        f"{payload['wall_clock_s']:.0f}s totali</p>",
        "<div class='note'><b>Come si guarda questo report.</b> Il default e' la "
        "composizione su <b>magenta</b>: e' un colore che non esiste nelle foto "
        "naturali, quindi qualunque alone o colore di sfondo non decontaminato si "
        "vede come frangia. Poi passa a bianco e nero per beccare gli errori "
        "nell'altro verso. <b>Il giudizio vero si fa sui crop 1:1</b>, non sulle "
        "immagini intere: sono le finestre con piu' pixel semitrasparenti, e sono le "
        "stesse per tutti i modelli sulla stessa foto.",
        (
            "</div>"
            if fg_on
            else " <b class='warn'>Attenzione: questo run e' stato fatto con "
            "--no-fg-estimation, quindi gli aloni NON sono stati corretti. "
            "Serve solo come confronto per misurare quanto vale quel passo.</b></div>"
        ),
        "<div class='bgpick'>Sfondo: "
        + "".join(
            f"<button data-bg='{bg}' onclick=\"pickBg('{bg}')\">{bg}</button>"
            for bg in BACKGROUNDS
        )
        + "</div>",
        "<h2>Macchina</h2>",
        machine_table(machine),
        metrics_table(records),
        "<h2>Tempi e risorse</h2>",
        "<p class='sub'>Medie su tutte le foto. L'ordine e' per tempo totale "
        "crescente: la colonna che conta per la scelta finale e' comunque la "
        "qualita' che vedi sotto, non questa.</p>",
        timing_table(records),
        error_section(records, payload.get("unavailable", {})),
    ]

    for stem in sorted(by_image):
        parts.append(image_section(out_dir, stem, by_image[stem]))

    parts.append(f"<script>{JS}</script></body></html>")

    report_path = out_dir / "report.html"
    report_path.write_text("".join(parts), encoding="utf-8")
    print(f"Report scritto: {report_path.resolve()}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
