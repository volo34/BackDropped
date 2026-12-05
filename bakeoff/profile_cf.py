"""Profila dove finisce davvero il tempo del closed-form matting.

Motivo per cui esiste: avevo diagnosticato che `estimate_alpha_cf` costruisse il
sistema su tutti i pixel della finestra invece che sui soli incerti. Leggendo il
sorgente di pymatting quella diagnosi si e' rivelata FALSA -- la riduzione
    L_U = L[is_unknown, :][:, is_unknown]
c'e' gia', e `cf_laplacian` accetta `is_known` proprio per limitare il lavoro.

Quindi il costo sta altrove, e va misurato stadio per stadio invece che supposto.
Le ipotesi da distinguere:
  A) il MIO tiling, che moltiplica un costo per finestra per decine di tile
  B) estrazione delle sottomatrici L_U e R (fancy indexing su sparse: costoso)
  C) costruzione del precondizionatore ichol
  D) iterazioni del gradiente coniugato

Previsione falsificabile letta nel sorgente di `cf_laplacian`: il wrapper alloca
25 int64 + 25 float64 per pixel della finestra (400 byte/px) e `L.nnz == 25*n`
SEMPRE, qualunque sia la frazione di incerti; il primo ciclo di `_cf_laplacian`
gira su tutti i pixel senza guardare `is_known`, che salta soltanto il ciclo
interno della covarianza. Se e' vero il costo per finestra scala con l'AREA della
finestra e non con il numero di incerti. Questo script lo misura.

    python profile_cf.py --image input_bigres\\<foto>.png --model birefnet_matting
    python profile_cf.py --image ... --probe    # area vs numero di incerti
    python profile_cf.py --image ... --geometry # solo geometria del tiling
"""

from __future__ import annotations

import argparse
import json
import os
import threading
import time
from pathlib import Path

import cv2
import numpy as np

from removebg import refine
from removebg import registry

try:
    import psutil

    _PROC = psutil.Process()
except Exception:  # pragma: no cover
    psutil = None
    _PROC = None


# ---------------------------------------------------------------- memoria


class PeakRSS:
    """Campiona l'RSS in un thread e tiene il massimo.

    Serve perche' `cf_laplacian` e `ichol` allocano E liberano DENTRO la chiamata:
    leggere l'RSS prima e dopo non vede il picco, vede solo il residuo. Il ciclo
    numba e' `nogil=True`, quindi il campionatore gira davvero durante la
    fattorizzazione. Limite noto: nel codice C di scipy che non rilascia il GIL il
    campionamento si ferma, quindi il picco riportato e' un LIMITE INFERIORE.
    """

    def __init__(self, interval: float = 0.005):
        self.interval = interval
        self._peak = 0.0
        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None

    def _run(self) -> None:
        while not self._stop.wait(self.interval):
            try:
                rss = _PROC.memory_info().rss
            except Exception:
                return
            with self._lock:
                if rss > self._peak:
                    self._peak = rss

    def start(self) -> "PeakRSS":
        if _PROC is None:
            return self
        self._peak = float(_PROC.memory_info().rss)
        self._thread = threading.Thread(target=self._run, daemon=True)
        self._thread.start()
        return self

    def stop(self) -> None:
        self._stop.set()
        if self._thread is not None:
            self._thread.join(timeout=2.0)

    def reset(self) -> None:
        with self._lock:
            self._peak = float(_PROC.memory_info().rss) if _PROC is not None else 0.0

    @property
    def peak_gb(self) -> float:
        with self._lock:
            return self._peak / 2**30


def rss_gb() -> float:
    return _PROC.memory_info().rss / 2**30 if _PROC is not None else float("nan")


def timed(label: str, fn, sampler: PeakRSS | None = None):
    if sampler is not None:
        sampler.reset()
    t = time.perf_counter()
    result = fn()
    elapsed = time.perf_counter() - t
    peak = sampler.peak_gb if sampler is not None else float("nan")
    print(f"    {label:<32} {elapsed:>8.3f}s   picco RSS {peak:>6.2f} GB")
    return result, elapsed, peak


# ---------------------------------------------------------------- ambiente


