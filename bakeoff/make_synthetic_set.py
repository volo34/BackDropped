"""Genera foto sintetiche difficili, per collaudare run_bakeoff.py e report.py.

NON sostituisce il test set vero. Servono a verificare che la catena
run_bakeoff -> report funzioni end-to-end prima di investire tempo su foto reali,
e a dare al report qualcosa da mostrare. Un modello di segmentazione addestrato su
foto naturali si comportera' in modo strano su queste immagini: e' atteso e non
significa che il modello sia rotto.

    python make_synthetic_set.py --out input_synth
    python run_bakeoff.py --input input_synth --out out_synth --models birefnet_lite
    python report.py out_synth
"""

from __future__ import annotations

import argparse
from pathlib import Path

import cv2
import numpy as np


def _gradient_bg(h: int, w: int, top: tuple, bottom: tuple) -> np.ndarray:
    t = np.linspace(0.0, 1.0, h, dtype=np.float32)[:, None, None]
    return (np.array(top, np.float32) * (1 - t) + np.array(bottom, np.float32) * t) * np.ones(
        (h, w, 1), np.float32
    )


def _blend(bg: np.ndarray, fg_color: tuple, alpha: np.ndarray) -> np.ndarray:
    fg = np.ones_like(bg) * np.array(fg_color, np.float32)
    a = alpha[..., None]
    return bg * (1 - a) + fg * a


def hair_backlit(h: int, w: int, rng: np.random.Generator) -> np.ndarray:
    """Ciuffi sottili semitrasparenti su fondo luminoso: il caso piu' difficile."""
    bg = _gradient_bg(h, w, (0.98, 0.96, 0.90), (0.80, 0.86, 0.95))
    alpha = np.zeros((h, w), np.float32)

    # Testa
    yy, xx = np.mgrid[0:h, 0:w]
    cy, cx = h * 0.55, w * 0.5
    head = ((xx - cx) / (w * 0.16)) ** 2 + ((yy - cy) / (h * 0.30)) ** 2 <= 1.0
    alpha[head] = 1.0

    # Ciuffi: curve sottili con alpha decrescente verso la punta
    for _ in range(220):
        x0 = cx + rng.normal(0, w * 0.14)
        y0 = cy - h * 0.22 + rng.normal(0, h * 0.06)
        angle = rng.uniform(-2.6, -0.5)
        length = rng.uniform(h * 0.10, h * 0.34)
        curl = rng.uniform(-0.9, 0.9)
        thickness = rng.uniform(0.7, 1.9)
        n = int(length)
        for i in range(n):
            t = i / max(n - 1, 1)
            a = float(np.clip((1.0 - t) ** 0.7, 0.0, 1.0)) * rng.uniform(0.5, 1.0)
            r = t * length
            px = int(x0 + r * np.cos(angle + curl * t))
            py = int(y0 + r * np.sin(angle + curl * t))
            if 0 <= py < h and 0 <= px < w:
                cv2.circle(alpha, (px, py), max(int(thickness), 1), float(a), -1)

    alpha = np.clip(cv2.GaussianBlur(alpha, (0, 0), 0.6), 0, 1)
    alpha[head] = 1.0
    return np.clip(_blend(bg, (0.14, 0.10, 0.08), alpha), 0, 1)


def veil_transparent(h: int, w: int, rng: np.random.Generator) -> np.ndarray:
    """Tulle: alpha ~0.3 su larghe aree. Il caso che i modelli binari sbagliano sempre."""
    bg = _gradient_bg(h, w, (0.25, 0.35, 0.50), (0.10, 0.14, 0.22))
    alpha = np.zeros((h, w), np.float32)
    yy, xx = np.mgrid[0:h, 0:w]
    body = ((xx - w * 0.5) / (w * 0.20)) ** 2 + ((yy - h * 0.60) / (h * 0.34)) ** 2 <= 1.0
    alpha[body] = 1.0
    # Velo: trama regolare a bassa opacita' che si estende oltre il corpo
    veil_region = ((xx - w * 0.5) / (w * 0.36)) ** 2 + ((yy - h * 0.55) / (h * 0.45)) ** 2 <= 1.0
    weave = ((np.sin(xx * 0.9) > 0.2) | (np.sin(yy * 0.9) > 0.2)).astype(np.float32)
    veil = veil_region.astype(np.float32) * (0.22 + 0.14 * weave)
    alpha = np.maximum(alpha, veil)
    alpha[body] = 1.0
    return np.clip(_blend(bg, (0.92, 0.90, 0.88), alpha), 0, 1)


