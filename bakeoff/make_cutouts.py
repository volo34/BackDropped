"""I cutout finali, da guardare: PNG con alpha + provini per l'occhio.

La pipeline completa, non un pezzo: alpha grezzo dalla cache -> raffinamento `cf` ->
**foreground estimation** (il passo che toglie gli aloni, senza il quale il cutout non
e' finito) -> PNG 16 bit con alpha.

Per il giudizio produce anche due provini:

  - un contact sheet di tutti i soggetti su **scacchiera**, per vedere le trasparenze;
  - per ogni foto una striscia 1:1 sulla finestra piu' difficile, composta su
    **magenta** e su **bianco**. Il magenta e' il colore diagnostico del progetto (non
    esiste nelle foto, quindi ogni residuo di sfondo salta all'occhio); il bianco e' il
    caso d'uso reale ed e' li' che si vedono gli aloni scuri.

    python make_cutouts.py --glob "px_*.jpg"
"""

from __future__ import annotations

import argparse
import time
from pathlib import Path

import cv2
import numpy as np

from removebg import refine

MAGENTA = np.array([1.0, 0.0, 1.0], dtype=np.float32)
WHITE = np.array([1.0, 1.0, 1.0], dtype=np.float32)


def checkerboard(h: int, w: int, size: int = 16) -> np.ndarray:
    yy, xx = np.mgrid[0:h, 0:w]
    board = (((yy // size) + (xx // size)) % 2).astype(np.float32)
    return (0.78 + 0.14 * board)[..., None].repeat(3, axis=2)


def over(fg: np.ndarray, alpha: np.ndarray, bg: np.ndarray) -> np.ndarray:
    a = alpha[..., None]
    return np.clip(fg * a + bg * (1.0 - a), 0.0, 1.0)


def to_u8(x: np.ndarray) -> np.ndarray:
    return (np.clip(x, 0.0, 1.0) * 255.0 + 0.5).astype(np.uint8)


def label(width: int, text: str, h: int = 24) -> np.ndarray:
    s = np.full((h, width, 3), 255, dtype=np.uint8)
    cv2.putText(s, text, (6, h - 8), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (20, 20, 20), 1, cv2.LINE_AA)
    return s


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--input", type=Path, default=Path("input"))
    ap.add_argument("--glob", default="px_*.jpg")
    ap.add_argument("--model", default="birefnet_matting")
    ap.add_argument("--cache", type=Path, default=Path("cache"))
    ap.add_argument("--refine", default="cf", choices=["none", "cf"])
    ap.add_argument("--out", type=Path, default=Path("out_cutouts"))
    ap.add_argument("--thumb", type=int, default=460)
    ap.add_argument("--crop", type=int, default=340)
    args = ap.parse_args()

    args.out.mkdir(parents=True, exist_ok=True)
    (args.out / "crops").mkdir(exist_ok=True)
    paths = sorted(args.input.glob(args.glob))
    thumbs = []

    for p in paths:
        key = args.cache / f"profile_alpha_{p.stem}_{args.model}_mp0.npy"
        if not key.exists():
            print(f"  salto {p.stem}: manca l'alpha in cache")
            continue
        image, exif, icc = refine.load_image(str(p))
        alpha_coarse = np.load(key)

        t = time.perf_counter()
        r = refine.refine_alpha(image, alpha_coarse, method=args.refine)
        t_refine = time.perf_counter() - t

        t = time.perf_counter()
        fg = refine.estimate_foreground(image, r.alpha)
        t_fg = time.perf_counter() - t

        refine.save_cutout(
            str(args.out / f"{p.stem}.png"), fg, r.alpha, exif=exif, icc=icc, bit_depth=16
        )
        print(
            f"  {p.stem[3:34]:<31} refine {t_refine:>6.1f}s  fg {t_fg:>5.1f}s  "
            f"banda {r.band_fraction * 100:>5.2f}%"
        )

        # Provino per il contact sheet: su scacchiera, ridotto.
        h, w = image.shape[:2]
        s = args.thumb / max(h, w)
        fg_s = cv2.resize(fg, (int(w * s), int(h * s)), interpolation=cv2.INTER_AREA)
        a_s = cv2.resize(r.alpha, (int(w * s), int(h * s)), interpolation=cv2.INTER_AREA)
        comp = over(fg_s, a_s, checkerboard(*a_s.shape))
        cell = np.full((args.thumb + 24, args.thumb, 3), 255, dtype=np.uint8)
        img = to_u8(comp)
        cell[24 : 24 + img.shape[0], : img.shape[1]] = img
        cell[:24] = label(args.thumb, p.stem[3:34])
        thumbs.append(cell)

        # Striscia 1:1 sulla finestra piu' difficile: magenta e bianco.
        boxes = refine.find_critical_crops(r.alpha, n=1, crop=args.crop)
        if boxes:
            x, y, cw, ch = boxes[0]
            f, a = fg[y : y + ch, x : x + cw], r.alpha[y : y + ch, x : x + cw]
            strip = np.hstack(
                [
                    np.vstack([label(cw, "originale"), to_u8(image[y : y + ch, x : x + cw])]),
                    np.full((ch + 24, 6, 3), 255, np.uint8),
                    np.vstack([label(cw, "su magenta"), to_u8(over(f, a, MAGENTA))]),
                    np.full((ch + 24, 6, 3), 255, np.uint8),
                    np.vstack([label(cw, "su bianco"), to_u8(over(f, a, WHITE))]),
                ]
            )
            cv2.imwrite(
                str(args.out / "crops" / f"{p.stem}.png"), cv2.cvtColor(strip, cv2.COLOR_RGB2BGR)
            )

    if thumbs:
        cols = 4
        rows = [thumbs[i : i + cols] for i in range(0, len(thumbs), cols)]
        rows = [r + [np.full_like(r[0], 255)] * (cols - len(r)) for r in rows]
        sheet = np.vstack([np.hstack(r) for r in rows])
        out = args.out / f"_contact_{args.model}_{args.refine}.png"
        cv2.imwrite(str(out), cv2.cvtColor(sheet, cv2.COLOR_RGB2BGR))
        print(f"\ncontact sheet: {out}  ({len(thumbs)} soggetti)")
    print(f"PNG a piena risoluzione con alpha in {args.out}/")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