def print_env() -> dict:
    import numba
    import scipy

    names = [
        "OMP_NUM_THREADS",
        "MKL_NUM_THREADS",
        "NUMBA_NUM_THREADS",
        "OPENBLAS_NUM_THREADS",
        "NUMEXPR_NUM_THREADS",
    ]
    env = {v: os.environ.get(v) for v in names}
    print("--- thread (lasciati ai DEFAULT: rappresentano la pipeline reale) ---")
    for v in names:
        print(f"  {v} = {env[v] if env[v] is not None else '<non impostata>'}")
    info = {
        "env": env,
        "numba_num_threads": int(numba.get_num_threads()),
        "cv2_num_threads": int(cv2.getNumThreads()),
        "numba": numba.__version__,
        "scipy": scipy.__version__,
        "numpy": np.__version__,
    }
    print(f"  numba.get_num_threads() = {info['numba_num_threads']}")
    print(f"  cv2.getNumThreads()     = {info['cv2_num_threads']}")
    if psutil is not None:
        load = psutil.cpu_percent(interval=1.0)
        info["cpu_percent_before"] = load
        info["cpu_count_logical"] = psutil.cpu_count()
        print(
            f"  carico CPU (1 s prima di iniziare) = {load:.0f}% su "
            f"{psutil.cpu_count()} thread logici  <-- CONTESA: un secondo agente "
            f"gira in parallelo"
        )
    return info


# ---------------------------------------------------------------- geometria


def enumerate_tiles(
    image_shape: tuple[int, int],
    unknown: np.ndarray,
    trimap: np.ndarray,
    by0: int,
    by1: int,
    bx0: int,
    bx1: int,
) -> list[dict]:
    """Ricalca ESATTAMENTE il doppio ciclo di `refine._refine_band_closed_form`.

    Se questa enumerazione divergesse da quella di refine.py tutto il resto
    misurerebbe una geometria immaginaria, quindi e' scritta guardando il
    sorgente riga per riga e usa le stesse costanti del modulo.

    Comprese le finestre che refine.py NON risolve: `_cf_on_window` alza
    ValueError se la finestra non ha ne' FG ne' BG certo (sistema indeterminato)
    e il chiamante la salta tenendo l'alpha di partenza. Quei tile hanno pixel
    incerti, quindi entrano nel conteggio, ma costano ZERO. Contarli come se
    fossero risolti gonfia qualunque stima `tempo_tile x n_tiles`.
    """
    tiles: list[dict] = []
    for ty in range(by0, by1, refine.CF_TILE):
        for tx in range(bx0, bx1, refine.CF_TILE):
            iy1 = min(ty + refine.CF_TILE, by1)
            ix1 = min(tx + refine.CF_TILE, bx1)
            if not np.any(unknown[ty:iy1, tx:ix1]):
                continue
            cy0 = max(ty - refine.CF_TILE_CONTEXT, 0)
            cx0 = max(tx - refine.CF_TILE_CONTEXT, 0)
            cy1 = min(iy1 + refine.CF_TILE_CONTEXT, image_shape[0])
            cx1 = min(ix1 + refine.CF_TILE_CONTEXT, image_shape[1])
            win_tm = trimap[cy0:cy1, cx0:cx1]
            has_fg = bool(np.any(win_tm == refine.TRIMAP_FG))
            has_bg = bool(np.any(win_tm == refine.TRIMAP_BG))
            tiles.append(
                {
                    "ty": ty,
                    "tx": tx,
                    "iy1": iy1,
                    "ix1": ix1,
                    "cy0": cy0,
                    "cy1": cy1,
                    "cx0": cx0,
                    "cx1": cx1,
                    "window_px": (cy1 - cy0) * (cx1 - cx0),
                    "inner_px": (iy1 - ty) * (ix1 - tx),
                    "n_unknown_inner": int(unknown[ty:iy1, tx:ix1].sum()),
                    "n_unknown_window": int(unknown[cy0:cy1, cx0:cx1].sum()),
                    "has_fg": has_fg,
                    "has_bg": has_bg,
                    "solvable": has_fg and has_bg,
                }
            )
    return tiles


# ---------------------------------------------------------------- una finestra


def ichol_measured(A, sampler: PeakRSS | None):
    """`ichol` come lo chiama refine.py, ma dicendo QUALE shift e' stato accettato.

    ichol rifa' la fattorizzazione da zero a ogni shift che fallisce, quindi
    provare gli shift uno per uno costa esattamente quanto la chiamata unica con
    la lista intera: non e' lavoro aggiunto, e' la stessa spesa resa visibile.
    """
    from pymatting import ichol

    if sampler is not None:
        sampler.reset()
    attempts: list[dict] = []
    M = None
    used = None
    t0 = time.perf_counter()
    for shift in refine._ICHOL_SHIFTS:
        ta = time.perf_counter()
        try:
            M = ichol(A, shifts=[shift])
        except Exception as exc:
            attempts.append(
                {
                    "shift": shift,
                    "s": time.perf_counter() - ta,
                    "esito": type(exc).__name__,
                }
            )
            continue
        attempts.append({"shift": shift, "s": time.perf_counter() - ta, "esito": "ok"})
        used = shift
        break
    elapsed = time.perf_counter() - t0
    peak = sampler.peak_gb if sampler is not None else float("nan")
    print(f"    {'ichol(L_U)':<32} {elapsed:>8.3f}s   picco RSS {peak:>6.2f} GB")
    for a in attempts:
        print(f"        shift {a['shift']:<8g} {a['s']:>7.3f}s  {a['esito']}")
    return M, elapsed, peak, used, attempts


