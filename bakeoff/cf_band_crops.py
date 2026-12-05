"""Ritagli 1:1 per giudicare a occhio la larghezza della banda.

Motivo per cui esiste. Lo sweep in `cf_band.py` dice che una banda a 3 batte la regola
adattiva su bordo-MAE, Conn, SAD e tempo, e sul Grad in 3 casi su 4. Ma STATO.md §1 dice
che includere `cf` e' **una scelta percettiva, non metrica**, e la stessa cosa vale per
quanto larga farla. Le metriche indicano dove guardare; non decidono.

Quindi: stesse finestre critiche per tutte le varianti (`find_critical_crops` le sceglie
UNA volta sull'alpha piu' morbido), composizione su **magenta** come nel resto del
progetto — un colore che non esiste nelle foto, quindi ogni alone o residuo di sfondo
salta all'occhio — piu' una striscia dell'alpha in scala di grigi, dove i capelli si
leggono meglio che sul composito.

    python cf_band_crops.py --image input_bigres\\ppm_08_...png --model birefnet_matting
"""

from __future__ import annotations

import argparse
from pathlib import Path

import cv2
import numpy as np

from removebg import refine

MAGENTA = np.array([1.0, 0.0, 1.0], dtype=np.float32)


def composite(image: np.ndarray, alpha: np.ndarray) -> np.ndarray:
    """Soggetto su magenta. Senza foreground estimation: qui si giudica l'alpha."""
    a = alpha[..., None]
    return np.clip(image * a + MAGENTA * (1.0 - a), 0.0, 1.0)


def to_u8(x: np.ndarray) -> np.ndarray:
    return (np.clip(x, 0.0, 1.0) * 255.0 + 0.5).astype(np.uint8)


def label_strip(width: int, text: str, height: int = 22) -> np.ndarray:
    strip = np.full((height, width, 3), 255, dtype=np.uint8)
    cv2.putText(
        strip, text, (6, height - 7), cv2.FONT_HERSHEY_SIMPLEX, 0.45, (0, 0, 0), 1,
        cv2.LINE_AA,
    )
    return strip


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--image", type=Path, required=True)
    ap.add_argument("--model", default="birefnet_matting")
    ap.add_argument("--cache", type=Path, default=Path("cache"))
    ap.add_argument("--bands", default="", help="default: none, 2, 3, e la banda automatica")
    ap.add_argument("--crop", type=int, default=320)
    ap.add_argument("--n-crops", type=int, default=3)
    ap.add_argument("--out", type=Path, default=Path("results/cf_band_crops"))
    args = ap.parse_args()

    image, _, _ = refine.load_image(str(args.image))
    key = args.cache / f"profile_alpha_{args.image.stem}_{args.model}_mp0.npy"
    if not key.exists():
        print(f"ERRORE: manca l'alpha grezzo in cache: {key}")
        return 2
    alpha_coarse = np.load(key)

    auto = refine._legacy_adaptive_band_px(alpha_coarse.shape[:2], image.shape[:2])
    if args.bands:
        bands = [int(b) for b in args.bands.split(",")]
    else:
        bands = sorted({2, 3, auto})
    print(f"{args.image.stem}  {args.model}  banda della vecchia regola = {auto}  varianti: none + {bands}")

    variants: list[tuple[str, np.ndarray]] = []
    base = refine.refine_alpha(image, alpha_coarse, method="none")
    variants.append(("none (baseline)", base.alpha))
    for b in bands:
        r = refine.refine_alpha(image, alpha_coarse, method="cf", band_px=b)
        tag = f"cf banda={b}" + (" [LEGACY]" if b == auto else "")
        variants.append((f"{tag}  {r.timings['refine']:.1f}s", r.alpha))
        print(f"  banda {b:<2} -> {r.timings['refine']:.2f}s")

    # Le finestre si scelgono UNA volta sola, sull'alpha con piu' pixel morbidi,
    # altrimenti ogni variante verrebbe giudicata su un ritaglio diverso.
    richest = max(variants, key=lambda v: ((v[1] > 0.05) & (v[1] < 0.95)).sum())
    boxes = refine.find_critical_crops(richest[1], n=args.n_crops, crop=args.crop)
    print(f"  finestre critiche (da '{richest[0]}'): {boxes}")

    args.out.mkdir(parents=True, exist_ok=True)
    written = []
    for i, (x, y, cw, ch) in enumerate(boxes):
        columns = []
        for label, alpha in variants:
            comp = to_u8(composite(image, alpha)[y : y + ch, x : x + cw])
            a_gray = cv2.cvtColor(to_u8(alpha[y : y + ch, x : x + cw]), cv2.COLOR_GRAY2RGB)
            col = np.vstack([label_strip(cw, label), comp, a_gray])
            columns.append(col)
            columns.append(np.full((col.shape[0], 6, 3), 255, dtype=np.uint8))
        sheet = np.hstack(columns[:-1])
        p = args.out / f"{args.image.stem}_{args.model}_crop{i}.png"
        cv2.imwrite(str(p), cv2.cvtColor(sheet, cv2.COLOR_RGB2BGR))
        written.append(p)
        print(f"  scritto {p}")

    print(
        "\nCome si guarda: riga alta = soggetto su magenta (gli aloni e i residui di\n"
        "sfondo saltano all'occhio), riga bassa = alpha in grigio (i capelli si leggono\n"
        "meglio qui). Colonne da sinistra: baseline, poi le bande in ordine crescente."
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