def net_grid(h: int, w: int, rng: np.random.Generator) -> np.ndarray:
    """Rete: struttura sottile regolare che i modelli tendono a riempire."""
    bg = _gradient_bg(h, w, (0.70, 0.80, 0.55), (0.35, 0.50, 0.28))
    alpha = np.zeros((h, w), np.float32)
    spacing = max(h // 26, 6)
    for y in range(0, h, spacing):
        cv2.line(alpha, (0, y), (w, y + int(w * 0.10)), 1.0, 2)
    for x in range(0, w, spacing):
        cv2.line(alpha, (x, 0), (x - int(h * 0.10), h), 1.0, 2)
    # Un palo pieno, cosi' esiste anche una regione FG certa
    cv2.rectangle(alpha, (int(w * 0.46), int(h * 0.15)), (int(w * 0.54), h), 1.0, -1)
    alpha = np.clip(cv2.GaussianBlur(alpha, (0, 0), 0.5), 0, 1)
    return np.clip(_blend(bg, (0.20, 0.20, 0.22), alpha), 0, 1)


def dark_on_dark(h: int, w: int, rng: np.random.Generator) -> np.ndarray:
    """Soggetto scuro su fondo scuro: poco contrasto per la fg-estimation."""
    bg = _gradient_bg(h, w, (0.13, 0.12, 0.15), (0.06, 0.06, 0.08))
    bg += rng.normal(0, 0.012, bg.shape).astype(np.float32)
    alpha = np.zeros((h, w), np.float32)
    yy, xx = np.mgrid[0:h, 0:w]
    body = ((xx - w * 0.5) / (w * 0.17)) ** 2 + ((yy - h * 0.58) / (h * 0.32)) ** 2 <= 1.0
    alpha[body] = 1.0
    for _ in range(120):
        x0 = w * 0.5 + rng.normal(0, w * 0.12)
        y0 = h * 0.30 + rng.normal(0, h * 0.05)
        for i in range(int(h * 0.16)):
            t = i / (h * 0.16)
            px, py = int(x0 + rng.normal(0, 1.2)), int(y0 - i)
            if 0 <= py < h and 0 <= px < w:
                alpha[py, px] = max(alpha[py, px], (1 - t) * 0.85)
    alpha = np.clip(cv2.GaussianBlur(alpha, (0, 0), 0.7), 0, 1)
    alpha[body] = 1.0
    return np.clip(_blend(bg, (0.17, 0.15, 0.14), alpha), 0, 1)


def two_subjects(h: int, w: int, rng: np.random.Generator) -> np.ndarray:
    """Due soggetti sovrapposti: motiva la schermata di selezione."""
    bg = _gradient_bg(h, w, (0.85, 0.88, 0.92), (0.55, 0.62, 0.70))
    yy, xx = np.mgrid[0:h, 0:w]
    a1 = np.zeros((h, w), np.float32)
    a2 = np.zeros((h, w), np.float32)
    s1 = ((xx - w * 0.38) / (w * 0.15)) ** 2 + ((yy - h * 0.60) / (h * 0.30)) ** 2 <= 1.0
    s2 = ((xx - w * 0.60) / (w * 0.14)) ** 2 + ((yy - h * 0.64) / (h * 0.27)) ** 2 <= 1.0
    a1[s1] = 1.0
    a2[s2] = 1.0
    out = _blend(bg, (0.20, 0.28, 0.45), np.clip(cv2.GaussianBlur(a1, (0, 0), 0.8), 0, 1))
    out = _blend(out, (0.50, 0.22, 0.20), np.clip(cv2.GaussianBlur(a2, (0, 0), 0.8), 0, 1))
    return np.clip(out, 0, 1)


def motion_blur(h: int, w: int, rng: np.random.Generator) -> np.ndarray:
    """Bordo che non esiste come discontinuita' netta."""
    base = two_subjects(h, w, rng)
    kernel = np.zeros((1, 41), np.float32)
    kernel[0, :] = 1.0 / 41
    return np.clip(cv2.filter2D(base, -1, kernel), 0, 1)


SCENES = {
    "01_capelli_controluce": hair_backlit,
    "02_velo_trasparente": veil_transparent,
    "03_rete": net_grid,
    "04_scuro_su_scuro": dark_on_dark,
    "05_due_soggetti": two_subjects,
    "06_motion_blur": motion_blur,
}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", type=Path, default=Path("input_synth"))
    ap.add_argument("--height", type=int, default=1400)
    ap.add_argument("--width", type=int, default=2100)
    ap.add_argument("--seed", type=int, default=7)
    args = ap.parse_args()

    args.out.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(args.seed)

    for name, fn in SCENES.items():
        img = fn(args.height, args.width, rng)
        path = args.out / f"{name}.png"
        bgr = cv2.cvtColor((np.clip(img, 0, 1) * 255 + 0.5).astype(np.uint8), cv2.COLOR_RGB2BGR)
        cv2.imwrite(str(path), bgr)
        print(f"  {path}  {args.width}x{args.height}")

    print(f"\n{len(SCENES)} scene sintetiche in {args.out.resolve()}")
    print("Sono per collaudare la catena, NON per giudicare i modelli:")
    print("un modello addestrato su foto naturali si comportera' in modo strano qui.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