def profile_window(
    image: np.ndarray,
    trimap: np.ndarray,
    label: str,
    sampler: PeakRSS | None = None,
) -> dict:
    """Ripete a mano i passi di estimate_alpha_cf, cronometrandoli uno per uno."""
    from pymatting import cf_laplacian, cg
    from pymatting.util.util import trimap_split

    print(f"  --- {label} ---")
    h, w = trimap.shape
    n = h * w

    # Stessa guardia di `refine._cf_on_window`: senza FG e BG certi il sistema e'
    # indeterminato, pymatting alza ValueError e refine.py salta la finestra. Va
    # riprodotta qui, altrimenti il profiler muore dove la pipeline vera prosegue.
    if not (np.any(trimap == refine.TRIMAP_FG) and np.any(trimap == refine.TRIMAP_BG)):
        print("    SALTATA: nessun vincolo FG/BG certo. refine.py salta questa "
              "finestra e tiene l'alpha di partenza: costo reale ZERO.")
        return {"label": label, "w": w, "h": h, "n": n, "skipped_no_constraints": True,
                "total_s": 0.0, "stages": {}, "peaks_gb": {}}

    predicted_gb = 400.0 * n / 2**30
    print(
        f"    finestra {w}x{h} = {n / 1e6:.3f} Mpx | allocazione prevista da "
        f"cf_laplacian: 400 B/px = {predicted_gb:.2f} GB"
    )

    stages: dict[str, float] = {}
    peaks: dict[str, float] = {}

    # `prep` non e' contorno: e' quello che fa `_cf_on_window` prima di chiamare
    # pymatting (clip, promozione a float64 di 3 canali, copia contigua) piu' il
    # sanity check di pymatting. Senza cronometrarlo la somma degli stadi non
    # tornava con il tempo reale e mancava un pezzo senza nome.
    from pymatting.util.util import sanity_check_image

    def prep():
        img = np.ascontiguousarray(np.clip(image, 0.0, 1.0).astype(np.float64))
        tm = np.ascontiguousarray(trimap.astype(np.float64) / 255.0)
        sanity_check_image(img)
        _ = np.any(tm >= 1.0) and np.any(tm <= 0.0)
        return img, tm

    (img64, trimap64), t, p = timed("prep (clip+float64+sanity)", prep, sampler)
    stages["prep"], peaks["prep"] = t, p

    split, t, p = timed("trimap_split", lambda: trimap_split(trimap64), sampler)
    stages["split"], peaks["split"] = t, p
    is_fg, is_bg, is_known, is_unknown = split
    n_unknown = int(is_unknown.sum())
    print(f"    incerti {n_unknown} su {n} ({n_unknown / n * 100:.2f}% della finestra)")

    L, t, p = timed(
        "cf_laplacian(is_known=...)", lambda: cf_laplacian(img64, is_known=is_known), sampler
    )
    stages["laplacian"], peaks["laplacian"] = t, p
    nnz_ratio = L.nnz / (25.0 * n)
    print(
        f"    L: {L.shape[0]}x{L.shape[1]}, nnz={L.nnz} ({L.nnz / 1e6:.2f}M), "
        f"nnz/(25n) = {nnz_ratio:.6f}   [previsione: esattamente 1.0]"
    )

    L_U, t, p = timed(
        "L[is_unknown][:, is_unknown]", lambda: L[is_unknown, :][:, is_unknown], sampler
    )
    stages["submatrix_LU"], peaks["submatrix_LU"] = t, p
    R, t, p = timed("L[is_unknown][:, is_known]", lambda: L[is_unknown, :][:, is_known], sampler)
    stages["submatrix_R"], peaks["submatrix_R"] = t, p
    print(f"    L_U: {L_U.shape[0]}x{L_U.shape[1]}, {L_U.nnz / 1e6:.2f}M nonzeri")

    M, t, p, shift_used, shift_attempts = ichol_measured(L_U, sampler)
    stages["ichol"], peaks["ichol"] = t, p

    m = is_fg[is_known]
    rhs, t, p = timed("-R.dot(m)", lambda: -R.dot(m), sampler)
    stages["rhs"], peaks["rhs"] = t, p

    # Il numero di iterazioni del CG non e' mai stato misurato: cg_kwargs non e'
    # mai stato toccato in refine.py, quindi maxiter=10000 e rtol=1e-7 sono i
    # default di pymatting.
    it = {"n": 0, "last_rel": float("nan")}

    def callback(A, x, b, norm_b, r, norm_r):
        it["n"] += 1
        it["last_rel"] = float(norm_r / norm_b) if norm_b else float("nan")

    _, t, p = timed("cg(L_U, rhs, M)", lambda: cg(L_U, rhs, M=M, callback=callback), sampler)
    stages["cg"], peaks["cg"] = t, p
    print(f"        iterazioni CG = {it['n']}, residuo relativo finale = {it['last_rel']:.2e}")

    total = sum(stages.values())
    print(f"    {'TOTALE STADI':<32} {total:>8.3f}s")
    for k, v in sorted(stages.items(), key=lambda kv: -kv[1]):
        print(f"      {k:<26} {v:>7.3f}s  {v / total * 100:>5.1f}%")

    out = {
        "label": label,
        "w": w,
        "h": h,
        "n": n,
        "n_unknown": n_unknown,
        "unknown_frac": n_unknown / n,
        "predicted_alloc_gb": predicted_gb,
        "nnz": int(L.nnz),
        "nnz_over_25n": nnz_ratio,
        "nnz_LU": int(L_U.nnz),
        "stages": stages,
        "peaks_gb": peaks,
        "peak_gb": max(peaks.values()) if peaks else float("nan"),
        "cg_iters": it["n"],
        "cg_final_rel_residual": it["last_rel"],
        "ichol_shift_used": shift_used,
        "ichol_attempts": shift_attempts,
        "total_s": total,
    }
    del L, L_U, R, M
    return out


