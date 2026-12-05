"""Estrae le N immagini piu' grandi di un test set, con il loro ground-truth.

Serve per il run a piena risoluzione: il fattore di upscale conta, e le foto
piccole non producono il regime che vogliamo misurare. Su un'immagine da 2 MP un
modello a 2048 fa persino DOWNsampling dell'alpha, quindi il raffinamento non ha
niente da correggere e il risultato sarebbe fuorviante.

    python make_bigres_subset.py --src input_ppm8 --dst input_bigres --n 3
"""

from __future__ import annotations

import argparse
import shutil
import sys
from pathlib import Path

SUFFIXES = {".png", ".jpg", ".jpeg", ".webp", ".tif", ".tiff", ".bmp"}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--src", type=Path, required=True)
    ap.add_argument("--dst", type=Path, required=True)
    ap.add_argument("--n", type=int, default=3)
    args = ap.parse_args()

    from PIL import Image

    Image.MAX_IMAGE_PIXELS = None  # foto da fotocamera, non immagini ostili

    if not args.src.is_dir():
        print(f"ERRORE: {args.src} non esiste", file=sys.stderr)
        return 2

    src_gt = args.src / "_gt"
    dst_gt = args.dst / "_gt"
    args.dst.mkdir(parents=True, exist_ok=True)
    if src_gt.is_dir():
        dst_gt.mkdir(parents=True, exist_ok=True)

    sized: list[tuple[int, Path, tuple[int, int]]] = []
    for path in sorted(args.src.iterdir()):
        if not path.is_file() or path.suffix.lower() not in SUFFIXES:
            continue
        try:
            with Image.open(path) as im:
                sized.append((im.size[0] * im.size[1], path, im.size))
        except Exception as exc:  # noqa: BLE001
            print(f"  {path.name}: illeggibile ({exc})")

    if not sized:
        print(f"ERRORE: nessuna immagine in {args.src}", file=sys.stderr)
        return 2

    sized.sort(reverse=True)
    for pixels, path, (w, h) in sized[: args.n]:
        shutil.copy2(path, args.dst / path.name)
        gt = src_gt / f"{path.stem}.png"
        if gt.exists():
            shutil.copy2(gt, dst_gt / gt.name)
        print(f"  {path.name}  {w}x{h}  {pixels / 1e6:.1f} MP")

    print(f"\n{min(args.n, len(sized))} immagini in {args.dst.resolve()}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
