"""Quanto costa scrivere il cutout, e quanto si puo' risparmiare: tempo e dimensione.

Sulla 3060 il salvataggio del PNG a 16 bit e' il 49% del lotto `normale`, su PC A il
18% (STATO.md §7). Questo script lo misura da solo, sui cutout veri a 16 bit di
`out_cutouts/` (scritti da `refine.save_cutout`), senza modello ne' raffinamento.

Due leve, incrociate:

  encoder   livello zlib, filtro PNG e strategia di cv2.imencode
  azzera    RGB a zero dove alpha == 0. Quei pixel sono invisibili ma portano il
            colore extrapolato dalla foreground estimation, che zlib comprime come
            se fosse immagine. Lossless per tutto cio' che si vede; cambia i byte.
            Con --band N si azzerano solo quelli a piu' di N px dal soggetto: chi
            allarga la maschera in un editor trova ancora il colore esteso vicino
            al bordo.

Ogni encoding viene decodificato e confrontato con l'array di partenza (azzerato o no):
se non torna identico la riga e' marcata `ok=False`.

    python png_compress.py                 # sottoinsieme di 6 foto
    python png_compress.py --all           # tutte e 16
    python png_compress.py --band 4 16 64 --configs "L1 up" "L3 paeth"
"""

from __future__ import annotations

import argparse
import json
import platform
import time
from datetime import datetime
from pathlib import Path

import cv2
import numpy as np

HERE = Path(__file__).resolve().parent
SRC = HERE / "out_cutouts"
OUT = HERE / "results" / "png_compress.json"

# Diverse per dimensione e per quota di trasparente (vedi la tabella nel report).
SUBSET = [
    "px_capelli_ricci_7389020",   # 24 MP, il file piu' grosso (51 MB), a=0 46%
    "px_tulle_donna_10544082",    # 24 MP, a=0 74%
    "px_multi_abbraccio_29265244",  # 13,5 MP, a=0 50%
    "px_tulle_closeup_8935893",   # 10,7 MP, a=0 19%: il caso in cui azzerare rende meno
    "px_rete_dettaglio_683402",   # 10 MP, a=0 86%, alpha frastagliato
    "px_pelo_fluffy_33934951",    # 9,3 MP, a=0 28%
]

F = cv2
CONFIGS = {
    # nome: parametri di imencode. "attuale" e' quello di refine.save_cutout.
    "attuale (L6)": [F.IMWRITE_PNG_COMPRESSION, 6],
    "L1": [F.IMWRITE_PNG_COMPRESSION, 1],
    "L3": [F.IMWRITE_PNG_COMPRESSION, 3],
    "L9": [F.IMWRITE_PNG_COMPRESSION, 9],
    "L1 sub": [F.IMWRITE_PNG_COMPRESSION, 1, F.IMWRITE_PNG_FILTER, F.IMWRITE_PNG_FILTER_SUB],
    "L1 up": [F.IMWRITE_PNG_COMPRESSION, 1, F.IMWRITE_PNG_FILTER, F.IMWRITE_PNG_FILTER_UP],
    "L1 paeth": [F.IMWRITE_PNG_COMPRESSION, 1, F.IMWRITE_PNG_FILTER, F.IMWRITE_PNG_FILTER_PAETH],
    "L3 paeth": [F.IMWRITE_PNG_COMPRESSION, 3, F.IMWRITE_PNG_FILTER, F.IMWRITE_PNG_FILTER_PAETH],
    "L1 rle": [F.IMWRITE_PNG_COMPRESSION, 1, F.IMWRITE_PNG_STRATEGY, F.IMWRITE_PNG_STRATEGY_RLE],
    "L0": [F.IMWRITE_PNG_COMPRESSION, 0],
}


def zero_mask(alpha: np.ndarray, band: int) -> np.ndarray:
    """Pixel da azzerare: trasparenti e a piu' di `band` px dal pixel visibile piu' vicino."""
    transparent = alpha == 0
    if band == 0:
        return transparent
    # distanceTransform misura la distanza dal pixel nullo piu' vicino: i nulli sono
    # il soggetto (alpha > 0), quindi da' la distanza dal soggetto.
    dist = cv2.distanceTransform(transparent.view(np.uint8), cv2.DIST_L2, 3)
    return dist > band


def encode(arr: np.ndarray, params: list[int], zero: bool | int) -> tuple[float, bytes, np.ndarray]:
    """`zero`: False non azzera, 0 (o True) azzera ogni trasparente, N oltre N px."""
    t = time.perf_counter()
    if zero is not False:
        arr = arr.copy()
        arr[zero_mask(arr[..., 3], int(zero)), :3] = 0
    ok, buf = cv2.imencode(".png", arr, params)
    dt = time.perf_counter() - t
    if not ok:
        raise RuntimeError(f"imencode fallito con {params}")
    return dt, buf.tobytes(), arr


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--all", action="store_true")
    ap.add_argument("--configs", nargs="*", help="sottoinsieme di CONFIGS per nome")
    ap.add_argument("--band", nargs="*", type=int,
                    help="azzera solo oltre N px dal soggetto; scrive png_compress_band.json")
    args = ap.parse_args()

    names = sorted(p.stem for p in SRC.glob("px_*.png")) if args.all else SUBSET
    configs = {k: v for k, v in CONFIGS.items() if not args.configs or k in args.configs}

    modes: list[bool | int] = [False, True] if args.band is None else [False, 0, *args.band]
    out = OUT if args.band is None else OUT.with_name("png_compress_band.json")
    report = {
        "date": datetime.now().isoformat(timespec="seconds"),
        "host": platform.node(),
        "cpu": platform.processor(),
        "opencv": cv2.__version__,
        "records": [],
    }
    for name in names:
        arr = cv2.imread(str(SRC / f"{name}.png"), cv2.IMREAD_UNCHANGED)
        assert arr is not None and arr.dtype == np.uint16 and arr.shape[2] == 4, name
        mp = arr.shape[0] * arr.shape[1] / 1e6
        transparent = float((arr[..., 3] == 0).mean())
        for cname, params in configs.items():
            for zero in modes:
                dt, data, ref = encode(arr, params, zero)
                back = cv2.imdecode(np.frombuffer(data, np.uint8), cv2.IMREAD_UNCHANGED)
                ok = back is not None and back.dtype == np.uint16 and np.array_equal(back, ref)
                rec = {
                    "photo": name, "mp": round(mp, 2), "transparent": round(transparent, 3),
                    "config": cname, "zero": zero, "seconds": round(dt, 3),
                    "mb": round(len(data) / 1e6, 2), "ok": bool(ok),
                }
                report["records"].append(rec)
                print(f"{name:32s} {cname:13s} zero={zero!s:5s} {dt:7.2f} s {len(data)/1e6:7.1f} MB"
                      f"{'' if ok else '  NON IDENTICO'}", flush=True)
                out.write_text(json.dumps(report, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
