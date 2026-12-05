"""Metriche standard del matting, per quando esiste un alpha ground-truth.

Sono le quattro usate in letteratura (Rhemann et al. 2009) piu' due di comodo.
Servono a rendere la classifica dei modelli verificabile invece che opinabile —
ma non sostituiscono i crop 1:1 del report: un modello puo' vincere sul SAD medio
e perdere esattamente sulle foto che ti interessano.

Convenzione: tutte le metriche sono "piu' basso e' meglio", tranne `iou`.
"""

from __future__ import annotations

import cv2
import numpy as np


def _as_float(alpha: np.ndarray) -> np.ndarray:
    a = alpha.astype(np.float32)
    if a.max() > 1.5:  # arrivava da uint8
        a = a / 255.0
    return np.clip(a, 0.0, 1.0)


def sad(pred: np.ndarray, gt: np.ndarray) -> float:
    """Sum of Absolute Differences, in migliaia di unita' alpha (convenzione della
    letteratura: si divide per 1000 per avere numeri leggibili)."""
    return float(np.abs(_as_float(pred) - _as_float(gt)).sum() / 1000.0)


def mse(pred: np.ndarray, gt: np.ndarray) -> float:
    """MSE x1000, mediato sui pixel."""
    return float(((_as_float(pred) - _as_float(gt)) ** 2).mean() * 1000.0)


def mae(pred: np.ndarray, gt: np.ndarray) -> float:
    return float(np.abs(_as_float(pred) - _as_float(gt)).mean())


def gradient_error(pred: np.ndarray, gt: np.ndarray, sigma: float = 1.4) -> float:
    """Errore di gradiente: penalizza i bordi sfocati o sovra-nitidi.

    E' la metrica che distingue un alpha "giusto in media ma mollicio" da uno che
    ricostruisce davvero il bordo — cioe' esattamente la differenza fra l'upscale
    bicubico e il raffinamento sulla banda.
    """
    p = _as_float(pred)
    g = _as_float(gt)
    pg = cv2.GaussianBlur(p, (0, 0), sigma)
    gg = cv2.GaussianBlur(g, (0, 0), sigma)
    px = cv2.Sobel(pg, cv2.CV_32F, 1, 0, ksize=3)
    py = cv2.Sobel(pg, cv2.CV_32F, 0, 1, ksize=3)
    gx = cv2.Sobel(gg, cv2.CV_32F, 1, 0, ksize=3)
    gy = cv2.Sobel(gg, cv2.CV_32F, 0, 1, ksize=3)
    pm = np.sqrt(px**2 + py**2)
    gm = np.sqrt(gx**2 + gy**2)
    return float(((pm - gm) ** 2).sum() / 1000.0)


def connectivity_error(pred: np.ndarray, gt: np.ndarray, step: float = 0.1) -> float:
    """Errore di connettivita': penalizza i frammenti staccati dal soggetto.

    E' la metrica che becca il difetto piu' fastidioso in pratica: macchioline di
    soggetto sparse nello sfondo, o buchi nel soggetto. Un SAD basso puo'
    convivere con un alpha pieno di coriandoli.
    """
    p = _as_float(pred)
    g = _as_float(gt)

    # Soglia a cui ogni pixel entra a far parte della componente connessa piu'
    # grande, salendo da 0 a 1.
    thresholds = np.arange(0.0, 1.0 + 1e-9, step, dtype=np.float32)
    h, w = p.shape
    lambda_map = np.zeros((h, w), dtype=np.float32)

    for t in thresholds:
        both = ((p >= t) & (g >= t)).astype(np.uint8)
        if not both.any():
            break
        n, labels, stats, _ = cv2.connectedComponentsWithStats(both, connectivity=4)
        if n <= 1:
            continue
        # stats[0] e' il background: la componente piu' grande fra le altre.
        largest = 1 + int(np.argmax(stats[1:, cv2.CC_STAT_AREA]))
        lambda_map[labels == largest] = t

    # Distanza dalla soglia di connessione: pixel connesso -> 0, isolato -> alto.
    dp = np.clip(p - lambda_map, 0.0, 1.0)
    dg = np.clip(g - lambda_map, 0.0, 1.0)
    phi_p = 1.0 - dp * (dp >= 0.15)
    phi_g = 1.0 - dg * (dg >= 0.15)
    return float(np.abs(phi_p - phi_g).sum() / 1000.0)


def iou(pred: np.ndarray, gt: np.ndarray, threshold: float = 0.5) -> float:
    """IoU binario. Utile sui GT binari, dove le metriche di matting perdono senso."""
    p = _as_float(pred) >= threshold
    g = _as_float(gt) >= threshold
    union = float((p | g).sum())
    return float((p & g).sum() / union) if union > 0 else 1.0


def band_mae(pred: np.ndarray, gt: np.ndarray, band_px: int = 12) -> float:
    """MAE calcolato SOLO nella fascia di bordo del ground-truth.

    Il MAE globale e' dominato dalle grandi aree piatte, dove tutti i modelli
    sono perfetti: su una foto con un soggetto compatto puoi avere MAE ottimo e
    bordi disastrosi. Questa metrica guarda dove si decide la qualita'.
    """
    g = _as_float(gt)
    solid = (g >= 0.95).astype(np.uint8)
    kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * band_px + 1, 2 * band_px + 1))
    band = (cv2.dilate(solid, kernel) > 0) & (cv2.erode(solid, kernel) == 0)
    band |= (g > 0.05) & (g < 0.95)
    if not band.any():
        return 0.0
    return float(np.abs(_as_float(pred)[band] - g[band]).mean())


def compute_all(pred: np.ndarray, gt: np.ndarray) -> dict[str, float]:
    """Tutte le metriche. `pred` e `gt` devono avere la stessa forma."""
    if pred.shape != gt.shape:
        gt = cv2.resize(gt, (pred.shape[1], pred.shape[0]), interpolation=cv2.INTER_LINEAR)
    return {
        "sad": round(sad(pred, gt), 3),
        "mse": round(mse(pred, gt), 4),
        "mae": round(mae(pred, gt), 5),
        "band_mae": round(band_mae(pred, gt), 5),
        "grad": round(gradient_error(pred, gt), 3),
        "conn": round(connectivity_error(pred, gt), 3),
        "iou": round(iou(pred, gt), 4),
    }


# Come si legge ciascuna metrica nel report: (etichetta, piu'-basso-e'-meglio)
METRIC_META = {
    "band_mae": ("MAE sul bordo", True),
    "sad": ("SAD /1000", True),
    "grad": ("Grad /1000", True),
    "conn": ("Conn /1000", True),
    "mse": ("MSE x1000", True),
    "mae": ("MAE globale", True),
    "iou": ("IoU", False),
}