# ---------------------------------------------------------------- probe


def probe_area_vs_unknown(image: np.ndarray, side: int, sampler: PeakRSS | None) -> dict:
    """Il test decisivo: separa l'AREA della finestra dal NUMERO di incerti.

    Due esperimenti controllati su `cf_laplacian`, l'unico stadio in cui
    `is_known` entra:
      1. area fissa, frazione di incerti che varia da 0% a 100%
      2. frazione di incerti fissa, area che varia
    Se il tempo e' piatto nell'esperimento 1 e cresce linearmente nel 2, il costo
    e' dell'area. Se e' il contrario, e' degli incerti.
    """
    from pymatting import cf_laplacian

    print("\n=== PROBE: il costo di cf_laplacian dipende dall'area o dagli incerti? ===")
    res: dict = {"fixed_area": [], "fixed_frac": []}

    side = min(side, image.shape[0], image.shape[1])
    img = np.ascontiguousarray(np.clip(image[:side, :side], 0, 1).astype(np.float64))
    n = side * side
    print(f"\n  (1) area FISSA {side}x{side} = {n / 1e6:.3f} Mpx, incerti variabili")
    print(f"      {'incerti':>10}  {'frazione':>8}  {'tempo':>8}  {'nnz/(25n)':>10}")
    for frac in (0.0, 0.001, 0.01, 0.05, 0.25, 1.0):
        is_known = np.ones((side, side), dtype=bool)
        k = int(round(frac * n))
        if k:
            is_known.ravel()[:k] = False
        if sampler is not None:
            sampler.reset()
        t = time.perf_counter()
        L = cf_laplacian(img, is_known=is_known)
        el = time.perf_counter() - t
        row = {
            "n_unknown": k,
            "frac": frac,
            "s": el,
            "nnz_over_25n": L.nnz / (25.0 * n),
            "peak_gb": sampler.peak_gb if sampler is not None else float("nan"),
        }
        res["fixed_area"].append(row)
        print(f"      {k:>10}  {frac:>8.3f}  {el:>7.3f}s  {row['nnz_over_25n']:>10.6f}")
        del L

    print("\n  (2) frazione di incerti FISSA al 5%, area variabile")
    print(f"      {'lato':>6}  {'Mpx':>7}  {'tempo':>8}  {'us/px':>8}")
    for s_ in (208, 416, 624, 832):
        s_ = min(s_, image.shape[0], image.shape[1])
        sub = np.ascontiguousarray(np.clip(image[:s_, :s_], 0, 1).astype(np.float64))
        nn = s_ * s_
        is_known = np.ones((s_, s_), dtype=bool)
        is_known.ravel()[: int(round(0.05 * nn))] = False
        if sampler is not None:
            sampler.reset()
        t = time.perf_counter()
        L = cf_laplacian(sub, is_known=is_known)
        el = time.perf_counter() - t
        row = {
            "side": s_,
            "n": nn,
            "s": el,
            "us_per_px": el / nn * 1e6,
            "peak_gb": sampler.peak_gb if sampler is not None else float("nan"),
        }
        res["fixed_frac"].append(row)
        print(f"      {s_:>6}  {nn / 1e6:>7.3f}  {el:>7.3f}s  {row['us_per_px']:>8.3f}")
        del L
    return res


