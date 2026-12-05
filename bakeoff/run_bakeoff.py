"""Bake-off: matrice (modelli x metodi di raffinamento) sul test set.

Risponde a una domanda sola: quale combinazione da' il risultato migliore sulle
foto vere dell'utente, e quanto costa in secondi su questa macchina.

Uso tipico:
    python run_bakeoff.py                       # modelli di default, refine none+guided+cf
    python run_bakeoff.py --models all
    python run_bakeoff.py --models birefnet_hr_matting --refine cf --save-full
    python report.py out

Ordine dei cicli: modello (esterno) -> immagine -> metodo di refine (interno).
Caricare un modello costa secondi e ~1 GB di RAM, quindi si carica una volta e si
consumano tutte le immagini prima di passare al successivo. L'alpha grezzo viene
calcolato una volta per (modello, immagine) e riusato per tutti i metodi di
refine: cosi' la differenza fra `none`, `guided` e `cf` misura SOLO il
raffinamento, senza rumore dovuto a una seconda inferenza.
"""

from __future__ import annotations

import argparse
import json
import platform
import socket
import sys
import time
import traceback
from pathlib import Path

import cv2
import numpy as np

from removebg import metrics as metrics_mod
from removebg import refine
from removebg import registry

IMAGE_SUFFIXES = {".jpg", ".jpeg", ".png", ".webp", ".tif", ".tiff", ".bmp"}
PREVIEW_LONG_EDGE = 1400
CROP_SIZE = 320
N_CROPS = 3


def find_images(input_dir: Path, limit: int | None) -> list[Path]:
    paths = sorted(
        p for p in input_dir.iterdir() if p.is_file() and p.suffix.lower() in IMAGE_SUFFIXES
    )
    return paths[:limit] if limit else paths


def downscale_to_budget(image: np.ndarray, max_pixels: int) -> tuple[np.ndarray, bool]:
    """Riduce l'immagine se supera il budget di pixel. `max_pixels <= 0` = nessun cap."""
    h, w = image.shape[:2]
    if max_pixels <= 0 or h * w <= max_pixels:
        return image, False
    scale = (max_pixels / (h * w)) ** 0.5
    nh, nw = max(int(h * scale), 1), max(int(w * scale), 1)
    resized = cv2.resize(image, (nw, nh), interpolation=cv2.INTER_AREA)
    # cv2.resize su float32 puo' restituire 1.0000001 per arrotondamento, e a valle
    # pymatting si lamenta di ricevere valori fuori da [0, 1].
    return np.clip(resized, 0.0, 1.0), True


def save_preview(path: Path, rgb_uint8: np.ndarray) -> None:
    """Salva un'anteprima ridimensionata. JPEG di qualita' alta: il report ne carica
    decine e i PNG a piena risoluzione lo renderebbero inusabile."""
    h, w = rgb_uint8.shape[:2]
    scale = min(PREVIEW_LONG_EDGE / max(h, w), 1.0)
    if scale < 1.0:
        rgb_uint8 = cv2.resize(
            rgb_uint8, (int(w * scale), int(h * scale)), interpolation=cv2.INTER_AREA
        )
    cv2.imwrite(str(path), cv2.cvtColor(rgb_uint8, cv2.COLOR_RGB2BGR), [cv2.IMWRITE_JPEG_QUALITY, 92])


def save_crop(path: Path, rgb_uint8: np.ndarray) -> None:
    """Crop a risoluzione nativa 1:1. PNG senza perdite: e' qui che si giudica."""
    cv2.imwrite(str(path), cv2.cvtColor(rgb_uint8, cv2.COLOR_RGB2BGR))


def load_gt(gt_dir: Path | None, stem: str) -> np.ndarray | None:
    """Carica l'alpha ground-truth per una foto, se esiste.

    Si prova qualunque estensione: i dataset non concordano (DIS5K usa .png per le
    maschere anche quando l'immagine e' .jpg).
    """
    if gt_dir is None or not gt_dir.is_dir():
        return None
    for suffix in (".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp"):
        path = gt_dir / f"{stem}{suffix}"
        if path.exists():
            arr = cv2.imread(str(path), cv2.IMREAD_UNCHANGED)
            if arr is None:
                continue
            if arr.ndim == 3:
                # Se ha un canale alpha e' quello che ci interessa; altrimenti
                # e' una maschera salvata come RGB e i tre canali sono uguali.
                arr = arr[..., 3] if arr.shape[2] == 4 else arr[..., 0]
            scale = 65535.0 if arr.dtype == np.uint16 else 255.0
            return np.clip(arr.astype(np.float32) / scale, 0.0, 1.0)
    return None