# ---------------------------------------------------------------- alpha grezzo


def load_alpha(args, image: np.ndarray) -> np.ndarray:
    """Alpha grezzo, con cache. La chiave include --max-pixels.

    Bug corretto: la chiave era `profile_alpha_<img>_<model>.npy` e IGNORAVA
    --max-pixels. Con una scala di risoluzioni avrebbe riusato in silenzio
    l'alpha derivato da un'immagine d'ingresso diversa (il modello vede
    l'immagine ridimensionata, quindi l'alpha NON e' lo stesso). Oltre alla
    chiave c'e' un sidecar JSON con le dimensioni vere, verificato al
    caricamento: la chiave dice cosa credo, il sidecar controlla cosa e'.
    """
    args.cache.parent.mkdir(parents=True, exist_ok=True)
    h, w = image.shape[:2]
    key = args.cache.with_name(
        f"{args.cache.stem}_{args.image.stem}_{args.model}_mp{args.max_pixels}.npy"
    )
    meta_path = key.with_suffix(".json")
    if key.exists():
        ok = True
        if meta_path.exists():
            meta = json.loads(meta_path.read_text())
            if meta.get("image_w") != w or meta.get("image_h") != h:
                print(
                    f"cache SCARTATA ({key.name}): girata su {meta.get('image_w')}x"
                    f"{meta.get('image_h')}, ora serve {w}x{h}"
                )
                ok = False
        else:
            print(f"cache SCARTATA ({key.name}): manca il sidecar con le dimensioni")
            ok = False
        if ok:
            alpha = np.load(key)
            print(f"alpha grezzo da cache: {key.name} (ingresso {w}x{h} verificato)")
            return alpha

    model = registry.load(args.model, device="cpu")
    alpha_coarse, secs = model.predict(image)
    model.unload()
    np.save(key, alpha_coarse)
    meta_path.write_text(
        json.dumps({"image_w": w, "image_h": h, "model": args.model, "secs": secs})
    )
    print(f"alpha grezzo calcolato in {secs:.1f}s, salvato in {key.name}")
    return alpha_coarse