def peak_rss_gb() -> float:
    import psutil

    return psutil.Process().memory_info().peak_wset / (1024**3)


def machine_info(device: str, dtype: str, device_reason: str) -> dict:
    import psutil

    info = {
        "hostname": socket.gethostname(),
        "cpu": platform.processor(),
        "cpu_cores": psutil.cpu_count(logical=False),
        "cpu_threads": psutil.cpu_count(logical=True),
        "ram_gb": round(psutil.virtual_memory().total / (1024**3), 1),
        "os": f"{platform.system()} {platform.version()}",
        "python": platform.python_version(),
        "device": device,
        "dtype": dtype,
        "device_reason": device_reason,
    }
    try:
        import torch

        info["torch"] = torch.__version__
        if torch.cuda.is_available():
            props = torch.cuda.get_device_properties(0)
            info["gpu"] = props.name
            info["gpu_vram_gb"] = round(props.total_memory / (1024**3), 1)
            info["gpu_capability"] = f"sm_{props.major}{props.minor}"
    except ImportError:
        info["torch"] = None
    return info


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--input", type=Path, default=Path("input"))
    ap.add_argument("--out", type=Path, default=Path("out"))
    ap.add_argument("--results", type=Path, default=Path("results"))
    ap.add_argument(
        "--gt",
        type=Path,
        default=None,
        help="cartella con gli alpha ground-truth (stesso nome file dell'immagine). "
        "Se presente, calcola SAD/MSE/Grad/Conn/band-MAE. Vedi fetch_testset.py",
    )
    ap.add_argument(
        "--models",
        default="default",
        help="'default', 'all', o lista separata da virgole (vedi registry.SPECS)",
    )
    ap.add_argument("--refine", default="none,guided,cf", help="none,guided,cf")
    ap.add_argument("--fit", default="stretch", choices=["stretch", "letterbox"])
    ap.add_argument(
        "--no-fg-estimation",
        action="store_true",
        help="salta la foreground color estimation: serve a MISURARE quanto vale",
    )
    ap.add_argument("--device", default="auto", choices=["auto", "cpu", "cuda"])
    ap.add_argument(
        "--max-pixels",
        type=int,
        default=0,
        help="cap sui pixel dell'immagine (0 = nessuno). Usa ~12000000 per un giro veloce",
    )
    ap.add_argument(
        "--res",
        type=int,
        default=0,
        help="risoluzione di inferenza, sovrascrive spec.res (0 = usa spec.res). "
        "Ha senso solo sui modelli che accettano risoluzioni variabili, es. "
        "birefnet_dynamic (256-2304)",
    )
    ap.add_argument("--limit", type=int, default=None, help="processa solo le prime N foto")
    ap.add_argument(
        "--save-full",
        action="store_true",
        help="salva anche il cutout PNG a piena risoluzione (pesante)",
    )
    args = ap.parse_args()

    if not args.input.is_dir():
        print(f"ERRORE: cartella di input inesistente: {args.input.resolve()}", file=sys.stderr)
        return 2

    images = find_images(args.input, args.limit)
    if not images:
        print(
            f"ERRORE: nessuna immagine in {args.input.resolve()}\n"
            f"Metti 15-25 foto difficili (capelli controluce, pelo, tulle, vetro, "
            f"rami, reti, soggetto scuro su fondo scuro, piu' soggetti sovrapposti, "
            f"almeno una da 20+ MP) e rilancia.",
            file=sys.stderr,
        )
        return 2

    if args.models == "default":
        model_keys = list(registry.DEFAULT_MODELS)
    elif args.models == "all":
        model_keys = list(registry.SPECS)
    else:
        model_keys = [k.strip() for k in args.models.split(",") if k.strip()]
    unknown = [k for k in model_keys if k not in registry.SPECS]
    if unknown:
        print(f"ERRORE: modelli sconosciuti: {unknown}", file=sys.stderr)
        return 2

    refine_methods = [m.strip() for m in args.refine.split(",") if m.strip()]

    if args.device == "auto":
        device, half, reason = registry.pick_device()
    else:
        device, half, reason = args.device, args.device == "cuda", "forzato da --device"
    print(f"Device: {device} ({reason})")

    args.out.mkdir(parents=True, exist_ok=True)
    args.results.mkdir(parents=True, exist_ok=True)

    # Le finestre critiche vanno scelte UNA VOLTA per immagine e riusate per tutti i
    # modelli: se ogni modello scegliesse le sue, i crop del report non sarebbero
    # confrontabili fra loro, che e' l'unica cosa che ci interessa guardare.
    crops_by_image: dict[str, list[tuple[int, int, int, int]]] = {}

    records: list[dict] = []
    unavailable: dict[str, str] = {}
    run_start = time.perf_counter()

    for model_key in model_keys:
        spec = registry.SPECS[model_key]
        # La risoluzione EFFETTIVA, non quella dichiarata: e' questa che va nei record.
        # Registrare spec.res quando --res la sovrascrive archivierebbe il run sotto
        # una risoluzione a cui non ha mai girato.
        res_used = args.res or spec.res
        print(f"\n=== {model_key} ({spec.repo}, {res_used}px, {spec.license}) ===")
        t = time.perf_counter()
        try:
            model = registry.load(model_key, device=device, half=half)
        except registry.ModelUnavailable as exc:
            print(f"  NON DISPONIBILE: {exc}")
            unavailable[model_key] = str(exc)
            continue
        except Exception as exc:  # noqa: BLE001 — un modello rotto non ferma il bake-off
            print(f"  NON DISPONIBILE (imprevisto): {type(exc).__name__}: {exc}")
            unavailable[model_key] = f"{type(exc).__name__}: {exc}"
            continue
        load_s = time.perf_counter() - t
        print(f"  caricato in {load_s:.1f}s ({model.dtype})")

        for image_path in images:
            stem = image_path.stem
            try:
                image, exif, icc = refine.load_image(str(image_path))
            except Exception as exc:  # noqa: BLE001
                print(f"  [{stem}] apertura fallita: {exc}")
                continue

            image, was_capped = downscale_to_budget(image, args.max_pixels)
            native_h, native_w = image.shape[:2]
            megapixels = native_h * native_w / 1e6

            gt_alpha = load_gt(args.gt, stem)
            if gt_alpha is not None and gt_alpha.shape != (native_h, native_w):
                # Il GT va portato alla risoluzione dell'immagine effettivamente
                # processata, non viceversa: l'alpha predetto vive in quello spazio.
                gt_alpha = cv2.resize(
                    gt_alpha, (native_w, native_h), interpolation=cv2.INTER_LINEAR
                )

            try:
                alpha_coarse, infer_s = model.predict(
                    image, res=(args.res or None), fit=args.fit
                )
            except Exception as exc:  # noqa: BLE001
                print(f"  [{stem}] inferenza fallita: {type(exc).__name__}: {exc}")
                records.append(
                    {
                        "model": model_key,
                        "image": stem,
                        "refine": None,
                        "error": f"{type(exc).__name__}: {exc}",
                    }
                )
                continue

            print(
                f"  [{stem}] {native_w}x{native_h} ({megapixels:.1f} MP)"
                f"{' [capped]' if was_capped else ''} "
                f"alpha {alpha_coarse.shape[1]}x{alpha_coarse.shape[0]} in {infer_s:.2f}s"
            )

            out_dir = args.out / stem
            out_dir.mkdir(parents=True, exist_ok=True)
            if not (out_dir / "_original.jpg").exists():
                save_preview(out_dir / "_original.jpg", (image * 255 + 0.5).astype(np.uint8))

            for method in refine_methods:
                combo = f"{model_key}__{method}"
                try:
                    t = time.perf_counter()
                    result = refine.refine_alpha(image, alpha_coarse, method=method)
                    refine_s = time.perf_counter() - t

                    if args.no_fg_estimation:
                        foreground = image
                        fg_s = 0.0
                    else:
                        t = time.perf_counter()
                        foreground = refine.estimate_foreground(image, result.alpha)
                        fg_s = time.perf_counter() - t
                except Exception as exc:  # noqa: BLE001
                    print(f"    {method}: FALLITO {type(exc).__name__}: {exc}")
                    records.append(
                        {
                            "model": model_key,
                            "image": stem,
                            "refine": method,
                            "error": f"{type(exc).__name__}: {exc}",
                            "traceback": traceback.format_exc(limit=3),
                        }
                    )
                    continue

                combo_dir = out_dir / combo
                combo_dir.mkdir(parents=True, exist_ok=True)

                # Anteprime: alpha e composizioni su bianco / nero / magenta.
                # Il magenta e' lo sfondo diagnostico — vedi refine.composite_over.
                alpha_u8 = (np.clip(result.alpha, 0, 1) * 255 + 0.5).astype(np.uint8)
                save_preview(combo_dir / "alpha.jpg", np.dstack([alpha_u8] * 3))
                composites = {
                    "white": (1.0, 1.0, 1.0),
                    "black": (0.0, 0.0, 0.0),
                    "magenta": (1.0, 0.0, 1.0),
                }
                for name, bg in composites.items():
                    comp = refine.composite_over(foreground, result.alpha, bg)
                    save_preview(combo_dir / f"on_{name}.jpg", comp)

                # Crop a risoluzione nativa sulle finestre critiche.
                if stem not in crops_by_image:
                    crops_by_image[stem] = refine.find_critical_crops(
                        result.alpha, n=N_CROPS, crop=CROP_SIZE
                    )
                crop_boxes = crops_by_image[stem]
                for idx, (x, y, cw, ch) in enumerate(crop_boxes):
                    for name, bg in composites.items():
                        comp = refine.composite_over(
                            foreground[y : y + ch, x : x + cw],
                            result.alpha[y : y + ch, x : x + cw],
                            bg,
                        )
                        save_crop(combo_dir / f"crop{idx}_{name}.png", comp)

                if args.save_full:
                    refine.save_cutout(
                        str(combo_dir / "cutout_16bit.png"),
                        foreground,
                        result.alpha,
                        exif=exif,
                        icc=icc,
                        bit_depth=16,
                    )

                scores: dict[str, float] | None = None
                if gt_alpha is not None:
                    try:
                        scores = metrics_mod.compute_all(result.alpha, gt_alpha)
                    except Exception as exc:  # noqa: BLE001
                        print(f"    {method}: metriche fallite: {type(exc).__name__}: {exc}")

                total_s = infer_s + refine_s + fg_s
                score_str = (
                    f", bordo-MAE {scores['band_mae']:.4f} SAD {scores['sad']:.1f} "
                    f"Grad {scores['grad']:.1f}"
                    if scores
                    else ""
                )
                print(
                    f"    {method}: refine {refine_s:.2f}s + fg {fg_s:.2f}s "
                    f"= {total_s:.2f}s totali, banda {result.band_fraction * 100:.2f}%"
                    f"{score_str}"
                )
                records.append(
                    {
                        "metrics": scores,
                        "model": model_key,
                        "model_repo": spec.repo,
                        "model_license": spec.license,
                        "model_res": res_used,
                        "model_soft_alpha": spec.soft_alpha,
                        "image": stem,
                        "image_px": [native_w, native_h],
                        "image_mp": round(megapixels, 2),
                        "image_capped": was_capped,
                        "alpha_px": [alpha_coarse.shape[1], alpha_coarse.shape[0]],
                        "refine": method,
                        "fg_estimation": not args.no_fg_estimation,
                        "fit": args.fit,
                        "band_fraction": round(result.band_fraction, 5),
                        "t_inference_s": round(infer_s, 3),
                        "t_refine_s": round(refine_s, 3),
                        "t_fg_s": round(fg_s, 3),
                        "t_total_s": round(total_s, 3),
                        "t_refine_stages_s": {k: round(v, 4) for k, v in result.timings.items()},
                        "crops": [list(b) for b in crop_boxes],
                        "peak_rss_gb": round(peak_rss_gb(), 2),
                    }
                )

        model.unload()
        print(f"  scaricato. RSS di picco finora: {peak_rss_gb():.1f} GB")

    device_dtype = "fp16" if half and device == "cuda" else "fp32"
    payload = {
        "machine": machine_info(device, device_dtype, reason),
        "config": {
            "models_requested": model_keys,
            "refine_methods": refine_methods,
            "fit": args.fit,
            "fg_estimation": not args.no_fg_estimation,
            "max_pixels": args.max_pixels,
            "n_images": len(images),
            "gt_dir": str(args.gt) if args.gt else None,
        },
        "unavailable": unavailable,
        "records": records,
        "wall_clock_s": round(time.perf_counter() - run_start, 1),
    }

    # Il nome include la cartella di output: run diversi (set di foto diversi, cap
    # diversi, con o senza GT) devono coesistere, altrimenti l'ultimo cancella la
    # storia proprio quando serve confrontare due condizioni.
    host = socket.gethostname().replace(" ", "_")
    results_path = args.results / f"results-{host}-{args.out.name}.json"
    results_path.write_text(json.dumps(payload, indent=2), encoding="utf-8")
    # Copia in out/ perche' report.py legge da li' senza bisogno di argomenti.
    (args.out / "results.json").write_text(json.dumps(payload, indent=2), encoding="utf-8")

    ok = sum(1 for r in records if "error" not in r)
    failed = len(records) - ok
    print(f"\n{'=' * 60}")
    print(f"{ok} combinazioni riuscite, {failed} fallite, {len(unavailable)} modelli non disponibili")
    if unavailable:
        for key, why in unavailable.items():
            print(f"  - {key}: {why}")
    print(f"Tempo totale: {payload['wall_clock_s']:.0f}s")
    print(f"Risultati: {results_path}")
    print(f"Ora lancia: python report.py {args.out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