# ---------------------------------------------------------------- main


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--image", type=Path, required=True)
    ap.add_argument("--model", default="birefnet_matting")
    ap.add_argument("--max-pixels", type=int, default=0)
    ap.add_argument("--cache", type=Path, default=Path("cache/profile_alpha.npy"))
    ap.add_argument(
        "--tiles",
        type=int,
        default=3,
        help="quanti tile profilare, equispaziati sulla lista (0 = tutti)",
    )
    ap.add_argument(
        "--max-window-gb",
        type=float,
        default=10.0,
        help="salta la finestra unica se l'allocazione prevista supera questo",
    )
    ap.add_argument("--probe", action="store_true", help="esegue il probe area vs incerti")
    ap.add_argument("--geometry", action="store_true", help="solo geometria, nessuna misura")
    ap.add_argument("--no-endtoend", action="store_true")
    ap.add_argument("--out", type=Path, default=Path("results/cf_profile"))
    args = ap.parse_args()

    t_start = time.perf_counter()
    rec: dict = {
        "image": args.image.stem,
        "model": args.model,
        "max_pixels": args.max_pixels,
        "cf_tile": refine.CF_TILE,
        "cf_tile_context": refine.CF_TILE_CONTEXT,
        "cf_max_unknown": refine.CF_MAX_UNKNOWN,
        "ichol_shifts": refine._ICHOL_SHIFTS,
    }

    if not args.geometry:
        rec["env"] = print_env()

    image, _, _ = refine.load_image(str(args.image))
    native_h, native_w = image.shape[:2]
    if args.max_pixels > 0:
        h, w = image.shape[:2]
        if h * w > args.max_pixels:
            s = (args.max_pixels / (h * w)) ** 0.5
            image = np.clip(
                cv2.resize(image, (int(w * s), int(h * s)), interpolation=cv2.INTER_AREA), 0, 1
            )
    ih, iw = image.shape[:2]
    rec.update(
        {
            "native_px": [native_w, native_h],
            "image_px": [iw, ih],
            "image_mp": iw * ih / 1e6,
        }
    )
    print(f"\nimmagine {iw}x{ih} ({iw * ih / 1e6:.2f} MP), nativa {native_w}x{native_h}")

    alpha_coarse = load_alpha(args, image)

    band_px = refine._adaptive_band_px(alpha_coarse.shape[:2], image.shape[:2])
    trimap_coarse = refine.build_trimap(alpha_coarse, band_px)
    trimap_up = cv2.resize(trimap_coarse, (iw, ih), interpolation=cv2.INTER_NEAREST)
    unknown = trimap_up == refine.TRIMAP_UNKNOWN
    n_unknown = int(unknown.sum())
    band_fraction = float(unknown.mean())
    rec.update(
        {
            "alpha_px": list(alpha_coarse.shape[:2][::-1]),
            "band_px": band_px,
            "band_fraction": band_fraction,
            "n_unknown": n_unknown,
        }
    )
    print(
        f"band_px={band_px}, banda {band_fraction * 100:.3f}% ({n_unknown} pixel "
        f"incerti = {n_unknown / 1e6:.3f} Mpx)"
    )

    ys, xs = np.where(unknown)
    pad = 8
    by0, by1 = max(int(ys.min()) - pad, 0), min(int(ys.max()) + pad + 1, ih)
    bx0, bx1 = max(int(xs.min()) - pad, 0), min(int(xs.max()) + pad + 1, iw)
    print(f"bounding box della banda: {bx1 - bx0}x{by1 - by0}")
    rec["bbox"] = [bx0, by0, bx1, by1]

    tiling_active = n_unknown > refine.CF_MAX_UNKNOWN
    all_tiles = enumerate_tiles((ih, iw), unknown, trimap_up, by0, by1, bx0, bx1)
    tiles = [t for t in all_tiles if t["solvable"]]
    n_skipped = len(all_tiles) - len(tiles)
    total_window_px = sum(t["window_px"] for t in tiles)
    total_window_px_all = sum(t["window_px"] for t in all_tiles)
    rec.update(
        {
            "tiling_active": tiling_active,
            "n_tiles": len(tiles),
            "n_tiles_enumerated": len(all_tiles),
            "n_tiles_skipped_no_constraints": n_skipped,
            "total_window_px": total_window_px,
            "total_window_px_enumerated": total_window_px_all,
            "bbox_px": (by1 - by0) * (bx1 - bx0),
            "tiles": all_tiles,
        }
    )
    print("\n=== GEOMETRIA DEL TILING ===")
    print(f"  tiling {'ATTIVO' if tiling_active else 'NON attivo'} "
          f"(incerti {n_unknown} vs soglia {refine.CF_MAX_UNKNOWN})")
    print(f"  tile con pixel incerti      : {len(all_tiles)}")
    print(f"  di cui SALTATI da refine.py : {n_skipped} (senza FG o BG certo nella "
          f"finestra: costo zero)")
    print(f"  tile effettivamente risolti : {len(tiles)}")
    print(f"  area totale finestre risolte: {total_window_px / 1e6:.3f} Mpx "
          f"(enumerate: {total_window_px_all / 1e6:.3f} Mpx)")
    print(f"  area del bounding box       : {(by1 - by0) * (bx1 - bx0) / 1e6:.3f} Mpx")
    print(f"  ridondanza (finestre/bbox)  : "
          f"{total_window_px / max((by1 - by0) * (bx1 - bx0), 1):.3f}x")
    print(f"  area finestre / Mpx incerti : "
          f"{total_window_px / max(n_unknown, 1):.2f} px di finestra per pixel incerto")
    if tiles:
        wp = np.array([t["window_px"] for t in tiles])
        up = np.array([t["n_unknown_inner"] for t in tiles])
        print(f"  finestra: min {wp.min()} / mediana {int(np.median(wp))} / max {wp.max()} px")
        print(f"  incerti per tile: min {up.min()} / mediana {int(np.median(up))} / max {up.max()}")

    if args.geometry:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        p = args.out.with_name(f"{args.out.stem}_{args.image.stem}_{args.model}_mp{args.max_pixels}.json")
        rec.pop("tiles", None)  # non serve il dettaglio in modalita' geometria
        p.write_text(json.dumps(rec, indent=1))
        print(f"\ngeometria scritta in {p}")
        return 0

    sampler = PeakRSS().start()
    rec["rss_gb_after_load"] = rss_gb()
    print(f"\nRSS dopo il caricamento di immagine e alpha: {rss_gb():.2f} GB")

    # ------------------------------------------------ tile
    if not tiles:
        print("nessun tile con pixel incerti: niente da misurare")
        sampler.stop()
        return 1

    if args.tiles <= 0:
        idx = list(range(len(tiles)))
    else:
        k = min(args.tiles, len(tiles))
        idx = sorted({int(round(i * (len(tiles) - 1) / max(k - 1, 1))) for i in range(k)})

    def window_of(t: dict):
        return (
            image[t["cy0"] : t["cy1"], t["cx0"] : t["cx1"]],
            trimap_up[t["cy0"] : t["cy1"], t["cx0"] : t["cx1"]],
        )

    # numba compila alla prima chiamata. `cache=True` scrive la compilazione su
    # disco, ma il processo va comunque scaldato (caricamento del modulo cached,
    # allocatori, page-in). Percio' la PRIMA finestra si misura DUE volte: se la
    # prima passata e' molto piu' lenta della seconda, contiene la compilazione e
    # va scartata. Senza questo controllo la prima misura sarebbe una verifica
    # che non verifica niente.
    print("\n=== CONTROLLO JIT: la stessa finestra misurata due volte ===")
    t0 = tiles[idx[0]]
    w0, tm0 = window_of(t0)
    warm1 = profile_window(w0, tm0, f"tile #{idx[0]} passata 1 (fredda)", sampler)
    warm2 = profile_window(w0, tm0, f"tile #{idx[0]} passata 2 (calda)", sampler)
    jit_ratio = warm1["total_s"] / max(warm2["total_s"], 1e-9)
    print(f"\n  passata 1 / passata 2 = {jit_ratio:.3f}x")
    for k_ in warm2["stages"]:
        r = warm1["stages"][k_] / max(warm2["stages"][k_], 1e-9)
        print(f"    {k_:<26} {warm1['stages'][k_]:>7.3f}s -> {warm2['stages'][k_]:>7.3f}s  {r:>6.2f}x")
    if jit_ratio > 1.25:
        print("  => la passata 1 contiene compilazione/page-in: SCARTATA")
    else:
        print("  => nessuna compilazione significativa nella passata 1 (cache=True su disco)")
    rec["jit_check"] = {"cold": warm1, "warm": warm2, "ratio": jit_ratio}

    measured = [warm2]
    for i in idx[1:]:
        wi, tmi = window_of(tiles[i])
        measured.append(profile_window(wi, tmi, f"tile #{i}", sampler))
    rec["tiles_measured"] = measured
    rec["tiles_measured_idx"] = idx

    # ------------------------------------------------ stima
    mean_total = float(np.mean([m["total_s"] for m in measured]))
    mean_window_px = float(np.mean([m["n"] for m in measured]))
    est_naive = mean_total * len(tiles)
    # Stima migliore: il tempo per pixel di finestra misurato, applicato all'area
    # totale delle finestre. Se il costo e' dell'area questa e' la stima giusta.
    s_per_window_px = mean_total / mean_window_px
    est_by_area = s_per_window_px * total_window_px
    rec.update(
        {
            "est_mean_tile_s": mean_total,
            "est_naive_s": est_naive,
            "est_by_area_s": est_by_area,
            "s_per_window_mpx": s_per_window_px * 1e6,
        }
    )
    print("\n=== STIMA per il tiling completo ===")
    print(f"  media per tile misurato   : {mean_total:.3f}s su {len(idx)} tile "
          f"(area media {mean_window_px / 1e6:.3f} Mpx)")
    print(f"  stima tempo_tile x n_tiles: {est_naive:.2f}s   ({len(tiles)} tile)")
    print(f"  stima per area di finestra: {est_by_area:.2f}s   "
          f"({s_per_window_px * 1e6:.3f}s per Mpx di finestra)")

    # ------------------------------------------------ finestra unica
    bbox_n = (by1 - by0) * (bx1 - bx0)
    pred_gb = 400.0 * bbox_n / 2**30
    print("\n=== FINESTRA UNICA sul bounding box della banda ===")
    print(f"  {bx1 - bx0}x{by1 - by0} = {bbox_n / 1e6:.3f} Mpx -> "
          f"allocazione prevista {pred_gb:.2f} GB (400 B/px)")
    whole = None
    if pred_gb > args.max_window_gb:
        print(f"  SALTATA: {pred_gb:.2f} GB > --max-window-gb {args.max_window_gb:.1f} GB. "
              f"Non e' un fallimento, e' la previsione di allocazione che la esclude.")
        rec["whole_window"] = {"skipped": True, "predicted_gb": pred_gb}
    else:
        try:
            whole = profile_window(
                image[by0:by1, bx0:bx1],
                trimap_up[by0:by1, bx0:bx1],
                "bounding box completo",
                sampler,
            )
            rec["whole_window"] = whole
        except MemoryError:
            print(f"  MemoryError. Picco RSS raggiunto: {sampler.peak_gb:.2f} GB, "
                  f"previsti {pred_gb:.2f} GB")
            rec["whole_window"] = {
                "memory_error": True,
                "predicted_gb": pred_gb,
                "peak_gb": sampler.peak_gb,
            }
        except Exception as exc:
            print(f"  fallita: {type(exc).__name__}: {exc}")
            rec["whole_window"] = {"error": f"{type(exc).__name__}: {exc}"}

    # ------------------------------------------------ verita' end-to-end
    if not args.no_endtoend:
        print("\n=== VERITA' DI RIFERIMENTO: refine.refine_alpha(method='cf') ===")
        print("  (e' il tempo reale, tutti i tile, la stessa funzione del bake-off)")
        sampler.reset()
        t = time.perf_counter()
        res = refine.refine_alpha(image, alpha_coarse, method="cf")
        wall = time.perf_counter() - t
        rec["endtoend"] = {
            "wall_s": wall,
            "timings": dict(res.timings),
            "band_fraction": float(res.band_fraction),
            "peak_gb": sampler.peak_gb,
        }
        real = res.timings["refine"]
        print(f"  wall totale        : {wall:.2f}s")
        for k_, v in res.timings.items():
            print(f"    {k_:<16} {v:>8.3f}s")
        print(f"  band_fraction      : {res.band_fraction:.5f} "
              f"(la mia geometria: {band_fraction:.5f})")
        print(f"  picco RSS          : {sampler.peak_gb:.2f} GB")
        print("\n  --- stima contro realta' ---")
        # Quale regime ha percorso refine.py conta: sotto CF_MAX_UNKNOWN incerti
        # NON fa tiling, risolve il bounding box in un colpo. Confrontare la stima
        # del tiling con quel tempo sarebbe confrontare due cose diverse.
        print(f"  regime percorso da refine.py: "
              f"{'TILING' if tiling_active else 'FINESTRA UNICA sul bounding box'}")
        print(f"  reale (stadio refine)      : {real:.2f}s")
        if tiling_active:
            print(f"  stima tempo_tile x n_tiles : {est_naive:.2f}s  "
                  f"({est_naive / real:.3f}x del reale)")
            print(f"  stima per area di finestra : {est_by_area:.2f}s  "
                  f"({est_by_area / real:.3f}x del reale)")
        else:
            print("  le stime per tile NON si applicano: refine.py non ha fatto tiling.")
            print(f"    (a titolo informativo: tile x n_tiles {est_naive:.2f}s, "
                  f"per area {est_by_area:.2f}s)")
            if whole is not None:
                print(f"  somma dei miei stadi sulla finestra unica: "
                      f"{whole['total_s']:.2f}s ({whole['total_s'] / real:.3f}x del reale)")
                print("    -> se e' ~1.0x la mia scomposizione per stadi e' fedele a "
                      "estimate_alpha_cf")
        print(f"  s per Mpx incerto          : {real / (n_unknown / 1e6):.2f}")
        print(f"  s per Mpx di finestra      : {real / (total_window_px / 1e6):.3f}")
        rec.update(
            {
                "real_refine_s": real,
                "est_naive_over_real": est_naive / real,
                "est_by_area_over_real": est_by_area / real,
                "s_per_mpx_unknown": real / (n_unknown / 1e6),
                "s_per_mpx_window": real / (total_window_px / 1e6),
            }
        )
        if whole is not None and whole.get("total_s", 0.0) > 0:
            print(f"\n  finestra unica {whole['total_s']:.2f}s contro tiling reale "
                  f"{real:.2f}s: il tiling costa {real / whole['total_s']:.2f}x")

    if args.probe:
        rec["probe"] = probe_area_vs_unknown(image[by0:by1, bx0:bx1], 832, sampler)

    sampler.stop()
    rec["wall_total_s"] = time.perf_counter() - t_start
    args.out.parent.mkdir(parents=True, exist_ok=True)
    p = args.out.with_name(
        f"{args.out.stem}_{args.image.stem}_{args.model}_mp{args.max_pixels}.json"
    )
    p.write_text(json.dumps(rec, indent=1, default=float))
    print(f"\nrecord scritto in {p}  (run totale {rec['wall_total_s']:.1f}s)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
